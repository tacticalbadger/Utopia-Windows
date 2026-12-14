using System.Windows.Threading;

namespace Utopia.Alliance;

/// <summary>
/// The prime's role: which workspace goes with which folder on which worker,
/// and Claude Code in those folders, shown here in the pane "Claude on
/// &lt;worker&gt;". It asks a worker only what <see cref="AllianceMethod"/> names.
/// </summary>
internal sealed class AlliancePrime
{
    public static AlliancePrime Shared { get; } = new();

    private sealed class Held(RemoteClaudePane pane, string worker = "")
    {
        private readonly WeakReference<RemoteClaudePane> pane = new(pane);
        public string Worker { get; } = worker;
        public RemoteClaudePane? Pane => pane.TryGetTarget(out var target) ? target : null;
    }

    /// <summary>
    /// The pane "Claude on &lt;worker&gt;" of each workspace that has one, by
    /// the workspace's folder.
    /// </summary>
    private readonly Dictionary<string, Held> panes = new(Paths.Comparer);
    /// <summary>Which pane shows which terminal, and whose terminal it is.</summary>
    private readonly Dictionary<string, Held> routes = [];

    /// <summary>Where each workspace's port stands, by the workspace's folder.</summary>
    public Dictionary<string, Standing> Standings { get; private set; } = new(Paths.Comparer);

    /// <summary>What was last read about one counterpart's two repositories.</summary>
    /// <param name="LeadRepository">The prime workspace's own repository on GitHub, if its origin is one.</param>
    private sealed record Reading(string Workspace, string Worker, string Path, string? LeadRepository,
        (List<Release>? Releases, string? Error)? Lead, (List<Release>? Releases, string? Error)? Port);

    private Dictionary<string, Reading> readings = new(Paths.Comparer);
    private bool checking;
    private bool checkAgain;
    private DispatcherTimer? checkTimer;
    private DispatcherTimer? soon;
    /// <summary>What each worker last said it is running, since launch.</summary>
    private readonly Dictionary<string, List<RemoteTerminal>> seen = [];
    /// <summary>The workspaces whose run is being started this moment.</summary>
    private readonly HashSet<string> starting = new(Paths.Comparer);
    /// <summary>What the owner was told, newest last.</summary>
    public List<string> NoticesSaid { get; } = [];
    /// <summary>
    /// Counterparts a worker would not take when it was last told of them,
    /// by workspace, with the worker's reason.
    /// </summary>
    private readonly Dictionary<string, string> declined = new(Paths.Comparer);
    /// <summary>
    /// Shows a workspace's pane "Claude on &lt;worker&gt;" if the workspace is
    /// open in this window, without taking the keyboard. Set by the window.
    /// </summary>
    public Func<string, RemoteClaudePane?>? PaneOpener;

    /// <summary>Something the Alliance pane shows has changed.</summary>
    public event Action? Changed;

    private AlliancePrime() { }

    private static AllianceCenter Center => AllianceCenter.Shared;

    public void Start()
    {
        var alliance = Center;
        alliance.WhenNotified((link, method, parameters) =>
        {
            if (link == AllianceCenter.PrimeId || parameters.Str("terminal") is not { } terminal) return;
            if (method == AllianceMethod.TerminalEnded && seen.TryGetValue(link, out var listed) && listed.Any(entry => entry.Terminal == terminal))
            {
                // A run may just have ended: its port is looked at again.
                CheckNow();
            }
            // Only the worker whose terminal it is may speak for it.
            if (!routes.TryGetValue(terminal, out var route) || route.Worker != link) return;
            switch (method)
            {
                case AllianceMethod.TerminalData:
                    if (route.Pane is not { } pane || pane.Showing != RemoteShowing.Attached(terminal) || parameters.Str("data") is not { } encoded) return;
                    try { pane.Feed(Convert.FromBase64String(encoded)); }
                    catch (FormatException) { }
                    break;
                case AllianceMethod.TerminalEnded:
                    routes.Remove(terminal);
                    if (route.Pane is { } ended && ended.Showing == RemoteShowing.Attached(terminal)) ended.Ended(parameters.Int("code"));
                    break;
            }
        });
        alliance.WhenAllied((link, _) =>
        {
            if (link == AllianceCenter.PrimeId) return;
            Reassert(link);
            RefreshPanes(link);
            CheckNow();
        });
        alliance.WhenLost(link =>
        {
            if (link == AllianceCenter.PrimeId) return;
            foreach (var terminal in routes.Where(route => route.Value.Worker == link).Select(route => route.Key).ToList()) routes.Remove(terminal);
            RefreshPanes(link);
        });
        alliance.AddToDump(() => new JsonObject
        {
            ["counterparts"] = JsonX.List(Center.State.Counterparts.Select(counterpart => (JsonNode?)Described(counterpart))),
            ["runs"] = JsonX.List(Center.State.Runs.Select(run =>
            {
                var entry = new JsonObject { ["workspace"] = run.Workspace, ["version"] = run.Version };
                if (run.Terminal is not null) entry["terminal"] = run.Terminal;
                return (JsonNode?)entry;
            })),
            ["notices"] = JsonX.List(NoticesSaid),
        });
        // The programs that give the sign-in to GitHub are found on the PATH,
        // which is known a moment after launch.
        Shell.WhenReady(CheckNow);
        checkTimer = Ui.Every(900, CheckNow);
    }

    private JsonObject Described(CounterpartRecord counterpart)
    {
        var entry = new JsonObject { ["workspace"] = counterpart.Workspace, ["path"] = counterpart.Path, ["byItself"] = counterpart.ByItself };
        if (counterpart.Repository is not null) entry["repository"] = counterpart.Repository;
        if (Standings.TryGetValue(counterpart.Workspace, out var standing))
        {
            entry["standing"] = standing.Name;
            entry["standingText"] = TextOf(standing, counterpart);
            if (standing.Kind == StandingKind.Unknown) entry["why"] = standing.Reason;
        }
        return entry;
    }

    // ----- Where a port stands -----

    /// <summary>Reads the releases of every counterpart's two repositories again.</summary>
    public void CheckNow()
    {
        if (checking)
        {
            checkAgain = true;
            return;
        }
        var counterparts = Center.State.Counterparts.Select(c => (c.Workspace, c.Worker, c.Path, c.Repository)).ToList();
        if (counterparts.Count == 0)
        {
            readings = new Dictionary<string, Reading>(Paths.Comparer);
            Settle();
            return;
        }
        checking = true;
        soon?.Stop();
        soon = null;
        Core.Background(() =>
        {
            // A repository that several counterparts share is read once.
            var lists = new Dictionary<string, (List<Release>?, string?)>();
            (List<Release>?, string?) ReleasesOf(string repository)
            {
                if (lists.TryGetValue(repository, out var known)) return known;
                var read = GitHubReleases.Read(repository);
                lists[repository] = read;
                return read;
            }
            var found = new Dictionary<string, Reading>(Paths.Comparer);
            foreach (var counterpart in counterparts)
            {
                // The lead's repository is this workspace's origin, read as a worker reads its own.
                var origin = Git.RunSync(counterpart.Workspace, "remote", "get-url", "origin");
                var lead = origin.Ok ? RunRules.RepositoryFromRemote(origin.Out) : null;
                found[counterpart.Workspace] = new Reading(counterpart.Workspace, counterpart.Worker, counterpart.Path, lead,
                    lead is null ? null : ReleasesOf(lead), counterpart.Repository is null ? null : ReleasesOf(counterpart.Repository));
            }
            Ui.Post(() =>
            {
                readings = found;
                AskWorkers(() =>
                {
                    checking = false;
                    Settle();
                    Decide();
                    if (!checkAgain) return;
                    checkAgain = false;
                    CheckNow();
                });
            });
        });
    }

    /// <summary>Works out every standing from what was last read, and says so.</summary>
    private void Settle()
    {
        var next = new Dictionary<string, Standing>(Paths.Comparer);
        foreach (var counterpart in Center.State.Counterparts.ToList())
        {
            // What was read about a counterpart that has since changed does not count.
            if (!readings.TryGetValue(counterpart.Workspace, out var reading) || reading.Path != counterpart.Path || reading.Worker != counterpart.Worker) continue;
            if (declined.TryGetValue(counterpart.Workspace, out var why))
            {
                var on = Worker(counterpart.Worker)?.Name ?? "The worker";
                next[counterpart.Workspace] = Standing.Unknown($"{on} no longer has this counterpart. {why} Choose the counterpart again.");
                continue;
            }
            var run = LeadVersion(reading) is { } version ? RunOf(counterpart, version.Text) : null;
            next[counterpart.Workspace] = StandingFrom(reading, run);
        }
        var before = Standings;
        Standings = next;
        foreach (var counterpart in Center.State.Counterparts.ToList())
        {
            if (next.TryGetValue(counterpart.Workspace, out var now)) Tell(now, before.GetValueOrDefault(counterpart.Workspace), counterpart);
        }
        // A run that is being worked on is looked at every minute.
        if (soon is null && next.Values.Any(standing => standing.Kind == StandingKind.Working))
        {
            soon = Ui.After(60, () =>
            {
                soon = null;
                CheckNow();
            });
        }
        Changed?.Invoke();
        Notices.PostAllianceChanged();
    }

    private static PortVersion? LeadVersion(Reading reading) =>
        reading.Lead?.Releases is { } releases ? Release.Newest(releases) : null;

    /// <summary>
    /// The run that was started for a workspace and a version of its lead,
    /// as its worker last described it. Null if none was started, or if the
    /// worker has not been heard from since launch.
    /// </summary>
    private RunView? RunOf(CounterpartRecord counterpart, string version)
    {
        var record = Center.State.Runs.FirstOrDefault(run => Paths.Same(run.Workspace, counterpart.Workspace) && run.Version == version);
        if (record is null) return null;
        if (starting.Contains(counterpart.Workspace)) return new RunView(true, 0);
        if (!seen.TryGetValue(counterpart.Worker, out var listed)) return null;
        // A run whose terminal the worker no longer lists has ended.
        var terminal = listed.FirstOrDefault(entry => entry.Terminal == record.Terminal);
        return terminal is null ? new RunView(false, 0) : new RunView(terminal.Running, terminal.QuietSeconds);
    }

    /// <summary>Tells the owner what has become of a workspace's port, once.</summary>
    private void Tell(Standing now, Standing? was, CounterpartRecord counterpart)
    {
        var workspace = counterpart.Workspace;
        var newest = readings.TryGetValue(workspace, out var reading) ? LeadVersion(reading) : null;
        if (now.Kind == StandingKind.Level && newest is not null)
        {
            // Its runs for versions the lead has left behind are done with.
            var old = Center.State.Runs.Where(run => Paths.Same(run.Workspace, workspace)
                && (PortVersion.FromTag(run.Version) is not { } version || version.CompareTo(newest) < 0)).ToList();
            if (old.Count > 0) Center.Update(state => state.Runs.RemoveAll(old.Contains));
        }
        if (now.Kind is not (StandingKind.Working or StandingKind.NeedsYou or StandingKind.DraftWaiting or StandingKind.Stopped)) return;
        var record = Center.State.Runs.FirstOrDefault(run => Paths.Same(run.Workspace, workspace) && run.Version == newest?.Text);
        if (record is not null)
        {
            // A run of Utopia's remembers what was last said about it. So
            // what happened while Utopia was closed is said when it is
            // opened, and nothing is said twice.
            if (record.Announced == now.Name) return;
            Center.Update(_ => record.Announced = now.Name);
            Announce(now, counterpart);
        }
        else if (was is not null && was.Name != now.Name)
        {
            // No run of Utopia's (a draft made by hand, say): only what
            // changes while Utopia is open is news.
            Announce(now, counterpart);
        }
    }

    private void Announce(Standing standing, CounterpartRecord counterpart)
    {
        var name = Paths.Name(counterpart.Workspace);
        var record = Worker(counterpart.Worker);
        var on = record?.Name ?? "the worker";
        switch (standing.Kind)
        {
            case StandingKind.Working:
                var version = readings.TryGetValue(counterpart.Workspace, out var reading) ? LeadVersion(reading)?.Text : null;
                Post($"{name}: a port to {version ?? "the new version"} has started on {on}.");
                break;
            case StandingKind.NeedsYou:
                Post($"{name}: the port on {on} has been quiet for 30 minutes.");
                break;
            case StandingKind.DraftWaiting:
                var system = record is null ? "the worker" : Spoken(record.System);
                Post($"{name} {standing.Lead} for {system} is a draft on GitHub, waiting for you to publish it.");
                break;
            case StandingKind.Stopped:
                Post($"{name}: the port on {on} stopped without a draft.");
                break;
        }
    }

    private void Post(string words)
    {
        NoticesSaid.Add(words);
        if (NoticesSaid.Count > 50) NoticesSaid.RemoveRange(0, NoticesSaid.Count - 50);
        AllianceNotices.Post("Alliance", words);
    }

    // ----- Runs -----

    /// <summary>Asks every connected worker what it is running.</summary>
    private void AskWorkers(Action done)
    {
        var connected = Center.State.Workers.Select(worker => worker.Id).Where(id => Center.Peer(id) is not null).ToList();
        if (connected.Count == 0)
        {
            done();
            return;
        }
        var waiting = connected.Count;
        foreach (var id in connected)
        {
            Terminals(id, listed =>
            {
                if (listed is not null) seen[id] = listed;
                waiting--;
                if (waiting == 0) done();
            });
        }
    }

    /// <summary>
    /// After a look at every port: starts the runs that should start by
    /// themselves, one for a worker at the most.
    /// </summary>
    private void Decide()
    {
        var state = Center.State;
        foreach (var record in state.Workers.ToList())
        {
            if (Center.Peer(record.Id) is null || !seen.TryGetValue(record.Id, out var listed)) continue;
            var theirs = state.Counterparts.Where(counterpart => counterpart.Worker == record.Id).ToList();
            var busy = theirs.Any(counterpart => IsBeingWorkedOn(counterpart.Workspace));
            foreach (var counterpart in theirs)
            {
                if (!Standings.TryGetValue(counterpart.Workspace, out var standing) || !readings.TryGetValue(counterpart.Workspace, out var reading)
                    || LeadVersion(reading)?.Text is not { } version || reading.LeadRepository is not { } lead) continue;
                var question = new RunRules.Question(standing, counterpart.ByItself, WorkerConnected: true, WorkerBusy: busy,
                    PaneOpen: listed.Any(entry => entry.Path == counterpart.Path && entry.Running && !entry.IsRun),
                    AlreadyRan: state.Runs.Any(run => Paths.Same(run.Workspace, counterpart.Workspace) && run.Version == version));
                if (!RunRules.ShouldStart(question)) continue;
                BeginRun(counterpart, version, lead);
                break;
            }
        }
    }

    /// <summary>A run for this workspace is working, needs the owner, or is starting.</summary>
    private bool IsBeingWorkedOn(string workspace) =>
        starting.Contains(workspace) || (Standings.TryGetValue(workspace, out var standing) && standing.Kind is StandingKind.Working or StandingKind.NeedsYou);

    /// <summary>Starts a run by hand: "Start a Port Now" and "Run Again".</summary>
    public void StartRun(string workspace)
    {
        if (CounterpartOf(workspace) is not { } counterpart || Worker(counterpart.Worker) is not { } record || starting.Contains(workspace)) return;
        var name = Paths.Name(workspace);
        if (!readings.TryGetValue(workspace, out var reading) || reading.LeadRepository is not { } lead || LeadVersion(reading)?.Text is not { } version)
        {
            Post($"{name}: no run was started, because its releases on GitHub could not be read.");
            return;
        }
        if (!Standings.TryGetValue(workspace, out var standing) || standing.Kind is not (StandingKind.Behind or StandingKind.NeedsYou or StandingKind.Stopped))
        {
            Post($"{name}: no run was started, because the port is not behind.");
            return;
        }
        if (Center.Peer(record.Id) is null)
        {
            Post($"{name}: no run was started, because {record.Name} is not reachable.");
            return;
        }
        // One run at a time on a worker.
        var others = Center.State.Counterparts.Where(other => other.Worker == record.Id && !Paths.Same(other.Workspace, workspace));
        if (others.Any(other => IsBeingWorkedOn(other.Workspace)))
        {
            Post($"{name}: no run was started, because {record.Name} is busy with another port.");
            return;
        }
        BeginRun(counterpart, version, lead);
    }

    /// <summary>
    /// The run is recorded first, so that whatever happens next it is not
    /// started a second time by itself.
    /// </summary>
    private void BeginRun(CounterpartRecord counterpart, string version, string lead)
    {
        var workspace = counterpart.Workspace;
        Center.Update(state =>
        {
            state.Runs.RemoveAll(run => Paths.Same(run.Workspace, workspace) && run.Version == version);
            state.Runs.Add(new RunRecord { Workspace = workspace, Version = version, StartedAt = Paths.Now });
        });
        starting.Add(workspace);
        var written = Center.State.Instruction;
        var template = written.Trim().Length == 0 ? RunRules.DefaultInstruction : written;
        var instruction = RunRules.Instruction(template, lead, version);
        Launch(counterpart, instruction, attempt: 0, (terminal, failure) =>
        {
            starting.Remove(workspace);
            if (terminal is not null)
            {
                Center.Update(state =>
                {
                    if (state.Runs.FirstOrDefault(run => Paths.Same(run.Workspace, workspace) && run.Version == version) is { } run) run.Terminal = terminal;
                });
                // Known to be running before the worker is next asked.
                var listed = seen.GetValueOrDefault(counterpart.Worker, []).Where(entry => entry.Path != counterpart.Path).ToList();
                listed.Add(new RemoteTerminal(terminal, counterpart.Path, Running: true, IsRun: true, QuietSeconds: 0));
                seen[counterpart.Worker] = listed;
            }
            else
            {
                var on = Worker(counterpart.Worker)?.Name ?? "the worker";
                Post($"{Paths.Name(workspace)}: the port could not be started on {on}. {failure?.Message}");
            }
            Settle();
        });
    }

    /// <summary>
    /// Starts Claude Code with the instruction in the counterpart, once
    /// nothing else of a run's is going there. A run left from an earlier
    /// version is ended first; a session the owner started is left alone.
    /// </summary>
    private void Launch(CounterpartRecord counterpart, string instruction, int attempt, Action<string?, RpcFailure?> completion)
    {
        Terminals(counterpart.Worker, listed =>
        {
            if (listed is null)
            {
                completion(null, new RpcFailure(-1, "The worker did not answer."));
                return;
            }
            seen[counterpart.Worker] = listed;
            if (listed.FirstOrDefault(entry => entry.Path == counterpart.Path && entry.Running) is { } old)
            {
                if (!old.IsRun)
                {
                    completion(null, new RpcFailure(-1, "A session you started there is still going."));
                    return;
                }
                if (attempt >= 12)
                {
                    completion(null, new RpcFailure(-1, "The earlier run there did not end."));
                    return;
                }
                if (attempt == 0) Center.Peer(counterpart.Worker)?.Notify(AllianceMethod.TerminalEnd, new JsonObject { ["terminal"] = old.Terminal });
                Ui.After(0.5, () => Launch(counterpart, instruction, attempt + 1, completion));
                return;
            }
            var pane = PaneOpener?.Invoke(counterpart.Workspace) ?? PaneOf(counterpart.Workspace);
            Open(counterpart.Workspace, instruction, pane, completion);
        });
    }

    /// <summary>What a run is told. Nothing at all means the default.</summary>
    public void SetInstruction(string text) => Center.Update(state => state.Instruction = text);

    private static Standing StandingFrom(Reading reading, RunView? run)
    {
        if (reading.Lead is not { } lead) return Standing.Unknown("This workspace's origin is not a repository on GitHub.");
        if (reading.Port is not { } port) return Standing.Unknown("The counterpart's origin is not a repository on GitHub.");
        if (lead.Releases is null) return Standing.Unknown(lead.Error ?? "The lead's releases could not be read.");
        if (port.Releases is null) return Standing.Unknown(port.Error ?? "The port's releases could not be read.");
        return Standing.Of(lead.Releases, port.Releases, run);
    }

    /// <summary>A system as a person names it.</summary>
    public static string Spoken(string system) => system == "macOS" ? "Mac" : system;

    /// <summary>The words for a standing: "Mac 0.6.0, Windows 0.6.1: behind".</summary>
    public string TextOf(Standing standing, CounterpartRecord counterpart)
    {
        var system = Worker(counterpart.Worker) is { } worker ? Spoken(worker.System) : "The port";
        return standing.Text(system, "Windows");
    }

    /// <summary>What the status bar says about a workspace's port, if it has one.</summary>
    public StatusSegment? StatusSegment(string workspace, Action onClick)
    {
        if (CounterpartOf(workspace) is not { } counterpart || !Standings.TryGetValue(workspace, out var standing)) return null;
        return new StatusSegment(TextOf(standing, counterpart), Icons.Link, onClick);
    }

    // ----- Counterparts -----

    public CounterpartRecord? CounterpartOf(string workspace) =>
        Center.State.Counterparts.FirstOrDefault(counterpart => Paths.Same(counterpart.Workspace, workspace));

    public WorkerRecord? Worker(string id) => Center.State.Workers.FirstOrDefault(worker => worker.Id == id);

    /// <summary>The name of the worker a workspace's counterpart is on.</summary>
    public string? WorkerNameOf(string workspace) => CounterpartOf(workspace) is { } counterpart ? Worker(counterpart.Worker)?.Name : null;

    /// <summary>The folders a worker would let this prime make counterparts, or the reason they could not be had.</summary>
    public void RemoteWorkspaces(string worker, Action<List<RemoteWorkspace>?, string?> completion)
    {
        if (Center.Peer(worker) is not { } peer)
        {
            completion(null, "That worker is not connected.");
            return;
        }
        peer.Request(AllianceMethod.Workspaces, null, (value, failure) =>
        {
            if (failure is not null)
            {
                completion(null, failure.Message);
                return;
            }
            completion([.. value.Arr("workspaces").Objects().Select(entry => AllianceJson.From<RemoteWorkspace>(entry))
                .Where(entry => entry is { Name: not null, Path: not null }).Select(entry => entry!)], null);
        });
    }

    /// <summary>
    /// Makes a folder on a worker the counterpart of a workspace here: the
    /// worker is asked for the folder's repository, then to keep the folder
    /// as a counterpart, and only then is it kept here. The completion gets
    /// what went wrong, in words, or null.
    /// </summary>
    public void SetCounterpart(string workspace, string worker, RemoteWorkspace remote, Action<string?>? completion = null)
    {
        if (Center.Peer(worker) is not { } peer)
        {
            completion?.Invoke("That worker is not connected.");
            return;
        }
        if (Center.State.Counterparts.FirstOrDefault(other => other.Worker == worker && other.Path == remote.Path && !Paths.Same(other.Workspace, workspace)) is { } taken)
        {
            completion?.Invoke($"That folder is already the counterpart of {Paths.Name(taken.Workspace)}.");
            return;
        }
        peer.Request(AllianceMethod.Repository, new JsonObject { ["path"] = remote.Path }, (answer, failure) =>
        {
            if (failure is not null)
            {
                completion?.Invoke(failure.Message);
                return;
            }
            // The name goes into requests to GitHub, so it is checked here
            // whatever the worker says.
            var repository = answer.Str("repository") is { } named && RunRules.IsRepository(named) ? named : null;
            peer.Request(AllianceMethod.CounterpartSet, new JsonObject { ["path"] = remote.Path }, (_, refused) =>
            {
                if (refused is not null)
                {
                    completion?.Invoke(refused.Message);
                    return;
                }
                // A workspace has one counterpart; the one it had gives way.
                if (CounterpartOf(workspace) is { } old && (old.Worker != worker || old.Path != remote.Path))
                {
                    Center.Peer(old.Worker)?.Notify(AllianceMethod.CounterpartClear, new JsonObject { ["path"] = old.Path });
                }
                var name = AllianceCenter.Plain(JsonValue.Create(remote.Name), RemoteName(remote.Path));
                Center.Update(state =>
                {
                    // Choosing the folder it already has changes nothing but
                    // what the worker calls it: its switch and its runs stay.
                    if (state.Counterparts.FirstOrDefault(c => Paths.Same(c.Workspace, workspace) && c.Worker == worker && c.Path == remote.Path) is { } same)
                    {
                        same.Name = name;
                        same.Repository = repository;
                        return;
                    }
                    state.Counterparts.RemoveAll(c => Paths.Same(c.Workspace, workspace));
                    state.Runs.RemoveAll(run => Paths.Same(run.Workspace, workspace));
                    state.Counterparts.Add(new CounterpartRecord { Workspace = workspace, Worker = worker, Path = remote.Path, Name = name, Repository = repository });
                });
                CounterpartChanged(workspace);
                completion?.Invoke(null);
            });
        });
    }

    /// <summary>The last part of a path on a worker, whichever system the worker is.</summary>
    public static string RemoteName(string path) => Paths.Name(path);

    public void ClearCounterpart(string workspace)
    {
        if (CounterpartOf(workspace) is not { } old) return;
        Center.Peer(old.Worker)?.Notify(AllianceMethod.CounterpartClear, new JsonObject { ["path"] = old.Path });
        Center.Update(state =>
        {
            state.Counterparts.RemoveAll(c => Paths.Same(c.Workspace, workspace));
            state.Runs.RemoveAll(run => Paths.Same(run.Workspace, workspace));
        });
        CounterpartChanged(workspace);
    }

    public void SetByItself(bool on, string workspace)
    {
        Center.Update(_ =>
        {
            if (CounterpartOf(workspace) is { } counterpart) counterpart.ByItself = on;
        });
        CounterpartChanged(workspace);
    }

    /// <summary>Forgets a worker, telling it first that its counterparts are no more.</summary>
    public void RemoveWorker(string id)
    {
        var theirs = Center.State.Counterparts.Where(counterpart => counterpart.Worker == id).ToList();
        foreach (var counterpart in theirs) Center.Peer(id)?.Notify(AllianceMethod.CounterpartClear, new JsonObject { ["path"] = counterpart.Path });
        Center.RemoveWorker(id);
        foreach (var counterpart in theirs) CounterpartChanged(counterpart.Workspace);
    }

    /// <summary>
    /// Tells a worker that has just connected which of its folders are this
    /// prime's counterparts. It usually knows. One that left the alliance and
    /// was added again has forgotten them, and without this every one of
    /// them would be refused from then on.
    /// </summary>
    private void Reassert(string id)
    {
        if (Center.Peer(id) is not { } peer) return;
        foreach (var counterpart in Center.State.Counterparts.Where(counterpart => counterpart.Worker == id).ToList())
        {
            var workspace = counterpart.Workspace;
            peer.Request(AllianceMethod.CounterpartSet, new JsonObject { ["path"] = counterpart.Path }, (_, failure) =>
            {
                if (failure is null)
                {
                    declined.Remove(workspace);
                }
                else
                {
                    // Only the worker's own "no" counts, not a link that was lost meanwhile.
                    if (failure.Code != -32000) return;
                    declined[workspace] = AllianceCenter.Plain(JsonValue.Create(failure.Message), "It gave no reason.", 200);
                }
                Settle();
            });
        }
    }

    /// <summary>A workspace's counterpart is not what it was: its pane looks again.</summary>
    private void CounterpartChanged(string workspace)
    {
        declined.Remove(workspace);
        Settle();
        CheckNow();
        if (PaneOf(workspace) is not { } pane) return;
        Unroute(pane);
        if (pane.Showing != RemoteShowing.Nothing) Attach(workspace, pane);
    }

    // ----- The pane "Claude on <worker>" -----

    private void Unroute(RemoteClaudePane pane)
    {
        foreach (var terminal in routes.Where(route => ReferenceEquals(route.Value.Pane, pane)).Select(route => route.Key).ToList()) routes.Remove(terminal);
    }

    public void Register(RemoteClaudePane pane) => panes[pane.Workspace.Path] = new Held(pane);

    public void Forget(RemoteClaudePane pane)
    {
        if (ReferenceEquals(PaneOf(pane.Workspace.Path), pane)) panes.Remove(pane.Workspace.Path);
        Unroute(pane);
    }

    /// <summary>A workspace's pane, if it has made one.</summary>
    public RemoteClaudePane? PaneOf(string workspace) => panes.TryGetValue(workspace, out var held) ? held.Pane : null;

    private void RefreshPanes(string workerId)
    {
        foreach (var counterpart in Center.State.Counterparts.Where(counterpart => counterpart.Worker == workerId).ToList())
        {
            if (PaneOf(counterpart.Workspace) is { } pane && pane.Showing != RemoteShowing.Nothing) Attach(counterpart.Workspace, pane);
        }
    }

    /// <summary>What a worker is running for this prime, or null if it cannot be asked.</summary>
    public void Terminals(string worker, Action<List<RemoteTerminal>?> completion)
    {
        if (Center.Peer(worker) is not { } peer)
        {
            completion(null);
            return;
        }
        // A worker that does not answer must not hold everything up.
        var answered = false;
        var asked = peer.Request(AllianceMethod.TerminalList, null, (value, failure) =>
        {
            if (answered) return;
            answered = true;
            if (failure is not null)
            {
                completion(null);
                return;
            }
            completion([.. value.Arr("terminals").Objects().Select(entry => AllianceJson.From<RemoteTerminal>(entry))
                .Where(entry => entry is { Terminal: not null, Path: not null }).Select(entry => entry!)]);
        });
        Ui.After(10, () =>
        {
            if (answered) return;
            answered = true;
            peer.Forget(asked);
            completion(null);
        });
    }

    /// <summary>
    /// Shows in the pane the terminal that is running in the workspace's
    /// counterpart, if there is one. It starts nothing.
    /// </summary>
    public void Attach(string workspace, RemoteClaudePane pane)
    {
        if (CounterpartOf(workspace) is not { } counterpart || Worker(counterpart.Worker) is not { } record)
        {
            pane.Show(RemoteShowing.NoCounterpart);
            return;
        }
        if (Center.Peer(record.Id) is null)
        {
            pane.Show(RemoteShowing.Unreachable(record.Name));
            return;
        }
        var held = new WeakReference<RemoteClaudePane>(pane);
        var (path, workerId) = (counterpart.Path, counterpart.Worker);
        Terminals(record.Id, listed =>
        {
            if (!held.TryGetTarget(out var still)) return;
            // The counterpart may have changed while the worker was asked.
            if (CounterpartOf(workspace) is not { } now || now.Path != path || now.Worker != workerId) return;
            if (listed is null)
            {
                still.Show(RemoteShowing.Unreachable(record.Name));
                return;
            }
            if (listed.FirstOrDefault(entry => entry.Path == path && entry.Running) is { } running)
            {
                // If it is on show already there is nothing to do, and nothing to draw twice.
                if (still.Showing == RemoteShowing.Attached(running.Terminal) && routes.TryGetValue(running.Terminal, out var route) && ReferenceEquals(route.Pane, still)) return;
                ShowTerminal(running.Terminal, record, still);
            }
            else if (still.Showing.Kind == RemoteShowingKind.Ended)
            {
                // What the program said before it ended is on show already.
            }
            else if (listed.LastOrDefault(entry => entry.Path == path) is { } ended)
            {
                // It ended while this pane was not looking. The worker has
                // kept what it said, so that it can still be read.
                ShowTerminal(ended.Terminal, record, still, ended: true);
            }
            else
            {
                still.Show(RemoteShowing.Idle(record.Name));
            }
        });
    }

    private void ShowTerminal(string terminal, WorkerRecord worker, RemoteClaudePane pane, bool ended = false)
    {
        if (Center.Peer(worker.Id) is not { } peer)
        {
            pane.Show(RemoteShowing.Unreachable(worker.Name));
            return;
        }
        Unroute(pane);
        routes[terminal] = new Held(pane, worker.Id);
        pane.Show(RemoteShowing.Attached(terminal));
        var held = new WeakReference<RemoteClaudePane>(pane);
        // The worker answers, then sends the recent text, then what follows.
        peer.Request(AllianceMethod.TerminalAttach, new JsonObject { ["terminal"] = terminal }, (_, failure) =>
        {
            if (!held.TryGetTarget(out var still) || still.Showing != RemoteShowing.Attached(terminal)) return;
            if (failure is not null)
            {
                routes.Remove(terminal);
                still.Show(RemoteShowing.Failed(worker.Name, AllianceCenter.Plain(JsonValue.Create(failure.Message), "It gave no reason.", 200)));
                return;
            }
            if (!ended) return;
            // The worker sends what the program printed straight after its
            // answer. Whatever is asked now is answered after that text, so
            // when this answer comes the text is all here.
            peer.Request(AllianceMethod.Ping, null, (_, _) =>
            {
                if (!held.TryGetTarget(out var later) || later.Showing != RemoteShowing.Attached(terminal)) return;
                routes.Remove(terminal);
                later.Ended(null);
            });
        });
        if (!ended)
        {
            peer.Notify(AllianceMethod.TerminalResize, new JsonObject { ["terminal"] = terminal, ["cols"] = pane.Cols, ["rows"] = pane.Rows });
        }
    }

    /// <summary>
    /// Starts Claude Code in the workspace's counterpart, with an opening
    /// instruction or without, and shows it in the pane if there is one.
    /// The completion gets the terminal's name, or what went wrong.
    /// </summary>
    public void Open(string workspace, string? instruction, RemoteClaudePane? pane, Action<string?, RpcFailure?>? completion = null)
    {
        if (CounterpartOf(workspace) is not { } counterpart || Worker(counterpart.Worker) is not { } record)
        {
            pane?.Show(RemoteShowing.NoCounterpart);
            completion?.Invoke(null, new RpcFailure(-1, "This workspace has no counterpart."));
            return;
        }
        if (Center.Peer(record.Id) is not { } peer)
        {
            pane?.Show(RemoteShowing.Unreachable(record.Name));
            completion?.Invoke(null, new RpcFailure(-1, $"{record.Name} is not reachable."));
            return;
        }
        var asked = new JsonObject { ["path"] = counterpart.Path, ["cols"] = pane?.Cols ?? 100, ["rows"] = pane?.Rows ?? 30 };
        if (instruction is not null) asked["instruction"] = instruction;
        pane?.Show(RemoteShowing.Starting(record.Name));
        var held = pane is null ? null : new WeakReference<RemoteClaudePane>(pane);
        peer.Request(AllianceMethod.TerminalStart, asked, (value, failure) =>
        {
            RemoteClaudePane? still = null;
            held?.TryGetTarget(out still);
            if (failure is not null)
            {
                still?.Show(RemoteShowing.Failed(record.Name, failure.Message));
                completion?.Invoke(null, failure);
                return;
            }
            if (value.Str("terminal") is not { } terminal)
            {
                const string silent = "The worker did not say what it started.";
                still?.Show(RemoteShowing.Failed(record.Name, silent));
                completion?.Invoke(null, new RpcFailure(-1, silent));
                return;
            }
            if (still is not null) ShowTerminal(terminal, record, still);
            completion?.Invoke(terminal, null);
        });
    }

    /// <summary>Ends Claude Code in the workspace's counterpart.</summary>
    public void End(string workspace)
    {
        if (CounterpartOf(workspace) is not { } counterpart) return;
        var (worker, path) = (counterpart.Worker, counterpart.Path);
        Terminals(worker, listed =>
        {
            foreach (var terminal in (listed ?? []).Where(entry => entry.Path == path && entry.Running))
            {
                Center.Peer(worker)?.Notify(AllianceMethod.TerminalEnd, new JsonObject { ["terminal"] = terminal.Terminal });
            }
        });
    }

    /// <summary>What was typed into a pane goes to the terminal it shows.</summary>
    public void Input(RemoteClaudePane pane, ReadOnlySpan<byte> bytes)
    {
        if (pane.Showing.Kind != RemoteShowingKind.Attached || pane.Showing.Text is not { } terminal) return;
        if (!routes.TryGetValue(terminal, out var route) || Center.Peer(route.Worker) is not { } peer) return;
        var rest = bytes;
        while (!rest.IsEmpty)
        {
            var piece = rest[..Math.Min(rest.Length, AllianceMethod.TerminalChunk)];
            rest = rest[piece.Length..];
            peer.Notify(AllianceMethod.TerminalInput, new JsonObject { ["terminal"] = terminal, ["data"] = Convert.ToBase64String(piece) });
        }
    }

    public void Resized(RemoteClaudePane pane)
    {
        if (pane.Showing.Kind != RemoteShowingKind.Attached || pane.Showing.Text is not { } terminal || !routes.TryGetValue(terminal, out var route)) return;
        Center.Peer(route.Worker)?.Notify(AllianceMethod.TerminalResize, new JsonObject { ["terminal"] = terminal, ["cols"] = pane.Cols, ["rows"] = pane.Rows });
    }
}
