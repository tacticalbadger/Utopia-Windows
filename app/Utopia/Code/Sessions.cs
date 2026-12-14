namespace Utopia;

/// <summary>
/// One helper program (or socket) run by the Rust core: a language server,
/// a debug adapter or the extension host. Messages are JSON objects.
/// </summary>
internal sealed class Transport
{
    public int Id { get; }
    public Action<JsonObject>? OnMessage;
    public Action<string>? OnStderr;
    public Action<int?>? OnExit;
    public bool IsOpen { get; private set; } = true;

    private static readonly Dictionary<int, Transport> Live = [];
    private static bool installed;

    private sealed record Started(int Session);

    private Transport(int id)
    {
        Id = id;
        Live[id] = this;
    }

    /// <summary>What the core reports about alliance links that are not yet sessions.</summary>
    public static Action<JsonObject>? OnAllianceEvent;

    /// <summary>A session the core opened itself: an alliance link, once it is allied.</summary>
    public static Transport Adopt(int session)
    {
        Install();
        return new Transport(session);
    }

    /// <summary>
    /// Events come from the core's reader threads; they are parsed there and
    /// delivered on the window's thread, in order.
    /// </summary>
    public static void Install()
    {
        if (installed) return;
        installed = true;
        Core.Event += message => Ui.Post(() => Route(message));
        Core.ListenForEvents();
    }

    private static void Route(JsonObject message)
    {
        var kind = message.Str("kind");
        if (kind == "alliance")
        {
            OnAllianceEvent?.Invoke(message);
            return;
        }
        if (message.Int("session") is not { } id || !Live.TryGetValue(id, out var transport)) return;
        switch (kind)
        {
            case "message":
                if (message["message"] is JsonObject body) transport.OnMessage?.Invoke(body);
                break;
            case "stderr":
                if (message.Str("text") is { } text) transport.OnStderr?.Invoke(text);
                break;
            case "exit":
                transport.IsOpen = false;
                Live.Remove(id);
                transport.OnExit?.Invoke(message.Int("code"));
                break;
        }
    }

    /// <summary>Starts a program. <paramref name="environment"/> entries are laid over the account's own.</summary>
    public static Transport Start(string command, IEnumerable<string>? args = null, string? cwd = null,
        IReadOnlyDictionary<string, string>? environment = null, bool lines = false)
    {
        Install();
        var env = new JsonObject();
        foreach (var (key, value) in Shell.Environment) env[key] = value;
        if (environment is not null)
        {
            foreach (var (key, value) in environment) env[key] = value;
        }
        var call = new JsonObject
        {
            ["command"] = command,
            ["args"] = JsonX.List(args ?? []),
            ["env"] = env,
        };
        if (cwd is not null) call["cwd"] = cwd;
        if (lines) call["framing"] = "lines";
        return new Transport(Core.Call<Started>("rpc.start", call).Session);
    }

    /// <summary>Connects to a program that is listening on a socket.</summary>
    public static Transport Connect(string host, int port)
    {
        Install();
        return new Transport(Core.Call<Started>("rpc.connect", new { host, port }).Session);
    }

    public void Send(JsonObject message)
    {
        if (!IsOpen) return;
        try { Core.CallNode("rpc.send", new JsonObject { ["session"] = Id, ["message"] = message }); }
        catch (CoreFailure) { }
    }

    public void Stop()
    {
        if (!IsOpen) return;
        IsOpen = false;
        Live.Remove(Id);
        try { Core.CallNode("rpc.stop", new { session = Id }); }
        catch (CoreFailure) { }
    }
}

internal sealed record RpcFailure(int Code, string Message);

/// <summary>
/// JSON-RPC 2.0 on a transport: requests with replies, and notifications,
/// in both directions.
/// </summary>
internal sealed class RpcPeer
{
    public Transport Transport { get; }

    private int nextId = 1;
    private readonly Dictionary<int, Action<JsonNode?, RpcFailure?>> pending = [];

    /// <summary>A notification from the other side: method and parameters.</summary>
    public Action<string, JsonNode?>? OnNotification;

    /// <summary>A request from the other side; call the reply exactly once, with a result or with a failure.</summary>
    public Action<string, JsonNode?, Action<JsonNode?, RpcFailure?>>? OnRequest;

    public RpcPeer(Transport transport)
    {
        Transport = transport;
        transport.OnMessage = Received;
    }

    private void Received(JsonObject message)
    {
        var id = message["id"];
        if (message.Str("method") is { } method)
        {
            var parameters = message["params"];
            if (id is null)
            {
                OnNotification?.Invoke(method, parameters);
                return;
            }
            var replyId = id.Copy();
            void Reply(JsonNode? value, RpcFailure? failure)
            {
                var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = replyId.Copy() };
                if (failure is not null)
                {
                    reply["error"] = new JsonObject { ["code"] = failure.Code, ["message"] = failure.Message };
                }
                else
                {
                    reply["result"] = value?.Parent is null ? value : value.Copy();
                }
                Transport.Send(reply);
            }
            if (OnRequest is not null) OnRequest(method, parameters, Reply);
            else Reply(null, new RpcFailure(-32601, $"{method} is not supported"));
        }
        else if (id.AsInt() is { } number && pending.Remove(number, out var handler))
        {
            if (message["error"] is JsonObject error)
            {
                handler(null, new RpcFailure(error.Int("code") ?? -1, error.Str("message") ?? "The request failed"));
            }
            else
            {
                handler(message["result"], null);
            }
        }
    }

    /// <summary>Sends a request. The completion runs on the window's thread, once.</summary>
    public int Request(string method, JsonNode? parameters, Action<JsonNode?, RpcFailure?> completion)
    {
        var id = nextId++;
        pending[id] = completion;
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null) message["params"] = parameters.Parent is null ? parameters : parameters.Copy();
        Transport.Send(message);
        return id;
    }

    public void Notify(string method, JsonNode? parameters = null)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null) message["params"] = parameters.Parent is null ? parameters : parameters.Copy();
        Transport.Send(message);
    }

    /// <summary>Gives up on a request: its completion will not run.</summary>
    public void Forget(int id) => pending.Remove(id);

    /// <summary>Fails everything still waiting, for when the other side has gone.</summary>
    public void FailAll(string message)
    {
        var waiting = pending.Values.ToList();
        pending.Clear();
        foreach (var handler in waiting) handler(null, new RpcFailure(-1, message));
    }
}

/// <summary>The environment a terminal would have, and where programs are in it.</summary>
internal static class Shell
{
    /// <summary>Windows' own names for variables ignore case.</summary>
    public static Dictionary<string, string> Environment { get; private set; } = Current();

    private static bool loaded;
    private static readonly List<Action> Waiting = [];

    private static Dictionary<string, string> Current()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry entry in System.Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value) env[key] = value;
        }
        return env;
    }

    /// <summary>Asks the core for the environment, once, in the background.</summary>
    public static void Load()
    {
        Core.Async<Dictionary<string, string>>("env.login", null, (env, _) =>
        {
            if (env is not null)
            {
                var merged = new Dictionary<string, string>(Environment, StringComparer.OrdinalIgnoreCase);
                foreach (var (key, value) in env) merged[key] = value;
                Environment = merged;
            }
            loaded = true;
            var work = Waiting.ToList();
            Waiting.Clear();
            foreach (var item in work) item();
        });
    }

    /// <summary>Runs work once the environment is known.</summary>
    public static void WhenReady(Action work)
    {
        if (loaded) work(); else Waiting.Add(work);
    }

    /// <summary>
    /// Folders where programs a developer installs often are, for a copy of
    /// the app that was started before they were put on the PATH.
    /// </summary>
    private static IEnumerable<string> ExtraDirectories()
    {
        var home = AppPaths.Home;
        var local = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);
        var roaming = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
        var programs = System.Environment.GetFolderPath(System.Environment.SpecialFolder.ProgramFiles);
        return
        [
            Path.Combine(home, ".local", "bin"),
            Path.Combine(home, ".cargo", "bin"),
            Path.Combine(roaming, "npm"),
            Path.Combine(home, "go", "bin"),
            Path.Combine(home, ".dotnet", "tools"),
            Path.Combine(local, "Microsoft", "WinGet", "Links"),
            Path.Combine(programs, "Git", "cmd"),
            Path.Combine(programs, "nodejs"),
            Path.Combine(programs, "LLVM", "bin"),
        ];
    }

    /// <summary>The endings Windows tries on a program's name, in its order.</summary>
    private static string[] Endings()
    {
        var listed = Environment.TryGetValue("PATHEXT", out var value) ? value : ".COM;.EXE;.BAT;.CMD";
        return [.. listed.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(ending => ending.ToLowerInvariant())
            .Where(ending => ending is ".com" or ".exe" or ".bat" or ".cmd")];
    }

    private static string? WithEnding(string candidate)
    {
        try
        {
            if (Path.HasExtension(candidate) && File.Exists(candidate)) return candidate;
            foreach (var ending in Endings())
            {
                if (File.Exists(candidate + ending)) return candidate + ending;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        return null;
    }

    /// <summary>The full path of a program, searching the PATH and the folders developers' tools install to.</summary>
    public static string? Which(string name)
    {
        if (name.Length == 0) return null;
        if (name.Contains('\\') || name.Contains('/') || (name.Length > 1 && name[1] == ':'))
        {
            return WithEnding(Paths.ExpandingTilde(name).Replace('/', '\\'));
        }
        var path = (Environment.TryGetValue("PATH", out var value) ? value : "").Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var directory in path.Concat(ExtraDirectories()))
        {
            string candidate;
            try { candidate = Path.Combine(directory.Trim().Trim('"'), name); }
            catch (ArgumentException) { continue; }
            if (WithEnding(candidate) is { } found) return found;
        }
        return null;
    }

    /// <summary>Splits a command line into words, honouring quotes.</summary>
    public static List<string> Words(string line)
    {
        var words = new List<string>();
        var current = new System.Text.StringBuilder();
        char? quote = null;
        var started = false;
        foreach (var ch in line)
        {
            if (quote is { } q)
            {
                if (ch == q) quote = null; else current.Append(ch);
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
                started = true;
            }
            else if (ch is ' ' or '\t')
            {
                if (started || current.Length > 0) words.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else
            {
                current.Append(ch);
            }
        }
        if (started || current.Length > 0) words.Add(current.ToString());
        return words;
    }
}
