using System.Globalization;
using System.Windows.Threading;

namespace Utopia;

/// <summary>Where a window is, as it is saved: "left,top,width,height".</summary>
internal static class Frames
{
    public static string ToText(Window window) =>
        string.Create(CultureInfo.InvariantCulture, $"{window.Left:0.#},{window.Top:0.#},{window.Width:0.#},{window.Height:0.#}");

    public static Rect? Parse(string? text)
    {
        var parts = (text ?? "").Split(',');
        if (parts.Length != 4) return null;
        var numbers = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out numbers[i]) || !double.IsFinite(numbers[i])) return null;
        }
        return numbers[2] <= 0 || numbers[3] <= 0 ? null : new Rect(numbers[0], numbers[1], numbers[2], numbers[3]);
    }

    /// <summary>The frame moved, if it has to be, so that it lies on a screen that is there now.</summary>
    public static Rect OnScreen(Rect frame)
    {
        var left = SystemParameters.VirtualScreenLeft;
        var top = SystemParameters.VirtualScreenTop;
        var right = left + SystemParameters.VirtualScreenWidth;
        var bottom = top + SystemParameters.VirtualScreenHeight;
        var width = Math.Min(frame.Width, right - left);
        var height = Math.Min(frame.Height, bottom - top);
        var x = Math.Min(Math.Max(frame.X, left), Math.Max(left, right - width));
        var y = Math.Min(Math.Max(frame.Y, top), Math.Max(top, bottom - height));
        return new Rect(x, y, width, height);
    }
}

/// <summary>
/// A window holding panes that were pulled out of the main window. It has a
/// dock of its own, so more panes can be dropped into it and arranged there.
/// </summary>
internal sealed class FloatingDock
{
    public Window Window { get; }
    public DockView Dock { get; }
    private readonly WorkspaceController workspace;
    private bool closingByApp;

    public FloatingDock(WorkspaceController workspace, DockNode root, Rect frame)
    {
        this.workspace = workspace;
        Dock = new DockView(new DockLayout(root)) { Host = workspace };
        var placed = Frames.OnScreen(frame);
        Window = new Window
        {
            Left = placed.X,
            Top = placed.Y,
            Width = placed.Width,
            Height = placed.Height,
            MinWidth = 300,
            MinHeight = 200,
            Content = Dock,
            WindowStartupLocation = WindowStartupLocation.Manual,
            ShowInTaskbar = true,
            ShowActivated = false,
        };
        App.Adopt(Window);
        Dock.Rebuild();
        ApplyTheme();
        // Closing the window puts its panes back in the main window; nothing is lost.
        Window.Closing += (_, _) =>
        {
            if (!closingByApp) workspace.FloatClosed(this);
        };
        Window.SizeChanged += (_, _) => workspace.DockChanged();
        Window.LocationChanged += (_, _) => workspace.DockChanged();
        Window.Activated += (_, _) => workspace.Window?.WorkspaceUpdated(workspace);
    }

    public void ApplyTheme()
    {
        Window.Background = T.B(K.Bg);
        Dock.ApplyTheme();
    }

    public void UpdateTitle()
    {
        var pane = Dock.ActivePane is { } active ? workspace.PaneTitle(active) : "Panes";
        Window.Title = $"{pane} — {workspace.Name}";
    }

    public FloatRecord Record => new() { Frame = Frames.ToText(Window), Layout = Dock.Model.Root.Copy() };

    /// <summary>Closes the window without putting its panes anywhere: they have been moved, or the workspace is ending.</summary>
    public void Close()
    {
        closingByApp = true;
        // The pane views leave the window before it goes, so that they can be shown elsewhere.
        foreach (var group in Dock.GroupViews.Values) group.Release();
        Window.Close();
    }
}

/// <summary>
/// One open folder or repository: its layout, its panes and its git state.
/// Switching workspace swaps this whole object into the window, so open
/// files, terminals and layout all stay exactly as they were left.
/// </summary>
internal sealed class WorkspaceController : IDockHost
{
    public string Id { get; }
    public string Path { get; }
    public string Name { get; set; }
    /// <summary>The dock in the main window.</summary>
    public DockView Dock { get; }
    public List<FloatingDock> Floats { get; } = [];
    public MainWindowController? Window;

    private readonly Dictionary<PaneRef, Pane> panes = [];
    public GitStatus Git { get; private set; } = GitStatus.None;
    private FileWatcher? watcher;
    private readonly HashSet<string> pendingPaths = new(Paths.Comparer);
    private readonly Debouncer fileDebounce = new(0.3);
    private readonly Debouncer indexDebounce = new(2.0);
    private bool gitBusy;
    // What git is being asked for now: null when the panes are to be told whatever it says, else the paths that changed.
    private List<string>? gitCause;
    // Whether git is to be asked again once it has answered or rested, and for what.
    private bool gitOwed;
    private List<string>? owedCause;
    private long gitAsked;
    private long gitEnded;
    private TimeSpan gitTook;
    private DispatcherTimer? gitLater;
    public bool IsActive { get; private set; }
    private string? lastEditorGroup;
    public Dictionary<string, List<int>> Breakpoints { get; set; }

    private Intelligence? intelligence;
    private ExtensionHost? extensionHost;
    private Debugger? debugger;
    private bool extensionsStarted;

    /// <summary>Language servers, problems and output for this workspace.</summary>
    public Intelligence Intelligence => intelligence ??= new Intelligence(this);
    /// <summary>Runs this workspace's extensions.</summary>
    public ExtensionHost ExtensionHost => extensionHost ??= new ExtensionHost(this);
    public Debugger Debugger => debugger ??= new Debugger(this);

    /// <summary>Starts the extensions the first time the workspace comes on screen.</summary>
    private void StartExtensions()
    {
        if (extensionsStarted) return;
        extensionsStarted = true;
        Shell.WhenReady(() =>
        {
            if (IsActive || extensionsStarted) ExtensionHost.Start();
        });
        OnShutdown(() => ExtensionHost.Stop());
        OnDiskChange(paths => ExtensionHost.FilesChanged(paths));
    }

    /// <summary>Stops the extensions and starts the set that is installed and enabled now.</summary>
    public void RestartExtensions()
    {
        if (extensionsStarted) ExtensionHost.Restart();
    }

    /// <summary>A terminal an extension or a debugger asked for.</summary>
    public PaneRef NewExtensionTerminal(string name, string? directory, string? shell, List<string> arguments, Dictionary<string, string> environment)
    {
        var pane = PaneRef.NewTerminal();
        var terminal = new TerminalPane(this, pane) { Directory = directory, FixedTitle = name, ExtraEnvironment = environment };
        if (!string.IsNullOrEmpty(shell)) terminal.CustomLaunch = (shell, arguments);
        terminal.ApplyTheme();
        panes[pane] = terminal;
        Show(pane, focus: false);
        return pane;
    }

    private readonly List<Action<string>> breakpointListeners = [];

    public void OnBreakpointsChange(Action<string> listener) => breakpointListeners.Add(listener);

    /// <summary>The breakpoints of one file were changed in its editor.</summary>
    public void BreakpointsChanged(string file)
    {
        foreach (var listener in breakpointListeners.ToList()) listener(file);
        DockChanged();
    }

    public WorkspaceController(WorkspaceRecord record)
    {
        Id = record.Id;
        Path = record.Path;
        Name = record.Name;
        Breakpoints = new Dictionary<string, List<int>>(record.Breakpoints, Paths.Comparer);
        var isRepo = Directory.Exists(Paths.Join(record.Path, ".git")) || File.Exists(Paths.Join(record.Path, ".git"));
        var root = record.Layout?.Copy()
            ?? (AppState.Shared.File.DefaultLayout is { } template ? Fresh(template, isRepo) : null)
            ?? DockLayout.Standard(isRepo);
        Prune(root);
        Dock = new DockView(new DockLayout(root)) { Host = this };
        // The files that were open are read on another thread, and shown as
        // each has been read: putting a workspace back never waits for one.
        EditorPane.ReadsLater = true;
        try
        {
            Dock.Rebuild();
            foreach (var saved in record.Floats)
            {
                var layout = saved.Layout.Copy();
                Prune(layout);
                if (new DockLayout(layout).AllTabs.Count == 0) continue;
                var frame = Frames.Parse(saved.Frame) ?? new Rect(200, 200, 720, 520);
                if (frame.Width < 200 || frame.Height < 150) frame = new Rect(200, 200, 720, 520);
                Floats.Add(new FloatingDock(this, layout, frame));
            }
        }
        finally { EditorPane.ReadsLater = false; }
    }

    /// <summary>
    /// Files deleted since the layout was saved are not reopened, nor are
    /// diffs between documents that an extension held.
    /// </summary>
    private static void Prune(DockNode node)
    {
        if (node.IsSplit)
        {
            node.Children.ForEach(Prune);
        }
        else
        {
            // A file's name is kept in the one spelling panes are told apart by.
            for (var i = 0; i < node.Tabs.Count; i++)
            {
                if (node.Tabs[i].Kind == PaneKind.Editor) node.Tabs[i] = PaneRef.Editor(Paths.Canonical(node.Tabs[i].Id));
            }
            node.Tabs.RemoveAll(tab => tab.Kind == PaneKind.ExtensionDiff || (tab.Kind == PaneKind.Editor && !File.Exists(tab.Id)));
            node.Active = Math.Min(node.Active, Math.Max(0, node.Tabs.Count - 1));
        }
    }

    /// <summary>
    /// A saved default layout holds another workspace's files and terminals;
    /// only the arrangement of the tool panes is carried over.
    /// </summary>
    private static DockNode Fresh(DockNode template, bool isRepo)
    {
        var node = template.Copy();
        void Strip(DockNode n)
        {
            if (n.IsSplit)
            {
                n.Children.ForEach(Strip);
                return;
            }
            var kept = new List<PaneRef>();
            foreach (var tab in n.Tabs)
            {
                switch (tab.Kind)
                {
                    case PaneKind.Editor or PaneKind.Diff or PaneKind.Webview or PaneKind.ExtensionDiff: break;
                    case PaneKind.Terminal: kept.Add(PaneRef.NewTerminal()); break;
                    case PaneKind.GitGraph or PaneKind.SourceControl:
                        if (isRepo) kept.Add(tab);
                        break;
                    default: kept.Add(tab); break;
                }
            }
            n.Tabs = kept;
            n.Active = 0;
        }
        Strip(node);
        return node;
    }

    /// <summary>The repository root when this is a repository, else the folder itself.</summary>
    public string GitRoot => Git.Root is { Length: > 0 } root ? Paths.Canonical(root) : Path;
    public bool IsRepo => Git.Repo;

    // ----- Docks -----

    /// <summary>Every dock of this workspace: the main window's, then each pane window's.</summary>
    public IReadOnlyList<DockView> Docks => [Dock, .. Floats.Select(f => f.Dock)];

    public DockView? DockHolding(PaneRef pane) => Docks.FirstOrDefault(dock => dock.Model.Contains(pane));

    public bool Contains(PaneRef pane) => DockHolding(pane) is not null;

    public List<PaneRef> AllTabs => [.. Docks.SelectMany(dock => dock.Model.AllTabs)];

    /// <summary>The dock the user is working in: a pane window if one has the keyboard.</summary>
    public DockView ActiveDock => Floats.FirstOrDefault(f => f.Window.IsActive)?.Dock ?? Dock;

    /// <summary>Brings a pane that is somewhere in the layout to the front.</summary>
    public void Activate(PaneRef pane, bool focus = true)
    {
        if (DockHolding(pane) is not { } holder) return;
        if (Floats.FirstOrDefault(f => ReferenceEquals(f.Dock, holder)) is { } floating && IsActive)
        {
            if (focus) floating.Window.Activate();
        }
        else if (IsActive && focus && Dock.Window is { IsActive: false } main && Application.Current.Windows.OfType<System.Windows.Window>().Any(w => w.IsActive))
        {
            main.Activate();
        }
        holder.Activate(pane, focus);
    }

    /// <summary>Pulls a pane out into a window of its own.</summary>
    public void MoveToNewWindow(PaneRef pane) => TearOff(pane, null);

    /// <param name="point">Where on screen the pane was let go, in the units of layout; null to place the window by the main one.</param>
    public void TearOff(PaneRef pane, Point? point)
    {
        if (DockHolding(pane) is not { } source) return;
        // A window that holds only this pane is already on its own.
        if (!ReferenceEquals(source, Dock) && source.Model.AllTabs.Count == 1) return;
        var current = PaneView(pane).RenderSize;
        var size = new Size(Math.Min(Math.Max(current.Width, 520), 1100), Math.Min(Math.Max(current.Height + DockGroupView.TabHeight, 340), 800));
        source.Remove(pane);
        Point origin;
        if (point is { } at)
        {
            origin = new Point(at.X - 70, at.Y - 16);
        }
        else
        {
            var main = Dock.Window;
            var b = main is null ? new Rect(100, 100, 1200, 800) : new Rect(main.Left, main.Top, main.ActualWidth, main.ActualHeight);
            var step = Floats.Count % 6 * 26;
            origin = new Point(b.X + (b.Width - size.Width) / 2 + step, b.Y + (b.Height - size.Height) / 2 + step);
        }
        var floating = new FloatingDock(this, DockNode.Group([pane], editorHome: true), new Rect(origin, size));
        Floats.Add(floating);
        floating.UpdateTitle();
        if (IsActive)
        {
            floating.Window.Show();
            floating.Window.Activate();
        }
        FocusPane(pane);
        DockChanged();
    }

    /// <summary>The user closed a pane window: its panes go back to the main window.</summary>
    internal void FloatClosed(FloatingDock floating)
    {
        var tabs = floating.Dock.Model.AllTabs;
        foreach (var group in floating.Dock.GroupViews.Values) group.Release();
        Floats.Remove(floating);
        foreach (var pane in tabs) InsertIntoMain(pane);
        Dock.Rebuild();
        DockChanged();
    }

    private void CloseIfEmpty(DockView holder)
    {
        if (ReferenceEquals(holder, Dock) || holder.Model.AllTabs.Count > 0) return;
        if (Floats.FirstOrDefault(f => ReferenceEquals(f.Dock, holder)) is not { } floating) return;
        Floats.Remove(floating);
        floating.Close();
        DockChanged();
    }

    /// <summary>Puts every pane window's panes back in the main window.</summary>
    public void GatherFloats()
    {
        if (Floats.Count == 0) return;
        foreach (var floating in Floats.ToList())
        {
            var tabs = floating.Dock.Model.AllTabs;
            floating.Close();
            foreach (var pane in tabs) InsertIntoMain(pane);
        }
        Floats.Clear();
        Dock.Rebuild();
        DockChanged();
    }

    private static readonly PaneKind[] SideKinds = [PaneKind.Explorer, PaneKind.Search, PaneKind.SourceControl];
    private static readonly PaneKind[] BottomKinds = [PaneKind.Terminal, PaneKind.Problems, PaneKind.Output, PaneKind.Debug];

    /// <summary>Adds a pane to the main dock's layout in the place its kind belongs.</summary>
    private void InsertIntoMain(PaneRef pane)
    {
        var model = Dock.Model;
        if (model.Contains(pane)) return;
        if (SideKinds.Contains(pane.Kind))
        {
            if (model.Groups.FirstOrDefault(g => g.Tabs.Any(tab => SideKinds.Contains(tab.Kind))) is { } side) model.Add(pane, side);
            else model.DockAtRoot(DockEdge.Left, pane);
        }
        else if (pane.Kind == PaneKind.Claude)
        {
            model.DockAtRoot(DockEdge.Right, pane);
        }
        else if (pane.Kind is PaneKind.RemoteClaude or PaneKind.ExtensionView)
        {
            // Beside the Claude that runs here, when that is in the layout.
            if (model.Groups.FirstOrDefault(g => g.Tabs.Any(tab => tab.Kind == PaneKind.Claude)) is { } claude) model.Add(pane, claude);
            else model.DockAtRoot(DockEdge.Right, pane);
        }
        else if (BottomKinds.Contains(pane.Kind))
        {
            if (model.Groups.FirstOrDefault(g => g.Tabs.Any(tab => BottomKinds.Contains(tab.Kind))) is { } bottom)
            {
                model.Add(pane, bottom);
            }
            else
            {
                var home = model.EditorHome(lastEditorGroup);
                model.Add(pane, home);
                if (home.Tabs.Count > 1) model.Split(home.Id, DockEdge.Bottom, pane);
            }
        }
        else
        {
            model.Add(pane, model.EditorHome(lastEditorGroup));
        }
    }

    // ----- Lifecycle -----

    public void Activate()
    {
        IsActive = true;
        if (watcher is null)
        {
            watcher = new FileWatcher(Path, DiskChanged);
            watcher.Start();
        }
        foreach (var floating in Floats)
        {
            floating.UpdateTitle();
            floating.Window.Show();
        }
        RefreshGit();
        Reindex();
        StartExtensions();
        foreach (var pane in panes.Values.ToList()) pane.FilesChanged([]);
        foreach (var listener in activationListeners.ToList()) listener();
        if (Dock.ActivePane is { } active) FocusPane(active);
    }

    public void Deactivate()
    {
        IsActive = false;
        watcher?.Stop();
        watcher = null;
        foreach (var floating in Floats) floating.Window.Hide();
    }

    /// <summary>Asks what to do with each unsaved file. False means the user cancelled.</summary>
    public bool ConfirmUnsaved()
    {
        foreach (var pane in panes.Values.Where(pane => pane.IsDirty).ToList())
        {
            Activate(pane.Ref);
            if (!pane.ConfirmClose()) return false;
        }
        return true;
    }

    /// <summary>
    /// Ends everything the workspace runs. Unless forced, it first asks about
    /// unsaved files, and returns false if the user cancelled.
    /// </summary>
    public bool Shutdown(bool force)
    {
        if (!force && !ConfirmUnsaved()) return false;
        Deactivate();
        foreach (var work in shutdownWork.ToList()) work();
        shutdownWork.Clear();
        foreach (var pane in panes.Values.ToList()) pane.Dispose();
        panes.Clear();
        foreach (var floating in Floats.ToList()) floating.Close();
        return true;
    }

    /// <summary>Work to stop when the workspace closes (language servers and the like).</summary>
    private readonly List<Action> shutdownWork = [];
    private readonly List<Action> activationListeners = [];

    public void OnShutdown(Action work) => shutdownWork.Add(work);
    public void OnActivate(Action work) => activationListeners.Add(work);

    public DockNode Snapshot() => Dock.Model.Root.Copy();

    public List<FloatRecord> FloatRecords() => [.. Floats.Select(f => f.Record)];

    public bool HasUnsavedChanges => panes.Values.Any(pane => pane.IsDirty);

    // ----- Disk and git -----

    private void DiskChanged(List<string> paths)
    {
        // Of what git keeps for itself, only the files that say where the repository stands.
        var relevant = paths.Where(p =>
            p.Contains("\\.git\\", Paths.Comparison) ? GitChanges.IsGitsOwn(p) : !p.EndsWith("\\.git", Paths.Comparison)).ToList();
        if (relevant.Count == 0) return;
        foreach (var path in relevant) pendingPaths.Add(path);
        fileDebounce.Call(() =>
        {
            var changed = pendingPaths.ToList();
            pendingPaths.Clear();
            Perf.Count("file batches");
            // More than a pane can usefully be told of one by one: each is told
            // that anything may have changed, as when the workspace comes on
            // screen, and looks for itself.
            IReadOnlyList<string> told = changed.Count > GitChanges.MostPaths ? [] : changed;
            foreach (var pane in panes.Values.ToList()) pane.FilesChanged(told);
            foreach (var listener in diskListeners.ToList()) listener(changed);
            RefreshGitAfter(changed);
            indexDebounce.Call(Reindex);
        });
    }

    /// <summary>Called with the paths that changed on disk (extensions watch for these).</summary>
    private readonly List<Action<IReadOnlyList<string>>> diskListeners = [];

    public void OnDiskChange(Action<IReadOnlyList<string>> listener) => diskListeners.Add(listener);

    private void Reindex()
    {
        var root = Path;
        Core.Background(() =>
        {
            try { Core.CallNode("files.index", new { root }); }
            catch (CoreFailure) { }
        });
    }

    /// <summary>Asks git how things stand, and tells every pane what it says.</summary>
    public void RefreshGit() => ReadGit(null);

    /// <summary>
    /// Files changed on disk: git is asked how things stand, and the panes
    /// are told only if it says something new, or if the files are ones it
    /// lists (see <see cref="GitChanges"/>). While files go on changing
    /// git is given a rest between askings, twice as long as its last
    /// answer took, so that a long build does not keep it running.
    /// </summary>
    private void RefreshGitAfter(List<string> changed) => ReadGit(changed.Any(GitChanges.IsGitsOwn) ? null : changed);

    /// <summary>Git is to be asked again, for this as well as for whatever it was already owed for. Null, "tell the panes whatever it says", wins.</summary>
    private void Owe(List<string>? cause)
    {
        if (!gitOwed) owedCause = cause;
        else if (owedCause is null || cause is null) owedCause = null;
        else owedCause = owedCause.Count + cause.Count > GitChanges.MostPaths ? [] : [.. owedCause, .. cause];
        gitOwed = true;
    }

    private List<string>? TakeOwed()
    {
        var cause = owedCause;
        gitOwed = false;
        owedCause = null;
        return cause;
    }

    private void ReadGit(List<string>? cause)
    {
        if (gitBusy)
        {
            Owe(cause);
            return;
        }
        // Asked because files changed, git has its rest first. Asked outright, it has none.
        if (cause is not null && gitEnded != 0)
        {
            var rest = TimeSpan.FromSeconds(Math.Clamp(gitTook.TotalSeconds * 2, 0.25, 10));
            var since = System.Diagnostics.Stopwatch.GetElapsedTime(gitEnded);
            if (since < rest)
            {
                Owe(cause);
                gitLater ??= Ui.After((rest - since).TotalSeconds, () =>
                {
                    gitLater = null;
                    if (gitOwed) ReadGit(TakeOwed());
                });
                return;
            }
        }
        // Whatever was owed is asked for with this.
        if (gitOwed)
        {
            Owe(cause);
            cause = TakeOwed();
        }
        gitBusy = true;
        gitCause = cause;
        gitAsked = System.Diagnostics.Stopwatch.GetTimestamp();
        Perf.Count("git status");
        Core.Async<GitStatus>("git.status", new { root = Path }, (status, _) =>
        {
            gitBusy = false;
            gitEnded = System.Diagnostics.Stopwatch.GetTimestamp();
            gitTook = System.Diagnostics.Stopwatch.GetElapsedTime(gitAsked, gitEnded);
            var said = status ?? GitStatus.None;
            var asked = gitCause;
            var news = asked is null || !GitChanges.Same(Git, said) || GitChanges.Touches(said, asked, Path);
            Git = said;
            if (news)
            {
                Perf.Count("git told");
                foreach (var pane in panes.Values.ToList()) pane.GitChanged();
                Window?.WorkspaceUpdated(this);
            }
            // What came while git was answering. A timer already waiting will ask for it.
            if (gitOwed && gitLater is null) ReadGit(TakeOwed());
        });
    }

    /// <summary>
    /// Runs a git command that changes the repository, then reads its state
    /// again. Failures are shown to the user.
    /// </summary>
    public void RunGit(IEnumerable<string> args, string? status = null, bool quiet = false, Action<GitRun>? then = null)
    {
        var list = args.ToList();
        if (status is not null) Window?.SetStatus(status);
        Utopia.Git.Run(GitRoot, list, result =>
        {
            if (status is not null) Window?.SetStatus(null);
            if (!result.Ok && !quiet)
            {
                Dialog.Error($"git {list.FirstOrDefault() ?? ""} did not succeed", result.Message, Dock.Window);
            }
            RefreshGit();
            then?.Invoke(result);
        });
    }

    // ----- Panes -----

    public Pane? ExistingPane(PaneRef pane) => panes.GetValueOrDefault(pane);

    public List<EditorPane> Editors => [.. panes.Values.OfType<EditorPane>()];

    public List<WebviewPane> Webviews => [.. panes.Values.OfType<WebviewPane>()];

    public Pane PaneFor(PaneRef pane)
    {
        if (panes.TryGetValue(pane, out var existing)) return existing;
        var made = PaneFactory.Make(pane, this);
        panes[pane] = made;
        made.ApplyTheme();
        return made;
    }

    public EditorPane? ActiveEditor
    {
        get
        {
            if (ActiveDock.ActivePane is { Kind: PaneKind.Editor } active) return panes.GetValueOrDefault(active) as EditorPane;
            // Otherwise the file on show in the group files open in.
            if (Dock.Model.EditorHome(lastEditorGroup).ActiveTab is { Kind: PaneKind.Editor } home) return panes.GetValueOrDefault(home) as EditorPane;
            return null;
        }
    }

    public EditorPane? OpenFile(string file, int? line = null, int? column = null, int select = 0, bool focus = true)
    {
        file = Paths.Canonical(file);
        if (Paths.IsDirectory(file)) return null;
        var pane = PaneRef.Editor(file);
        if (Contains(pane))
        {
            Activate(pane, focus);
        }
        else
        {
            // Files open where the user is working, if that dock shows files.
            var active = ActiveDock;
            var target = !ReferenceEquals(active, Dock) && active.Model.AllTabs.Any(tab => tab.Kind == PaneKind.Editor) ? active : Dock;
            var preferred = target.ActiveGroup is { } group && (group.Tabs.Any(tab => tab.Kind == PaneKind.Editor) || group.IsEditorHome)
                ? group.Id
                : lastEditorGroup;
            var home = target.Model.EditorHome(preferred);
            if (ReferenceEquals(target, Dock)) lastEditorGroup = home.Id;
            target.Open(pane, home, focus);
        }
        var editor = PaneFor(pane) as EditorPane;
        if (line is { } wanted) editor?.GoTo(wanted, column ?? 0, select);
        return editor;
    }

    public void OpenDiff(PaneRef pane)
    {
        if (Contains(pane))
        {
            Activate(pane);
            (panes.GetValueOrDefault(pane) as DiffPane)?.Reload();
        }
        else
        {
            Dock.Open(pane, Dock.Model.EditorHome(lastEditorGroup));
        }
    }

    /// <summary>Brings a tool pane to the front, putting it back in the layout if it was closed.</summary>
    public void ShowTool(PaneKind kind, bool focus = true) => Show(PaneRef.Tool(kind), focus);

    public void Show(PaneRef pane, bool focus = true)
    {
        if (!Contains(pane))
        {
            InsertIntoMain(pane);
            Dock.Rebuild();
            DockChanged();
        }
        Activate(pane, focus);
    }

    public void NewTerminal(string? directory = null)
    {
        var pane = PaneRef.NewTerminal();
        if (directory is not null)
        {
            var terminal = new TerminalPane(this, pane) { Directory = directory };
            terminal.ApplyTheme();
            panes[pane] = terminal;
        }
        Show(pane);
    }

    public void ShowTerminal()
    {
        var existing = AllTabs.Where(tab => tab.Kind == PaneKind.Terminal).Select(tab => (PaneRef?)tab).FirstOrDefault();
        if (existing is { } found) Activate(found); else NewTerminal();
    }

    /// <summary>Types text into the Claude pane, opening it first if need be.</summary>
    public void SendToClaude(string text)
    {
        ShowTool(PaneKind.Claude);
        (PaneFor(PaneRef.Tool(PaneKind.Claude)) as ClaudePane)?.Type(text);
    }

    public void SaveAll()
    {
        foreach (var editor in Editors.Where(editor => editor.IsDirty)) editor.Save();
    }

    public void ApplyTheme()
    {
        Dock.ApplyTheme();
        foreach (var floating in Floats) floating.ApplyTheme();
        foreach (var pane in panes.Values.ToList()) pane.ApplyTheme();
        if (extensionsStarted) ExtensionHost.ThemeChanged();
    }

    public void SettingsChanged()
    {
        if (extensionsStarted) ExtensionHost.ConfigurationChanged();
        foreach (var editor in Editors) editor.ApplySettings();
        foreach (var terminal in panes.Values.OfType<TerminalPane>().ToList()) terminal.ApplyTheme();
        (panes.GetValueOrDefault(PaneRef.Tool(PaneKind.Explorer)) as ExplorerPane)?.ReloadTree();
    }

    /// <summary>The tab title or unsaved mark of a pane changed.</summary>
    public void PaneChanged(Pane pane)
    {
        foreach (var dock in Docks) dock.RefreshTabs();
        foreach (var floating in Floats) floating.UpdateTitle();
        Window?.WorkspaceUpdated(this);
        // Extensions know a tab by its title and its unsaved mark.
        if (extensionsStarted) ExtensionHost.Views.Refresh();
    }

    // ----- IDockHost -----

    public FrameworkElement PaneView(PaneRef pane) => PaneFor(pane).View;

    public string PaneTitle(PaneRef pane) => panes.GetValueOrDefault(pane)?.Title ?? pane.DefaultTitle;

    public bool PaneIsDirty(PaneRef pane) => panes.GetValueOrDefault(pane)?.IsDirty ?? false;

    public ImageSource? PaneIcon(PaneRef pane) => (panes.GetValueOrDefault(pane) as WebviewPane)?.Icon;

    public void PaneDidShow(PaneRef pane)
    {
        PaneFor(pane).DidShow();
        if (pane.Kind == PaneKind.Editor && Dock.Model.GroupContaining(pane) is { } group) lastEditorGroup = group.Id;
        foreach (var floating in Floats) floating.UpdateTitle();
        Window?.WorkspaceUpdated(this);
    }

    public void FocusPane(PaneRef pane)
    {
        if (!IsActive) return;
        var target = panes.GetValueOrDefault(pane);
        // The pane's view may have only just been put in its place; it takes the keyboard once it is there.
        Ui.Post(() =>
        {
            if (IsActive && target is not null && target.View.IsVisible) target.Focus();
        });
        Window?.WorkspaceUpdated(this);
    }

    public void RequestClose(IReadOnlyList<PaneRef> refs)
    {
        foreach (var pane in refs.ToList())
        {
            if (panes.TryGetValue(pane, out var existing))
            {
                if (!existing.ConfirmClose()) break;
                existing.Dispose();
                panes.Remove(pane);
            }
            if (DockHolding(pane) is { } holder)
            {
                holder.Remove(pane);
                CloseIfEmpty(holder);
            }
        }
        Window?.WorkspaceUpdated(this);
    }

    public void DockChanged()
    {
        Window?.LayoutChanged(this);
        if (extensionsStarted) ExtensionHost.Views.Refresh();
    }

    public void GroupUsed()
    {
        if (extensionsStarted) ExtensionHost.Views.Refresh();
    }

    public void AddExtensionItems(ContextMenu menu, DockView dock, DockNode group) => ExtensionHost.Views.AddItems(menu, dock, group);

    public void BeginPaneDrag()
    {
        foreach (var dock in Docks) dock.BeginDrag();
    }

    public void EndPaneDrag(PaneRef pane, DockView source, Point screenPoint, bool dropped)
    {
        foreach (var dock in Docks) dock.EndDrag();
        // The window the pane came from has closed if it held nothing else, and is no longer among them.
        source.EndDrag();
        if (dropped) return;
        // Let go outside every window of the app: the pane becomes a window.
        if (TabDrag.OverAWindow(screenPoint)) return;
        var scale = Ui.PixelsPerDip(source);
        TearOff(pane, new Point(screenPoint.X / scale, screenPoint.Y / scale));
    }

    public void PaneMoved(DockView source, DockView target)
    {
        CloseIfEmpty(source);
        foreach (var floating in Floats) floating.UpdateTitle();
        Floats.FirstOrDefault(f => ReferenceEquals(f.Dock, target))?.Window.Activate();
        DockChanged();
    }

    public void AddTabMenuItems(PaneRef pane, ContextMenu menu)
    {
        if (pane.Kind != PaneKind.Editor) return;
        var file = pane.Id;
        menu.Items.Add(new Separator());
        menu.Items.Add(Make.Item("Reveal in File Explorer", () => Shell32.Reveal(file)));
        menu.Items.Add(Make.Item("Copy Path", () => Shell32.Copy(file)));
        menu.Items.Add(Make.Item("Mention in Claude", () => SendToClaude($"@{Paths.Relative(file, Path)} ")));
    }
}
