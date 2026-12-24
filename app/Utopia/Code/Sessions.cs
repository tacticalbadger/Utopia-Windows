using System.Collections.Concurrent;
using System.Windows.Threading;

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
    /// <summary>How many programs are being started on another thread, whose sessions are not known here yet.</summary>
    private static int starting;
    /// <summary>What the core said meanwhile of sessions not known here: one of those programs, perhaps, speaking before the word of its starting has arrived.</summary>
    private static readonly List<JsonObject> Early = [];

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

    /// <summary>How long the window's thread deals with what helper programs sent before it lets keys, clicks and drawing have their turn.</summary>
    private static readonly TimeSpan Turn = TimeSpan.FromMilliseconds(8);

    /// <summary>What the core's reader threads have read and the window's thread has not yet dealt with.</summary>
    private static readonly Arrivals<JsonObject> Arrived = new(AskTheWindow, Route, Turn);

    /// <summary>
    /// Events come from the core's reader threads; they are parsed there and
    /// delivered on the window's thread, in order, a turn's worth at a time
    /// (see <see cref="Arrivals{T}"/>).
    /// </summary>
    public static void Install()
    {
        if (installed) return;
        installed = true;
        Core.Event += Arrived.Add;
        Core.ListenForEvents();
    }

    /// <summary>
    /// Asks the window's thread for a turn. The first is asked for as any
    /// task is, so that a message is dealt with as soon as it was before.
    /// One asked for because the last ran out with more waiting is asked
    /// for at the priority named for input: a task of that priority waits
    /// while a key or a click is waiting, and for the drawing, so a flood
    /// of messages holds neither up.
    /// </summary>
    private static void AskTheWindow(Action turn, bool again)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(again ? DispatcherPriority.Input : DispatcherPriority.Normal, turn);
    }

    private static void Route(JsonObject message)
    {
        var kind = message.Str("kind");
        if (kind == "alliance")
        {
            OnAllianceEvent?.Invoke(message);
            return;
        }
        if (message.Int("session") is not { } id) return;
        if (!Live.TryGetValue(id, out var transport))
        {
            if (starting > 0 && Early.Count < 512) Early.Add(message);
            return;
        }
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
        return new Transport(Core.Call<Started>("rpc.start", Asking(command, args, cwd, environment, lines)).Session);
    }

    /// <summary>
    /// As <see cref="Start"/>, without making the window's thread wait for
    /// Windows to start the program, which for a large one read for the first
    /// time can be a long wait. <paramref name="completion"/> runs on the
    /// window's thread, with the transport or with why there is none; what
    /// the program said before then is heard just after it.
    /// </summary>
    public static void StartAsync(string command, IEnumerable<string>? args, string? cwd, Action<Transport?, string?> completion,
        IReadOnlyDictionary<string, string>? environment = null, bool lines = false)
    {
        Install();
        // Made here: the environment is this thread's to read.
        var call = Asking(command, args, cwd, environment, lines);
        starting++;
        Core.Background(() =>
        {
            int? session = null;
            string? failure = null;
            try { session = Core.Call<Started>("rpc.start", call).Session; }
            catch (Exception error) when (error is CoreFailure or JsonException) { failure = error.Message; }
            Ui.Post(() =>
            {
                starting--;
                var transport = session is { } id ? new Transport(id) : null;
                var heard = transport is null ? [] : Early.Where(message => message.Int("session") == transport.Id).ToList();
                if (starting == 0) Early.Clear();
                else if (transport is not null) Early.RemoveAll(message => message.Int("session") == transport.Id);
                completion(transport, failure ?? (transport is null ? "The program could not be started" : null));
                foreach (var message in heard) Route(message);
            });
        });
    }

    private static JsonObject Asking(string command, IEnumerable<string>? args, string? cwd, IReadOnlyDictionary<string, string>? environment, bool lines)
    {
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
        return call;
    }

    /// <summary>Connects to a program that is listening on a socket.</summary>
    public static Transport Connect(string host, int port)
    {
        Install();
        return new Transport(Core.Call<Started>("rpc.connect", new { host, port }).Session);
    }

    /// <summary>A message longer than this, written out, is carried to the core on another thread.</summary>
    internal const int LongMessage = 64 * 1024;

    private static readonly BlockingCollection<(int Session, string Call)> Outbox = [];
    /// <summary>How many long messages, and messages behind them, the other thread has still to hand to the core.</summary>
    private static int carrying;
    private static int carrierStarted;

    /// <summary>
    /// Sends a message. It is written out here, on the thread that made it,
    /// and handed to the core at once: unless it is long (the whole text of
    /// a big file, sent again at every pause in the typing), when the
    /// handing over, which is most of the work, is left to another thread
    /// and whatever is sent after it goes the same way until that thread
    /// has caught up, so that the order never changes.
    /// </summary>
    public void Send(JsonObject message)
    {
        if (!IsOpen) return;
        var call = $$"""{"session":{{Id}},"message":{{message.ToJsonString()}}}""";
        if (call.Length <= LongMessage && Volatile.Read(ref carrying) == 0)
        {
            Hand(call);
            return;
        }
        Interlocked.Increment(ref carrying);
        // One thread carries them, whoever asks first: with two the order would be lost.
        if (Interlocked.Exchange(ref carrierStarted, 1) == 0)
        {
            new Thread(Carry) { IsBackground = true, Name = "Utopia: long messages to helper programs" }.Start();
        }
        Outbox.Add((Id, call));
    }

    private static void Hand(string call)
    {
        try { Core.CallNode("rpc.send", call); }
        catch (CoreFailure) { }
    }

    private static void Carry()
    {
        foreach (var (_, call) in Outbox.GetConsumingEnumerable())
        {
            try { Hand(call); }
            catch (Exception error) { Log.Error("a message to a helper program could not be sent", error); }
            finally { Interlocked.Decrement(ref carrying); }
        }
    }

    /// <summary>
    /// Waits until every message sent so far is with the core. Before a
    /// program is ended or a link closed, so that the last thing said to
    /// it is not lost on the way. Almost always there is nothing to wait for.
    /// </summary>
    public static void Settle()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref carrying) > 0 && waited.Elapsed < TimeSpan.FromSeconds(5)) Thread.Sleep(1);
    }

    public void Stop()
    {
        if (!IsOpen) return;
        IsOpen = false;
        Live.Remove(Id);
        Settle();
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
            // Named in the log if answering it keeps the window waiting: see Perf.
            using var doing = Perf.Doing(method);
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
