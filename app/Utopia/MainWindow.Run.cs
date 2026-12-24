using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Utopia.Alliance;
using Utopia.Updates;

namespace Utopia;

/// <summary>
/// Steps for a scripted run. They exist so that a build can be checked end
/// to end without a person at the keyboard, and they are the same steps the
/// Mac app has, with a few more for a terminal.
/// </summary>
internal sealed partial class MainWindowController
{
    /// <summary>What <c>alliance:ask</c> was answered, in the order it asked.</summary>
    private readonly List<JsonObject> scriptReplies = [];
    private DispatcherTimer? liveDump;
    private DispatcherTimer? obeyed;

    private static void Say(string words) => Log.Info("run: " + words);

    private static double? Number(string text) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static int? Whole(string text) =>
        int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    /// <summary>
    /// Runs a short script of steps after launch, from the UTOPIA_RUN
    /// environment variable: steps are separated by ";".
    /// </summary>
    public void RunScript(string script, double firstDelay = 1.5)
    {
        var steps = new Queue<string>(script.Split(';').Select(step => step.Trim()).Where(step => step.Length > 0));
        void Next()
        {
            if (steps.Count == 0) return;
            var step = steps.Dequeue();
            var colon = step.IndexOf(':');
            var name = colon < 0 ? step : step[..colon];
            var arg = colon < 0 ? "" : step[(colon + 1)..];
            var delay = 0.7;
            try
            {
                if (name == "quit")
                {
                    Quit();
                    return;
                }
                if (name == "wait") delay = Number(arg) ?? 1;
                else Do(step, name, arg);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                Log.Error($"run: the step {step} failed", error);
            }
            Ui.After(delay, Next);
        }
        Ui.After(firstDelay, Next);
    }

    private void Do(string step, string name, string arg)
    {
        var ws = Current;
        var editor = ws?.ActiveEditor;
        switch (name)
        {
            case "open": OpenPath(arg); break;
            case "file": ws?.OpenFile(Paths.Join(ws.Path, arg)); break;
            case "pane":
                if (PaneKinds.Parse(arg) is { } shown) ShowPane(shown);
                break;
            case "theme":
                if (ThemeManager.Shared.Catalog.FirstOrDefault(theme => theme.Id == arg || theme.Name == arg) is { } theme) ThemeManager.Shared.Select(theme);
                else Say($"no theme named {arg}");
                break;
            case "themes":
                // "themes:label" says the names of the themes on offer.
                // And how many the chooser lists, if it is open: it follows the list.
                Say($"themes[{arg}] {string.Join(" | ", ThemeManager.Shared.Catalog.Select(theme => theme.Name))}"
                    + (palette.Purpose == "themes" ? $" (the chooser lists {palette.Items.Count})" : ""));
                break;
            case "colors": State.Update(settings => settings.Overrides.Enabled = arg == "on"); break;
            case "bar": State.Update(settings => settings.WorkspaceBar = arg); break;
            case "palette":
                switch (arg)
                {
                    case "files": ShowQuickOpen(); break;
                    case "commands": ShowCommandPalette(); break;
                    case "themes": ShowThemePicker(); break;
                    default: ShowWorkspaceSwitcher(); break;
                }
                break;
            case "dismiss": palette.Dismiss(cancelled: true); break;
            case "type": palette.SetQuery(arg); break;
            case "choose":
                // The row of the palette, from 0, as Return on it would choose.
                Say($"palette rows: {string.Join(" | ", palette.Items.Take(8).Select(item => item.Title))}");
                palette.Choose(Whole(arg) ?? 0);
                break;
            case "insert": editor?.Insert(arg.Replace("\\n", "\n")); break;
            case "save": editor?.Save(); break;
            case "key":
            {
                // A shortcut as the keyboard would give it: "key:p,ctrl" or "key:ctrl+shift+p".
                var parts = arg.Split(',').Select(part => part.Trim()).ToList();
                var text = arg.Contains('+') && parts.Count == 1 ? arg : string.Join("+", parts.Skip(1).Append(parts[0]));
                var shortcut = Shortcut.Parse(text);
                var command = shortcut is null ? null : Keymap.Shared.Commands.FirstOrDefault(candidate => candidate.Shortcut == shortcut);
                command?.Perform();
                Say($"key {arg} handled={(command is null ? "false" : command.Id)}");
                break;
            }
            case "command":
                // A command by its name in the keymap: "command:view.command-palette".
                if (Keymap.Shared.Command(arg) is { } named) named.Perform();
                else Say($"no command {arg}");
                break;
            case "rebind":
            {
                // "rebind:view.command-palette=ctrl+shift+y"; an empty right side removes it.
                var equals = arg.IndexOf('=');
                var id = equals < 0 ? arg : arg[..equals];
                if (equals >= 0 && Keymap.Shared.Command(id) is not null)
                {
                    Keymap.Shared.Set(Shortcut.Parse(arg[(equals + 1)..]), id);
                    Say($"{id} is now {Keymap.Shared.Command(id)?.Shortcut?.Display ?? "unbound"}");
                }
                else
                {
                    Say($"no command {id}");
                }
                break;
            }
            case "cursor":
            {
                // "cursor:12,5" puts the insertion point on line 12, column 5 (both from 1).
                var at = arg.Split(',').Select(Whole).ToList();
                if (at is [{ } line, { } column]) editor?.SetCursor(line, column);
                break;
            }
            case "typechar": editor?.Type(arg); break;
            case "logline":
                if (editor is not null)
                {
                    var lines = editor.Text.Split('\n');
                    foreach (var number in arg.Split(',').Select(Whole).OfType<int>().Where(number => number >= 1 && number <= lines.Length))
                    {
                        Say($"{Paths.Name(editor.FilePath)} line {number}: [{lines[number - 1].TrimEnd('\r')}]");
                    }
                }
                break;
            case "suggest": editor?.Assist.RequestCompletion(null); break;
            case "accept": editor?.Assist.Accept(); break;
            case "hover": editor?.Assist.ShowHover(editor.Editor.CaretOffset); break;
            case "definition": editor?.Assist.GoTo(Feature.Definition); break;
            case "references": editor?.Assist.FindReferences(); break;
            case "renameto": editor?.Assist.Rename(arg); break;
            case "format": editor?.Assist.Format(); break;
            case "symbols": editor?.Assist.ShowSymbols(); break;
            case "wsymbols": ShowWorkspaceSymbols(); break;
            case "actions":
                editor?.Assist.CodeActions(actions =>
                {
                    Say($"code actions: [{string.Join(", ", actions.Select(action => action.Title))}]");
                    if (Whole(arg) is { } chosen && chosen >= 0 && chosen < actions.Count) actions[chosen].Run();
                });
                break;
            case "where":
                if (editor is not null)
                {
                    var (line, column) = editor.CursorPosition;
                    Say($"at {Paths.Name(editor.FilePath)}:{line}:{column} completing={editor.Assist.IsCompleting} language={editor.Language} dirty={editor.IsDirty}");
                }
                else
                {
                    Say("no editor is active");
                }
                break;
            case "problems":
                if (ws is not null)
                {
                    var (errors, warnings) = ws.Intelligence.Counts;
                    Say($"problems errors={errors} warnings={warnings} servers=[{string.Join(", ", ws.Intelligence.Running)}]");
                    foreach (var (uri, items) in ws.Intelligence.AllDiagnostics)
                    {
                        foreach (var item in items.Take(6))
                        {
                            var message = item.Message.Length > 90 ? item.Message[..90] : item.Message;
                            Say($"  {Paths.Name(Paths.FromUri(uri) ?? uri)}:{item.Line + 1}:{item.Character + 1} [{item.Severity}] {message}");
                        }
                    }
                }
                break;
            case "breakpoint":
                if (Whole(arg) is { } breakAt) editor?.ToggleBreakpoint(breakAt);
                break;
            case "debug":
                if (ws is not null) DebugStep(ws, arg);
                break;
            case "exthost":
                if (ws is not null)
                {
                    var host = ws.ExtensionHost;
                    Say($"extension host running={host.IsRunning} commands=[{string.Join(", ", host.Commands.Select(command => command.Id))}] "
                        + $"status=[{string.Join(", ", host.StatusItems.Values.Select(item => item.Text))}]");
                    // "exthost:run fixture.flood 120 400000 0" runs a command, with numbers for it.
                    if (arg.StartsWith("run ", StringComparison.Ordinal))
                    {
                        var words = arg[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        var numbers = new JsonArray([.. words.Skip(1).Select(Number).OfType<double>().Select(number => (JsonNode)JsonValue.Create(number))]);
                        if (words.Length > 0) host.Run(words[0], numbers.Count > 0 ? numbers : null);
                    }
                }
                break;
            case "output":
                if (ws is not null)
                {
                    var text = ws.Intelligence.Output.Contents(arg);
                    Say($"output[{arg}] {(text.Length > 600 ? text[^600..] : text)}");
                }
                break;
            case "selectall": editor?.SelectAll(); break;
            case "comment": editor?.ToggleComment(); break;
            case "indent": editor?.ShiftLines(arg != "out"); break;
            case "newline": editor?.NewLine(); break;
            case "search":
                if (ws is not null)
                {
                    ws.ShowTool(PaneKind.Search);
                    (ws.PaneFor(PaneRef.Tool(PaneKind.Search)) as SearchPane)?.Search(arg);
                }
                break;
            case "commit":
                (ws?.PaneFor(PaneRef.Tool(PaneKind.GitGraph)) as GitGraphPane)?.Select(Whole(arg) ?? 0);
                break;
            case "diff": ws?.OpenDiff(PaneRef.Diff("work", arg)); break;
            case "startclaude":
                if (ws is not null)
                {
                    ws.ShowTool(PaneKind.Claude);
                    (ws.PaneFor(PaneRef.Tool(PaneKind.Claude)) as ClaudePane)?.Start();
                }
                break;
            case "newterminal": ws?.NewTerminal(); break;
            case "termtype":
                // Types at the prompt of the workspace's first terminal; "\n" is Return.
                if (FirstTerminal(ws) is { } typedInto) typedInto.Type(arg.Replace("\\n", "\r"));
                else Say("no terminal is open");
                break;
            case "memory":
            {
                // "memory:label" tidies the memory up and says what is still held: the app's
                // own objects, what Windows counts for the whole program, and the panes
                // of each kind. After tabs are opened and closed, none should be left over.
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                using var program = System.Diagnostics.Process.GetCurrentProcess();
                Say(string.Create(CultureInfo.InvariantCulture,
                    $"memory[{arg}] managed={GC.GetTotalMemory(false) / 1048576.0:0.0} MB private={program.PrivateMemorySize64 / 1048576.0:0.0} MB panes: {Pane.Alive()}"));
                break;
            }
            case "termtypeall":
            {
                // As "termtype", at the prompt of every terminal of the workspace: for several printing at once.
                var all = ws?.AllTabs.Where(tab => tab.Kind == PaneKind.Terminal).Select(ws.ExistingPane).OfType<TerminalPane>().ToList() ?? [];
                foreach (var each in all) each.Type(arg.Replace("\\n", "\r"));
                Say($"typed into {all.Count} terminals");
                break;
            }
            case "termpaste":
            {
                // "termpaste:N" pastes N kilobytes of text at the prompt of the first terminal,
                // and says how long the window's thread was kept by it.
                if (FirstTerminal(ws) is { } pastedInto && Number(arg) is { } kilobytes)
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    pastedInto.Terminal.Paste(new string('x', (int)(kilobytes * 1024)));
                    Say($"termpaste {arg} KB took {watch.ElapsedMilliseconds} ms");
                }
                break;
            }
            case "termstats":
            {
                // "termstats:label" says what the terminals have cost the window's thread
                // since this was last asked, and how promptly that thread answered.
                var (asked, mean, slowest) = Perf.TakeAnswers();
                Say(string.Create(CultureInfo.InvariantCulture, $"termstats[{arg}] {Terminal.TerminalStats.Take()} answers={asked} mean={mean:0.0} ms slowest={slowest:0} ms"));
                break;
            }
            case "termtext":
                // What the workspace's first terminal shows, to a file, or to the log.
                if (FirstTerminal(ws) is { } read)
                {
                    var text = read.Terminal.ScreenText;
                    if (arg.Length > 0) WriteText(arg, text);
                    else Say($"terminal {read.Terminal.Columns}x{read.Terminal.RowCount} running={read.IsRunning}:\n{text.TrimEnd()}");
                }
                else
                {
                    Say("no terminal is open");
                }
                break;
            case "installext":
                if (ws?.PaneFor(PaneRef.Tool(PaneKind.Extensions)) is ExtensionsPane extensions
                    && extensions.Model.Results.FirstOrDefault(result => result.Title == arg || result.Id == arg) is { } extension)
                {
                    extensions.Model.Install(extension);
                }
                else
                {
                    Say($"no extension named {arg} in the results");
                }
                break;
            case "click":
            {
                // A click in the window, x,y from its top left: see Click.
                var at = arg.Split(',').Select(Number).ToList();
                if (at is [{ } x, { } y]) Click(Window, new Point(x, y));
                break;
            }
            case "drag":
            {
                // "drag:x1,y1,x2,y2" presses on the line at the first point of the dock,
                // moves to the second and lets go, without touching the real pointer;
                // ",alt" holds Alt. Points are from the dock's top left.
                var parts = arg.Split(',');
                if (ws is not null && parts.Take(4).Select(Number).ToList() is [{ } x1, { } y1, { } x2, { } y2])
                {
                    var alt = parts.Skip(4).Any(part => part.Trim() == "alt");
                    ws.Dock.UpdateLayout();
                    var dragged = ws.Dock.DragLine(new Point(x1, y1), new Point(x2, y2), alt);
                    ws.Dock.UpdateLayout();
                    Say($"drag {arg}: {(dragged ? "done" : "there is no line there")}");
                }
                break;
            }
            case "expand":
                // "expand:core/src" opens a folder in the explorer, and those that lead to it.
                if (ws is not null) (ws.PaneFor(PaneRef.Tool(PaneKind.Explorer)) as ExplorerPane)?.Open(Paths.Join(ws.Path, arg));
                break;
            case "waits":
            {
                // "waits:label" says how many times the window was kept waiting for a
                // fifth of a second or more since the last time this was asked, and
                // the longest of them. Each is in the log too, as "ui: kept waiting".
                var (count, longest) = Perf.TakeWaits();
                Say($"waits[{arg}] count={count} longest={longest} ms");
                // And how often the things that cost were done meanwhile.
                Say($"did[{arg}] {Perf.TakeCounts()}");
                break;
            }
            case "idle":
            {
                // "idle:label" says how long work waited that is left for when the
                // window's thread has nothing else to do (an editor goes to its line
                // so, once it has been laid out). A flood must not keep it waiting.
                var asked = System.Diagnostics.Stopwatch.GetTimestamp();
                Ui.Idle(() => Say(string.Create(CultureInfo.InvariantCulture,
                    $"idle[{arg}] came after {System.Diagnostics.Stopwatch.GetElapsedTime(asked).TotalMilliseconds:0} ms")));
                break;
            }
            case "realdrag":
                if (ws is not null) RealDragStep(ws, arg);
                break;
            case "realhover":
                if (ws is not null) RealHoverStep(ws, arg);
                break;
            case "stretch":
            {
                // "stretch:x,y" says the part of a line that a drag with Alt at that point
                // of the dock would move by itself, and shows it as holding Alt there does.
                if (ws is not null && arg.Split(',').Select(Number).ToList() is [{ } x, { } y])
                {
                    ws.Dock.UpdateLayout();
                    var point = new Point(x, y);
                    var found = ws.Dock.StretchRect(point) is { } bar ? $"{(int)bar.X},{(int)bar.Y},{(int)bar.Width},{(int)bar.Height}" : "none";
                    ws.Dock.ShowStretch(point);
                    Say($"stretch at {arg} = {found}");
                }
                break;
            }
            case "layout":
                // "layout:label" says the tree's shape and where each group is on
                // screen, as kind=x,y,width,height from the dock's top left.
                if (ws is not null)
                {
                    ws.Dock.UpdateLayout();
                    var places = ws.Dock.Model.Groups.Select(group =>
                    {
                        var kind = group.Tabs.Count > 0 ? group.Tabs[0].Kind.RawValue() : "empty";
                        if (!ws.Dock.GroupViews.TryGetValue(group.Id, out var view)) return $"{kind}=?";
                        var corner = view.TranslatePoint(new Point(0, 0), ws.Dock);
                        return $"{kind}={(int)corner.X},{(int)corner.Y},{(int)view.ActualWidth},{(int)view.ActualHeight}";
                    });
                    Say($"layout[{arg}] {ws.Dock.Model.Root.Outline} | {string.Join(" ", places)}");
                }
                break;
            case "dragdrop":
            {
                // The drop half of dragging a pane: where a pane dropped at x,y
                // (from the dock's top left) would land, and the move itself.
                var parts = arg.Split(',');
                if (parts.Length == 3 && PaneKinds.Parse(parts[0]) is { } kind && Number(parts[1]) is { } x && Number(parts[2]) is { } y && ws is not null)
                {
                    var pane = TabOf(ws, kind) ?? PaneRef.Tool(kind);
                    DockDrag.Pane = pane;
                    DockDrag.SourceGroupId = ws.Dock.Model.GroupContaining(pane)?.Id;
                    DockDrag.Dock = ws.Dock;
                    ws.Dock.BeginDrag();
                    if (ws.Dock.DropTargetAt(new Point(x, y)) is var (target, where))
                    {
                        Say($"drop of {kind.RawValue()} lands on {target} in {where}");
                        ws.Dock.PerformDrop(target);
                    }
                    else
                    {
                        Say($"no drop target at {x},{y}");
                    }
                    ws.Dock.EndDrag();
                    DockDrag.Pane = null;
                    DockDrag.Dock = null;
                }
                break;
            }
            case "draghover":
                // A drag under way, as it looks: "draghover:terminal,700,200" holds a pane over a place, and "draghover" lets go of it.
                if (ws is not null)
                {
                    var parts = arg.Split(',');
                    if (parts.Length == 3 && PaneKinds.Parse(parts[0]) is { } held && TabOf(ws, held) is { } heldPane
                        && Number(parts[1]) is { } overX && Number(parts[2]) is { } overY)
                    {
                        DockDrag.Pane = heldPane;
                        DockDrag.SourceGroupId = ws.Dock.Model.GroupContaining(heldPane)?.Id;
                        DockDrag.Dock = ws.Dock;
                        ws.BeginPaneDrag();
                        Say($"held over {ws.Dock.Hover(new Point(overX, overY))}");
                    }
                    else
                    {
                        foreach (var dock in ws.Docks) dock.EndDrag();
                        DockDrag.Pane = null;
                        DockDrag.Dock = null;
                    }
                }
                break;
            case "dock":
            {
                var parts = arg.Split(',');
                if (parts.Length == 2 && PaneKinds.Parse(parts[0]) is { } kind && ws is not null)
                {
                    var edge = parts[1] switch
                    {
                        "left" => DockEdge.Left,
                        "top" => DockEdge.Top,
                        "bottom" => DockEdge.Bottom,
                        _ => DockEdge.Right,
                    };
                    ws.ShowTool(kind);
                    ws.Dock.Model.DockAtRoot(edge, PaneRef.Tool(kind));
                    ws.Dock.Rebuild();
                    ws.DockChanged();
                }
                break;
            }
            case "split": ws?.ActiveDock.SplitActive(arg == "down" ? DockEdge.Bottom : DockEdge.Right); break;
            case "tearoff":
                if (ws is not null && PaneKinds.Parse(arg) is { } torn && TabOf(ws, torn) is { } tornPane)
                {
                    ws.MoveToNewWindow(tornPane);
                    Say($"pane windows now {ws.Floats.Count}");
                }
                break;
            case "floatdrop":
                // Drops a pane from wherever it is onto the middle of the first pane window.
                if (ws is not null && PaneKinds.Parse(arg) is { } dropped && TabOf(ws, dropped) is { } droppedPane
                    && ws.Floats.FirstOrDefault() is { } floating && ws.DockHolding(droppedPane) is { } source)
                {
                    DockDrag.Pane = droppedPane;
                    DockDrag.SourceGroupId = source.Model.GroupContaining(droppedPane)?.Id;
                    DockDrag.Dock = source;
                    ws.BeginPaneDrag();
                    var middle = new Point(floating.Dock.ActualWidth / 2, floating.Dock.ActualHeight / 2);
                    if (floating.Dock.DropTargetAt(middle) is var (target, _)) floating.Dock.PerformDrop(target);
                    ws.EndPaneDrag(droppedPane, source, default, dropped: true);
                    DockDrag.Pane = null;
                    DockDrag.Dock = null;
                    Say($"pane window holds [{string.Join(", ", floating.Dock.Model.AllTabs.Select(tab => tab.Kind.RawValue()))}]");
                }
                break;
            case "floatback":
                // Drags a pane from its pane window onto the middle of the main one, as the pointer would.
                if (ws is not null && PaneKinds.Parse(arg) is { } returning && TabOf(ws, returning) is { } returningPane
                    && ws.DockHolding(returningPane) is { } from && !ReferenceEquals(from, ws.Dock))
                {
                    DockDrag.Pane = returningPane;
                    DockDrag.SourceGroupId = from.Model.GroupContaining(returningPane)?.Id;
                    DockDrag.Dock = from;
                    ws.BeginPaneDrag();
                    if (ws.Dock.DropTargetAt(new Point(ws.Dock.ActualWidth / 2, ws.Dock.ActualHeight / 3)) is var (target, _)) ws.Dock.PerformDrop(target);
                    ws.EndPaneDrag(returningPane, from, default, dropped: true);
                    DockDrag.Pane = null;
                    DockDrag.Dock = null;
                    Say($"pane windows now {ws.Floats.Count}, drawing over panes: {Overlays.Any}");
                }
                break;
            case "floatcapture":
                if (ws?.Floats.FirstOrDefault() is { } pictured) Capture(pictured.Window, arg);
                break;
            case "gather":
                ws?.GatherFloats();
                Say($"pane windows now {ws?.Floats.Count ?? -1}");
                break;
            case "claude": SendSelectionToClaude(); break;
            case "switch":
                if (Whole(arg) is { } index) SwitchToIndex(index - 1);
                break;
            case "close": CloseActiveTab(); break;
            case "tree":
                if (PaneKinds.Parse(arg) is { } listed && ws is not null && TabOf(ws, listed) is { } listedPane)
                {
                    // One pane's views, to any depth, with each list's row count.
                    Tree(ws.PaneView(listedPane), 0, 14);
                }
                else if (ws is not null)
                {
                    Tree(ws.Dock, 0, 7);
                }
                break;
            case "panes":
                if (ws is not null)
                {
                    Say($"panes [{string.Join(", ", ws.AllTabs.Select(tab => tab.Kind.RawValue() + (tab.Kind == PaneKind.Editor ? ":" + Paths.Name(tab.Id) : "")))}] "
                        + $"active={ws.ActiveDock.ActivePane?.Kind.RawValue() ?? "-"} workspace={ws.Name} branch={ws.Git.BranchLabel}");
                }
                else
                {
                    Say("no workspace is open");
                }
                break;
            case "status": Say($"status bar: {statusBar.AllText}"); break;
            case "capture":
                // A picture of this window alone, exactly as it is on screen.
                Capture(Window, arg);
                break;
            case "update":
                // "update:check" looks quietly, "update:ask" as Check for Updates
                // does, "update:install" restarts into a downloaded version.
                switch (arg)
                {
                    case "check": UpdateCenter.Shared.Check(asked: false); break;
                    case "ask": UpdateCenter.Shared.Check(asked: true); break;
                    case "install": UpdateCenter.Shared.RestartToInstall(); break;
                    default: Say($"update state: {UpdateCenter.Shared.StateForLog}"); break;
                }
                break;
            case "scrollend":
                // Scrolls the active pane's first scrolling area to its end.
                if (ws?.ActiveDock.ActivePane is { } active)
                {
                    var view = ws.PaneView(active);
                    (view as ScrollViewer ?? Ui.Descendant<ScrollViewer>(view))?.ScrollToEnd();
                }
                break;
            case "github":
                // Asks GitHub's API with this PC's sign-in, as the update
                // check and Alliance do, and says how it went: "github:repos/owner/name".
                Core.Background(() =>
                {
                    var (text, error) = GitHub.Api(arg);
                    Say(text is null ? $"github {arg}: {error}" : $"github {arg}: answered, {text.Length} characters");
                });
                break;
            case "frame":
            {
                // "frame:x,y,w,h" moves and sizes the window, from the top left of the screen.
                var at = arg.Split(',').Select(Number).ToList();
                if (at is [{ } x, { } y, { } w, { } h])
                {
                    if (Window.WindowState == WindowState.Maximized) Window.WindowState = WindowState.Normal;
                    (Window.Left, Window.Top, Window.Width, Window.Height) = (x, y, w, h);
                }
                break;
            }
            case "minimize": Window.WindowState = WindowState.Minimized; break;
            case "restore": Window.WindowState = WindowState.Normal; break;
            case "zoom": Window.WindowState = Window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; break;
            case "fullscreen": ToggleFullScreen(); break;
            case "chrome":
            {
                // Where the bars and the dock are, to check that they fit the window.
                var dock = dockHolder.TranslatePoint(new Point(0, 0), root).Y;
                Say($"chrome[{arg}] window={Window.ActualHeight:0} inside={root.ActualHeight:0} bar={topBar.ActualHeight:0} "
                    + $"dock={dock:0}+{dockHolder.ActualHeight:0} status={statusBar.TranslatePoint(new Point(0, 0), root).Y:0}+{statusBar.ActualHeight:0}");
                break;
            }
            case "extension":
                if (ws is not null) ExtensionStep(ws, arg);
                break;
            case "rightclick": RightClickStep(arg); break;
            case "alliance": AllianceStep(arg); break;
            case "snapshot": Snapshot(arg); break;
            default: Say($"unknown script step {step}"); break;
        }
    }

    /// <summary>The first tab of a kind in a workspace, in any of its windows.</summary>
    private static PaneRef? TabOf(WorkspaceController ws, PaneKind kind)
    {
        foreach (var tab in ws.AllTabs)
        {
            if (tab.Kind == kind) return tab;
        }
        return null;
    }

    private static TerminalPane? FirstTerminal(WorkspaceController? ws) =>
        ws?.AllTabs.Where(tab => tab.Kind == PaneKind.Terminal).Select(ws.ExistingPane).OfType<TerminalPane>().FirstOrDefault();

    private static void WriteText(string file, string text)
    {
        try
        {
            var full = Path.GetFullPath(file);
            Directory.CreateDirectory(Paths.Parent(full));
            var partial = full + ".part";
            File.WriteAllText(partial, text);
            File.Move(partial, full, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Log.Error($"run: {file} could not be written", error);
        }
    }

    private static void DebugStep(WorkspaceController ws, string arg)
    {
        var debugger = ws.Debugger;
        switch (arg)
        {
            case "start": debugger.Start(); break;
            case "continue": debugger.Resume(); break;
            case "over": debugger.StepOver(); break;
            case "in": debugger.StepIn(); break;
            case "out": debugger.StepOut(); break;
            case "stop": debugger.Stop(); break;
            case "state":
                var top = debugger.SelectedFrame >= 0 && debugger.SelectedFrame < debugger.Frames.Count ? debugger.Frames[debugger.SelectedFrame] : null;
                var frame = top is null ? "-" : $"{top.Name} {Paths.Name(top.Path ?? "")}:{top.Line}";
                Say($"debugger {debugger.State.ToString().ToLowerInvariant()} reason=[{debugger.StopReason}] frame={frame} frames={debugger.Frames.Count} "
                    + $"scopes=[{string.Join(", ", debugger.Scopes.Select(scope => scope.Name))}]");
                if (debugger.Scopes.FirstOrDefault() is { } first)
                {
                    debugger.ChildrenOf(first, () =>
                        Say($"locals [{string.Join(", ", (first.Children ?? []).Take(8).Select(variable => $"{variable.Name}={variable.Value}"))}]"));
                }
                break;
            default:
                if (arg.StartsWith("eval ", StringComparison.Ordinal)) debugger.Evaluate(arg[5..]);
                break;
        }
    }

    /// <summary>One line for each view under a view: what it is, where, and how big.</summary>
    private static void Tree(DependencyObject view, int depth, int limit)
    {
        if (depth >= limit) return;
        var line = new string(' ', depth * 2) + view.GetType().Name;
        if (view is FrameworkElement element)
        {
            line += $" {element.ActualWidth:0}x{element.ActualHeight:0} visible={(element.Visibility == Visibility.Visible ? 1 : 0)}";
            if (System.Windows.Automation.AutomationProperties.GetAutomationId(element) is { Length: > 0 } id) line += $" id={id}";
        }
        if (view is RowList list) line += $" rows={list.Rows.Count}";
        if (view is TextBlock { Text.Length: > 0 } text) line += $" \"{(text.Text.Length > 60 ? text.Text[..60] : text.Text)}\"";
        Say(line);
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(view); index++) Tree(VisualTreeHelper.GetChild(view, index), depth + 1, limit);
    }

    // ----- A click and a picture, as the system would give them -----

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, int x, int y, uint data, nuint extra);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr window, IntPtr context, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out NativeRect rect);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr window);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr window, IntPtr context);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr context);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr context, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr context, IntPtr item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr context);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>
    /// Clicks with the real pointer, and puts it back where it was. WPF takes
    /// no notice of a click while the pointer is elsewhere. Nothing is clicked
    /// when another window is in front at that place.
    /// </summary>
    private static void Click(Window window, Point at, bool right = false)
    {
        if (window.Content is not Visual content || PresentationSource.FromVisual(content) is null) return;
        var screen = content.PointToScreen(at);
        if (!TabDrag.IsOver(window, screen))
        {
            Say($"another window is in front at {at.X:0},{at.Y:0}; nothing was clicked");
            return;
        }
        GetCursorPos(out var before);
        SetCursorPos((int)Math.Round(screen.X), (int)Math.Round(screen.Y));
        const uint leftDown = 0x0002, leftUp = 0x0004, rightDown = 0x0008, rightUp = 0x0010;
        mouse_event(right ? rightDown : leftDown, 0, 0, 0, 0);
        mouse_event(right ? rightUp : leftUp, 0, 0, 0, 0);
        Ui.After(0.3, () => SetCursorPos(before.X, before.Y));
    }

    /// <summary>
    /// "realdrag:x1,y1,x2,y2" drags with the real pointer from one point of
    /// the dock to another, by way of the point halfway, and puts the pointer
    /// back; ",alt" holds the real Alt key meanwhile. It is for what "drag"
    /// cannot reach, which is the handling of the mouse itself, and takes a
    /// second and a half. Nothing is pressed, and no key is sent, unless this
    /// window is the one in front.
    /// </summary>
    private void RealDragStep(WorkspaceController ws, string arg)
    {
        var parts = arg.Split(',');
        if (parts.Take(4).Select(Number).ToList() is not [{ } x1, { } y1, { } x2, { } y2]) return;
        var alt = parts.Skip(4).Any(part => part.Trim() == "alt");
        var dock = ws.Dock;
        if (PresentationSource.FromVisual(dock) is null) return;
        dock.UpdateLayout();
        var from = dock.PointToScreen(new Point(x1, y1));
        var to = dock.PointToScreen(new Point(x2, y2));
        var window = new WindowInteropHelper(Window).Handle;
        const uint leftDown = 0x0002, leftUp = 0x0004, keyUp = 0x0002;
        const byte altKey = 0x12;
        GetCursorPos(out var before);
        void Place(Point at) => SetCursorPos((int)Math.Round(at.X), (int)Math.Round(at.Y));
        // Each thing a hand does comes a moment after the one before, so
        // that the window has dealt with one before the next arrives.
        var steps = new Queue<Action>();
        void Next()
        {
            if (steps.Count == 0) return;
            steps.Dequeue()();
            Ui.After(0.12, Next);
        }
        void Stop(string why)
        {
            steps.Clear();
            SetCursorPos(before.X, before.Y);
            Say($"realdrag {arg}: {why}; nothing was pressed");
        }
        steps.Enqueue(() =>
        {
            if (!TabDrag.IsOver(Window, from) || !TabDrag.IsOver(Window, to)) Stop("another window is in front there");
            else if (GetForegroundWindow() != window) Window.Activate();
        });
        steps.Enqueue(() =>
        {
            // A key goes to whichever window is in front, so none is sent to another's.
            if (GetForegroundWindow() != window) Stop("this window is not the one in front");
            else Place(from);
        });
        steps.Enqueue(() => { if (alt) keybd_event(altKey, 0, 0, 0); });
        steps.Enqueue(() => mouse_event(leftDown, 0, 0, 0, 0));
        steps.Enqueue(() => Place(new Point((from.X + to.X) / 2, (from.Y + to.Y) / 2)));
        steps.Enqueue(() => Place(to));
        steps.Enqueue(() => mouse_event(leftUp, 0, 0, 0, 0));
        steps.Enqueue(() => { if (alt) keybd_event(altKey, 0, keyUp, 0); });
        steps.Enqueue(() =>
        {
            SetCursorPos(before.X, before.Y);
            Say($"realdrag {arg}: done");
        });
        Next();
    }

    /// <summary>
    /// "realhover:x,y" rests the real pointer on a point of the dock, holds
    /// the real Alt key down and lets it go again, and says whether the
    /// stretch of a line was shown at each of the three moments. Then the
    /// pointer goes back. Nothing is done unless this window is the one in
    /// front.
    /// </summary>
    private void RealHoverStep(WorkspaceController ws, string arg)
    {
        if (arg.Split(',').Select(Number).ToList() is not [{ } x, { } y]) return;
        var dock = ws.Dock;
        if (PresentationSource.FromVisual(dock) is null) return;
        dock.UpdateLayout();
        var at = dock.PointToScreen(new Point(x, y));
        var window = new WindowInteropHelper(Window).Handle;
        const uint keyUp = 0x0002;
        const byte altKey = 0x12;
        GetCursorPos(out var before);
        var seen = new List<string>();
        var steps = new Queue<Action>();
        void Next()
        {
            if (steps.Count == 0) return;
            steps.Dequeue()();
            Ui.After(0.15, Next);
        }
        void Stop(string why)
        {
            steps.Clear();
            Say($"realhover {arg}: {why}; nothing was pressed");
        }
        steps.Enqueue(() =>
        {
            if (!TabDrag.IsOver(Window, at)) Stop("another window is in front there");
            else if (GetForegroundWindow() != window) Window.Activate();
        });
        steps.Enqueue(() =>
        {
            if (GetForegroundWindow() != window) Stop("this window is not the one in front");
            else SetCursorPos((int)Math.Round(at.X), (int)Math.Round(at.Y));
        });
        steps.Enqueue(() =>
        {
            seen.Add($"resting={dock.ShowsStretch}");
            keybd_event(altKey, 0, 0, 0);
        });
        steps.Enqueue(() =>
        {
            seen.Add($"with Alt={dock.ShowsStretch}");
            keybd_event(altKey, 0, keyUp, 0);
        });
        steps.Enqueue(() =>
        {
            seen.Add($"after={dock.ShowsStretch}");
            SetCursorPos(before.X, before.Y);
            Say($"realhover {arg}: {string.Join(", ", seen)}");
        });
        Next();
    }

    // ----- Extensions -----

    /// <summary>
    /// Steps about extensions: <c>extension:menu</c> logs what is offered,
    /// <c>extension:page &lt;script&gt;</c> runs a script in the page in use, or
    /// in the first one on screen, and logs its result (<c>@file</c> reads the script from a file),
    /// <c>extension:state</c> logs the panes, <c>extension:close</c> closes the
    /// pane in use, <c>extension:restart</c> restarts the extensions,
    /// <c>extension:borrow &lt;id&gt;</c> switches on one of VS Code's,
    /// <c>extension:open &lt;id&gt;</c> opens what one is for, and
    /// <c>extension:installed &lt;label&gt;</c> says which Utopia has itself, as last read.
    /// </summary>
    private static void ExtensionStep(WorkspaceController ws, string arg)
    {
        var views = ws.ExtensionHost.Views;
        var space = arg.IndexOf(' ');
        var what = space < 0 ? arg : arg[..space];
        var rest = space < 0 ? "" : arg[(space + 1)..];
        switch (what)
        {
            case "menu":
                foreach (var menu in views.Menus)
                {
                    Say($"menu {menu.Name}: open=[{string.Join(", ", menu.Openers.Select(item => item.Title))}] "
                        + $"views=[{string.Join(", ", menu.Views.Select(item => item.Title))}] commands={menu.Commands.Count}");
                }
                break;
            case "page":
                // The page in use, or else the first on screen.
                var onScreen = ws.Webviews.Where(pane => pane.IsOnScreen).OrderBy(pane => pane.Ref != ws.ActiveDock.ActivePane).ToList();
                if (onScreen is not [{ } page, ..] || rest.Length == 0)
                {
                    Say("page: none on screen");
                    break;
                }
                page.Evaluate(rest.StartsWith('@') ? File.ReadAllText(rest[1..]) : rest, result => Say($"page[{page.Title}] {result}"));
                break;
            case "close":
                if (ws.ActiveDock.ActivePane is { } active) ws.RequestClose([active]);
                break;
            case "restart": ws.ExtensionHost.Restart(); break;
            case "borrow": ExtensionCatalog.SetBorrowed(rest, on: true); break;
            case "installed": Say($"installed[{rest}] {string.Join(" | ", ExtensionCatalog.Installed().Select(ext => ext.Id))}"); break;
            case "open": Say($"open {rest}: {views.Open(rest)}"); break;
            case "state":
                Say("state " + string.Join(" ", ws.Docks.SelectMany(dock => dock.Model.Groups).Select(group =>
                    "[" + string.Join(", ", group.Tabs.Select((tab, index) => $"{tab.Kind.RawValue()}{(index == group.Active ? "*" : "")}={ws.PaneTitle(tab)}")) + "]")));
                break;
            default: Say($"unknown extension step {arg}"); break;
        }
    }

    private static string Titles(ItemCollection items) =>
        string.Join(" | ", items.OfType<MenuItem>().Select(item =>
            item.Items.Count == 0 ? $"{item.Header}" : $"{item.Header} > [{Titles(item.Items)}]"));

    /// <summary>
    /// "rightclick:x,y" or "rightclick:x,y,Extensions>Open Fixture": a right
    /// click, x,y from the top left of the window. The menu that opens is
    /// logged and closed, and the item named, if any, is chosen.
    /// </summary>
    private void RightClickStep(string arg)
    {
        var parts = arg.Split(',', 3);
        if (parts.Length < 2 || Number(parts[0]) is not { } x || Number(parts[1]) is not { } y) return;
        var wanted = parts.Length == 3 ? parts[2].Split('>') : [];
        ExtensionViews.Latest = null;
        Click(Window, new Point(x, y), right: true);
        Ui.After(0.45, () =>
        {
            if (ExtensionViews.Latest is not { IsOpen: true } menu)
            {
                Say($"no menu at {parts[0]},{parts[1]}");
                return;
            }
            Say($"menu at {parts[0]},{parts[1]}: {Titles(menu.Items)}");
            MenuItem? found = null;
            var list = menu.Items;
            foreach (var title in wanted)
            {
                found = list.OfType<MenuItem>().FirstOrDefault(item => $"{item.Header}" == title);
                if (found is null) break;
                list = found.Items;
            }
            if (wanted.Length > 0 && found is null) Say($"the menu has no {string.Join(">", wanted)}");
            menu.IsOpen = false;
            found?.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        });
    }

    /// <summary>Writes a picture of a whole window, as the system draws it, to a PNG file.</summary>
    private static void Capture(Window window, string path)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero || !GetWindowRect(handle, out var rect)) return;
        var (width, height) = (rect.Right - rect.Left, rect.Bottom - rect.Top);
        if (width <= 0 || height <= 0) return;
        var screen = GetDC(IntPtr.Zero);
        var memory = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, width, height);
        var before = SelectObject(memory, bitmap);
        try
        {
            // 2 is PW_RENDERFULLCONTENT: what the window shows, whatever is in front of it.
            PrintWindow(handle, memory, 2);
            SelectObject(memory, before);
            var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            var full = Path.GetFullPath(path);
            Directory.CreateDirectory(Paths.Parent(full));
            using var stream = File.Create(full);
            encoder.Save(stream);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or COMException)
        {
            Log.Error($"run: a picture could not be written to {path}", error);
        }
        finally
        {
            DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    // ----- Alliance -----

    private void WriteAllianceDump(string file)
    {
        var dump = AllianceCenter.Shared.Dump();
        if (PaneShowing is { } showing) dump["showing"] = showing;
        if (Current is { } ws && AlliancePrime.Shared.PaneOf(ws.Path) is { } pane) dump["pane"] = new JsonObject { ["state"] = pane.Showing.Name };
        if (scriptReplies.Count > 0) dump["replies"] = JsonX.List(scriptReplies.Select(reply => reply.Copy()));
        WriteText(file, dump.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary><c>ask &lt;method&gt; &lt;parameters as JSON&gt;</c>: one request to the first worker.</summary>
    private void AllianceAsk(string text)
    {
        var space = text.IndexOf(' ');
        var method = space < 0 ? text : text[..space];
        var parameters = JsonX.Parse(space < 0 ? "" : text[(space + 1)..].Trim()) ?? new JsonObject();
        var place = scriptReplies.Count;
        scriptReplies.Add(new JsonObject { ["error"] = "no answer yet" });
        if (AllianceCenter.Shared.State.Workers.FirstOrDefault() is not { } worker || AllianceCenter.Shared.Peer(worker.Id) is not { } peer)
        {
            scriptReplies[place] = new JsonObject { ["error"] = "the worker is not connected" };
            return;
        }
        peer.Request(method, parameters, (value, failure) =>
        {
            scriptReplies[place] = failure is null
                ? new JsonObject { ["result"] = value.Copy() ?? new JsonObject() }
                : new JsonObject { ["error"] = failure.Message };
            Say($"alliance {method} answered {scriptReplies[place].ToJsonString()}");
        });
    }

    /// <summary><c>alliance:&lt;what&gt; [&lt;argument&gt;]</c> in UTOPIA_RUN.</summary>
    public void AllianceStep(string step)
    {
        var space = step.IndexOf(' ');
        var what = space < 0 ? step : step[..space];
        var argument = space < 0 ? "" : step[(space + 1)..].Trim();
        var alliance = AllianceCenter.Shared;
        var prime = AlliancePrime.Shared;
        var ws = Current;
        switch (what)
        {
            case "accept": alliance.SetAccepting(argument == "on"); break;
            case "add": alliance.AddWorker(argument); break;
            case "allow": alliance.Answer(true); break;
            case "refuse": alliance.Answer(false); break;
            case "leave": alliance.Leave(); break;
            case "dump": WriteAllianceDump(argument); break;
            case "live":
                // Keeps the file up to date, for a check that reads it as it goes.
                liveDump?.Stop();
                liveDump = Ui.Every(0.25, () => WriteAllianceDump(argument));
                break;
            case "ask": AllianceAsk(argument); break;
            case "counterpart":
                // "counterpart <folder on the worker>", for the current workspace and the first worker.
                if (ws is null || alliance.State.Workers.FirstOrDefault() is not { } worker) return;
                prime.RemoteWorkspaces(worker.Id, (offered, _) =>
                {
                    if ((offered ?? []).FirstOrDefault(remote => remote.Path == argument) is not { } remote)
                    {
                        Say($"the worker does not list {argument}");
                        return;
                    }
                    prime.SetCounterpart(ws.Path, worker.Id, remote, problem =>
                    {
                        if (problem is not null) Say($"no counterpart: {problem}");
                    });
                });
                break;
            case "byitself":
                if (ws is not null) prime.SetByItself(argument == "on", ws.Path);
                break;
            case "open":
                // Shows the pane and presses its button.
                if (ws is null) return;
                ws.ShowTool(PaneKind.RemoteClaude);
                if (prime.PaneOf(ws.Path) is { } shown) prime.Open(ws.Path, null, shown);
                break;
            case "type":
                // "\r" is Return.
                if (ws is not null) prime.PaneOf(ws.Path)?.Typed(System.Text.Encoding.UTF8.GetBytes(argument.Replace("\\r", "\r")));
                break;
            case "text":
                // What the pane has been given to draw.
                try
                {
                    File.WriteAllBytes(argument, ws is not null && prime.PaneOf(ws.Path) is { } fedPane ? [.. fedPane.Fed] : []);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    Log.Error($"run: {argument} could not be written", error);
                }
                break;
            case "end":
                if (ws is not null) prime.End(ws.Path);
                break;
            case "check": prime.CheckNow(); break;
            case "stopall": AllianceWorker.Shared.EndAll(); break;
            case "savelayout": SaveLayoutAsDefault(); break;
            case "start":
                if (ws is not null) prime.StartRun(ws.Path);
                break;
            case "obey":
            {
                // Does the steps that are added to a file, a line each, as they
                // are added, so a check can decide what comes next as it goes.
                var done = 0;
                obeyed?.Stop();
                obeyed = Ui.Every(0.2, () =>
                {
                    string text;
                    try
                    {
                        using var stream = new FileStream(argument, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var reader = new StreamReader(stream);
                        text = reader.ReadToEnd();
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    {
                        return;
                    }
                    // A line counts once it is complete.
                    var lines = text.Split('\n');
                    foreach (var raw in lines.Take(lines.Length - 1).Skip(done).ToList())
                    {
                        done++;
                        var line = raw.TrimEnd('\r');
                        if (line.StartsWith("alliance:", StringComparison.Ordinal)) AllianceStep(line["alliance:".Length..]);
                        else if (line.Length > 0) RunScript(line, firstDelay: 0);
                    }
                });
                break;
            }
            default: Say($"unknown alliance step {step}"); break;
        }
    }
}
