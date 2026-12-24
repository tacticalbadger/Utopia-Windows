using Utopia.Support;

namespace Utopia.Tests;

/// <summary>
/// What keeps the window answering under load: arrivals dealt with in short
/// turns, a channel's text added to where it is kept, and the panes told of
/// git only when there is news.
/// </summary>
public class LagTests
{
    // ----- Arrivals -----

    /// <summary>A window's thread that does what it is asked only when the test says so, and a clock the test moves.</summary>
    private sealed class Window
    {
        public readonly Queue<Action> Asked = new();
        /// <summary>Whether each asking said it was asking again, in order.</summary>
        public readonly List<bool> Again = [];
        public long Now;
        public void Ask(Action turn, bool again)
        {
            Asked.Enqueue(turn);
            Again.Add(again);
        }
        public void RunOne() => Asked.Dequeue()();
        public void RunAll()
        {
            while (Asked.Count > 0) RunOne();
        }
    }

    private static long Milliseconds(double count) => (long)(count * System.Diagnostics.Stopwatch.Frequency / 1000);

    [Fact]
    public void ArrivalsAreDealtWithInTheOrderTheyCameAndTheWindowIsAskedOnce()
    {
        var window = new Window();
        var seen = new List<int>();
        var arrivals = new Arrivals<int>(window.Ask, seen.Add, TimeSpan.FromMilliseconds(8), () => window.Now);
        for (var i = 0; i < 100; i++) arrivals.Add(i);
        Assert.Single(window.Asked);
        Assert.Empty(seen);
        window.RunAll();
        Assert.Equal(Enumerable.Range(0, 100), seen);
        Assert.Equal(0, arrivals.Count);
    }

    [Fact]
    public void ATurnThatHasLastedLongEnoughLeavesTheRestForTheNext()
    {
        var window = new Window();
        var seen = new List<int>();
        Arrivals<int>? arrivals = null;
        // Each arrival takes three milliseconds to deal with.
        arrivals = new Arrivals<int>(window.Ask, value =>
        {
            seen.Add(value);
            window.Now += Milliseconds(3);
        }, TimeSpan.FromMilliseconds(8), () => window.Now);
        for (var i = 0; i < 10; i++) arrivals.Add(i);
        window.RunOne();
        // Three were dealt with before the turn was over: 3, 6 and 9 milliseconds.
        Assert.Equal([0, 1, 2], seen);
        // And the window was asked again for the rest, saying so: a key or a click may go before it.
        Assert.Single(window.Asked);
        Assert.Equal([false, true], window.Again);
        window.RunAll();
        Assert.Equal(Enumerable.Range(0, 10), seen);
    }

    [Fact]
    public void WhileItIsBehindEveryAskingSaysItIsAskingAgain()
    {
        var window = new Window();
        var seen = new List<int>();
        Arrivals<int>? arrivals = null;
        // Each arrival takes five milliseconds to deal with, and the third brings another.
        arrivals = new Arrivals<int>(window.Ask, value =>
        {
            seen.Add(value);
            window.Now += Milliseconds(5);
            if (value == 2) arrivals!.Add(100);
        }, TimeSpan.FromMilliseconds(8), () => window.Now);
        for (var i = 0; i < 6; i++) arrivals.Add(i);
        // The first turn runs out after two, and asks again.
        window.RunOne();
        Assert.Equal([0, 1], seen);
        Assert.Equal([false, true], window.Again);
        // In the second, what the third brings asks too, and as one asking again:
        // asked as a first asking, it would go before the keys and clicks the flood is giving way to.
        window.RunOne();
        Assert.Equal([false, true, true], window.Again);
        window.RunAll();
        Assert.Equal([0, 1, 2, 3, 4, 5, 100], seen);
        // With everything dealt with, the next arrival is asked for as promptly as any.
        arrivals.Add(200);
        Assert.False(window.Again[^1]);
        window.RunAll();
        Assert.Equal(200, seen[^1]);
    }

    [Fact]
    public void WhatArrivesWhileOneIsBeingDealtWithIsNotLeftWaiting()
    {
        var window = new Window();
        var seen = new List<int>();
        Arrivals<int>? arrivals = null;
        arrivals = new Arrivals<int>(window.Ask, value =>
        {
            seen.Add(value);
            // Dealing with the first brings another, as an answer brings a question.
            if (value == 0) arrivals!.Add(1);
        }, TimeSpan.FromMilliseconds(8), () => window.Now);
        arrivals.Add(0);
        window.RunAll();
        Assert.Equal([0, 1], seen);
    }

    [Fact]
    public void AnArrivalFromAnotherThreadIsDealtWith()
    {
        var window = new Window();
        var seen = new List<int>();
        var gate = new object();
        var arrivals = new Arrivals<int>((turn, _) => { lock (gate) window.Asked.Enqueue(turn); }, seen.Add, TimeSpan.FromMilliseconds(8));
        var threads = Enumerable.Range(0, 4).Select(t => new Thread(() =>
        {
            for (var i = 0; i < 500; i++) arrivals.Add(t * 1000 + i);
        })).ToList();
        threads.ForEach(thread => thread.Start());
        threads.ForEach(thread => thread.Join());
        while (true)
        {
            Action? turn;
            lock (gate) turn = window.Asked.Count > 0 ? window.Asked.Dequeue() : null;
            if (turn is null) break;
            turn();
        }
        Assert.Equal(2000, seen.Count);
        // Each thread's own arrivals keep their order.
        for (var t = 0; t < 4; t++) Assert.Equal(Enumerable.Range(t * 1000, 500), seen.Where(value => value / 1000 == t));
    }

    // ----- What is printed -----

    [Fact]
    public void AChannelKeepsWhatIsPrintedAndSaysWhereItStartsAndEnds()
    {
        var output = new OutputStore();
        var heard = new List<string>();
        output.Changed += heard.Add;
        output.Append("Server", "one\n");
        output.Append("Server", "two\n");
        output.Append("Other", "x");
        output.Append("Server", "");
        Assert.Equal(["Server", "Other"], output.Order);
        Assert.Equal("one\ntwo\n", output.Contents("Server"));
        Assert.Equal((0, 8), output.Span("Server"));
        Assert.Equal("two\n", output.From("Server", 4));
        Assert.Equal("", output.From("Server", 8));
        Assert.Equal("", output.Contents("Nobody"));
        Assert.Equal((0, 0), output.Span("Nobody"));
        Assert.Equal(["Server", "Server", "Other"], heard);
    }

    [Fact]
    public void AChannelThatGrowsPastItsLimitLetsGoOfItsOldestQuarterAndCountsOn()
    {
        var output = new OutputStore();
        var line = new string('a', 99) + "\n";
        var written = 0L;
        for (var i = 0; i < 5000; i++)
        {
            output.Append("Server", line);
            written += line.Length;
            Assert.True(output.Contents("Server").Length <= OutputStore.Limit);
        }
        var (start, end) = output.Span("Server");
        Assert.Equal(written, end);
        Assert.True(start > 0);
        Assert.Equal(end - start, output.Contents("Server").Length);
        // A view that showed everything up to a place takes only what came after it,
        Assert.Equal(line, output.From("Server", end - line.Length));
        // and one that showed what has gone since is given what is left, from its start.
        Assert.Equal(output.Contents("Server"), output.From("Server", 0));
    }

    [Fact]
    public void AClearedChannelStartsAgainWhereItEnded()
    {
        var output = new OutputStore();
        output.Append("Server", "one\n");
        output.Clear("Server");
        Assert.Equal("", output.Contents("Server"));
        Assert.Equal((4, 4), output.Span("Server"));
        output.Append("Server", "two\n");
        Assert.Equal((4, 8), output.Span("Server"));
        Assert.Equal("two\n", output.From("Server", 4));
    }

    // ----- Git, after files changed -----

    private static GitStatus Status(string? oid = "abc", params GitFile[] files) =>
        new(true, @"C:\work\repo", "main", oid, "origin/main", 0, 0, [.. files]);

    [Fact]
    public void TwoAnswersFromGitAreTheSameOnlyIfEverythingInThemIs()
    {
        var modified = new GitFile("src/a.rs", ".", "M", null, false);
        Assert.True(GitChanges.Same(Status("abc", modified), Status("abc", modified with { })));
        Assert.True(GitChanges.Same(GitStatus.None, GitStatus.None));
        Assert.False(GitChanges.Same(Status("abc", modified), Status("def", modified)));
        Assert.False(GitChanges.Same(Status("abc", modified), Status("abc")));
        Assert.False(GitChanges.Same(Status("abc", modified), Status("abc", modified with { X = "M", Y = "." })));
        Assert.False(GitChanges.Same(Status("abc"), Status("abc") with { Ahead = 1 }));
        Assert.False(GitChanges.Same(Status("abc"), Status("abc") with { Branch = "topic" }));
        Assert.False(GitChanges.Same(Status("abc"), GitStatus.None));
    }

    [Fact]
    public void OnlyTheFilesThatSayWhereARepositoryStandsAreGitsOwn()
    {
        Assert.True(GitChanges.IsGitsOwn(@"C:\work\repo\.git\HEAD"));
        Assert.True(GitChanges.IsGitsOwn(@"C:\work\repo\.git\index"));
        Assert.True(GitChanges.IsGitsOwn(@"C:\work\repo\.git\refs\heads\main"));
        Assert.True(GitChanges.IsGitsOwn(@"C:\work\repo\.git\refs\remotes\origin\main"));
        Assert.False(GitChanges.IsGitsOwn(@"C:\work\repo\.git\objects\ab\cdef"));
        Assert.False(GitChanges.IsGitsOwn(@"C:\work\repo\.git\index.lock"));
        // A working copy kept inside the workspace has its own, which are not this one's.
        Assert.False(GitChanges.IsGitsOwn(@"C:\work\repo\.git\worktrees\other\HEAD"));
        Assert.False(GitChanges.IsGitsOwn(@"C:\work\repo\src\HEAD"));
    }

    [Fact]
    public void AChangeTouchesWhatGitListsOnlyIfItIsOneOfThoseFiles()
    {
        var status = Status("abc",
            new GitFile("src/a.rs", ".", "M", null, false),
            new GitFile("new-folder/", "?", "?", null, false),
            new GitFile("moved.rs", "R", ".", "was.rs", false));
        const string workspace = @"C:\work\repo";
        // A build's files, which git ignores and so does not list.
        Assert.False(GitChanges.Touches(status, [@"C:\work\repo\target\debug\a.o", @"C:\work\repo\build\x.dll"], workspace));
        Assert.True(GitChanges.Touches(status, [@"C:\work\repo\target\a.o", @"C:\work\repo\src\a.rs"], workspace));
        Assert.True(GitChanges.Touches(status, [@"c:\WORK\repo\SRC\A.rs"], workspace));
        // A folder git lists as new is one line whatever is in it: a working copy built inside one touches nothing.
        Assert.False(GitChanges.Touches(status, [@"C:\work\repo\new-folder\deep\file.txt"], workspace));
        Assert.False(GitChanges.Touches(status, [@"C:\work\repo\new-folder"], workspace));
        Assert.True(GitChanges.Touches(status, [@"C:\work\repo\was.rs"], workspace));
        Assert.False(GitChanges.Touches(status, [@"C:\work\repo\new-folder-beside\file.txt"], workspace));
        Assert.False(GitChanges.Touches(status, [@"C:\work\repo\src\b.rs"], workspace));
        // Nothing is listed, so nothing listed can have been touched,
        Assert.False(GitChanges.Touches(Status("abc"), [@"C:\work\repo\src\a.rs"], workspace));
        // but with no paths named, or too many to go through, anything may have changed.
        Assert.True(GitChanges.Touches(Status("abc"), [], workspace));
        Assert.True(GitChanges.Touches(status, [.. Enumerable.Range(0, GitChanges.MostPaths + 1).Select(i => $@"C:\work\repo\target\{i}.o")], workspace));
    }
}
