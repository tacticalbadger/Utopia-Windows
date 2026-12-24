using System.Globalization;

namespace Utopia;

/// <summary>The colours every part of the app draws with.</summary>
internal enum K
{
    Bg, Fg, SidebarBg, SidebarFg, TabBarBg, TabActiveBg, TabInactiveBg, TabActiveFg, TabInactiveFg, TabAccent,
    Border, StatusBg, StatusFg, TitleBg, TitleFg, PanelBg, Selection, LineHighlight, Cursor,
    LineNumber, LineNumberActive, Accent, ListActiveBg, ListActiveFg, ListHoverBg,
    InputBg, InputFg, InputBorder, ButtonBg, ButtonFg, Muted,
    Added, Modified, Deleted, Untracked, Conflict, Error, Warning, DiffAddBg, DiffDelBg, TermBg, TermFg,
}

internal static class ColorExtensions
{
    /// <summary>"#rgb", "#rrggbb" or "#rrggbbaa".</summary>
    public static Color? Hex(string? hex)
    {
        var s = (hex ?? "").Trim();
        if (!s.StartsWith('#')) return null;
        s = s[1..];
        if (s.Length is 3 or 4) s = string.Concat(s.Select(c => $"{c}{c}"));
        if (s.Length is not (6 or 8) || !ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return null;
        if (s.Length == 8)
        {
            return Color.FromArgb((byte)(value & 0xff), (byte)((value >> 24) & 0xff), (byte)((value >> 16) & 0xff), (byte)((value >> 8) & 0xff));
        }
        return Color.FromRgb((byte)((value >> 16) & 0xff), (byte)((value >> 8) & 0xff), (byte)(value & 0xff));
    }

    public static Color Rgb(uint rgb) => Color.FromRgb((byte)((rgb >> 16) & 0xff), (byte)((rgb >> 8) & 0xff), (byte)(rgb & 0xff));

    public static string HexString(this Color c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    /// <summary>This colour moved <paramref name="fraction"/> of the way towards <paramref name="other"/>.</summary>
    public static Color Mixed(this Color c, Color other, double fraction)
    {
        var f = Math.Clamp(fraction, 0, 1);
        byte Part(byte a, byte b) => (byte)Math.Round(a + (b - a) * f);
        return Color.FromArgb(Part(c.A, other.A), Part(c.R, other.R), Part(c.G, other.G), Part(c.B, other.B));
    }

    public static Color WithAlpha(this Color c, double alpha) =>
        Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), c.R, c.G, c.B);

    public static bool IsDark(this Color c) => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0 < 0.5;

    private static readonly Dictionary<Color, SolidColorBrush> Brushes = [];

    /// <summary>A brush of this colour. Brushes are shared and never change.</summary>
    public static SolidColorBrush Brush(this Color c)
    {
        lock (Brushes)
        {
            if (Brushes.TryGetValue(c, out var found)) return found;
            if (Brushes.Count > 4000) Brushes.Clear();
            var brush = new SolidColorBrush(c);
            brush.Freeze();
            Brushes[c] = brush;
            return brush;
        }
    }

    public static Pen Pen(this Color c, double thickness = 1)
    {
        var pen = new Pen(c.Brush(), thickness);
        pen.Freeze();
        return pen;
    }
}

internal sealed class Theme(string id, string name, bool isDark, bool syntaxEnabled, Dictionary<string, Color> colors)
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public bool IsDark { get; } = isDark;
    /// <summary>False when one text colour is used for everything, terminal style.</summary>
    public bool SyntaxEnabled { get; } = syntaxEnabled;

    private static string Key(K key)
    {
        var text = key.ToString();
        return char.ToLowerInvariant(text[0]) + text[1..];
    }

    public Color this[K key] => colors.TryGetValue(Key(key), out var color) ? color : System.Windows.Media.Colors.HotPink;

    public SolidColorBrush B(K key) => this[key].Brush();

    public Color[] Ansi => [.. Enumerable.Range(0, 16).Select(i => colors.TryGetValue($"ansi{i}", out var c) ? c : System.Windows.Media.Colors.Gray)];

    /// <summary>The colours the commit graph cycles through for its lanes.</summary>
    public static readonly Color[] Lanes =
    [
        .. new[] { "#3aa0ff", "#c678dd", "#43c59e", "#f2b134", "#ef6b73", "#2ac3de", "#f78c6c", "#9ece6a", "#bb9af7", "#e06c9f" }
            .Select(hex => ColorExtensions.Hex(hex)!.Value),
    ];

    public static Color Lane(int index) => Lanes[((index % Lanes.Length) + Lanes.Length) % Lanes.Length];
}

internal sealed class ThemeManager
{
    public static ThemeManager Shared { get; } = new();

    public List<ThemeInfo> Catalog { get; private set; } = [];
    public Theme Current { get; private set; }
    /// <summary>
    /// How many times the catalog has been read, so that a reading begun
    /// earlier cannot replace one made since.
    /// </summary>
    private int catalogReadings;

    private ThemeManager()
    {
        Current = new Theme("builtin:utopia-dark", "Utopia Dark", isDark: true, syntaxEnabled: true, []);
        // The built-in themes are known at once. The ones extensions bring are
        // read in the background: finding them means opening the manifest of
        // every extension on this PC, VS Code's own among them, and a first
        // read of those files can be held up for a long time in all (by
        // software that checks files as they are opened, for one). Nothing at
        // launch needs them, so the first window does not wait for them.
        Catalog = Core.Try<List<ThemeInfo>>("theme.catalog") ?? [];
        ReloadCatalog();
        Apply();
        // Any change to the settings may change the colours or the fonts.
        Notices.SettingsChanged += Apply;
    }

    /// <summary>Folders that hold VS Code extensions, with the name shown for each.</summary>
    private static List<object> ExtensionDirs()
    {
        var home = AppPaths.Home;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        (string Path, string Source)[] candidates =
        [
            (AppPaths.ExtensionsDirectory, "Installed"),
            (Path.Combine(home, ".vscode", "extensions"), "VS Code"),
            (Path.Combine(home, ".vscode-insiders", "extensions"), "VS Code Insiders"),
            (Path.Combine(home, ".cursor", "extensions"), "Cursor"),
            (Path.Combine(home, ".vscode-oss", "extensions"), "VSCodium"),
            (Path.Combine(local, "Programs", "Microsoft VS Code", "resources", "app", "extensions"), "VS Code (bundled)"),
            (Path.Combine(programs, "Microsoft VS Code", "resources", "app", "extensions"), "VS Code (bundled)"),
        ];
        return [.. candidates.Where(c => Paths.IsDirectory(c.Path)).Select(c => (object)new { path = c.Path, source = c.Source })];
    }

    /// <summary>
    /// Reads the catalog again, without making the window's thread wait for
    /// the files: which folders are there is asked on the other thread too.
    /// <see cref="Notices.ThemeCatalogChanged"/> says when the list is another.
    /// </summary>
    public void ReloadCatalog()
    {
        var reading = ++catalogReadings;
        Core.Background(() =>
        {
            List<ThemeInfo>? themes;
            try { themes = Core.Call<List<ThemeInfo>>("theme.catalog", new { dirs = ExtensionDirs() }); }
            catch (Exception error) when (error is CoreFailure or JsonException) { return; }
            Ui.Post(() =>
            {
                // A reading made since this one began has the newer list.
                if (reading != catalogReadings || themes.SequenceEqual(Catalog)) return;
                Catalog = themes;
                Notices.PostThemeCatalogChanged();
            });
        });
    }

    /// <summary>The fonts tried for code, in order, when the settings name none: what Windows 11 has, then what every Windows has.</summary>
    public const string DefaultCodeFont = "Cascadia Mono, Cascadia Code, Consolas, Courier New";

    public FontFamily EditorFont
    {
        get
        {
            var name = AppState.Shared.Settings.FontName.Trim();
            return new FontFamily(name.Length == 0 ? DefaultCodeFont : $"{name}, {DefaultCodeFont}");
        }
    }

    /// <summary>
    /// Sizes in the settings are in points, as on the Mac, where a point is a
    /// unit of layout. Here a unit of layout is 1/96 inch and Windows' own
    /// point is 1/72, but the Mac's 13 looks like Windows' 13 units, so the
    /// numbers are used as they are.
    /// </summary>
    public double EditorFontSize => AppState.Shared.Settings.FontSize;

    public double TerminalFontSize => AppState.Shared.Settings.TerminalFontSize;

    /// <summary>Picks a theme and remembers the choice.</summary>
    public void Select(ThemeInfo info)
    {
        AppState.Shared.Update(settings =>
        {
            settings.ThemeId = info.Id;
            settings.ThemeKind = info.Kind;
        });
    }

    /// <summary>Shows a theme without remembering it; <see cref="Apply"/> goes back to the saved one.</summary>
    public void Preview(ThemeInfo info) => Load(info.Id, info.Kind);

    /// <summary>Loads the saved theme and lays the hand-picked colours over it.</summary>
    public void Apply()
    {
        var settings = AppState.Shared.Settings;
        Load(settings.ThemeId, settings.ThemeKind);
    }

    private void Load(string id, string kind)
    {
        var usedId = id;
        var reply = Core.Try<ThemeReply>("theme.load", new { id, kind });
        if (reply is null)
        {
            usedId = "builtin:utopia-dark";
            reply = Core.Try<ThemeReply>("theme.load", new { id = usedId });
        }
        if (reply is null) return;
        var colors = new Dictionary<string, Color>();
        var dark = true;
        foreach (var (key, value) in reply.Colors)
        {
            if (value.ValueKind == JsonValueKind.String)
            {
                if (ColorExtensions.Hex(value.GetString()) is { } color) colors[key] = color;
            }
            else if (key == "dark" && value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                dark = value.GetBoolean();
            }
        }
        var syntax = true;
        var o = AppState.Shared.Settings.Overrides;
        if (o.Enabled && ColorExtensions.Hex(o.Background) is { } bg && ColorExtensions.Hex(o.Foreground) is { } fg)
        {
            dark = bg.IsDark();
            syntax = o.KeepSyntaxColors;
            var black = System.Windows.Media.Colors.Black;
            var white = System.Windows.Media.Colors.White;
            var side = bg.Mixed(dark ? black : white, dark ? 0.22 : 0.0).Mixed(fg, dark ? 0.0 : 0.04);
            var border = bg.Mixed(fg, 0.18);
            var set = new Dictionary<K, Color>
            {
                [K.Bg] = bg, [K.Fg] = fg, [K.TermBg] = bg, [K.TermFg] = fg, [K.PanelBg] = bg,
                [K.Cursor] = ColorExtensions.Hex(o.Cursor) ?? fg,
                [K.Selection] = ColorExtensions.Hex(o.Selection) ?? bg.Mixed(fg, 0.3),
                [K.LineHighlight] = bg.Mixed(fg, 0.06), [K.LineNumber] = fg.Mixed(bg, 0.55), [K.LineNumberActive] = fg,
                [K.SidebarBg] = side, [K.SidebarFg] = fg.Mixed(bg, 0.1),
                [K.TabBarBg] = side, [K.TabActiveBg] = bg, [K.TabInactiveBg] = side, [K.TabActiveFg] = fg,
                [K.TabInactiveFg] = fg.Mixed(bg, 0.45), [K.TabAccent] = fg,
                [K.StatusBg] = side, [K.StatusFg] = fg.Mixed(bg, 0.1), [K.TitleBg] = side, [K.TitleFg] = fg.Mixed(bg, 0.1),
                [K.Border] = border, [K.Accent] = fg, [K.Muted] = fg.Mixed(bg, 0.45),
                [K.ListActiveBg] = side.Mixed(fg, 0.22), [K.ListActiveFg] = fg, [K.ListHoverBg] = side.Mixed(fg, 0.08),
                [K.InputBg] = bg.Mixed(fg, 0.08), [K.InputFg] = fg, [K.InputBorder] = border,
                [K.ButtonBg] = fg.Mixed(bg, 0.25), [K.ButtonFg] = bg,
            };
            foreach (var (key, color) in set)
            {
                var name = key.ToString();
                colors[char.ToLowerInvariant(name[0]) + name[1..]] = color;
            }
        }
        Current = new Theme(usedId, reply.Name, dark, syntax, colors);
        // Windows' own parts (menus, scroll bars, the title bar) follow the theme's light or dark.
        if (Application.Current is { } app)
        {
            var mode = dark ? ThemeMode.Dark : ThemeMode.Light;
            if (app.ThemeMode != mode) app.ThemeMode = mode;
        }
        Notices.PostThemeChanged();
    }
}

/// <summary>Shorthand for the theme in use: <c>T.C[K.Bg]</c>, <c>T.B(K.Bg)</c>.</summary>
internal static class T
{
    public static Theme C => ThemeManager.Shared.Current;
    public static SolidColorBrush B(K key) => C.B(key);
    public static Color Of(K key) => C[key];
}

/// <summary>Ready-made text colour sets, in the spirit of terminal profiles.</summary>
internal sealed record ColorPreset(string Name, string Foreground, string Background, string Cursor, string Selection)
{
    public static readonly ColorPreset[] All =
    [
        new("Green phosphor", "#33ff66", "#050a05", "#33ff66", "#0f4020"),
        new("Amber", "#ffb000", "#120c00", "#ffb000", "#4d3500"),
        new("White on black", "#f2f2f2", "#000000", "#f2f2f2", "#3a3a3a"),
        new("Ice", "#a8d8ff", "#07121f", "#a8d8ff", "#17385c"),
        new("Paper", "#1f1f1f", "#f6f1e7", "#1f1f1f", "#d9ceb5"),
        new("Red alert", "#ff5f56", "#140404", "#ff5f56", "#4a1210"),
    ];
}

/// <summary>
/// The icons the app draws. One in Windows' own icon font is its code
/// there; the few that font lacks are ordinary symbols, which
/// <see cref="Ui.Icon"/> draws in the symbol font.
/// </summary>
internal static class Icons
{
    public const string Folder = "\uE8B7";
    public const string FolderOpen = "\uE838";
    public const string NewFolder = "\uE8F4";
    public const string Search = "\uE721";
    public const string Changes = "±";
    public const string Diff = "±";
    public const string Branch = "⑂";
    public const string Terminal = "\uE756";
    public const string Sparkle = "✦";
    public const string Document = "\uE7C3";
    public const string Settings = "\uE713";
    public const string Puzzle = "\uEA86";
    public const string Keyboard = "\uE765";
    public const string Warning = "\uE7BA";
    public const string Error = "\uEA39";
    public const string Info = "\uE946";
    public const string Lines = "\uE8FD";
    public const string Bug = "\uEBE8";
    public const string Link = "\uE71B";
    public const string Add = "\uE710";
    public const string Remove = "\uE738";
    public const string Close = "\uE711";
    public const string More = "\uE712";
    public const string Menu = "\uE700";
    public const string Check = "\uE73E";
    public const string CheckCircle = "\uE930";
    public const string Pencil = "\uE70F";
    public const string Refresh = "\uE72C";
    public const string Stack = "\uE8FD";
    public const string Windows = "\uE8A9";
    public const string Command = "\uE945";
    public const string Clock = "\uE823";
    public const string Download = "\uE896";
    public const string Upload = "\uE898";
    public const string Palette = "\uE790";
    public const string Hourglass = "\uE916";
    public const string Bolt = "\uE945";
    public const string Gears = "\uE90F";
    public const string ChevronRight = "\uE76C";
    public const string ChevronDown = "\uE70D";
    public const string ChevronUp = "\uE70E";
    public const string Play = "\uE768";
    public const string Pause = "\uE769";
    public const string Stop = "\uE71A";
    public const string StepOver = "\uE7A7";
    public const string StepInto = "\uE74B";
    public const string StepOut = "\uE74A";
    public const string Restart = "\uE777";
    public const string Trash = "\uE74D";
    public const string Save = "\uE74E";
    public const string Copy = "\uE8C8";
    public const string Code = "\uE943";
    public const string Globe = "\uE774";
    public const string Picture = "\uEB9F";
    public const string Archive = "\uE7B8";
    public const string Text = "\uE8A5";
    public const string Gear = "\uE713";
    public const string Sun = "\uE706";
    public const string Moon = "\uE708";
    public const string Split = "\uE8A0";
    public const string Send = "\uE724";
    public const string Dot = "●";
    public const string Symbol = "\uE8EC";

    /// <summary>An icon standing for a kind of file.</summary>
    public static string ForFile(string name, bool isDir)
    {
        if (isDir) return Folder;
        return Paths.Extension(name) switch
        {
            "md" or "markdown" or "txt" or "rst" => Text,
            "json" or "yaml" or "yml" or "toml" or "plist" or "xml" or "ini" or "conf" or "lock" => Gear,
            "png" or "jpg" or "jpeg" or "gif" or "svg" or "icns" or "webp" or "heic" or "ico" or "bmp" => Picture,
            "sh" or "zsh" or "bash" or "fish" or "command" or "ps1" or "cmd" or "bat" => Terminal,
            "zip" or "gz" or "tar" or "dmg" or "vsix" or "7z" or "iso" => Archive,
            "html" or "htm" or "css" or "scss" => Globe,
            "pdf" => Document,
            "" => Document,
            _ => Code,
        };
    }
}
