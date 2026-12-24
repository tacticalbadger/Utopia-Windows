using System.Text.RegularExpressions;

namespace Utopia;

internal enum ExtensionOrigin { Utopia, VsCode, VsCodeBundled }

/// <summary>An extension installed in Utopia's own extensions folder, or found in the VS Code on this PC.</summary>
/// <param name="RunsCode">True when it has a program to run, not only themes or snippets.</param>
/// <param name="Origin">Where it lives: Utopia's own folder, or the VS Code installed on this PC.</param>
internal sealed record InstalledCode(string Id, string Name, string Version, string Path, bool RunsCode, JsonObject Manifest, ExtensionOrigin Origin)
{
    public JsonObject Contributes => Manifest.Obj("contributes") ?? [];

    /// <summary>Utopia's own extensions are on unless switched off; VS Code's are off unless switched on.</summary>
    public bool IsEnabled
    {
        get
        {
            var settings = AppState.Shared.Settings;
            return Origin == ExtensionOrigin.Utopia ? !settings.DisabledExtensions.Contains(Id) : settings.BorrowedExtensions.Contains(Id);
        }
    }

    /// <summary>What it adds, in a few words, for the list.</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            int Count(string key) => Contributes.Arr(key)?.Count ?? 0;
            if (Count("themes") > 0) parts.Add($"{Count("themes")} theme{(Count("themes") == 1 ? "" : "s")}");
            if (Count("languages") > 0) parts.Add("languages");
            if (Count("commands") > 0) parts.Add($"{Count("commands")} commands");
            if (Count("debuggers") > 0) parts.Add("debugger");
            if (RunsCode && parts.Count == 0) parts.Add("runs code");
            return string.Join(" · ", parts);
        }
    }
}

internal static class ExtensionCatalog
{
    // What is installed is read from the disk on another thread, never on
    // the window's: an extension's manifest is a file, a first read of one
    // can be held up for a long time (by software that checks files as they
    // are opened, for one), and there may be a hundred of them. What was
    // last read is kept here, for the window's thread alone.
    private static List<InstalledCode>? installed;
    private static List<InstalledCode>? borrowable;
    /// <summary>Counts the readings, so that one begun earlier cannot replace one made since.</summary>
    private static int installedReadings;
    private static int borrowableReadings;
    private static bool readingInstalled;
    private static bool readingBorrowable;
    /// <summary>When Utopia's extensions folder was itself last changed, as it stood when the folder was last read.</summary>
    private static DateTime? installedStamp;
    private static readonly List<Action> Waiting = [];

    /// <summary>VS Code's own language extensions, which are known to work in Utopia's host.</summary>
    private static readonly HashSet<string> BundledWorthOffering =
    [
        "json-language-features", "css-language-features", "html-language-features", "typescript-language-features",
        "markdown-language-features", "emmet", "php-language-features",
    ];

    /// <summary>Where VS Code keeps the extensions it comes with: its folder under the account's programs, or under Program Files.</summary>
    private static IEnumerable<string> BundledFolders()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return
        [
            Path.Combine(local, "Programs", "Microsoft VS Code", "resources", "app", "extensions"),
            Path.Combine(programs, "Microsoft VS Code", "resources", "app", "extensions"),
        ];
    }

    private static bool AnyBorrowed => AppState.Shared.Settings.BorrowedExtensions.Count > 0;

    /// <summary>
    /// True once what there is to run has been read: Utopia's own extensions,
    /// and VS Code's too if any of those is switched on.
    /// </summary>
    public static bool IsKnown =>
        installed is not null && !readingInstalled && (!AnyBorrowed || (borrowable is not null && !readingBorrowable));

    /// <summary>
    /// Extensions that run code in the VS Code installed on this PC: the
    /// user's own, and VS Code's built-in language extensions. They are used
    /// in place, and only the ones the user switches on. As last read: the
    /// first asking begins the reading and has nothing, and
    /// <see cref="Notices.ExtensionListChanged"/> says when there is something.
    /// </summary>
    public static List<InstalledCode> Borrowable()
    {
        if (borrowable is null && !readingBorrowable) ReadBorrowable();
        return borrowable ?? [];
    }

    /// <summary>Every extension in Utopia's extensions folder, as last read (see <see cref="Borrowable"/>).</summary>
    public static List<InstalledCode> Installed()
    {
        if (installed is null && !readingInstalled) ReadInstalled();
        return installed ?? [];
    }

    /// <summary>Begins reading what is installed, as the app starts, so that it is known by the time it is wanted.</summary>
    public static void BeginReading()
    {
        Installed();
        if (AnyBorrowed) Borrowable();
    }

    /// <summary>
    /// Runs work on the window's thread once what there is to run is known:
    /// now, if it is. With <paramref name="atMost"/> it is run after that
    /// long whatever is known, for work that is better done without the
    /// extensions than not done.
    /// </summary>
    public static void WhenKnown(Action work, TimeSpan? atMost = null)
    {
        if (IsKnown)
        {
            work();
            return;
        }
        var done = false;
        void Once()
        {
            if (done) return;
            done = true;
            work();
        }
        Waiting.Add(Once);
        if (atMost is { } limit) Ui.After(limit.TotalSeconds, Once);
        BeginReading();
    }

    private static void ReadInstalled()
    {
        var reading = ++installedReadings;
        readingInstalled = true;
        var folder = AppPaths.ExtensionsDirectory;
        Core.Background(() =>
        {
            // Before the reading: a change made while it reads is then found again.
            var stamp = Stamp(folder);
            var list = Scan(folder, ExtensionOrigin.Utopia);
            Ui.Post(() =>
            {
                // A reading begun since this one has the newer list.
                if (reading != installedReadings) return;
                installed = list;
                installedStamp = stamp;
                readingInstalled = false;
                Settled();
            });
        });
    }

    private static DateTime? Stamp(string folder)
    {
        try { return Directory.Exists(folder) ? Directory.GetLastWriteTimeUtc(folder) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Looks whether Utopia's extensions folder has changed since it was
    /// read: an extension put there or taken away by hand, or by another
    /// copy of the app. If it has, the folder is read again and the lists
    /// that show extensions follow; nothing that runs is restarted for it,
    /// and the extensions of a workspace opened afterwards are the new ones.
    /// The looking asks the disk, so it is done on another thread.
    /// </summary>
    public static void LookAgain()
    {
        if (installed is null || readingInstalled) return;
        var folder = AppPaths.ExtensionsDirectory;
        var known = installedStamp;
        var reading = installedReadings;
        Core.Background(() =>
        {
            if (Stamp(folder) == known) return;
            Ui.Post(() =>
            {
                // Read again meanwhile, for whatever reason: that reading has seen the change.
                if (reading == installedReadings) ReadInstalled();
            });
        });
    }

    private static void ReadBorrowable()
    {
        var reading = ++borrowableReadings;
        readingBorrowable = true;
        var own = AppPaths.ExtensionsDirectory;
        var users = Path.Combine(AppPaths.Home, ".vscode", "extensions");
        var bundled = BundledFolders().ToList();
        Core.Background(() =>
        {
            var byId = new Dictionary<string, InstalledCode>();
            var mine = Scan(own, ExtensionOrigin.Utopia).Select(ext => ext.Id).ToHashSet();
            foreach (var ext in Scan(users, ExtensionOrigin.VsCode))
            {
                // Several versions may sit side by side; the folders sort oldest first.
                if (ext.RunsCode && !mine.Contains(ext.Id)) byId[ext.Id] = ext;
            }
            foreach (var folder in bundled)
            {
                foreach (var ext in Scan(folder, ExtensionOrigin.VsCodeBundled))
                {
                    if (ext.RunsCode && BundledWorthOffering.Contains(Paths.Name(ext.Path))) byId[ext.Id] = ext;
                }
            }
            List<InstalledCode> list = [.. byId.Values.OrderBy(ext => ext.Name, StringComparer.CurrentCultureIgnoreCase)];
            Ui.Post(() =>
            {
                if (reading != borrowableReadings) return;
                borrowable = list;
                readingBorrowable = false;
                Settled();
            });
        });
    }

    /// <summary>A reading has come back: the lists that show extensions draw again, and whoever waited is told.</summary>
    private static void Settled()
    {
        // Switched on, VS Code's are part of what runs: read them too before saying all is known.
        if (AnyBorrowed) Borrowable();
        if (IsKnown)
        {
            RegisterLanguages();
            var work = Waiting.ToList();
            Waiting.Clear();
            foreach (var item in work) item();
        }
        Notices.PostExtensionListChanged();
    }

    private static JsonObject? ReadObject(string path)
    {
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    /// <summary>Reads the manifest of every extension in a folder. It opens files: never called on the window's thread.</summary>
    private static List<InstalledCode> Scan(string folder, ExtensionOrigin origin)
    {
        var found = new List<InstalledCode>();
        string[] entries;
        try { entries = Directory.Exists(folder) ? Directory.GetDirectories(folder) : []; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return found; }
        foreach (var path in entries.Order(StringComparer.Ordinal))
        {
            if (ReadObject(Path.Combine(path, "package.json")) is not { } manifest) continue;
            if (manifest.Str("publisher") is not { } publisher || manifest.Str("name") is not { } name) continue;
            var display = manifest.Str("displayName") ?? name;
            if (display.Length > 2 && display.StartsWith('%') && display.EndsWith('%') && ReadObject(Path.Combine(path, "package.nls.json")) is { } nls)
            {
                var key = display[1..^1];
                display = nls.Str(key) ?? nls.Obj(key).Str("message") ?? name;
            }
            found.Add(new InstalledCode($"{publisher}.{name}", display, manifest.Str("version") ?? "", path,
                manifest["main"] is JsonValue main && main.AsStr() is not null, manifest, origin));
        }
        return found;
    }

    /// <summary>
    /// What is on the disk has changed: an extension was installed or taken
    /// away. It is read again, and when it is known the languages are taught
    /// again and the extensions of every workspace start afresh.
    /// </summary>
    public static void Invalidate()
    {
        // Which of VS Code's are offered depends on what Utopia has itself.
        borrowable = null;
        borrowableReadings++;
        readingBorrowable = false;
        ReadInstalled();
        WhenKnown(Changed);
    }

    /// <summary>What is switched on has changed, or what is installed has and is known again.</summary>
    private static void Changed()
    {
        RegisterLanguages();
        Notices.PostExtensionsChanged();
    }

    /// <summary>The extensions the host should run: Utopia's own, and any borrowed from VS Code.</summary>
    public static List<InstalledCode> Runnable()
    {
        var list = Installed().Where(ext => ext.RunsCode && ext.IsEnabled).ToList();
        if (AnyBorrowed) list.AddRange(Borrowable().Where(ext => ext.IsEnabled));
        return list;
    }

    /// <summary>Everything that is switched on, for the languages and debuggers they declare.</summary>
    private static List<InstalledCode> Active()
    {
        var list = Installed().Where(ext => ext.IsEnabled).ToList();
        if (AnyBorrowed) list.AddRange(Borrowable().Where(ext => ext.IsEnabled));
        return list;
    }

    public static void SetBorrowed(string id, bool on)
    {
        AppState.Shared.Update(settings =>
        {
            settings.BorrowedExtensions.RemoveAll(other => other == id);
            if (on) settings.BorrowedExtensions.Add(id);
        });
        // The first one switched on may be the first time VS Code's are read.
        WhenKnown(Changed);
    }

    /// <summary>Teaches the editor the languages extensions add (their ids and file names).</summary>
    public static void RegisterLanguages()
    {
        var found = new List<(string, List<string>, List<string>)>();
        foreach (var ext in Active())
        {
            foreach (var language in ext.Contributes.Arr("languages").Objects())
            {
                if (language.Str("id") is not { } id) continue;
                var extensions = language.Arr("extensions").Strings().Select(ending => ending.ToLowerInvariant()).ToList();
                var names = language.Arr("filenames").Strings().ToList();
                if (extensions.Count > 0 || names.Count > 0) found.Add((id, extensions, names));
            }
        }
        LanguageId.Contributed = found;
    }

    /// <summary>The debuggers extensions declare: the debug type and how its adapter is started.</summary>
    public static List<(string Type, string Label, InstalledCode Extension, JsonObject Info)> Debuggers()
    {
        var found = new List<(string, string, InstalledCode, JsonObject)>();
        foreach (var ext in Active())
        {
            foreach (var info in ext.Contributes.Arr("debuggers").Objects())
            {
                if (info.Str("type") is { } type) found.Add((type, info.Str("label") ?? type, ext, info));
            }
        }
        return found;
    }

    public static void SetEnabled(string id, bool enabled)
    {
        AppState.Shared.Update(settings =>
        {
            settings.DisabledExtensions.RemoveAll(other => other == id);
            if (!enabled) settings.DisabledExtensions.Add(id);
        });
        WhenKnown(Changed);
    }

    public static void Uninstall(InstalledCode ext)
    {
        RecycleBin.Send(ext.Path);
        ThemeManager.Shared.ReloadCatalog();
        Invalidate();
    }

    /// <summary>Where node is: the user's choice, or the first on the PATH.</summary>
    public static string? Node
    {
        get
        {
            var chosen = AppState.Shared.Settings.NodePath.Trim();
            return Shell.Which(chosen.Length == 0 ? "node" : chosen);
        }
    }

    /// <summary>The extension host program, beside the app.</summary>
    public static string? HostScript
    {
        get
        {
            var candidates = new List<string>();
            if (Environment.GetEnvironmentVariable("UTOPIA_EXTHOST_DIR") is { Length: > 0 } given) candidates.Add(Path.Combine(given, "host.js"));
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "exthost", "host.js"));
            return candidates.FirstOrDefault(File.Exists);
        }
    }

    /// <summary>A stable, anonymous id for this installation, which extensions may ask for.</summary>
    public static string MachineId
    {
        get
        {
            var file = Path.Combine(AppPaths.SupportDirectory, "machine-id");
            try
            {
                if (File.Exists(file) && File.ReadAllText(file).Trim() is { Length: > 0 } existing) return existing;
                var fresh = Guid.NewGuid().ToString().ToLowerInvariant();
                File.WriteAllText(file, fresh);
                return fresh;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return "00000000-0000-0000-0000-000000000000";
            }
        }
    }
}

/// <summary>
/// Runs the enabled extensions for one workspace, in a Node process, and
/// connects what they offer to the editor.
/// </summary>
internal sealed partial class ExtensionHost(WorkspaceController workspace) : ICodeProvider
{
    public sealed record StatusItem(string Text, string Tooltip, JsonObject? Command, int Priority);

    private RpcPeer? peer;
    public bool IsRunning { get; private set; }
    /// <summary>True once the host has read its extensions and takes requests.</summary>
    public bool IsReady { get; private set; }
    /// <summary>Why the host is not running, when it cannot.</summary>
    public string? Problem { get; private set; }
    private ExtensionViews? views;
    /// <summary>What the extensions show, and the menu that opens it.</summary>
    public ExtensionViews Views => views ??= new ExtensionViews(workspace, this);
    private Dictionary<string, List<(HashSet<string> Languages, HashSet<string> Triggers)>> features = [];
    private readonly Dictionary<string, int> open = [];
    public Dictionary<string, StatusItem> StatusItems { get; } = [];
    /// <summary>The commands that make sense now, for the command palette.</summary>
    public List<(string Id, string Title)> Commands => [.. Views.Menus.SelectMany(menu => menu.Commands.Select(command => (command.Id, command.Title)))];
    public HashSet<string> DebugTypes { get; private set; } = [];
    private readonly Dictionary<int, PaneRef> terminals = [];
    private string lastActive = "";
    private readonly Debouncer activeDebounce = new(0.06);

    public string Name => "extensions";
    private Intelligence Intelligence => workspace.Intelligence;

    // ----- Lifecycle -----

    /// <summary>How many times a start was asked for or called off, so that a start overtaken by either is dropped when its answers come.</summary>
    private int launches;
    private bool starting;

    /// <summary>
    /// Starts the host if there is anything for it to run; <see cref="Problem"/>
    /// says why not, otherwise. Nothing here waits: what is installed, where
    /// Node is, this installation's id, the settings extensions read and the
    /// program itself are all asked for or started off the window's thread,
    /// and the host is running a moment after this returns.
    /// </summary>
    public void Start()
    {
        if (IsRunning || starting) return;
        starting = true;
        var launch = ++launches;
        ExtensionCatalog.WhenKnown(() =>
        {
            if (launch == launches) Prepare(launch);
        });
    }

    /// <summary>The start came to nothing. Panes that were waiting for a page say why it is not coming.</summary>
    private void Refuse(string why)
    {
        starting = false;
        Problem = why;
        Views.HostStopped();
    }

    private void Prepare(int launch)
    {
        var extensions = ExtensionCatalog.Runnable();
        if (extensions.Count == 0)
        {
            Refuse("No extensions that run code are installed and enabled.");
            return;
        }
        var chosen = AppState.Shared.Settings.NodePath.Trim();
        var folder = workspace.Path;
        Core.Background(() =>
        {
            var node = Shell.Which(chosen.Length == 0 ? "node" : chosen);
            var script = ExtensionCatalog.HostScript;
            var machine = ExtensionCatalog.MachineId;
            // Read now, so that the window's thread finds them read when it asks.
            ExtensionSettings.Shared.All(folder);
            Ui.Post(() =>
            {
                if (launch == launches) Launch(launch, extensions, node, script, machine);
            });
        });
    }

    private void Launch(int launch, List<InstalledCode> extensions, string? node, string? script, string machine)
    {
        if (node is null)
        {
            const string message = "Extensions that run code need Node.js, which was not found. Install it (for example with “winget install OpenJS.NodeJS.LTS”), or set its path in state.json (nodePath).";
            Intelligence.Log("Extensions", message + "\n");
            Refuse(message);
            return;
        }
        if (script is null)
        {
            Refuse("The extension host is missing from this copy of Utopia.");
            return;
        }
        Transport.StartAsync(node, [script], workspace.Path, (transport, failure) =>
        {
            if (launch != launches)
            {
                // Stopped, or started again, while Windows was starting this one.
                transport?.Stop();
                return;
            }
            if (transport is null)
            {
                Intelligence.Log("Extensions", $"The extension host could not be started: {failure}\n");
                Refuse(failure ?? "The extension host could not be started.");
                return;
            }
            starting = false;
            Problem = null;
            Begin(transport, extensions, node, machine);
        });
    }

    private void Begin(Transport transport, List<InstalledCode> extensions, string node, string machine)
    {
        var started = new RpcPeer(transport);
        peer = started;
        IsRunning = true;
        transport.OnStderr = text => Intelligence.Log("Extensions", text);
        // After a restart the host before this one may still be finishing; only the latest is heard.
        bool Heeded() => IsRunning && ReferenceEquals(peer, started);
        transport.OnExit = code =>
        {
            if (Heeded()) Exited(code);
        };
        started.OnNotification = (method, parameters) =>
        {
            if (Heeded()) Notified(method, parameters as JsonObject ?? []);
        };
        started.OnRequest = (method, parameters, reply) =>
        {
            if (Heeded()) Requested(method, parameters as JsonObject ?? [], reply);
            else reply(null, new RpcFailure(-1, "The extensions are stopping"));
        };
        Intelligence.Log("Extensions", $"Starting {extensions.Count} extension{(extensions.Count == 1 ? "" : "s")} with {node}\n");
        var storage = Path.Combine(AppPaths.SupportDirectory, "extension-storage");
        var parameters = new JsonObject
        {
            ["folders"] = new JsonArray(new JsonObject { ["path"] = workspace.Path, ["name"] = workspace.Name }),
            ["configuration"] = Configuration(),
            ["themeKind"] = ThemeKind,
            ["webviews"] = JsonX.List(Views.WaitingIds),
            ["tabs"] = Views.OpenTabs,
            ["extensions"] = JsonX.List(extensions.Select(ext => (JsonNode?)new JsonObject { ["path"] = ext.Path })),
            ["env"] = new JsonObject
            {
                ["globalStorage"] = Path.Combine(storage, "global"),
                ["workspaceStorage"] = Path.Combine(storage, "workspaces", workspace.Id),
                ["logs"] = Path.Combine(AppPaths.SupportDirectory, "extension-logs"),
                ["machineId"] = machine,
                ["appRoot"] = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
            },
        };
        started.Request("initialize", parameters, (_, failure) =>
        {
            // Stopped, or started again, before it had answered.
            if (!Heeded()) return;
            if (failure is not null)
            {
                Problem = $"The extension host did not start: {failure.Message}";
                Intelligence.Log("Extensions", Problem + "\n");
                Stop();
                return;
            }
            Intelligence.Extensions = this;
            Intelligence.ResyncAll();
            IsReady = true;
            Perf.SayOnce("the extensions were ready");
            Views.HostReady();
            if (workspace.ActiveEditor is { } editor) ActiveEditorChanged(editor);
        });
    }

    public void Stop()
    {
        // A start that is still on its way is called off.
        launches++;
        starting = false;
        if (!IsRunning) return;
        IsRunning = false;
        IsReady = false;
        if (ReferenceEquals(Intelligence.Extensions, this)) Intelligence.Extensions = null;
        var transport = peer?.Transport;
        // The host ends by itself once its extensions have finished. It is not stopped
        // when this request fails, because cleaning up below fails every request.
        peer?.Request("shutdown", null, (_, _) => { });
        // Longer than host.js gives its extensions to finish.
        Ui.After(3.5, () => transport?.Stop());
        CleanUp();
    }

    public void Restart()
    {
        Stop();
        Ui.After(0.4, () => Start());
    }

    private void Exited(int? code)
    {
        Intelligence.Log("Extensions", $"The extension host exited{(code is { } value ? $" with code {value}" : "")}.\n");
        IsRunning = false;
        IsReady = false;
        Problem = "The extensions stopped unexpectedly. The Output pane may say why.";
        if (ReferenceEquals(Intelligence.Extensions, this)) Intelligence.Extensions = null;
        CleanUp();
    }

    private void CleanUp()
    {
        peer?.FailAll("The extension host stopped");
        features = [];
        open.Clear();
        StatusItems.Clear();
        Views.HostStopped();
        DebugTypes = [];
        lastActive = "";
        foreach (var owner in Intelligence.DiagnosticOwners.Where(owner => owner.StartsWith("ext:", StringComparison.Ordinal))) Intelligence.ClearDiagnostics(owner);
        workspace.Window?.WorkspaceUpdated(workspace);
    }

    /// <summary>Everything extensions can read with <c>workspace.getConfiguration</c>.</summary>
    private JsonObject Configuration()
    {
        var s = AppState.Shared.Settings;
        var editor = new JsonObject
        {
            ["editor"] = new JsonObject { ["tabSize"] = s.TabWidth, ["insertSpaces"] = s.InsertSpaces, ["formatOnSave"] = s.FormatOnSave, ["detectIndentation"] = false,
                ["fontFamily"] = s.FontName.Length == 0 ? ThemeManager.DefaultCodeFont : s.FontName, ["fontSize"] = s.FontSize, ["fontWeight"] = "normal" },
            ["files"] = new JsonObject { ["eol"] = "\n", ["encoding"] = "utf8", ["autoSave"] = "off" },
            ["chat"] = new JsonObject { ["fontSize"] = 13, ["fontFamily"] = "default" },
        };
        return ExtensionSettings.Merge(editor, ExtensionSettings.Shared.All(workspace.Path));
    }

    public void ConfigurationChanged()
    {
        if (IsRunning) peer?.Notify("configuration.change", new JsonObject { ["configuration"] = Configuration() });
    }

    public void FilesChanged(IReadOnlyList<string> paths)
    {
        if (!IsRunning || paths.Count == 0) return;
        peer?.Notify("fs.change", new JsonObject { ["paths"] = JsonX.List(paths.Take(500)) });
    }

    /// <summary>Tells extensions which editor has the keyboard and where its selection is.</summary>
    public void ActiveEditorChanged(EditorPane? editor)
    {
        if (!IsRunning) return;
        activeDebounce.Call(() =>
        {
            if (!IsRunning) return;
            var parameters = new JsonObject();
            var signature = "";
            if (editor is { IsTextDocument: true })
            {
                var (start, length) = editor.Selection;
                var anchor = editor.PositionAt(start);
                var active = editor.PositionAt(start + length);
                var s = AppState.Shared.Settings;
                parameters = new JsonObject
                {
                    ["uri"] = editor.Uri,
                    ["selections"] = new JsonArray(new JsonObject
                    {
                        ["anchor"] = Lsp.Position(anchor.Line, anchor.Character),
                        ["active"] = Lsp.Position(active.Line, active.Character),
                    }),
                    ["options"] = new JsonObject { ["tabSize"] = s.TabWidth, ["insertSpaces"] = s.InsertSpaces },
                };
                signature = $"{editor.Uri}#{start}-{length}";
            }
            if (signature == lastActive) return;
            lastActive = signature;
            peer?.Notify("editor.active", parameters);
        });
    }

    /// <summary>Word to the host from the panes its extensions fill.</summary>
    public void NotifyHost(string method, JsonObject parameters)
    {
        if (IsRunning) peer?.Notify(method, parameters);
    }

    public void Ask(string method, JsonObject parameters, Action<JsonNode?, RpcFailure?> completion)
    {
        if (!IsRunning || peer is null)
        {
            completion(null, new RpcFailure(-1, "The extensions are not running"));
            return;
        }
        peer.Request(method, parameters, completion);
    }

    /// <summary>The number VS Code gives a kind of theme: 1 is light and 2 is dark.</summary>
    private static int ThemeKind => T.C.IsDark ? 2 : 1;

    public void ThemeChanged() => NotifyHost("theme.changed", new JsonObject { ["kind"] = ThemeKind });

    /// <summary>Runs an extension's command. One chosen from an editor's menu is given the document on show.</summary>
    public void Run(string id, JsonArray? arguments = null, bool fromMenu = false)
    {
        var parameters = new JsonObject { ["command"] = id, ["arguments"] = arguments?.DeepClone() ?? new JsonArray(), ["fromMenu"] = fromMenu };
        peer?.Request("command.execute", parameters, (_, failure) =>
        {
            if (failure is not null) Intelligence.Note($"{id} failed: {failure.Message}");
        });
    }

    // ----- Debugging -----

    /// <summary>Lets extensions complete or veto a launch configuration. Null means "do not launch".</summary>
    public void ResolveDebug(string type, JsonObject configuration, Action<JsonObject?> completion)
    {
        if (!IsRunning || peer is null)
        {
            completion(configuration);
            return;
        }
        peer.Request("debug.resolve", new JsonObject { ["type"] = type, ["configuration"] = configuration.DeepClone() }, (value, failure) =>
            completion(failure is not null ? configuration : value?.DeepClone() as JsonObject));
    }

    /// <summary>Asks the extension for a debug type how its adapter is started.</summary>
    public void DebugAdapter(JsonObject session, JsonObject? executable, Action<JsonObject?, RpcFailure?> completion)
    {
        if (!IsRunning || peer is null)
        {
            completion(null, null);
            return;
        }
        var parameters = new JsonObject { ["session"] = session.DeepClone() };
        if (executable is not null) parameters["executable"] = executable.DeepClone();
        peer.Request("debug.adapter", parameters, (value, failure) => completion(value?.DeepClone() as JsonObject, failure));
    }

    public void DebugEvent(string name, JsonObject session, JsonObject? body = null)
    {
        if (!IsRunning) return;
        var parameters = new JsonObject { ["event"] = name, ["session"] = session.DeepClone() };
        if (body is not null) parameters["body"] = body.DeepClone();
        peer?.Notify("debug.event", parameters);
    }

    // ----- From the host -----

    private void Notified(string method, JsonObject p)
    {
        if (Views.Notified(method, p)) return;
        switch (method)
        {
            case "providers.changed":
                var next = new Dictionary<string, List<(HashSet<string>, HashSet<string>)>>();
                foreach (var (feature, entries) in p.Obj("features") ?? [])
                {
                    next[feature] = [.. (entries as JsonArray).Objects().Select(entry =>
                        (entry.Arr("languages").Strings().ToHashSet(), entry.Arr("triggers").Strings().ToHashSet()))];
                }
                features = next;
                workspace.Window?.WorkspaceUpdated(workspace);
                break;
            case "diagnostics.set":
                if (p.Str("uri") is { } uri)
                {
                    Intelligence.SetDiagnostics($"ext:{p.Str("owner") ?? "extension"}", uri, [.. p.Arr("diagnostics").Objects()]);
                }
                break;
            case "output.append":
                Intelligence.Log(p.Str("channel") ?? "Extensions", p.Str("text") ?? "");
                break;
            case "output.clear":
                Intelligence.Output.Clear(p.Str("channel") ?? "");
                break;
            case "output.show":
                workspace.ShowTool(PaneKind.Output, focus: false);
                (workspace.PaneFor(PaneRef.Tool(PaneKind.Output)) as OutputPane)?.Select(p.Str("channel") ?? "");
                break;
            case "statusBar.update":
                if (p.Str("id") is not { } id) return;
                if (p.Flag("visible") ?? false)
                {
                    StatusItems[id] = new StatusItem(Plain(p.Str("text") ?? ""), p.Str("tooltip") ?? "", p.Obj("command")?.DeepClone() as JsonObject, p.Int("priority") ?? 0);
                }
                else
                {
                    StatusItems.Remove(id);
                }
                workspace.Window?.WorkspaceUpdated(workspace);
                break;
            case "window.note":
                if (p.Str("message") is { } note) Intelligence.Note(Plain(note));
                break;
            case "progress":
                var progressId = $"ext:{p.Str("id") ?? ""}";
                if (p.Flag("done") ?? false)
                {
                    Intelligence.SetProgress(progressId, null);
                }
                else
                {
                    Intelligence.SetProgress(progressId, string.Join(": ", new[] { p.Str("title"), p.Str("message") }.Where(part => !string.IsNullOrEmpty(part))));
                }
                break;
            case "extension.failed":
                Intelligence.Note($"{p.Str("id") ?? "An extension"} could not start: {p.Str("message") ?? ""}");
                break;
            case "editor.reveal":
                if (Lsp.Path(p.Str("uri")) is { } revealed) Intelligence.Reveal(revealed, p.Obj("range"));
                break;
            case "debug.types":
                DebugTypes = [.. p.Arr("types").Strings()];
                break;
            case "terminal.create":
                if (p.Int("id") is not { } created || (p.Flag("hidden") ?? false)) return;
                var environment = new Dictionary<string, string>();
                foreach (var (key, value) in p.Obj("env") ?? [])
                {
                    if (value.AsStr() is { } text) environment[key] = text;
                }
                terminals[created] = workspace.NewExtensionTerminal(p.Str("name") ?? "Terminal", p.Str("cwd"), p.Str("shellPath"),
                    [.. p.Arr("shellArgs").Strings()], environment);
                break;
            case "terminal.sendText":
                if (p.Int("id") is { } sent && terminals.TryGetValue(sent, out var target) && workspace.PaneFor(target) is TerminalPane pane)
                {
                    pane.TypeWhenReady((p.Str("text") ?? "") + ((p.Flag("newline") ?? true) ? "\r" : ""));
                }
                break;
            case "terminal.show":
                if (p.Int("id") is { } shown && terminals.TryGetValue(shown, out var visible)) workspace.Show(visible, focus: false);
                break;
            case "terminal.dispose":
                if (p.Int("id") is { } disposed && terminals.Remove(disposed, out var gone)) workspace.RequestClose([gone]);
                break;
        }
    }

    [GeneratedRegex(@"\$\([a-z0-9~\-]+\)\s?")]
    private static partial Regex IconMarks();

    /// <summary>Status text without VS Code's "$(icon)" marks, which have no glyphs here.</summary>
    private static string Plain(string text) => IconMarks().Replace(text, "").Trim();

    private void Requested(string method, JsonObject p, Action<JsonNode?, RpcFailure?> reply)
    {
        if (Views.Requested(method, p, reply)) return;
        var window = workspace.Dock.Window;
        switch (method)
        {
            case "window.message":
                var items = p.Arr("items").Strings().ToList();
                var chosen = Dialog.Options(Plain(p.Str("message") ?? ""), p.Str("detail") ?? "", items, window);
                reply(chosen >= 0 ? JsonValue.Create(chosen) : null, null);
                break;
            case "window.quickPick":
                var answered = false;
                var picks = p.Arr("items").Objects().Select((entry, index) =>
                    new PaletteItem(Plain(entry.Str("label") ?? ""),
                        string.Join(" — ", new[] { entry.Str("description"), entry.Str("detail") }.Where(part => !string.IsNullOrEmpty(part))), null, () =>
                        {
                            answered = true;
                            reply(JsonValue.Create(index), null);
                        })).ToList();
                if (workspace.Window is not { } controller)
                {
                    reply(null, null);
                    return;
                }
                controller.Pick(p.Str("placeholder") ?? "Choose", picks, () =>
                {
                    if (!answered) reply(null, null);
                });
                break;
            case "window.inputBox":
                var typed = Dialog.Prompt(p.Str("prompt") ?? "Enter a value", value: p.Str("value") ?? "", placeholder: p.Str("placeholder") ?? "");
                reply(typed is null ? null : JsonValue.Create(typed), null);
                break;
            case "window.openDialog":
                reply(OpenDialog(p, window), null);
                break;
            case "window.saveDialog":
                var save = new Microsoft.Win32.SaveFileDialog { Title = p.Str("title") ?? "" };
                if (p.Str("start") is { Length: > 0 } saveStart)
                {
                    save.InitialDirectory = Paths.Parent(Paths.Canonical(saveStart));
                    save.FileName = Paths.Name(saveStart);
                }
                reply((window is null ? save.ShowDialog() : save.ShowDialog(window)) == true ? JsonValue.Create(save.FileName) : null, null);
                break;
            case "window.showDocument":
                if (Lsp.Path(p.Str("uri")) is not { } shownPath || !File.Exists(shownPath))
                {
                    reply(JsonValue.Create(false), null);
                    return;
                }
                var range = Lsp.Range(p.Get("selection"));
                workspace.OpenFile(shownPath, range is { } r ? r.Start.Line + 1 : null, range?.Start.Character, focus: !(p.Flag("preserveFocus") ?? false));
                reply(JsonValue.Create(true), null);
                break;
            case "workspace.openDocument":
                if (Lsp.Path(p.Str("uri")) is not { } docPath)
                {
                    reply(null, null);
                    return;
                }
                if (workspace.ExistingPane(PaneRef.Editor(docPath)) is EditorPane { IsTextDocument: true } openEditor)
                {
                    reply(new JsonObject { ["text"] = openEditor.Text, ["languageId"] = openEditor.LanguageId, ["version"] = openEditor.DocumentVersion }, null);
                    return;
                }
                // Read off the window's thread: an extension may ask for the files
                // of a workspace one after another, and each read waits on the disk
                // and on whatever checks a file as it is opened.
                var docLanguage = LanguageId.ForPath(docPath);
                Core.Background(() =>
                {
                    JsonObject? read = null;
                    try { read = new JsonObject { ["text"] = File.ReadAllText(docPath), ["languageId"] = docLanguage, ["version"] = 1 }; }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
                    Ui.Post(() => reply(read, null));
                });
                break;
            case "workspace.applyEdit":
                reply(JsonValue.Create(p.Obj("edit") is { } edit && Intelligence.Apply(edit)), null);
                break;
            case "workspace.files":
                Core.Async<List<FileHit>>("files.query", new { root = workspace.Path, query = "", limit = 200_000 }, (hits, _) =>
                    reply(JsonX.List((hits ?? []).Select(hit => hit.Path)), null));
                break;
            case "workspace.save":
                if (Lsp.Path(p.Str("uri")) is { } savePath && workspace.ExistingPane(PaneRef.Editor(savePath)) is EditorPane toSave)
                {
                    toSave.Save();
                    reply(JsonValue.Create(!toSave.IsDirty), null);
                }
                else
                {
                    reply(JsonValue.Create(false), null);
                }
                break;
            case "workspace.saveAll":
                workspace.SaveAll();
                reply(JsonValue.Create(true), null);
                break;
            case "env.openExternal":
                // Only an address is handed to Windows to open: never a path, which could be a program.
                if (p.Str("uri") is { } address && Uri.TryCreate(address, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https" or "mailto")
                {
                    Shell32.Open(parsed.AbsoluteUri);
                    reply(JsonValue.Create(true), null);
                }
                else
                {
                    reply(JsonValue.Create(false), null);
                }
                break;
            case "clipboard.read":
                string held;
                try { held = Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
                catch (System.Runtime.InteropServices.COMException) { held = ""; }
                reply(JsonValue.Create(held), null);
                break;
            case "clipboard.write":
                Shell32.Copy(p.Str("text") ?? "");
                reply(JsonValue.Create(true), null);
                break;
            case "configuration.update":
                if (p.Str("key") is { } key)
                {
                    ExtensionSettings.Shared.Set(key, p["value"]);
                    ConfigurationChanged();
                }
                reply(JsonValue.Create(true), null);
                break;
            case "command.builtin":
                reply(RunBuiltin(p.Str("id") ?? "") ? JsonValue.Create(true) : null, null);
                break;
            case "debug.start":
                workspace.Debugger.Start(p.Str("name"), p.Obj("configuration")?.DeepClone() as JsonObject, started => reply(JsonValue.Create(started), null));
                break;
            case "debug.stop":
                workspace.Debugger.Stop();
                reply(JsonValue.Create(true), null);
                break;
            case "debug.customRequest":
                workspace.Debugger.CustomRequest(p.Str("command") ?? "", p["arguments"], answer => reply(answer, null));
                break;
            default:
                reply(null, new RpcFailure(-32601, $"{method} is not supported"));
                break;
        }
    }

    private static JsonNode? OpenDialog(JsonObject p, Window? window)
    {
        var folders = p.Flag("folders") ?? false;
        var many = p.Flag("many") ?? false;
        var start = p.Str("start") is { Length: > 0 } given ? Paths.Canonical(given) : null;
        if (folders && !(p.Flag("files") ?? false))
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = p.Str("title") ?? "", Multiselect = many };
            if (start is not null) dialog.InitialDirectory = start;
            return (window is null ? dialog.ShowDialog() : dialog.ShowDialog(window)) == true ? JsonX.List(dialog.FolderNames) : null;
        }
        var open = new Microsoft.Win32.OpenFileDialog { Title = p.Str("title") ?? "", Multiselect = many };
        if (start is not null) open.InitialDirectory = Paths.IsDirectory(start) ? start : Paths.Parent(start);
        return (window is null ? open.ShowDialog() : open.ShowDialog(window)) == true ? JsonX.List(open.FileNames) : null;
    }

    /// <summary>The handful of VS Code's own commands that extensions commonly run.</summary>
    private bool RunBuiltin(string id)
    {
        var editor = workspace.ActiveEditor;
        switch (id)
        {
            case "workbench.action.files.save": editor?.Save(); break;
            case "workbench.action.files.saveAll": workspace.SaveAll(); break;
            case "editor.action.formatDocument": editor?.Assist.Format(); break;
            case "editor.action.triggerSuggest": editor?.Assist.RequestCompletion(null); break;
            case "editor.action.rename": editor?.Assist.Rename(); break;
            case "editor.action.quickFix" or "editor.action.codeAction": editor?.Assist.ShowCodeActions(); break;
            case "editor.action.showReferences" or "editor.action.goToReferences": editor?.Assist.FindReferences(); break;
            case "workbench.action.reloadWindow" or "workbench.action.restartExtensionHost": Restart(); break;
            case "workbench.action.openSettings" or "workbench.action.openSettingsJson": workspace.Window?.ShowPane(PaneKind.Settings); break;
            case "workbench.action.terminal.new" or "workbench.action.terminal.focus": workspace.ShowTerminal(); break;
            case "workbench.actions.view.problems" or "workbench.panel.markers.view.focus": workspace.ShowTool(PaneKind.Problems); break;
            case "workbench.action.output.toggleOutput": workspace.ShowTool(PaneKind.Output); break;
            case "workbench.view.debug" or "workbench.debug.action.focusRepl": workspace.ShowTool(PaneKind.Debug); break;
            case "workbench.view.extensions": workspace.ShowTool(PaneKind.Extensions); break;
            case "workbench.action.moveEditorToNewWindow":
                if (Views.ActiveDocument is { } moved) workspace.MoveToNewWindow(moved);
                break;
            case "workbench.action.closeActiveEditor":
                if (Views.ActiveDocument is { } closed) workspace.RequestClose([closed]);
                break;
            default:
                Intelligence.Log("Extensions", $"An extension ran the VS Code command “{id}”, which Utopia does not have.\n");
                return false;
        }
        return true;
    }

    // ----- ICodeProvider -----

    public bool Offers(Feature feature, string languageId)
    {
        if (!IsRunning || !features.TryGetValue(feature.RawValue(), out var entries)) return false;
        if (feature == Feature.WorkspaceSymbol) return entries.Count > 0;
        return entries.Any(entry => entry.Languages.Contains("*") || entry.Languages.Contains(languageId));
    }

    private HashSet<string> Triggers(Feature feature, string languageId) =>
        features.TryGetValue(feature.RawValue(), out var entries)
            ? [.. entries.Where(entry => entry.Languages.Contains("*") || entry.Languages.Contains(languageId)).SelectMany(entry => entry.Triggers)]
            : [];

    public HashSet<string> CompletionTriggers(string languageId) => Triggers(Feature.Completion, languageId);

    public HashSet<string> SignatureTriggers(string languageId) => Triggers(Feature.SignatureHelp, languageId);

    public void Sync(string uri, string languageId, int version, string text)
    {
        if (!IsRunning) return;
        if (open.TryGetValue(uri, out var known))
        {
            if (known == version) return;
            open[uri] = version;
            peer?.Notify("document.change", new JsonObject { ["uri"] = uri, ["version"] = version, ["text"] = text });
        }
        else
        {
            open[uri] = version;
            peer?.Notify("document.open", new JsonObject { ["uri"] = uri, ["languageId"] = languageId, ["version"] = version, ["text"] = text });
        }
    }

    public void Saved(string uri, string text)
    {
        if (IsRunning && open.ContainsKey(uri)) peer?.Notify("document.save", new JsonObject { ["uri"] = uri });
    }

    public void Close(string uri)
    {
        if (IsRunning && open.Remove(uri)) peer?.Notify("document.close", new JsonObject { ["uri"] = uri });
    }

    public void Ask(Feature feature, JsonObject parameters, Action<JsonNode?> completion)
    {
        if (!IsRunning || peer is null)
        {
            completion(null);
            return;
        }
        peer.Request("provide", new JsonObject { ["feature"] = feature.RawValue(), ["params"] = parameters.DeepClone() }, (value, _) => completion(value));
    }

    public void ResolveCompletion(JsonObject item, Action<JsonObject> completion)
    {
        if (!IsRunning || peer is null)
        {
            completion(item);
            return;
        }
        peer.Request("resolveCompletion", new JsonObject { ["item"] = item.DeepClone() }, (value, _) => completion(value as JsonObject ?? item));
    }

    public void ResolveCodeAction(JsonObject action, Action<JsonObject> completion)
    {
        if (!IsRunning || peer is null)
        {
            completion(action);
            return;
        }
        peer.Request("resolveCodeAction", new JsonObject { ["action"] = action.DeepClone() }, (value, _) => completion(value as JsonObject ?? action));
    }

    public void Execute(JsonObject command)
    {
        if (!IsRunning) return;
        peer?.Request("command.execute", command.DeepClone(), (_, failure) =>
        {
            if (failure is not null) Intelligence.Note($"The command failed: {failure.Message}");
        });
    }
}
