using System.ComponentModel;
using System.Globalization;
using System.Text;
using Utopia.Terminal;

namespace Utopia.Alliance;

/// <summary>
/// A program a worker runs for its prime: Claude Code, in a counterpart. It
/// has a pseudo-console of its own and no window; what it prints is kept
/// here and passed to the prime while the prime is attached.
/// </summary>
internal sealed class HostedTerminal(string id, string path, bool isRun, int cols, int rows)
{
    public string Id { get; } = id;
    /// <summary>The counterpart it runs in.</summary>
    public string Path { get; } = path;
    /// <summary>Whether it was started with an instruction, which makes it a run.</summary>
    public bool IsRun { get; } = isRun;
    public bool Running { get; private set; } = true;
    public RecentBytes Recent { get; } = new();
    public Action<byte[]>? OnData;
    public Action<int?>? OnEnd;

    private long lastOutput = Environment.TickCount64;
    private PseudoConsole? console;

    /// <summary>UTOPIA_ALLIANCE_QUIET adds seconds, so a check need not wait half an hour.</summary>
    private static readonly double AddedQuiet =
        double.TryParse(Environment.GetEnvironmentVariable("UTOPIA_ALLIANCE_QUIET"), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) ? seconds : 0;

    /// <summary>Starts the program. What it prints and its end arrive on the window's thread, in order.</summary>
    public void Start(string commandLine, IReadOnlyDictionary<string, string> environment)
    {
        try
        {
            var started = PseudoConsole.Start(commandLine, Path, environment, cols, rows);
            var pump = new OutputPump(DataReceived);
            console = started;
            started.Output += pump.Add;
            started.Exited += code => Ui.Post(() =>
            {
                pump.Drain();
                started.Dispose();
                Terminated(code);
            });
        }
        catch (Win32Exception error)
        {
            DataReceived(Encoding.UTF8.GetBytes($"The program could not be started: {error.Message}\r\n"));
            Terminated(null);
        }
    }

    /// <summary>How long it has printed nothing, by the clock that does not jump when the time is set.</summary>
    public double QuietSeconds => Running ? Math.Max(0, (Environment.TickCount64 - lastOutput) / 1000.0) + AddedQuiet : 0;

    public RemoteTerminal Described => new(Id, Path, Running, IsRun, QuietSeconds);

    public void Write(byte[] bytes)
    {
        if (Running && bytes.Length > 0) console?.Write(bytes);
    }

    public void Resize(int newCols, int newRows) => console?.Resize(newCols, newRows);

    /// <summary>
    /// Ends the program as closing its window would: it is told its console
    /// is going, and ended outright if it has not gone a few seconds later.
    /// </summary>
    public void End()
    {
        if (Running) console?.Kill(grace: 3000);
    }

    private void Terminated(int? exitCode)
    {
        if (!Running) return;
        Running = false;
        OnEnd?.Invoke(exitCode);
    }

    private void DataReceived(byte[] bytes)
    {
        Recent.Append(bytes);
        lastOutput = Environment.TickCount64;
        OnData?.Invoke(bytes);
    }
}

/// <summary>
/// The worker's role: it answers its prime, and nobody else, and only what
/// the list in <see cref="AllianceMethod"/> names. It starts Claude Code for
/// the prime only in a folder the prime has made a counterpart, and a
/// counterpart can only be one of this copy's own workspaces.
/// </summary>
internal sealed class AllianceWorker
{
    public static AllianceWorker Shared { get; } = new();

    public List<HostedTerminal> Terminals { get; } = [];
    /// <summary>The terminals whose text is passed to the prime as it arrives.</summary>
    private readonly HashSet<string> attached = [];

    /// <summary>The list of terminals, or one of them, has changed.</summary>
    public event Action? Changed;

    private AllianceWorker() { }

    /// <summary>A terminal is running for the prime.</summary>
    public bool IsBusy => Terminals.Any(terminal => terminal.Running);

    public void Start()
    {
        var alliance = AllianceCenter.Shared;
        alliance.Requests = (link, method, parameters, reply) =>
        {
            if (link != AllianceCenter.PrimeId)
            {
                reply(null, Unknown(method));
                return;
            }
            Answer(method, parameters as JsonObject ?? [], reply);
        };
        alliance.WhenNotified((link, method, parameters) =>
        {
            if (link == AllianceCenter.PrimeId) Answer(method, parameters as JsonObject ?? [], (_, _) => { });
        });
        // A prime that has just connected is attached to nothing yet.
        alliance.WhenAllied((link, _) =>
        {
            if (link == AllianceCenter.PrimeId) attached.Clear();
        });
        alliance.WhenLost(link =>
        {
            if (link == AllianceCenter.PrimeId) attached.Clear();
        });
        alliance.AddToDump(() => new JsonObject
        {
            ["hosted"] = JsonX.List(AllianceCenter.Shared.State.Hosted),
            ["terminals"] = JsonX.List(Terminals.Select(terminal => (JsonNode?)new JsonObject
            {
                ["path"] = terminal.Path, ["running"] = terminal.Running, ["isRun"] = terminal.IsRun,
                ["text"] = Encoding.UTF8.GetString(terminal.Recent.Bytes),
            })),
        });
    }

    /// <summary>The pane's Stop.</summary>
    public void Stop(string terminal) => Terminals.FirstOrDefault(candidate => candidate.Id == terminal)?.End();

    /// <summary>Utopia is quitting, and what it ran for the prime ends with it.</summary>
    public void EndAll()
    {
        foreach (var terminal in Terminals) terminal.End();
    }

    /// <summary>The name this worker has for one of its folders.</summary>
    public static string NameOf(string path) =>
        AppState.Shared.File.Workspaces.FirstOrDefault(record => Paths.Same(record.Path, path))?.Name ?? Paths.Name(path);

    // ----- Answering the prime -----

    private static RpcFailure Unknown(string method) => new(-32601, $"{method} is not something a worker does for its prime");

    private static RpcFailure Refusal(string message) => new(-32000, message);

    /// <summary>The folders this worker would let its prime make counterparts.</summary>
    private static List<RemoteWorkspace> Listed =>
        [.. AppState.Shared.File.Workspaces.Where(record => Paths.IsDirectory(record.Path)).Select(record => new RemoteWorkspace(record.Name, record.Path))];

    private void Answer(string method, JsonObject p, Action<JsonNode?, RpcFailure?> reply)
    {
        void Done(JsonObject? value = null) => reply(value ?? [], null);
        void Refuse(string message) => reply(null, Refusal(message));
        // The folder the request names, if it is one this worker lists.
        string? ListedPath() => p.Str("path") is { } path && Listed.Any(folder => folder.Path == path) ? path : null;
        HostedTerminal? Terminal() => p.Str("terminal") is { } id ? Terminals.FirstOrDefault(candidate => candidate.Id == id) : null;
        const string notListed = "That folder is not one of this worker's workspaces.";
        const string notKnown = "That terminal is not one this worker is running.";

        switch (method)
        {
            case AllianceMethod.Workspaces:
                Done(new JsonObject { ["workspaces"] = JsonX.List(Listed.Select(AllianceJson.ToNode)) });
                break;

            case AllianceMethod.Repository:
                if (ListedPath() is not { } repositoryPath)
                {
                    Refuse(notListed);
                    return;
                }
                Git.Run(repositoryPath, ["remote", "get-url", "origin"], run =>
                {
                    var name = run.Ok ? RunRules.RepositoryFromRemote(run.Out) : null;
                    Done(new JsonObject { ["repository"] = name });
                });
                break;

            case AllianceMethod.CounterpartSet:
                if (ListedPath() is not { } setPath)
                {
                    Refuse(notListed);
                    return;
                }
                AllianceCenter.Shared.Update(state =>
                {
                    if (!state.Hosted.Contains(setPath)) state.Hosted.Add(setPath);
                });
                Done();
                break;

            case AllianceMethod.CounterpartClear:
                if (p.Str("path") is not { } clearPath)
                {
                    Refuse(notListed);
                    return;
                }
                AllianceCenter.Shared.Update(state => state.Hosted.RemoveAll(hosted => hosted == clearPath));
                Done();
                break;

            case AllianceMethod.TerminalStart:
                StartTerminal(p, reply);
                break;

            case AllianceMethod.TerminalList:
                Done(new JsonObject { ["terminals"] = JsonX.List(Terminals.Select(terminal => AllianceJson.ToNode(terminal.Described))) });
                break;

            case AllianceMethod.TerminalAttach:
                if (Terminal() is not { } toAttach)
                {
                    Refuse(notKnown);
                    return;
                }
                Done();
                // First what it has printed lately, then whatever follows.
                Forward(toAttach.Id, toAttach.Recent.Bytes);
                attached.Add(toAttach.Id);
                break;

            case AllianceMethod.TerminalInput:
                if (Terminal() is not { } toWrite)
                {
                    Refuse(notKnown);
                    return;
                }
                if (p.Str("data") is { } encoded)
                {
                    try { toWrite.Write(Convert.FromBase64String(encoded)); }
                    catch (FormatException) { }
                }
                Done();
                break;

            case AllianceMethod.TerminalResize:
                if (Terminal() is not { } toResize)
                {
                    Refuse(notKnown);
                    return;
                }
                toResize.Resize(Columns(p["cols"]), Rows(p["rows"]));
                Done();
                break;

            case AllianceMethod.TerminalEnd:
                if (Terminal() is not { } toEnd)
                {
                    Refuse(notKnown);
                    return;
                }
                toEnd.End();
                Done();
                break;

            default:
                reply(null, Unknown(method));
                break;
        }
    }

    private static int Columns(JsonNode? value) => Math.Min(Math.Max(value.AsInt() ?? 80, 20), 500);

    private static int Rows(JsonNode? value) => Math.Min(Math.Max(value.AsInt() ?? 24, 5), 300);

    /// <summary>
    /// Starts Claude Code in a counterpart, as this worker's own Claude pane
    /// would: the command from this worker's settings. All that is added is
    /// the instruction, when the prime gives one, as one argument more.
    /// </summary>
    private void StartTerminal(JsonObject p, Action<JsonNode?, RpcFailure?> reply)
    {
        var path = p.Str("path") ?? "";
        var hosted = AllianceCenter.Shared.State.Hosted;
        if (WorkerRules.RefusalToStartIn(path, hosted, Terminals.Select(terminal => terminal.Described)) is { } refusal)
        {
            reply(null, Refusal(refusal));
            return;
        }
        if (!Paths.IsDirectory(path))
        {
            reply(null, Refusal("That folder is no longer there."));
            return;
        }
        if (ClaudePane.Command is not var (program, arguments))
        {
            reply(null, Refusal("The claude command was not found on the worker. Install Claude Code there, or set the command in its Settings."));
            return;
        }
        var instruction = p.Str("instruction");
        var args = arguments.ToList();
        if (instruction is not null) args.Add(instruction.Replace("\0", ""));

        var terminal = new HostedTerminal(Guid.NewGuid().ToString().ToUpperInvariant(), path, instruction is not null, Columns(p["cols"]), Rows(p["rows"]));
        var id = terminal.Id;
        terminal.OnData = bytes =>
        {
            if (attached.Contains(id)) Forward(id, bytes);
        };
        terminal.OnEnd = code => Ended(id, code);
        // One that ended earlier in this counterpart gives way to the new one.
        Terminals.RemoveAll(other => other.Path == path && !other.Running);
        Terminals.Add(terminal);
        reply(new JsonObject { ["terminal"] = id }, null);
        terminal.Start(CommandLine.For(program, args), TerminalPane.EnvironmentFor());
        Changed?.Invoke();
        Notices.PostAllianceChanged();
    }

    /// <summary>Passes a terminal's text to the prime, a piece at a time.</summary>
    private static void Forward(string id, ReadOnlySpan<byte> bytes)
    {
        if (AllianceCenter.Shared.Peer(AllianceCenter.PrimeId) is not { } prime) return;
        var rest = bytes;
        while (!rest.IsEmpty)
        {
            var piece = rest[..Math.Min(rest.Length, AllianceMethod.TerminalChunk)];
            rest = rest[piece.Length..];
            prime.Notify(AllianceMethod.TerminalData, new JsonObject { ["terminal"] = id, ["data"] = Convert.ToBase64String(piece) });
        }
    }

    private void Ended(string id, int? code)
    {
        attached.Remove(id);
        Changed?.Invoke();
        Notices.PostAllianceChanged();
        AllianceCenter.Shared.Peer(AllianceCenter.PrimeId)?.Notify(AllianceMethod.TerminalEnded, new JsonObject { ["terminal"] = id, ["code"] = code });
    }
}
