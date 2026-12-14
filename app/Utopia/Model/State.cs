using System.Text.Json.Serialization;
using Utopia.Alliance;

namespace Utopia;

/// <summary>
/// Text colours chosen by hand, the way a terminal profile works. When
/// enabled they replace the theme's own text, background, cursor and selection.
/// </summary>
internal sealed class ColorOverrides
{
    public bool Enabled { get; set; }
    public string Foreground { get; set; } = "#33ff66";
    public string Background { get; set; } = "#050a05";
    public string Cursor { get; set; } = "#33ff66";
    public string Selection { get; set; } = "#0f4020";
    /// <summary>Keep the theme's syntax colours on top of the chosen text colour.</summary>
    public bool KeepSyntaxColors { get; set; }
}

internal sealed class Settings
{
    [JsonPropertyName("themeID")] public string ThemeId { get; set; } = "builtin:utopia-dark";
    public string ThemeKind { get; set; } = "dark";
    /// <summary>Empty means the system's monospaced font.</summary>
    public string FontName { get; set; } = "";
    public double FontSize { get; set; } = 13.0;
    public double TerminalFontSize { get; set; } = 12.5;
    public ColorOverrides Overrides { get; set; } = new();
    /// <summary>Where the workspace switcher sits: top, left, right or hidden.</summary>
    public string WorkspaceBar { get; set; } = "top";
    /// <summary>Folders whose subfolders are offered as workspaces.</summary>
    public List<string> ProjectRoots { get; set; } = [];
    public bool ShowHiddenFiles { get; set; } = true;
    public int TabWidth { get; set; } = 4;
    public bool InsertSpaces { get; set; } = true;
    public bool WordWrap { get; set; }
    public string ClaudeCommand { get; set; } = "claude";
    /// <summary>Start Claude Code as soon as its pane shows, without waiting to be asked.</summary>
    public bool ClaudeAutoStart { get; set; }
    /// <summary>The program a terminal runs. Empty means PowerShell, or what COMSPEC names where there is none.</summary>
    public string Shell { get; set; } = "";
    /// <summary>The user's own shortcuts: command id to "ctrl+shift+p"; "" removes one.</summary>
    public Dictionary<string, string> Keybindings { get; set; } = [];
    /// <summary>Language servers the user has set up: language id to a command line.</summary>
    public Dictionary<string, string> LanguageServers { get; set; } = [];
    /// <summary>Start language servers found on this PC without being asked.</summary>
    public bool CodeIntelligence { get; set; } = true;
    /// <summary>Extensions that are installed but switched off, by id.</summary>
    public List<string> DisabledExtensions { get; set; } = [];
    /// <summary>Extensions from the VS Code installed on this PC that the user has switched on, by id.</summary>
    public List<string> BorrowedExtensions { get; set; } = [];
    /// <summary>Where node is, for running extensions. Empty means look on the PATH.</summary>
    public string NodePath { get; set; } = "";
    public bool FormatOnSave { get; set; }
    /// <summary>Look for a new version once a day and offer it.</summary>
    public bool AutoUpdate { get; set; } = true;
}

/// <summary>A pane window that was pulled out of the main window.</summary>
internal sealed class FloatRecord
{
    /// <summary>"left,top,width,height", in the units Windows places windows in.</summary>
    public string Frame { get; set; } = "";
    public DockNode Layout { get; set; } = new();
}

internal sealed class WorkspaceRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString().ToUpperInvariant();
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsOpen { get; set; }
    public double LastUsed { get; set; }
    public DockNode? Layout { get; set; }
    public List<FloatRecord> Floats { get; set; } = [];
    /// <summary>Breakpoints, as file path to line numbers.</summary>
    public Dictionary<string, List<int>> Breakpoints { get; set; } = [];

    public static WorkspaceRecord For(string path) => new()
    {
        Path = path,
        Name = Paths.Name(path),
        IsOpen = true,
        LastUsed = Paths.Now,
    };
}

internal sealed class StateFile
{
    public Settings Settings { get; set; } = new();
    public List<WorkspaceRecord> Workspaces { get; set; } = [];
    public string? Active { get; set; }
    public DockNode? DefaultLayout { get; set; }
    /// <summary>"left,top,width,height" and whether the window fills the screen.</summary>
    public string? WindowFrame { get; set; }
    public bool WindowMaximized { get; set; }
    /// <summary>This copy's alliance: its role, who it is allied to, and its counterparts.</summary>
    public AllianceState Alliance { get; set; } = new();
}

/// <summary>Everything the app remembers between runs, kept in one JSON file.</summary>
internal sealed class AppState
{
    // Above Shared: a static initialiser sees only what is written before it.
    private static readonly JsonSerializerOptions Format = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static AppState Shared { get; } = new();

    public StateFile File { get; private set; }

    private readonly Debouncer saver = new(0.6);

    public Settings Settings => File.Settings;

    private AppState()
    {
        File = Load();
    }

    /// <summary>
    /// Settings saved by an older build lack the newer keys; what is missing
    /// keeps its default, because every property here starts with one.
    /// </summary>
    private static StateFile Load()
    {
        var path = AppPaths.StatePath;
        string text;
        try { text = System.IO.File.ReadAllText(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return new StateFile(); }
        try
        {
            var loaded = JsonSerializer.Deserialize<StateFile>(text, Format) ?? new StateFile();
            Mend(loaded);
            return loaded;
        }
        catch (JsonException error)
        {
            // Keep the unreadable file so nothing is lost, and start afresh.
            Log.Error("state: state.json could not be read; it is kept as state.unreadable.json", error);
            try { System.IO.File.Copy(path, Path.Combine(AppPaths.SupportDirectory, "state.unreadable.json"), overwrite: true); }
            catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
            return new StateFile();
        }
    }

    /// <summary>A file written by hand may say "null" where a list or a record is expected.</summary>
    private static void Mend(StateFile file)
    {
        file.Settings ??= new Settings();
        file.Settings.Overrides ??= new ColorOverrides();
        file.Settings.ProjectRoots ??= [];
        file.Settings.Keybindings ??= [];
        file.Settings.LanguageServers ??= [];
        file.Settings.DisabledExtensions ??= [];
        file.Settings.BorrowedExtensions ??= [];
        file.Workspaces ??= [];
        file.Alliance ??= new AllianceState();
        file.Workspaces.RemoveAll(record => record is null || string.IsNullOrEmpty(record.Path));
        foreach (var record in file.Workspaces)
        {
            record.Path = Paths.Canonical(record.Path);
            if (string.IsNullOrEmpty(record.Name)) record.Name = Paths.Name(record.Path);
            record.Floats ??= [];
            record.Floats.RemoveAll(saved => saved?.Layout is null);
            record.Breakpoints ??= [];
        }
    }

    public void Save() => saver.Call(SaveNow);

    public void SaveNow()
    {
        saver.Cancel();
        try
        {
            var text = JsonSerializer.Serialize(File, Format);
            var path = AppPaths.StatePath;
            var temporary = path + ".new";
            System.IO.File.WriteAllText(temporary, text);
            System.IO.File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("state: state.json could not be written", error);
        }
    }

    /// <summary>Changes the settings, saves them and tells the rest of the app.</summary>
    public void Update(Action<Settings> change)
    {
        change(File.Settings);
        Save();
        Notices.PostSettingsChanged();
    }

    /// <summary>The same options, for the other things the app writes as JSON.</summary>
    public static JsonSerializerOptions JsonFormat => Format;
}
