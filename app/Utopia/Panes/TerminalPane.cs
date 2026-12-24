using System.ComponentModel;
using Utopia.Terminal;

namespace Utopia;

/// <summary>
/// Carries what a program prints from the thread that reads it to the
/// window's thread, and holds the reader back when the window cannot keep
/// up (a program that prints a whole file at once).
///
/// The window's thread takes it in turns of a few milliseconds, and each
/// turn waits its place behind keys, clicks and drawing. A program that
/// prints without end then slows nothing but itself: before, its output was
/// taken all at once and ahead of everything, and the whole window stood
/// still for as long as it came.
/// </summary>
internal sealed class OutputPump(Action<byte[]> deliver)
{
    /// <summary>How much may wait for the window before the reader is held back. What waits is still printed after Ctrl+C.</summary>
    private const int MostWaiting = 1024 * 1024;

    /// <summary>How long one turn on the window's thread goes on taking output in.</summary>
    internal static readonly TimeSpan Turn = TimeSpan.FromMilliseconds(6);

    private readonly object gate = new();
    private readonly Queue<byte[]> waiting = new();
    private int waitingBytes;
    private bool scheduled;

    /// <summary>
    /// Asks the window's thread for a turn. Below the priority of input, so
    /// that a key or a click, and the drawing they lead to, come first.
    /// A test puts its own in its place.
    /// </summary>
    internal Action<Action> Later = work =>
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted) return;
        dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, work);
    };

    /// <summary>The time now, in the stopwatch's ticks. A test puts its own in its place.</summary>
    internal Func<long> Now = System.Diagnostics.Stopwatch.GetTimestamp;

    /// <summary>Called on the reader's thread.</summary>
    public void Add(byte[] bytes)
    {
        lock (gate)
        {
            while (waitingBytes > MostWaiting) Monitor.Wait(gate, 250);
            waiting.Enqueue(bytes);
            waitingBytes += bytes.Length;
            if (scheduled) return;
            scheduled = true;
        }
        Later(Take);
    }

    /// <summary>How much is waiting for the window's thread.</summary>
    internal int WaitingBytes
    {
        get { lock (gate) return waitingBytes; }
    }

    private bool Next(out byte[] bytes)
    {
        lock (gate)
        {
            if (!waiting.TryDequeue(out bytes!))
            {
                scheduled = false;
                return false;
            }
            waitingBytes -= bytes.Length;
            Monitor.PulseAll(gate);
            return true;
        }
    }

    /// <summary>One turn: hands over what is waiting until the turn is up, then gives way and asks for another.</summary>
    private void Take()
    {
        var until = Now() + (long)(Turn.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        while (Next(out var bytes))
        {
            deliver(bytes);
            if (Now() < until) continue;
            // More may be waiting, and still is "scheduled": the next turn takes it.
            Later(Take);
            return;
        }
    }

    /// <summary>
    /// Hands over everything that is waiting, now, however long it takes:
    /// for when the program has ended and what it printed last must be
    /// there before anything is said of the ending. On the window's thread.
    /// </summary>
    public void Drain()
    {
        while (true)
        {
            byte[] bytes;
            lock (gate)
            {
                // Left "scheduled" as it is: a turn already asked for finds nothing and says so.
                if (!waiting.TryDequeue(out bytes!)) return;
                waitingBytes -= bytes.Length;
                Monitor.PulseAll(gate);
            }
            deliver(bytes);
        }
    }
}

/// <summary>A terminal running a shell in the workspace folder.</summary>
internal class TerminalPane : Pane
{
    public TerminalView Terminal { get; } = new();

    private readonly Grid container = new();
    private readonly Grid holder = new();
    private FrameworkElement? notice;
    private PseudoConsole? pty;
    private OutputPump? pump;
    private string? shellTitle;

    /// <summary>Where the shell starts; the workspace folder unless set.</summary>
    public string? Directory;
    public bool Started { get; private set; }
    public DateTime? StartedAt { get; private set; }
    /// <summary>Text waiting to be typed once the program is ready for it.</summary>
    protected List<string> Queued = [];
    /// <summary>A name given by whoever asked for the terminal (an extension, a debugger).</summary>
    public string? FixedTitle;
    /// <summary>A program to run in place of the shell.</summary>
    public (string Executable, List<string> Args)? CustomLaunch;
    public Dictionary<string, string> ExtraEnvironment = [];

    public TerminalPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        holder.Margin = new Thickness(0, 4, 0, 4);
        holder.Children.Add(Terminal);
        Grid.SetRow(holder, 0);
        container.Children.Add(holder);
        Terminal.Input = bytes => pty?.Write(bytes);
        Terminal.Resized = (cols, rows) => pty?.Resize(cols, rows);
        Terminal.TitleChanged = TitleDidChange;
        System.Windows.Automation.AutomationProperties.SetAutomationId(Terminal, "Terminal");
    }

    public override FrameworkElement View => container;
    public override string Title => FixedTitle ?? shellTitle ?? Ref.DefaultTitle;

    public override void Focus()
    {
        Terminal.Focus();
        Keyboard.Focus(Terminal);
    }

    /// <summary>The program a terminal runs when the settings name none: PowerShell, the newer one if it is installed.</summary>
    public static (string Program, List<string> Args) DefaultShell
    {
        get
        {
            var named = AppState.Shared.Settings.Shell.Trim();
            if (named.Length > 0)
            {
                var words = Shell.Words(named);
                if (words.Count > 0 && Shell.Which(words[0]) is { } chosen) return (chosen, words[1..]);
            }
            foreach (var name in new[] { "pwsh", "powershell" })
            {
                if (Shell.Which(name) is { } found) return (found, ["-NoLogo"]);
            }
            return (Environment.GetEnvironmentVariable("ComSpec") is { Length: > 0 } interpreter ? interpreter : "cmd.exe", []);
        }
    }

    /// <summary>The program and arguments this pane runs; null when the program could not be found.</summary>
    protected virtual (string Program, List<string> Args)? Launch
    {
        get
        {
            if (CustomLaunch is not { } custom) return DefaultShell;
            return Shell.Which(custom.Executable) is { } program ? (program, custom.Args) : null;
        }
    }

    /// <summary>Types text once the shell has had a moment to start.</summary>
    public void TypeWhenReady(string text)
    {
        Start();
        var wait = Math.Max(0, 1.2 - (DateTime.UtcNow - (StartedAt ?? DateTime.UtcNow)).TotalSeconds);
        if (wait <= 0) Type(text); else Ui.After(wait, () => Type(text));
    }

    /// <summary>
    /// Keeps the tab when the program ends, so that what it printed last can
    /// be read: for a program a debugger runs here.
    /// </summary>
    public bool KeepOpenWhenEnded;

    /// <summary>What to do when the program ends. A plain terminal closes its tab.</summary>
    protected virtual void Ended(int? exitCode)
    {
        if (KeepOpenWhenEnded)
        {
            ShowNotice(exitCode is { } code ? $"The program has ended (exit code {code})." : "The program has ended.", "Close", () => Workspace.RequestClose([Ref]));
            return;
        }
        Workspace.RequestClose([Ref]);
    }

    /// <summary>Whether the program starts as soon as the pane is first shown.</summary>
    protected virtual bool StartsOnShow => true;

    public override void DidShow()
    {
        if (StartsOnShow) Start();
    }

    /// <summary>The view the pane's own parts live in, for subclasses that add theirs.</summary>
    protected Grid Holder => holder;

    /// <summary>What a program started in a terminal is given as its environment.</summary>
    public static Dictionary<string, string> EnvironmentFor(IReadOnlyDictionary<string, string>? extra = null)
    {
        var environment = new Dictionary<string, string>(Shell.Environment, StringComparer.OrdinalIgnoreCase)
        {
            ["TERM_PROGRAM"] = "Utopia",
            ["COLORTERM"] = "truecolor",
        };
        if (extra is not null)
        {
            foreach (var (key, value) in extra) environment[key] = value;
        }
        return environment;
    }

    public void Start()
    {
        if (Started) return;
        WillStart();
        Started = true;
        StartedAt = DateTime.UtcNow;
        if (Launch is not var (program, args))
        {
            // Nothing to run: said as a program that ended at once.
            Ui.Post(() => Ended(127));
            return;
        }
        try
        {
            var folder = Directory ?? Workspace.Path;
            if (!Paths.IsDirectory(folder)) folder = AppPaths.Home;
            var console = PseudoConsole.Start(CommandLine.For(program, args), folder, EnvironmentFor(ExtraEnvironment), Terminal.Columns, Terminal.RowCount);
            var carrier = new OutputPump(bytes =>
            {
                Perf.SayOnce("a terminal had its first words");
                Terminal.Feed(bytes);
            });
            pty = console;
            pump = carrier;
            console.Output += carrier.Add;
            console.Exited += code => Ui.Post(() =>
            {
                if (!ReferenceEquals(pty, console)) return;
                carrier.Drain();
                pty = null;
                console.Dispose();
                Ended(code);
            });
        }
        catch (Win32Exception error)
        {
            Log.Error($"terminal: {program} could not be started", error);
            Terminal.Feed(System.Text.Encoding.UTF8.GetBytes($"{Paths.Name(program)} could not be started: {error.Message}\r\n"));
            Ui.Post(() => Ended(null));
        }
    }

    /// <summary>The process the terminal runs, for whoever lists what is running.</summary>
    public int? ProcessId => pty?.ProcessId;

    public bool IsRunning => pty is { HasExited: false };

    /// <summary>Starts the program again in a fresh terminal.</summary>
    public void Restart()
    {
        HideNotice();
        var old = pty;
        pty = null;
        old?.Dispose();
        Terminal.Reset();
        Started = false;
        Start();
        Focus();
    }

    /// <summary>Called just before the program starts.</summary>
    protected virtual void WillStart() { }

    private void HideNotice()
    {
        if (notice is null) return;
        container.Children.Remove(notice);
        notice = null;
    }

    public void ShowNotice(string message, string button, Action action)
    {
        HideNotice();
        var bar = new DockPanel { Background = T.B(K.SidebarBg), Height = 40, LastChildFill = false };
        var label = Make.Label(message, 12, color: K.SidebarFg);
        label.Margin = new Thickness(12, 0, 12, 0);
        bar.Children.Add(label);
        var press = Make.Button(button, action);
        System.Windows.Automation.AutomationProperties.SetName(press, button);
        bar.Children.Add(press);
        Grid.SetRow(bar, 1);
        container.Children.Add(bar);
        notice = bar;
    }

    public override void ApplyTheme()
    {
        var theme = T.C;
        container.Background = theme.B(K.TermBg);
        Terminal.SetColors(theme[K.TermFg], theme[K.TermBg], theme[K.Cursor], theme[K.Selection], theme.Ansi);
        Terminal.SetFont(ThemeManager.Shared.EditorFont, ThemeManager.Shared.TerminalFontSize);
        if (notice is Panel bar) bar.Background = theme.B(K.SidebarBg);
    }

    public override void Dispose()
    {
        var old = pty;
        pty = null;
        old?.Dispose();
    }

    /// <summary>Types text at the prompt, as if on the keyboard.</summary>
    public virtual void Type(string text) => Terminal.Type(text);

    private void TitleDidChange(string title)
    {
        var trimmed = title.Trim();
        // A shell on Windows names itself by its whole path; its name is enough for a tab.
        if (trimmed.Contains('\\') && trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) trimmed = Path.GetFileNameWithoutExtension(trimmed);
        shellTitle = trimmed.Length == 0 ? null : trimmed.Length > 40 ? trimmed[..40] : trimmed;
        Workspace.PaneChanged(this);
    }
}

/// <summary>
/// Claude Code, running in the workspace folder. It is the same <c>claude</c>
/// the user runs in a terminal, so it uses their sign-in and settings.
/// </summary>
internal sealed class ClaudePane : TerminalPane
{
    private StartPromptView? prompt;

    public ClaudePane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        Terminal.ShiftEnterIsNewLine = true;
    }

    protected override bool StartsOnShow => AppState.Shared.Settings.ClaudeAutoStart;

    /// <summary>
    /// Until Claude Code is started, the pane offers a button instead of
    /// launching a session in every workspace that happens to show it.
    /// </summary>
    public override void DidShow()
    {
        base.DidShow();
        if (!Started && prompt is null) ShowPrompt();
    }

    private void ShowPrompt()
    {
        var view = new StartPromptView("Claude Code", $"Runs in {Workspace.Name}, with your own sign-in.", "Start Claude Code", () =>
        {
            Start();
            Focus();
        });
        Holder.Children.Add(view);
        prompt = view;
    }

    protected override void WillStart()
    {
        if (prompt is null) return;
        Holder.Children.Remove(prompt);
        prompt = null;
    }

    public override void ApplyTheme()
    {
        base.ApplyTheme();
        prompt?.ApplyTheme();
    }

    public override string Title => "Claude";

    /// <summary>The Claude command in Settings as a program and its arguments; null when the program is not installed.</summary>
    public static (string Program, List<string> Args)? Command
    {
        get
        {
            var command = AppState.Shared.Settings.ClaudeCommand.Trim();
            var words = Shell.Words(command.Length == 0 ? "claude" : command);
            if (words.Count == 0) words = ["claude"];
            return Shell.Which(words[0]) is { } program ? (program, words[1..]) : null;
        }
    }

    protected override (string Program, List<string> Args)? Launch => Command;

    protected override void Ended(int? exitCode)
    {
        Queued = [];
        var message = exitCode == 127
            ? "The claude command was not found. Install Claude Code, or set the command in Settings."
            : "Claude Code has ended.";
        ShowNotice(message, "Start Again", Restart);
    }

    /// <summary>
    /// Text sent before Claude Code is ready to read it would be lost, so it
    /// waits a few seconds after launch.
    /// </summary>
    public override void Type(string text)
    {
        Start();
        var age = (DateTime.UtcNow - (StartedAt ?? DateTime.UtcNow)).TotalSeconds;
        var wait = Math.Max(0, 4 - age);
        if (wait <= 0 && Queued.Count == 0)
        {
            base.Type(text);
            Focus();
            return;
        }
        Queued.Add(text);
        Ui.After(wait, () =>
        {
            if (Queued.Count == 0) return;
            var all = string.Concat(Queued);
            Queued = [];
            base.Type(all);
            Focus();
        });
    }
}

/// <summary>A title, a line of explanation and one button, centred in a pane.</summary>
internal sealed class StartPromptView : Grid
{
    private readonly TextBlock title;
    private readonly TextBlock detail;

    public StartPromptView(string titleText, string detailText, string button, Action action)
    {
        title = new TextBlock { Text = titleText, FontFamily = Ui.Font, FontSize = 15, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap };
        detail = new TextBlock { Text = detailText, FontFamily = Ui.Font, FontSize = 12, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 16, 40) };
        stack.Children.Add(title);
        stack.Children.Add(detail);
        // With no title for it, there is nothing to press.
        if (button.Length > 0)
        {
            var press = Make.Button(button, action);
            press.HorizontalAlignment = HorizontalAlignment.Center;
            press.Margin = new Thickness(0, 18, 0, 0);
            press.FontSize = 13;
            press.Padding = new Thickness(16, 6, 16, 7);
            System.Windows.Automation.AutomationProperties.SetName(press, button);
            stack.Children.Add(press);
        }
        Children.Add(stack);
        ApplyTheme();
    }

    public string Detail
    {
        get => detail.Text;
        set => detail.Text = value;
    }

    public void ApplyTheme()
    {
        Background = T.B(K.TermBg);
        title.Foreground = T.B(K.TermFg);
        detail.Foreground = T.B(K.Muted);
    }
}
