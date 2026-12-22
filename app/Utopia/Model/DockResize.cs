namespace Utopia;

// The sizes of panes in points, and resizing one pane at a time: finding the
// stretch of a line a drag would move, making that stretch a line of its own,
// and moving a line while the panes beyond it keep their size. No view is
// used here. It is the Mac's Sources/UtopiaDock/DockResize.swift.

/// <summary>
/// A line that can be dragged: the boundary between <c>Children[Index]</c> and
/// <c>Children[Index + 1]</c> of a split.
/// </summary>
internal readonly record struct DockLine(string SplitId, int Index);

/// <summary>
/// The part of a line between two neighbouring crossings, or between a
/// crossing and the end of the line. A line without crossings is one stretch.
/// </summary>
/// <param name="Line">The line it is a part of.</param>
/// <param name="From">Where the stretch starts along its line, in the dock's coordinates: y for a line in a row, x for a line in a column.</param>
/// <param name="To">Where it ends.</param>
/// <param name="Band">Which stretch of the line this is, counted from its start; null when the stretch is the whole line.</param>
internal readonly record struct DockStretch(DockLine Line, double From, double To, int? Band);

internal sealed partial class DockLayout
{
    /// <summary>The width of the line between two panes, in points.</summary>
    public const double Gap = 1;

    /// <summary>
    /// Boundaries on the two sides of a line that are no further apart than
    /// this, in points, are a crossing. Sizes are whole points, so two
    /// boundaries meant to be level can still be a point apart.
    /// </summary>
    public const double CrossingTolerance = 1;

    /// <summary>The smallest a pane is made by dragging, in points.</summary>
    public const double MinimumPane = 70;

    /// <summary>How near a line must come to a neighbouring line to snap level with it.</summary>
    public const double SnapDistance = 6;

    /// <summary>A half rounds away from nothing, as it does on the Mac.</summary>
    private static double Whole(double value) => Math.Round(value, MidpointRounding.AwayFromZero);

    /// <summary>
    /// The lengths a split of <paramref name="length"/> gives its children, in
    /// order. This is the one place it is worked out, for drawing and for
    /// deciding alike: every child but the last gets a whole number of points,
    /// and the last gets what is left.
    /// </summary>
    public static List<double> Sizes(double length, IReadOnlyList<double> fractions)
    {
        var count = fractions.Count;
        var sizes = new List<double>(count);
        if (count == 0) return sizes;
        var usable = Math.Max(0, length - Gap * (count - 1));
        var total = fractions.Sum();
        double position = 0;
        for (var i = 0; i < count; i++)
        {
            var share = total > 0 ? fractions[i] / total : 1.0 / count;
            var size = i == count - 1 ? Math.Max(0, length - position) : Whole(usable * share);
            sizes.Add(size);
            position += size + Gap;
        }
        return sizes;
    }

    /// <summary>
    /// Fractions that give children exactly these sizes. A size of nothing
    /// still gets a sliver, because a saved fraction must be above zero.
    /// </summary>
    public static List<double> Fractions(IReadOnlyList<double> sizes)
    {
        var floored = sizes.Select(size => Math.Max(size, 0.01)).ToList();
        var total = floored.Sum();
        return [.. floored.Select(size => size / total)];
    }

    /// <summary>
    /// Where every node of the tree lies in a dock of this size, by node id,
    /// measured from the top left.
    /// </summary>
    public Dictionary<string, Rect> Frames(Size size)
    {
        var frames = new Dictionary<string, Rect>();
        void Place(DockNode node, Rect rect)
        {
            frames[node.Id] = rect;
            if (!node.IsSplit) return;
            var sizes = Sizes(node.Vertical ? rect.Height : rect.Width, node.Fractions);
            var position = node.Vertical ? rect.Top : rect.Left;
            for (var i = 0; i < node.Children.Count && i < sizes.Count; i++)
            {
                Place(node.Children[i], node.Vertical
                    ? new Rect(rect.Left, position, rect.Width, sizes[i])
                    : new Rect(position, rect.Top, sizes[i], rect.Height));
                position += sizes[i] + Gap;
            }
        }
        Place(Root, new Rect(0, 0, Math.Max(0, size.Width), Math.Max(0, size.Height)));
        return frames;
    }

    /// <summary>Any node of the tree, a split or a group.</summary>
    public DockNode? Node(string id)
    {
        DockNode? Find(DockNode node)
        {
            if (node.Id == id) return node;
            foreach (var child in node.Children)
            {
                if (Find(child) is { } found) return found;
            }
            return null;
        }
        return Find(Root);
    }

    // ----- Lines and stretches -----

    /// <summary>The split a line belongs to, and its children either side of the line.</summary>
    private (DockNode Split, DockNode Before, DockNode After)? Sides(DockLine line)
    {
        if (Node(line.SplitId) is not { IsSplit: true } split || line.Index < 0 || line.Index + 1 >= split.Children.Count) return null;
        return (split, split.Children[line.Index], split.Children[line.Index + 1]);
    }

    /// <summary>
    /// One stretch of a line, with the children of each side that lie along
    /// it: those from <c>BeforeStart</c> up to, and not counting, <c>BeforeEnd</c>.
    /// </summary>
    private readonly record struct Band(int BeforeStart, int BeforeEnd, int AfterStart, int AfterEnd, double From, double To);

    /// <summary>
    /// The stretches of a line, in order. A crossing is where a boundary
    /// between the children of one side is level with one between the children
    /// of the other. Only the two sides' own children count: a line that stops
    /// deeper inside is not a crossing, because moving a stretch there could
    /// make an arrangement that rows and columns cannot hold.
    /// </summary>
    private List<Band>? Bands(DockLine line, Dictionary<string, Rect> frames)
    {
        if (Sides(line) is not var (split, before, after) || !frames.TryGetValue(split.Id, out var whole)) return null;
        // A line in a column runs across it, so it is measured along x.
        double Start(Rect r) => split.Vertical ? r.Left : r.Top;
        double End(Rect r) => split.Vertical ? r.Right : r.Bottom;
        List<double> Boundaries(DockNode side)
        {
            if (!side.IsSplit || side.Vertical == split.Vertical) return [];
            return [.. side.Children.Take(side.Children.Count - 1).Select(child => frames.TryGetValue(child.Id, out var r) ? End(r) : double.PositiveInfinity)];
        }
        var first = Boundaries(before);
        var second = Boundaries(after);
        var bands = new List<Band>();
        var from = Start(whole);
        int firstStart = 0, secondStart = 0, j = 0;
        for (var i = 0; i < first.Count; i++)
        {
            var boundary = first[i];
            while (j < second.Count && second[j] < boundary - CrossingTolerance) j++;
            if (j >= second.Count || Math.Abs(second[j] - boundary) > CrossingTolerance) continue;
            bands.Add(new Band(firstStart, i + 1, secondStart, j + 1, from, boundary));
            firstStart = i + 1;
            secondStart = j + 1;
            from = boundary + Gap;
            j++;
        }
        bands.Add(new Band(firstStart, before.Children.Count, secondStart, after.Children.Count, from, End(whole)));
        return bands;
    }

    /// <summary>
    /// The stretch of a line that a drag at <paramref name="point"/> would
    /// move by itself. Null when there is no such line. Changes nothing.
    /// </summary>
    public DockStretch? Stretch(DockLine line, Point point, Size size)
    {
        if (Sides(line) is not var (split, _, _) || Bands(line, Frames(size)) is not { } bands) return null;
        if (bands.Count <= 1) return new DockStretch(line, bands[0].From, bands[0].To, null);
        var along = split.Vertical ? point.X : point.Y;
        var index = bands.FindIndex(band => along <= band.To);
        if (index < 0) index = bands.Count - 1;
        return new DockStretch(line, bands[index].From, bands[index].To, index);
    }

    /// <summary>
    /// Makes a stretch a line of its own and returns that line. The panes
    /// either side of the stretch's line are regrouped into bands, one for
    /// each stretch, so that every stretch lies between two panes of its own
    /// band. No pane moves. A stretch that is a whole line is left as it is.
    /// </summary>
    public DockLine Isolate(DockStretch stretch, Size size)
    {
        var old = Frames(size);
        if (stretch.Band is not { } index || Sides(stretch.Line) is not var (split, before, after)
            || Bands(stretch.Line, old) is not { } bands || index < 0 || index >= bands.Count || bands.Count <= 1)
        {
            return stretch.Line;
        }
        var fresh = new HashSet<string>();
        DockNode Part(DockNode side, int start, int end)
        {
            if (end - start == 1) return side.Children[start];
            var several = DockNode.Split(side.Children.GetRange(start, end - start), side.Vertical, side.Fractions.GetRange(start, end - start));
            fresh.Add(several.Id);
            return several;
        }
        Rect Was(DockNode node) => old.TryGetValue(node.Id, out var r) ? r : new Rect();
        // Where the two sides lay before, together: every band runs from the
        // start of one to the end of the other.
        var both = Rect.Union(Was(before), Was(after));
        var bandNodes = new List<DockNode>();
        var places = new Dictionary<string, Rect>();
        DockNode? right = null;
        for (var i = 0; i < bands.Count; i++)
        {
            var band = bands[i];
            var first = Part(before, band.BeforeStart, band.BeforeEnd);
            var second = Part(after, band.AfterStart, band.AfterEnd);
            // Tidying merges a part that lies the same way into its band, so
            // the pane just after the stretch is then that part's first child.
            if (i == index) right = second.IsSplit && second.Vertical == split.Vertical ? second.Children.FirstOrDefault() : second;
            var node = DockNode.Split([first, second], split.Vertical, [0.5, 0.5]);
            fresh.Add(node.Id);
            bandNodes.Add(node);
            // A band lies where its stretch does. Measured so, the bands fit
            // their room exactly even where the two sides' boundaries are a
            // point apart; measured from their panes they would overlap.
            places[node.Id] = split.Vertical
                ? new Rect(band.From, both.Top, Math.Max(0, band.To - band.From), both.Height)
                : new Rect(both.Left, band.From, both.Width, Math.Max(0, band.To - band.From));
        }
        var holder = DockNode.Split(bandNodes, !split.Vertical, Enumerable.Repeat(1.0 / bandNodes.Count, bandNodes.Count));
        fresh.Add(holder.Id);
        var at = stretch.Line.Index;
        var share = split.Fractions[at] + split.Fractions[at + 1];
        split.Children.RemoveRange(at, 2);
        split.Children.Insert(at, holder);
        split.Fractions.RemoveRange(at, 2);
        split.Fractions.Insert(at, share);
        holder.Parent = split;
        Tidy();

        // Tidying shares out fractions without regard to the points the lines
        // themselves take up, so every split that is new, and the one that
        // holds them, gets its fractions from where its panes were.
        Rect? Extent(DockNode node)
        {
            if (places.TryGetValue(node.Id, out var place)) return place;
            if (!node.IsSplit) return old.TryGetValue(node.Id, out var was) ? was : null;
            Rect? all = null;
            foreach (var child in node.Children)
            {
                if (Extent(child) is { } r) all = all is { } so ? Rect.Union(so, r) : r;
            }
            return all;
        }
        void Fit(DockNode node)
        {
            if (!node.IsSplit) return;
            node.Fractions = Fractions([.. node.Children.Select(child => Extent(child) is { } r ? (node.Vertical ? r.Height : r.Width) : 0)]);
            foreach (var child in node.Children)
            {
                if (fresh.Contains(child.Id)) Fit(child);
            }
        }
        if ((Node(split.Id) ?? bandNodes[0].Parent) is { } top) Fit(top);

        if (right?.Parent is not { } own) return stretch.Line;
        var found = own.Children.IndexOf(right);
        return found > 0 ? new DockLine(own.Id, found - 1) : stretch.Line;
    }

    // ----- Moving a line -----

    /// <summary>
    /// Where a line is: the far edge of the child before it, along its split,
    /// in the dock's coordinates.
    /// </summary>
    public double? Position(DockLine line, Size size)
    {
        if (Sides(line) is not var (split, before, _) || !Frames(size).TryGetValue(before.Id, out var frame)) return null;
        return split.Vertical ? frame.Bottom : frame.Right;
    }

    /// <summary>
    /// The panes of a node that touch its last edge along a direction when
    /// <paramref name="atEnd"/>, else its first.
    /// </summary>
    private static List<DockNode> Panes(DockNode node, bool atEnd, bool vertical)
    {
        if (!node.IsSplit) return [node];
        if (node.Vertical == vertical)
        {
            if (node.Children.Count == 0) return [];
            return Panes(atEnd ? node.Children[^1] : node.Children[0], atEnd, vertical);
        }
        return [.. node.Children.SelectMany(child => Panes(child, atEnd, vertical))];
    }

    /// <summary>
    /// How far a line can go each way before a pane that touches it is at its
    /// smallest. A pane already smaller allows no movement towards it.
    /// </summary>
    public (double Lower, double Upper)? Limits(DockLine line, Size size)
    {
        var frames = Frames(size);
        if (Sides(line) is not var (split, before, after) || !frames.TryGetValue(before.Id, out var frame)) return null;
        var at = split.Vertical ? frame.Bottom : frame.Right;
        double Slack(DockNode node, bool atEnd)
        {
            var panes = Panes(node, atEnd, split.Vertical);
            if (panes.Count == 0) return 0;
            return panes.Min(pane =>
            {
                var length = frames.TryGetValue(pane.Id, out var r) ? (split.Vertical ? r.Height : r.Width) : 0;
                return Math.Max(0, length - MinimumPane);
            });
        }
        return (at - Slack(before, atEnd: true), at + Slack(after, atEnd: false));
    }

    /// <summary>
    /// The positions a line snaps to: the boundaries of the splits beside its
    /// own that lie the same way. Level with one of them, the line between
    /// the two splits has a crossing there.
    /// </summary>
    public List<double> Snaps(DockLine line, Size size)
    {
        if (Sides(line) is not var (split, _, _) || split.Parent is not { } parent) return [];
        var place = parent.Children.IndexOf(split);
        if (place < 0) return [];
        var frames = Frames(size);
        var snaps = new List<double>();
        foreach (var beside in new[] { place - 1, place + 1 })
        {
            if (beside < 0 || beside >= parent.Children.Count) continue;
            var neighbour = parent.Children[beside];
            if (!neighbour.IsSplit || neighbour.Vertical != split.Vertical) continue;
            foreach (var child in neighbour.Children.Take(neighbour.Children.Count - 1))
            {
                if (frames.TryGetValue(child.Id, out var r)) snaps.Add(split.Vertical ? r.Bottom : r.Right);
            }
        }
        snaps.Sort();
        return snaps;
    }

    /// <summary>
    /// The position a drag aiming at <paramref name="wanted"/> gives a line: a
    /// whole point, inside its limits, and level with a neighbouring line when
    /// within reach of one.
    /// </summary>
    public double? Settle(DockLine line, double wanted, Size size)
    {
        if (Limits(line, size) is not var (lower, upper)) return null;
        var held = Math.Min(Math.Max(Whole(wanted), lower), upper);
        double? level = null;
        foreach (var snap in Snaps(line, size))
        {
            if (snap < lower || snap > upper || Math.Abs(snap - held) > SnapDistance) continue;
            if (level is not { } best || Math.Abs(snap - held) < Math.Abs(best - held)) level = snap;
        }
        return level ?? held;
    }

    /// <summary>
    /// Moves a line, changing only the panes that touch it. On each side a
    /// split lying along the movement gives all of the change to its child
    /// nearest the line and keeps the others at their size in points; a split
    /// lying across it passes the change to every child.
    /// </summary>
    public void Move(DockLine line, double position, Size size)
    {
        var frames = Frames(size);
        if (Sides(line) is not var (split, before, after) || !frames.TryGetValue(before.Id, out var frame)) return;
        double Length(DockNode node) => frames.TryGetValue(node.Id, out var r) ? (split.Vertical ? r.Height : r.Width) : 0;
        var was = split.Vertical ? frame.Bottom : frame.Right;
        var change = Math.Min(Math.Max(position - was, -Length(before)), Length(after));
        if (change == 0) return;

        void Resize(DockNode node, params (int Index, double Change)[] changes)
        {
            var sizes = node.Children.Select(Length).ToList();
            foreach (var (index, by) in changes) sizes[index] += by;
            node.Fractions = Fractions(sizes);
        }
        void Absorb(DockNode node, bool atEnd, double by)
        {
            if (!node.IsSplit || node.Children.Count == 0) return;
            if (node.Vertical == split.Vertical)
            {
                var nearest = atEnd ? node.Children.Count - 1 : 0;
                Resize(node, (nearest, by));
                Absorb(node.Children[nearest], atEnd, by);
            }
            else
            {
                foreach (var child in node.Children) Absorb(child, atEnd, by);
            }
        }
        Resize(split, (line.Index, change), (line.Index + 1, -change));
        Absorb(before, atEnd: true, change);
        Absorb(after, atEnd: false, -change);
    }
}
