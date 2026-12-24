using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using Utopia.Updates;

namespace Utopia.Alliance;

/// <summary>A request to form an alliance, on show on both machines.</summary>
/// <param name="Name">What the other machine calls itself.</param>
/// <param name="Incoming">True on the worker, which is asked; false on the prime, which asks.</param>
internal sealed record AllianceRequest(int Link, string Code, string Name, bool Incoming);

/// <summary>
/// The worker this prime has just formed an alliance with, and the number
/// that was on show. Nobody clicks on the prime, so the number is kept
/// beside the worker for the owner to check against the worker's.
/// </summary>
internal sealed record AllianceFormed(string Worker, string Code);

/// <summary>
/// This copy's part in an alliance, whichever role it has: what it remembers,
/// whether its port is open, which of the others it is connected to, and the
/// request that is on show while an alliance is being formed.
///
/// The connection itself (the port, the keys, the encryption) is the core's.
/// This class tells the core what to do and turns what the core reports into
/// state the panes can show. What a prime asks of a worker once the two are
/// allied belongs to the two roles, <see cref="AlliancePrime"/> and
/// <see cref="AllianceWorker"/>, which get each link from here.
/// </summary>
internal sealed class AllianceCenter
{
    public static AllianceCenter Shared { get; } = new();

    /// <summary>The worker's port: 8867, which spells UTOP on a phone's keys.</summary>
    public static int Port =>
        int.TryParse(Environment.GetEnvironmentVariable("UTOPIA_ALLIANCE_PORT"), out var port) ? port : 8867;

    /// <summary>
    /// A worker's link to its prime goes by this name; a prime's links go by
    /// the ids of its workers.
    /// </summary>
    public const string PrimeId = "prime";

    /// <summary>Saved with the rest of the app's state on every change.</summary>
    public AllianceState State => AppState.Shared.File.Alliance;
    public bool Listening { get; private set; }
    /// <summary>Worker ids; <see cref="PrimeId"/> on a worker.</summary>
    public HashSet<string> Connected { get; } = [];
    public AllianceRequest? Request { get; private set; }
    /// <summary>The last failure, in words.</summary>
    public string? Problem { get; private set; }
    /// <summary>The address being called for the first time, until it answers.</summary>
    public string? Calling { get; private set; }
    public AllianceFormed? Formed { get; private set; }

    /// <summary>Something the panes show has changed.</summary>
    public event Action? Changed;

    /// <summary>
    /// A request from the other side of an allied link that is not a ping:
    /// the link's name, the method, its parameters, and a reply to call once.
    /// </summary>
    public Action<string, string, JsonNode?, Action<JsonNode?, RpcFailure?>>? Requests;

    private abstract record Call
    {
        /// <summary>To a worker this prime knows, by its id.</summary>
        public sealed record Known(string Id) : Call;
        /// <summary>To an address the owner typed, to form an alliance.</summary>
        public sealed record Forming(string Address) : Call;
    }

    private sealed record Linked(int Link);

    private readonly Dictionary<int, Call> calls = [];
    /// <summary>The request the owner of this worker has allowed, until it is allied.</summary>
    private int? allowed;
    /// <summary>What the core reported about a call before its number was known here.</summary>
    private readonly Dictionary<int, List<JsonObject>> early = [];
    /// <summary>The workers a call is on its way to.</summary>
    private readonly HashSet<string> trying = [];
    private readonly Dictionary<string, (int Link, RpcPeer Peer)> links = [];
    /// <summary>When each link last answered a ping, by the clock that does not jump when the time is set.</summary>
    private readonly Dictionary<string, long> heard = [];
    private readonly List<Action<string, string, JsonNode?>> notifiedHandlers = [];
    private readonly List<Func<JsonObject>> dumpParts = [];
    private readonly List<Action<string, RpcPeer>> alliedHandlers = [];
    private readonly List<Action<string>> lostHandlers = [];
    private DispatcherTimer? timer;

    private AllianceCenter() { }

    private void DidChange()
    {
        Changed?.Invoke();
        Notices.PostAllianceChanged();
    }

    /// <summary>Changes what this copy remembers about its alliance, and saves it. The roles keep counterparts, runs and the instruction here.</summary>
    public void Update(Action<AllianceState> change)
    {
        change(State);
        AppState.Shared.Save();
        DidChange();
    }

    private void SetProblem(string? words)
    {
        Problem = words;
        DidChange();
    }

    // ----- Starting -----

    /// <summary>
    /// Called once at launch: opens the port if this copy accepts an
    /// alliance, and calls every worker it knows.
    /// </summary>
    public void Start()
    {
        if (timer is not null) return;
        Transport.Install();
        Transport.OnAllianceEvent = Handle;
        if (State.Accepting) Listen();
        foreach (var worker in State.Workers.ToList()) CallWorker(worker);
        timer = Ui.Every(30, Upkeep);
    }

    /// <summary>What this copy tells the other about itself.</summary>
    private static JsonObject Hello => new()
    {
        ["name"] = Environment.MachineName is { Length: > 0 } name ? name : "A PC",
        ["system"] = "Windows",
        ["version"] = AppVersion.Current.Version,
    };

    private (string Private, string Public)? Identity()
    {
        try { return AllianceKeys.Identity(); }
        catch (AllianceKeyProblem error)
        {
            SetProblem(error.Message);
            return null;
        }
    }

    /// <summary>Text from another machine is shown as plain words, and not much of it.</summary>
    public static string Plain(JsonNode? value, string fallback = "", int limit = 80)
    {
        if (value.AsStr() is not { } text) return fallback;
        var kept = new string([.. text.Where(c => !char.IsControl(c) && c is not ('\u2028' or '\u2029'))]);
        if (kept.Length > limit) kept = kept[..limit];
        kept = kept.Trim();
        return kept.Length == 0 ? fallback : kept;
    }

    // ----- Every half minute -----

    private void Upkeep()
    {
        if (State.Accepting && !Listening) Listen();
        var now = Environment.TickCount64;
        foreach (var (id, entry) in links.ToList())
        {
            if (now - heard.GetValueOrDefault(id, now) > 60_000)
            {
                Drop(id);
                continue;
            }
            entry.Peer.Request(AllianceMethod.Ping, null, (_, failure) =>
            {
                if (failure is null) heard[id] = Environment.TickCount64;
            });
        }
        foreach (var worker in State.Workers.ToList()) CallWorker(worker);
    }

    // ----- A worker's port -----

    private void Listen()
    {
        if (Listening || Identity() is not { } me) return;
        var asked = new JsonObject { ["port"] = Port, ["private"] = me.Private, ["hello"] = Hello };
        if (State.Prime is { } prime) asked["prime"] = prime.Key;
        try
        {
            Core.CallNode("alliance.listen", asked);
            Listening = true;
            DidChange();
        }
        catch (CoreFailure error)
        {
            SetProblem($"This PC cannot accept an alliance: {error.Message}.");
        }
    }

    private void Unlisten()
    {
        Transport.Settle();
        try { Core.CallNode("alliance.unlisten"); }
        catch (CoreFailure) { }
        Listening = false;
        if (Request?.Incoming == true) Request = null;
        DidChange();
    }

    /// <summary>The switch "Accept an alliance". Off until the owner turns it on.</summary>
    public void SetAccepting(bool on)
    {
        if (on)
        {
            if (State.Workers.Count > 0)
            {
                SetProblem("This PC is a prime. Remove its workers before it accepts an alliance.");
                return;
            }
            Problem = null;
            Update(state => state.Accepting = true);
            Listen();
        }
        else
        {
            Update(state => state.Accepting = false);
            Unlisten();
        }
    }

    /// <summary>A worker forgets its prime. What runs for the prime is left running.</summary>
    public void Leave()
    {
        Drop(PrimeId);
        Update(state =>
        {
            state.Prime = null;
            state.Hosted = [];
        });
        // The port is opened afresh, so that it too forgets the prime.
        if (Listening)
        {
            Unlisten();
            if (State.Accepting) Listen();
        }
    }

    // ----- A prime's workers -----

    /// <summary>
    /// Calls a machine the owner named, to form an alliance with it. Its
    /// code comes on show when it answers.
    /// </summary>
    public void AddWorker(string given)
    {
        var address = given.Trim();
        if (address.Length == 0 || Request is not null || Calling is not null) return;
        if (State.Accepting || State.Prime is not null)
        {
            SetProblem("This PC is a worker. Leave its alliance before it takes a worker of its own.");
            return;
        }
        if (Identity() is not { } me) return;
        Problem = null;
        Calling = address;
        DidChange();
        var asked = new JsonObject { ["host"] = address, ["port"] = Port, ["private"] = me.Private, ["hello"] = Hello };
        Core.Async<Linked>("alliance.connect", asked, (linked, _) =>
        {
            if (linked is not null)
            {
                Register(linked.Link, new Call.Forming(address));
            }
            else
            {
                Calling = null;
                SetProblem($"{address} is not reachable.");
            }
        });
    }

    private void CallWorker(WorkerRecord worker)
    {
        if (links.ContainsKey(worker.Id) || trying.Contains(worker.Id) || Identity() is not { } me) return;
        trying.Add(worker.Id);
        var asked = new JsonObject
        {
            ["host"] = worker.Address, ["port"] = Port, ["private"] = me.Private, ["hello"] = Hello, ["worker"] = worker.Key,
        };
        var id = worker.Id;
        Core.Async<Linked>("alliance.connect", asked, (linked, _) =>
        {
            if (linked is not null)
            {
                Register(linked.Link, new Call.Known(id));
                return;
            }
            trying.Remove(id);
            if (State.Workers.FirstOrDefault(other => other.Id == id) is { } still) SetProblem($"{still.Name} is not reachable.");
        });
    }

    private void Register(int link, Call call)
    {
        calls[link] = call;
        if (!early.Remove(link, out var kept)) return;
        foreach (var message in kept) Handle(message);
    }

    /// <summary>
    /// The owner's answer to the request on show: Allow or Refuse on the
    /// worker, Cancel (<paramref name="allow"/> false) on the prime.
    /// </summary>
    public void Answer(bool allow)
    {
        if (Request is not { } request) return;
        if (request.Incoming)
        {
            var taken = false;
            try { taken = Core.CallNode("alliance.allow", new { link = request.Link, allow }).AsFlag() ?? false; }
            catch (CoreFailure) { }
            // Once allowed, the request stays on show until the core says the two are allied.
            if (allow && taken) allowed = request.Link;
            if (!allow || !taken) Request = null;
        }
        else if (!allow)
        {
            calls.Remove(request.Link);
            Close(request.Link);
            Request = null;
            Calling = null;
        }
        DidChange();
    }

    public void SetAddress(string given, string workerId)
    {
        var address = given.Trim();
        if (address.Length == 0 || State.Workers.FirstOrDefault(other => other.Id == workerId) is not { } worker || worker.Address == address) return;
        Update(_ => worker.Address = address);
        if (!links.ContainsKey(workerId)) CallWorker(worker);
    }

    public void RemoveWorker(string id)
    {
        Drop(id);
        trying.Remove(id);
        if (Formed?.Worker == id) Formed = null;
        Update(state =>
        {
            state.Counterparts.RemoveAll(counterpart => counterpart.Worker == id);
            state.Workers.RemoveAll(worker => worker.Id == id);
        });
        if (State.Workers.Count == 0) SetProblem(null);
    }

    // ----- What the core reports -----

    private static void Close(int link)
    {
        Transport.Settle();
        try { Core.CallNode("alliance.close", new { link }); }
        catch (CoreFailure) { }
    }

    private void Handle(JsonObject message)
    {
        if (message.Int("link") is not { } link || message.Str("event") is not { } name) return;
        var mine = message.Str("side") == "prime";
        if (mine && !calls.ContainsKey(link))
        {
            // A call's events can arrive before "alliance.connect" has come
            // back with its number. They are kept until it has.
            if (early.Count < 32)
            {
                if (!early.TryGetValue(link, out var kept)) early[link] = kept = [];
                kept.Add((JsonObject)message.DeepClone());
            }
            return;
        }
        var hello = message.Obj("hello") ?? [];
        var who = Plain(hello["name"], "Another machine");
        var key = Plain(message["key"]);
        switch (name, mine)
        {
            case ("code", _):
                Calling = null;
                Request = new AllianceRequest(link, Plain(message["code"]), who, Incoming: !mine);
                DidChange();
                break;
            case ("allied", true):
                AlliedToWorker(link, key, who, hello, Request?.Link == link ? Request.Code : null);
                break;
            case ("allied", false):
                AlliedToPrime(link, key, who);
                break;
            case ("refused", true):
                Refused(link, message.Str("reason") ?? "closed");
                break;
            case ("gone", false):
                if (Request?.Link == link)
                {
                    Request = null;
                    DidChange();
                }
                break;
            case ("locked", false):
                SetProblem("Three requests to form an alliance did not finish, so this PC takes no more. "
                    + "Switch “Accept an alliance” off and on to take requests again.");
                break;
        }
    }

    private void AlliedToWorker(int link, string key, string name, JsonObject hello, string? code)
    {
        if (!calls.Remove(link, out var call)) return;
        var system = Plain(hello["system"], "unknown", 24);
        var version = Plain(hello["version"], "?", 24);
        string id;
        switch (call)
        {
            case Call.Known known:
                trying.Remove(known.Id);
                // It may have been removed while the call was on its way.
                if (State.Workers.All(worker => worker.Id != known.Id))
                {
                    Close(link);
                    return;
                }
                id = known.Id;
                break;
            case Call.Forming forming:
                Calling = null;
                if (Request?.Link == link) Request = null;
                // A worker formed with before keeps its place and its counterparts.
                id = State.Workers.FirstOrDefault(worker => worker.Key == key)?.Id ?? Guid.NewGuid().ToString().ToUpperInvariant();
                Update(state =>
                {
                    if (state.Workers.FirstOrDefault(worker => worker.Id == id) is { } existing) existing.Address = forming.Address;
                    else state.Workers.Add(new WorkerRecord { Id = id, Name = name, Address = forming.Address, Key = key, System = system, Version = version });
                });
                break;
            default:
                return;
        }
        Update(state =>
        {
            if (state.Workers.FirstOrDefault(worker => worker.Id == id) is not { } worker) return;
            worker.Name = name;
            worker.System = system;
            worker.Version = version;
        });
        Problem = null;
        if (code is not null) Formed = new AllianceFormed(id, code);
        Establish(id, link);
    }

    /// <summary>The owner has checked the number beside the new worker.</summary>
    public void DismissFormed()
    {
        Formed = null;
        DidChange();
    }

    private void AlliedToPrime(int link, string key, string name)
    {
        if (Request?.Link == link) Request = null;
        var byOwner = allowed == link;
        if (byOwner) allowed = null;
        // The core lets nobody through but the prime, or the one the owner
        // has just allowed. This is the same rule, checked again here.
        if (!WorkerRules.TakesPrime(key, State.Prime?.Key, byOwner))
        {
            Close(link);
            DidChange();
            return;
        }
        Update(state => state.Prime = new PrimeRecord { Name = name, Key = key });
        Problem = null;
        Establish(PrimeId, link);
    }

    private void Refused(int link, string reason)
    {
        if (!calls.Remove(link, out var call)) return;
        if (Request?.Link == link) Request = null;
        switch (call)
        {
            case Call.Forming:
                Calling = null;
                SetProblem(WordsForRefusal(reason));
                break;
            case Call.Known known:
                trying.Remove(known.Id);
                if (State.Workers.FirstOrDefault(worker => worker.Id == known.Id) is not { } worker)
                {
                    DidChange();
                    return;
                }
                SetProblem(reason == "closed"
                    ? $"{worker.Name} did not answer as this PC's worker. Utopia keeps trying. If it has left the alliance, choose Add a Worker… and name it again."
                    : WordsForRefusal(reason));
                break;
        }
    }

    public static string WordsForRefusal(string reason) => reason switch
    {
        "refused" => "That machine refused.",
        "expired" => "Nobody allowed the request in time. Choose Add a Worker… to ask again.",
        "other-worker" => "That is not the worker this alliance was formed with.",
        "allied-already" => "That worker is already in an alliance with this PC. Choose Leave the Alliance there, then add it again.",
        _ => "That machine did not accept. If it already has a prime, choose Leave the Alliance there first.",
    };

    // ----- Allied links -----

    private void Establish(string id, int link)
    {
        // A newer link to the same machine takes the place of an older one.
        Drop(id);
        var peer = new RpcPeer(Transport.Adopt(link));
        links[id] = (link, peer);
        heard[id] = Environment.TickCount64;
        peer.Transport.OnExit = _ => Lost(id, link);
        peer.OnRequest = (method, parameters, reply) =>
        {
            if (method == AllianceMethod.Ping) reply(new JsonObject(), null);
            else if (Requests is { } requests) requests(id, method, parameters, reply);
            else reply(null, new RpcFailure(-32601, $"{method} is not something this copy answers"));
        };
        peer.OnNotification = (method, parameters) =>
        {
            foreach (var handler in notifiedHandlers.ToList()) handler(id, method, parameters);
        };
        Connected.Add(id);
        foreach (var handler in alliedHandlers.ToList()) handler(id, peer);
        DidChange();
    }

    private void Lost(string id, int link)
    {
        if (!links.TryGetValue(id, out var entry) || entry.Link != link) return;
        links.Remove(id);
        heard.Remove(id);
        Connected.Remove(id);
        entry.Peer.FailAll("The other machine is not connected.");
        foreach (var handler in lostHandlers.ToList()) handler(id);
        DidChange();
    }

    /// <summary>Ends the link to one machine from this side.</summary>
    private void Drop(string id)
    {
        if (!links.TryGetValue(id, out var entry)) return;
        entry.Peer.Transport.Stop();
        Lost(id, entry.Link);
    }

    /// <summary>The allied link to a worker (by its id) or to the prime (<see cref="PrimeId"/>).</summary>
    public RpcPeer? Peer(string id) => links.TryGetValue(id, out var entry) ? entry.Peer : null;

    /// <summary>Adds something to do whenever a link becomes allied.</summary>
    public void WhenAllied(Action<string, RpcPeer> handler) => alliedHandlers.Add(handler);

    /// <summary>
    /// Adds something to do with what the other side of a link says without
    /// asking: the link's name, the method and its parameters.
    /// </summary>
    public void WhenNotified(Action<string, string, JsonNode?> handler) => notifiedHandlers.Add(handler);

    /// <summary>Adds a part to <see cref="Dump"/>, for a role to say where it stands.</summary>
    public void AddToDump(Func<JsonObject> part) => dumpParts.Add(part);

    /// <summary>Adds something to do whenever an allied link is lost.</summary>
    public void WhenLost(Action<string> handler) => lostHandlers.Add(handler);

    // ----- For checks -----

    private string RoleName => State.Role switch
    {
        AllianceRole.Prime => "prime",
        AllianceRole.Worker => "worker",
        _ => "none",
    };

    /// <summary>
    /// Where this copy stands, for <c>alliance:dump</c>. A part that does not
    /// apply is left out.
    /// </summary>
    public JsonObject Dump()
    {
        var dump = new JsonObject
        {
            ["role"] = RoleName,
            ["accepting"] = State.Accepting,
            ["listening"] = Listening,
            ["workers"] = JsonX.List(State.Workers.Select(worker => (JsonNode?)new JsonObject
            {
                ["name"] = worker.Name, ["address"] = worker.Address, ["connected"] = Connected.Contains(worker.Id),
                ["system"] = worker.System, ["version"] = worker.Version,
            })),
        };
        if (Request is not null) dump["code"] = Request.Code;
        if (Formed is not null) dump["formed"] = new JsonObject { ["code"] = Formed.Code };
        if (Problem is not null) dump["problem"] = Problem;
        if (State.Prime is { } prime) dump["prime"] = new JsonObject { ["name"] = prime.Name, ["connected"] = Connected.Contains(PrimeId) };
        foreach (var part in dumpParts)
        {
            foreach (var (key, value) in part().ToList()) dump[key] = value.Copy();
        }
        return dump;
    }
}

/// <summary>
/// Tells the owner that something happened to a port: a run started, needs
/// them, left a draft or stopped. It is said in the status bar, and the
/// app's button on the taskbar flashes when the app is not in front.
/// </summary>
internal static class AllianceNotices
{
    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindowEx(ref FLASHWINFO info);

    /// <summary>Where a notice is said: the main window's status bar. Set once the window exists.</summary>
    public static Action<string>? Say;

    public static void Post(string title, string body)
    {
        Log.Info($"alliance: {body}");
        // A scripted run only notes it.
        if (Environment.GetEnvironmentVariable("UTOPIA_RUN") is not null) return;
        Say?.Invoke($"{title}: {body}");
        if (Application.Current?.MainWindow is not { IsActive: false, IsVisible: true } window) return;
        const uint FLASHW_ALL = 3, FLASHW_TIMERNOFG = 12;
        var info = new FLASHWINFO { hwnd = new WindowInteropHelper(window).Handle, dwFlags = FLASHW_ALL | FLASHW_TIMERNOFG, uCount = 3 };
        info.cbSize = (uint)Marshal.SizeOf(info);
        FlashWindowEx(ref info);
    }
}
