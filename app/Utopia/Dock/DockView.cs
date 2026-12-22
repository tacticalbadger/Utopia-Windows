using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Utopia;

// ----- Splitter -----

/// <summary>Lays views out in a row or a column, sized by fractions, with draggable dividers.</summary>
internal sealed class SplitView : Panel
{
    private readonly bool vertical;
    private readonly List<FrameworkElement> panes;
    private readonly List<DividerHandle> handles = [];
    private double[] fractions;

    public Action<double[]>? OnChange;
    public double Minimum { get; set; } = DockLayout.MinimumPane;

    public SplitView(bool vertical, List<FrameworkElement> views, IReadOnlyList<double> fractions)
    {
        this.vertical = vertical;
        panes = views;
        this.fractions = fractions.Count == views.Count
            ? [.. fractions]
            : [.. Enumerable.Repeat(1.0 / Math.Max(views.Count, 1), views.Count)];
        foreach (var view in views) Children.Add(view);
        for (var i = 0; i < Math.Max(views.Count - 1, 0); i++)
        {
            var handle = new DividerHandle(this, i, vertical);
            handles.Add(handle);
            Children.Add(handle);
        }
    }

    public bool Vertical => vertical;

    /// <summary>The handle on the line after the pane with this index.</summary>
    internal DividerHandle? Handle(int index) => index >= 0 && index < handles.Count ? handles[index] : null;

    private double Length(Size size) => vertical ? size.Height : size.Width;

    /// <summary>
    /// Where each pane starts and how long it is, along the split. The same
    /// arithmetic the layout's own rules use, so that what is drawn and what
    /// a drag decides cannot disagree.
    /// </summary>
    private List<(double Start, double Size)> Places(Size size)
    {
        var places = new List<(double, double)>();
        double position = 0;
        foreach (var extent in DockLayout.Sizes(Length(size), fractions))
        {
            places.Add((position, extent));
            position += extent + DockLayout.Gap;
        }
        return places;
    }

    /// <summary>Shows fractions that a rule of the layout changed.</summary>
    public void SetFractions(IReadOnlyList<double> changed)
    {
        if (changed.Count != panes.Count || changed.SequenceEqual(fractions)) return;
        fractions = [.. changed];
        InvalidateMeasure();
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size available)
    {
        if (double.IsInfinity(available.Width) || double.IsInfinity(available.Height))
        {
            available = new Size(double.IsInfinity(available.Width) ? 800 : available.Width, double.IsInfinity(available.Height) ? 600 : available.Height);
        }
        var places = Places(available);
        for (var i = 0; i < panes.Count; i++)
        {
            panes[i].Measure(vertical ? new Size(available.Width, places[i].Size) : new Size(places[i].Size, available.Height));
        }
        foreach (var handle in handles)
        {
            handle.Measure(vertical ? new Size(available.Width, DividerHandle.Thickness) : new Size(DividerHandle.Thickness, available.Height));
        }
        return available;
    }

    protected override Size ArrangeOverride(Size final)
    {
        var places = Places(final);
        for (var i = 0; i < panes.Count; i++)
        {
            var (start, extent) = places[i];
            panes[i].Arrange(vertical ? new Rect(0, start, final.Width, extent) : new Rect(start, 0, extent, final.Height));
            if (i < handles.Count)
            {
                var edge = start + extent;
                handles[i].Arrange(vertical
                    ? new Rect(0, edge - DividerHandle.Reach, final.Width, DividerHandle.Thickness)
                    : new Rect(edge - DividerHandle.Reach, 0, DividerHandle.Thickness, final.Height));
            }
        }
        return final;
    }

    // ----- Dragging a divider -----

    private double[] initial = [];
    private double dragStart;

    internal void BeginDrag(Point at)
    {
        var total = fractions.Sum();
        initial = [.. fractions.Select(f => f / (total > 0 ? total : 1))];
        dragStart = vertical ? at.Y : at.X;
    }

    internal void Drag(int i, Point at)
    {
        var length = Length(RenderSize);
        if (length <= 0 || initial.Length != fractions.Length) return;
        var pair = initial[i] + initial[i + 1];
        var floor = Math.Min(Minimum / length, pair / 2);
        var delta = ((vertical ? at.Y : at.X) - dragStart) / length;
        var first = Math.Min(Math.Max(initial[i] + delta, floor), pair - floor);
        var next = (double[])initial.Clone();
        next[i] = first;
        next[i + 1] = pair - first;
        fractions = next;
        InvalidateMeasure();
        InvalidateArrange();
    }

    internal void EndDrag() => OnChange?.Invoke(fractions);
}

internal sealed class DividerHandle : FrameworkElement
{
    /// <summary>How far a handle reaches either side of its line, and so how wide it is: the line is a point across.</summary>
    public const double Reach = 3;
    public const double Thickness = Reach + DockLayout.Gap + Reach;

    internal SplitView Split { get; }
    internal int Index { get; }
    private readonly bool vertical;
    private bool dragging;
    /// <summary>
    /// The part of the line a drag with Alt would move by itself, drawn in the
    /// accent colour while Alt is held with the pointer here, and while that
    /// drag lasts.
    /// </summary>
    private Rect? highlight;
    /// <summary>The window whose keys are watched while the pointer rests here.</summary>
    private Window? watched;

    public DividerHandle(SplitView split, int index, bool vertical)
    {
        Split = split;
        Index = index;
        this.vertical = vertical;
        Cursor = vertical ? Cursors.SizeNS : Cursors.SizeWE;
        Panel.SetZIndex(this, 5);
        Notices.ThemeChanged += InvalidateVisual;
        Unloaded += (_, _) =>
        {
            Notices.ThemeChanged -= InvalidateVisual;
            StopWatching();
        };
    }

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override void OnRender(DrawingContext dc)
    {
        var line = vertical
            ? new Rect(0, Math.Floor(ActualHeight / 2), ActualWidth, 1)
            : new Rect(Math.Floor(ActualWidth / 2), 0, 1, ActualHeight);
        dc.DrawRectangle(T.B(K.Border), null, line);
        // Beside a page of an extension's, which is a window of its own that
        // nothing here can draw over, only the line itself shows the colour.
        if (highlight is { } lit) dc.DrawRectangle(T.B(K.Accent), null, lit);
    }

    // ----- The stretch a drag with Alt would move -----

    private DockView? Dock
    {
        get
        {
            for (var at = Ui.ParentOf(this); at is not null; at = Ui.ParentOf(at))
            {
                if (at is DockView dock) return dock;
            }
            return null;
        }
    }

    /// <summary>Shows a part of this line in the accent colour, measured from the handle's own corner, or with null stops showing one.</summary>
    internal void Light(Rect? part)
    {
        if (highlight == part) return;
        highlight = part;
        InvalidateVisual();
    }

    private void PointerMoved()
    {
        if (dragging || Dock is not { } dock) return;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) dock.ShowStretch(this, Mouse.GetPosition(dock));
        else dock.ShowStretch(null, default);
    }

    protected override void OnMouseEnter(MouseEventArgs e)
    {
        // The keyboard's events go to whatever has the keyboard, so Alt going
        // down or up while the pointer rests here is watched for separately.
        if (watched is null && Window.GetWindow(this) is { } window)
        {
            watched = window;
            window.PreviewKeyDown += KeyChanged;
            window.PreviewKeyUp += KeyChanged;
        }
        PointerMoved();
    }

    protected override void OnMouseLeave(MouseEventArgs e) => StopWatching();

    private void KeyChanged(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is not (Key.LeftAlt or Key.RightAlt)) return;
        var shown = highlight is not null;
        PointerMoved();
        // Letting go of Alt by itself calls up the window's menu, and the
        // next key would go to it. Here it only ends a look at a stretch.
        if (e.IsUp && shown) e.Handled = true;
    }

    private void StopWatching()
    {
        if (watched is not null)
        {
            watched.PreviewKeyDown -= KeyChanged;
            watched.PreviewKeyUp -= KeyChanged;
            watched = null;
        }
        if (highlight is not null) Dock?.ShowStretch(null, default);
        Light(null);
    }

    // ----- Dragging -----

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        // With Alt held the dock carries the drag out, because it may regroup
        // the panes and replace this handle and its split.
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt) && Dock is { } dock && dock.LineOf(this) is { } line
            && dock.BeginIndividualDrag(line, e.GetPosition(dock)))
        {
            return;
        }
        dragging = true;
        Split.BeginDrag(e.GetPosition(Split));
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging) Split.Drag(Index, e.GetPosition(Split));
        else PointerMoved();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        ReleaseMouseCapture();
        Split.EndDrag();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        if (!dragging) return;
        dragging = false;
        Split.EndDrag();
    }
}

// ----- Dock host -----

/// <summary>What the dock asks of the workspace that owns its panes.</summary>
internal interface IDockHost
{
    FrameworkElement PaneView(PaneRef pane);
    string PaneTitle(PaneRef pane);
    bool PaneIsDirty(PaneRef pane);
    /// <summary>A picture of the pane's own for its tab, in place of the symbol for its kind.</summary>
    ImageSource? PaneIcon(PaneRef pane);
    void PaneDidShow(PaneRef pane);
    void FocusPane(PaneRef pane);
    void RequestClose(IReadOnlyList<PaneRef> panes);
    void DockChanged();
    void AddTabMenuItems(PaneRef pane, ContextMenu menu);
    /// <summary>Adds what extensions offer to open, to a menu that was opened in a group.</summary>
    void AddExtensionItems(ContextMenu menu, DockView dock, DockNode group);
    /// <summary>The user clicked in one of a dock's groups.</summary>
    void GroupUsed();
    /// <summary>A pane drag is starting: every dock of the workspace shows where it could land.</summary>
    void BeginPaneDrag();
    /// <summary>The drag ended at a point on screen; <paramref name="dropped"/> says whether a dock took the pane.</summary>
    void EndPaneDrag(PaneRef pane, DockView source, Point screenPoint, bool dropped);
    /// <summary>A pane was dropped into a different dock from the one it came from.</summary>
    void PaneMoved(DockView source, DockView target);
    void MoveToNewWindow(PaneRef pane);
    /// <summary>Every dock a dragged pane may land in: the main window's, and each pane window's.</summary>
    IReadOnlyList<DockView> Docks { get; }
}

/// <summary>The pane being dragged, while a drag is under way.</summary>
internal static class DockDrag
{
    public static PaneRef? Pane;
    public static string? SourceGroupId;
    public static DockView? Dock;
    public static bool Dropped;
}

internal abstract record DropTarget
{
    public sealed record Center(string GroupId) : DropTarget;
    public sealed record Tab(string GroupId, int Index) : DropTarget;
    public sealed record GroupEdge(string GroupId, DockEdge Edge) : DropTarget;
    public sealed record RootEdge(DockEdge Edge) : DropTarget;
}

// ----- Dock view -----

internal sealed class DockView : Grid
{
    public DockLayout Model { get; }
    public IDockHost? Host { get; set; }
    public Dictionary<string, DockGroupView> GroupViews { get; private set; } = [];
    /// <summary>The view of each split, by its node's id.</summary>
    public Dictionary<string, SplitView> SplitViews { get; private set; } = [];
    public string? ActiveGroupId { get; set; }

    private FrameworkElement? rootView;
    private DockDropOverlay? overlay;
    /// <summary>The handle showing the stretch a drag with Alt would move.</summary>
    private DividerHandle? lit;

    /// <summary>Whether the stretch a drag with Alt would move is being shown on some line.</summary>
    internal bool ShowsStretch => lit is not null;

    public DockView(DockLayout model)
    {
        Model = model;
        ClipToBounds = true;
        Themed.Follow(this, () => Background = T.B(K.Bg));
    }

    // ----- Building -----

    /// <summary>
    /// Rebuilds the views from the layout tree. Pane views themselves are
    /// kept by the host and simply moved to their new place.
    /// </summary>
    public void Rebuild()
    {
        // The pane views leave the groups that are going away, so that the
        // new groups can take them.
        foreach (var group in GroupViews.Values) group.Release();
        if (rootView is not null) Children.Remove(rootView);
        GroupViews = [];
        SplitViews = [];
        lit = null;
        var view = Build(Model.Root);
        Children.Insert(0, view);
        rootView = view;
        foreach (var group in GroupViews.Values) group.ShowActive();
        if (ActiveGroupId is null || !GroupViews.ContainsKey(ActiveGroupId))
        {
            ActiveGroupId = Model.EditorHome().Id;
        }
    }

    private FrameworkElement Build(DockNode node)
    {
        if (!node.IsSplit)
        {
            var view = new DockGroupView(node, this);
            GroupViews[node.Id] = view;
            return view;
        }
        var split = new SplitView(node.Vertical, [.. node.Children.Select(Build)], node.Fractions);
        SplitViews[node.Id] = split;
        split.OnChange = fractions =>
        {
            node.Fractions = [.. fractions];
            Host?.DockChanged();
        };
        return split;
    }

    public void RefreshTabs()
    {
        foreach (var group in GroupViews.Values) group.TabBar.Refresh();
    }

    public void ApplyTheme()
    {
        foreach (var group in GroupViews.Values) group.ApplyTheme();
    }

    // ----- Resizing one pane at a time -----

    private DividerHandle? HandleAt(Point point) =>
        rootView is null ? null : VisualTreeHelper.HitTest(this, point)?.VisualHit as DividerHandle;

    /// <summary>The line a handle is on.</summary>
    internal DockLine? LineOf(DividerHandle handle)
    {
        foreach (var (id, view) in SplitViews)
        {
            if (ReferenceEquals(view, handle.Split)) return new DockLine(id, handle.Index);
        }
        return null;
    }

    /// <summary>The line whose handle is at a point of the dock.</summary>
    public DockLine? LineAt(Point point) => HandleAt(point) is { } handle ? LineOf(handle) : null;

    /// <summary>
    /// The stretch of a line that a drag with Alt at a point of the dock would
    /// move by itself, as a bar three points thick over the line. Null away
    /// from a line.
    /// </summary>
    public Rect? StretchRect(Point point)
    {
        var size = RenderSize;
        if (LineAt(point) is not { } line || Model.Node(line.SplitId) is not { } split
            || Model.Stretch(line, point, size) is not { } stretch || Model.Position(line, size) is not { } at)
        {
            return null;
        }
        var length = Math.Max(0, stretch.To - stretch.From);
        return split.Vertical ? new Rect(stretch.From, at - 1, length, 3) : new Rect(at - 1, stretch.From, 3, length);
    }

    /// <summary>Shows that stretch on its line, as holding Alt with the pointer there does.</summary>
    public void ShowStretch(Point point) => ShowStretch(HandleAt(point), point);

    /// <summary>
    /// Shows, on a handle, the stretch of its line that a drag with Alt at a
    /// point would move by itself; with no handle, stops showing one.
    /// </summary>
    internal void ShowStretch(DividerHandle? handle, Point point)
    {
        if (handle is not null && LineOf(handle) is { } line) LightStretch(line, point);
        else Light(null, null);
    }

    private void LightStretch(DockLine line, Point point)
    {
        var size = RenderSize;
        if (!SplitViews.TryGetValue(line.SplitId, out var view) || view.Handle(line.Index) is not { } handle
            || Model.Node(line.SplitId) is not { } split || Model.Stretch(line, point, size) is not { } stretch
            || !Model.Frames(size).TryGetValue(split.Id, out var frame))
        {
            Light(null, null);
            return;
        }
        // A handle is as long as its split is wide, with its line down the
        // middle, so the bar is placed from the layout's own arithmetic and
        // is right even before the views have been laid out again.
        var length = Math.Max(0, stretch.To - stretch.From);
        Light(handle, split.Vertical
            ? new Rect(stretch.From - frame.Left, DividerHandle.Reach - 1, length, 3)
            : new Rect(DividerHandle.Reach - 1, stretch.From - frame.Top, 3, length));
    }

    private void Light(DividerHandle? handle, Rect? part)
    {
        if (lit is not null && !ReferenceEquals(lit, handle)) lit.Light(null);
        lit = part is null ? null : handle;
        handle?.Light(part);
    }

    /// <summary>A drag with Alt held, from the press to letting go.</summary>
    private sealed class LineDrag
    {
        public required DockStretch Stretch;
        public required bool Vertical;
        public required Point Start;
        /// <summary>The dock's size when the drag began: the layout's rules are asked about that size throughout.</summary>
        public required Size Size;
        /// <summary>The line being moved, once the drag has begun in earnest and the stretch is a line of its own.</summary>
        public DockLine? Own;
        /// <summary>Where that line was then.</summary>
        public double Origin;
    }

    private LineDrag? lineDrag;

    /// <summary>
    /// A drag with Alt held begins. Only the panes that touch the stretch of
    /// the line under the pointer will change size: the stretch is made a line
    /// of its own, and the panes beyond it keep their sizes. The dock follows
    /// the mouse itself, because regrouping replaces the views the press was in.
    /// </summary>
    internal bool BeginIndividualDrag(DockLine line, Point start, bool follow = true)
    {
        if (lineDrag is not null || Model.Node(line.SplitId) is not { } split) return false;
        var size = RenderSize;
        if (Model.Stretch(line, start, size) is not { } stretch) return false;
        lineDrag = new LineDrag { Stretch = stretch, Vertical = split.Vertical, Start = start, Size = size };
        if (follow)
        {
            Cursor = split.Vertical ? Cursors.SizeNS : Cursors.SizeWE;
            if (!CaptureMouse())
            {
                EndIndividualDrag();
                return false;
            }
        }
        return true;
    }

    internal void ContinueIndividualDrag(Point now)
    {
        if (lineDrag is not { } drag) return;
        var moved = drag.Vertical ? now.Y - drag.Start.Y : now.X - drag.Start.X;
        if (drag.Own is null)
        {
            // Nothing is regrouped by a click, only by a drag that has begun.
            if (Math.Abs(moved) < 2) return;
            var line = Model.Isolate(drag.Stretch, drag.Size);
            if (drag.Stretch.Band is not null) RebuildDuringDrag();
            if (Model.Position(line, drag.Size) is not { } at)
            {
                EndIndividualDrag();
                return;
            }
            drag.Own = line;
            drag.Origin = at;
        }
        if (drag.Own is not { } own || Model.Settle(own, drag.Origin + moved, drag.Size) is not { } target) return;
        Model.Move(own, target, drag.Size);
        foreach (var (id, view) in SplitViews)
        {
            if (Model.Node(id) is { } node) view.SetFractions(node.Fractions);
        }
        LightStretch(own, now);
    }

    internal void EndIndividualDrag()
    {
        if (lineDrag is not { } drag) return;
        lineDrag = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        ClearValue(CursorProperty);
        Light(null, null);
        if (drag.Own is not null) Host?.DockChanged();
    }

    /// <summary>
    /// Rebuilds the views while the mouse is still down on one of them. The
    /// keyboard stays with whatever had it.
    /// </summary>
    private void RebuildDuringDrag()
    {
        var focused = Keyboard.FocusedElement as UIElement;
        Rebuild();
        if (focused is not null && !ReferenceEquals(Keyboard.FocusedElement, focused) && focused.IsVisible) focused.Focus();
    }

    /// <summary>
    /// A drag of the line at a point, as a hand makes one: the press, halfway,
    /// the far point, letting go. For a scripted run, which must not touch the
    /// real pointer. False when no line is there.
    /// </summary>
    internal bool DragLine(Point from, Point to, bool alt)
    {
        if (HandleAt(from) is not { } handle) return false;
        var halfway = new Point((from.X + to.X) / 2, (from.Y + to.Y) / 2);
        if (alt)
        {
            if (LineOf(handle) is not { } line || !BeginIndividualDrag(line, from, follow: false)) return false;
            ContinueIndividualDrag(halfway);
            ContinueIndividualDrag(to);
            EndIndividualDrag();
        }
        else
        {
            var split = handle.Split;
            split.BeginDrag(TranslatePoint(from, split));
            split.Drag(handle.Index, TranslatePoint(halfway, split));
            split.Drag(handle.Index, TranslatePoint(to, split));
            split.EndDrag();
        }
        return true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (lineDrag is not null) ContinueIndividualDrag(e.GetPosition(this));
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (lineDrag is null) return;
        EndIndividualDrag();
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        EndIndividualDrag();
    }

    // ----- Panes -----

    public DockNode? ActiveGroup => Model.GroupWithId(ActiveGroupId) ?? Model.Groups.FirstOrDefault();

    public PaneRef? ActivePane => ActiveGroup?.ActiveTab;

    /// <summary>Brings a pane that is already in the layout to the front.</summary>
    public void Activate(PaneRef pane, bool focus = true)
    {
        if (Model.GroupContaining(pane) is not { } group) return;
        var index = group.Tabs.IndexOf(pane);
        var changed = group.Active != index;
        group.Active = index;
        ActiveGroupId = group.Id;
        if (GroupViews.TryGetValue(group.Id, out var view))
        {
            if (changed || view.ShownRef != pane) view.ShowActive(); else view.TabBar.Refresh();
        }
        foreach (var other in GroupViews.Values) other.TabBar.Redraw();
        if (focus) Host?.FocusPane(pane);
        if (changed) Host?.DockChanged();
    }

    /// <summary>Adds a pane to a group (the active one by default) and shows it.</summary>
    public void Open(PaneRef pane, DockNode? group = null, bool focus = true)
    {
        if (Model.Contains(pane))
        {
            Activate(pane, focus);
            return;
        }
        var target = group ?? ActiveGroup ?? Model.EditorHome();
        Model.Add(pane, target);
        ActiveGroupId = target.Id;
        if (GroupViews.TryGetValue(target.Id, out var view))
        {
            view.TabBar.Rebuild();
            view.ShowActive();
        }
        else
        {
            Rebuild();
        }
        if (focus) Host?.FocusPane(pane);
        Host?.DockChanged();
    }

    /// <summary>Opens a pane in a new group to the right of another.</summary>
    public void OpenBeside(PaneRef pane, DockNode group, bool focus)
    {
        Model.Split(group.Id, DockEdge.Right, pane);
        if (focus) ActiveGroupId = Model.GroupContaining(pane)?.Id;
        Rebuild();
        if (focus) Host?.FocusPane(pane);
        Host?.DockChanged();
    }

    /// <summary>Removes a pane from the layout. The host disposes of the pane itself.</summary>
    public void Remove(PaneRef pane)
    {
        if (!Model.Contains(pane)) return;
        Model.Remove(pane);
        Rebuild();
        Host?.DockChanged();
        if (ActivePane is { } next) Host?.FocusPane(next);
    }

    /// <summary>Moves the active pane into a new group beside its current one.</summary>
    public void SplitActive(DockEdge edge)
    {
        if (ActiveGroup is not { } group || group.ActiveTab is not { } pane || group.Tabs.Count <= 1) return;
        Model.Split(group.Id, edge, pane);
        ActiveGroupId = Model.GroupContaining(pane)?.Id;
        Rebuild();
        Host?.DockChanged();
        Host?.FocusPane(pane);
    }

    public void CycleTab(int delta)
    {
        if (ActiveGroup is not { } group || group.Tabs.Count <= 1) return;
        var next = (group.Active + delta + group.Tabs.Count) % group.Tabs.Count;
        Activate(group.Tabs[next]);
    }

    public void CloseGroup(DockNode node)
    {
        if (node.Tabs.Count > 0) return;
        node.IsEditorHome = false;
        Model.Tidy();
        Rebuild();
        Host?.DockChanged();
    }

    /// <summary>Notes which group the user is working in, from a click inside it.</summary>
    internal void NoteClick(DockGroupView group)
    {
        if (ActiveGroupId == group.Node.Id) return;
        ActiveGroupId = group.Node.Id;
        foreach (var view in GroupViews.Values) view.TabBar.Redraw();
    }

    // ----- Drag and drop -----

    public void BeginDrag()
    {
        if (overlay is not null) return;
        overlay = new DockDropOverlay();
        Panel.SetZIndex(overlay, 100);
        Children.Add(overlay);
        Overlays.Begin();
    }

    public void EndDrag()
    {
        if (overlay is null) return;
        Children.Remove(overlay);
        overlay = null;
        Overlays.End();
    }

    /// <summary>Shows where the dragged pane would land if it were let go at a point, or nothing.</summary>
    public DropTarget? Hover(Point? at)
    {
        if (overlay is null) return null;
        if (at is not { } p || DropTargetAt(p) is not { } found)
        {
            overlay.Highlight = null;
            return null;
        }
        overlay.Highlight = found.Where;
        return found.Target;
    }

    private Rect FrameOf(FrameworkElement view)
    {
        var origin = view.TranslatePoint(new Point(0, 0), this);
        return new Rect(origin, view.RenderSize);
    }

    public (DropTarget Target, Rect Where)? DropTargetAt(Point p)
    {
        if (DockDrag.Pane is null) return null;
        var b = new Rect(RenderSize);
        var all = Model.Groups;
        // Docking the only pane of this dock against its own edge would change nothing.
        var lonePane = ReferenceEquals(DockDrag.Dock, this) && all.Count == 1 && all[0].Tabs.Count == 1;
        const double band = 16;
        if (!lonePane)
        {
            const double share = 0.24;
            if (p.X < band) return (new DropTarget.RootEdge(DockEdge.Left), new Rect(0, 0, b.Width * share, b.Height));
            if (p.X > b.Width - band) return (new DropTarget.RootEdge(DockEdge.Right), new Rect(b.Width * (1 - share), 0, b.Width * share, b.Height));
            if (p.Y > b.Height - band) return (new DropTarget.RootEdge(DockEdge.Bottom), new Rect(0, b.Height * (1 - share), b.Width, b.Height * share));
            if (p.Y < 5) return (new DropTarget.RootEdge(DockEdge.Top), new Rect(0, 0, b.Width, b.Height * share));
        }
        foreach (var (id, view) in GroupViews)
        {
            var f = FrameOf(view);
            if (!f.Contains(p)) continue;
            var node = view.Node;
            var fromHere = node.Id == DockDrag.SourceGroupId && ReferenceEquals(DockDrag.Dock, this);
            var onlyTab = fromHere && node.Tabs.Count == 1;
            var bar = FrameOf(view.TabBar);
            if (bar.Contains(p))
            {
                if (onlyTab) return null;
                var index = view.TabBar.InsertionIndex(TranslatePoint(p, view.TabBar));
                var x = view.TabBar.InsertionX(index);
                return (new DropTarget.Tab(id, index), new Rect(bar.Left + x - 1.5, bar.Top + 3, 3, Math.Max(0, bar.Height - 6)));
            }
            var rx = (p.X - f.Left) / Math.Max(f.Width, 1);
            var ry = (p.Y - f.Top) / Math.Max(f.Height, 1);
            (DockEdge Edge, double Near)[] edges = [(DockEdge.Left, rx), (DockEdge.Right, 1 - rx), (DockEdge.Top, ry), (DockEdge.Bottom, 1 - ry)];
            var nearest = edges.MinBy(edge => edge.Near);
            if (nearest.Near < 0.26)
            {
                if (onlyTab) return null;
                var r = f;
                switch (nearest.Edge)
                {
                    case DockEdge.Left: r.Width = f.Width / 2; break;
                    case DockEdge.Right: r.X = f.Left + f.Width / 2; r.Width = f.Width / 2; break;
                    case DockEdge.Top: r.Height = f.Height / 2; break;
                    case DockEdge.Bottom: r.Y = f.Top + f.Height / 2; r.Height = f.Height / 2; break;
                }
                return (new DropTarget.GroupEdge(id, nearest.Edge), r);
            }
            return fromHere ? null : (new DropTarget.Center(id), f);
        }
        return null;
    }

    public void PerformDrop(DropTarget target)
    {
        if (DockDrag.Pane is not { } pane) return;
        // A pane arriving from another window leaves that window's layout first.
        var source = DockDrag.Dock;
        var fromElsewhere = source is not null && !ReferenceEquals(source, this);
        if (fromElsewhere && source!.Model.Contains(pane))
        {
            source.Model.Remove(pane);
            source.Rebuild();
        }
        DockDrag.Dropped = true;
        switch (target)
        {
            case DropTarget.Center center: Model.Move(pane, center.GroupId); break;
            case DropTarget.Tab tab: Model.Move(pane, tab.GroupId, tab.Index); break;
            case DropTarget.GroupEdge edge: Model.Split(edge.GroupId, edge.Edge, pane); break;
            case DropTarget.RootEdge root: Model.DockAtRoot(root.Edge, pane); break;
        }
        // A pane from another window is not in this layout yet when its
        // target was that window's own group; make sure it lands somewhere.
        if (!Model.Contains(pane)) Model.Add(pane, Model.EditorHome());
        Model.Tidy();
        ActiveGroupId = Model.GroupContaining(pane)?.Id;
        Rebuild();
        Host?.DockChanged();
        Host?.FocusPane(pane);
        if (fromElsewhere) Host?.PaneMoved(source!, this);
    }

    /// <summary>The window this dock is in.</summary>
    public Window? Window => System.Windows.Window.GetWindow(this);
}

// ----- Drop overlay -----

/// <summary>Sits over the whole dock while a pane is dragged, showing where it would land.</summary>
internal sealed class DockDropOverlay : FrameworkElement
{
    private Rect? highlight;

    public DockDropOverlay()
    {
        IsHitTestVisible = false;
    }

    public Rect? Highlight
    {
        get => highlight;
        set
        {
            if (highlight == value) return;
            highlight = value;
            InvalidateVisual();
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (highlight is not { } area) return;
        var accent = T.Of(K.Accent);
        var inner = new Rect(area.X + 1.5, area.Y + 1.5, Math.Max(0, area.Width - 3), Math.Max(0, area.Height - 3));
        dc.DrawRoundedRectangle(accent.WithAlpha(0.22).Brush(), accent.WithAlpha(0.9).Pen(1.5), inner, 5, 5);
    }
}

// ----- Group -----

/// <summary>One group of panes: a tab bar and the active pane beneath it.</summary>
internal sealed class DockGroupView : Grid
{
    public const double TabHeight = 30;

    public DockNode Node { get; }
    public DockView Dock { get; }
    public DockTabBar TabBar { get; }
    public PaneRef? ShownRef { get; private set; }

    private readonly Grid content = new();
    private readonly TextBlock placeholder;
    private FrameworkElement? shown;

    public DockGroupView(DockNode node, DockView dock)
    {
        Node = node;
        Dock = dock;
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(TabHeight) });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        TabBar = new DockTabBar(this);
        SetRow(TabBar, 0);
        SetRow(content, 1);
        content.ClipToBounds = true;
        placeholder = new TextBlock
        {
            FontFamily = Ui.Font,
            FontSize = 12,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(16),
        };
        content.Children.Add(placeholder);
        Children.Add(content);
        Children.Add(TabBar);
        TabBar.Rebuild();
        ApplyTheme();
        // The menu for a right-click where the pane has no menu of its own.
        content.ContextMenu = new ContextMenu();
        content.ContextMenuOpening += (_, e) =>
        {
            // The word of a menu about to open goes on up from the view it is for.
            for (var at = e.OriginalSource as DependencyObject; at is not null && !ReferenceEquals(at, content); at = Ui.ParentOf(at))
            {
                if (at is FrameworkElement { ContextMenu: not null }) return;
            }
            content.ContextMenu = MakeMenu();
        };
        Notices.ThemeChanged += ApplyTheme;
        Unloaded += (_, _) => Notices.ThemeChanged -= ApplyTheme;
        Loaded += (_, _) =>
        {
            Notices.ThemeChanged -= ApplyTheme;
            Notices.ThemeChanged += ApplyTheme;
        };
    }

    // A click anywhere in the group tells the dock which of its groups the user is working in.
    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        NoteUse();
        base.OnPreviewMouseDown(e);
    }

    /// <summary>The user is working in this group.</summary>
    internal void NoteUse()
    {
        Dock.NoteClick(this);
        Dock.Host?.GroupUsed();
    }

    /// <summary>What every pane offers: to split the group, and what extensions have to open.</summary>
    internal ContextMenu MakeMenu()
    {
        Dock.ActiveGroupId = Node.Id;
        var many = Node.Tabs.Count > 1;
        var menu = Make.Menu(
            Make.Item("Split Right", () => Dock.SplitActive(DockEdge.Right), enabled: many),
            Make.Item("Split Down", () => Dock.SplitActive(DockEdge.Bottom), enabled: many));
        AddExtensionItems(menu);
        return menu;
    }

    internal void AddExtensionItems(ContextMenu menu) => Dock.Host?.AddExtensionItems(menu, Dock, Node);

    public void ApplyTheme()
    {
        content.Background = T.B(K.Bg);
        placeholder.Foreground = T.B(K.Muted);
        placeholder.Text = Node.IsEditorHome
            ? "No file open\nCtrl+P opens a file · Ctrl+R switches workspace"
            : "Drop a pane here";
        TabBar.Redraw();
    }

    /// <summary>Shows the group's active pane, moving its view here from wherever it was.</summary>
    public void ShowActive()
    {
        var pane = Node.ActiveTab;
        if (pane is { } wanted && Dock.Host is { } host)
        {
            var view = host.PaneView(wanted);
            if (!ReferenceEquals(view, shown) || !ReferenceEquals(view.Parent, content))
            {
                if (shown is not null && ReferenceEquals(shown.Parent, content)) content.Children.Remove(shown);
                // A view moved to a new parent must leave the old one first.
                Ui.Detach(view);
                content.Children.Add(view);
                shown = view;
            }
            ShownRef = wanted;
            placeholder.Visibility = Visibility.Collapsed;
            host.PaneDidShow(wanted);
        }
        else
        {
            if (shown is not null && ReferenceEquals(shown.Parent, content)) content.Children.Remove(shown);
            shown = null;
            ShownRef = null;
            placeholder.Visibility = Visibility.Visible;
        }
        TabBar.Refresh();
    }

    /// <summary>Lets go of the pane view on show, before this group view is thrown away.</summary>
    public void Release()
    {
        if (shown is not null && ReferenceEquals(shown.Parent, content)) content.Children.Remove(shown);
        shown = null;
    }
}

// ----- Tab bar -----

internal sealed class DockTabBar : Panel
{
    private readonly DockGroupView groupView;
    private List<TabButton> buttons = [];
    private readonly IconButton menuButton;

    public DockTabBar(DockGroupView groupView)
    {
        this.groupView = groupView;
        ClipToBounds = true;
        menuButton = new IconButton(Icons.More, 12, "Group actions") { Tint = () => T.Of(K.TabInactiveFg) };
        menuButton.OnClick = () => ShowGroupMenu(fromButton: true);
        Children.Add(menuButton);
        Background = Brushes.Transparent;
    }

    private DockNode Node => groupView.Node;
    private DockView Dock => groupView.Dock;
    internal DockGroupView GroupView => groupView;

    public void Redraw()
    {
        InvalidateVisual();
        foreach (var button in buttons) button.InvalidateVisual();
        menuButton.InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(T.B(K.TabBarBg), null, new Rect(RenderSize));
        dc.DrawRectangle(T.B(K.Border), null, new Rect(0, ActualHeight - 1, ActualWidth, 1));
    }

    /// <summary>Recreates the tab buttons after tabs were added, removed or reordered.</summary>
    public void Rebuild()
    {
        foreach (var button in buttons) Children.Remove(button);
        buttons = [.. Node.Tabs.Select(pane => new TabButton(pane, this))];
        foreach (var button in buttons) Children.Add(button);
        Refresh();
    }

    /// <summary>Updates titles, unsaved marks and which tab is active.</summary>
    public void Refresh()
    {
        if (!buttons.Select(button => button.Pane).SequenceEqual(Node.Tabs))
        {
            Rebuild();
            return;
        }
        for (var i = 0; i < buttons.Count; i++)
        {
            var button = buttons[i];
            button.Title = Dock.Host?.PaneTitle(button.Pane) ?? button.Pane.DefaultTitle;
            button.IsDirty = Dock.Host?.PaneIsDirty(button.Pane) ?? false;
            button.IsActive = i == Node.Active;
            button.InvalidateVisual();
        }
        InvalidateMeasure();
        InvalidateArrange();
        InvalidateVisual();
    }

    protected override Size MeasureOverride(Size available)
    {
        var width = double.IsInfinity(available.Width) ? 400 : available.Width;
        foreach (UIElement child in Children) child.Measure(new Size(width, DockGroupView.TabHeight));
        return new Size(width, DockGroupView.TabHeight);
    }

    protected override Size ArrangeOverride(Size final)
    {
        menuButton.Arrange(new Rect(Math.Max(0, final.Width - 26), 4, 22, 22));
        var available = Math.Max(0, final.Width - 30);
        var widths = buttons.Select(button => Math.Min(Math.Max(button.NaturalWidth, 72), 210)).ToArray();
        var total = widths.Sum();
        if (total > available && total > 0)
        {
            // When there is not room for every title, the active tab keeps
            // its own and the others share what is left.
            var active = buttons.FindIndex(button => button.IsActive);
            var rest = available;
            var others = total;
            if (active >= 0)
            {
                var natural = widths[active];
                widths[active] = Math.Min(widths[active], Math.Floor(available * 0.62));
                rest -= widths[active];
                others -= natural;
            }
            var scale = others > 0 ? Math.Max(0, rest) / others : 0;
            for (var i = 0; i < widths.Length; i++)
            {
                if (i != active) widths[i] = Math.Max(34, Math.Floor(widths[i] * scale));
            }
        }
        double x = 0;
        for (var i = 0; i < buttons.Count; i++)
        {
            buttons[i].Arrange(new Rect(x, 0, widths[i], Math.Max(0, final.Height - 1)));
            x += widths[i];
        }
        return final;
    }

    private Rect FrameOf(TabButton button)
    {
        var origin = button.TranslatePoint(new Point(0, 0), this);
        return new Rect(origin, button.RenderSize);
    }

    /// <summary>The tab position a drop at <paramref name="p"/> would take.</summary>
    public int InsertionIndex(Point p)
    {
        for (var i = 0; i < buttons.Count; i++)
        {
            var frame = FrameOf(buttons[i]);
            if (p.X < frame.Left + frame.Width / 2) return i;
        }
        return buttons.Count;
    }

    public double InsertionX(int index)
    {
        if (buttons.Count == 0) return 2;
        return index < buttons.Count ? Math.Max(2, FrameOf(buttons[index]).Left) : FrameOf(buttons[^1]).Right;
    }

    internal void Select(PaneRef pane) => Dock.Activate(pane);

    internal void Close(IReadOnlyList<PaneRef> panes) => Dock.Host?.RequestClose(panes);

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        ShowGroupMenu(fromButton: false);
        e.Handled = true;
    }

    private void ShowGroupMenu(bool fromButton)
    {
        var node = Node;
        var dock = Dock;
        var menu = groupView.MakeMenu();
        menu.Items.Add(new Separator());
        menu.Items.Add(Make.Item("Close All Tabs in Group", () => Close([.. node.Tabs]), enabled: node.Tabs.Count > 0));
        if (node.Tabs.Count == 0) menu.Items.Add(Make.Item("Close Empty Group", () => dock.CloseGroup(node)));
        if (fromButton) Make.PopUp(menu, menuButton); else Make.PopUpAtMouse(menu, this);
    }

    internal void ShowTabMenu(PaneRef pane, UIElement over)
    {
        var node = Node;
        var dock = Dock;
        dock.Activate(pane);
        var many = node.Tabs.Count > 1;
        var menu = Make.Menu(
            Make.Item("Close", () => Close([pane])),
            Make.Item("Close Others", () => Close([.. node.Tabs.Where(tab => tab != pane)]), enabled: many),
            Make.Item("Close All", () => Close([.. node.Tabs])),
            null,
            Make.Item("Split Right", () => dock.SplitActive(DockEdge.Right), enabled: many),
            Make.Item("Split Down", () => dock.SplitActive(DockEdge.Bottom), enabled: many),
            Make.Item("Move to New Window", () => dock.Host?.MoveToNewWindow(pane)));
        dock.Host?.AddTabMenuItems(pane, menu);
        groupView.AddExtensionItems(menu);
        Make.PopUpAtMouse(menu, over);
    }
}

// ----- Tab -----

internal sealed class TabButton : FrameworkElement
{
    public PaneRef Pane { get; }
    public string Title;
    public bool IsActive;
    public bool IsDirty;

    private readonly DockTabBar bar;
    private bool hovering;
    private bool closeHover;
    private bool pressed;
    private bool closing;
    private bool dragging;
    private Point start;

    public TabButton(PaneRef pane, DockTabBar bar)
    {
        Pane = pane;
        this.bar = bar;
        Title = pane.DefaultTitle;
        if (pane.Kind == PaneKind.Editor) ToolTip = Paths.AbbreviatingTilde(pane.Id);
        System.Windows.Automation.AutomationProperties.SetName(this, Title);
    }

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    public double NaturalWidth
    {
        get
        {
            var text = Ui.Text(Title, 12, Brushes.Black, this, FontWeights.Medium);
            return 10 + 15 + 6 + Math.Ceiling(text.WidthIncludingTrailingWhitespace) + 8 + 16 + 6;
        }
    }

    private Rect CloseRect => new(ActualWidth - 22, (ActualHeight - 16) / 2, 16, 16);

    protected override void OnMouseEnter(MouseEventArgs e) { hovering = true; InvalidateVisual(); }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        hovering = false;
        closeHover = false;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var theme = T.C;
        var bounds = new Rect(RenderSize);
        var background = IsActive ? theme[K.TabActiveBg]
            : hovering ? theme[K.TabInactiveBg].Mixed(theme[K.Fg], 0.06) : theme[K.TabInactiveBg];
        dc.DrawRectangle(background.Brush(), null, bounds);
        if (IsActive)
        {
            var focused = bar.GroupView.Dock.ActiveGroupId == bar.GroupView.Node.Id;
            var accent = theme[K.TabAccent];
            dc.DrawRectangle((focused ? accent : accent.WithAlpha(0.35)).Brush(), null, new Rect(0, 0, bounds.Width, 2));
        }
        dc.DrawRectangle(theme.B(K.Border), null, new Rect(Math.Max(0, bounds.Width - 1), 0, 1, bounds.Height));

        var color = IsActive ? theme[K.TabActiveFg] : theme[K.TabInactiveFg];
        // A tab squeezed too narrow for a title shows its icon alone.
        var iconOnly = bounds.Width < 62;
        var showsClose = !iconOnly && (hovering || IsActive || IsDirty);
        double x = 10;
        if (bar.GroupView.Dock.Host?.PaneIcon(Pane) is { } own)
        {
            const double side = 13;
            if (iconOnly) x = Math.Round((bounds.Width - side) / 2);
            dc.DrawImage(own, new Rect(x + (iconOnly ? 0 : 1), Math.Round((bounds.Height - side) / 2), side, side));
        }
        else
        {
            var icon = Ui.Icon(Pane.Symbol, 12, (Pane.Kind == PaneKind.Claude ? theme[K.Accent] : color).Brush(), this);
            if (iconOnly) x = Math.Round((bounds.Width - icon.Width) / 2);
            dc.DrawText(icon, new Point(x + (iconOnly ? 0 : (15 - icon.Width) / 2), (bounds.Height - icon.Height) / 2));
        }
        x += 15 + 6;
        if (iconOnly)
        {
            if (IsDirty) dc.DrawEllipse(color.Brush(), null, new Point(bounds.Width - 7.5, 7.5), 2.5, 2.5);
            return;
        }
        var room = Math.Max(0, bounds.Width - x - (showsClose ? 26 : 8));
        if (room > 4)
        {
            var text = Ui.Text(Title, 12, color.Brush(), this, IsActive ? FontWeights.Medium : null, room);
            dc.DrawText(text, new Point(x, (bounds.Height - text.Height) / 2 - 0.5));
        }

        var r = CloseRect;
        if (closeHover) dc.DrawRoundedRectangle(theme[K.Fg].WithAlpha(0.14).Brush(), null, r, 4, 4);
        if (IsDirty && !closeHover)
        {
            dc.DrawEllipse(color.Brush(), null, new Point(r.Left + r.Width / 2, r.Top + r.Height / 2), 3.5, 3.5);
        }
        else if (showsClose)
        {
            var cross = Ui.Icon(Icons.Close, 8.5, color.Brush(), this);
            dc.DrawText(cross, new Point(r.Left + (r.Width - cross.Width) / 2, r.Top + (r.Height - cross.Height) / 2));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        start = e.GetPosition(this);
        pressed = true;
        closing = ActualWidth >= 62 && CloseRect.Contains(start);
        // A drag source must capture the mouse on button-down: a quick drag
        // leaves the tab before it counts otherwise.
        CaptureMouse();
        if (!closing) bar.Select(Pane);
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var now = e.GetPosition(this);
        if (dragging)
        {
            TabDrag.Moved(this, PointToScreen(now));
            return;
        }
        var inside = ActualWidth >= 62 && CloseRect.Contains(now);
        if (inside != closeHover)
        {
            closeHover = inside;
            InvalidateVisual();
        }
        if (pressed && !closing && (now - start).Length > 6)
        {
            dragging = true;
            TabDrag.Begin(this, bar.GroupView);
            TabDrag.Moved(this, PointToScreen(now));
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var now = e.GetPosition(this);
        var wasDragging = dragging;
        var wasClosing = closing;
        pressed = false;
        dragging = false;
        closing = false;
        if (IsMouseCaptured) ReleaseMouseCapture();
        e.Handled = true;
        if (wasDragging)
        {
            TabDrag.End(PointToScreen(now), cancelled: false);
            return;
        }
        // Close on release, if the pointer is still on the button.
        if (wasClosing && CloseRect.Contains(now)) bar.Close([Pane]);
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        // Something took the mouse mid-drag (Alt+Tab, a dialog): the drag is over and nothing moves.
        if (dragging)
        {
            dragging = false;
            pressed = false;
            TabDrag.End(new Point(), cancelled: true);
        }
        base.OnLostMouseCapture(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton == MouseButton.Middle)
        {
            bar.Close([Pane]);
            e.Handled = true;
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        bar.ShowTabMenu(Pane, this);
        e.Handled = true;
    }
}

/// <summary>
/// Dragging a tab. The tab holds the mouse for the whole drag, so the drag
/// is the app's own from start to end: where the pointer is on screen is
/// asked of each dock in turn, and the drop is made when the button comes up.
/// </summary>
internal static class TabDrag
{
    private static DockView? over;
    private static DropTarget? target;
    private static IDockHost? host;
    private static Cursor? previous;

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr window, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    public static void Begin(TabButton tab, DockGroupView group)
    {
        var dock = group.Dock;
        DockDrag.Pane = tab.Pane;
        DockDrag.SourceGroupId = group.Node.Id;
        DockDrag.Dock = dock;
        DockDrag.Dropped = false;
        host = dock.Host;
        over = null;
        target = null;
        if (host is not null) host.BeginPaneDrag(); else dock.BeginDrag();
        previous = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.SizeAll;
    }

    /// <summary>The top-level window under a point on screen, or zero.</summary>
    private static IntPtr TopWindowAt(Point screen)
    {
        var window = WindowFromPoint(new POINT { X = (int)Math.Round(screen.X), Y = (int)Math.Round(screen.Y) });
        return window == IntPtr.Zero ? IntPtr.Zero : GetAncestor(window, 2 /* GA_ROOT */);
    }

    private static IEnumerable<DockView> Candidates()
    {
        if (host is not null) return host.Docks;
        return DockDrag.Dock is { } dock ? [dock] : [];
    }

    public static void Moved(TabButton tab, Point screen)
    {
        var top = TopWindowAt(screen);
        DockView? found = null;
        DropTarget? where = null;
        foreach (var dock in Candidates())
        {
            if (dock.Window is not { } window || !window.IsVisible) continue;
            if (new WindowInteropHelper(window).Handle != top) continue;
            if (PresentationSource.FromVisual(dock) is null) continue;
            var p = dock.PointFromScreen(screen);
            if (!new Rect(dock.RenderSize).Contains(p)) continue;
            where = dock.Hover(p);
            found = dock;
            break;
        }
        foreach (var dock in Candidates())
        {
            if (!ReferenceEquals(dock, found)) dock.Hover(null);
        }
        over = where is null ? null : found;
        target = where;
    }

    public static void End(Point screen, bool cancelled)
    {
        Mouse.OverrideCursor = previous;
        var pane = DockDrag.Pane;
        var source = DockDrag.Dock;
        var dock = over;
        var where = target;
        over = null;
        target = null;
        if (!cancelled && dock is not null && where is not null) dock.PerformDrop(where);
        var dropped = DockDrag.Dropped;
        // The drop may have rebuilt the tab bar the tab belonged to, so the dock is what is told.
        if (pane is { } moved && source is not null)
        {
            if (source.Host is { } owner) owner.EndPaneDrag(moved, source, screen, dropped || cancelled);
            else source.EndDrag();
        }
        DockDrag.Pane = null;
        DockDrag.SourceGroupId = null;
        DockDrag.Dock = null;
        host = null;
    }

    /// <summary>Whether a window is the one in front at a point on screen.</summary>
    public static bool IsOver(Window window, Point screen) => TopWindowAt(screen) == new WindowInteropHelper(window).Handle;

    /// <summary>Whether a point on screen is over any visible window of the app.</summary>
    public static bool OverAWindow(Point screen)
    {
        var top = TopWindowAt(screen);
        if (top == IntPtr.Zero) return false;
        foreach (Window window in Application.Current.Windows)
        {
            if (window.IsVisible && new WindowInteropHelper(window).Handle == top) return true;
        }
        return false;
    }
}
