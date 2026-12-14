using System.Windows.Shapes;
using Utopia.Alliance;

namespace Utopia;

/// <summary>
/// The Alliance page: what this PC is in an alliance, its workers or its
/// prime, the counterparts and where each port stands. It is a pane in a
/// workspace, and a window of its own when none is open.
/// </summary>
internal sealed class AllianceView : ScrollViewer
{
    private readonly StackPanel page = new() { Margin = new Thickness(16) };
    /// <summary>The workspace the pane is in, which a counterpart can be added for.</summary>
    private readonly WeakReference<WorkspaceController>? workspace;
    /// <summary>What is typed for a worker's address but not yet entered.</summary>
    private readonly Dictionary<string, string> addresses = [];
    private bool showsInstruction;
    /// <summary>The instruction as it is being typed, until the box is left.</summary>
    private string? instructionDraft;
    private bool listening;

    private static AllianceCenter Center => AllianceCenter.Shared;
    private static AlliancePrime Leading => AlliancePrime.Shared;
    private static AllianceWorker Hosting => AllianceWorker.Shared;

    public AllianceView(WorkspaceController? workspace)
    {
        this.workspace = workspace is null ? null : new WeakReference<WorkspaceController>(workspace);
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
        Content = page;
        Focusable = false;
        Loaded += (_, _) =>
        {
            Listen();
            Rebuild();
        };
        Unloaded += (_, _) => Unhook();
        Rebuild();
    }

    private void Listen()
    {
        if (listening) return;
        listening = true;
        Center.Changed += Rebuild;
        Hosting.Changed += Rebuild;
        Leading.Changed += Rebuild;
        Notices.ThemeChanged += Rebuild;
    }

    private void Unhook()
    {
        if (!listening) return;
        listening = false;
        Center.Changed -= Rebuild;
        Hosting.Changed -= Rebuild;
        Leading.Changed -= Rebuild;
        Notices.ThemeChanged -= Rebuild;
    }

    private WorkspaceController? Workspace => workspace is not null && workspace.TryGetTarget(out var target) ? target : null;

    // ----- Parts -----

    private static TextBlock Note(string text) => Make.Label(text, 12, color: K.Muted, wrap: true);

    private static TextBlock Caption(string text) => Make.Label(text.ToUpperInvariant(), 10.5, FontWeights.SemiBold, K.Muted);

    private static TextBlock Words(string text, double size = 12.5, K color = K.Fg, bool wrap = false, FontWeight? weight = null) =>
        Make.Label(text, size, weight, color, wrap);

    /// <summary>A rounded box with its parts one under another.</summary>
    private Border Box(params UIElement?[] content)
    {
        var stack = new StackPanel();
        foreach (var item in content)
        {
            if (item is null) continue;
            if (item is FrameworkElement element && stack.Children.Count > 0) element.Margin = new Thickness(element.Margin.Left, 8, element.Margin.Right, element.Margin.Bottom);
            stack.Children.Add(item);
        }
        var box = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10), Background = T.B(K.SidebarBg), Margin = new Thickness(0, 16, 0, 0), Child = stack };
        page.Children.Add(box);
        return box;
    }

    /// <summary>
    /// One line: parts from the left, parts from the right, and the last of
    /// the left ones takes the room between.
    /// </summary>
    private static DockPanel Across(UIElement[] left, params UIElement[] right)
    {
        var row = new DockPanel { LastChildFill = true };
        foreach (var item in right.Reverse())
        {
            if (item is FrameworkElement element) element.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(item, Dock.Right);
            row.Children.Add(item);
        }
        for (var index = 0; index < left.Length; index++)
        {
            var item = left[index];
            if (item is FrameworkElement element && index < left.Length - 1) element.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(item, Dock.Left);
            row.Children.Add(item);
        }
        return row;
    }

    private static Button Small(string title, Action action, bool enabled = true)
    {
        var button = Make.Button(title, action);
        button.MinHeight = 22;
        button.FontSize = 11.5;
        button.Padding = new Thickness(9, 2, 9, 3);
        button.IsEnabled = enabled;
        System.Windows.Automation.AutomationProperties.SetName(button, title);
        return button;
    }

    private static Ellipse Dot(bool on) => new()
    {
        Width = 8, Height = 8, Fill = T.B(on ? K.Added : K.Muted), VerticalAlignment = VerticalAlignment.Center,
    };

    private static ProgressBar Busy() => new() { IsIndeterminate = true, Width = 36, Height = 4, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>The six digits in two groups, as they are easier to compare.</summary>
    public static string Spaced(string code) => code.Length == 6 ? $"{code[..3]} {code[3..]}" : code;

    private static TextBlock Digits(string code)
    {
        var digits = Words(Spaced(code), 22, weight: FontWeights.SemiBold);
        digits.FontFamily = ThemeManager.Shared.EditorFont;
        System.Windows.Automation.AutomationProperties.SetAutomationId(digits, "AllianceDigits");
        return digits;
    }

    private UIElement AcceptSwitch()
    {
        var state = Center.State;
        var check = Make.Check($"Accept an alliance (port {AllianceCenter.Port})", state.Accepting, Center.SetAccepting);
        check.IsEnabled = state.Workers.Count == 0;
        Themed.Follow(check, () => check.Foreground = T.B(K.Fg));
        System.Windows.Automation.AutomationProperties.SetAutomationId(check, "AllianceAccept");
        if (!state.Accepting || Center.Listening) return check;
        return Across([check, Words("the port could not be opened", 11.5, K.Warning)]);
    }

    private UIElement AddWorkerLine()
    {
        var state = Center.State;
        var button = Make.Button("Add a Worker…", AllianceActions.AddWorker);
        button.IsEnabled = Center.Request is null && Center.Calling is null && !state.Accepting && state.Prime is null;
        button.HorizontalAlignment = HorizontalAlignment.Left;
        System.Windows.Automation.AutomationProperties.SetAutomationId(button, "AllianceAddWorker");
        if (Center.Calling is not { } address) return button;
        return Across([button, Busy(), Words($"Calling {address}…", 12, K.Muted)]);
    }

    // ----- The page -----

    private void Rebuild()
    {
        // A box that is being typed in keeps the keyboard through a redraw.
        var typing = Keyboard.FocusedElement is TextBox { Tag: string } focused && Ui.Ancestor<AllianceView>(focused) == this ? focused : null;
        var (tag, caret) = (typing?.Tag as string, typing?.CaretIndex ?? 0);
        var scroll = VerticalOffset;

        page.Children.Clear();
        Background = T.B(K.Bg);
        var role = Center.State.Role;
        var heading = role switch
        {
            AllianceRole.Prime => "This PC is the prime",
            AllianceRole.Worker => "This PC is a worker",
            _ => "This PC is in no alliance",
        };
        page.Children.Add(Across([Words("Alliance", 15, weight: FontWeights.SemiBold), new Border()], Words(heading, 12, K.Muted)));
        switch (role)
        {
            case AllianceRole.Prime: Prime(); break;
            case AllianceRole.Worker: Worker(); break;
            default: Neither(); break;
        }
        if (Center.Problem is { } problem)
        {
            var words = Note(problem);
            words.Margin = new Thickness(0, 16, 0, 0);
            System.Windows.Automation.AutomationProperties.SetAutomationId(words, "AllianceProblem");
            page.Children.Add(words);
        }
        ScrollToVerticalOffset(scroll);
        if (tag is null) return;
        Ui.Post(() =>
        {
            if (Find(page, tag) is not { } again) return;
            again.Focus();
            again.CaretIndex = Math.Min(caret, again.Text.Length);
        });
    }

    private static TextBox? Find(DependencyObject from, string tag)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(from); index++)
        {
            var child = VisualTreeHelper.GetChild(from, index);
            if (child is TextBox box && box.Tag as string == tag) return box;
            if (Find(child, tag) is { } found) return found;
        }
        return null;
    }

    // ----- No role yet -----

    private void Neither()
    {
        var about = Note("An alliance lets Utopia on one machine work through Utopia on another. The prime is the machine you work at: "
            + "it shows where each app's port on a worker stands, and can start Claude Code there to bring a port level. "
            + "A machine is a prime or a worker, one at a time.");
        about.Margin = new Thickness(0, 16, 0, 0);
        page.Children.Add(about);
        Box(Caption("To make this PC the prime"),
            Note("On the other machine, open Utopia and switch on “Accept an alliance” in its Alliance pane. Then add it here."),
            AddWorkerLine());
        if (Center.Request is { Incoming: false } request) Asking(request);
        Box(Caption("To make this PC a worker"),
            Note("While the switch is on, a prime on your network can ask to form an alliance. Nothing is agreed until you allow it here."),
            AcceptSwitch());
    }

    // ----- The prime -----

    private void Prime()
    {
        var state = Center.State;
        var workers = new List<UIElement?> { Caption("Workers") };
        workers.AddRange(state.Workers.Select(WorkerRow));
        workers.Add(AddWorkerLine());
        Box([.. workers]);
        if (Center.Request is { Incoming: false } request) Asking(request);

        var counterparts = new List<UIElement?> { Caption("Counterparts") };
        if (state.Counterparts.Count == 0)
        {
            counterparts.Add(Note("A counterpart is the folder on a worker that matches a workspace here: the same app, for the worker's system."));
        }
        counterparts.AddRange(state.Counterparts.Select(CounterpartRow));
        if (Workspace is { } here)
        {
            var title = Leading.CounterpartOf(here.Path) is null ? $"Add a Counterpart for {here.Name}…" : $"Change the Counterpart of {here.Name}…";
            var choose = Make.Button(title, () => AllianceActions.ChooseCounterpart(here));
            choose.IsEnabled = Center.Connected.Count > 0;
            choose.HorizontalAlignment = HorizontalAlignment.Left;
            System.Windows.Automation.AutomationProperties.SetAutomationId(choose, "AllianceChooseCounterpart");
            counterparts.Add(choose);
        }
        Box([.. counterparts]);

        var instruction = new List<UIElement?>();
        var toggle = new Button
        {
            Content = showsInstruction ? "Instruction for a Run" : "Instruction for a Run…",
            FontFamily = Ui.Font, FontSize = 12.5, FontWeight = FontWeights.Medium, HorizontalAlignment = HorizontalAlignment.Left,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0), Padding = new Thickness(0), Foreground = T.B(K.Fg), Cursor = Cursors.Hand,
        };
        toggle.Click += (_, _) =>
        {
            showsInstruction = !showsInstruction;
            Rebuild();
        };
        instruction.Add(toggle);
        if (showsInstruction)
        {
            instruction.Add(Note("What Claude Code on a worker is told when a run starts, the same for every workspace. "
                + "{lead} becomes the lead's repository and {version} the version it has published. "
                + "A run should end at a draft: Utopia publishes nothing, and neither should a run."));
            var editor = Make.Field();
            editor.Tag = "instruction";
            editor.AcceptsReturn = true;
            editor.TextWrapping = TextWrapping.Wrap;
            editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            editor.VerticalContentAlignment = VerticalAlignment.Top;
            editor.FontSize = 12;
            editor.MinHeight = 110;
            editor.MaxHeight = 180;
            editor.Text = instructionDraft ?? state.Instruction;
            System.Windows.Automation.AutomationProperties.SetName(editor, "Instruction for a run");
            editor.TextChanged += (_, _) => instructionDraft = editor.Text;
            editor.LostKeyboardFocus += (_, _) =>
            {
                if (instructionDraft is not { } typed) return;
                instructionDraft = null;
                if (typed != Center.State.Instruction) Leading.SetInstruction(typed);
            };
            instruction.Add(editor);
            var standard = Small("Use the Default", () =>
            {
                instructionDraft = null;
                Leading.SetInstruction(RunRules.DefaultInstruction);
            }, (instructionDraft ?? state.Instruction) != RunRules.DefaultInstruction);
            standard.HorizontalAlignment = HorizontalAlignment.Left;
            instruction.Add(standard);
        }
        Box([.. instruction]);

        var last = Note("To make this PC a worker instead, remove its workers first. A machine is a prime or a worker, one at a time.");
        last.Margin = new Thickness(0, 16, 0, 0);
        page.Children.Add(last);
    }

    /// <summary>What the owner can start by hand from a standing, if anything.</summary>
    public static string? Offer(Standing standing, bool byItself) => standing.Kind switch
    {
        StandingKind.Behind => byItself ? null : "Start a Port Now",
        StandingKind.NeedsYou or StandingKind.Stopped => "Run Again",
        _ => null,
    };

    /// <summary>Whether a standing is one the owner may want to do something about.</summary>
    public static bool IsAsking(Standing standing) =>
        standing.Kind is StandingKind.NeedsYou or StandingKind.Stopped or StandingKind.DraftWaiting or StandingKind.Unknown;

    private UIElement CounterpartRow(CounterpartRecord counterpart)
    {
        var worker = Leading.Worker(counterpart.Worker)?.Name ?? "a worker that was removed";
        var workspacePath = counterpart.Workspace;
        var rows = new StackPanel();
        var alone = Make.Check("By itself", counterpart.ByItself, on => Leading.SetByItself(on, workspacePath));
        alone.FontSize = 11.5;
        alone.ToolTip = "Start a port by itself when the lead publishes a version the port does not have.";
        Themed.Follow(alone, () => alone.Foreground = T.B(K.Muted));
        rows.Children.Add(Across(
            [Words($"{Paths.Name(counterpart.Workspace)}  →  {worker} › {counterpart.Name}")],
            alone, Small("Remove", () => Leading.ClearCounterpart(workspacePath))));
        if (Leading.Standings.TryGetValue(counterpart.Workspace, out var standing))
        {
            var text = Words(Leading.TextOf(standing, counterpart), 11.5, IsAsking(standing) ? K.Warning : K.Muted);
            System.Windows.Automation.AutomationProperties.SetAutomationId(text, "AllianceStanding");
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
            line.Children.Add(text);
            if (Offer(standing, counterpart.ByItself) is { } offer)
            {
                var start = Small(offer, () => Leading.StartRun(workspacePath));
                start.Margin = new Thickness(10, 0, 0, 0);
                line.Children.Add(start);
            }
            rows.Children.Add(line);
            if (standing is { Kind: StandingKind.Unknown, Reason: { } why })
            {
                var reason = Note(why);
                reason.Margin = new Thickness(0, 4, 0, 0);
                rows.Children.Add(reason);
            }
        }
        else
        {
            var reading = Words("Reading the releases on GitHub…", 11.5, K.Muted);
            reading.Margin = new Thickness(0, 4, 0, 0);
            rows.Children.Add(reading);
        }
        return rows;
    }

    private UIElement WorkerRow(WorkerRecord worker)
    {
        var connected = Center.Connected.Contains(worker.Id);
        var rows = new StackPanel();
        rows.Children.Add(Across(
            [Dot(connected), Words(worker.Name, weight: FontWeights.Medium), Words(connected ? "connected" : "not reachable", 11.5, connected ? K.Muted : K.Warning)],
            Small("Remove", () => AllianceActions.Remove(worker))));

        var field = Make.Field("name or address", 11.5);
        field.Tag = "address:" + worker.Id;
        field.Width = 170;
        field.MinHeight = 22;
        field.Text = addresses.GetValueOrDefault(worker.Id, worker.Address);
        field.TextChanged += (_, _) => addresses[worker.Id] = field.Text;
        field.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Return) return;
            e.Handled = true;
            if (addresses.Remove(worker.Id, out var typed)) Center.SetAddress(typed, worker.Id);
        };
        var where = Across([Words($"{worker.System}, Utopia {worker.Version}", 11.5, K.Muted)], Words("at", 11.5, K.Muted), field);
        where.Margin = new Thickness(16, 5, 0, 0);
        rows.Children.Add(where);

        if (Center.Formed is { } formed && formed.Worker == worker.Id)
        {
            var warning = Across(
                [Words($"Formed with the number {Spaced(formed.Code)}. If {worker.Name} did not show that number and wait for you to allow it, something else answered: remove it.", 11.5, K.Warning, wrap: true)],
                Small("It Did", Center.DismissFormed));
            warning.Margin = new Thickness(16, 5, 0, 0);
            rows.Children.Add(warning);
        }
        return rows;
    }

    /// <summary>The prime's request, waiting for the worker's owner.</summary>
    private void Asking(AllianceRequest request)
    {
        var digits = Digits(request.Code);
        digits.Margin = new Thickness(0, 0, 14, 0);
        Box(Caption("Forming an alliance"),
            Across([digits, Words($"Click Allow on {request.Name} if it shows the same number.", wrap: true)],
                Make.Button("Cancel", () => Center.Answer(false))));
    }

    // ----- A worker -----

    private void Worker()
    {
        var state = Center.State;
        var parts = new List<UIElement?> { AcceptSwitch() };
        if (state.Prime is { } prime)
        {
            var connected = Center.Connected.Contains(AllianceCenter.PrimeId);
            parts.Add(Across(
                [Dot(connected), Words($"Prime: {prime.Name}, {(connected ? "connected" : "not connected")}")],
                Small("Leave the Alliance", AllianceActions.Leave)));
        }
        else if (Center.Request is null)
        {
            parts.Add(Note("Waiting for a prime to ask. On the prime, choose “Add a Worker…” and name this PC."));
        }
        if (state.Prime is not null || state.Accepting)
        {
            parts.Add(Note("To make this PC a prime instead, switch this off and leave the alliance first."));
        }
        if (state.Hosted.Count > 0)
        {
            parts.Add(Note("Counterparts here: " + string.Join(", ", state.Hosted.Select(AllianceWorker.NameOf))));
        }
        foreach (var terminal in Hosting.Terminals.Where(terminal => terminal.Running).ToList())
        {
            var id = terminal.Id;
            parts.Add(Across(
                [Busy(), Words($"Running for the prime: Claude in {AllianceWorker.NameOf(terminal.Path)}")],
                Small("Stop", () => Hosting.Stop(id))));
        }
        Box([.. parts]);
        if (Center.Request is { Incoming: true } request)
        {
            var digits = Digits(request.Code);
            digits.Margin = new Thickness(0, 0, 14, 0);
            var allow = Make.Button("Allow", () => Center.Answer(true));
            System.Windows.Automation.AutomationProperties.SetAutomationId(allow, "AllianceAllow");
            Box(Caption("A request"),
                Across([digits, Words($"{request.Name} wants to form an alliance. Allow it only if it shows the same number.", wrap: true)],
                    Make.Button("Refuse", () => Center.Answer(false)), allow));
        }
    }
}

/// <summary>What the Alliance pane and menu do that asks the owner something first.</summary>
internal static class AllianceActions
{
    public static void AddWorker()
    {
        const string detail = "Type the name or address of the other machine. On that machine, open Utopia and switch on "
            + "“Accept an alliance” in its Alliance pane first. Both machines then show the same six digits.";
        if (Dialog.Prompt("Add a Worker", detail, placeholder: "its name or address", button: "Call") is not { } address) return;
        AllianceCenter.Shared.AddWorker(address);
    }

    public static void Remove(WorkerRecord worker)
    {
        var detail = $"This PC forgets {worker.Name} and its counterparts. To end the alliance on {worker.Name} as well, "
            + "choose Leave the Alliance there.";
        if (!Dialog.Confirm($"Remove {worker.Name}?", detail, "Remove", destructive: true)) return;
        AlliancePrime.Shared.RemoveWorker(worker.Id);
    }

    /// <summary>
    /// Lists the folders the connected workers offer, to pick the one that
    /// matches a workspace here.
    /// </summary>
    public static void ChooseCounterpart(WorkspaceController workspace)
    {
        var prime = AlliancePrime.Shared;
        var center = AllianceCenter.Shared;
        var workers = center.State.Workers.Where(worker => center.Connected.Contains(worker.Id)).ToList();
        if (workers.Count == 0)
        {
            Dialog.Error("No worker is connected", "A counterpart is chosen from the folders a worker has open in Utopia.");
            return;
        }
        var items = new List<PaletteItem>();
        var waiting = workers.Count;
        var held = new WeakReference<WorkspaceController>(workspace);
        foreach (var worker in workers)
        {
            prime.RemoteWorkspaces(worker.Id, (offered, _) =>
            {
                held.TryGetTarget(out var still);
                foreach (var remote in offered ?? [])
                {
                    var title = AllianceCenter.Plain(JsonValue.Create(remote.Name), AlliancePrime.RemoteName(remote.Path));
                    var subtitle = $"{worker.Name} › {AllianceCenter.Plain(JsonValue.Create(remote.Path), limit: 200)}";
                    items.Add(new PaletteItem(title, () =>
                    {
                        if (!held.TryGetTarget(out var chosenFor)) return;
                        prime.SetCounterpart(chosenFor.Path, worker.Id, remote, problem =>
                        {
                            if (problem is not null) Dialog.Error("That folder could not be made the counterpart", problem);
                        });
                    }) { Subtitle = subtitle, Symbol = Icons.Link });
                }
                waiting--;
                if (waiting != 0 || still is null) return;
                if (items.Count == 0)
                {
                    Dialog.Error("The worker has no workspace to offer", "Open the folder in Utopia on the worker first.");
                }
                else
                {
                    still.Window?.Pick($"The counterpart of {still.Name}", items);
                }
            });
        }
    }

    public static void Leave()
    {
        const string detail = "This PC forgets its prime and its counterparts. What is running for the prime is left running "
            + "until you stop it.";
        if (!Dialog.Confirm("Leave the alliance?", detail, "Leave", destructive: true)) return;
        AllianceCenter.Shared.Leave();
    }
}

internal sealed class AlliancePane(WorkspaceController workspace, PaneRef pane) : Pane(workspace, pane)
{
    private readonly AllianceView view = new(workspace);

    public override FrameworkElement View => view;
}
