// The rules of an alliance that need no window: what two allied copies say
// to each other, what a copy remembers, where a port stands, and when a run
// starts. The Mac app has these as a module of their own (UtopiaAlliance);
// the two must agree word for word, because a Mac and a PC speak them to
// each other.
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace Utopia.Alliance;

/// <summary>
/// What two allied copies say to each other: JSON-RPC requests from the
/// prime to the worker, and two notifications the other way. These are all
/// a prime may ask; a worker answers anything else with "method not found".
/// </summary>
internal static class AllianceMethod
{
    /// <summary><c>{}</c> → <c>{}</c>. Each side asks, to learn that the other is still there.</summary>
    public const string Ping = "ping";
    /// <summary><c>{}</c> → <c>{"workspaces": [RemoteWorkspace]}</c>: the folders open on the worker.</summary>
    public const string Workspaces = "workspaces";
    /// <summary><c>{path}</c> → <c>{"repository": "owner/name" | null}</c></summary>
    public const string Repository = "repository";
    /// <summary><c>{path}</c> → <c>{}</c>: makes one of the worker's workspaces a counterpart.</summary>
    public const string CounterpartSet = "counterpart/set";
    /// <summary><c>{path}</c> → <c>{}</c></summary>
    public const string CounterpartClear = "counterpart/clear";
    /// <summary><c>{path, instruction?, cols, rows}</c> → <c>{"terminal": id}</c>: Claude Code in a counterpart.</summary>
    public const string TerminalStart = "terminal/start";
    /// <summary><c>{}</c> → <c>{"terminals": [RemoteTerminal]}</c></summary>
    public const string TerminalList = "terminal/list";
    /// <summary><c>{terminal}</c> → <c>{}</c>, then its recent text and what follows, as <c>terminal/data</c>.</summary>
    public const string TerminalAttach = "terminal/attach";
    /// <summary><c>{terminal, data}</c>: keys typed on the prime; <c>data</c> is base64.</summary>
    public const string TerminalInput = "terminal/input";
    /// <summary><c>{terminal, cols, rows}</c></summary>
    public const string TerminalResize = "terminal/resize";
    /// <summary><c>{terminal}</c> → <c>{}</c></summary>
    public const string TerminalEnd = "terminal/end";
    /// <summary>Worker to prime: <c>{terminal, data}</c>; <c>data</c> is base64.</summary>
    public const string TerminalData = "terminal/data";
    /// <summary>Worker to prime: <c>{terminal, code}</c></summary>
    public const string TerminalEnded = "terminal/ended";

    /// <summary>How many bytes of terminal text one message carries, before base64.</summary>
    public const int TerminalChunk = 16384;
}

/// <summary>How the records below travel and are saved: their names in camel case, as the Mac writes them.</summary>
internal static class AllianceJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Options);

    /// <summary>A value from what the other copy sent, or null when it is not one.</summary>
    public static T? From<T>(JsonNode? node) where T : class
    {
        if (node is null) return null;
        try { return node.Deserialize<T>(Options); }
        catch (JsonException) { return null; }
    }
}

/// <summary>A folder open on the worker.</summary>
internal sealed record RemoteWorkspace(string Name, string Path);

/// <summary>A terminal the worker runs for its prime.</summary>
/// <param name="Path">The counterpart it runs in.</param>
/// <param name="IsRun">Whether it was started with an instruction, which makes it a run.</param>
/// <param name="QuietSeconds">How long it has printed nothing.</param>
internal sealed record RemoteTerminal(string Terminal, string Path, bool Running, bool IsRun, double QuietSeconds);

internal static class WorkerRules
{
    /// <summary>
    /// Why Claude Code may not be started in <paramref name="path"/> for the
    /// prime, in words; null when it may. <paramref name="hosted"/> are the
    /// worker's counterparts, <paramref name="open"/> its terminals.
    /// </summary>
    public static string? RefusalToStartIn(string path, IEnumerable<string> hosted, IEnumerable<RemoteTerminal> open)
    {
        if (!hosted.Contains(path)) return "That folder is not a counterpart on this worker.";
        if (open.Any(terminal => terminal.Path == path && terminal.Running)) return "Claude Code is already running in that counterpart.";
        return null;
    }

    /// <summary>
    /// Whether a link that has just become allied is this worker's prime.
    /// It is, if its key is the prime this worker knows; and a worker that
    /// knows none takes only the one whose request its owner has just
    /// allowed. So a worker that has left does not get its old prime back
    /// from a link that was already on its way.
    /// </summary>
    public static bool TakesPrime(string key, string? known, bool allowedByOwner) =>
        known is not null ? known == key : allowedByOwner;
}

/// <summary>
/// The newest part of what a terminal has printed, kept by a worker so that
/// a prime that reconnects sees where things stand.
/// </summary>
internal sealed class RecentBytes(int limit = 262_144)
{
    private readonly int limit = Math.Max(0, limit);
    // A ring: what arrives takes the place of the oldest, and nothing else
    // is moved. A program prints in pieces of a few hundred bytes, thousands
    // of them a second, and for each of them everything kept was copied to
    // a new place: a second of a flood cost most of a second.
    private byte[] ring = [];
    private int start, count;

    /// <summary>What is kept, oldest first: a copy, made when it is asked for.</summary>
    public byte[] Bytes
    {
        get
        {
            var all = new byte[count];
            var first = Math.Min(count, ring.Length - start);
            ring.AsSpan(start, first).CopyTo(all);
            ring.AsSpan(0, count - first).CopyTo(all.AsSpan(first));
            return all;
        }
    }

    public void Append(ReadOnlySpan<byte> more)
    {
        if (limit == 0 || more.Length == 0) return;
        if (ring.Length == 0) ring = new byte[limit];
        // More than is kept at all: its end is everything.
        if (more.Length >= limit)
        {
            more[^limit..].CopyTo(ring);
            start = 0;
            count = limit;
            return;
        }
        var end = (start + count) % limit;
        var first = Math.Min(more.Length, limit - end);
        more[..first].CopyTo(ring.AsSpan(end));
        more[first..].CopyTo(ring);
        var over = Math.Max(0, count + more.Length - limit);
        start = (start + over) % limit;
        count = Math.Min(limit, count + more.Length);
    }
}

// ----- What a copy remembers. Saved with the rest of the app's state; every
// part may be missing from a file an older build wrote. -----

/// <summary>A worker, as its prime knows it.</summary>
internal sealed class WorkerRecord
{
    /// <summary>Made up by the prime when the alliance is formed; counterparts refer to it.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The name or address the prime calls.</summary>
    public string Address { get; set; } = "";
    /// <summary>The worker's public key, as hex.</summary>
    public string Key { get; set; } = "";
    public string System { get; set; } = "";
    public string Version { get; set; } = "";
}

/// <summary>The prime, as a worker knows it.</summary>
internal sealed class PrimeRecord
{
    public string Name { get; set; } = "";
    public string Key { get; set; } = "";
}

/// <summary>A workspace on the prime and the folder on a worker that matches it.</summary>
internal sealed class CounterpartRecord
{
    /// <summary>The workspace's folder on the prime.</summary>
    public string Workspace { get; set; } = "";
    /// <summary>The worker's <c>id</c>.</summary>
    public string Worker { get; set; } = "";
    /// <summary>The folder on the worker, and what the worker calls it.</summary>
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The port's repository on GitHub, "owner/name", when it has one.</summary>
    public string? Repository { get; set; }
    /// <summary>Whether a run starts by itself when the port falls behind.</summary>
    public bool ByItself { get; set; }
}

/// <summary>A run that was started for one version of a workspace's lead.</summary>
internal sealed class RunRecord
{
    public string Workspace { get; set; } = "";
    public string Version { get; set; } = "";
    /// <summary>The worker's name for the terminal, once it has started.</summary>
    public string? Terminal { get; set; }
    public double StartedAt { get; set; }
    /// <summary>
    /// The standing the owner was last told of for this run, by its name.
    /// It is kept so that what happened while Utopia was closed is told when
    /// it is opened, and nothing is told twice.
    /// </summary>
    public string? Announced { get; set; }
}

internal enum AllianceRole { None, Prime, Worker }

internal sealed class AllianceState : IJsonOnDeserialized
{
    /// <summary>Worker: whether the port is open to a prime.</summary>
    public bool Accepting { get; set; }
    /// <summary>Worker: the prime it agreed to.</summary>
    public PrimeRecord? Prime { get; set; }
    /// <summary>Prime: its workers.</summary>
    public List<WorkerRecord> Workers { get; set; } = [];
    /// <summary>Prime: which workspace goes with which folder on which worker.</summary>
    public List<CounterpartRecord> Counterparts { get; set; } = [];
    /// <summary>Worker: the folders its prime made counterparts.</summary>
    public List<string> Hosted { get; set; } = [];
    /// <summary>Prime: the runs started, one for a workspace and a version.</summary>
    public List<RunRecord> Runs { get; set; } = [];
    /// <summary>Prime: what a run is told to do.</summary>
    public string Instruction { get; set; } = RunRules.DefaultInstruction;

    /// <summary>A copy is one or the other at a time.</summary>
    [JsonIgnore]
    public AllianceRole Role
    {
        get
        {
            if (Accepting || Prime is not null) return AllianceRole.Worker;
            return Workers.Count == 0 ? AllianceRole.None : AllianceRole.Prime;
        }
    }

    public void OnDeserialized()
    {
        Workers ??= [];
        Counterparts ??= [];
        Hosted ??= [];
        Runs ??= [];
        Instruction ??= RunRules.DefaultInstruction;
        Workers.RemoveAll(worker => worker is null);
        Counterparts.RemoveAll(counterpart => counterpart is null);
        Hosted.RemoveAll(path => path is null);
        Runs.RemoveAll(run => run is null);
    }
}

/// <summary>When a run starts, and what it is told.</summary>
internal static class RunRules
{
    /// <summary>What a run is told unless the owner writes something else. <c>{lead}</c> and <c>{version}</c> are filled in.</summary>
    public const string DefaultInstruction =
        "{lead} has published version {version}. Bring this app level with it, as this repository's notes "
        + "describe for a parity update, and test it. Then build the release and leave it on GitHub as a draft. "
        + "Do not publish it. If you cannot finish, say what stopped you.";

    /// <summary>A run that has printed nothing for this long needs the owner.</summary>
    public const double QuietLimit = 1800.0;

    public static string Instruction(string template, string lead, string version)
    {
        var filled = new StringBuilder();
        var rest = template.AsSpan();
        // One pass, so that what is filled in is never itself filled in.
        while (rest.IndexOf('{') is var brace and >= 0)
        {
            filled.Append(rest[..brace]);
            rest = rest[brace..];
            if (rest.StartsWith("{lead}", StringComparison.Ordinal))
            {
                filled.Append(lead);
                rest = rest["{lead}".Length..];
            }
            else if (rest.StartsWith("{version}", StringComparison.Ordinal))
            {
                filled.Append(version);
                rest = rest["{version}".Length..];
            }
            else
            {
                filled.Append('{');
                rest = rest[1..];
            }
        }
        return filled.Append(rest).ToString();
    }

    /// <summary>The text as one word for a POSIX shell, whatever it holds.</summary>
    public static string ShellQuoted(string text)
    {
        // A program's argument cannot hold a NUL, so none is passed on.
        var plain = text.Replace("\0", "");
        return "'" + plain.Replace("'", "'\\''") + "'";
    }

    /// <summary>
    /// The text as one argument on a Windows command line, whatever it holds:
    /// what a program started with it finds in its arguments is the text
    /// itself. (The rule is the C runtime's: backslashes count only before a
    /// quotation mark.) A line break cannot be typed on a command line, so
    /// each becomes a space.
    /// </summary>
    public static string WindowsQuoted(string text)
    {
        var plain = text.Replace("\0", "").Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        var quoted = new StringBuilder("\"");
        var slashes = 0;
        foreach (var c in plain)
        {
            if (c == '\\')
            {
                slashes++;
                continue;
            }
            if (c == '"')
            {
                quoted.Append('\\', slashes * 2 + 1).Append('"');
            }
            else
            {
                quoted.Append('\\', slashes).Append(c);
            }
            slashes = 0;
        }
        return quoted.Append('\\', slashes * 2).Append('"').ToString();
    }

    /// <summary>Whether this is a GitHub repository's name: "owner/name" and nothing else.</summary>
    public static bool IsRepository(string name)
    {
        var parts = name.Split('/');
        return parts.Length == 2 && parts.All(part =>
            part.Length > 0 && part != "." && part != ".."
            && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'));
    }

    /// <summary>
    /// "owner/name" from the address of a remote on GitHub, in any of the
    /// forms git accepts. Null for anywhere else.
    /// </summary>
    public static string? RepositoryFromRemote(string url)
    {
        var text = url.Trim();
        string host;
        string path;
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            // https://[user@]host[:port]/owner/name
            var rest = text[(scheme + 3)..];
            var slash = rest.IndexOf('/');
            if (slash < 0) return null;
            host = rest[..slash];
            path = rest[(slash + 1)..];
            var port = host.LastIndexOf(':');
            if (port >= 0) host = host[..port];
        }
        else if (text.IndexOf(':') is var colon and >= 0)
        {
            // [user@]host:owner/name
            host = text[..colon];
            path = text[(colon + 1)..];
        }
        else
        {
            return null;
        }
        var at = host.LastIndexOf('@');
        if (at >= 0) host = host[(at + 1)..];
        if (!host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return null;
        path = path.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.Ordinal)) path = path[..^4];
        return IsRepository(path) ? path : null;
    }

    /// <summary>Everything that decides whether a run starts by itself.</summary>
    /// <param name="ByItself">The counterpart's "by itself" switch.</param>
    /// <param name="WorkerBusy">A run on that worker is working or needs the owner.</param>
    /// <param name="PaneOpen">A session the owner started in the counterpart is still going.</param>
    /// <param name="AlreadyRan">A run was already started for this workspace and version.</param>
    public sealed record Question(Standing Standing, bool ByItself, bool WorkerConnected, bool WorkerBusy, bool PaneOpen, bool AlreadyRan);

    public static bool ShouldStart(Question q) =>
        q.Standing.Kind == StandingKind.Behind && q.ByItself && q.WorkerConnected && !q.WorkerBusy && !q.PaneOpen && !q.AlreadyRan;
}

/// <summary>
/// A version such as 0.6.1: one to four numbers with dots between, as the
/// updater reads them. A tag may put a "v" in front.
/// </summary>
internal sealed class PortVersion : IComparable<PortVersion>
{
    private readonly int[] numbers;

    /// <summary>Without the "v".</summary>
    public string Text { get; }

    private PortVersion(int[] numbers, string text)
    {
        this.numbers = numbers;
        Text = text;
    }

    public static PortVersion? FromTag(string tag)
    {
        var text = tag.StartsWith('v') ? tag[1..] : tag;
        var parts = text.Split('.');
        if (parts.Length is < 1 or > 4) return null;
        var numbers = new int[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part.Length is 0 or > 9 || !part.All(char.IsAsciiDigit)) return null;
            numbers[i] = int.Parse(part, NumberStyles.None, CultureInfo.InvariantCulture);
        }
        return new PortVersion(numbers, text);
    }

    /// <summary>A number that is missing counts as zero, so 1.2 is 1.2.0.</summary>
    private int Number(int index) => index < numbers.Length ? numbers[index] : 0;

    public int CompareTo(PortVersion? other)
    {
        if (other is null) return 1;
        for (var i = 0; i < Math.Max(numbers.Length, other.numbers.Length); i++)
        {
            if (Number(i) != other.Number(i)) return Number(i) < other.Number(i) ? -1 : 1;
        }
        return 0;
    }

    public bool Same(PortVersion? other) => other is not null && CompareTo(other) == 0;
}

/// <summary>A release, with the parts of GitHub's description that matter here.</summary>
/// <param name="AssetCount">How many files it holds.</param>
internal sealed record Release(string TagName, bool Draft, bool Prerelease, int AssetCount)
{
    /// <summary>Reads GitHub's list of releases. What is not a release in it is left out.</summary>
    public static List<Release>? ListFrom(string json)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(json); }
        catch (JsonException) { return null; }
        if (root is not JsonArray array) return null;
        var releases = new List<Release>();
        foreach (var item in array)
        {
            if (item is not JsonObject o || o["tag_name"] is not JsonValue tag || !tag.TryGetValue<string>(out var name)) return null;
            releases.Add(new Release(name, Flag(o["draft"]), Flag(o["prerelease"]), (o["assets"] as JsonArray)?.Count ?? 0));
        }
        return releases;
    }

    private static bool Flag(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    /// <summary>Its version, if it is published and its tag is one.</summary>
    internal PortVersion? Published => Draft || Prerelease ? null : PortVersion.FromTag(TagName);

    /// <summary>The newest published version in a list of releases, by number.</summary>
    public static PortVersion? Newest(IEnumerable<Release> releases)
    {
        PortVersion? best = null;
        foreach (var release in releases)
        {
            if (release.Published is { } version && (best is null || version.CompareTo(best) > 0)) best = version;
        }
        return best;
    }
}

/// <summary>A run, as its worker last described it.</summary>
/// <param name="Running">Whether its program is still going.</param>
/// <param name="QuietSeconds">How long it has printed nothing.</param>
internal sealed record RunView(bool Running, double QuietSeconds);

internal enum StandingKind { Level, Behind, Working, NeedsYou, DraftWaiting, Stopped, Unknown }

/// <summary>
/// Where a port stands against its lead, worked out from the two
/// repositories' releases on GitHub and from the run, if one was started.
/// </summary>
/// <param name="Port">Level: the port's version. Behind: the port's, null when it has no release.</param>
/// <param name="Lead">Behind and DraftWaiting: the lead's version.</param>
/// <param name="Reason">Unknown: why it could not be worked out.</param>
internal sealed record Standing(StandingKind Kind, string? Port = null, string? Lead = null, string? Reason = null)
{
    /// <summary>The port's newest published release has the lead's version (or a later one).</summary>
    public static Standing Level(string version) => new(StandingKind.Level, Port: version);
    /// <summary>The lead has a newer published release.</summary>
    public static Standing Behind(string? port, string lead) => new(StandingKind.Behind, Port: port, Lead: lead);
    /// <summary>A run is going on the worker.</summary>
    public static readonly Standing Working = new(StandingKind.Working);
    /// <summary>The run has printed nothing for half an hour and there is no draft.</summary>
    public static readonly Standing NeedsYou = new(StandingKind.NeedsYou);
    /// <summary>The port has a draft release with the lead's version, holding its files.</summary>
    public static Standing DraftWaiting(string version) => new(StandingKind.DraftWaiting, Lead: version);
    /// <summary>The run's program ended and there is no draft.</summary>
    public static readonly Standing Stopped = new(StandingKind.Stopped);
    /// <summary>It could not be worked out, for this reason.</summary>
    public static Standing Unknown(string reason) => new(StandingKind.Unknown, Reason: reason);

    /// <param name="run">The run for the lead's newest version, if one was started.</param>
    public static Standing Of(IReadOnlyList<Release> lead, IReadOnlyList<Release> port, RunView? run)
    {
        if (Release.Newest(lead) is not { } leads) return Unknown("The lead has no published release.");
        var ports = Release.Newest(port);
        if (ports is not null && ports.CompareTo(leads) >= 0) return Level(ports.Text);
        if (port.Any(release => release.Draft && release.AssetCount > 0 && leads.Same(PortVersion.FromTag(release.TagName))))
        {
            return DraftWaiting(leads.Text);
        }
        if (run is not null)
        {
            if (!run.Running) return Stopped;
            return run.QuietSeconds >= RunRules.QuietLimit ? NeedsYou : Working;
        }
        return Behind(ports?.Text, leads.Text);
    }

    /// <summary>One word for each, for checks to read.</summary>
    public string Name => Kind switch
    {
        StandingKind.Level => "level",
        StandingKind.Behind => "behind",
        StandingKind.Working => "working",
        StandingKind.NeedsYou => "needsYou",
        StandingKind.DraftWaiting => "draftWaiting",
        StandingKind.Stopped => "stopped",
        _ => "unknown",
    };

    /// <summary>
    /// The words for the status bar and the Alliance pane. The systems are
    /// named as a person would: "Windows", "Mac".
    /// </summary>
    public string Text(string portSystem, string leadSystem) => Kind switch
    {
        StandingKind.Level => $"{portSystem} {Port}: level",
        StandingKind.Behind when Port is not null => $"{portSystem} {Port}, {leadSystem} {Lead}: behind",
        StandingKind.Behind => $"{portSystem} has no release, {leadSystem} {Lead}: behind",
        StandingKind.Working => $"{portSystem}: working",
        StandingKind.NeedsYou => $"{portSystem}: needs you",
        StandingKind.DraftWaiting => $"{portSystem} {Lead}: draft waiting",
        StandingKind.Stopped => $"{portSystem}: stopped",
        _ => $"{portSystem}: unknown",
    };
}
