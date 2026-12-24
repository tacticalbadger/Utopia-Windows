using System.Windows.Media.Imaging;
using Utopia.Alliance;
using Utopia.Updates;

namespace Utopia;

internal sealed partial class MainWindowController
{
    public Window Window { get; }

    private readonly Grid root = new();
    private readonly TopBarView topBar;
    private readonly WorkspaceBarView sideBar = new() { Vertical = true };
    private readonly Grid dockHolder = new();
    private readonly StatusBarView statusBar = new();
    private readonly WelcomeView welcome;
    private readonly PaletteController palette = new();
    private readonly ColumnDefinition leftColumn = new() { Width = new GridLength(0) };
    private readonly ColumnDefinition rightColumn = new() { Width = new GridLength(0) };

    private readonly Dictionary<string, WorkspaceController> loaded = [];
    public WorkspaceController? Current { get; private set; }
    private readonly Dictionary<string, (string Branch, int Changes)> branchInfo = [];
    private string? statusMessage;
    private List<(string Name, string Path, bool Repo)> discovered = [];
    private System.Windows.Threading.DispatcherTimer? pollTimer;
    private bool chromePending;
    private Window? settingsWindow;
    private Window? allianceWindow;
    private bool quitting;

    private static AppState State => AppState.Shared;
    private static List<WorkspaceRecord> Records => State.File.Workspaces;
    private static List<WorkspaceRecord> OpenRecords => [.. Records.Where(record => record.IsOpen)];

    public ContextMenu Menu => topBar.Menu;

    public void ShowMenu() => topBar.ShowMenu();

    public MainWindowController()
    {
        Window = new Window
        {
            Title = "Utopia",
            Width = 1440,
            Height = 900,
            MinWidth = 680,
            MinHeight = 420,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
        };
        App.Adopt(Window);
        if (Frames.Parse(State.File.WindowFrame) is { } saved)
        {
            var placed = Frames.OnScreen(saved);
            Window.WindowStartupLocation = WindowStartupLocation.Manual;
            Window.Left = placed.X;
            Window.Top = placed.Y;
            Window.Width = Math.Max(680, placed.Width);
            Window.Height = Math.Max(420, placed.Height);
        }
        else
        {
            // The first window is no larger than the screen it opens on.
            Window.Width = Math.Min(1440, SystemParameters.WorkArea.Width - 40);
            Window.Height = Math.Min(900, SystemParameters.WorkArea.Height - 40);
        }
        if (State.File.WindowMaximized) Window.WindowState = WindowState.Maximized;

        topBar = new TopBarView(this);
        welcome = new WelcomeView(this);
        sideBar.Controller = this;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.ColumnDefinitions.Add(leftColumn);
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(rightColumn);
        Grid.SetRow(topBar, 0);
        Grid.SetColumnSpan(topBar, 3);
        Grid.SetRow(dockHolder, 1);
        Grid.SetColumn(dockHolder, 1);
        Grid.SetRow(sideBar, 1);
        Grid.SetRow(statusBar, 2);
        Grid.SetColumnSpan(statusBar, 3);
        root.Children.Add(topBar);
        root.Children.Add(dockHolder);
        root.Children.Add(sideBar);
        root.Children.Add(statusBar);
        Window.Content = root;

        Notices.ThemeChanged += ThemeChanged;
        Notices.ThemeCatalogChanged += () =>
        {
            if (palette.Purpose == "themes") palette.Reload();
        };
        Notices.SettingsChanged += SettingsChanged;
        Notices.ExtensionsChanged += ExtensionsChanged;
        Notices.UpdateChanged += RefreshStatus;
        Notices.AllianceChanged += RefreshStatus;
        Window.LocationChanged += (_, _) => RememberFrame();
        Window.SizeChanged += (_, _) => RememberFrame();
        Window.StateChanged += (_, _) => RememberFrame();
        Window.Closing += (_, e) =>
        {
            if (quitting) return;
            if (!ConfirmQuit())
            {
                e.Cancel = true;
                return;
            }
            quitting = true;
            Shutdown();
        };

        palette.Refocus = () =>
        {
            if (Current is { } ws && ws.ActiveDock.ActivePane is { } active) ws.FocusPane(active);
        };
        // Commands that extensions add are offered in the command palette.
        CommandSources.Add(() =>
        {
            if (Current is not { } ws) return [];
            return [.. ws.ExtensionHost.Commands.Select(command =>
                new PaletteItem(command.Title, "Extension", Icons.Puzzle, () => ws.ExtensionHost.Run(command.Id)))];
        });
        // A run that starts by itself shows its pane in the workspace it is
        // for, if that workspace is open here.
        AlliancePrime.Shared.PaneOpener = path =>
        {
            var ws = loaded.Values.FirstOrDefault(candidate => Paths.Same(candidate.Path, path));
            if (ws is null) return null;
            ws.Show(PaneRef.Tool(PaneKind.RemoteClaude), focus: false);
            return ws.PaneFor(PaneRef.Tool(PaneKind.RemoteClaude)) as RemoteClaudePane;
        };
        // What Alliance has to tell the owner is said in the status bar, for a while.
        AllianceNotices.Say = words =>
        {
            SetStatus(words);
            Ui.After(30, () => ClearStatus(words));
        };
        ScanProjects();
        ThemeChanged();
        Layout();
    }

    /// <summary>Opens what was open when the app last quit. Called once the menus exist.</summary>
    public void Start()
    {
        Restore();
        pollTimer = Ui.Every(20, PollBackground);
        PollBackground();
    }

    // ----- Layout and chrome -----

    private void Layout()
    {
        var mode = State.Settings.WorkspaceBar;
        topBar.ShowsWorkspaces = mode == "top";
        const double side = 210;
        sideBar.Visibility = mode is "left" or "right" ? Visibility.Visible : Visibility.Collapsed;
        leftColumn.Width = new GridLength(mode == "left" ? side : 0);
        rightColumn.Width = new GridLength(mode == "right" ? side : 0);
        Grid.SetColumn(sideBar, mode == "right" ? 2 : 0);
    }

    private void ThemeChanged()
    {
        root.Background = T.B(K.Border);
        dockHolder.Background = T.B(K.Bg);
        Window.Background = T.B(K.Bg);
        topBar.ApplyTheme();
        welcome.ApplyTheme();
        foreach (var ws in loaded.Values.ToList()) ws.ApplyTheme();
        RefreshChrome();
    }

    /// <summary>Extensions were installed, removed or switched: every open workspace starts afresh with the new set.</summary>
    private void ExtensionsChanged()
    {
        foreach (var ws in loaded.Values.ToList()) ws.RestartExtensions();
    }

    private void SettingsChanged()
    {
        foreach (var ws in loaded.Values.ToList()) ws.SettingsChanged();
        ScanProjects();
        Layout();
        RefreshChrome();
    }

    private List<WorkspaceTabInfo> TabInfos()
    {
        var infos = new List<WorkspaceTabInfo>();
        var index = 0;
        foreach (var record in OpenRecords)
        {
            var ws = loaded.GetValueOrDefault(record.Id);
            var cached = branchInfo.TryGetValue(record.Id, out var known) ? known : ((string Branch, int Changes)?)null;
            infos.Add(new WorkspaceTabInfo(record.Id, record.Name, record.Path,
                ws?.Git.BranchLabel ?? cached?.Branch ?? "",
                ws?.Git.Changed.Count ?? cached?.Changes ?? 0,
                ws?.HasUnsavedChanges ?? false,
                record.Id == Current?.Id, index++));
        }
        return infos;
    }

    /// <summary>Redraws the bars once, however many things asked for it this turn.</summary>
    public void RefreshChrome()
    {
        if (chromePending) return;
        chromePending = true;
        Ui.Post(() =>
        {
            chromePending = false;
            var infos = TabInfos();
            topBar.WorkspaceBar.Reload(infos);
            sideBar.Reload(infos);
            topBar.Title = Current?.Name ?? "Utopia";
            Window.Title = Current is { } ws ? $"{ws.Name} — Utopia" : "Utopia";
            RefreshStatus();
        });
    }

    private void RefreshStatus()
    {
        var left = new List<StatusSegment>();
        var right = new List<StatusSegment>();
        if (Current is { } ws)
        {
            var git = ws.Git;
            if (git.Repo)
            {
                var label = git.BranchLabel;
                if (git.Ahead is > 0) label += $" ↑{git.Ahead}";
                if (git.Behind is > 0) label += $" ↓{git.Behind}";
                left.Add(new StatusSegment(label, Icons.Branch, () => ShowPane(PaneKind.GitGraph)));
                var n = git.Changed.Count;
                left.Add(new StatusSegment(n == 0 ? "Clean" : $"{n} change{(n == 1 ? "" : "s")}", n == 0 ? Icons.CheckCircle : Icons.Pencil,
                    () => ShowPane(PaneKind.SourceControl)));
            }
            else
            {
                left.Add(new StatusSegment("No repository", Icons.Folder));
            }
            // Where this workspace's port on a worker stands.
            if (AlliancePrime.Shared.StatusSegment(ws.Path, () => ShowPane(PaneKind.Alliance)) is { } port) left.Add(port);
            if (ws.ActiveEditor is { } editor)
            {
                var p = editor.CursorPosition;
                right.Add(new StatusSegment($"Ln {p.Line}, Col {p.Column}", null, editor.PromptGoToLine));
                var s = State.Settings;
                right.Add(new StatusSegment(s.InsertSpaces ? $"Spaces: {s.TabWidth}" : $"Tabs: {s.TabWidth}"));
                right.Add(new StatusSegment(editor.EncodingName));
                right.Add(new StatusSegment(editor.Language));
            }
            var counts = ws.Intelligence.Counts;
            if (counts.Errors + counts.Warnings > 0 || ws.Intelligence.Running.Count > 0)
            {
                left.Add(new StatusSegment($"{counts.Errors}  ⚠ {counts.Warnings}", Icons.Error, () => ShowPane(PaneKind.Problems)));
            }
            if (ws.Intelligence.StatusText is { } progress) left.Add(new StatusSegment(progress, Icons.Gears));
            foreach (var item in ws.ExtensionHost.StatusItems.Values.OrderByDescending(item => item.Priority).Where(item => item.Text.Length > 0))
            {
                var command = item.Command;
                var text = item.Text.Length > 40 ? item.Text[..40] : item.Text;
                right.Add(new StatusSegment(text, null, command is null ? null : () => ws.ExtensionHost.Execute(command)));
            }
            if (ws.Debugger.IsActive)
            {
                left.Add(new StatusSegment(ws.Debugger.State == DebugState.Paused ? "Paused" : "Debugging", Icons.Bug, () => ShowPane(PaneKind.Debug)));
            }
            var servers = ws.Intelligence.Running;
            if (servers.Count > 0) right.Add(new StatusSegment(string.Join(" · ", servers), Icons.Bolt, () => ShowPane(PaneKind.Output)));
        }
        if (statusMessage is not null) left.Add(new StatusSegment(statusMessage, Icons.Hourglass));
        if (UpdateCenter.Shared.StatusSegment is { } update) right.Add(update);
        right.Add(new StatusSegment(T.C.Name, Icons.Palette, ShowThemePicker));
        statusBar.Left = left;
        statusBar.Right = right;
    }

    /// <summary>What the status bar says, for checks.</summary>
    public string StatusText => statusBar.AllText;

    // ----- Called by workspaces -----

    public void WorkspaceUpdated(WorkspaceController ws)
    {
        branchInfo[ws.Id] = (ws.Git.BranchLabel, ws.Git.Changed.Count);
        RefreshChrome();
        if (ReferenceEquals(ws, Current)) ws.ExtensionHost.ActiveEditorChanged(ws.ActiveEditor);
    }

    public void LayoutChanged(WorkspaceController ws)
    {
        if (Records.FirstOrDefault(record => record.Id == ws.Id) is not { } record) return;
        Remember(ws, record);
        State.Save();
    }

    private static void Remember(WorkspaceController ws, WorkspaceRecord record)
    {
        record.Layout = ws.Snapshot();
        record.Floats = ws.FloatRecords();
        record.Breakpoints = new Dictionary<string, List<int>>(ws.Breakpoints);
    }

    public void CursorMoved(EditorPane editor)
    {
        if (Current is not { } ws || !ReferenceEquals(ws.ActiveEditor, editor)) return;
        RefreshStatus();
        ws.ExtensionHost.ActiveEditorChanged(editor);
    }

    public void SetStatus(string? message)
    {
        statusMessage = message;
        RefreshStatus();
    }

    /// <summary>Clears a passing message, unless something else has replaced it since.</summary>
    public void ClearStatus(string message)
    {
        if (statusMessage == message) SetStatus(null);
    }

    /// <summary>
    /// Offers a list to choose from, filtered by what is typed. <paramref name="onDismiss"/>
    /// runs when the list goes away without a choice.
    /// </summary>
    public void Pick(string placeholder, List<PaletteItem> items, Action? onDismiss = null)
    {
        Window.Activate();
        palette.Show(root, placeholder, query => [.. items.Where(item => Fuzzy.Matches(query, item.Title) || Fuzzy.Matches(query, item.Subtitle))], onDismiss);
    }

    /// <summary>Finds symbols anywhere in the workspace as their names are typed.</summary>
    public void ShowWorkspaceSymbols()
    {
        if (Current is not { } ws) return;
        palette.ShowAsync(root, $"Go to a symbol in {ws.Name}", (query, done) =>
        {
            ws.Intelligence.AskWorkspace(Feature.WorkspaceSymbol, new JsonObject { ["query"] = query }, answers =>
            {
                var items = new List<PaletteItem>();
                foreach (var answer in answers)
                {
                    foreach (var symbol in (answer as JsonArray).Objects().Take(200))
                    {
                        if (symbol.Str("name") is not { } name || Lsp.Location(symbol["location"]) is not { } location) continue;
                        var path = Lsp.Path(location.Uri) ?? "";
                        var range = (JsonObject)location.Range.DeepClone();
                        var uri = location.Uri;
                        items.Add(new PaletteItem(name, Paths.Relative(path, ws.Path), SymbolKinds.Symbol(symbol.Int("kind") ?? 0),
                            () => ws.Intelligence.Open(uri, range)));
                    }
                }
                done(items);
            });
        });
    }

    /// <summary>Moves to the next or previous problem in the file being edited.</summary>
    public void GoToProblem(int direction)
    {
        if (Current is not { } ws || ws.ActiveEditor is not { } editor) return;
        var list = ws.Intelligence.DiagnosticsFor(editor.Uri);
        if (list.Count == 0)
        {
            Ui.Beep();
            return;
        }
        var here = editor.CursorPosition;
        var at = (here.Line - 1, here.Column - 1);
        var target = direction > 0
            ? list.FirstOrDefault(d => (d.Line, d.Character).CompareTo(at) > 0) ?? list[0]
            : list.LastOrDefault(d => (d.Line, d.Character).CompareTo(at) < 0) ?? list[^1];
        editor.GoTo(target.Line + 1, target.Character);
        editor.Assist.ShowHover(editor.Offset(target.Line, target.Character));
    }

    // ----- Workspaces -----

    private void Restore()
    {
        // What was open is put back a moment after the window appears. Something
        // opened in that moment, by a second start of the app, stays in front.
        if (Current is not null) return;
        var wanted = State.File.Active;
        if (wanted is not null && Records.Any(record => record.Id == wanted && record.IsOpen)) SwitchTo(wanted);
        else if (OpenRecords.FirstOrDefault() is { } first) SwitchTo(first.Id);
        if (Current is null) ShowWelcome();
    }

    private void ShowWelcome()
    {
        Current = null;
        dockHolder.Children.Clear();
        var recent = Records.OrderByDescending(record => record.LastUsed).Select(record => (record.Name, record.Path)).ToList();
        var known = new HashSet<string>(Records.Select(record => record.Path), Paths.Comparer);
        recent.AddRange(discovered.Where(project => !known.Contains(project.Path)).Select(project => (project.Name, project.Path)));
        welcome.Reload(recent);
        Ui.Detach(welcome);
        dockHolder.Children.Add(welcome);
        State.File.Active = null;
        State.Save();
        RefreshChrome();
    }

    /// <summary>Opens a folder as a workspace, or switches to it if it is already known.</summary>
    public void OpenWorkspace(string path)
    {
        var full = Paths.Canonical(path);
        if (!Paths.IsDirectory(full))
        {
            Dialog.Error("That folder could not be found", Paths.AbbreviatingTilde(full), Window);
            return;
        }
        if (Records.FirstOrDefault(record => Paths.Same(record.Path, full)) is { } existing)
        {
            SwitchTo(existing.Id);
            return;
        }
        var record = WorkspaceRecord.For(full);
        Records.Add(record);
        SwitchTo(record.Id);
    }

    /// <summary>
    /// Brings a workspace into the window. Everything in the one being left
    /// keeps running, and is exactly as it was on return.
    /// </summary>
    public void SwitchTo(string id)
    {
        if (Records.FirstOrDefault(candidate => candidate.Id == id) is not { } record) return;
        if (Current?.Id == id) return;
        if (!Paths.IsDirectory(record.Path))
        {
            if (Dialog.Confirm($"“{record.Name}” is no longer at {Paths.AbbreviatingTilde(record.Path)}", "Remove it from Utopia?", "Remove"))
            {
                ForgetWorkspace(id);
            }
            return;
        }
        palette.Dismiss(cancelled: false);
        if (Current is { } leaving)
        {
            leaving.Deactivate();
            if (Records.FirstOrDefault(candidate => candidate.Id == leaving.Id) is { } old) Remember(leaving, old);
        }
        if (!loaded.TryGetValue(id, out var ws))
        {
            ws = new WorkspaceController(record) { Window = this };
            loaded[id] = ws;
        }
        record.IsOpen = true;
        record.LastUsed = Paths.Now;
        Current = ws;
        dockHolder.Children.Clear();
        Ui.Detach(ws.Dock);
        dockHolder.Children.Add(ws.Dock);
        ws.Activate();
        State.File.Active = id;
        State.Save();
        RefreshChrome();
    }

    public void CloseWorkspace(string id)
    {
        if (Records.FirstOrDefault(candidate => candidate.Id == id) is not { } record) return;
        var position = Math.Max(0, OpenRecords.FindIndex(candidate => candidate.Id == id));
        if (loaded.TryGetValue(id, out var ws))
        {
            Remember(ws, record);
            if (!ws.Shutdown(force: false)) return;
            loaded.Remove(id);
        }
        record.IsOpen = false;
        if (Current?.Id == id)
        {
            Current = null;
            dockHolder.Children.Clear();
            var remaining = OpenRecords;
            if (remaining.Count == 0) ShowWelcome();
            else SwitchTo(remaining[Math.Min(position, remaining.Count - 1)].Id);
        }
        State.Save();
        RefreshChrome();
    }

    public void ForgetWorkspace(string id)
    {
        CloseWorkspace(id);
        if (loaded.ContainsKey(id)) return;
        Records.RemoveAll(record => record.Id == id);
        State.Save();
        if (Current is null) ShowWelcome();
        RefreshChrome();
    }

    public void CloseCurrentWorkspace()
    {
        if (Current is { } ws) CloseWorkspace(ws.Id);
    }

    public void SwitchToIndex(int index)
    {
        var open = OpenRecords;
        if (index >= 0 && index < open.Count) SwitchTo(open[index].Id);
    }

    public void CycleWorkspace(int delta)
    {
        var open = OpenRecords;
        var at = open.FindIndex(record => record.Id == Current?.Id);
        if (open.Count <= 1 || at < 0) return;
        SwitchTo(open[(at + delta + open.Count) % open.Count].Id);
    }

    public void AddFolder()
    {
        if (Dialog.ChooseFolder("Choose a folder or repository to open", "Open") is { } path) OpenWorkspace(path);
    }

    public void AddProjectsRoot()
    {
        var path = Dialog.ChooseFolder("Choose a folder that holds your projects. Each folder inside it will be offered in the workspace switcher.", "Add");
        if (path is null) return;
        State.Update(settings =>
        {
            if (!settings.ProjectRoots.Contains(path, Paths.Comparer)) settings.ProjectRoots.Add(path);
        });
        ShowWorkspaceSwitcher();
    }

    public void CloneRepository(string? given = null)
    {
        var url = given ?? Dialog.Prompt("Clone Repository", "Paste the repository's address. You choose where it goes next.",
            placeholder: "https://github.com/owner/repository.git", button: "Continue");
        if (url is null) return;
        if (Dialog.ChooseFolder("Choose the folder to clone into", "Clone Here") is not { } parent) return;
        var name = Paths.Name(url.Trim('/'));
        var colon = name.LastIndexOf(':');
        if (colon >= 0) name = name[(colon + 1)..];
        if (name.EndsWith(".git", StringComparison.Ordinal)) name = name[..^4];
        if (name.Length == 0) name = "repository";
        var destination = Paths.Join(parent, name);
        if (File.Exists(destination) || Directory.Exists(destination))
        {
            Dialog.Error($"{name} already exists there", "Choose another folder, or open the existing one.", Window);
            return;
        }
        SetStatus($"Cloning {name}…");
        Git.Run(parent, ["clone", "--", url, destination], result =>
        {
            SetStatus(null);
            if (result.Ok) OpenWorkspace(destination);
            else Dialog.Error("The repository could not be cloned", result.Message, Window);
        });
    }

    private void ScanProjects()
    {
        var found = new List<(string, string, bool)>();
        foreach (var projects in State.Settings.ProjectRoots)
        {
            var entries = Core.Try<List<DirEntry>>("fs.list_dir", new { path = projects, show_hidden = false }) ?? [];
            foreach (var entry in entries.Where(entry => entry.Dir))
            {
                var path = Paths.Canonical(entry.Path);
                found.Add((entry.Name, path, Directory.Exists(Paths.Join(path, ".git")) || File.Exists(Paths.Join(path, ".git"))));
            }
        }
        discovered = found;
    }

    /// <summary>
    /// Keeps the branch and change count on the tabs of workspaces that are
    /// open but not on screen.
    /// </summary>
    private void PollBackground()
    {
        foreach (var record in OpenRecords.Where(record => record.Id != Current?.Id))
        {
            var id = record.Id;
            Core.Async<GitStatus>("git.status", new { root = record.Path }, (status, _) =>
            {
                if (status is null) return;
                var next = (status.BranchLabel, status.Changed.Count);
                if (branchInfo.TryGetValue(id, out var known) && known == next) return;
                branchInfo[id] = next;
                RefreshChrome();
            });
        }
    }

    public void ShowAddMenu(UIElement from)
    {
        ScanProjects();
        var menu = Make.Menu(
            Make.Item("Open Folder…", AddFolder),
            Make.Item("Clone Repository…", () => CloneRepository()),
            Make.Item("Add Projects Folder…", AddProjectsRoot));
        var closed = Records.Where(record => !record.IsOpen).OrderByDescending(record => record.LastUsed).Take(10).ToList();
        if (closed.Count > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Make.Heading("Recent"));
            foreach (var record in closed)
            {
                var id = record.Id;
                menu.Items.Add(Make.Item(record.Name, () => SwitchTo(id)));
            }
        }
        var known = new HashSet<string>(Records.Select(record => record.Path), Paths.Comparer);
        var nearby = discovered.Where(project => !known.Contains(project.Path)).Take(30).ToList();
        if (nearby.Count > 0)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Make.Heading("In your projects folders"));
            foreach (var project in nearby)
            {
                var path = project.Path;
                menu.Items.Add(Make.Item(project.Name, () => OpenWorkspace(path)));
            }
        }
        Make.PopUp(menu, from);
    }

    // ----- Panes and files -----

    public void ShowPane(PaneKind kind)
    {
        if (Current is { } ws) ws.ShowTool(kind);
        else if (kind == PaneKind.Settings) ShowSettingsWindow();
        else if (kind == PaneKind.Alliance) ShowAllianceWindow();
        else Ui.Beep();
    }

    private Window Standalone(string title, double width, double height, FrameworkElement content)
    {
        var window = new Window
        {
            Title = title,
            Width = width,
            Height = height,
            Owner = Window,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = content,
            Background = T.B(K.Bg),
            ShowInTaskbar = false,
        };
        App.Adopt(window);
        return window;
    }

    /// <summary>With no workspace open there is no dock to hold the settings pane.</summary>
    private void ShowSettingsWindow()
    {
        if (settingsWindow is null)
        {
            settingsWindow = Standalone("Settings", 760, 640, new SettingsView());
            settingsWindow.Closed += (_, _) => settingsWindow = null;
        }
        settingsWindow.Show();
        settingsWindow.Activate();
    }

    /// <summary>
    /// An alliance is this copy's, not a workspace's, so its pane can be
    /// shown with no workspace open too.
    /// </summary>
    private void ShowAllianceWindow()
    {
        if (allianceWindow is null)
        {
            allianceWindow = Standalone("Alliance", 720, 520, new AllianceView(null));
            allianceWindow.Closed += (_, _) => allianceWindow = null;
        }
        allianceWindow.Show();
        allianceWindow.Activate();
    }

    /// <summary>
    /// The kind of pane in front, for checks: the active pane of the
    /// workspace, or the Alliance window when no workspace is open.
    /// </summary>
    public string? PaneShowing
    {
        get
        {
            if (Current is { } ws) return ws.ActiveDock.ActivePane?.Kind.RawValue();
            return allianceWindow is { IsVisible: true } ? PaneKind.Alliance.RawValue() : null;
        }
    }

    public void OpenPath(string path)
    {
        var full = Paths.Canonical(path);
        if (Paths.IsDirectory(full))
        {
            OpenWorkspace(full);
            return;
        }
        if (!File.Exists(full)) return;
        // A file opens in the open workspace that holds it, else in the current one.
        var owner = OpenRecords.Where(record => Paths.IsInside(full, record.Path)).OrderByDescending(record => record.Path.Length).FirstOrDefault();
        if (owner is not null) SwitchTo(owner.Id);
        else if (Current is null) OpenWorkspace(Paths.Parent(full));
        Current?.OpenFile(full);
    }

    public void NewFile()
    {
        if (Current is not { } ws)
        {
            Ui.Beep();
            return;
        }
        var name = Dialog.Prompt("New File", $"The path is relative to {ws.Name}.", placeholder: "folder/name.ext", button: "Create");
        if (name is null) return;
        var target = Paths.Canonical(Paths.Join(ws.Path, name));
        try
        {
            if (!File.Exists(target))
            {
                Directory.CreateDirectory(Paths.Parent(target));
                File.WriteAllBytes(target, []);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Dialog.Error($"{name} could not be created", error.Message, Window);
            return;
        }
        ws.OpenFile(target);
    }

    public void CloseActiveTab()
    {
        if (palette.IsVisible)
        {
            palette.Dismiss(cancelled: true);
            return;
        }
        var inPaneWindow = Current?.Floats.Any(f => f.Window.IsActive) ?? false;
        if (!Window.IsActive && !inPaneWindow)
        {
            // Another window of the app has the keyboard (Settings with no workspace open): the key closes that.
            Application.Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive && !ReferenceEquals(window, Window))?.Close();
            return;
        }
        if (Current is not { } ws || ws.ActiveDock.ActivePane is not { } pane) return;
        ws.RequestClose([pane]);
    }

    public void FindInFiles()
    {
        if (Current is not { } ws) return;
        string? seed = null;
        if (ws.ActiveEditor is { } editor)
        {
            var (_, length) = editor.Selection;
            if (length is > 0 and < 200) seed = editor.SelectedText;
        }
        ws.ShowTool(PaneKind.Search);
        if (seed is not null && !seed.Contains('\n')) (ws.PaneFor(PaneRef.Tool(PaneKind.Search)) as SearchPane)?.Search(seed);
    }

    public void SendSelectionToClaude()
    {
        if (Current is not { } ws) return;
        if (ws.ActiveEditor is { } editor) ws.SendToClaude(editor.ClaudeReference);
        else ws.ShowTool(PaneKind.Claude);
    }

    public void SaveLayoutAsDefault()
    {
        if (Current is not { } ws) return;
        // The Alliance panes are left out. They belong to one workspace's
        // counterpart, not to every new workspace.
        var layout = new DockLayout(ws.Snapshot());
        foreach (var pane in layout.AllTabs.Where(tab => tab.Kind is PaneKind.Alliance or PaneKind.RemoteClaude)) layout.Remove(pane);
        State.File.DefaultLayout = layout.Root;
        State.Save();
        const string said = "New workspaces will start with this layout";
        SetStatus(said);
        Ui.After(3, () => ClearStatus(said));
    }

    public void ResetLayout()
    {
        if (Current is not { } ws) return;
        ws.GatherFloats();
        var model = ws.Dock.Model;
        // Files stay open, and so do the pages and diffs of extensions, which are tabs like them.
        var keep = model.AllTabs.Where(tab => tab.Kind is PaneKind.Editor or PaneKind.Diff
            or PaneKind.Webview or PaneKind.ExtensionView or PaneKind.ExtensionDiff).ToList();
        // Terminals already running are reused instead of starting new ones.
        var terminals = model.AllTabs.Where(tab => tab.Kind == PaneKind.Terminal).ToList();
        model.Root = DockLayout.Standard(ws.IsRepo);
        model.Tidy();
        if (terminals.Count > 0 && model.Groups.FirstOrDefault(g => g.Tabs.Any(tab => tab.Kind == PaneKind.Terminal)) is { } group)
        {
            group.Tabs = [.. terminals];
        }
        var home = model.EditorHome();
        foreach (var pane in keep) model.Add(pane, home);
        ws.Dock.ActiveGroupId = home.Id;
        ws.Dock.Rebuild();
        LayoutChanged(ws);
    }

    // ----- Palettes -----

    public void ShowQuickOpen()
    {
        if (Current is not { } ws)
        {
            ShowWorkspaceSwitcher();
            return;
        }
        // The files are looked for off the window's thread: in a folder of
        // tens of thousands each key otherwise waited for the looking.
        palette.ShowAsync(root, "Open a file by name  (add :42 to go to a line)", (query, found) =>
        {
            var text = query;
            int? line = null;
            var colon = query.LastIndexOf(':');
            if (colon >= 0 && int.TryParse(query[(colon + 1)..], out var n))
            {
                line = n;
                text = query[..colon];
            }
            if (text.Length == 0)
            {
                found([.. ws.AllTabs.Where(tab => tab.Kind == PaneKind.Editor).Select(tab =>
                {
                    var relative = Paths.Relative(tab.Id, ws.Path);
                    var slash = relative.LastIndexOf('/');
                    return new PaletteItem(Paths.Name(tab.Id), slash < 0 ? "" : relative[..slash], Icons.ForFile(tab.Id, false),
                        () => ws.OpenFile(tab.Id, line), hint: "open");
                })]);
                return;
            }
            Core.Async<List<FileHit>>("files.query", new { root = ws.Path, query = text, limit = 60 }, (hits, _) =>
                found([.. (hits ?? []).Select(hit =>
                {
                    var slash = hit.Path.LastIndexOf('/');
                    return new PaletteItem(slash < 0 ? hit.Path : hit.Path[(slash + 1)..], slash < 0 ? "" : hit.Path[..slash], Icons.ForFile(hit.Path, false),
                        () => ws.OpenFile(Paths.Join(ws.Path, hit.Path), line));
                })]));
        });
    }

    public void ShowWorkspaceSwitcher()
    {
        ScanProjects();
        var currentId = Current?.Id;
        palette.Show(root, "Switch workspace, or type a folder path or a repository address", query =>
        {
            var items = new List<(int Rank, PaletteItem Item)>();
            var open = OpenRecords;
            // Most recently used first, with the one on screen last: Ctrl+R then
            // Enter flips between the two you are working in.
            var ordered = open.OrderBy(record => record.Id == currentId).ThenByDescending(record => record.LastUsed);
            foreach (var record in ordered.Where(record => Fuzzy.Matches(query, record.Name)))
            {
                var at = open.FindIndex(candidate => candidate.Id == record.Id);
                var number = at is >= 0 and < 9 ? $"Ctrl+{at + 1}" : "";
                var branch = loaded.GetValueOrDefault(record.Id)?.Git.BranchLabel
                    ?? (branchInfo.TryGetValue(record.Id, out var polled) ? polled.Branch : "");
                var detail = Paths.AbbreviatingTilde(Paths.Parent(record.Path)) + (branch.Length == 0 ? "" : $"  ·  {branch}");
                var id = record.Id;
                items.Add((Fuzzy.Rank(query, record.Name), new PaletteItem(record.Name, detail,
                    id == currentId ? Icons.CheckCircle : Icons.Stack, () => SwitchTo(id), hint: id == currentId ? "current" : number)));
            }
            foreach (var record in Records.Where(record => !record.IsOpen).OrderByDescending(record => record.LastUsed).Where(record => Fuzzy.Matches(query, record.Name)))
            {
                var id = record.Id;
                items.Add((10 + Fuzzy.Rank(query, record.Name), new PaletteItem(record.Name, Paths.AbbreviatingTilde(Paths.Parent(record.Path)),
                    Icons.Clock, () => SwitchTo(id), hint: "recent")));
            }
            var known = new HashSet<string>(Records.Select(record => record.Path), Paths.Comparer);
            foreach (var project in discovered.Where(project => !known.Contains(project.Path) && Fuzzy.Matches(query, project.Name)))
            {
                var path = project.Path;
                items.Add((20 + Fuzzy.Rank(query, project.Name), new PaletteItem(project.Name, Paths.AbbreviatingTilde(Paths.Parent(project.Path)),
                    project.Repo ? Icons.Branch : Icons.Folder, () => OpenWorkspace(path))));
            }
            var result = items.OrderBy(item => item.Rank).Select(item => item.Item).ToList();
            var typed = query.Trim();
            var looksLikePath = typed.StartsWith('~') || typed.StartsWith("\\\\", StringComparison.Ordinal) || (typed.Length > 2 && typed[1] == ':');
            if (looksLikePath && Paths.IsDirectory(Paths.ExpandingTilde(typed)))
            {
                result.Insert(0, new PaletteItem($"Open {typed}", "", Icons.Folder, () => OpenWorkspace(typed), hint: "folder"));
            }
            if (typed.Contains("://", StringComparison.Ordinal) || typed.StartsWith("git@", StringComparison.Ordinal))
            {
                result.Insert(0, new PaletteItem($"Clone {typed}", "", Icons.Download, () => CloneRepository(typed), hint: "clone"));
            }
            if (typed.Length == 0 || result.Count == 0)
            {
                result.Add(new PaletteItem("Open Folder…", "", Icons.Folder, AddFolder));
                result.Add(new PaletteItem("Clone Repository…", "", Icons.Download, () => CloneRepository()));
                result.Add(new PaletteItem("Add Projects Folder…", "offer every folder inside it here", Icons.NewFolder, AddProjectsRoot));
            }
            return result;
        });
    }

    public void ShowCommandPalette()
    {
        // The menu bar is the list of commands; shortcuts shown are the current ones.
        var commands = Keymap.Shared.Commands
            .Select(command => new PaletteItem(command.Title, command.Path, null, command.Perform, hint: command.Shortcut?.Display ?? ""))
            .Concat(CommandSources.SelectMany(source => source()))
            .ToList();
        palette.Show(root, "Run a command", query =>
            [.. commands
                .Select((item, index) => (Item: item, Index: index))
                .Where(pair => Fuzzy.Matches(query, pair.Item.Title))
                .OrderBy(pair => Fuzzy.Rank(query, pair.Item.Title))
                .ThenBy(pair => pair.Index)
                .Select(pair => pair.Item)]);
    }

    /// <summary>Commands that are not in the menu bar, such as those extensions add.</summary>
    public List<Func<List<PaletteItem>>> CommandSources { get; } = [];

    public void ShowThemePicker()
    {
        // The list is shown as it is known and read again meanwhile, off this
        // thread: an extension VS Code has installed since brings its themes
        // a moment later, and the list follows (see the constructor).
        ThemeManager.Shared.ReloadCatalog();
        var currentId = State.Settings.ThemeId;
        palette.Show(root, "Choose a theme  (↑ ↓ to preview)", query =>
            [.. ThemeManager.Shared.Catalog.Where(theme => Fuzzy.Matches(query, theme.Name)).Select(theme =>
                new PaletteItem(theme.Name, theme.Source, theme.Kind == "light" ? Icons.Sun : Icons.Moon,
                    () => ThemeManager.Shared.Select(theme), hint: theme.Id == currentId ? "current" : "",
                    preview: () => ThemeManager.Shared.Preview(theme)))],
            onCancel: ThemeManager.Shared.Apply);
        palette.Purpose = "themes";
    }

    // ----- Window -----

    public void Show() => Window.Show();

    private void RememberFrame()
    {
        if (!Window.IsLoaded) return;
        State.File.WindowMaximized = Window.WindowState == WindowState.Maximized;
        if (Window.WindowState == WindowState.Normal) State.File.WindowFrame = Frames.ToText(Window);
        State.Save();
    }

    public void ToggleFullScreen()
    {
        if (Window.WindowStyle == WindowStyle.None)
        {
            Window.WindowStyle = WindowStyle.SingleBorderWindow;
            Window.WindowState = State.File.WindowMaximized ? WindowState.Maximized : WindowState.Normal;
        }
        else
        {
            // Out of "maximized" first: a window that is already so does not grow over the taskbar.
            Window.WindowState = WindowState.Normal;
            Window.WindowStyle = WindowStyle.None;
            Window.WindowState = WindowState.Maximized;
        }
    }

    /// <summary>Asks about unsaved files in every workspace. False means stay open.</summary>
    public bool ConfirmQuit()
    {
        foreach (var (id, ws) in loaded.ToList())
        {
            if (!ws.HasUnsavedChanges) continue;
            if (Current?.Id != id) SwitchTo(id);
            if (!ws.ConfirmUnsaved()) return false;
        }
        // What a worker runs for its prime ends with Utopia. A scripted run says yes.
        if (AllianceWorker.Shared.IsBusy && Environment.GetEnvironmentVariable("UTOPIA_RUN") is null)
        {
            const string detail = "Claude Code is running here for the prime of this PC's alliance. It ends when Utopia quits.";
            if (!Dialog.Confirm("A program is running for the prime. Quit anyway?", detail, "Quit Anyway", destructive: true)) return false;
        }
        return true;
    }

    public void Shutdown()
    {
        pollTimer?.Stop();
        foreach (var (id, ws) in loaded.ToList())
        {
            if (Records.FirstOrDefault(record => record.Id == id) is { } record) Remember(ws, record);
            ws.Shutdown(force: true);
        }
        loaded.Clear();
        AllianceWorker.Shared.EndAll();
        State.SaveNow();
    }

    /// <summary>Quits the app, as closing the window does.</summary>
    public void Quit() => Window.Close();

    /// <summary>Writes a picture of the window's contents to a PNG file.</summary>
    private void Snapshot(string path)
    {
        try
        {
            root.UpdateLayout();
            var scale = Ui.PixelsPerDip(root);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth * scale), (int)Math.Ceiling(root.ActualHeight * scale),
                96 * scale, 96 * scale, PixelFormats.Pbgra32);
            bitmap.Render(root);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(Paths.Parent(Path.GetFullPath(path)));
            using var stream = File.Create(path);
            encoder.Save(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Error($"run: a picture could not be written to {path}", error);
        }
    }
}
