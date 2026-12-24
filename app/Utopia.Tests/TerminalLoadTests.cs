using System.Diagnostics;
using System.Text;
using Utopia.Terminal;

namespace Utopia.Tests;

/// <summary>
/// A terminal under a program that prints without end: the lines kept to
/// scroll back to, a line that leaves being used again, and the turns in
/// which the window's thread takes the output in.
/// </summary>
public class TerminalLoadTests
{
    private static TerminalEmulator Fed(int cols, int rows, string text)
    {
        var terminal = new TerminalEmulator(cols, rows);
        terminal.Feed(Encoding.UTF8.GetBytes(text));
        return terminal;
    }

    private static void Feed(TerminalEmulator terminal, string text) => terminal.Feed(Encoding.UTF8.GetBytes(text));

    private static string Text(TerminalEmulator terminal, int line) =>
        new string([.. terminal.Line(line)!.Cells.Where(cell => cell.Width != 0).Select(cell => (char)cell.Rune)]).TrimEnd();

    private static string Numbered(int from, int count) =>
        string.Concat(Enumerable.Range(from, count).Select(number => $"n{number}\r\n"));

    // ----- The lines kept to scroll back to -----

    [Fact]
    public void WhileTheyGrowTheLinesKeptAreEveryLineInOrder()
    {
        // A thousand lines: more than the room the keeping starts with, twice over.
        var terminal = Fed(20, 5, Numbered(0, 1000));
        // The screen shows the last four and the line the cursor is on; the rest scrolled away.
        Assert.Equal(996, terminal.ScrollbackCount);
        for (var back = 1; back <= 996; back++) Assert.Equal($"n{996 - back}", Text(terminal, -back));
        Assert.Null(terminal.Line(-997));
        Assert.Equal("n996", Text(terminal, 0));
        Assert.Equal("n999", Text(terminal, 3));
    }

    [Fact]
    public void NoMoreLinesAreKeptThanTheMostAndTheyAreTheNewest()
    {
        var most = TerminalEmulator.MaxScrollback;
        var total = most * 2 + 537;
        var terminal = Fed(20, 5, Numbered(0, total));
        Assert.Equal(most, terminal.ScrollbackCount);
        // total - 4 lines have scrolled away; the newest of them is the one before the screen's first.
        var newest = total - 5;
        Assert.Equal($"n{newest}", Text(terminal, -1));
        Assert.Equal($"n{newest - 1}", Text(terminal, -2));
        Assert.Equal($"n{newest - most / 2}", Text(terminal, -1 - most / 2));
        Assert.Equal($"n{newest - most + 1}", Text(terminal, -most));
        Assert.Null(terminal.Line(-most - 1));

        // And it goes on so: every line printed after takes the place of the oldest.
        Feed(terminal, Numbered(total, 3));
        Assert.Equal(most, terminal.ScrollbackCount);
        Assert.Equal($"n{newest + 3}", Text(terminal, -1));
        Assert.Equal($"n{newest - most + 4}", Text(terminal, -most));
    }

    [Fact]
    public void ForgettingTheLinesKeptEmptiesThemAndTheyFillAgain()
    {
        var terminal = Fed(20, 5, Numbered(0, 700));
        Assert.Equal(696, terminal.ScrollbackCount);
        Feed(terminal, "\u001b[3J");
        Assert.Equal(0, terminal.ScrollbackCount);
        Assert.Null(terminal.Line(-1));
        Feed(terminal, Numbered(700, 10));
        Assert.Equal(10, terminal.ScrollbackCount);
        Assert.Equal("n705", Text(terminal, -1));
        Assert.Equal("n696", Text(terminal, -10));
    }

    // ----- A line that leaves is used again -----

    [Fact]
    public void ALineUsedAgainComesBackBlank()
    {
        var most = TerminalEmulator.MaxScrollback;
        var terminal = new TerminalEmulator(10, 3);
        // Every line is full of red letters and runs on into the next, until
        // the keeping is full and the lines that leave it are used again.
        var full = "\u001b[31;44m" + new string('x', 10);
        for (var i = 0; i < most + 50; i++) Feed(terminal, full);
        Assert.Equal(most, terminal.ScrollbackCount);
        // A new line with the pen put back: it must hold nothing of the line it was.
        Feed(terminal, "\u001b[0m\r\n\r\n\r\n");
        var bottom = terminal.Line(2)!;
        Assert.False(bottom.Wrapped);
        Assert.All(bottom.Cells, cell =>
        {
            Assert.Equal(' ', cell.Rune);
            Assert.Equal(-1, cell.Fg);
            Assert.Equal(-1, cell.Bg);
            Assert.Equal(0, cell.Flags);
            Assert.Equal(1, cell.Width);
        });
        // And one made while a background is set has that background, as a new line has.
        Feed(terminal, "\u001b[42m\r\n");
        Assert.All(terminal.Line(2)!.Cells, cell => Assert.Equal(2, cell.Bg));
    }

    [Fact]
    public void ALineKeptToScrollBackToIsNotTheOneOnTheScreen()
    {
        // Used again too soon, a kept line would change when the screen is written on.
        var most = TerminalEmulator.MaxScrollback;
        var terminal = Fed(20, 3, Numbered(0, most + 100));
        var kept = Enumerable.Range(1, most).Select(back => terminal.Line(-back)!).ToHashSet();
        Assert.Equal(most, kept.Count);
        for (var row = 0; row < 3; row++) Assert.DoesNotContain(terminal.Line(row)!, kept);
        Feed(terminal, "on the screen");
        Assert.Equal($"n{most + 97}", Text(terminal, -1));
    }

    [Fact]
    public void LinesThatScrollInsideARegionAreRightAndNoneIsKept()
    {
        var terminal = Fed(10, 5, "a\r\nb\r\nc\r\nd\r\ne");
        // Rows 2 to 4 scroll by themselves: up by one, then down by two.
        Feed(terminal, "\u001b[2;4r\u001b[4;1H\n");
        Assert.Equal(["a", "c", "d", "", "e"], Enumerable.Range(0, 5).Select(row => Text(terminal, row)));
        Feed(terminal, "\u001b[2;1H\u001bM\u001bM");
        Assert.Equal(["a", "", "", "c", "e"], Enumerable.Range(0, 5).Select(row => Text(terminal, row)));
        Assert.Equal(0, terminal.ScrollbackCount);
    }

    // ----- The turns the output is taken in -----

    /// <summary>A pump whose turns are run by the test, on a clock the test moves.</summary>
    private sealed class Harness
    {
        public readonly List<string> Delivered = [];
        public readonly Queue<Action> Asked = new();
        public long Clock;
        /// <summary>How far the clock moves for each piece handed over.</summary>
        public long Each;
        public readonly OutputPump Pump;

        public Harness()
        {
            Pump = new OutputPump(bytes =>
            {
                Delivered.Add(Encoding.ASCII.GetString(bytes));
                Clock += Each;
            });
            Pump.Later = Asked.Enqueue;
            Pump.Now = () => Clock;
        }

        public void Add(params string[] pieces)
        {
            foreach (var piece in pieces) Pump.Add(Encoding.ASCII.GetBytes(piece));
        }

        /// <summary>Runs one turn that was asked for.</summary>
        public void Turn() => Asked.Dequeue()();
    }

    private static readonly long TurnTicks = (long)(OutputPump.Turn.TotalSeconds * Stopwatch.Frequency);

    [Fact]
    public void OutputWaitsForATurnAndOneTurnIsAskedForHoweverMuchArrives()
    {
        var harness = new Harness();
        harness.Add("a", "b", "c");
        Assert.Empty(harness.Delivered);
        Assert.Single(harness.Asked);
        harness.Turn();
        Assert.Equal(["a", "b", "c"], harness.Delivered);
        // Everything was taken: no other turn is asked for until more arrives.
        Assert.Empty(harness.Asked);
        harness.Add("d");
        Assert.Single(harness.Asked);
        harness.Turn();
        Assert.Equal(["a", "b", "c", "d"], harness.Delivered);
    }

    [Fact]
    public void ATurnGivesWayWhenItsTimeIsUpAndTheNextTakesTheRest()
    {
        // Each piece takes four tenths of a turn: the third ends the turn.
        var harness = new Harness { Each = TurnTicks * 4 / 10 };
        harness.Add("1", "2", "3", "4", "5", "6", "7");
        harness.Turn();
        Assert.Equal(["1", "2", "3"], harness.Delivered);
        Assert.Single(harness.Asked);
        // What arrives meanwhile goes to the end, and asks for no turn of its own.
        harness.Add("8");
        Assert.Single(harness.Asked);
        harness.Turn();
        Assert.Equal(["1", "2", "3", "4", "5", "6"], harness.Delivered);
        harness.Turn();
        Assert.Equal(["1", "2", "3", "4", "5", "6", "7", "8"], harness.Delivered);
        Assert.Empty(harness.Asked);
        Assert.Equal(0, harness.Pump.WaitingBytes);
    }

    [Fact]
    public void DrainingHandsOverEverythingAtOnceAndTheTurnAskedForFindsNothing()
    {
        var harness = new Harness { Each = TurnTicks };
        harness.Add("a", "b", "c");
        harness.Pump.Drain();
        Assert.Equal(["a", "b", "c"], harness.Delivered);
        harness.Turn();
        Assert.Equal(["a", "b", "c"], harness.Delivered);
        Assert.Empty(harness.Asked);
        // And the pump is as it was at the start: what arrives next asks for a turn.
        harness.Add("d");
        Assert.Single(harness.Asked);
        harness.Turn();
        Assert.Equal(["a", "b", "c", "d"], harness.Delivered);
    }

    [Fact]
    public async Task TheReaderIsHeldBackWhileTooMuchWaitsAndLetGoWhenATurnHasTakenIt()
    {
        var harness = new Harness();
        var megabyte = new byte[1024 * 1024];
        harness.Pump.Add(megabyte);
        harness.Pump.Add([1]);
        // More than may wait is waiting now: the next piece is not taken until a turn has made room.
        var reader = Task.Run(() => harness.Pump.Add([2]));
        Assert.NotSame(reader, await Task.WhenAny(reader, Task.Delay(400)));
        harness.Turn();
        Assert.Same(reader, await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(10))));
    }
}

/// <summary>What a worker keeps of a run's output, for a prime that attaches later.</summary>
public class RecentBytesTests
{
    [Fact]
    public void ManySmallPiecesLeaveTheNewestInOrder()
    {
        // Pieces of seven into room for a hundred: the end goes round the ring's edge again and again.
        var recent = new Utopia.Alliance.RecentBytes(100);
        var all = new List<byte>();
        for (var piece = 0; piece < 500; piece++)
        {
            var bytes = Enumerable.Range(0, 7).Select(i => (byte)((piece * 7 + i) % 251)).ToArray();
            recent.Append(bytes);
            all.AddRange(bytes);
            Assert.Equal(all.Skip(Math.Max(0, all.Count - 100)), recent.Bytes);
        }
    }

    [Fact]
    public void APieceLongerThanIsKeptLeavesItsEndAndWhatFollowsGoesAfterIt()
    {
        var recent = new Utopia.Alliance.RecentBytes(4);
        recent.Append([1, 2]);
        recent.Append([3, 4, 5, 6, 7, 8, 9]);
        Assert.Equal([6, 7, 8, 9], recent.Bytes);
        recent.Append([10]);
        Assert.Equal([7, 8, 9, 10], recent.Bytes);
        recent.Append([]);
        Assert.Equal([7, 8, 9, 10], recent.Bytes);
    }

    [Fact]
    public void WithNoRoomNothingIsKept()
    {
        var recent = new Utopia.Alliance.RecentBytes(0);
        recent.Append([1, 2, 3]);
        Assert.Empty(recent.Bytes);
    }
}
