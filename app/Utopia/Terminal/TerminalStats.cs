using System.Diagnostics;
using System.Globalization;

namespace Utopia.Terminal;

/// <summary>
/// What the terminals of the app have cost the window's thread since this
/// was last asked: how much they took in, how often they drew and how long
/// each kind of work took. A handful of additions for each piece of output
/// and each drawing, so it is always kept, and a scripted run asks for it
/// with "termstats".
/// </summary>
internal static class TerminalStats
{
    private static long bytes, turns, turnTicks, longestTurn, draws, drawTicks, longestDraw, rows;
    private static long since = Stopwatch.GetTimestamp();

    /// <summary>A turn of taking output in is over: how much it took, and since when.</summary>
    public static void Took(int count, long began)
    {
        var ticks = Stopwatch.GetTimestamp() - began;
        bytes += count;
        turns++;
        turnTicks += ticks;
        if (ticks > longestTurn) longestTurn = ticks;
    }

    /// <summary>A drawing is over: how many rows were drawn afresh, and since when.</summary>
    public static void Drew(int rowsDrawn, long began)
    {
        var ticks = Stopwatch.GetTimestamp() - began;
        draws++;
        rows += rowsDrawn;
        drawTicks += ticks;
        if (ticks > longestDraw) longestDraw = ticks;
    }

    private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>What was counted, in words, and the counts set back to nothing. On the window's thread, as the counting is.</summary>
    public static string Take()
    {
        var now = Stopwatch.GetTimestamp();
        var text = string.Create(CultureInfo.InvariantCulture,
            $"over={Milliseconds(now - since):0} ms bytes={bytes} turns={turns} taking={Milliseconds(turnTicks):0} ms longest={Milliseconds(longestTurn):0.0} ms "
            + $"draws={draws} rows={rows} drawing={Milliseconds(drawTicks):0} ms longest={Milliseconds(longestDraw):0.0} ms");
        bytes = turns = turnTicks = longestTurn = draws = drawTicks = longestDraw = rows = 0;
        since = now;
        return text;
    }
}
