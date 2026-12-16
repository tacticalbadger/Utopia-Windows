using System.Windows.Controls.Primitives;

namespace Utopia;

/// <summary>A stretch of a row's text in one colour and weight.</summary>
internal readonly record struct Span(string Text, Brush? Brush = null, bool Bold = false, double Size = 0);

/// <summary>A small button at the right end of a row, such as "stage this file".</summary>
internal sealed record RowAction(string Glyph, string Tip, Action Run);

/// <summary>One row of a list: an icon, a line of text and a short note at the right.</summary>
internal sealed class Row
{
    public string? Icon;
    public Brush? IconBrush;
    public List<Span> Text = [];
    public string? Trailing;
    public Brush? TrailingBrush;
    /// <summary>How far in the row starts, for a tree.</summary>
    public double Indent;
    /// <summary>Null for a row that cannot be opened; else whether it is open.</summary>
    public bool? Expanded;
    public List<RowAction> Actions = [];
    /// <summary>A heading between rows: it cannot be chosen.</summary>
    public bool Header;
    public string? Tip;
    /// <summary>Whatever the list's owner needs to know the row by.</summary>
    public object? Tag;
    /// <summary>Drawn over the row's whole width behind its text, for a marked row.</summary>
    public Brush? Background;

    public static Row Of(string text, string? icon = null, object? tag = null) =>
        new() { Text = [new Span(text)], Icon = icon, Tag = tag };

    public string PlainText => string.Concat(Text.Select(span => span.Text));
}

/// <summary>
/// A list drawn by hand, in the theme's colours: only the rows on screen
/// are drawn, so a list of a hundred thousand costs what a list of thirty
/// does. Explorer, search results, changes, problems and the palettes are
/// all this.
/// </summary>
internal sealed class RowList : Border
{
    private readonly ScrollViewer scroll;
    private readonly Surface surface;
    private List<Row> rows = [];
    private int selected = -1;

    public double RowHeight { get; set; } = 22;
    public double TextSize { get; set; } = 12.5;
    /// <summary>A click on a row (after it is selected).</summary>
    public Action<Row>? Clicked;
    public Action<Row>? DoubleClicked;
    public Action<Row>? ReturnPressed;
    public Action<Row>? DeletePressed;
    public Action<Row?>? SelectionChanged;
    /// <summary>A click on the arrow of a row that can be opened.</summary>
    public Action<Row>? Toggled;
    /// <summary>The menu for a row, or for the empty part of the list (null).</summary>
    public Func<Row?, ContextMenu?>? MenuProvider;
    /// <summary>Which brush the list's own text is drawn in when a span names none.</summary>
    public K TextColor { get; set; } = K.SidebarFg;
    /// <summary>
    /// Draws a row's contents in place of the list's own icon and text, for a
    /// list whose rows are pictures: the commit graph. The list still draws
    /// what is behind a row that is selected or under the pointer.
    /// </summary>
    public Action<DrawingContext, Row, Rect>? Painter;
    /// <summary>Whether a click on a row gives the list the keyboard. A palette's list leaves it with the field.</summary>
    public bool TakesFocus { get; set; } = true;

    public RowList()
    {
        surface = new Surface(this);
        scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Content = surface,
            Background = Brushes.Transparent,
        };
        scroll.ScrollChanged += (_, _) => surface.InvalidateVisual();
        Child = scroll;
        Focusable = true;
        FocusVisualStyle = null;
        Background = Brushes.Transparent;
        Notices.ThemeChanged += OnTheme;
        Unloaded += (_, _) => Notices.ThemeChanged -= OnTheme;
        Loaded += (_, _) =>
        {
            Notices.ThemeChanged -= OnTheme;
            Notices.ThemeChanged += OnTheme;
        };
    }

    private void OnTheme() => surface.InvalidateVisual();

    public IReadOnlyList<Row> Rows => rows;

    /// <summary>Shows new rows. The selection is kept by position unless <paramref name="keepSelection"/> is false.</summary>
    public void SetRows(List<Row> next, bool keepSelection = true)
    {
        rows = next;
        if (!keepSelection) selected = -1;
        if (selected >= rows.Count) selected = rows.Count - 1;
        surface.InvalidateMeasure();
        surface.InvalidateVisual();
    }

    public void Redraw() => surface.InvalidateVisual();

    public int SelectedIndex
    {
        get => selected;
        set => Select(value, reveal: true, tell: false);
    }

    public Row? SelectedRow => selected >= 0 && selected < rows.Count ? rows[selected] : null;

    public void Select(int index, bool reveal = true, bool tell = true)
    {
        if (index < -1 || index >= rows.Count) index = -1;
        if (index >= 0 && rows[index].Header) return;
        var changed = selected != index;
        selected = index;
        if (reveal && index >= 0) Reveal(index);
        surface.InvalidateVisual();
        if (changed && tell) SelectionChanged?.Invoke(SelectedRow);
    }

    /// <summary>Selects the first row whose tag is this one.</summary>
    public bool SelectTag(object tag, bool tell = false)
    {
        var index = rows.FindIndex(row => Equals(row.Tag, tag));
        if (index < 0) return false;
        Select(index, reveal: true, tell: tell);
        return true;
    }

    public void Reveal(int index)
    {
        var top = index * RowHeight;
        if (top < scroll.VerticalOffset) scroll.ScrollToVerticalOffset(top);
        else if (top + RowHeight > scroll.VerticalOffset + scroll.ViewportHeight)
        {
            scroll.ScrollToVerticalOffset(top + RowHeight - scroll.ViewportHeight);
        }
    }

    public void ScrollToEnd() => scroll.ScrollToEnd();

    /// <summary>Moves the selection by rows, skipping headings.</summary>
    public void Move(int delta)
    {
        if (rows.Count == 0) return;
        var index = selected;
        for (var tries = 0; tries < rows.Count; tries++)
        {
            index += Math.Sign(delta);
            if (index < 0 || index >= rows.Count) return;
            if (!rows[index].Header) break;
        }
        if (Math.Abs(delta) > 1)
        {
            index = Math.Clamp(selected + delta, 0, rows.Count - 1);
            while (index >= 0 && index < rows.Count && rows[index].Header) index += Math.Sign(delta);
            if (index < 0 || index >= rows.Count) return;
        }
        Select(index);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        var page = Math.Max(1, (int)(scroll.ViewportHeight / RowHeight) - 1);
        switch (e.Key)
        {
            case Key.Down: Move(1); e.Handled = true; break;
            case Key.Up: Move(-1); e.Handled = true; break;
            case Key.PageDown: Move(page); e.Handled = true; break;
            case Key.PageUp: Move(-page); e.Handled = true; break;
            case Key.Home: Select(rows.FindIndex(row => !row.Header)); e.Handled = true; break;
            case Key.End: Select(rows.FindLastIndex(row => !row.Header)); e.Handled = true; break;
            case Key.Enter when SelectedRow is { } row:
                (ReturnPressed ?? DoubleClicked ?? Clicked)?.Invoke(row);
                e.Handled = true;
                break;
            case Key.Delete when SelectedRow is { } row && DeletePressed is not null:
                DeletePressed(row);
                e.Handled = true;
                break;
            case Key.Right when SelectedRow is { Expanded: false } row:
                Toggled?.Invoke(row);
                e.Handled = true;
                break;
            case Key.Left when SelectedRow is { Expanded: true } row:
                Toggled?.Invoke(row);
                e.Handled = true;
                break;
        }
    }

    /// <summary>The part that draws the rows and takes the mouse.</summary>
    private sealed class Surface : FrameworkElement
    {
        private readonly RowList list;
        private int hover = -1;
        private int hoverAction = -1;
        private readonly ToolTip tip = new();

        public Surface(RowList list)
        {
            this.list = list;
            ToolTip = tip;
            tip.Visibility = Visibility.Collapsed;
            ToolTipService.SetInitialShowDelay(this, 600);
        }

        private int RowAt(Point p)
        {
            var index = (int)(p.Y / list.RowHeight);
            return index >= 0 && index < list.rows.Count ? index : -1;
        }

        /// <summary>Which of a row's buttons is under a point, counted from the right; -1 for none.</summary>
        private int ActionAt(int row, Point p)
        {
            if (row < 0) return -1;
            var actions = list.rows[row].Actions;
            for (var i = 0; i < actions.Count; i++)
            {
                var left = ActualWidth - 28 - i * 24;
                if (p.X >= left && p.X < left + 22) return i;
            }
            return -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var p = e.GetPosition(this);
            var row = RowAt(p);
            var action = ActionAt(row, p);
            if (row != hover || action != hoverAction)
            {
                hover = row;
                hoverAction = action;
                var text = row < 0 ? null : action >= 0 ? list.rows[row].Actions[action].Tip : list.rows[row].Tip;
                tip.Content = text;
                tip.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
                InvalidateVisual();
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            hover = -1;
            hoverAction = -1;
            InvalidateVisual();
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            if (list.TakesFocus) list.Focus();
            var p = e.GetPosition(this);
            var index = RowAt(p);
            if (index < 0) return;
            var row = list.rows[index];
            var action = ActionAt(index, p);
            if (action >= 0)
            {
                // A heading has buttons too ("stage all"), though it cannot be chosen.
                list.Select(index, reveal: false);
                row.Actions[action].Run();
                e.Handled = true;
                return;
            }
            if (row.Header) return;
            list.Select(index, reveal: false);
            // The arrow of a row that opens: a click on it opens or closes and does nothing else.
            if (row.Expanded is not null && p.X >= row.Indent && p.X < row.Indent + 18)
            {
                list.Toggled?.Invoke(row);
                e.Handled = true;
                return;
            }
            if (e.ClickCount == 2 && list.DoubleClicked is not null) list.DoubleClicked(row);
            else if (e.ClickCount == 1) list.Clicked?.Invoke(row);
            e.Handled = true;
        }

        protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
        {
            if (list.MenuProvider is null) return;
            if (list.TakesFocus) list.Focus();
            var index = RowAt(e.GetPosition(this));
            if (index >= 0 && !list.rows[index].Header) list.Select(index, reveal: false);
            var menu = list.MenuProvider(index >= 0 ? list.rows[index] : null);
            // With no menu of the row's own, the pane's is shown: see DockGroupView.
            if (menu is null) return;
            Ui.Ancestor<DockGroupView>(this)?.AddExtensionItems(menu);
            menu.PlacementTarget = this;
            menu.Placement = PlacementMode.MousePoint;
            menu.IsOpen = true;
            e.Handled = true;
        }

        // The whole surface takes the mouse, not only where something is drawn.
        protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

        /// <summary>
        /// As tall as its rows. With fewer rows than fit, the scroll view
        /// gives it the whole of what shows, and the rows are at its top.
        /// </summary>
        protected override Size MeasureOverride(Size available) => new(0, list.rows.Count * list.RowHeight);

        protected override void OnRender(DrawingContext dc)
        {
            var theme = T.C;
            var height = list.RowHeight;
            var width = ActualWidth;
            if (width <= 0 || list.rows.Count == 0) return;
            var first = Math.Max(0, (int)(list.scroll.VerticalOffset / height));
            var last = Math.Min(list.rows.Count - 1, (int)((list.scroll.VerticalOffset + list.scroll.ViewportHeight) / height) + 1);
            var focused = list.IsKeyboardFocusWithin || !list.TakesFocus;
            var ink = theme.B(list.TextColor);
            for (var i = first; i <= last; i++)
            {
                var row = list.rows[i];
                var y = i * height;
                if (row.Background is not null) dc.DrawRectangle(row.Background, null, new Rect(0, y, width, height));
                if (i == list.selected)
                {
                    var color = theme[K.ListActiveBg];
                    dc.DrawRoundedRectangle((focused ? color : color.WithAlpha(color.A / 255.0 * 0.55)).Brush(), null,
                        new Rect(4, y + 0.5, Math.Max(0, width - 8), height - 1), 4, 4);
                }
                else if (i == hover && !row.Header)
                {
                    dc.DrawRoundedRectangle(theme.B(K.ListHoverBg), null, new Rect(4, y + 0.5, Math.Max(0, width - 8), height - 1), 4, 4);
                }

                if (list.Painter is not null)
                {
                    list.Painter(dc, row, new Rect(0, y, width, height));
                    continue;
                }
                var x = 4 + row.Indent;
                if (row.Expanded is { } open)
                {
                    var arrow = Ui.Icon(open ? Icons.ChevronDown : Icons.ChevronRight, 9, theme.B(K.Muted), this);
                    dc.DrawText(arrow, new Point(x + 3, y + (height - arrow.Height) / 2));
                }
                if (row.Expanded is not null || row.Indent > 0) x += 16;
                if (row.Icon is not null)
                {
                    var icon = Ui.Icon(row.Icon, 13, row.IconBrush ?? ink, this);
                    dc.DrawText(icon, new Point(x + (16 - icon.Width) / 2, y + (height - icon.Height) / 2));
                    x += 21;
                }

                var right = width - 8;
                var showActions = row.Actions.Count > 0 && (i == hover || i == list.selected);
                if (showActions)
                {
                    for (var a = 0; a < row.Actions.Count; a++)
                    {
                        var left = width - 28 - a * 24;
                        if (i == hover && a == hoverAction)
                        {
                            dc.DrawRoundedRectangle(theme[K.Fg].WithAlpha(0.14).Brush(), null, new Rect(left, y + (height - 20) / 2, 22, 20), 4, 4);
                        }
                        var glyph = Ui.Icon(row.Actions[a].Glyph, 11, ink, this);
                        dc.DrawText(glyph, new Point(left + (22 - glyph.Width) / 2, y + (height - glyph.Height) / 2));
                    }
                    right = width - 8 - row.Actions.Count * 24;
                }
                if (!string.IsNullOrEmpty(row.Trailing))
                {
                    var trailing = Ui.Text(row.Trailing, 11, row.TrailingBrush ?? theme.B(K.Muted), this);
                    dc.DrawText(trailing, new Point(right - trailing.Width, y + (height - trailing.Height) / 2));
                    right -= trailing.Width + 8;
                }

                var room = right - x;
                if (room <= 4 || row.Text.Count == 0) continue;
                var whole = string.Concat(row.Text.Select(span => span.Text));
                if (whole.Length == 0) continue;
                var size = row.Header ? 10.5 : list.TextSize;
                var text = Ui.Text(whole, size, row.Header ? theme.B(K.Muted) : ink, this, row.Header ? FontWeights.SemiBold : null, room);
                var at = 0;
                foreach (var span in row.Text)
                {
                    if (span.Text.Length == 0) continue;
                    if (span.Brush is not null) text.SetForegroundBrush(span.Brush, at, span.Text.Length);
                    if (span.Bold) text.SetFontWeight(FontWeights.SemiBold, at, span.Text.Length);
                    if (span.Size > 0) text.SetFontSize(span.Size, at, span.Text.Length);
                    at += span.Text.Length;
                }
                dc.DrawText(text, new Point(x, y + (height - text.Height) / 2));
            }
        }
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        surface.InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        surface.InvalidateVisual();
    }
}
