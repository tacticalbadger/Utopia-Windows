using System.Globalization;
using System.Windows.Threading;

namespace Utopia.Support;

/// <summary>The window's thread, and small things every view needs.</summary>
internal static class Ui
{
    private static Dispatcher Dispatcher => Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;

    /// <summary>Runs work on the window's thread, after whatever it is doing now.</summary>
    public static void Post(Action work)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(DispatcherPriority.Normal, work);
    }

    /// <summary>Runs work on the window's thread once it has nothing else to do: after layout and drawing.</summary>
    public static void Idle(Action work)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, work);
    }

    /// <summary>Runs work on the window's thread after a wait.</summary>
    public static DispatcherTimer After(double seconds, Action work)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromSeconds(Math.Max(0, seconds)) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            using var doing = Perf.Doing(work);
            work();
        };
        timer.Start();
        return timer;
    }

    /// <summary>Runs work on the window's thread again and again.</summary>
    public static DispatcherTimer Every(double seconds, Action work)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher) { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) =>
        {
            using var doing = Perf.Doing(work);
            work();
        };
        timer.Start();
        return timer;
    }

    public static bool OnUiThread => Application.Current?.Dispatcher.CheckAccess() ?? true;

    /// <summary>How many device pixels one unit of layout is on the display that shows a view.</summary>
    public static double PixelsPerDip(Visual? visual)
    {
        if (visual is not null && PresentationSource.FromVisual(visual) is { CompositionTarget: { } target })
        {
            return target.TransformToDevice.M11;
        }
        return 1.0;
    }

    /// <summary>The font the app's own labels, tabs and lists are drawn in.</summary>
    public static readonly FontFamily Font = new("Segoe UI Variable Text, Segoe UI");

    /// <summary>Windows' own icons: Segoe Fluent Icons on Windows 11, Segoe MDL2 Assets on Windows 10.</summary>
    public static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");

    public static Typeface Face(FontWeight? weight = null) =>
        new(Font, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal);

    /// <summary>A line of text ready to be drawn, cut short with an ellipsis at <paramref name="maxWidth"/>.</summary>
    public static FormattedText Text(string text, double size, Brush brush, Visual? visual, FontWeight? weight = null,
        double maxWidth = 0, FontFamily? family = null)
    {
        var face = family is null ? Face(weight) : new Typeface(family, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal);
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, face, size, brush, PixelsPerDip(visual))
        {
            Trimming = TextTrimming.CharacterEllipsis,
            MaxLineCount = 1,
        };
        if (maxWidth > 0) formatted.MaxTextWidth = maxWidth;
        return formatted;
    }

    /// <summary>The font for the few icons Windows' icon font lacks: they are ordinary symbols.</summary>
    public static readonly FontFamily SymbolFont = new("Segoe UI Symbol, Segoe UI");

    /// <summary>Which font draws an icon: Windows' icons are in the private-use part of Unicode.</summary>
    public static FontFamily FontFor(string glyph) =>
        glyph.Length > 0 && glyph[0] >= '\uE000' && glyph[0] <= '\uF8FF' ? IconFont : SymbolFont;

    /// <summary>An icon, ready to be drawn.</summary>
    public static FormattedText Icon(string glyph, double size, Brush brush, Visual? visual) =>
        new(glyph, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(FontFor(glyph), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, brush, PixelsPerDip(visual));

    /// <summary>The nearest ancestor of a kind, the element itself included.</summary>
    public static T? Ancestor<T>(DependencyObject? from) where T : DependencyObject
    {
        for (var current = from; current is not null; current = ParentOf(current))
        {
            if (current is T found) return found;
        }
        return null;
    }

    /// <summary>What an element is in: on screen, or failing that in the tree it was built as.</summary>
    public static DependencyObject? ParentOf(DependencyObject child)
    {
        if (child is Visual or System.Windows.Media.Media3D.Visual3D)
        {
            return VisualTreeHelper.GetParent(child) ?? LogicalTreeHelper.GetParent(child);
        }
        return LogicalTreeHelper.GetParent(child);
    }

    /// <summary>The first descendant of a kind, searched level by level.</summary>
    public static T? Descendant<T>(DependencyObject? from) where T : DependencyObject
    {
        if (from is null) return null;
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(from);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (current is T found && !ReferenceEquals(current, from)) return found;
            var count = current is Visual ? VisualTreeHelper.GetChildrenCount(current) : 0;
            for (var i = 0; i < count; i++) queue.Enqueue(VisualTreeHelper.GetChild(current, i));
        }
        return null;
    }

    /// <summary>Takes a view out of whatever holds it, so that it can be put somewhere else.</summary>
    public static void Detach(FrameworkElement view)
    {
        switch (view.Parent)
        {
            case Panel panel: panel.Children.Remove(view); break;
            case Decorator decorator: decorator.Child = null; break;
            case ContentControl content: content.Content = null; break;
            case ContentPresenter presenter: presenter.Content = null; break;
        }
    }

    public static void Beep() => System.Media.SystemSounds.Beep.Play();
}

/// <summary>Runs the latest of a burst of calls once things go quiet.</summary>
internal sealed class Debouncer(double delay)
{
    private DispatcherTimer? timer;

    public void Call(Action work)
    {
        timer?.Stop();
        timer = Ui.After(delay, work);
    }

    public void Cancel()
    {
        timer?.Stop();
        timer = null;
    }
}

/// <summary>What the Mac app posts through its notification centre: things every part of the app may want to hear.</summary>
internal static class Notices
{
    public static event Action? ThemeChanged;
    /// <summary>The list of themes on offer changed; the theme in use did not.</summary>
    public static event Action? ThemeCatalogChanged;
    public static event Action? SettingsChanged;
    public static event Action? ExtensionsChanged;
    /// <summary>What is known of the extensions on this PC was read again: a list of them draws again. Nothing that runs is restarted for it.</summary>
    public static event Action? ExtensionListChanged;
    public static event Action? UpdateChanged;
    public static event Action? AllianceChanged;
    /// <summary>What a workspace's extensions offer to open changed.</summary>
    public static event Action<WorkspaceController>? ExtensionMenusChanged;

    public static void PostThemeChanged() => ThemeChanged?.Invoke();
    public static void PostThemeCatalogChanged() => ThemeCatalogChanged?.Invoke();
    public static void PostSettingsChanged() => SettingsChanged?.Invoke();
    public static void PostExtensionsChanged() => ExtensionsChanged?.Invoke();
    public static void PostExtensionListChanged() => ExtensionListChanged?.Invoke();
    public static void PostUpdateChanged() => UpdateChanged?.Invoke();
    public static void PostAllianceChanged() => AllianceChanged?.Invoke();
    public static void PostExtensionMenusChanged(WorkspaceController workspace) => ExtensionMenusChanged?.Invoke(workspace);
}

/// <summary>
/// Whether the app is drawing something over its panes: where a dragged pane
/// would land, or a palette. A web page is a window of its own inside the
/// app's, which nothing the app draws can cover, so pages listen for this
/// and stand aside meanwhile.
/// </summary>
internal static class Overlays
{
    private static int open;

    public static bool Any => open > 0;

    public static event Action? Changed;

    public static void Begin()
    {
        if (++open == 1) Changed?.Invoke();
    }

    public static void End()
    {
        if (open > 0 && --open == 0) Changed?.Invoke();
    }
}

/// <summary>Names for what the checks of the real window, and screen readers, find things by.</summary>
internal static class Automation
{
    /// <summary>The id the end-to-end checks and screen readers find an element by.</summary>
    public static T Id<T>(this T element, string id) where T : DependencyObject
    {
        System.Windows.Automation.AutomationProperties.SetAutomationId(element, id);
        return element;
    }

    public static T Named<T>(this T element, string name) where T : DependencyObject
    {
        System.Windows.Automation.AutomationProperties.SetName(element, name);
        return element;
    }

    /// <summary>A quiet grey for lines between things, readable on light and on dark.</summary>
    public static Brush Hairline { get; } = Frozen(new SolidColorBrush(Colors.Gray) { Opacity = 0.3 });

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}

/// <summary>
/// Says a panel is a place of its own to screen readers and to the checks:
/// panels and borders are otherwise invisible to them.
/// </summary>
internal sealed class LandmarkPeer(FrameworkElement owner) : System.Windows.Automation.Peers.FrameworkElementAutomationPeer(owner)
{
    protected override System.Windows.Automation.Peers.AutomationControlType GetAutomationControlTypeCore() =>
        System.Windows.Automation.Peers.AutomationControlType.Pane;

    protected override string GetClassNameCore() => Owner.GetType().Name;

    protected override bool IsControlElementCore() => true;

    protected override bool IsContentElementCore() => true;
}

/// <summary>A border that can be found by its id: see <see cref="LandmarkPeer"/>.</summary>
internal sealed class Landmark : Border
{
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new LandmarkPeer(this);
}
