using Utopia.Alliance;

namespace Utopia.Tests;

/// <summary>
/// The rules of an alliance that need no window: the Mac's AllianceChecks,
/// case for case, so that the two apps agree on where a port stands and
/// when a run starts.
/// </summary>
public class AllianceRulesTests
{
    /// <summary>A published release.</summary>
    private static Release R(string tag) => new(tag, Draft: false, Prerelease: false, AssetCount: 1);

    private static Release Draft(string tag, int assets) => new(tag, Draft: true, Prerelease: false, AssetCount: assets);

    private static Release Pre(string tag) => new(tag, Draft: false, Prerelease: true, AssetCount: 1);

    /// <summary>
    /// A counterpart that is behind, set to run by itself, on a worker that
    /// is connected and idle, with no session of the owner's and no run before.
    /// </summary>
    private static RunRules.Question Q() =>
        new(Standing.Behind("0.6.0", "0.6.1"), ByItself: true, WorkerConnected: true, WorkerBusy: false, PaneOpen: false, AlreadyRan: false);

    // ----- Where a port stands -----

    [Fact]
    public void LevelWhenThePortHasTheLeadsVersion() =>
        Assert.Equal(Standing.Level("0.6.0"), Standing.Of([R("v0.6.0")], [R("v0.6.0")], null));

    [Fact]
    public void BehindWhenTheLeadIsNewer()
    {
        Assert.Equal(Standing.Behind("0.6.0", "0.6.1"), Standing.Of([R("v0.6.1"), R("v0.6.0")], [R("v0.6.0")], null));
        // 0.10.0 is newer than 0.9.0.
        Assert.Equal(Standing.Behind("0.9.0", "0.10.0"), Standing.Of([R("v0.10.0")], [R("v0.9.0")], null));
        // The newest release is found whatever the order of the list.
        Assert.Equal(Standing.Behind("0.6.1", "0.6.2"), Standing.Of([R("v0.6.0"), R("v0.6.2"), R("v0.6.1")], [R("v0.6.1"), R("v0.5.0")], null));
    }

    [Fact]
    public void APortAheadOfItsLeadIsLevel() =>
        Assert.Equal(Standing.Level("0.7.0"), Standing.Of([R("v0.6.0")], [R("v0.7.0")], null));

    [Fact]
    public void ADraftWithFilesIsWaitingAndOneWithNoneIsNot()
    {
        Assert.Equal(Standing.DraftWaiting("0.6.1"), Standing.Of([R("v0.6.1")], [Draft("v0.6.1", 2), R("v0.6.0")], null));
        Assert.Equal(Standing.Behind("0.6.0", "0.6.1"), Standing.Of([R("v0.6.1")], [Draft("v0.6.1", 0), R("v0.6.0")], null));
        // A draft of an older version is not the one that is waited for.
        Assert.Equal(Standing.Behind("0.6.0", "0.6.2"), Standing.Of([R("v0.6.2")], [Draft("v0.6.1", 2), R("v0.6.0")], null));
    }

    [Fact]
    public void ARunThatPrintsIsWorkingQuietItNeedsYouEndedItIsStopped()
    {
        List<Release> lead = [R("v0.6.1")], port = [R("v0.6.0")];
        Assert.Equal(Standing.Working, Standing.Of(lead, port, new RunView(true, 1799)));
        Assert.Equal(Standing.NeedsYou, Standing.Of(lead, port, new RunView(true, 1800)));
        Assert.Equal(Standing.Stopped, Standing.Of(lead, port, new RunView(false, 5)));
        // A draft outranks a quiet run.
        Assert.Equal(Standing.DraftWaiting("0.6.1"), Standing.Of([R("v0.6.1")], [Draft("v0.6.1", 1)], new RunView(true, 9000)));
        // A port that is level stays level whatever a run is doing.
        Assert.Equal(Standing.Level("0.6.1"), Standing.Of([R("v0.6.1")], [R("v0.6.1")], new RunView(true, 0)));
    }

    [Fact]
    public void TagsThatAreNotVersionsDraftsAndPreReleasesAreNotTheNewestRelease() =>
        Assert.Equal(Standing.Level("0.6.0"),
            Standing.Of([R("nightly"), R("v0.7.0-beta"), Pre("v0.8.0"), Draft("v0.9.0", 1), R("v0.6.0")], [R("v0.6.0")], null));

    [Fact]
    public void ALeadWithNoReleaseIsUnknownAndAPortWithNoneIsBehind()
    {
        Assert.Equal(StandingKind.Unknown, Standing.Of([], [R("v0.6.0")], null).Kind);
        Assert.Equal(Standing.Behind(null, "0.6.0"), Standing.Of([R("v0.6.0")], [], null));
    }

    [Fact]
    public void WhatCountsAsAVersion()
    {
        Assert.Equal("0.6.1", PortVersion.FromTag("v0.6.1")?.Text);
        Assert.Equal("0.6.1", PortVersion.FromTag("0.6.1")?.Text);
        Assert.True(PortVersion.FromTag("v1.2")!.Same(PortVersion.FromTag("1.2.0")));
        Assert.True(PortVersion.FromTag("v0.9.9")!.CompareTo(PortVersion.FromTag("v0.10.0")) < 0);
        foreach (var not in new[] { "", "v", "nightly", "v0.7.0-beta", "0..1", "1.2.3.4.5", "v-1", "0.6.1 ", "٣.١" })
        {
            Assert.True(PortVersion.FromTag(not) is null, $"for {not}");
        }
    }

    [Fact]
    public void TheStatusBarText()
    {
        Assert.Equal("Windows 0.6.0, Mac 0.6.1: behind", Standing.Behind("0.6.0", "0.6.1").Text("Windows", "Mac"));
        Assert.Equal("Windows 0.6.3: level", Standing.Level("0.6.3").Text("Windows", "Mac"));
        Assert.Equal("Windows: needs you", Standing.NeedsYou.Text("Windows", "Mac"));
        Assert.Equal("Windows 0.6.1: draft waiting", Standing.DraftWaiting("0.6.1").Text("Windows", "Mac"));
        Assert.Equal("Windows has no release, Mac 0.6.1: behind", Standing.Behind(null, "0.6.1").Text("Windows", "Mac"));
        Assert.Equal("Linux: working", Standing.Working.Text("Linux", "Mac"));
        Assert.Equal("Linux: stopped", Standing.Stopped.Text("Linux", "Mac"));
        Assert.Equal("Linux: unknown", Standing.Unknown("why").Text("Linux", "Mac"));
        // This PC is the lead when it is the prime.
        Assert.Equal("Mac 0.6.0, Windows 0.6.1: behind", Standing.Behind("0.6.0", "0.6.1").Text("Mac", "Windows"));
    }

    [Fact]
    public void TheNewestPublishedVersionOfAListOfReleases()
    {
        Assert.Equal("0.6.2", Release.Newest([R("v0.6.0"), R("v0.6.2"), Draft("v0.7.0", 1), Pre("v0.8.0"), R("nightly")])?.Text);
        Assert.Null(Release.Newest([Draft("v0.7.0", 1)]));
        Assert.Null(Release.Newest([]));
    }

    [Fact]
    public void EachStandingHasANameForChecksToRead()
    {
        Standing[] all = [Standing.Level("1"), Standing.Behind(null, "1"), Standing.Working, Standing.NeedsYou, Standing.DraftWaiting("1"), Standing.Stopped, Standing.Unknown("why")];
        Assert.Equal(["level", "behind", "working", "needsYou", "draftWaiting", "stopped", "unknown"], all.Select(standing => standing.Name));
    }

    [Fact]
    public void ReleasesAreReadAsGitHubListsThem()
    {
        const string listed = """
            [{"tag_name": "v0.6.1", "draft": true, "prerelease": false, "name": "x",
              "assets": [{"name": "a.zip", "size": 3}, {"name": "b.zip"}]},
             {"tag_name": "v0.6.0", "draft": false, "prerelease": false, "assets": []},
             {"tag_name": "v0.5.0", "draft": false, "prerelease": true}]
            """;
        Assert.Equal([Draft("v0.6.1", 2), new Release("v0.6.0", false, false, 0), new Release("v0.5.0", false, true, 0)], Release.ListFrom(listed));
        Assert.Null(Release.ListFrom("{\"message\": \"Not Found\"}"));
        Assert.Null(Release.ListFrom("not json"));
    }

    // ----- When a run starts -----

    [Fact]
    public void ARunStartsWhenEveryConditionIsMetAndEachAlonePreventsIt()
    {
        Assert.True(RunRules.ShouldStart(Q()));
        RunRules.Question[] changed =
        [
            Q() with { ByItself = false }, Q() with { WorkerConnected = false }, Q() with { WorkerBusy = true },
            Q() with { PaneOpen = true }, Q() with { AlreadyRan = true }, Q() with { Standing = Standing.Level("0.6.0") },
            Q() with { Standing = Standing.Unknown("GitHub could not be read") }, Q() with { Standing = Standing.DraftWaiting("0.6.1") },
            Q() with { Standing = Standing.Working }, Q() with { Standing = Standing.NeedsYou }, Q() with { Standing = Standing.Stopped },
        ];
        for (var index = 0; index < changed.Length; index++) Assert.False(RunRules.ShouldStart(changed[index]), $"for change {index}");
    }

    [Fact]
    public void TheInstructionIsFilledIn()
    {
        Assert.Equal("owner/app has published version 0.6.1.", RunRules.Instruction("{lead} has published version {version}.", "owner/app", "0.6.1"));
        Assert.StartsWith("{lead} has published version {version}. Bring this app level with it", RunRules.DefaultInstruction);
        Assert.Contains("leave it on GitHub as a draft. Do not publish it.", RunRules.DefaultInstruction);
        Assert.EndsWith("If you cannot finish, say what stopped you.", RunRules.DefaultInstruction);
    }

    [Fact]
    public void QuotingForAUnixShellSurvivesQuotesDollarsAndNewlines()
    {
        Assert.Equal("'it'\\''s $HOME\nnow'", RunRules.ShellQuoted("it's $HOME\nnow"));
        Assert.Equal("''", RunRules.ShellQuoted(""));
        Assert.Equal("'a\"b`c`\\d'", RunRules.ShellQuoted("a\"b`c`\\d"));
    }

    [Fact]
    public void AnInstructionReachesAProgramOnWindowsUnchanged()
    {
        // The worker hands the instruction to Claude Code as one argument.
        // Here a program that prints its arguments stands in for it.
        const string text = "it's \"$HOME\" `id` $(id) \\ ;& | > x %PATH% ^ second 'quoted' é \\\"end\\";
        var line = Terminal.CommandLine.For(Environment.ProcessPath!, ["--version-not", text]);
        var parsed = AppLogicTests.Split(line);
        Assert.Equal(text, parsed[^1]);
        Assert.Equal(3, parsed.Count);
    }

    [Fact]
    public void RepositoryNames()
    {
        Assert.Equal("owner/app", RunRules.RepositoryFromRemote("https://github.com/owner/app.git"));
        Assert.Equal("owner/app", RunRules.RepositoryFromRemote("git@github.com:owner/app"));
        Assert.Equal("owner/app", RunRules.RepositoryFromRemote("ssh://git@github.com/owner/app.git"));
        Assert.Null(RunRules.RepositoryFromRemote("https://example.com/owner/app.git"));
        Assert.Equal("owner/app", RunRules.RepositoryFromRemote("https://github.com/owner/app.git\n"));
        Assert.Equal("Owner-1/my.app_2", RunRules.RepositoryFromRemote("https://user@github.com/Owner-1/my.app_2/"));
        foreach (var not in new[]
                 {
                     "", "owner/app", "https://github.com/owner", "https://github.com/owner/app/extra",
                     "https://github.com/owner/..", "https://github.com/../app", "https://github.com/own er/app",
                     "https://github.com/owner/app?x=1", "git@example.com:owner/app", "https://github.com.example.com/owner/app",
                 })
        {
            Assert.True(RunRules.RepositoryFromRemote(not) is null, $"for {not}");
        }
    }

    [Fact]
    public void ANameIsARepositorysOnlyInTheFormOwnerName()
    {
        Assert.True(RunRules.IsRepository("owner/app"));
        foreach (var not in new[] { "", "owner", "owner/app/x", "owner/..", "../app", "owner/a b", "owner/app?x", "/app", "owner/" })
        {
            Assert.False(RunRules.IsRepository(not), $"for {not}");
        }
    }

    // ----- What a worker allows, and keeps -----

    [Fact]
    public void OnlyACounterpartAndOneTerminalForEach()
    {
        Assert.NotNull(WorkerRules.RefusalToStartIn("/a", ["/b"], []));
        Assert.Null(WorkerRules.RefusalToStartIn("/a", ["/a"], []));
        Assert.NotNull(WorkerRules.RefusalToStartIn("/a", ["/a"], [new RemoteTerminal("1", "/a", Running: true, IsRun: false, QuietSeconds: 0)]));
        // A terminal that has ended, or is in another counterpart, is no obstacle.
        Assert.Null(WorkerRules.RefusalToStartIn("/a", ["/a", "/b"],
        [
            new RemoteTerminal("1", "/a", Running: false, IsRun: true, QuietSeconds: 0),
            new RemoteTerminal("2", "/b", Running: true, IsRun: true, QuietSeconds: 0),
        ]));
    }

    [Fact]
    public void AWorkerTakesAsItsPrimeOnlyTheOneItKnowsOrTheOneItsOwnerHasJustAllowed()
    {
        Assert.True(WorkerRules.TakesPrime("a", "a", allowedByOwner: false));
        Assert.False(WorkerRules.TakesPrime("b", "a", allowedByOwner: false));
        Assert.False(WorkerRules.TakesPrime("b", "a", allowedByOwner: true));
        Assert.True(WorkerRules.TakesPrime("b", null, allowedByOwner: true));
        // A worker that has left is not given its old prime back by a link that was already on its way.
        Assert.False(WorkerRules.TakesPrime("a", null, allowedByOwner: false));
    }

    [Fact]
    public void RecentTextKeepsTheNewestBytes()
    {
        var recent = new RecentBytes(4);
        recent.Append([1, 2, 3]);
        recent.Append([4, 5, 6]);
        Assert.Equal([3, 4, 5, 6], recent.Bytes);
        recent.Append([7, 8, 9, 10, 11, 12]);
        Assert.Equal([9, 10, 11, 12], recent.Bytes);
        recent.Append([]);
        Assert.Equal([9, 10, 11, 12], recent.Bytes);
    }

    [Fact]
    public void TheRole()
    {
        Assert.Equal(AllianceRole.None, new AllianceState().Role);
        Assert.Equal(AllianceRole.Worker, new AllianceState { Accepting = true }.Role);
        Assert.Equal(AllianceRole.Worker, new AllianceState { Prime = new PrimeRecord { Name = "p", Key = "k" } }.Role);
        Assert.Equal(AllianceRole.Prime, new AllianceState { Workers = [new WorkerRecord { Id = "1", Name = "w" }] }.Role);
    }

    [Fact]
    public void StateIsReadBackAsItWasSavedInTheNamesTheMacWrites()
    {
        var state = new AllianceState
        {
            Accepting = true,
            Prime = new PrimeRecord { Name = "p", Key = "k" },
            Workers = [new WorkerRecord { Id = "1", Name = "w", Address = "a", Key = "k", System = "Windows", Version = "0.4.0" }],
            Counterparts = [new CounterpartRecord { Workspace = "/l", Worker = "1", Path = "/p", Name = "port", Repository = "o/p", ByItself = true }],
            Hosted = ["/p"],
            Runs = [new RunRecord { Workspace = "/l", Version = "0.6.1", Terminal = "3", StartedAt = 12.5, Announced = "working" }],
            Instruction = "Do it.",
        };
        var saved = JsonSerializer.Serialize(state, AllianceJson.Options);
        Assert.Contains("\"byItself\":true", saved);
        Assert.Contains("\"startedAt\":12.5", saved);
        Assert.DoesNotContain("role", saved, StringComparison.OrdinalIgnoreCase);
        var read = JsonSerializer.Deserialize<AllianceState>(saved, AllianceJson.Options)!;
        Assert.Equal(saved, JsonSerializer.Serialize(read, AllianceJson.Options));

        // State saved by an older build still loads, and a run from before
        // "announced" existed has been told nothing.
        var empty = JsonSerializer.Deserialize<AllianceState>("{}", AllianceJson.Options)!;
        Assert.Equal(AllianceRole.None, empty.Role);
        Assert.Equal(RunRules.DefaultInstruction, empty.Instruction);
        var old = JsonSerializer.Deserialize<RunRecord>("""{"workspace": "/l", "version": "0.6.1", "startedAt": 1}""", AllianceJson.Options)!;
        Assert.Null(old.Announced);
        var holes = JsonSerializer.Deserialize<AllianceState>("""{"workers": null, "hosted": [null, "/p"], "instruction": null}""", AllianceJson.Options)!;
        Assert.Empty(holes.Workers);
        Assert.Equal(["/p"], holes.Hosted);
        Assert.Equal(RunRules.DefaultInstruction, holes.Instruction);
    }

    [Fact]
    public void MessagesBetweenTwoCopiesAreReadBackAsTheyWereWritten()
    {
        var terminal = new RemoteTerminal("7", "/a", Running: true, IsRun: true, QuietSeconds: 2.5);
        Assert.Equal(terminal, AllianceJson.From<RemoteTerminal>(AllianceJson.ToNode(terminal)));
        var workspace = new RemoteWorkspace("port", "/a");
        Assert.Equal(workspace, AllianceJson.From<RemoteWorkspace>(AllianceJson.ToNode(workspace)));
        Assert.Equal("port", AllianceJson.ToNode(workspace).Str("name"));
        Assert.Equal(true, AllianceJson.ToNode(terminal).Flag("isRun"));
        Assert.Null(AllianceJson.From<RemoteWorkspace>(new JsonObject { ["name"] = 3 }));
    }
}
