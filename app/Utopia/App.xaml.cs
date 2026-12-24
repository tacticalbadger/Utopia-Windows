using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Utopia.Alliance;
using Utopia.Terminal;
using Utopia.Updates;

namespace Utopia;

public partial class App : Application
{
    private MainWindowController? controller;
    private SingleInstance? instance;
    // This run only installs an update: see InstallUpdate.
    private bool installing;

    /// <summary>The version and build, as "0.3.3 (build 12)".</summary>
    internal static string VersionText =>
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "unknown";

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    private const int AnyProcess = -1;

    private static ImageSource? icon;

    /// <summary>The app's icon, for its windows.</summary>
    private static ImageSource? Icon
    {
        get
        {
            if (icon is not null) return icon;
            try
            {
                var decoder = new IconBitmapDecoder(new Uri("pack://application:,,,/Icon/Utopia.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                icon = decoder.Frames.OrderByDescending(frame => frame.PixelWidth).FirstOrDefault();
            }
            catch (Exception error) when (error is IOException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                Log.Error("the icon could not be read", error);
            }
            return icon;
        }
    }

    /// <summary>
    /// Makes a window one of the app's: its icon, and its keys. A key pressed
    /// in any window of the app is first asked of the shortcuts.
    /// </summary>
    internal static void Adopt(Window window)
    {
        if (Icon is { } image) window.Icon = image;
        window.PreviewKeyDown += (_, e) =>
        {
            if (Keymap.Shared.Handle(e)) e.Handled = true;
        };
    }

    /// <summary>The clock that times the start is started here, before anything of the app is read: see Perf.</summary>
    public App()
    {
        Perf.Begin();
        // While this thread reads how Windows' controls look, which takes it
        // a while, another reads the settings and loads the core: the first
        // window needs both, and neither needs this thread.
        Task.Run(() =>
        {
            try
            {
                _ = AppState.Shared;
                Core.Try<List<ThemeInfo>>("theme.catalog");
            }
            // Whatever is wrong is met again, and said, where the app asks in earnest.
            catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or TypeInitializationException) { }
        });
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        Perf.Mark("the look of Windows");
        base.OnStartup(e);

        // Logged, not swallowed: the app still stops, and the log says why.
        DispatcherUnhandledException += (_, args) => Log.Error("unhandled exception", args.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log.Error("unhandled exception (fatal): " + args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error("unobserved task exception", args.Exception);
            args.SetObserved();
        };

        // Started by a copy of the app that has fetched an update: this is
        // the new version, run from where it was unpacked, and all it does
        // is put itself in that copy's place.
        if (UpdateInstaller.Parse(e.Args, AppContext.BaseDirectory) is { } request)
        {
            InstallUpdate(request);
            return;
        }
        Log.Info($"Utopia {VersionText}");

        // An empty argument names nothing (and asked for as a path it stopped a second copy with an error).
        var paths = e.Args.Where(argument => argument.Length > 0 && !argument.StartsWith('-')).ToArray();
        // One copy per settings folder. A second one hands over what it was asked to open.
        instance = SingleInstance.Claim(AppPaths.SupportDirectory, args => Dispatcher.BeginInvoke(DispatcherPriority.Normal, () => OnSecondLaunch(args)));
        if (instance is null)
        {
            // Let the running copy bring its window to the front.
            AllowSetForegroundWindow(AnyProcess);
            var handed = SingleInstance.Send(AppPaths.SupportDirectory, [.. paths.Select(Path.GetFullPath)], TimeSpan.FromSeconds(5));
            Log.Info(handed ? "instance: handed over to the running app" : "instance: the running app did not answer");
            Shutdown(handed ? 0 : 1);
            return;
        }

        Perf.Mark("one copy");

        try
        {
            // The settings are read here, and the core loaded and asked for the
            // colours: the first window needs all three.
            _ = ThemeManager.Shared;
            Perf.Mark("settings and theme");
            // Language servers and extensions are given the environment a terminal would have.
            Shell.Load();
            // Which extensions are installed is read on another thread, from
            // now: it is usually known by the time what was open is put back.
            ExtensionCatalog.BeginReading();
            controller = new MainWindowController();
            Perf.Mark("window made");
        }
        // The core's DLL is missing, or is for another processor: the app cannot go on, and says why.
        catch (Exception error) when (error is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException or TypeInitializationException)
        {
            Log.Error("the core could not be loaded", error);
            MessageBox.Show("Utopia could not start: its core (utopia_core.dll) could not be loaded.\n\n" + (error.InnerException ?? error).Message,
                "Utopia", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        MainWindow = controller.Window;
        controller.Window.Closed += (_, _) => Shutdown();
        BuildMenu(controller);
        Keymap.Shared.Apply();
        Perf.Mark("menus");
        // The window is shown at once, with its bars and nothing between them.
        // What was open is put back when it has been drawn (see Open): a
        // workspace's panes read files and start programs, and none of that
        // is allowed to stand between starting the app and seeing its window.
        startArguments = e.Args;
        startPaths = paths;
        controller.Window.ContentRendered += (_, _) =>
        {
            Perf.SayLater("the window was drawn");
            Dispatcher.BeginInvoke(DispatcherPriority.Background, Open);
        };
        // A window that starts minimised is not drawn until it is brought up.
        // What was open does not wait for that.
        Ui.After(1.5, Open);
        controller.Show();
        Perf.Mark("shown");
        Perf.SayStart("the window was shown");
        Perf.Watch(Dispatcher);
        SessionEnding += (_, _) => controller.Shutdown();
    }

    private bool opened;
    private string[] startArguments = [];
    private string[] startPaths = [];

    /// <summary>
    /// Puts back what was open, opens what the command line named, and then
    /// starts what the window can be used without: updates, Alliance, the
    /// grammars. Once, after the first window has been drawn.
    /// </summary>
    private void Open()
    {
        if (opened || controller is not { } window) return;
        opened = true;
        var arguments = startArguments;
        var paths = startPaths;
        // A file is told its language as it is opened, and extensions bring
        // languages: so this waits for them to be read, but not for long. If
        // they come later still, they are taught then, to the files opened after.
        ExtensionCatalog.WhenKnown(() =>
        {
            Perf.SayLater("the extensions were read");
            window.Start();
            // Folders and files named on the command line are opened too.
            foreach (var path in paths) window.OpenPath(path);
            if (Environment.GetEnvironmentVariable("UTOPIA_RUN") is { Length: > 0 } script) window.RunScript(script);
            Perf.SayLater("what was open was put back");
            Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => Perf.SayLater("the window was first idle"));
            // Each of the rest in a turn of its own, after any key or click
            // that is waiting, so that none of them is felt.
            void Later(Action work) => Dispatcher.BeginInvoke(DispatcherPriority.Background, work);
            // Over-the-air updates. Not every run looks: see UpdatePolicy.
            Core.Background(() =>
            {
                var read = UpdateCenter.ReadForStart();
                Ui.Post(() => UpdateCenter.Shared.Start(arguments, () => window.Window, window.Quit, read));
            });
            Later(AllianceWorker.Shared.Start);
            Later(AlliancePrime.Shared.Start);
            Later(AllianceCenter.Shared.Start);
            // A copy the installer put here says which version it is now: it may
            // have updated itself since, and Windows' list would not know.
            Core.Background(InstalledCopy.RecordVersion);
            // Loading the grammars takes a moment; do it before the first file needs them.
            var themeId = T.C.Id;
            Core.Background(() => Core.Highlight("let x = 1\n", "warm.rs", themeId));
        }, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// This run is the new version, started from where an update was
    /// unpacked. It waits for the old app to be gone and puts itself in its
    /// place; a small window says so meanwhile.
    /// </summary>
    private void InstallUpdate(InstallRequest request)
    {
        installing = true;
        // The window is put away when the work is over, not before: closed
        // half way, an install would stop with the app's folder moved aside.
        var notice = new InstallingWindow(request.Version);
        notice.Show();
        Task.Run(() => UpdateCenter.RunInstaller(request)).ContinueWith(work =>
            Dispatcher.BeginInvoke(DispatcherPriority.Normal, () =>
            {
                if (work.Exception is { } failure) Log.Error("updates: stopped: the install failed", failure);
                notice.MayClose = true;
                Shutdown(work is { IsCompletedSuccessfully: true, Result: true } ? 0 : 1);
            }));
    }

    /// <summary>Another copy of the app was started. It has gone again and left what it was asked to open.</summary>
    private void OnSecondLaunch(string[] args)
    {
        Log.Info($"instance: second launch with {args.Length} thing(s) to open");
        if (controller is null) return;
        // What was open comes first, if this arrives before it was put back.
        if (!opened) Open();
        foreach (var path in args) controller.OpenPath(path);
        var window = controller.Window;
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!installing)
        {
            instance?.Dispose();
            // Last of all, once everything is saved: an update that was
            // fetched is started, to take this copy's place.
            UpdateCenter.Shared.InstallOnExit();
            Log.Info("exit");
        }
        base.OnExit(e);
    }

    // ----- The menus -----

    /// <summary>
    /// Builds the app's menus. They are the list of commands: every item
    /// that does something is a command with a shortcut of its own, which
    /// the Keyboard Shortcuts pane changes and the command palette lists.
    ///
    /// The shortcuts are Windows': the Mac's Command is Ctrl, its Option is
    /// Alt, and its Control with Command is Ctrl with Alt. A few differ
    /// where Windows, or a terminal, already means something by the key.
    /// </summary>
    private static void BuildMenu(MainWindowController c)
    {
        var menu = c.Menu;
        MenuItem Top(string title)
        {
            var item = new MenuItem { Header = title };
            menu.Items.Add(item);
            return item;
        }
        void Add(MenuItem parent, string title, string? shortcut, Action run, string[]? path = null)
        {
            var item = new MenuItem { Header = title.Replace("_", "__") };
            item.Click += (_, _) => run();
            parent.Items.Add(item);
            Keymap.Shared.Register(path ?? [(string)parent.Header], title, shortcut, run, item);
        }
        static void Line(MenuItem parent) => parent.Items.Add(new Separator());
        // Cut, copy and the like go to whatever has the keyboard, as Windows' own commands.
        static void Standard(MenuItem parent, string title, RoutedUICommand command, string gesture) =>
            parent.Items.Add(new MenuItem { Header = title, Command = command, InputGestureText = gesture });

        EditorPane? Editor() => c.Current?.ActiveEditor;
        CodeAssist? Assist() => Editor()?.Assist;
        Debugger? Debug() => c.Current?.Debugger;
        void RunGit(string[] args, string status) => c.Current?.RunGit(args, status);

        var file = Top("File");
        Add(file, "New File…", "ctrl+n", c.NewFile);
        Add(file, "Open File by Name…", "ctrl+p", c.ShowQuickOpen);
        Line(file);
        Add(file, "Save", "ctrl+s", () => Editor()?.Save());
        Add(file, "Save All", "ctrl+alt+s", () => c.Current?.SaveAll());
        Line(file);
        Add(file, "Close Tab", "ctrl+w", c.CloseActiveTab);
        Add(file, "Close Workspace", "ctrl+shift+w", c.CloseCurrentWorkspace);
        Line(file);
        Add(file, "Settings…", "ctrl+,", () => c.ShowPane(PaneKind.Settings));
        Add(file, "Keyboard Shortcuts…", "ctrl+alt+,", () => c.ShowPane(PaneKind.Keys));
        Add(file, "Choose Theme…", "ctrl+alt+t", c.ShowThemePicker);
        Line(file);
        Add(file, "Exit", null, c.Quit);

        var edit = Top("Edit");
        Standard(edit, "Undo", ApplicationCommands.Undo, "Ctrl+Z");
        Standard(edit, "Redo", ApplicationCommands.Redo, "Ctrl+Y");
        Line(edit);
        Standard(edit, "Cut", ApplicationCommands.Cut, "Ctrl+X");
        Standard(edit, "Copy", ApplicationCommands.Copy, "Ctrl+C");
        Standard(edit, "Paste", ApplicationCommands.Paste, "Ctrl+V");
        Standard(edit, "Select All", ApplicationCommands.SelectAll, "Ctrl+A");
        Line(edit);
        Add(edit, "Find…", "ctrl+f", () => Editor()?.ShowFind());
        Add(edit, "Find and Replace…", "ctrl+h", () => Editor()?.PromptReplace());
        Add(edit, "Find Next", "f3", () => Editor()?.FindNext(forward: true));
        Add(edit, "Find Previous", "shift+f3", () => Editor()?.FindNext(forward: false));
        Add(edit, "Use Selection for Find", "ctrl+e", () => Editor()?.UseSelectionForFind());
        Add(edit, "Find in Files…", "ctrl+shift+f", c.FindInFiles);
        Line(edit);
        Add(edit, "Go to Line…", "ctrl+g", () => Editor()?.PromptGoToLine());
        Add(edit, "Toggle Comment", "ctrl+/", () => Editor()?.ToggleComment());
        Add(edit, "Indent Lines", "ctrl+]", () => Editor()?.ShiftLines(indent: true));
        Add(edit, "Outdent Lines", "ctrl+[", () => Editor()?.ShiftLines(indent: false));

        var view = Top("View");
        Add(view, "Command Palette…", "ctrl+shift+p", c.ShowCommandPalette);
        Add(view, "Menu", "alt+m", c.ShowMenu);
        Line(view);
        Add(view, "Explorer", "ctrl+shift+e", () => c.ShowPane(PaneKind.Explorer));
        Add(view, "Search", null, () => c.ShowPane(PaneKind.Search));
        Add(view, "Changes", "ctrl+shift+g", () => c.ShowPane(PaneKind.SourceControl));
        Add(view, "Git Graph", "ctrl+alt+g", () => c.ShowPane(PaneKind.GitGraph));
        Add(view, "Terminal", "ctrl+`", () => c.Current?.ShowTerminal());
        Add(view, "Claude", "ctrl+alt+c", () => c.ShowPane(PaneKind.Claude));
        Line(view);
        Add(view, "Split Right", "ctrl+\\", () => c.Current?.ActiveDock.SplitActive(DockEdge.Right));
        Add(view, "Split Down", "ctrl+alt+\\", () => c.Current?.ActiveDock.SplitActive(DockEdge.Bottom));
        Add(view, "Next Tab", "ctrl+pagedown", () => c.Current?.ActiveDock.CycleTab(1));
        Add(view, "Previous Tab", "ctrl+pageup", () => c.Current?.ActiveDock.CycleTab(-1));
        Add(view, "Move Tab to New Window", "ctrl+alt+n", () =>
        {
            if (c.Current is { } ws && ws.ActiveDock.ActivePane is { } pane) ws.MoveToNewWindow(pane);
        });
        Add(view, "Bring All Panes Back to This Window", null, () => c.Current?.GatherFloats());
        Line(view);
        Add(view, "Use This Layout for New Workspaces", null, c.SaveLayoutAsDefault);
        Add(view, "Reset Layout", null, c.ResetLayout);
        var bar = new MenuItem { Header = "Workspace Bar" };
        view.Items.Add(bar);
        foreach (var (title, value) in new[] { ("Top", "top"), ("Left", "left"), ("Right", "right"), ("Hidden", "hidden") })
        {
            Add(bar, title, null, () => AppState.Shared.Update(settings => settings.WorkspaceBar = value), ["View", "Workspace Bar"]);
        }
        Line(view);
        Add(view, "Bigger Text", "ctrl+=", () => AppState.Shared.Update(settings => settings.FontSize = Math.Min(32, settings.FontSize + 1)));
        Add(view, "Smaller Text", "ctrl+-", () => AppState.Shared.Update(settings => settings.FontSize = Math.Max(8, settings.FontSize - 1)));
        Add(view, "Use My Own Text Colours", null, () => AppState.Shared.Update(settings => settings.Overrides.Enabled = !settings.Overrides.Enabled));
        Line(view);
        Add(view, "Full Screen", "alt+shift+return", c.ToggleFullScreen);

        var go = Top("Go");
        Add(go, "Go to Definition", "f12", () => Assist()?.GoTo(Feature.Definition));
        Add(go, "Go to Type Definition", null, () => Assist()?.GoTo(Feature.TypeDefinition));
        Add(go, "Go to Implementation", "ctrl+f12", () => Assist()?.GoTo(Feature.Implementation));
        Add(go, "Find References", "shift+f12", () => Assist()?.FindReferences());
        Line(go);
        Add(go, "Go to Symbol in File…", "ctrl+alt+o", () => Assist()?.ShowSymbols());
        Add(go, "Go to Symbol in Workspace…", "ctrl+t", c.ShowWorkspaceSymbols);
        Add(go, "Go Back", "alt+left", () => c.Current?.Intelligence.GoBack());
        Add(go, "Go Forward", "alt+right", () => c.Current?.Intelligence.GoForward());
        Line(go);
        Add(go, "Next Problem", "f8", () => c.GoToProblem(1));
        Add(go, "Previous Problem", "shift+f8", () => c.GoToProblem(-1));
        Line(go);
        Add(go, "Suggest Completions", "ctrl+space", () => Assist()?.RequestCompletion(null));
        Add(go, "Show Hover", "ctrl+alt+i", () =>
        {
            if (Editor() is { } editor) editor.Assist.ShowHover(editor.Selection.Start);
        });
        Add(go, "Rename Symbol…", "f2", () => Assist()?.Rename());
        Add(go, "Quick Fix…", "ctrl+.", () => Assist()?.ShowCodeActions());
        Add(go, "Format Document", "alt+shift+f", () => Assist()?.Format());
        Line(go);
        Add(go, "Problems", "ctrl+shift+m", () => c.ShowPane(PaneKind.Problems));
        Add(go, "Output", "ctrl+shift+u", () => c.ShowPane(PaneKind.Output));
        Add(go, "Restart Language Servers", null, () => c.Current?.Intelligence.Restart());

        var debug = Top("Debug");
        Add(debug, "Start or Continue", "f5", () => Debug()?.StartOrContinue());
        Add(debug, "Stop", "shift+f5", () => Debug()?.Stop());
        Add(debug, "Restart", "ctrl+shift+f5", () => Debug()?.Restart());
        Add(debug, "Pause", "f6", () => Debug()?.Pause());
        Line(debug);
        Add(debug, "Step Over", "f10", () => Debug()?.StepOver());
        Add(debug, "Step Into", "f11", () => Debug()?.StepIn());
        Add(debug, "Step Out", "shift+f11", () => Debug()?.StepOut());
        Line(debug);
        Add(debug, "Toggle Breakpoint", "f9", () =>
        {
            if (Editor() is { } editor) editor.ToggleBreakpoint(editor.CursorPosition.Line);
        });
        Add(debug, "Remove All Breakpoints", null, () =>
        {
            if (c.Current is not { } ws) return;
            var files = ws.Breakpoints.Keys.ToList();
            ws.Breakpoints.Clear();
            foreach (var path in files) ws.BreakpointsChanged(path);
            foreach (var editor in ws.Editors) editor.GutterNeedsDisplay();
        });
        Line(debug);
        Add(debug, "Show Debug Pane", "ctrl+shift+d", () => c.ShowPane(PaneKind.Debug));

        var extensions = Top("Extensions");
        Add(extensions, "Browse and Manage Extensions…", "ctrl+shift+x", () => c.ShowPane(PaneKind.Extensions));
        Add(extensions, "Restart Extensions", null, () => c.Current?.ExtensionHost.Restart());
        Add(extensions, "Show Extension Output", null, () =>
        {
            if (c.Current is not { } ws) return;
            ws.ShowTool(PaneKind.Output);
            (ws.PaneFor(PaneRef.Tool(PaneKind.Output)) as OutputPane)?.Select("Extensions");
        });
        Add(extensions, "Open Extension Settings File", null, () =>
        {
            var path = ExtensionSettings.UserFile;
            try
            {
                if (!File.Exists(path)) File.WriteAllText(path, "{\n}\n");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            c.Current?.OpenFile(path);
        });

        var workspace = Top("Workspace");
        Add(workspace, "Switch Workspace…", "ctrl+r", c.ShowWorkspaceSwitcher);
        Add(workspace, "Next Workspace", "ctrl+alt+right", () => c.CycleWorkspace(1));
        Add(workspace, "Previous Workspace", "ctrl+alt+left", () => c.CycleWorkspace(-1));
        Line(workspace);
        Add(workspace, "Open Folder…", "ctrl+o", c.AddFolder);
        Add(workspace, "Clone Repository…", "ctrl+shift+o", () => c.CloneRepository());
        Add(workspace, "Add Projects Folder…", null, c.AddProjectsRoot);
        Line(workspace);
        for (var n = 1; n <= 9; n++)
        {
            var index = n - 1;
            Add(workspace, $"Go to Workspace {n}", $"ctrl+{n}", () => c.SwitchToIndex(index));
        }

        var git = Top("Git");
        Add(git, "Fetch", null, () => RunGit(["fetch", "--all", "--prune"], "Fetching…"));
        Add(git, "Pull", null, () => RunGit(["pull"], "Pulling…"));
        Add(git, "Push", null, () => RunGit(["push"], "Pushing…"));
        Line(git);
        Add(git, "Stage All Changes", null, () => RunGit(["add", "-A"], "Staging…"));
        Add(git, "Stash Changes", null, () => RunGit(["stash", "push", "--include-untracked"], "Stashing…"));
        Add(git, "Pop Latest Stash", null, () => RunGit(["stash", "pop"], "Applying the stash…"));
        Line(git);
        Add(git, "Show Git Graph", null, () => c.ShowPane(PaneKind.GitGraph));
        Add(git, "Show Changes", null, () => c.ShowPane(PaneKind.SourceControl));

        var terminal = Top("Terminal");
        Add(terminal, "New Terminal", "ctrl+shift+`", () => c.Current?.NewTerminal());
        Add(terminal, "Show Terminal", null, () => c.Current?.ShowTerminal());

        var claude = Top("Claude");
        Add(claude, "Show Claude", null, () => c.ShowPane(PaneKind.Claude));
        Add(claude, "Send Selection or File to Claude", "ctrl+alt+k", c.SendSelectionToClaude);
        Add(claude, "Start Claude Again", null, () =>
        {
            if (c.Current is not { } ws) return;
            ws.ShowTool(PaneKind.Claude);
            (ws.PaneFor(PaneRef.Tool(PaneKind.Claude)) as ClaudePane)?.Restart();
        });

        var alliance = Top("Alliance");
        Add(alliance, "Show Alliance", null, () => c.ShowPane(PaneKind.Alliance));
        Add(alliance, "Check Ports Now", null, AlliancePrime.Shared.CheckNow);
        Line(alliance);
        Add(alliance, "Claude on the Worker", null, () => c.ShowPane(PaneKind.RemoteClaude));
        Add(alliance, "End Claude on the Worker", null, () =>
        {
            if (c.Current is { } ws) AlliancePrime.Shared.End(ws.Path);
        });
        Add(alliance, "Start a Port Now", null, () =>
        {
            if (c.Current is { } ws) AlliancePrime.Shared.StartRun(ws.Path);
        });

        var help = Top("Help");
        Add(help, "Keyboard Shortcuts in the Command Palette", null, c.ShowCommandPalette);
        Add(help, "Check for Updates…", null, () => UpdateCenter.Shared.Check(asked: true));
        Line(help);
        Add(help, "About Utopia", null, () => Dialog.Message("Utopia", $"Version {VersionText}\n\nA code editor: workspaces as tabs, panes that go anywhere, VS Code's themes and extensions, and Claude Code in a pane.", c.Window));
    }
}
