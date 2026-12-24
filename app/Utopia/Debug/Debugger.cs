using ICSharpCode.AvalonEdit;

namespace Utopia;

internal enum DebugState { Idle, Starting, Running, Paused }

internal sealed record DebugFrame(int Id, string Name, string? Path, int Line);

internal sealed class DebugVariable(string name, string value, string type, int reference)
{
    public string Name { get; } = name;
    public string Value { get; } = value;
    public string Type { get; } = type;
    public int Reference { get; } = reference;
    public List<DebugVariable>? Children;
}

/// <summary>
/// Debugging for one workspace, through the Debug Adapter Protocol: the same
/// protocol VS Code speaks to its debuggers. <c>lldb-dap</c>, which comes
/// with LLVM, is used for Rust, C and C++ when it is installed; debuggers
/// from extensions are started the way the extension says.
/// </summary>
internal sealed class Debugger
{
    public const string Console = "Debug Console";

    private readonly WorkspaceController workspace;
    public DebugState State { get; private set; } = DebugState.Idle;
    public JsonObject Configuration { get; private set; } = [];
    public List<DebugFrame> Frames { get; private set; } = [];
    public int SelectedFrame { get; private set; }
    public List<DebugVariable> Scopes { get; private set; } = [];
    public string StopReason { get; private set; } = "";

    private Transport? transport;
    private int sequence = 1;
    private readonly Dictionary<int, Action<bool, JsonObject, string>> pending = [];
    private JsonObject capabilities = [];
    private int? thread;
    private string sessionId = "";
    private EditorPane? markedEditor;
    private JsonObject? lastConfiguration;

    /// <summary>Raised whenever the debugger's state changes.</summary>
    public event Action? Changed;

    public Debugger(WorkspaceController workspace)
    {
        this.workspace = workspace;
        workspace.OnShutdown(Stop);
        workspace.OnBreakpointsChange(file =>
        {
            if (State is DebugState.Running or DebugState.Paused) SendBreakpoints(file);
        });
    }

    public bool IsActive => State != DebugState.Idle;
    public string Name => Configuration.Str("name") ?? "";

    private void DidChange()
    {
        Changed?.Invoke();
        workspace.Window?.WorkspaceUpdated(workspace);
    }

    private void Print(string text) => workspace.Intelligence.Output.Append(Console, text);

    // ----- Configurations -----

    /// <summary>
    /// What can be launched: the workspace's <c>.vscode/launch.json</c>, then
    /// the programs found in the usual build folders.
    /// </summary>
    public List<JsonObject> Configurations()
    {
        var found = new List<JsonObject>();
        try
        {
            var file = Path.Combine(workspace.Path, ".vscode", "launch.json");
            if (File.Exists(file) && Core.CallNode("jsonc.parse", new { text = File.ReadAllText(file) }) is JsonObject parsed)
            {
                found.AddRange(parsed.Arr("configurations").Objects().Where(entry => entry.Str("name") is not null).Select(entry => (JsonObject)entry.DeepClone()));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CoreFailure or JsonException) { }
        // Programs built by Cargo and by the Swift package manager.
        foreach (var folder in new[] { "target/debug", ".build/debug" })
        {
            var directory = Paths.Join(workspace.Path, folder);
            string[] entries;
            try { entries = Directory.Exists(directory) ? Directory.GetFiles(directory, "*.exe") : []; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            foreach (var path in entries.Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (name.StartsWith('.')) continue;
                found.Add(new JsonObject
                {
                    ["type"] = "lldb-dap", ["request"] = "launch", ["name"] = $"{name} ({folder})", ["program"] = path, ["cwd"] = workspace.Path,
                });
            }
        }
        return found;
    }

    /// <summary>Replaces VS Code's ${…} variables in a launch configuration.</summary>
    private JsonNode? Substitute(JsonNode? value)
    {
        switch (value)
        {
            case JsonValue leaf when leaf.AsStr() is { } text:
                var editorPath = workspace.ActiveEditor?.FilePath ?? "";
                var extension = Paths.Extension(editorPath);
                (string Name, string Replacement)[] pairs =
                [
                    ("${workspaceFolder}", workspace.Path), ("${workspaceRoot}", workspace.Path),
                    ("${workspaceFolderBasename}", Paths.Name(workspace.Path)),
                    ("${file}", editorPath), ("${fileBasename}", Paths.Name(editorPath)),
                    ("${fileDirname}", Paths.Parent(editorPath)),
                    ("${fileBasenameNoExtension}", Path.GetFileNameWithoutExtension(editorPath)),
                    ("${fileExtname}", extension.Length == 0 ? "" : "." + extension),
                    ("${relativeFile}", Paths.Relative(editorPath, workspace.Path)), ("${cwd}", workspace.Path), ("${pathSeparator}", "\\"),
                    ("${userHome}", AppPaths.Home),
                ];
                foreach (var (name, replacement) in pairs) text = text.Replace(name, replacement);
                while (text.IndexOf("${env:", StringComparison.Ordinal) is var open and >= 0 && text.IndexOf('}', open) is var close and > 0)
                {
                    var name = text[(open + 6)..close];
                    text = text[..open] + Shell.Environment.GetValueOrDefault(name, "") + text[(close + 1)..];
                }
                return JsonValue.Create(text);
            case JsonArray list:
                return JsonX.List(list.Select(Substitute));
            case JsonObject o:
                var result = new JsonObject();
                foreach (var (key, member) in o) result[key] = Substitute(member);
                return result;
            default:
                return value.Copy();
        }
    }

    // ----- Starting and stopping -----

    /// <summary>
    /// Starts debugging: a configuration given outright, one found by name,
    /// the one used last, or the first there is.
    /// </summary>
    public void Start(string? named = null, JsonObject? given = null, Action<bool>? completion = null)
    {
        if (State != DebugState.Idle)
        {
            completion?.Invoke(false);
            return;
        }
        var all = Configurations();
        var chosen = given ?? all.FirstOrDefault(entry => entry.Str("name") == named) ?? (named is null ? lastConfiguration ?? all.FirstOrDefault() : null);
        if (chosen is null)
        {
            workspace.Intelligence.Note(all.Count == 0
                ? "There is nothing to debug yet: build the program, or add a .vscode/launch.json."
                : $"No debug configuration is called “{named ?? ""}”.");
            completion?.Invoke(false);
            return;
        }
        if (Substitute(chosen) is not JsonObject config || config.Str("type") is not { } type)
        {
            completion?.Invoke(false);
            return;
        }
        config["request"] ??= "launch";
        config["name"] ??= type;
        lastConfiguration = (JsonObject)chosen.DeepClone();
        State = DebugState.Starting;
        Configuration = config;
        sessionId = Guid.NewGuid().ToString().ToUpperInvariant();
        workspace.Intelligence.Output.Clear(Console);
        workspace.ShowTool(PaneKind.Debug, focus: false);
        DidChange();
        workspace.SaveAll();

        // Extensions may complete the configuration, or refuse it.
        workspace.ExtensionHost.ResolveDebug(type, config, resolved =>
        {
            if (State != DebugState.Starting) return;
            if (resolved is null)
            {
                Print("The debugger's extension declined to start this configuration.\n");
                Finish();
                completion?.Invoke(false);
                return;
            }
            Configuration = resolved;
            FindAdapter(type, (found, failure) =>
            {
                if (State != DebugState.Starting) return;
                if (found is null)
                {
                    var message = failure ?? "The debugger could not be started.";
                    Print(message + "\n");
                    workspace.Intelligence.Note(message);
                    Finish();
                    completion?.Invoke(false);
                    return;
                }
                Attach(found);
                Initialize(type);
                completion?.Invoke(true);
            });
        });
    }

    private JsonObject SessionInfo => new()
    {
        ["id"] = sessionId, ["type"] = Configuration.Str("type") ?? "", ["name"] = Name, ["configuration"] = Configuration.DeepClone(),
    };

    private static readonly HashSet<string> NativeTypes = ["lldb-dap", "lldb", "cppdbg", "cppvsdbg", "swift", "swift-lldb", "codelldb"];

    /// <summary>Works out how the debug adapter for a type is started, and starts it.</summary>
    private void FindAdapter(string type, Action<Transport?, string?> completion)
    {
        JsonObject? executable = null;
        InstalledCode? owner = null;
        var declared = ExtensionCatalog.Debuggers().Where(entry => entry.Type == type).Select(entry => ((string, string, InstalledCode Extension, JsonObject Info)?)entry).FirstOrDefault();
        if (declared is { } known)
        {
            owner = known.Extension;
            var info = (JsonObject)known.Info.DeepClone();
            // What the extension says for Windows is laid over what it says for every system.
            if (info.Obj("windows") is { } windows)
            {
                foreach (var (key, value) in windows.ToList()) info[key] = value.Copy();
            }
            if (info.Str("program") is { } program)
            {
                var full = Path.IsPathRooted(program) ? program : Paths.Join(known.Extension.Path, program);
                var args = info.Arr("args").Strings().ToList();
                if (info.Str("runtime") is { } runtime)
                {
                    var runner = runtime == "node" ? ExtensionCatalog.Node ?? "node" : runtime;
                    executable = new JsonObject { ["command"] = runner, ["args"] = JsonX.List(info.Arr("runtimeArgs").Strings().Append(full).Concat(args)) };
                }
                else if (full.EndsWith(".js", StringComparison.OrdinalIgnoreCase))
                {
                    executable = new JsonObject { ["command"] = ExtensionCatalog.Node ?? "node", ["args"] = JsonX.List(args.Prepend(full)) };
                }
                else
                {
                    executable = new JsonObject { ["command"] = full, ["args"] = JsonX.List(args) };
                }
            }
        }

        void Launch(JsonObject descriptor)
        {
            try
            {
                if (descriptor.Str("kind") == "server")
                {
                    completion(Transport.Connect(descriptor.Str("host") ?? "127.0.0.1", descriptor.Int("port") ?? 0), null);
                    return;
                }
                if (descriptor.Str("command") is not { } command)
                {
                    completion(null, $"The debugger for “{type}” did not say how to start it.");
                    return;
                }
                var options = descriptor.Obj("options");
                var program = Shell.Which(command) ?? command;
                Print($"Starting {Paths.Name(program)}\n");
                var environment = new Dictionary<string, string>();
                foreach (var (key, value) in options.Obj("env") ?? [])
                {
                    if (value.AsStr() is { } text) environment[key] = text;
                }
                completion(Transport.Start(program, descriptor.Arr("args").Strings(), options.Str("cwd") ?? workspace.Path, environment), null);
            }
            catch (CoreFailure error)
            {
                completion(null, $"The debugger could not be started: {error.Message}");
            }
        }

        void BuiltIn()
        {
            // lldb-dap takes the same launch fields as the debuggers it stands in for.
            if (owner is null && NativeTypes.Contains(type) && Shell.Which("lldb-dap") is { } lldb)
            {
                Launch(new JsonObject { ["kind"] = "executable", ["command"] = lldb, ["args"] = new JsonArray() });
            }
            else if (owner is null && type is "python" or "debugpy"
                     && ((Configuration.Str("python") is { } named ? Shell.Which(named) : null) ?? Shell.Which("python") ?? Shell.Which("python3") ?? Shell.Which("py")) is { } python)
            {
                // debugpy's adapter runs under the interpreter the configuration names.
                Launch(new JsonObject { ["kind"] = "executable", ["command"] = python, ["args"] = new JsonArray("-m", "debugpy.adapter") });
            }
            else if (executable is not null)
            {
                Launch(executable);
            }
            else
            {
                completion(null, NativeTypes.Contains(type)
                    ? "lldb-dap was not found. It comes with LLVM (for example “winget install LLVM.LLVM”)."
                    : $"No debugger for “{type}” is installed. Install an extension that provides one.");
            }
        }

        if (owner is null)
        {
            BuiltIn();
            return;
        }
        // The extension may start the adapter its own way (a socket, a different program).
        workspace.ExtensionHost.DebugAdapter(SessionInfo, executable, (descriptor, failure) =>
        {
            if (failure is not null) completion(null, failure.Message);
            else if (descriptor is not null) Launch(descriptor);
            else BuiltIn();
        });
    }

    private void Attach(Transport started)
    {
        transport = started;
        started.OnMessage = Received;
        started.OnStderr = Print;
        started.OnExit = _ =>
        {
            if (!ReferenceEquals(transport, started)) return;
            Print("The debugger has ended.\n");
            Finish();
        };
    }

    private void Initialize(string type)
    {
        var arguments = new JsonObject
        {
            ["clientID"] = "utopia", ["clientName"] = "Utopia", ["adapterID"] = type, ["pathFormat"] = "path", ["locale"] = "en",
            ["linesStartAt1"] = true, ["columnsStartAt1"] = true, ["supportsVariableType"] = true, ["supportsRunInTerminalRequest"] = true,
        };
        Request("initialize", arguments, (ok, body, message) =>
        {
            if (!ok)
            {
                Print($"The debugger refused to start: {message}\n");
                Stop();
                return;
            }
            capabilities = (JsonObject)body.DeepClone();
            var config = (JsonObject)Configuration.DeepClone();
            // lldb-dap wants the environment as a list of NAME=value.
            if (config.Obj("env") is { } env && Shell.Which("lldb-dap") is not null && type is "lldb-dap" or "lldb" or "swift" or "cppdbg")
            {
                config["env"] = JsonX.List(env.Select(pair => $"{pair.Key}={pair.Value.Text()}"));
            }
            var kind = config.Str("request") == "attach" ? "attach" : "launch";
            Request(kind, config, (started, _, why) =>
            {
                if (started) return;
                Print($"The program could not be started: {why}\n");
                workspace.Intelligence.Note($"Debugging did not start: {why}");
                Stop();
            });
        });
    }

    /// <summary>Ends the session, and the program with it.</summary>
    public void Stop()
    {
        if (State == DebugState.Idle) return;
        if (transport is not { } current)
        {
            Finish();
            return;
        }
        Request("disconnect", new JsonObject { ["terminateDebuggee"] = true }, (_, _, _) => { });
        Ui.After(1.2, () =>
        {
            current.Stop();
            if (ReferenceEquals(transport, current)) Finish();
        });
    }

    public void Restart()
    {
        var again = lastConfiguration;
        Stop();
        Ui.After(1.6, () => Start(given: again));
    }

    private void Finish()
    {
        if (State == DebugState.Idle && transport is null) return;
        var wasRunning = State != DebugState.Starting;
        transport?.Stop();
        transport = null;
        pending.Clear();
        State = DebugState.Idle;
        Frames = [];
        Scopes = [];
        thread = null;
        StopReason = "";
        if (markedEditor is not null) markedEditor.DebugLine = null;
        markedEditor = null;
        if (wasRunning) workspace.ExtensionHost.DebugEvent("terminated", SessionInfo);
        DidChange();
    }

    // ----- The protocol -----

    private void Request(string command, JsonNode? arguments, Action<bool, JsonObject, string> completion)
    {
        if (transport is null)
        {
            completion(false, [], "No debugger is running");
            return;
        }
        var number = sequence++;
        pending[number] = completion;
        var message = new JsonObject { ["seq"] = number, ["type"] = "request", ["command"] = command };
        if (arguments is not null) message["arguments"] = arguments.Parent is null ? arguments : arguments.DeepClone();
        transport.Send(message);
    }

    private void Received(JsonObject message)
    {
        switch (message.Str("type"))
        {
            case "response":
                if (message.Int("request_seq") is not { } number || !pending.Remove(number, out var handler)) return;
                var body = message.Obj("body") ?? [];
                var text = message.Str("message") ?? body.Obj("error").Str("format") ?? "";
                handler(message.Flag("success") ?? false, body, text);
                break;
            case "event":
                Event(message.Str("event") ?? "", message.Obj("body") ?? []);
                break;
            case "request":
                Reverse(message);
                break;
        }
    }

    private static readonly HashSet<string> QuietEvents =
        ["thread", "breakpoint", "module", "process", "loadedSource", "progressStart", "progressUpdate", "progressEnd", "memory", "invalidated"];

    private void Event(string name, JsonObject body)
    {
        switch (name)
        {
            case "initialized":
                // The adapter is ready for breakpoints; then it may run the program.
                foreach (var file in workspace.Breakpoints.Keys.ToList()) SendBreakpoints(file);
                Request("setExceptionBreakpoints", new JsonObject { ["filters"] = new JsonArray() }, (_, _, _) => { });
                if (capabilities.Flag("supportsConfigurationDoneRequest") ?? false) Request("configurationDone", null, (_, _, _) => { });
                if (State == DebugState.Starting)
                {
                    State = DebugState.Running;
                    workspace.ExtensionHost.DebugEvent("started", SessionInfo);
                    DidChange();
                }
                break;
            case "stopped":
                State = DebugState.Paused;
                thread = body.Int("threadId");
                StopReason = body.Str("description") ?? body.Str("reason") ?? "paused";
                if (body.Str("text") is { Length: > 0 } detail) StopReason += $": {detail}";
                LoadStack();
                break;
            case "continued":
                Resumed();
                break;
            case "output":
                if ((body.Str("category") ?? "console") != "telemetry" && body.Str("output") is { } output) Print(output);
                break;
            case "exited":
                if (body.Int("exitCode") is { } code) Print($"The program exited with code {code}.\n");
                break;
            case "terminated":
                Stop();
                break;
            case "capabilities":
                foreach (var (key, value) in body.Obj("capabilities") ?? []) capabilities[key] = value.Copy();
                break;
            default:
                if (!QuietEvents.Contains(name))
                {
                    workspace.ExtensionHost.DebugEvent("custom", SessionInfo, new JsonObject { ["event"] = name, ["body"] = body.DeepClone() });
                }
                break;
        }
    }

    /// <summary>Requests the adapter makes of the editor.</summary>
    private void Reverse(JsonObject message)
    {
        var command = message.Str("command") ?? "";
        var arguments = message.Obj("arguments") ?? [];
        var response = new JsonObject { ["seq"] = sequence++, ["type"] = "response", ["request_seq"] = message["seq"].Copy() ?? 0, ["command"] = command };
        var args = arguments.Arr("args").Strings().ToList();
        if (command == "runInTerminal" && args.Count > 0)
        {
            // The program is to run in a terminal the user can type into. It is
            // started there itself, with no shell between, so nothing in its
            // arguments is read as anything but the argument it is.
            var environment = new Dictionary<string, string>();
            foreach (var (key, value) in arguments.Obj("env") ?? [])
            {
                if (value.AsStr() is { } text) environment[key] = text;
            }
            var pane = workspace.NewExtensionTerminal(arguments.Str("title") ?? Name, arguments.Str("cwd"), args[0], args[1..], environment);
            if (workspace.PaneFor(pane) is TerminalPane terminal) terminal.KeepOpenWhenEnded = true;
            response["success"] = true;
            response["body"] = new JsonObject();
        }
        else
        {
            response["success"] = false;
            response["message"] = $"{command} is not supported";
        }
        transport?.Send(response);
    }

    private void SendBreakpoints(string file)
    {
        var lines = workspace.Breakpoints.GetValueOrDefault(file) ?? [];
        Request("setBreakpoints", new JsonObject
        {
            ["source"] = new JsonObject { ["path"] = file, ["name"] = Paths.Name(file) },
            ["breakpoints"] = JsonX.List(lines.Select(line => (JsonNode?)new JsonObject { ["line"] = line })),
            ["lines"] = JsonX.List(lines.Select(line => (JsonNode?)JsonValue.Create(line))),
            ["sourceModified"] = false,
        }, (_, _, _) => { });
    }

    private void LoadStack()
    {
        if (thread is not { } current)
        {
            // Adapters that stop without naming a thread: ask which there are.
            Request("threads", null, (_, body, _) =>
            {
                thread = body.Arr("threads").Objects().FirstOrDefault().Int("id");
                if (thread is not null) LoadStack(); else DidChange();
            });
            return;
        }
        Request("stackTrace", new JsonObject { ["threadId"] = current, ["startFrame"] = 0, ["levels"] = 60 }, (_, body, _) =>
        {
            if (State != DebugState.Paused) return;
            Frames = [.. body.Arr("stackFrames").Objects().Where(frame => frame.Int("id") is not null).Select(frame =>
                new DebugFrame(frame.Int("id")!.Value, frame.Str("name") ?? "?",
                    frame.Obj("source").Str("path") is { Length: > 0 } path ? Paths.Canonical(path) : null, frame.Int("line") ?? 0))];
            // Show the first frame that has source, which is where the user's code is.
            var first = Frames.FindIndex(frame => frame.Path is not null && File.Exists(frame.Path));
            Select(Math.Max(0, first));
        });
    }

    /// <summary>Shows a frame of the stopped thread: its line in the editor, and its variables.</summary>
    public void Select(int index)
    {
        if (index < 0 || index >= Frames.Count)
        {
            DidChange();
            return;
        }
        SelectedFrame = index;
        var frame = Frames[index];
        if (markedEditor is not null) markedEditor.DebugLine = null;
        markedEditor = null;
        if (frame.Path is not null && File.Exists(frame.Path) && frame.Line > 0 && workspace.OpenFile(frame.Path, frame.Line, focus: false) is { } editor)
        {
            editor.DebugLine = frame.Line;
            markedEditor = editor;
        }
        Scopes = [];
        DidChange();
        Request("scopes", new JsonObject { ["frameId"] = frame.Id }, (_, body, _) =>
        {
            if (State != DebugState.Paused || SelectedFrame != index) return;
            Scopes = [.. body.Arr("scopes").Objects().Select(scope => new DebugVariable(scope.Str("name") ?? "Scope", "", "", scope.Int("variablesReference") ?? 0))];
            DidChange();
        });
    }

    /// <summary>The members of a scope or of a structured value.</summary>
    public void ChildrenOf(DebugVariable variable, Action completion)
    {
        if (variable.Reference <= 0 || variable.Children is not null)
        {
            completion();
            return;
        }
        Request("variables", new JsonObject { ["variablesReference"] = variable.Reference }, (_, body, _) =>
        {
            variable.Children = [.. body.Arr("variables").Objects().Take(500).Select(v =>
                new DebugVariable(v.Str("name") ?? "", v.Str("value") ?? "", v.Str("type") ?? "", v.Int("variablesReference") ?? 0))];
            completion();
        });
    }

    private void Resumed()
    {
        if (State != DebugState.Paused) return;
        State = DebugState.Running;
        Frames = [];
        Scopes = [];
        StopReason = "";
        if (markedEditor is not null) markedEditor.DebugLine = null;
        markedEditor = null;
        DidChange();
    }

    private void Step(string command)
    {
        if (State != DebugState.Paused || thread is not { } current)
        {
            Ui.Beep();
            return;
        }
        Request(command, new JsonObject { ["threadId"] = current }, (ok, _, _) =>
        {
            if (ok) Resumed();
        });
    }

    public void Resume() => Step("continue");
    public void StepOver() => Step("next");
    public void StepIn() => Step("stepIn");
    public void StepOut() => Step("stepOut");

    public void Pause()
    {
        if (State != DebugState.Running) return;
        Request("threads", null, (_, body, _) =>
        {
            if (body.Arr("threads").Objects().FirstOrDefault().Int("id") is { } id) Request("pause", new JsonObject { ["threadId"] = id }, (_, _, _) => { });
        });
    }

    /// <summary>Evaluates an expression in the selected frame and prints the result.</summary>
    public void Evaluate(string expression)
    {
        Print($"> {expression}\n");
        if (State is not (DebugState.Paused or DebugState.Running))
        {
            Print("Nothing is being debugged.\n");
            return;
        }
        var arguments = new JsonObject { ["expression"] = expression, ["context"] = "repl" };
        if (SelectedFrame >= 0 && SelectedFrame < Frames.Count) arguments["frameId"] = Frames[SelectedFrame].Id;
        Request("evaluate", arguments, (ok, body, message) => Print((ok ? body.Str("result") ?? "" : message) + "\n"));
    }

    public void CustomRequest(string command, JsonNode? arguments, Action<JsonNode?> completion)
    {
        Request(command, arguments.Copy(), (ok, body, _) => completion(ok ? body.DeepClone() : null));
    }

    /// <summary>Start, or carry on if stopped at a breakpoint: what F5 does.</summary>
    public void StartOrContinue()
    {
        switch (State)
        {
            case DebugState.Idle: Start(); break;
            case DebugState.Paused: Resume(); break;
        }
    }
}

// ----- Pane -----

/// <summary>
/// The Debug pane: what to run, the controls, the call stack, the variables
/// and a console.
/// </summary>
internal sealed class DebugPane : Pane
{
    private const string ChooseProgramItem = "Choose a Program…";

    private readonly DockPanel container = new();
    private readonly DockPanel toolbar = new() { Height = 32, LastChildFill = true };
    private readonly ComboBox picker = new() { FontFamily = Ui.Font, FontSize = 11.5, Width = 210, Height = 24, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly List<IconButton> buttons;
    private readonly TextBlock status = Make.Label("", 11.5, color: K.Muted);
    private readonly RowList stack = new() { RowHeight = 21, TextColor = K.Fg };
    private readonly RowList variables = new() { RowHeight = 21, TextColor = K.Fg };
    private readonly TextEditor consoleText = DiffView.Make();
    private readonly TextBox input;
    private readonly DockPanel consoleHolder = new();
    private readonly HashSet<DebugVariable> expanded = [];
    // The span of the console's text that is on show, as the store counts it.
    private long shownStart;
    private long shownEnd;
    private bool filling;
    private Debugger Debugger => Workspace.Debugger;

    public DebugPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        var d = workspace.Debugger;
        buttons =
        [
            new IconButton(Icons.Play, 12, "Start, or continue (F5)", StartOrContinue),
            new IconButton(Icons.Pause, 12, "Pause (F6)", d.Pause),
            new IconButton(Icons.StepOver, 12, "Step over (F10)", d.StepOver),
            new IconButton(Icons.StepInto, 12, "Step into (F11)", d.StepIn),
            new IconButton(Icons.StepOut, 12, "Step out (Shift+F11)", d.StepOut),
            new IconButton(Icons.Refresh, 12, "Restart", d.Restart),
            new IconButton(Icons.Stop, 12, "Stop (Shift+F5)", d.Stop),
        ];
        DockPanel.SetDock(picker, Dock.Left);
        toolbar.Children.Add(picker);
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        foreach (var button in buttons)
        {
            button.Width = 26;
            button.Tint = () => button.IsEnabled ? T.Of(K.TabActiveFg) : T.Of(K.Muted);
            row.Children.Add(button);
        }
        DockPanel.SetDock(row, Dock.Left);
        toolbar.Children.Add(row);
        status.Margin = new Thickness(10, 0, 8, 0);
        toolbar.Children.Add(status);
        picker.SelectionChanged += (_, _) =>
        {
            if (filling || picker.SelectedItem as string != ChooseProgramItem) return;
            ChooseProgram();
        };

        stack.Clicked = clicked =>
        {
            if (clicked.Tag is int index) Debugger.Select(index);
        };
        variables.Toggled = ToggleVariable;
        variables.Clicked = clicked =>
        {
            if (clicked.Expanded is not null) ToggleVariable(clicked);
        };

        consoleText.TextArea.TextView.LineTransformers.Clear();
        consoleText.TextArea.TextView.BackgroundRenderers.Clear();
        consoleText.Padding = new Thickness(8, 4, 6, 4);
        input = Make.Field("Evaluate an expression in the selected frame", 11.5);
        input.FontFamily = new FontFamily(ThemeManager.DefaultCodeFont);
        input.BorderThickness = new Thickness(0, 1, 0, 0);
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            var expression = input.Text.Trim();
            if (expression.Length == 0) return;
            input.Text = "";
            Debugger.Evaluate(expression);
            e.Handled = true;
        };
        DockPanel.SetDock(input, Dock.Bottom);
        consoleHolder.Children.Add(input);
        consoleHolder.Children.Add(consoleText);

        var left = new SplitView(vertical: true, [stack, variables], [0.4, 0.6]);
        var whole = new SplitView(vertical: false, [left, consoleHolder], [0.42, 0.58]);
        DockPanel.SetDock(toolbar, Dock.Top);
        container.Children.Add(toolbar);
        container.Children.Add(whole);

        d.Changed += Reload;
        workspace.Intelligence.Output.Changed += OutputChanged;
        Reload();
    }

    public override FrameworkElement View => container;

    public override void Focus() => input.Focus();

    public override void DidShow() => ReloadConfigurations();

    public override void Dispose()
    {
        Debugger.Changed -= Reload;
        Workspace.Intelligence.Output.Changed -= OutputChanged;
    }

    public override void ApplyTheme()
    {
        var theme = T.C;
        container.Background = theme.B(K.PanelBg);
        toolbar.Background = theme.B(K.TabBarBg);
        consoleHolder.Background = theme.B(K.InputBg);
        DiffView.Style(consoleText);
        consoleText.Background = theme.B(K.PanelBg);
        consoleText.FontSize = 11.5;
        Reload();
        ShowConsole(full: true);
    }

    // ----- State -----

    private void ReloadConfigurations()
    {
        var names = Debugger.Configurations().Select(entry => entry.Str("name")).Where(name => name is not null).Select(name => name!).ToList();
        var selected = picker.SelectedItem as string;
        filling = true;
        try
        {
            picker.Items.Clear();
            if (names.Count == 0) picker.Items.Add("Nothing to debug yet");
            foreach (var name in names) picker.Items.Add(name);
            picker.Items.Add(ChooseProgramItem);
            picker.SelectedItem = selected is not null && names.Contains(selected) ? selected : picker.Items[0];
        }
        finally { filling = false; }
    }

    private void ChooseProgram()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose the program to debug", InitialDirectory = Workspace.Path, Filter = "Programs|*.exe|All files|*.*",
        };
        var chosen = Window is { } owner ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        ReloadConfigurations();
        if (chosen != true) return;
        var path = Paths.Canonical(dialog.FileName);
        Debugger.Start(given: new JsonObject
        {
            ["type"] = "lldb-dap", ["request"] = "launch", ["name"] = Paths.Name(path), ["program"] = path, ["cwd"] = Workspace.Path,
        });
    }

    private void StartOrContinue()
    {
        if (Debugger.State != DebugState.Idle)
        {
            Debugger.Resume();
            return;
        }
        var title = picker.SelectedItem as string;
        if (Debugger.Configurations().Any(entry => entry.Str("name") == title)) Debugger.Start(title);
        else ChooseProgram();
    }

    private void Reload()
    {
        var d = Debugger;
        var theme = T.C;
        bool[] enabled =
        [
            d.State is DebugState.Idle or DebugState.Paused, d.State == DebugState.Running, d.State == DebugState.Paused, d.State == DebugState.Paused,
            d.State == DebugState.Paused, d.State != DebugState.Idle, d.State != DebugState.Idle,
        ];
        for (var i = 0; i < buttons.Count; i++)
        {
            buttons[i].IsEnabled = enabled[i];
            buttons[i].InvalidateVisual();
        }
        status.Text = d.State switch
        {
            DebugState.Idle => "Not debugging. Click in an editor's margin to set a breakpoint.",
            DebugState.Starting => $"Starting {d.Name}…",
            DebugState.Running => $"Running {d.Name}",
            _ => $"Paused: {d.StopReason}",
        };
        var mono = new FontFamily(ThemeManager.DefaultCodeFont);
        _ = mono;
        var rows = new List<Row>();
        for (var i = 0; i < d.Frames.Count; i++)
        {
            var frame = d.Frames[i];
            rows.Add(new Row
            {
                Tag = i,
                Indent = 6,
                Text = [new Span(frame.Name, frame.Path is not null ? theme.B(K.Fg) : theme.B(K.Muted), Size: 11.5)],
                Trailing = frame.Path is null ? "" : $"{Paths.Name(frame.Path)}:{frame.Line}",
            });
        }
        stack.SetRows(rows, keepSelection: false);
        if (d.SelectedFrame >= 0 && d.SelectedFrame < d.Frames.Count) stack.Select(d.SelectedFrame, reveal: false, tell: false);
        // Local variables are what one usually wants to see first.
        if (d.Scopes.Count > 0)
        {
            var first = d.Scopes[0];
            expanded.Add(first);
            d.ChildrenOf(first, ShowVariables);
        }
        ShowVariables();
        Workspace.PaneChanged(this);
    }

    private void ShowVariables()
    {
        var theme = T.C;
        var rows = new List<Row>();
        void Add(DebugVariable variable, int depth)
        {
            var open = expanded.Contains(variable);
            var row = new Row
            {
                Tag = variable,
                Indent = depth * 12,
                Expanded = variable.Reference > 0 ? open : null,
                Text = [new Span(variable.Name, variable.Value.Length == 0 && variable.Type.Length == 0 ? theme.B(K.Muted) : theme.B(K.Accent), Size: 11.5)],
                Trailing = variable.Type.Length > 28 ? variable.Type[..28] : variable.Type,
                Tip = variable.Value.Length > 0 ? variable.Value : null,
            };
            if (variable.Value.Length > 0) row.Text.Add(new Span(" = " + variable.Value.Replace('\n', ' '), theme.B(K.Fg), Size: 11.5));
            rows.Add(row);
            if (!open || variable.Children is null) return;
            foreach (var child in variable.Children) Add(child, depth + 1);
        }
        foreach (var scope in Debugger.Scopes) Add(scope, 0);
        variables.SetRows(rows);
    }

    private void ToggleVariable(Row row)
    {
        if (row.Tag is not DebugVariable variable || variable.Reference <= 0) return;
        if (expanded.Remove(variable))
        {
            ShowVariables();
            return;
        }
        expanded.Add(variable);
        Debugger.ChildrenOf(variable, ShowVariables);
        ShowVariables();
    }

    // ----- Console -----

    private bool consolePending;

    /// <summary>The program printed something: what it prints in one go is shown together, a moment later.</summary>
    private void OutputChanged(string channel)
    {
        if (channel != Debugger.Console || consolePending) return;
        consolePending = true;
        Ui.After(0.05, () =>
        {
            consolePending = false;
            ShowConsole(full: false);
        });
    }

    private void ShowConsole(bool full)
    {
        var output = Workspace.Intelligence.Output;
        var (start, end) = output.Span(Debugger.Console);
        var document = consoleText.Document;
        if (!full && start >= shownStart && start <= shownEnd && end >= shownEnd && document.TextLength == shownEnd - shownStart)
        {
            // Only what is new is added, and what the store let go of goes here too.
            if (start > shownStart) document.Remove(0, (int)(start - shownStart));
            if (end > shownEnd) document.Insert(document.TextLength, output.From(Debugger.Console, shownEnd));
        }
        else
        {
            document.Text = output.Contents(Debugger.Console);
        }
        (shownStart, shownEnd) = (start, end);
        consoleText.ScrollToEnd();
    }
}
