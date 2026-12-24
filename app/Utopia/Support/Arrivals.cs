using System.Collections.Concurrent;
using System.Diagnostics;

namespace Utopia.Support;

/// <summary>
/// Things that arrive on other threads and are dealt with on the window's,
/// in the order they came, a few milliseconds' worth at a time.
///
/// Each used to be handed to the window's thread by itself, as a task of
/// its queue ahead of every key and click. Four thousand lines printed by
/// an extension at once were then four thousand tasks, and the window
/// answered nothing until the last of them was done: three seconds, in the
/// check that found it. Here the window's thread is asked once, takes what
/// has come for one short turn, and if more is still waiting when the turn
/// is over asks again, saying that it is asking again: the asker then gives
/// way to keys, clicks and the drawing, which are answered between turns.
/// What arrives a little at a time is dealt with as promptly as before.
/// </summary>
/// <param name="ask">Has the window's thread call what it is given, once, when its turn comes. The flag is true when the turn before ran out with more still waiting.</param>
/// <param name="deliver">Deals with one arrival, on the window's thread.</param>
/// <param name="turn">How long one turn may last before the rest waits for the next.</param>
/// <param name="clock">The time now, as <see cref="Stopwatch.GetTimestamp"/> counts it. A test gives its own.</param>
internal sealed class Arrivals<T>(Action<Action, bool> ask, Action<T> deliver, TimeSpan turn, Func<long>? clock = null)
{
    private readonly ConcurrentQueue<T> waiting = new();
    private readonly Func<long> clock = clock ?? Stopwatch.GetTimestamp;
    /// <summary>1 while the window's thread has been asked for a turn that has not begun.</summary>
    private int asked;
    /// <summary>
    /// True from a turn that ran out with more waiting until a turn that
    /// dealt with everything: meanwhile every asking, one made by a new
    /// arrival too, says it is asking again.
    /// </summary>
    private volatile bool behind;

    /// <summary>How many are waiting for a turn.</summary>
    public int Count => waiting.Count;

    /// <summary>Something arrived. Called on any thread.</summary>
    public void Add(T arrival)
    {
        waiting.Enqueue(arrival);
        Ask(again: behind);
    }

    private void Ask(bool again)
    {
        if (Interlocked.Exchange(ref asked, 1) == 1) return;
        ask(Turn, again);
    }

    /// <summary>One turn, on the window's thread.</summary>
    private void Turn()
    {
        // From here on another turn can be asked for. Dealing with an
        // arrival may itself run the queue (a question put to the person
        // does), and what arrives meanwhile must not wait for the answer.
        Interlocked.Exchange(ref asked, 0);
        var began = clock();
        while (waiting.TryDequeue(out var arrival))
        {
            deliver(arrival);
            if (Stopwatch.GetElapsedTime(began, clock()) < turn) continue;
            behind = !waiting.IsEmpty;
            if (behind) Ask(again: true);
            return;
        }
        behind = false;
    }
}
