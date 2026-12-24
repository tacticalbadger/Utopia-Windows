using Utopia.Alliance;
using Utopia.Terminal;

namespace Utopia;

internal enum RemoteShowingKind { Nothing, NoCounterpart, Unreachable, Idle, Starting, Attached, Ended, Failed }

/// <summary>
/// What the pane "Claude on &lt;worker&gt;" has to show for itself.
/// <see cref="Text"/> is the worker's name, or for <see cref="Attached"/>
/// the terminal's.
/// </summary>
internal sealed record RemoteShowing(RemoteShowingKind Kind, string? Text = null, string? Why = null)
{
    /// <summary>It has not asked the worker yet.</summary>
    public static RemoteShowing Nothing { get; } = new(RemoteShowingKind.Nothing);
    public static RemoteShowing NoCounterpart { get; } = new(RemoteShowingKind.NoCounterpart);
    /// <summary>The worker, by name, is not connected.</summary>
    public static RemoteShowing Unreachable(string worker) => new(RemoteShowingKind.Unreachable, worker);
    /// <summary>Nothing is running in the counterpart on this worker.</summary>
    public static RemoteShowing Idle(string worker) => new(RemoteShowingKind.Idle, worker);
    public static RemoteShowing Starting(string worker) => new(RemoteShowingKind.Starting, worker);
    /// <summary>It shows this terminal of the worker's.</summary>
    public static RemoteShowing Attached(string terminal) => new(RemoteShowingKind.Attached, terminal);
    /// <summary>The program it showed has ended, on this worker.</summary>
    public static RemoteShowing Ended(string worker) => new(RemoteShowingKind.Ended, worker);
    /// <summary>It could not be started on this worker, for this reason.</summary>
    public static RemoteShowing Failed(string worker, string why) => new(RemoteShowingKind.Failed, worker, why);

    public string Name => Kind switch
    {
        RemoteShowingKind.Nothing => "nothing",
        RemoteShowingKind.NoCounterpart => "noCounterpart",
        RemoteShowingKind.Unreachable => "unreachable",
        RemoteShowingKind.Idle => "idle",
        RemoteShowingKind.Starting => "starting",
        RemoteShowingKind.Attached => "attached",
        RemoteShowingKind.Ended => "ended",
        _ => "failed",
    };
}

/// <summary>
/// The pane "Claude on &lt;worker&gt;": Claude Code running in this workspace's
/// counterpart on a worker, shown and typed into here like any terminal.
///
/// The program and its terminal are the worker's. This pane only draws the
/// text the worker passes on and sends back what is typed. Showing it starts
/// nothing: it looks for a terminal already running in the counterpart, and
/// otherwise offers a button.
/// </summary>
internal sealed class RemoteClaudePane : Pane
{
    public RemoteShowing Showing { get; private set; } = RemoteShowing.Nothing;
    public int Cols { get; private set; } = 80;
    public int Rows { get; private set; } = 24;

    private const int FedLimit = 1 << 20;
    // A ring, as a worker keeps its own: kept in a list, a megabyte was moved for every piece that arrived.
    private Alliance.RecentBytes fed = new(FedLimit);
    /// <summary>The newest of what the pane has been given to draw, for checks.</summary>
    public IReadOnlyList<byte> Fed => fed.Bytes;

    private readonly Grid container = new();
    private readonly Grid holder = new() { Margin = new Thickness(0, 4, 0, 4) };
    private readonly TerminalView terminal = new() { ShiftEnterIsNewLine = true };
    private StartPromptView? prompt;
    private DockPanel? notice;

    public RemoteClaudePane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        // Hidden, not collapsed: it still takes its size, so that a program
        // started from here is started at the size it will be drawn at.
        terminal.Visibility = Visibility.Hidden;
        holder.Children.Add(terminal);
        Grid.SetRow(holder, 1);
        container.Children.Add(holder);
        terminal.Input = Typed;
        terminal.Resized = DidResize;
        System.Windows.Automation.AutomationProperties.SetAutomationId(terminal, "RemoteTerminal");
        AlliancePrime.Shared.Register(this);
    }

    public override FrameworkElement View => container;

    public override string Title => $"Claude on {AlliancePrime.Shared.WorkerNameOf(Workspace.Path) ?? "the Worker"}";

    public override void Focus()
    {
        if (terminal.Visibility == Visibility.Visible)
        {
            terminal.Focus();
            Keyboard.Focus(terminal);
        }
        else
        {
            container.Focus();
        }
    }

    public override void DidShow()
    {
        if (Showing == RemoteShowing.Nothing) AlliancePrime.Shared.Attach(Workspace.Path, this);
    }

    // ----- What it shows -----

    /// <summary>Changes what the pane shows. Called by <see cref="AlliancePrime"/>.</summary>
    public void Show(RemoteShowing next)
    {
        Showing = next;
        if (prompt is not null) holder.Children.Remove(prompt);
        prompt = null;
        if (notice is not null) container.Children.Remove(notice);
        notice = null;
        var prime = AlliancePrime.Shared;
        var path = Workspace.Path;
        var worker = next.Text ?? "the worker";
        switch (next.Kind)
        {
            case RemoteShowingKind.Nothing:
                terminal.Visibility = Visibility.Hidden;
                break;
            case RemoteShowingKind.NoCounterpart:
                Ask("No counterpart", "This workspace has no counterpart. Choose one in the Alliance pane.", "Show Alliance",
                    () => Workspace.ShowTool(PaneKind.Alliance));
                break;
            case RemoteShowingKind.Unreachable:
                Ask($"Claude on {worker}", $"{worker} is not reachable.", "", () => { });
                break;
            case RemoteShowingKind.Idle:
                var folder = prime.CounterpartOf(path)?.Name is { Length: > 0 } named ? named : "the counterpart";
                Ask($"Claude on {worker}", $"Runs in {folder} on {worker}, with the sign-in and settings it has there.",
                    $"Start Claude on {worker}", () => prime.Open(path, null, this));
                break;
            case RemoteShowingKind.Starting:
                Ask($"Claude on {worker}", "Starting…", "", () => { });
                break;
            case RemoteShowingKind.Attached:
                terminal.Visibility = Visibility.Visible;
                fed = new Alliance.RecentBytes(FedLimit);
                // Whatever an earlier program left on the screen goes.
                terminal.Reset();
                break;
            case RemoteShowingKind.Ended:
                // What it said stays, to be read.
                terminal.Visibility = Visibility.Visible;
                Tell($"Claude Code on {worker} has ended.", "Start Again", () => prime.Open(path, null, this));
                break;
            case RemoteShowingKind.Failed:
                Ask($"Claude could not be started on {worker}", next.Why ?? "", "Try Again", () => prime.Attach(path, this));
                break;
        }
        Workspace.PaneChanged(this);
    }

    /// <summary>A title, a line and perhaps a button, in place of the terminal.</summary>
    private void Ask(string title, string detail, string button, Action action)
    {
        terminal.Visibility = Visibility.Hidden;
        var view = new StartPromptView(title, detail, button, action);
        holder.Children.Add(view);
        prompt = view;
    }

    /// <summary>A line and a button along the top, over the terminal.</summary>
    private void Tell(string message, string button, Action action)
    {
        var bar = new DockPanel { Background = T.B(K.SidebarBg), Height = 40, LastChildFill = false };
        var label = Make.Label(message, 12, color: K.SidebarFg);
        label.Margin = new Thickness(12, 0, 12, 0);
        label.VerticalAlignment = VerticalAlignment.Center;
        bar.Children.Add(label);
        var press = Make.Button(button, action);
        press.VerticalAlignment = VerticalAlignment.Center;
        System.Windows.Automation.AutomationProperties.SetName(press, button);
        bar.Children.Add(press);
        Grid.SetRow(bar, 0);
        container.Children.Add(bar);
        notice = bar;
    }

    /// <summary>Text from the worker's terminal.</summary>
    public void Feed(byte[] bytes)
    {
        fed.Append(bytes);
        terminal.Feed(bytes);
    }

    /// <summary>What the terminal shows now, for checks.</summary>
    public string ScreenText => terminal.ScreenText;

    /// <summary>The program on the worker has ended.</summary>
    public void Ended(int? code)
    {
        if (Showing.Kind != RemoteShowingKind.Attached) return;
        Show(RemoteShowing.Ended(AlliancePrime.Shared.WorkerNameOf(Workspace.Path) ?? "the worker"));
    }

    // ----- What it sends -----

    /// <summary>Keys typed here, or text put in by a check.</summary>
    public void Typed(byte[] bytes) => AlliancePrime.Shared.Input(this, bytes);

    private void DidResize(int cols, int rows)
    {
        if (cols == Cols && rows == Rows) return;
        Cols = cols;
        Rows = rows;
        AlliancePrime.Shared.Resized(this);
    }

    // ----- Closing -----

    /// <summary>
    /// Closing the pane does not end the program by itself: it is the
    /// worker's, and may be a run. The owner is asked which they mean.
    /// </summary>
    public override bool ConfirmClose()
    {
        if (Showing.Kind != RemoteShowingKind.Attached || Environment.GetEnvironmentVariable("UTOPIA_RUN") is not null) return true;
        var worker = AlliancePrime.Shared.WorkerNameOf(Workspace.Path) ?? "the worker";
        var chosen = Dialog.Choose($"End Claude on {worker} too?",
            $"Claude Code is still running in this workspace's counterpart on {worker}. "
            + "Left running, it goes on there, and this pane shows it again when you open it.",
            "End It", "Leave It Running");
        if (chosen == 0) AlliancePrime.Shared.End(Workspace.Path);
        // Cancel keeps the pane.
        return chosen is 0 or 1;
    }

    public override void Dispose()
    {
        terminal.Input = null;
        terminal.Resized = null;
        AlliancePrime.Shared.Forget(this);
    }

    public override void ApplyTheme()
    {
        var theme = T.C;
        container.Background = theme.B(K.TermBg);
        terminal.SetColors(theme[K.TermFg], theme[K.TermBg], theme[K.Cursor], theme[K.Selection], theme.Ansi);
        terminal.SetFont(ThemeManager.Shared.EditorFont, ThemeManager.Shared.TerminalFontSize);
        prompt?.ApplyTheme();
        if (notice is not null) notice.Background = theme.B(K.SidebarBg);
    }
}
