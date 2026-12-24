namespace Utopia;

internal sealed class PaletteItem(string title, Action action)
{
    public string Title = title;
    public string Subtitle = "";
    public string? Symbol;
    public string Hint = "";
    /// <summary>Runs as the row is highlighted, for live previews.</summary>
    public Action? Preview;
    public Action Action = action;

    public PaletteItem(string title, string subtitle, string? symbol, Action action, string hint = "", Action? preview = null) : this(title, action)
    {
        Subtitle = subtitle;
        Symbol = symbol;
        Hint = hint;
        Preview = preview;
    }
}

/// <summary>
/// The floating list behind Quick Open, the command palette, the workspace
/// switcher and the theme picker.
/// </summary>
internal sealed class PaletteController
{
    private const double RowHeight = 30;
    private const int MaxRows = 12;

    private Grid? backdrop;
    private readonly Border box;
    private readonly TextBox field;
    private readonly RowList list;
    private readonly Border separator;
    private List<PaletteItem> items = [];
    private Func<string, List<PaletteItem>>? provider;
    private Action<string, Action<List<PaletteItem>>>? search;
    private int searchStamp;
    // A search has been asked for and has not answered; and Return was pressed meanwhile.
    private bool searching;
    private bool chosenEarly;
    private Action? onCancel;
    private IInputElement? previousFocus;
    /// <summary>Gives the keyboard to the pane in use, when it was with nothing that can be given it back.</summary>
    public Action? Refocus;
    private bool settingText;

    public bool IsVisible => backdrop is not null;

    /// <summary>What the list is of, said by whoever showed it and forgotten when it goes: "themes".</summary>
    public string? Purpose { get; set; }

    public PaletteController()
    {
        field = new TextBox
        {
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            FontFamily = Ui.Font,
            FontSize = 15,
            Margin = new Thickness(12, 9, 12, 9),
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(0),
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(field, "PaletteField");
        field.TextChanged += (_, _) =>
        {
            if (!settingText) Refresh();
        };
        field.PreviewKeyDown += OnKey;
        list = new RowList { RowHeight = RowHeight, TextSize = 13, TextColor = K.Fg, TakesFocus = false, Focusable = false };
        list.Clicked = row => Run(list.Rows.ToList().IndexOf(row));
        separator = new Border { Height = 1 };
        var stack = new DockPanel();
        DockPanel.SetDock(field, Dock.Top);
        DockPanel.SetDock(separator, Dock.Top);
        stack.Children.Add(field);
        stack.Children.Add(separator);
        stack.Children.Add(list);
        box = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Child = stack,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 64, 0, 0),
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 24, ShadowDepth = 8, Direction = 270, Opacity = 0.45, Color = Colors.Black,
            },
        };
    }

    public void Show(Grid host, string placeholder, Func<string, List<PaletteItem>> provider, Action? onCancel = null, string initial = "")
    {
        Dismiss(cancelled: false);
        this.provider = provider;
        this.onCancel = onCancel;
        previousFocus = Keyboard.FocusedElement;
        var back = new Grid { Background = Brushes.Transparent };
        Panel.SetZIndex(back, 500);
        Grid.SetRowSpan(back, Math.Max(1, host.RowDefinitions.Count));
        Grid.SetColumnSpan(back, Math.Max(1, host.ColumnDefinitions.Count));
        back.MouseLeftButtonDown += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, back)) Dismiss(cancelled: true);
        };
        back.SizeChanged += (_, _) => Layout();
        Ui.Detach(box);
        back.Children.Add(box);
        host.Children.Add(back);
        backdrop = back;
        Overlays.Begin();
        var theme = T.C;
        box.Background = theme[K.SidebarBg].Mixed(theme[K.Fg], 0.04).Brush();
        box.BorderBrush = theme.B(K.Border);
        separator.Background = theme.B(K.Border);
        field.Foreground = theme.B(K.Fg);
        field.CaretBrush = theme.B(K.Fg);
        field.SelectionBrush = theme.B(K.Accent);
        field.ToolTip = placeholder;
        System.Windows.Automation.AutomationProperties.SetName(field, placeholder);
        settingText = true;
        field.Text = initial;
        settingText = false;
        Refresh();
        // The field takes the keyboard once it is on screen.
        Ui.Post(() =>
        {
            if (!IsVisible) return;
            field.Focus();
            Keyboard.Focus(field);
            field.CaretIndex = field.Text.Length;
        });
    }

    /// <summary>
    /// As <see cref="Show"/>, for lists that take time to find: the search is
    /// given what is typed and calls back with the items when it has them.
    /// </summary>
    public void ShowAsync(Grid host, string placeholder, Action<string, Action<List<PaletteItem>>> search)
    {
        Show(host, placeholder, _ => []);
        this.search = search;
        Refresh();
    }

    public void Dismiss(bool cancelled)
    {
        if (backdrop is not { } back) return;
        backdrop = null;
        Purpose = null;
        (back.Parent as Panel)?.Children.Remove(back);
        back.Children.Clear();
        // Before the keyboard goes back to where it was: that may be a page.
        Overlays.End();
        provider = null;
        search = null;
        searchStamp++;
        searching = false;
        chosenEarly = false;
        items = [];
        var cancel = onCancel;
        onCancel = null;
        if (cancelled) cancel?.Invoke();
        if (Keyboard.FocusedElement is null || ReferenceEquals(Keyboard.FocusedElement, field))
        {
            // A web page is a window of its own, and while the keyboard is in
            // it WPF knows of no element that has it: its pane takes it back.
            if (previousFocus is UIElement { IsVisible: true } previous and not System.Windows.Interop.HwndHost) previous.Focus();
            else Refocus?.Invoke();
        }
        previousFocus = null;
    }

    /// <summary>Replaces what is typed in the field, as if the user had typed it.</summary>
    public void SetQuery(string text)
    {
        if (!IsVisible) return;
        field.Text = text;
    }

    /// <summary>
    /// Lists again for what is typed, because what there is to list has
    /// changed. The row that was chosen stays chosen if it is still there.
    /// </summary>
    public void Reload()
    {
        if (!IsVisible) return;
        var chosen = list.SelectedIndex >= 0 && list.SelectedIndex < items.Count ? items[list.SelectedIndex].Title : null;
        Refresh();
        var again = chosen is null ? -1 : items.FindIndex(item => item.Title == chosen);
        if (again > 0) list.Select(again, reveal: true, tell: false);
    }

    /// <summary>What the list shows now, for checks.</summary>
    public IReadOnlyList<PaletteItem> Items => items;

    /// <summary>Chooses a row, as Return on it would.</summary>
    public void Choose(int row) => Run(row);

    private void Refresh()
    {
        if (search is not null)
        {
            searchStamp++;
            var stamp = searchStamp;
            searching = true;
            search(field.Text, found =>
            {
                if (searchStamp != stamp || !IsVisible) return;
                searching = false;
                Fill(found);
                // Return pressed before the list for what was typed had come
                // chooses from that list, not from the one it replaced.
                if (chosenEarly)
                {
                    chosenEarly = false;
                    Run(list.SelectedIndex);
                }
            });
            return;
        }
        Fill(provider?.Invoke(field.Text) ?? []);
    }

    private void Fill(List<PaletteItem> found)
    {
        items = found;
        var theme = T.C;
        var rows = new List<Row>(items.Count);
        foreach (var item in items)
        {
            var row = new Row { Icon = item.Symbol, IconBrush = theme.B(K.Muted), Indent = 8 };
            row.Text.Add(new Span(item.Title, theme.B(K.Fg)));
            if (item.Subtitle.Length > 0) row.Text.Add(new Span("   " + item.Subtitle, theme.B(K.Muted), Size: 11.5));
            if (item.Hint.Length > 0) row.Trailing = item.Hint;
            rows.Add(row);
        }
        list.SetRows(rows, keepSelection: false);
        if (rows.Count > 0) list.Select(0, reveal: true, tell: false);
        Layout();
    }

    private void Layout()
    {
        if (backdrop is not { } back) return;
        var width = Math.Min(640, Math.Max(280, back.ActualWidth - 40));
        var rows = Math.Min(items.Count, MaxRows);
        box.Width = width;
        list.Height = rows * RowHeight + (rows > 0 ? 7 : 0);
        separator.Visibility = rows > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Move(int delta)
    {
        if (items.Count == 0) return;
        var next = Math.Min(Math.Max(list.SelectedIndex + delta, 0), items.Count - 1);
        list.Select(next, reveal: true, tell: false);
        items[next].Preview?.Invoke();
    }

    private void Run(int row)
    {
        if (row < 0 || row >= items.Count) return;
        var action = items[row].Action;
        Dismiss(cancelled: false);
        action();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down: Move(1); break;
            case Key.Up: Move(-1); break;
            case Key.Enter:
                if (!searching)
                {
                    Run(list.SelectedIndex);
                    break;
                }
                // The list for what was typed is still being found: Return
                // chooses from it when it comes, or from what is shown if
                // it has not come in two seconds.
                chosenEarly = true;
                var stamp = searchStamp;
                Ui.After(2, () =>
                {
                    if (!chosenEarly || searchStamp != stamp || !IsVisible) return;
                    chosenEarly = false;
                    Run(list.SelectedIndex);
                });
                break;
            case Key.Escape: Dismiss(cancelled: true); break;
            case Key.PageUp: Move(-MaxRows); break;
            case Key.PageDown: Move(MaxRows); break;
            default: return;
        }
        e.Handled = true;
    }
}

internal static class Fuzzy
{
    /// <summary>True when the letters of <paramref name="query"/> appear in <paramref name="text"/> in order, ignoring case.</summary>
    public static bool Matches(string query, string text)
    {
        if (query.Length == 0) return true;
        var remaining = text.ToLowerInvariant().AsSpan();
        foreach (var ch in query.ToLowerInvariant())
        {
            if (char.IsWhiteSpace(ch)) continue;
            var at = remaining.IndexOf(ch);
            if (at < 0) return false;
            remaining = remaining[(at + 1)..];
        }
        return true;
    }

    /// <summary>Orders matches so that names starting with the query come first.</summary>
    public static int Rank(string query, string text)
    {
        var q = query.ToLowerInvariant();
        var t = text.ToLowerInvariant();
        if (t == q) return 0;
        if (t.StartsWith(q, StringComparison.Ordinal)) return 1;
        return t.Contains(q, StringComparison.Ordinal) ? 2 : 3;
    }
}
