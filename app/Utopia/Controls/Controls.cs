using System.Windows.Controls.Primitives;

namespace Utopia;

/// <summary>A borderless button showing an icon, which runs an action.</summary>
internal sealed class IconButton : FrameworkElement
{
    private bool hovering;
    private bool pressed;

    public string Glyph { get; set; }
    public double GlyphSize { get; set; }
    public Action? OnClick { get; set; }
    /// <summary>The colour of the icon; the tab bar and the title strip each have their own.</summary>
    public Func<Color>? Tint { get; set; }

    public IconButton(string glyph, double size = 13, string? tooltip = null, Action? onClick = null)
    {
        Glyph = glyph;
        GlyphSize = size;
        OnClick = onClick;
        Width = 24;
        Height = 22;
        if (tooltip is not null) ToolTip = tooltip;
        Focusable = false;
        Cursor = Cursors.Arrow;
        System.Windows.Automation.AutomationProperties.SetName(this, tooltip ?? glyph);
    }

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override void OnMouseEnter(MouseEventArgs e) { hovering = true; InvalidateVisual(); }

    protected override void OnMouseLeave(MouseEventArgs e) { hovering = false; pressed = false; InvalidateVisual(); }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        pressed = true;
        CaptureMouse();
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        var inside = pressed && new Rect(RenderSize).Contains(e.GetPosition(this));
        pressed = false;
        ReleaseMouseCapture();
        InvalidateVisual();
        e.Handled = true;
        if (inside) OnClick?.Invoke();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var tint = Tint?.Invoke() ?? T.Of(K.SidebarFg);
        if (hovering)
        {
            dc.DrawRoundedRectangle(tint.WithAlpha(pressed ? 0.24 : 0.13).Brush(), null, new Rect(RenderSize), 4, 4);
        }
        var icon = Ui.Icon(Glyph, GlyphSize, (IsEnabled ? tint : tint.WithAlpha(0.4)).Brush(), this);
        dc.DrawText(icon, new Point((ActualWidth - icon.Width) / 2, (ActualHeight - icon.Height) / 2));
    }
}

/// <summary>Small makers of the app's ordinary parts, in the theme's colours.</summary>
internal static class Make
{
    public static TextBlock Label(string text = "", double size = 12, FontWeight? weight = null, K color = K.Fg, bool wrap = false)
    {
        var label = new TextBlock
        {
            Text = text,
            FontFamily = Ui.Font,
            FontSize = size,
            FontWeight = weight ?? FontWeights.Normal,
            TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Themed.Follow(label, () => label.Foreground = T.B(color));
        return label;
    }

    /// <summary>A push button that runs an action.</summary>
    public static Button Button(string title, Action onClick, bool primary = false)
    {
        var button = new Button
        {
            Content = title,
            FontFamily = Ui.Font,
            FontSize = 12,
            Padding = new Thickness(12, 4, 12, 5),
            MinHeight = 26,
            VerticalAlignment = VerticalAlignment.Center,
            IsDefault = primary,
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>A one-line box to type in.</summary>
    public static TextBox Field(string placeholder = "", double size = 12.5)
    {
        var field = new TextBox
        {
            FontFamily = Ui.Font,
            FontSize = size,
            Padding = new Thickness(6, 3, 6, 4),
            VerticalContentAlignment = VerticalAlignment.Center,
            BorderThickness = new Thickness(1),
            MinHeight = 26,
        };
        if (placeholder.Length > 0)
        {
            field.ToolTip = placeholder;
            System.Windows.Automation.AutomationProperties.SetName(field, placeholder);
            Placeholder.Set(field, placeholder);
        }
        Themed.Follow(field, () =>
        {
            field.Background = T.B(K.InputBg);
            field.Foreground = T.B(K.InputFg);
            field.BorderBrush = T.B(K.InputBorder);
            field.CaretBrush = T.B(K.InputFg);
            field.SelectionBrush = T.B(K.Accent);
        });
        return field;
    }

    public static CheckBox Check(string title, bool on, Action<bool> changed)
    {
        var box = new CheckBox { Content = title, IsChecked = on, FontFamily = Ui.Font, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        box.Checked += (_, _) => changed(true);
        box.Unchecked += (_, _) => changed(false);
        Themed.Follow(box, () => box.Foreground = T.B(K.Fg));
        return box;
    }

    public static MenuItem Item(string title, Action run, string? shortcut = null, bool enabled = true, bool? check = null)
    {
        var item = new MenuItem { Header = title.Replace("_", "__"), IsEnabled = enabled };
        if (!string.IsNullOrEmpty(shortcut)) item.InputGestureText = shortcut;
        if (check is { } on)
        {
            // Under the Fluent theme an item shows its tick only when it is checkable.
            item.IsCheckable = true;
            item.IsChecked = on;
        }
        item.Click += (_, _) => run();
        return item;
    }

    /// <summary>A line of words in a menu that is not a command.</summary>
    public static MenuItem Heading(string title) => new() { Header = title.Replace("_", "__"), IsEnabled = false };

    /// <summary>An item that opens a menu of its own.</summary>
    public static MenuItem Submenu(string title) => new() { Header = title.Replace("_", "__") };

    /// <summary>
    /// The menu of a box of text: cut, copy and the rest, with what extensions
    /// offer below them. It is made afresh each time it opens.
    /// </summary>
    public static void TextMenu(FrameworkElement field, IInputElement target, bool editable)
    {
        MenuItem Standard(string title, RoutedUICommand command) => new() { Header = title, Command = command, CommandTarget = target };
        field.ContextMenu = new ContextMenu();
        field.ContextMenuOpening += (_, _) =>
        {
            var menu = editable
                ? Menu(Standard("Cut", ApplicationCommands.Cut), Standard("Copy", ApplicationCommands.Copy), Standard("Paste", ApplicationCommands.Paste))
                : Menu(Standard("Copy", ApplicationCommands.Copy));
            menu.Items.Add(Standard("Select All", ApplicationCommands.SelectAll));
            Ui.Ancestor<DockGroupView>(field)?.AddExtensionItems(menu);
            field.ContextMenu = menu;
        };
    }

    public static ContextMenu Menu(params object?[] items)
    {
        var menu = new ContextMenu();
        foreach (var item in items)
        {
            if (item is null) menu.Items.Add(new Separator());
            else menu.Items.Add(item);
        }
        return menu;
    }

    /// <summary>Shows a menu under a view, as a button's menu drops from it.</summary>
    public static void PopUp(ContextMenu menu, UIElement under)
    {
        menu.PlacementTarget = under;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    public static void PopUpAtMouse(ContextMenu menu, UIElement over)
    {
        menu.PlacementTarget = over;
        menu.Placement = PlacementMode.MousePoint;
        menu.IsOpen = true;
    }
}

/// <summary>Keeps a view in the theme's colours: the work runs now, and again whenever the theme changes, for as long as the view is on screen.</summary>
internal static class Themed
{
    public static void Follow(FrameworkElement view, Action apply)
    {
        apply();
        var listening = false;
        void Listen()
        {
            if (listening) return;
            listening = true;
            Notices.ThemeChanged += apply;
        }
        view.Loaded += (_, _) =>
        {
            apply();
            Listen();
        };
        view.Unloaded += (_, _) =>
        {
            if (!listening) return;
            listening = false;
            Notices.ThemeChanged -= apply;
        };
    }
}

/// <summary>Grey words in an empty box, saying what goes there.</summary>
internal static class Placeholder
{
    public static void Set(TextBox field, string text)
    {
        var hint = new TextBlock
        {
            Text = text,
            IsHitTestVisible = false,
            FontFamily = Ui.Font,
            FontSize = field.FontSize,
            Margin = new Thickness(9, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        // One adorner for the box, for as long as it lives. A box that is
        // shown again somewhere else (a pane moved to another window) has
        // another layer to be drawn on, and its words move there with it.
        HintAdorner? adorner = null;
        System.Windows.Documents.AdornerLayer? home = null;
        void Place()
        {
            var layer = AdornerLayerFor(field);
            if (layer is null) return;
            if (!ReferenceEquals(layer, home))
            {
                if (adorner is not null) home?.Remove(adorner);
                adorner ??= new HintAdorner(field, hint);
                layer.Add(adorner);
                home = layer;
            }
            Update();
        }
        void Update()
        {
            hint.Foreground = T.B(K.Muted);
            hint.Visibility = field.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        field.Loaded += (_, _) =>
        {
            Notices.ThemeChanged -= Update;
            Notices.ThemeChanged += Update;
            Place();
        };
        field.TextChanged += (_, _) => Update();
        field.Unloaded += (_, _) => Notices.ThemeChanged -= Update;
    }

    private static System.Windows.Documents.AdornerLayer? AdornerLayerFor(Visual visual) =>
        System.Windows.Documents.AdornerLayer.GetAdornerLayer(visual);

    private sealed class HintAdorner : System.Windows.Documents.Adorner
    {
        private readonly TextBlock hint;

        public HintAdorner(UIElement adorned, TextBlock hint) : base(adorned)
        {
            this.hint = hint;
            IsHitTestVisible = false;
            AddVisualChild(hint);
        }

        protected override int VisualChildrenCount => 1;
        protected override Visual GetVisualChild(int index) => hint;

        protected override Size ArrangeOverride(Size finalSize)
        {
            hint.Arrange(new Rect(finalSize));
            return finalSize;
        }

        protected override Size MeasureOverride(Size constraint)
        {
            hint.Measure(constraint);
            return AdornedElement.RenderSize;
        }
    }
}

/// <summary>A plain panel that fills itself with one of the theme's colours.</summary>
internal class Filled : Grid
{
    public Filled(K color)
    {
        Themed.Follow(this, () => Background = T.B(color));
    }
}
