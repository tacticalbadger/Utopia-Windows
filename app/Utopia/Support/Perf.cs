using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Windows.Threading;

namespace Utopia.Support;

/// <summary>
/// How long things take, said in the log, so that a slow start or a window
/// that hangs on somebody's PC can be read from it afterwards. Two questions
/// are answered there: what the time before the first window went on
/// ("start: ..."), and what kept the window's thread from answering
/// ("ui: kept waiting ...").
///
/// The second is found by asking: another thread asks the window's thread
/// for a word many times a second, at the priority a key or a click is
/// answered at, and times the answer. While an answer is late it looks at
/// what that thread said it was doing, which it says in passing and for
/// next to nothing: the task of its queue it is carrying out, the call into
/// the core it is making, the key or click it is handling.
/// </summary>
internal static class Perf
{
    // ----- The way to the first window -----

    private static readonly long Began = Stopwatch.GetTimestamp();
    private static readonly List<(string What, double At)> Marks = [];
    private static bool startSaid;

    /// <summary>Milliseconds since the app's own code began.</summary>
    public static double Now => Stopwatch.GetElapsedTime(Began).TotalMilliseconds;

    /// <summary>
    /// How long the process had been running when the app's own code began:
    /// the runtime and the window system loading themselves. Read from the
    /// clock, the only number here that is.
    /// </summary>
    private static readonly double BeforeTheApp = MillisecondsBeforeTheApp();

    private static double MillisecondsBeforeTheApp()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            var ran = (DateTime.Now - process.StartTime).TotalMilliseconds;
            // A clock put right in that moment would give nonsense.
            return ran is >= 0 and < 120_000 ? ran : 0;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>Touches the class, so that its clock starts when the app does.</summary>
    public static void Begin() => _ = Began;

    /// <summary>A step on the way to the first window is over.</summary>
    public static void Mark(string what)
    {
        lock (Marks)
        {
            if (!startSaid) Marks.Add((what, Now));
        }
    }

    /// <summary>
    /// Says, once, how long the way to the first window was and what each
    /// step of it took: "start: the window after 1,240 ms (before the app
    /// 180, themes 12, ...)".
    /// </summary>
    public static void SayStart(string reached)
    {
        List<(string What, double At)> steps;
        lock (Marks)
        {
            if (startSaid) return;
            startSaid = true;
            steps = [.. Marks];
        }
        var parts = new List<string> { $"before the app {Whole(BeforeTheApp)}" };
        double last = 0;
        foreach (var (what, at) in steps)
        {
            parts.Add($"{what} {Whole(at - last)}");
            last = at;
        }
        Log.Info($"start: {reached} after {Whole(BeforeTheApp + Now)} ms ({string.Join(", ", parts)})");
    }

    /// <summary>Says how long after the start something later came: the first drawing, the first idle moment.</summary>
    public static void SayLater(string reached) => Log.Info($"start: {reached} after {Whole(BeforeTheApp + Now)} ms");

    private static readonly HashSet<string> Said = [];

    /// <summary>
    /// As <see cref="SayLater"/>, the first time it is asked for each thing
    /// and never again: the first words in a terminal, the extensions ready,
    /// the first page shown. Only in the first two minutes: after that it is
    /// not the start that is being timed.
    /// </summary>
    public static void SayOnce(string reached)
    {
        if (Now > 120_000) return;
        lock (Said)
        {
            if (!Said.Add(reached)) return;
        }
        SayLater(reached);
    }

    private static string Whole(double milliseconds) => Math.Round(milliseconds).ToString("#,0", CultureInfo.InvariantCulture);

    // ----- What the window's thread is doing -----

    /// <summary>
    /// What the window's thread says it is doing: a name, or a thing a name
    /// can be had from (a delegate, a task of the queue). Read by the
    /// watching thread, and only when an answer is late.
    /// </summary>
    private static volatile object? doing;
    private static volatile DispatcherOperation? operation;
    private static Thread? windowThread;

    /// <summary>What <see cref="Doing"/> hands back: put away, it says the thread is doing what it did before.</summary>
    public readonly struct Scope(object? before, bool mine) : IDisposable
    {
        public void Dispose()
        {
            if (mine) doing = before;
        }
    }

    /// <summary>
    /// The window's thread is doing this until what is returned is put away.
    /// On any other thread it does nothing. <paramref name="what"/> is a
    /// name, or a delegate whose method names it.
    /// </summary>
    public static Scope Doing(object what)
    {
        if (!ReferenceEquals(Thread.CurrentThread, windowThread)) return default;
        var before = doing;
        doing = what;
        return new Scope(before, true);
    }

    // ----- How often -----

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> Counts = new();
    private static long allocatedBefore;
    private static int collectionsBefore;

    /// <summary>
    /// Something that costs was done once more: git was asked how things
    /// stand, a pane read everything again. A scripted run asks how often
    /// (<see cref="TakeCounts"/>), to check that a load does not set off
    /// more of it than it should.
    /// </summary>
    public static void Count(string what) => Counts.AddOrUpdate(what, 1, (_, known) => known + 1);

    /// <summary>How often each thing was done since this was last asked, as "git status=3, graph=1".</summary>
    public static string TakeCounts()
    {
        var parts = new List<string>();
        // And what was made and thrown away meanwhile: megabytes of memory
        // handed out, and how often the whole of it was gone through.
        var allocated = GC.GetTotalAllocatedBytes(false);
        var collections = GC.CollectionCount(2);
        parts.Add($"allocated={(allocated - allocatedBefore) / 1_000_000} MB");
        parts.Add($"collections={collections - collectionsBefore}");
        (allocatedBefore, collectionsBefore) = (allocated, collections);
        foreach (var name in Counts.Keys.Order(StringComparer.Ordinal).ToList())
        {
            if (Counts.TryRemove(name, out var count)) parts.Add($"{name}={count}");
        }
        return string.Join(", ", parts);
    }

    // ----- Watching -----

    /// <summary>
    /// An answer later than this is said in the log: a fifth of a second,
    /// which a person notices. UTOPIA_WAITS_MS names another number of
    /// milliseconds, for hunting what is shorter.
    /// </summary>
    private static readonly TimeSpan Late = TimeSpan.FromMilliseconds(
        int.TryParse(Environment.GetEnvironmentVariable("UTOPIA_WAITS_MS"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var asked) && asked is >= 10 and <= 60_000
            ? asked
            : 200);
    private static readonly TimeSpan Beat = TimeSpan.FromMilliseconds(Math.Clamp(Late.TotalMilliseconds / 4, 5, 50));
    /// <summary>No more lines than this in one run: a log is not a place for the same thing a thousand times.</summary>
    private const int MostLines = 400;

    private static int lines;
    private static bool watching;
    private static int waits;
    private static long longest;
    private static long answers, answerTicks, slowestAnswer;

    /// <summary>
    /// How promptly the window's thread answered since this was last asked:
    /// how many times it was asked, and the mean and the slowest answer in
    /// milliseconds. Finer than <see cref="TakeWaits"/>, which counts only
    /// the answers a person would call a hang.
    /// </summary>
    public static (long Count, double Mean, double Slowest) TakeAnswers()
    {
        var count = Interlocked.Exchange(ref answers, 0);
        var ticks = Interlocked.Exchange(ref answerTicks, 0);
        var slowest = Interlocked.Exchange(ref slowestAnswer, 0);
        double Milliseconds(long t) => t * 1000.0 / Stopwatch.Frequency;
        return (count, count == 0 ? 0 : Milliseconds(ticks) / count, Milliseconds(slowest));
    }

    /// <summary>
    /// How many times the window was kept waiting since this was last asked,
    /// and the longest of them in milliseconds. For a scripted run: a check
    /// does something heavy and then asks.
    /// </summary>
    public static (int Count, long Longest) TakeWaits() =>
        (Interlocked.Exchange(ref waits, 0), Interlocked.Exchange(ref longest, 0));

    /// <summary>
    /// Starts watching the thread this is called on, which is the window's.
    /// From now on a wait of a fifth of a second or more is said in the log,
    /// with what the thread was doing while it lasted.
    /// </summary>
    public static void Watch(Dispatcher dispatcher)
    {
        if (watching) return;
        watching = true;
        windowThread = dispatcher.Thread;
        dispatcher.Hooks.OperationStarted += (_, e) => operation = e.Operation;
        dispatcher.Hooks.OperationCompleted += (_, _) => operation = null;
        dispatcher.Hooks.OperationAborted += (_, _) => operation = null;
        // A key or a click is handled as it arrives, not as a task of the queue.
        var input = InputManager.Current;
        input.PreProcessInput += (_, e) =>
        {
            if (doing is null or InputEventArgs) doing = e.StagingItem.Input;
        };
        input.PostProcessInput += (_, e) =>
        {
            if (ReferenceEquals(doing, e.StagingItem.Input)) doing = null;
        };
        new Thread(() => Ask(dispatcher)) { IsBackground = true, Name = "Utopia: is the window answering", Priority = ThreadPriority.AboveNormal }.Start();
    }

    private static void Ask(Dispatcher dispatcher)
    {
        var asked = 0L;         // when the question now waiting was asked; 0 when none is
        var answered = 0L;      // set by the window's thread
        string? seen = null;    // what the thread was doing when the answer was first late
        var beat = Stopwatch.GetTimestamp();
        while (!dispatcher.HasShutdownStarted)
        {
            Thread.Sleep(Beat);
            var now = Stopwatch.GetTimestamp();
            // This thread itself was held up: the PC slept, or a debugger
            // stopped everything. Whatever was being timed means nothing.
            var held = Stopwatch.GetElapsedTime(beat, now) > TimeSpan.FromSeconds(2);
            beat = now;
            if (held)
            {
                asked = 0;
                seen = null;
                continue;
            }
            if (asked != 0)
            {
                var reply = Interlocked.Read(ref answered);
                if (reply >= asked)
                {
                    var waited = Stopwatch.GetElapsedTime(asked, reply);
                    Interlocked.Increment(ref answers);
                    Interlocked.Add(ref answerTicks, reply - asked);
                    if (reply - asked > Interlocked.Read(ref slowestAnswer)) Interlocked.Exchange(ref slowestAnswer, reply - asked);
                    if (waited >= Late) Say(waited, seen);
                    asked = 0;
                    seen = null;
                }
                else if (seen is null && Stopwatch.GetElapsedTime(asked, now) >= Late)
                {
                    seen = WhatItIsDoing();
                }
                continue;
            }
            asked = now;
            try
            {
                // At the lowest priority that is never put off: a key or a
                // click waits for every task above it, the drawing among
                // them, and so does this. One step lower, at the priority
                // named for input, a task is also put off for as long as
                // input is waiting to be read: the answer would be late
                // whenever the pointer was moving, with nothing held up.
                dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => Interlocked.Exchange(ref answered, Stopwatch.GetTimestamp()));
            }
            catch (InvalidOperationException) { return; }
        }
    }

    private static void Say(TimeSpan waited, string? what)
    {
        Interlocked.Increment(ref waits);
        var milliseconds = (long)waited.TotalMilliseconds;
        long seen;
        while ((seen = Interlocked.Read(ref longest)) < milliseconds && Interlocked.CompareExchange(ref longest, milliseconds, seen) != seen) { }
        var count = Interlocked.Increment(ref lines);
        if (count > MostLines) return;
        Log.Info($"ui: kept waiting {Whole(waited.TotalMilliseconds)} ms{(what is null ? "" : ": " + what)}");
        if (count == MostLines) Log.Info("ui: that is enough of those for one run; no more are written");
    }

    /// <summary>What the window's thread says it is doing now, in words. Called from the watching thread.</summary>
    private static string? WhatItIsDoing()
    {
        var parts = new List<string>();
        if (Name(doing) is { } inner) parts.Add(inner);
        if (operation is { } task && TaskName(task) is { } outer && !parts.Contains(outer)) parts.Add("in " + outer);
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    private static string? Name(object? what) => what switch
    {
        null => null,
        string name => name,
        Delegate work => MethodName(work.Method),
        KeyEventArgs key => $"the key {(key.Key == Key.System ? key.SystemKey : key.Key)} ({key.RoutedEvent?.Name})",
        MouseButtonEventArgs button => $"a press of the {button.ChangedButton} button ({button.RoutedEvent?.Name})",
        MouseWheelEventArgs => "the wheel",
        InputEventArgs input => input.RoutedEvent?.Name is { } routed ? $"input ({routed})" : "input",
        _ => what.GetType().Name,
    };

    private static readonly FieldInfo? TaskMethod = typeof(DispatcherOperation).GetField("_method", BindingFlags.Instance | BindingFlags.NonPublic);

    /// <summary>
    /// The method a task of the queue runs. The queue keeps it to itself, so
    /// it is asked for by name: if that name ever changes, the task is
    /// simply not named.
    /// </summary>
    private static string? TaskName(DispatcherOperation task)
    {
        try { return TaskMethod?.GetValue(task) is Delegate work ? MethodName(work.Method) : null; }
        catch (Exception error) when (error is FieldAccessException or TargetException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// A method as a person would name it: "WorkspaceController.Refresh" for
    /// the compiler's "Utopia.WorkspaceController+&lt;&gt;c__DisplayClass4_0.&lt;Refresh&gt;b__1".
    /// </summary>
    internal static string MethodName(MethodInfo method)
    {
        var type = method.DeclaringType;
        // What the compiler makes for a lambda lives in a class inside the one that wrote it.
        while (type is { DeclaringType: not null } && type.Name.StartsWith('<')) type = type.DeclaringType;
        var name = method.Name;
        var open = name.IndexOf('<');
        var close = name.IndexOf('>');
        if (open >= 0 && close > open + 1) name = name[(open + 1)..close];
        var owner = type?.Name ?? "";
        var plus = owner.IndexOf('+');
        if (plus >= 0) owner = owner[..plus];
        return owner.Length == 0 ? name : $"{owner}.{name}";
    }
}
