namespace Utopia;

internal sealed record WorkspaceTabInfo(string Id, string Name, string Path, string Branch, int Changes, bool Unsaved, bool Active, int Index);

internal static class Stable
{
    /// <summary>A stable number for a name, so a workspace keeps its colour between runs.</summary>
    public static int Hash(string text)
    {
        uint h = 5381;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes(text)) h = unchecked(h * 33) ^ b;
        return (int)(h & 0x7fff_ffff);
    }
}

// ----- Workspace bar -----

/// <summary>
/// The workspace switcher: one tab per open workspace. It lies along the top
/// of the window, or stands at the left or right edge.
/// </summary>
internal sealed class WorkspaceBarView : Panel
{
    public MainWindowController? Controller;
    private bool vertical;
    private List<WorkspaceTab> tabs = [];
    private readonly IconButton addButton;

    public WorkspaceBarView()
    {
        addButton = new IconButton(Icons.Add, 12, "Open another folder or repository") { Tint = () => T.Of(K.TitleFg) };
        addButton.OnClick = () => Controller?.ShowAddMenu(addButton);
        Children.Add(addButton);
        Notices.ThemeChanged += InvalidateVisual;
    }

    public bool Vertical
    {
        get => vertical;
        set
        {
            vertical = value;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    public void Reload(List<WorkspaceTabInfo> infos)
    {
        foreach (var tab in tabs) Children.Remove(tab);
        tabs = [.. infos.Select(info => new WorkspaceTab(info, this))];
        foreach (var tab in tabs) Children.Add(tab);
        addButton.InvalidateVisual();
        InvalidateMeasure();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(vertical ? T.B(K.SidebarBg) : Brushes.Transparent, null, new Rect(RenderSize));
    }

    protected override Size MeasureOverride(Size available)
    {
        foreach (UIElement child in Children) child.Measure(available);
        var width = double.IsInfinity(available.Width) ? 400 : available.Width;
        var height = double.IsInfinity(available.Height) ? 30 : available.Height;
        return vertical ? new Size(Math.Min(width, 210), height) : new Size(width, Math.Min(height, 34));
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (vertical)
        {
            double y = 8;
            foreach (var tab in tabs)
            {
                tab.Vertical = true;
                tab.Arrange(new Rect(6, y, Math.Max(0, final.Width - 12), 42));
                y += 44;
            }
            addButton.Arrange(new Rect(10, y + 4, 26, 24));
        }
        else
        {
            var available = Math.Max(0, final.Width - 32);
            var width = tabs.Count == 0 ? 0 : Math.Min(220, Math.Max(64, Math.Floor(available / tabs.Count)));
            double x = 0;
            foreach (var tab in tabs)
            {
                tab.Vertical = false;
                tab.Arrange(new Rect(x, 3, Math.Max(0, width - 4), Math.Max(0, final.Height - 6)));
                x += width;
            }
            addButton.Arrange(new Rect(Math.Min(x + 2, Math.Max(0, final.Width - 26)), (final.Height - 22) / 2, 24, 22));
        }
        return final;
    }
}

internal sealed class WorkspaceTab : FrameworkElement
{
    public WorkspaceTabInfo Info { get; }
    private readonly WorkspaceBarView bar;
    private bool vertical;
    private bool hovering;
    private bool pressed;
    private bool closing;

    public WorkspaceTab(WorkspaceTabInfo info, WorkspaceBarView bar)
    {
        Info = info;
        this.bar = bar;
        var number = info.Index < 9 ? $"  (Ctrl+{info.Index + 1})" : "";
        ToolTip = Paths.AbbreviatingTilde(info.Path) + number;
        System.Windows.Automation.AutomationProperties.SetName(this, info.Name);
    }

    public bool Vertical
    {
        get => vertical;
        set
        {
            if (vertical == value) return;
            vertical = value;
            InvalidateVisual();
        }
    }

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override void OnMouseEnter(MouseEventArgs e) { hovering = true; InvalidateVisual(); }

    protected override void OnMouseLeave(MouseEventArgs e) { hovering = false; InvalidateVisual(); }

    private Rect CloseRect => new(ActualWidth - 21, vertical ? 6 : (ActualHeight - 16) / 2, 16, 16);

    protected override void OnRender(DrawingContext dc)
    {
        var theme = T.C;
        var bounds = new Rect(RenderSize);
        var baseColor = vertical ? theme[K.SidebarBg] : theme[K.TitleBg];
        var ink = vertical ? theme[K.SidebarFg] : theme[K.TitleFg];
        if (Info.Active)
        {
            var fill = theme[K.Bg].Mixed(theme[K.Fg], theme.IsDark ? 0.06 : 0.0);
            dc.DrawRoundedRectangle(fill.Brush(), theme[K.Border].Pen(1), new Rect(0.5, 0.5, Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 1)), 6, 6);
        }
        else if (hovering)
        {
            dc.DrawRoundedRectangle(baseColor.Mixed(theme[K.Fg], 0.08).Brush(), null, bounds, 6, 6);
        }

        var chip = vertical ? 24.0 : 18.0;
        var chipRect = new Rect(7, (bounds.Height - chip) / 2, chip, chip);
        var color = Theme.Lane(Stable.Hash(Info.Name));
        dc.DrawRoundedRectangle(color.WithAlpha(Info.Active ? 1 : 0.75).Brush(), null, chipRect, chip * 0.28, chip * 0.28);
        var initial = Info.Name.Length > 0 ? Info.Name[..1].ToUpperInvariant() : "?";
        var letter = Ui.Text(initial, vertical ? 12.5 : 10.5, color.IsDark() ? Brushes.White : Brushes.Black, this, FontWeights.Bold);
        dc.DrawText(letter, new Point(chipRect.Left + (chipRect.Width - letter.Width) / 2, chipRect.Top + (chipRect.Height - letter.Height) / 2));

        var textX = chipRect.Right + 7;
        var textWidth = Math.Max(0, bounds.Width - textX - 24);
        var nameColor = Info.Active ? theme[K.Fg] : ink.Mixed(baseColor, 0.2);
        var detail = Info.Branch;
        if (Info.Changes > 0) detail += detail.Length == 0 ? $"{Info.Changes} changed" : $"  •{Info.Changes}";
        if (textWidth > 6)
        {
            if (vertical)
            {
                var name = Ui.Text(Info.Name, 12, nameColor.Brush(), this, Info.Active ? FontWeights.SemiBold : null, textWidth);
                dc.DrawText(name, new Point(textX, 5));
                var under = Ui.Text(detail.Length == 0 ? Paths.AbbreviatingTilde(Info.Path) : detail, 10.5, theme.B(K.Muted), this, maxWidth: textWidth);
                dc.DrawText(under, new Point(textX, 22));
            }
            else
            {
                var whole = Info.Name + (detail.Length > 0 && bounds.Width > 150 ? "  " + detail : "");
                var text = Ui.Text(whole, 12, nameColor.Brush(), this, Info.Active ? FontWeights.SemiBold : null, textWidth);
                if (whole.Length > Info.Name.Length)
                {
                    text.SetForegroundBrush(theme.B(K.Muted), Info.Name.Length, whole.Length - Info.Name.Length);
                    text.SetFontSize(10.5, Info.Name.Length, whole.Length - Info.Name.Length);
                    text.SetFontWeight(FontWeights.Normal, Info.Name.Length, whole.Length - Info.Name.Length);
                }
                dc.DrawText(text, new Point(textX, (bounds.Height - text.Height) / 2));
            }
        }

        var r = CloseRect;
        if (hovering)
        {
            var cross = Ui.Icon(Icons.Close, 8, ink.Brush(), this);
            dc.DrawText(cross, new Point(r.Left + (r.Width - cross.Width) / 2, r.Top + (r.Height - cross.Height) / 2));
        }
        else if (Info.Unsaved)
        {
            dc.DrawEllipse(ink.Brush(), null, new Point(r.Left + r.Width / 2, r.Top + r.Height / 2), 3, 3);
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        pressed = true;
        closing = CloseRect.Contains(e.GetPosition(this));
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var end = e.GetPosition(this);
        var was = pressed;
        pressed = false;
        ReleaseMouseCapture();
        e.Handled = true;
        if (!was || !new Rect(RenderSize).Contains(end)) return;
        if (closing && CloseRect.Contains(end)) bar.Controller?.CloseWorkspace(Info.Id);
        else if (!closing) bar.Controller?.SwitchTo(Info.Id);
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton != MouseButton.Middle) return;
        bar.Controller?.CloseWorkspace(Info.Id);
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (bar.Controller is not { } controller) return;
        var info = Info;
        Make.PopUpAtMouse(Make.Menu(
            Make.Item("Close Workspace", () => controller.CloseWorkspace(info.Id)),
            Make.Item("Reveal in File Explorer", () => Shell32.Reveal(info.Path)),
            Make.Item("Copy Path", () => Shell32.Copy(info.Path)),
            null,
            Make.Item("Remove from Utopia", () => controller.ForgetWorkspace(info.Id))), this);
        e.Handled = true;
    }
}

// ----- Top bar -----

/// <summary>
/// The strip across the top of the window: the menu, the workspace tabs, and
/// a few buttons. The menus are behind one button, so that the tabs have
/// the width of the window, as they have in the Mac's title bar.
/// </summary>
internal sealed class TopBarView : DockPanel
{
    public WorkspaceBarView WorkspaceBar { get; } = new();
    /// <summary>Every menu of the app, as the menus of one menu: File, Edit, View and the rest.</summary>
    public ContextMenu Menu { get; } = new();
    private readonly IconButton menuButton;
    private readonly TextBlock titleLabel;
    private readonly List<IconButton> buttons;
    private readonly Border line = new() { Height = 1 };

    public TopBarView(MainWindowController controller)
    {
        Height = 34;
        LastChildFill = true;
        WorkspaceBar.Controller = controller;
        SetDock(line, Dock.Bottom);
        Children.Add(line);

        menuButton = new IconButton(Icons.Menu, 14, "Menu (Alt+M)") { Width = 34, Height = 26, Margin = new Thickness(4, 0, 4, 0) };
        menuButton.Tint = () => T.Of(K.TitleFg);
        menuButton.OnClick = ShowMenu;
        menuButton.Id("MainMenuButton");
        SetDock(menuButton, Dock.Left);
        Children.Add(menuButton);

        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        buttons =
        [
            new IconButton(Icons.Stack, 13, "Switch workspace (Ctrl+R)", controller.ShowWorkspaceSwitcher),
            new IconButton(Icons.Search, 13, "Open a file by name (Ctrl+P)", controller.ShowQuickOpen),
            new IconButton(Icons.Command, 13, "Command palette (Ctrl+Shift+P)", controller.ShowCommandPalette),
            new IconButton(Icons.Settings, 13, "Settings (Ctrl+,)", () => controller.ShowPane(PaneKind.Settings)),
        ];
        foreach (var button in buttons)
        {
            button.Width = 28;
            button.Height = 24;
            button.Tint = () => T.Of(K.TitleFg).Mixed(T.Of(K.TitleBg), 0.25);
            row.Children.Add(button);
        }
        SetDock(row, Dock.Right);
        Children.Add(row);

        titleLabel = new TextBlock
        {
            FontFamily = Ui.Font, FontSize = 12.5, FontWeight = FontWeights.SemiBold,
            TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var middle = new Grid();
        middle.Children.Add(titleLabel);
        middle.Children.Add(WorkspaceBar);
        Children.Add(middle);
        ApplyTheme();
    }

    /// <summary>Drops the menu from its button.</summary>
    public void ShowMenu() => Make.PopUp(Menu, menuButton);

    public bool ShowsWorkspaces
    {
        set
        {
            WorkspaceBar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            titleLabel.Visibility = value ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    public string Title
    {
        set => titleLabel.Text = value;
    }

    public void ApplyTheme()
    {
        Background = T.B(K.TitleBg);
        line.Background = T.B(K.Border);
        titleLabel.Foreground = T.B(K.TitleFg);
        menuButton.InvalidateVisual();
        foreach (var button in buttons) button.InvalidateVisual();
        WorkspaceBar.InvalidateVisual();
    }
}

// ----- Status bar -----

internal sealed record StatusSegment(string Text, string? Symbol = null, Action? Action = null);

internal sealed class StatusBarView : FrameworkElement
{
    private List<StatusSegment> left = [];
    private List<StatusSegment> right = [];
    private readonly List<(Rect Area, Action Run)> hits = [];

    public StatusBarView()
    {
        Height = 24;
        Notices.ThemeChanged += InvalidateVisual;
    }

    public List<StatusSegment> Left
    {
        get => left;
        set
        {
            left = value;
            InvalidateVisual();
        }
    }

    public List<StatusSegment> Right
    {
        get => right;
        set
        {
            right = value;
            InvalidateVisual();
        }
    }

    /// <summary>Everything the bar says, for checks to read.</summary>
    public string AllText => string.Join(" | ", left.Concat(right).Select(segment => segment.Text));

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override void OnRender(DrawingContext dc)
    {
        var theme = T.C;
        var bounds = new Rect(RenderSize);
        dc.DrawRectangle(theme.B(K.StatusBg), null, bounds);
        dc.DrawRectangle(theme.B(K.Border), null, new Rect(0, 0, bounds.Width, 1));
        hits.Clear();
        var color = theme.B(K.StatusFg);

        double WidthOf(StatusSegment s) => Math.Ceiling(Ui.Text(s.Text, 11.5, color, this).WidthIncludingTrailingWhitespace) + (s.Symbol is null ? 0 : 17);

        void Paint(StatusSegment s, double x)
        {
            var tx = x;
            if (s.Symbol is not null)
            {
                var icon = Ui.Icon(s.Symbol, 11, color, this);
                dc.DrawText(icon, new Point(tx, (bounds.Height - icon.Height) / 2 + 0.5));
                tx += 17;
            }
            var text = Ui.Text(s.Text, 11.5, color, this);
            dc.DrawText(text, new Point(tx, (bounds.Height - text.Height) / 2 + 0.5));
            if (s.Action is not null) hits.Add((new Rect(x - 6, 0, WidthOf(s) + 12, bounds.Height), s.Action));
        }

        double lx = 12;
        foreach (var s in left.Where(s => s.Text.Length > 0 || s.Symbol is not null))
        {
            Paint(s, lx);
            lx += WidthOf(s) + 18;
        }
        var rx = bounds.Width - 12;
        foreach (var s in Enumerable.Reverse(right).Where(s => s.Text.Length > 0))
        {
            var w = WidthOf(s);
            rx -= w;
            if (rx < lx) break;
            Paint(s, rx);
            rx -= 18;
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        foreach (var (area, run) in hits)
        {
            if (!area.Contains(p)) continue;
            run();
            e.Handled = true;
            return;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        Cursor = hits.Any(hit => hit.Area.Contains(p)) ? Cursors.Hand : Cursors.Arrow;
    }
}

// ----- Welcome -----

/// <summary>Shown when no workspace is open.</summary>
internal sealed class WelcomeView : Grid
{
    private readonly MainWindowController controller;
    private readonly TextBlock title = new() { Text = "Utopia", FontFamily = Ui.Font, FontSize = 34, FontWeight = FontWeights.Bold };
    private readonly TextBlock tagline = new()
    {
        Text = "Open a folder or a repository. Every one you open stays a click away — no new windows.",
        FontFamily = Ui.Font, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 16),
    };
    private readonly TextBlock recentHeader = new()
    {
        Text = "RECENT AND NEARBY", FontFamily = Ui.Font, FontSize = 10.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 30, 0, 8),
    };
    private readonly StackPanel recentList = new();
    private List<(string Name, string Path)> recents = [];

    public WelcomeView(MainWindowController controller)
    {
        this.controller = controller;
        var stack = new StackPanel { MaxWidth = 560, MinWidth = 200, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(40, 90, 40, 20) };
        stack.Children.Add(title);
        stack.Children.Add(tagline);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (var (text, action) in new (string, Action)[]
                 {
                     ("Open Folder…", controller.AddFolder),
                     ("Clone Repository…", () => controller.CloneRepository()),
                     ("Add Projects Folder…", controller.AddProjectsRoot),
                 })
        {
            var button = Make.Button(text, action);
            button.FontSize = 13;
            button.Padding = new Thickness(14, 6, 14, 7);
            button.Margin = new Thickness(0, 0, 10, 0);
            System.Windows.Automation.AutomationProperties.SetName(button, text);
            buttons.Children.Add(button);
        }
        stack.Children.Add(buttons);
        stack.Children.Add(recentHeader);
        stack.Children.Add(recentList);
        Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = stack });
        ApplyTheme();
    }

    public void Reload(List<(string Name, string Path)> items)
    {
        recents = [.. items.Take(10)];
        recentList.Children.Clear();
        var theme = T.C;
        foreach (var item in recents)
        {
            var text = new TextBlock { FontFamily = Ui.Font, TextTrimming = TextTrimming.CharacterEllipsis, Cursor = Cursors.Hand, Margin = new Thickness(0, 3, 0, 4) };
            text.Inlines.Add(new System.Windows.Documents.Run(item.Name) { FontSize = 13, FontWeight = FontWeights.Medium, Foreground = theme.B(K.Accent) });
            text.Inlines.Add(new System.Windows.Documents.Run("   " + Paths.AbbreviatingTilde(Paths.Parent(item.Path))) { FontSize = 11.5, Foreground = theme.B(K.Muted) });
            var path = item.Path;
            text.MouseLeftButtonUp += (_, _) => controller.OpenWorkspace(path);
            System.Windows.Automation.AutomationProperties.SetName(text, item.Name);
            recentList.Children.Add(text);
        }
        recentHeader.Visibility = recents.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ApplyTheme();
    }

    public void ApplyTheme()
    {
        Background = T.B(K.Bg);
        title.Foreground = T.B(K.Fg);
        tagline.Foreground = T.B(K.Muted);
        recentHeader.Foreground = T.B(K.Muted);
    }
}
