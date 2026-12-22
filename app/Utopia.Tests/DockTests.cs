using System.Windows;

namespace Utopia.Tests;

/// <summary>
/// The pane layout, and the rules for rearranging and resizing it: the Mac's
/// Sources/UtopiaChecks/DockChecks.swift, check for check, with the same
/// layout and the same numbers.
/// </summary>
public class DockTests
{
    /// <summary>Fractions in thousandths. Tidying divides fractions by their sum, so they are not compared exactly.</summary>
    private static List<double> Thousandths(IEnumerable<double> fractions) =>
        [.. fractions.Select(fraction => Math.Round(fraction * 1000, MidpointRounding.AwayFromZero))];

    private static DockNode Pane(PaneKind kind) => DockNode.Group([PaneRef.Tool(kind)]);

    private static DockNode File(string id, bool home = false) => DockNode.Group([PaneRef.Editor(id)], editorHome: home);

    /// <summary>
    /// The layout these rules were written for, as its owner uses it:
    ///
    ///     row [0.2, 0.54, 0.26]
    ///       column [0.5, 0.5]    explorer / gitGraph
    ///       column [0.7, 0.3]    row [0.5, 0.5] editor a | editor b
    ///                            row [0.5, 0.5] terminal | claude
    ///       webview
    /// </summary>
    private static DockLayout OwnerLayout(DockNode? firstEditor = null)
    {
        var left = DockNode.Split([Pane(PaneKind.Explorer), Pane(PaneKind.GitGraph)], vertical: true, [0.5, 0.5]);
        var editors = DockNode.Split([firstEditor ?? File("a", home: true), File("b")], vertical: false, [0.5, 0.5]);
        var lower = DockNode.Split([Pane(PaneKind.Terminal), Pane(PaneKind.Claude)], vertical: false, [0.5, 0.5]);
        var middle = DockNode.Split([editors, lower], vertical: true, [0.7, 0.3]);
        return new DockLayout(DockNode.Split([left, middle, Pane(PaneKind.Webview)], vertical: false, [0.2, 0.54, 0.26]));
    }

    /// <summary>The size of the dock the checks lay the layout out in.</summary>
    private static readonly Size DockSize = new(1400, 848);

    private static DockNode GroupOf(DockLayout layout, PaneKind kind, string? id = null) =>
        layout.Groups.First(group => group.Tabs.Any(tab => tab.Kind == kind && (id is null || tab.Id == id)));

    /// <summary>Where the group holding a pane lies, in a dock of <see cref="DockSize"/>.</summary>
    private static Rect Frame(DockLayout layout, PaneKind kind, string? id = null, Size? size = null) =>
        layout.Frames(size ?? DockSize)[GroupOf(layout, kind, id).Id];

    /// <summary>Where every group lies, by its id.</summary>
    private static Dictionary<string, Rect> GroupFrames(DockLayout layout)
    {
        var all = layout.Frames(DockSize);
        return layout.Groups.ToDictionary(group => group.Id, group => all[group.Id]);
    }

    /// <summary>The most any edge of any group differs between two sets of frames.</summary>
    private static double Furthest(Dictionary<string, Rect> a, Dictionary<string, Rect> b)
    {
        if (a.Count != b.Count) return double.PositiveInfinity;
        double most = 0;
        foreach (var (id, was) in a)
        {
            if (!b.TryGetValue(id, out var now)) return double.PositiveInfinity;
            most = new[] { most, Math.Abs(was.Left - now.Left), Math.Abs(was.Right - now.Right), Math.Abs(was.Top - now.Top), Math.Abs(was.Bottom - now.Bottom) }.Max();
        }
        return most;
    }

    /// <summary>
    /// The line just before the group holding a pane: above it when
    /// <paramref name="above"/> is true, to its left otherwise. It may belong
    /// to a split further up.
    /// </summary>
    private static DockLine Line(DockLayout layout, bool above, PaneKind kind, string? id = null)
    {
        var node = GroupOf(layout, kind, id);
        while (node.Parent is { } parent)
        {
            var i = parent.Children.IndexOf(node);
            if (parent.Vertical == above && i > 0) return new DockLine(parent.Id, i - 1);
            node = parent;
        }
        throw new InvalidOperationException($"no line {(above ? "above" : "left of")} {kind.RawValue()}");
    }

    private static DockNode ParentOf(DockLayout layout, PaneKind kind) => GroupOf(layout, kind).Parent!;

    // ----- The pane layout -----

    [Fact]
    public void ANewWorkspaceStartsWithTheStandardLayout()
    {
        var layout = new DockLayout(DockLayout.Standard(isRepo: true));
        Assert.Equal("row(explorer+search+sourceControl, column(gitGraph, terminal), claude)", layout.Root.Outline);
        Assert.Equal([200, 540, 260], Thousandths(layout.Root.Fractions));
    }

    [Fact]
    public void SplittingAGroupAlongItsRowHalvesItsShare()
    {
        var layout = new DockLayout(DockLayout.Standard(isRepo: true));
        var side = layout.GroupContaining(PaneRef.Tool(PaneKind.Explorer))!;
        layout.Split(side.Id, DockEdge.Right, PaneRef.Tool(PaneKind.Search));
        Assert.Equal("row(explorer+sourceControl, search, column(gitGraph, terminal), claude)", layout.Root.Outline);
        Assert.Equal([100, 100, 540, 260], Thousandths(layout.Root.Fractions));
    }

    [Fact]
    public void ASplitLyingTheSameWayAsItsParentIsMergedIntoIt()
    {
        var inner = DockNode.Split([Pane(PaneKind.Search), Pane(PaneKind.Problems)], vertical: false, [0.25, 0.75]);
        var layout = new DockLayout(DockNode.Split([Pane(PaneKind.Explorer), inner], vertical: false, [0.6, 0.4]));
        Assert.Equal("row(explorer, search, problems)", layout.Root.Outline);
        Assert.Equal([600, 100, 300], Thousandths(layout.Root.Fractions));
    }

    [Fact]
    public void ALayoutIsReadBackAsItWasSaved()
    {
        var layout = OwnerLayout();
        Assert.Equal(layout.Root.Outline, layout.Root.Copy().Outline);
        Assert.Equal("row(column(explorer, gitGraph), column(row(editor:a, editor:b), row(terminal, claude)), webview)", layout.Root.Outline);
    }

    // ----- The sizes of panes -----

    [Fact]
    public void ASplitsSizesAreWholePointsAndFillItsLength()
    {
        Assert.Equal([280, 755, 363], DockLayout.Sizes(1400, [0.2, 0.54, 0.26]));
        Assert.Equal([424, 423], DockLayout.Sizes(848, [0.5, 0.5]));
        Assert.Equal([0, 0, 0], DockLayout.Sizes(1, [0.5, 0.5, 0.5]));
        Assert.Empty(DockLayout.Sizes(100, []));
    }

    [Fact]
    public void AHalfPointGoesToTheEarlierPaneAsOnTheMac()
    {
        // Fifty points less the line is 49, and half of that is 24.5: the Mac
        // gives the first pane 25, where .NET's own rounding, to the even
        // number, would give it 24. The same for 6: 2.5 is 3.
        Assert.Equal([25, 24], DockLayout.Sizes(50, [0.5, 0.5]));
        Assert.Equal([3, 2], DockLayout.Sizes(6, [0.5, 0.5]));
    }

    [Fact]
    public void FractionsMadeFromSizesGiveThoseSizesBack()
    {
        foreach (var sizes in new List<double>[] { [280, 755, 363], [320, 337], [70, 1, 900], [0, 500] })
        {
            var length = sizes.Sum() + (sizes.Count - 1);
            Assert.Equal(sizes, DockLayout.Sizes(length, DockLayout.Fractions(sizes)));
        }
        Assert.All(DockLayout.Fractions([0, 0]), fraction => Assert.True(fraction > 0 && double.IsFinite(fraction)));
    }

    [Fact]
    public void EveryPaneHasItsPlace()
    {
        var layout = OwnerLayout();
        Assert.Equal(new Rect(0, 0, 280, 424), Frame(layout, PaneKind.Explorer));
        Assert.Equal(new Rect(0, 425, 280, 423), Frame(layout, PaneKind.GitGraph));
        Assert.Equal(new Rect(281, 0, 377, 593), Frame(layout, PaneKind.Editor, "a"));
        Assert.Equal(new Rect(659, 0, 377, 593), Frame(layout, PaneKind.Editor, "b"));
        Assert.Equal(new Rect(281, 594, 377, 254), Frame(layout, PaneKind.Terminal));
        Assert.Equal(new Rect(659, 594, 377, 254), Frame(layout, PaneKind.Claude));
        Assert.Equal(new Rect(1037, 0, 363, 848), Frame(layout, PaneKind.Webview));
    }

    [Fact]
    public void ANodeIsFoundByItsIdWhetherASplitOrAGroup()
    {
        var layout = OwnerLayout();
        var editors = GroupOf(layout, PaneKind.Editor, "a").Parent!;
        Assert.Same(editors, layout.Node(editors.Id));
        Assert.Same(layout.Root, layout.Node(layout.Root.Id));
        Assert.Null(layout.Node("no such node"));
    }

    // ----- Stretches of a line -----

    [Fact]
    public void ALineWithNoCrossingIsOneStretch()
    {
        var layout = OwnerLayout();
        var beside = Line(layout, above: false, PaneKind.Editor, "a");
        Assert.Equal(new DockStretch(beside, 0, 848, null), layout.Stretch(beside, new Point(280, 100), DockSize));
    }

    [Fact]
    public void ACrossingDividesALineIntoStretches()
    {
        var layout = OwnerLayout();
        var before = layout.Root.Outline;
        var under = Line(layout, above: true, PaneKind.Terminal);
        Assert.Equal(new DockStretch(under, 281, 658, 0), layout.Stretch(under, new Point(400, 593), DockSize));
        Assert.Equal(new DockStretch(under, 659, 1036, 1), layout.Stretch(under, new Point(900, 593), DockSize));
        Assert.Equal(before, layout.Root.Outline);
    }

    [Fact]
    public void ThereIsNoStretchOfALineThatIsNotThere()
    {
        var layout = OwnerLayout();
        Assert.Null(layout.Stretch(new DockLine("no such split", 0), new Point(), DockSize));
        Assert.Null(layout.Stretch(new DockLine(layout.Root.Id, 2), new Point(), DockSize));
        Assert.Null(layout.Stretch(new DockLine(layout.Root.Id, -1), new Point(), DockSize));
        // A group has no lines, though it has an id.
        Assert.Null(layout.Stretch(new DockLine(GroupOf(layout, PaneKind.Webview).Id, 0), new Point(), DockSize));
    }

    [Fact]
    public void MakingAStretchALineOfItsOwnMovesNoPane()
    {
        var layout = OwnerLayout();
        var before = GroupFrames(layout);
        var under = Line(layout, above: true, PaneKind.Terminal);
        var stretch = layout.Stretch(under, new Point(900, 593), DockSize)!.Value;
        var own = layout.Isolate(stretch, DockSize);
        Assert.Equal("row(column(explorer, gitGraph), column(editor:a, terminal), column(editor:b, claude), webview)", layout.Root.Outline);
        Assert.Equal(0, Furthest(before, GroupFrames(layout)));
        Assert.Equal("column(editor:b, claude)", layout.Node(own.SplitId)!.Outline);
        Assert.Equal(0, own.Index);
    }

    [Fact]
    public void AWholeLineIsLeftAsItIs()
    {
        var layout = OwnerLayout();
        var before = layout.Root.Outline;
        var beside = Line(layout, above: false, PaneKind.Editor, "a");
        var stretch = layout.Stretch(beside, new Point(280, 100), DockSize)!.Value;
        Assert.Equal(beside, layout.Isolate(stretch, DockSize));
        Assert.Equal(before, layout.Root.Outline);
    }

    [Fact]
    public void BoundariesAPointApartAreACrossingTwoPointsApartAreNot()
    {
        var layout = OwnerLayout();
        var under = Line(layout, above: true, PaneKind.Terminal);
        ParentOf(layout, PaneKind.Terminal).Fractions = DockLayout.Fractions([378, 376]);
        var before = GroupFrames(layout);
        var stretch = layout.Stretch(under, new Point(900, 593), DockSize)!.Value;
        Assert.Equal(1, stretch.Band);
        layout.Isolate(stretch, DockSize);
        Assert.Equal("row(column(explorer, gitGraph), column(editor:a, terminal), column(editor:b, claude), webview)", layout.Root.Outline);
        Assert.True(Furthest(before, GroupFrames(layout)) <= 1, $"a pane moved by {Furthest(before, GroupFrames(layout))}");

        var apart = OwnerLayout();
        var line = Line(apart, above: true, PaneKind.Terminal);
        ParentOf(apart, PaneKind.Terminal).Fractions = DockLayout.Fractions([379, 375]);
        Assert.Null(apart.Stretch(line, new Point(900, 593), DockSize)!.Value.Band);
    }

    [Fact]
    public void TwoCrossingsEachAPointOutOfTrueMoveNoPaneMoreThanAPoint()
    {
        var left = DockNode.Split([Pane(PaneKind.Explorer), Pane(PaneKind.Search), Pane(PaneKind.GitGraph)], vertical: true,
            DockLayout.Fractions([151, 148, 547]));
        var right = DockNode.Split([Pane(PaneKind.Terminal), Pane(PaneKind.Claude), Pane(PaneKind.Output)], vertical: true,
            DockLayout.Fractions([150, 150, 546]));
        var layout = new DockLayout(DockNode.Split([left, right], vertical: false, [0.5, 0.5]));
        var before = GroupFrames(layout);
        var between = new DockLine(layout.Root.Id, 0);
        var lowest = layout.Stretch(between, new Point(699, 700), DockSize)!.Value;
        Assert.Equal(new DockStretch(between, 301, 848, 2), lowest);
        layout.Isolate(lowest, DockSize);
        Assert.Equal("column(row(explorer, terminal), row(search, claude), row(gitGraph, output))", layout.Root.Outline);
        var after = GroupFrames(layout);
        Assert.True(Furthest(before, after) <= 1, $"a pane moved by {Furthest(before, after)}");
        // The side the stretches are measured from does not move at all.
        foreach (var kind in new[] { PaneKind.Explorer, PaneKind.Search, PaneKind.GitGraph })
        {
            var id = GroupOf(layout, kind).Id;
            Assert.Equal(before[id], after[id]);
        }
    }

    [Fact]
    public void ALineThatStopsDeeperInsideIsNotACrossing()
    {
        // row(column(g1, row(x, column(y1, y2))), column(r1, r2)), with the
        // line between r1 and r2 level with the one between y1 and y2.
        var ys = DockNode.Split([Pane(PaneKind.Search), Pane(PaneKind.Problems)], vertical: true, [0.5, 0.5]);
        var inner = DockNode.Split([Pane(PaneKind.Output), ys], vertical: false, [0.5, 0.5]);
        var left = DockNode.Split([Pane(PaneKind.Explorer), inner], vertical: true, [0.3, 0.7]);
        var right = DockNode.Split([Pane(PaneKind.Terminal), Pane(PaneKind.Claude)], vertical: true, DockLayout.Fractions([551, 296]));
        var layout = new DockLayout(DockNode.Split([left, right], vertical: false, [0.5, 0.5]));
        Assert.Equal(551, Frame(layout, PaneKind.Search).Bottom);
        Assert.Equal(551, Frame(layout, PaneKind.Terminal).Bottom);
        var between = new DockLine(layout.Root.Id, 0);
        Assert.Null(layout.Stretch(between, new Point(699, 700), DockSize)!.Value.Band);
    }

    [Fact]
    public void ThreePanesAgainstTwoABandKeepsTheLineBetweenItsOwn()
    {
        var left = DockNode.Split([Pane(PaneKind.Explorer), Pane(PaneKind.Search), Pane(PaneKind.GitGraph)], vertical: true, [0.25, 0.25, 0.5]);
        var right = DockNode.Split([Pane(PaneKind.Terminal), Pane(PaneKind.Claude)], vertical: true, DockLayout.Fractions([425, 422]));
        var layout = new DockLayout(DockNode.Split([left, right], vertical: false, [0.5, 0.5]));
        var before = GroupFrames(layout);
        var between = new DockLine(layout.Root.Id, 0);
        var upper = layout.Stretch(between, new Point(699, 100), DockSize)!.Value;
        Assert.Equal(new DockStretch(between, 0, 425, 0), upper);
        var lower = layout.Stretch(between, new Point(699, 700), DockSize)!.Value;
        Assert.Equal(new DockStretch(between, 426, 848, 1), lower);
        var own = layout.Isolate(lower, DockSize);
        Assert.Equal("column(row(column(explorer, search), terminal), row(gitGraph, claude))", layout.Root.Outline);
        Assert.Equal(0, Furthest(before, GroupFrames(layout)));
        Assert.Equal("row(gitGraph, claude)", layout.Node(own.SplitId)!.Outline);
        Assert.Equal(0, own.Index);
    }

    [Fact]
    public void AnEmptyGroupForFilesCountsAsAPane()
    {
        var layout = OwnerLayout(DockNode.Group([], editorHome: true));
        var before = GroupFrames(layout);
        var under = Line(layout, above: true, PaneKind.Terminal);
        var stretch = layout.Stretch(under, new Point(400, 593), DockSize)!.Value;
        Assert.Equal(new DockStretch(under, 281, 658, 0), stretch);
        var own = layout.Isolate(stretch, DockSize);
        Assert.Equal("row(column(explorer, gitGraph), column(empty, terminal), column(editor:b, claude), webview)", layout.Root.Outline);
        Assert.Equal(0, Furthest(before, GroupFrames(layout)));
        Assert.Equal("column(empty, terminal)", layout.Node(own.SplitId)!.Outline);
    }

    [Fact]
    public void AStretchBetweenRowsThatHoldRowsThePartsJoinTheirBand()
    {
        // Level lines either side of the line beside the Explorer.
        var layout = OwnerLayout();
        ParentOf(layout, PaneKind.Explorer).Fractions = DockLayout.Fractions([593, 254]);
        var before = GroupFrames(layout);
        var beside = Line(layout, above: false, PaneKind.Editor, "a");
        var stretch = layout.Stretch(beside, new Point(280, 100), DockSize)!.Value;
        Assert.Equal(new DockStretch(beside, 0, 593, 0), stretch);
        var own = layout.Isolate(stretch, DockSize);
        Assert.Equal("row(column(row(explorer, editor:a, editor:b), row(gitGraph, terminal, claude)), webview)", layout.Root.Outline);
        Assert.Equal(0, Furthest(before, GroupFrames(layout)));
        Assert.Equal("row(explorer, editor:a, editor:b)", layout.Node(own.SplitId)!.Outline);
        Assert.Equal(0, own.Index);
    }

    // ----- Moving a line -----

    [Fact]
    public void OnlyThePanesAtTheLineChange()
    {
        var layout = OwnerLayout();
        var before = OwnerLayout();
        var beside = Line(layout, above: false, PaneKind.Editor, "a");
        Assert.Equal(280, layout.Position(beside, DockSize));
        layout.Move(beside, 320, DockSize);
        Assert.Equal(new Rect(0, 0, 320, 424), Frame(layout, PaneKind.Explorer));
        Assert.Equal(new Rect(0, 425, 320, 423), Frame(layout, PaneKind.GitGraph));
        Assert.Equal(new Rect(321, 0, 337, 593), Frame(layout, PaneKind.Editor, "a"));
        Assert.Equal(new Rect(321, 594, 337, 254), Frame(layout, PaneKind.Terminal));
        foreach (var (kind, id) in new (PaneKind, string?)[] { (PaneKind.Editor, "b"), (PaneKind.Claude, null), (PaneKind.Webview, null) })
        {
            Assert.Equal(Frame(before, kind, id), Frame(layout, kind, id));
        }
    }

    [Fact]
    public void TheLineStopsWhenAPaneAtItIsAtItsSmallest()
    {
        var layout = OwnerLayout();
        var beside = Line(layout, above: false, PaneKind.Editor, "a");
        Assert.Equal((70, 587), layout.Limits(beside, DockSize));
        Assert.Equal(70, layout.Settle(beside, 10, DockSize));
        Assert.Equal(587, layout.Settle(beside, 900, DockSize));
        Assert.Equal(300, layout.Settle(beside, 300.4, DockSize));
    }

    [Fact]
    public void APaneAlreadyTooSmallIsNotMadeSmaller()
    {
        var narrow = new Size(300, 848);
        var layout = OwnerLayout();
        var beside = Line(layout, above: false, PaneKind.Editor, "a");
        Assert.Equal(60, Frame(layout, PaneKind.Explorer, size: narrow).Width);
        Assert.Equal(80, Frame(layout, PaneKind.Editor, "a", narrow).Width);
        Assert.Equal((60, 70), layout.Limits(beside, narrow));
        layout.Move(beside, layout.Settle(beside, 200, narrow)!.Value, narrow);
        Assert.Equal(70, Frame(layout, PaneKind.Editor, "a", narrow).Width);
        static IEnumerable<double> All(DockNode node) => node.Fractions.Concat(node.Children.SelectMany(All));
        Assert.All(All(layout.Root), fraction => Assert.True(fraction > 0 && double.IsFinite(fraction)));
    }

    [Fact]
    public void ALineSnapsLevelWithTheLineAcross()
    {
        var layout = OwnerLayout();
        var under = Line(layout, above: true, PaneKind.GitGraph);
        Assert.Equal(424, layout.Position(under, DockSize));
        Assert.Equal([593], layout.Snaps(under, DockSize));
        Assert.Equal(593, layout.Settle(under, 589, DockSize));
        Assert.Equal(593, layout.Settle(under, 599, DockSize));
        Assert.Equal(586, layout.Settle(under, 586, DockSize));
    }

    [Fact]
    public void LevelLinesMakeACrossingAndEachStretchThenMovesAlone()
    {
        var layout = OwnerLayout();
        layout.Move(Line(layout, above: true, PaneKind.GitGraph), 593, DockSize);
        Assert.Equal(new Rect(0, 594, 280, 254), Frame(layout, PaneKind.GitGraph));
        var beside = Line(layout, above: false, PaneKind.Editor, "a");
        var stretch = layout.Stretch(beside, new Point(280, 100), DockSize)!.Value;
        Assert.Equal(new DockStretch(beside, 0, 593, 0), stretch);
        var own = layout.Isolate(stretch, DockSize);
        layout.Move(own, 240, DockSize);
        Assert.Equal(new Rect(0, 0, 240, 593), Frame(layout, PaneKind.Explorer));
        Assert.Equal(new Rect(241, 0, 417, 593), Frame(layout, PaneKind.Editor, "a"));
        Assert.Equal(new Rect(659, 0, 377, 593), Frame(layout, PaneKind.Editor, "b"));
        Assert.Equal(new Rect(0, 594, 280, 254), Frame(layout, PaneKind.GitGraph));
        Assert.Equal(new Rect(281, 594, 377, 254), Frame(layout, PaneKind.Terminal));
    }

    [Fact]
    public void AStaggeredStretchSnapsBackLevel()
    {
        var layout = OwnerLayout();
        var under = Line(layout, above: true, PaneKind.Terminal);
        var own = layout.Isolate(layout.Stretch(under, new Point(900, 593), DockSize)!.Value, DockSize);
        layout.Move(own, 500, DockSize);
        Assert.Equal(new Rect(659, 0, 377, 500), Frame(layout, PaneKind.Editor, "b"));
        Assert.Equal(new Rect(659, 501, 377, 347), Frame(layout, PaneKind.Claude));
        Assert.Equal(new Rect(281, 594, 377, 254), Frame(layout, PaneKind.Terminal));
        Assert.Contains(593, layout.Snaps(own, DockSize));
        Assert.Equal(593, layout.Settle(own, 590, DockSize));
    }

    [Fact]
    public void ALineThatIsNotThereDoesNotMove()
    {
        var layout = OwnerLayout();
        var before = GroupFrames(layout);
        var none = new DockLine("no such split", 0);
        Assert.Null(layout.Position(none, DockSize));
        Assert.Null(layout.Limits(none, DockSize));
        Assert.Null(layout.Settle(none, 100, DockSize));
        Assert.Empty(layout.Snaps(none, DockSize));
        layout.Move(none, 100, DockSize);
        Assert.Equal(0, Furthest(before, GroupFrames(layout)));
    }

    [Fact]
    public void AResizedLayoutIsReadBackAsItWasSaved()
    {
        var layout = OwnerLayout();
        layout.Move(Line(layout, above: true, PaneKind.GitGraph), 593, DockSize);
        var beside = Line(layout, above: false, PaneKind.Editor, "a");
        var own = layout.Isolate(layout.Stretch(beside, new Point(280, 100), DockSize)!.Value, DockSize);
        layout.Move(own, 240, DockSize);
        var again = new DockLayout(layout.Root.Copy());
        Assert.Equal(layout.Root.Outline, again.Root.Outline);
        Assert.Equal(0, Furthest(GroupFrames(layout), GroupFrames(again)));
    }
}
