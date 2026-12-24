using System.Globalization;
using Utopia.Updates;

namespace Utopia;

/// <summary>The settings, as a page that scrolls. It is a pane in a workspace, and a window of its own when none is open.</summary>
internal sealed class SettingsView : ScrollViewer
{
    private readonly StackPanel page = new() { Margin = new Thickness(24), MaxWidth = 760, HorizontalAlignment = HorizontalAlignment.Left };
    private string filter = "";
    private bool building;
    private bool wantsFilterFocus;

    private static Settings S => AppState.Shared.Settings;

    /// <summary>The fonts on this PC whose letters are all one width.</summary>
    private static readonly Lazy<List<string>> MonospacedFamilies = new(() =>
    {
        var found = new List<string>();
        foreach (var family in Fonts.SystemFontFamilies)
        {
            try
            {
                var face = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                if (!face.TryGetGlyphTypeface(out var glyphs)) continue;
                var map = glyphs.CharacterToGlyphMap;
                if (!map.TryGetValue('i', out var narrow) || !map.TryGetValue('W', out var wide)) continue;
                if (Math.Abs(glyphs.AdvanceWidths[narrow] - glyphs.AdvanceWidths[wide]) < 0.001) found.Add(family.Source);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { }
        }
        found.Sort(StringComparer.CurrentCultureIgnoreCase);
        return found;
    });

    public SettingsView()
    {
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Content = page;
        Focusable = false;
        Loaded += (_, _) =>
        {
            Unhook();
            Notices.ThemeChanged += Rebuild;
            // The themes extensions bring are read after launch, and may arrive
            // while the settings are on show.
            Notices.ThemeCatalogChanged += Rebuild;
            Notices.SettingsChanged += Rebuild;
            Notices.UpdateChanged += Rebuild;
            Rebuild();
        };
        Unloaded += (_, _) => Unhook();
        Rebuild();
    }

    private void Unhook()
    {
        Notices.ThemeChanged -= Rebuild;
        Notices.ThemeCatalogChanged -= Rebuild;
        Notices.SettingsChanged -= Rebuild;
        Notices.UpdateChanged -= Rebuild;
    }

    private void Set(Action<Settings> change)
    {
        if (building) return;
        AppState.Shared.Update(change);
    }

    private StackPanel Section(string title, string? note = null)
    {
        var section = new StackPanel { Margin = new Thickness(0, 0, 0, 28) };
        section.Children.Add(Make.Label(title, 15, FontWeights.SemiBold));
        if (note is not null)
        {
            var text = Make.Label(note, 12, color: K.Muted, wrap: true);
            text.Margin = new Thickness(0, 8, 0, 0);
            section.Children.Add(text);
        }
        page.Children.Add(section);
        return section;
    }

    private static StackPanel Line(params UIElement[] items)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        foreach (var item in items)
        {
            if (item is FrameworkElement element && element.Margin == default) element.Margin = new Thickness(0, 0, 18, 0);
            line.Children.Add(item);
        }
        return line;
    }

    /// <summary>A number with a button either side of it.</summary>
    private StackPanel Stepper(string label, Func<double> get, Action<double> set, double least, double most, double step, string format)
    {
        var text = Make.Label(string.Format(CultureInfo.CurrentCulture, label, get().ToString(format, CultureInfo.CurrentCulture)), 12.5);
        text.Margin = new Thickness(0, 0, 8, 0);
        Button Small(string glyph, double by)
        {
            var button = Make.Button(glyph, () => Set(_ => set(Math.Clamp(get() + by, least, most))));
            button.MinHeight = 22;
            button.MinWidth = 26;
            button.Padding = new Thickness(4, 0, 4, 1);
            button.Margin = new Thickness(0, 0, 2, 0);
            System.Windows.Automation.AutomationProperties.SetName(button, (by < 0 ? "Less: " : "More: ") + label);
            return button;
        }
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(text);
        row.Children.Add(Small("−", -step));
        row.Children.Add(Small("+", step));
        return row;
    }

    private void Rebuild()
    {
        var scroll = VerticalOffset;
        building = true;
        try
        {
            page.Children.Clear();
            Background = T.B(K.Bg);
            ThemeSection();
            ColorSection();
            FontSection();
            EditorSection();
            WorkspaceSection();
            TerminalSection();
            ClaudeSection();
            UpdateSection();
        }
        finally { building = false; }
        ScrollToVerticalOffset(scroll);
    }

    private void ThemeSection()
    {
        var section = Section("Theme", "Utopia uses VS Code's theme format. Themes from the copy of VS Code on this PC are listed here too, and the Extensions pane installs more.");
        var field = Make.Field("Filter themes");
        field.Text = filter;
        field.Width = 280;
        field.HorizontalAlignment = HorizontalAlignment.Left;
        field.Margin = new Thickness(0, 10, 0, 0);
        field.TextChanged += (_, _) =>
        {
            if (building) return;
            filter = field.Text;
            wantsFilterFocus = true;
            Rebuild();
        };
        section.Children.Add(field);
        if (wantsFilterFocus)
        {
            wantsFilterFocus = false;
            Ui.Post(() =>
            {
                field.Focus();
                field.CaretIndex = field.Text.Length;
            });
        }
        var list = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var wanted = ThemeManager.Shared.Catalog.Where(theme => filter.Length == 0 || theme.Name.Contains(filter, StringComparison.CurrentCultureIgnoreCase));
        foreach (var group in wanted.GroupBy(theme => theme.Source))
        {
            var heading = Make.Label(group.Key.ToUpperInvariant(), 10.5, FontWeights.SemiBold, K.Muted);
            heading.Margin = new Thickness(10, 10, 10, 4);
            list.Children.Add(heading);
            foreach (var theme in group)
            {
                var selected = theme.Id == S.ThemeId;
                var row = new DockPanel { Background = selected ? T.B(K.ListActiveBg) : Brushes.Transparent, Cursor = Cursors.Hand };
                var icon = new TextBlock
                {
                    Text = selected ? Icons.CheckCircle : theme.Kind == "light" ? Icons.Sun : Icons.Moon,
                    FontFamily = Ui.IconFont, FontSize = 12, Width = 16, Margin = new Thickness(10, 5, 8, 5),
                    Foreground = selected ? T.B(K.Accent) : T.B(K.Muted), VerticalAlignment = VerticalAlignment.Center,
                };
                var name = Make.Label(theme.Name, 12.5, color: K.SidebarFg);
                row.Children.Add(icon);
                row.Children.Add(name);
                var held = theme;
                row.MouseLeftButtonUp += (_, _) => ThemeManager.Shared.Select(held);
                System.Windows.Automation.AutomationProperties.SetName(row, theme.Name);
                list.Children.Add(row);
            }
        }
        section.Children.Add(new Border
        {
            Child = list, Background = T.B(K.SidebarBg), CornerRadius = new CornerRadius(8), MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 320, Margin = new Thickness(0, 10, 0, 0),
        });
    }

    /// <summary>A colour as a swatch and its "#rrggbb", which can be typed over.</summary>
    private StackPanel ColorField(string label, Func<string> get, Action<string> set)
    {
        var swatch = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), BorderBrush = T.B(K.Border),
            Background = (ColorExtensions.Hex(get()) ?? Colors.White).Brush(), Margin = new Thickness(0, 0, 6, 0),
        };
        var field = Make.Field(label, 12);
        field.Text = get();
        field.Width = 82;
        field.FontFamily = new FontFamily(ThemeManager.DefaultCodeFont);
        void Commit()
        {
            if (ColorExtensions.Hex(field.Text) is not { } color || color.HexString() == get()) return;
            Set(_ => set(color.HexString()));
        }
        field.LostKeyboardFocus += (_, _) => Commit();
        field.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Commit();
        };
        var name = Make.Label(label, 12);
        name.Margin = new Thickness(0, 0, 6, 0);
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(name);
        row.Children.Add(swatch);
        row.Children.Add(field);
        return row;
    }

    private void ColorSection()
    {
        var section = Section("Text colours", "Pick the text and background colours yourself, the way a terminal profile works. They replace the theme's own colours everywhere: editor, terminal and side panes.");
        var o = S.Overrides;
        var use = Make.Check("Use my own text colours", o.Enabled, on => Set(settings => settings.Overrides.Enabled = on));
        use.Margin = new Thickness(0, 10, 0, 0);
        section.Children.Add(use);
        if (!o.Enabled) return;
        section.Children.Add(Line(
            ColorField("Text", () => S.Overrides.Foreground, value => S.Overrides.Foreground = value),
            ColorField("Background", () => S.Overrides.Background, value => S.Overrides.Background = value),
            ColorField("Cursor", () => S.Overrides.Cursor, value => S.Overrides.Cursor = value),
            ColorField("Selection", () => S.Overrides.Selection, value => S.Overrides.Selection = value)));
        var keep = Make.Check("Keep the theme's syntax colours on top", o.KeepSyntaxColors, on => Set(settings => settings.Overrides.KeepSyntaxColors = on));
        keep.Margin = new Thickness(0, 10, 0, 0);
        section.Children.Add(keep);
        var presets = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        foreach (var preset in ColorPreset.All)
        {
            var held = preset;
            var label = new TextBlock
            {
                Text = preset.Name, FontFamily = new FontFamily(ThemeManager.DefaultCodeFont), FontSize = 11.5, FontWeight = FontWeights.Medium,
                Foreground = (ColorExtensions.Hex(preset.Foreground) ?? Colors.White).Brush(),
            };
            var chip = new Border
            {
                Child = label, Padding = new Thickness(9, 6, 9, 6), CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 0, 8, 6),
                Background = (ColorExtensions.Hex(preset.Background) ?? Colors.Black).Brush(), BorderBrush = T.B(K.Border), BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
            };
            chip.MouseLeftButtonUp += (_, _) => Set(settings =>
            {
                settings.Overrides.Foreground = held.Foreground;
                settings.Overrides.Background = held.Background;
                settings.Overrides.Cursor = held.Cursor;
                settings.Overrides.Selection = held.Selection;
            });
            System.Windows.Automation.AutomationProperties.SetName(chip, preset.Name);
            presets.Children.Add(chip);
        }
        section.Children.Add(presets);
    }

    private void FontSection()
    {
        var section = Section("Font");
        var picker = new ComboBox { Width = 260, FontFamily = Ui.Font, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        picker.Items.Add("System Monospaced");
        foreach (var family in MonospacedFamilies.Value) picker.Items.Add(family);
        picker.SelectedItem = S.FontName.Length == 0 ? "System Monospaced" : (object)(MonospacedFamilies.Value.FirstOrDefault(f => f == S.FontName) ?? "System Monospaced");
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedItem is not string chosen) return;
            Set(settings => settings.FontName = chosen == "System Monospaced" ? "" : chosen);
        };
        section.Children.Add(Line(
            picker,
            Stepper("Editor {0} pt", () => S.FontSize, value => S.FontSize = value, 8, 32, 1, "0"),
            Stepper("Terminal {0} pt", () => S.TerminalFontSize, value => S.TerminalFontSize = value, 8, 32, 0.5, "0.0")));
    }

    private void EditorSection()
    {
        var section = Section("Editor");
        section.Children.Add(Line(
            Stepper("Tab width {0}", () => S.TabWidth, value => S.TabWidth = (int)value, 1, 8, 1, "0"),
            Make.Check("Insert spaces for Tab", S.InsertSpaces, on => Set(settings => settings.InsertSpaces = on)),
            Make.Check("Wrap long lines", S.WordWrap, on => Set(settings => settings.WordWrap = on))));
        section.Children.Add(Line(
            Make.Check("Show hidden files in the Explorer", S.ShowHiddenFiles, on => Set(settings => settings.ShowHiddenFiles = on)),
            Make.Check("Format a file when it is saved", S.FormatOnSave, on => Set(settings => settings.FormatOnSave = on)),
            Make.Check("Start language servers found on this PC", S.CodeIntelligence, on => Set(settings => settings.CodeIntelligence = on))));
    }

    private void WorkspaceSection()
    {
        var section = Section("Workspaces", "Every folder inside a projects folder is offered in the workspace switcher (Ctrl+R), so you never need to browse for it.");
        var picker = new ComboBox { Width = 140, FontFamily = Ui.Font, FontSize = 12.5 };
        (string Title, string Value)[] places = [("Top", "top"), ("Left", "left"), ("Right", "right"), ("Hidden", "hidden")];
        foreach (var place in places) picker.Items.Add(place.Title);
        picker.SelectedIndex = Math.Max(0, Array.FindIndex(places, place => place.Value == S.WorkspaceBar));
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0) return;
            var value = places[picker.SelectedIndex].Value;
            Set(settings => settings.WorkspaceBar = value);
        };
        var label = Make.Label("Workspace bar", 12.5);
        label.Margin = new Thickness(0, 0, 8, 0);
        section.Children.Add(Line(label, picker));
        foreach (var folder in S.ProjectRoots.ToList())
        {
            var row = new DockPanel { MaxWidth = 460, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 320, Margin = new Thickness(0, 8, 0, 0) };
            var remove = Make.Button("Remove", () => Set(settings => settings.ProjectRoots.RemoveAll(other => Paths.Same(other, folder))));
            DockPanel.SetDock(remove, Dock.Right);
            row.Children.Add(remove);
            var name = Make.Label(Paths.AbbreviatingTilde(folder), 12);
            name.FontFamily = new FontFamily(ThemeManager.DefaultCodeFont);
            row.Children.Add(name);
            section.Children.Add(row);
        }
        var add = Make.Button("Add Projects Folder…", () =>
        {
            if (Dialog.ChooseFolder("Choose a folder that holds your projects", "Add") is not { } path) return;
            Set(settings =>
            {
                if (!settings.ProjectRoots.Contains(path, Paths.Comparer)) settings.ProjectRoots.Add(path);
            });
        });
        add.HorizontalAlignment = HorizontalAlignment.Left;
        add.Margin = new Thickness(0, 10, 0, 0);
        section.Children.Add(add);
    }

    /// <summary>A box for a line of text that is saved when the box is left, or at Enter.</summary>
    private TextBox Committed(string placeholder, string value, Action<Settings, string> save)
    {
        var field = Make.Field(placeholder, 12);
        field.Text = value;
        field.Width = 360;
        field.HorizontalAlignment = HorizontalAlignment.Left;
        field.FontFamily = new FontFamily(ThemeManager.DefaultCodeFont);
        field.Margin = new Thickness(0, 10, 0, 0);
        void Commit()
        {
            if (field.Text == value) return;
            var text = field.Text;
            Set(settings => save(settings, text));
        }
        field.LostKeyboardFocus += (_, _) => Commit();
        field.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) Commit();
        };
        return field;
    }

    private void TerminalSection()
    {
        var section = Section("Terminal", "A terminal runs PowerShell: PowerShell 7 if it is installed, else Windows PowerShell. Name another program here to run that instead, for example “cmd” or “C:\\Program Files\\Git\\bin\\bash.exe -l”.");
        section.Children.Add(Committed("Shell (empty for PowerShell)", S.Shell, (settings, text) => settings.Shell = text));
    }

    private void ClaudeSection()
    {
        var section = Section("Claude", "The Claude pane runs Claude Code in the workspace folder, using your own sign-in. Change the command to pass options, for example “claude --continue”.");
        section.Children.Add(Committed("Command", S.ClaudeCommand, (settings, text) => settings.ClaudeCommand = text));
        var auto = Make.Check("Start Claude Code as soon as a workspace shows its pane", S.ClaudeAutoStart, on => Set(settings => settings.ClaudeAutoStart = on));
        auto.Margin = new Thickness(0, 10, 0, 0);
        section.Children.Add(auto);
    }

    private void UpdateSection()
    {
        var section = Section("Updates", "Utopia looks on GitHub for a new version once a day, shows what changed, and installs it when you agree. It installs an update only if it carries the developer's signature.");
        var auto = Make.Check("Look for a new version once a day", S.AutoUpdate, on => Set(settings => settings.AutoUpdate = on));
        auto.Margin = new Thickness(0, 10, 0, 0);
        section.Children.Add(auto);
        var check = Make.Button("Check Now", () => UpdateCenter.Shared.Check(asked: true));
        var summary = Make.Label(UpdateCenter.Shared.Summary, 12, color: K.Muted, wrap: true);
        summary.MaxWidth = 520;
        section.Children.Add(Line(check, summary));
    }
}

internal sealed class SettingsPane(WorkspaceController workspace, PaneRef pane) : Pane(workspace, pane)
{
    private readonly SettingsView view = new();

    public override FrameworkElement View => view;
}
