using ICSharpCode.AvalonEdit;

namespace Utopia;

/// <summary>What one extension offers in a pane's menu.</summary>
/// <param name="Openers">Commands that open the extension's own pages, or act on what is on show.</param>
/// <param name="Views">The pages it declares for a side bar.</param>
internal sealed record ExtensionMenu(string Id, string Name,
    List<ExtensionMenu.Item> Openers, List<ExtensionMenu.Item> Views, List<ExtensionMenu.Item> Commands)
{
    internal sealed record Item(string Id, string Title);

    public bool HasPages => Openers.Count > 0 || Views.Count > 0;

    public static ExtensionMenu? Read(JsonObject wire)
    {
        if (wire.Str("id") is not { } id) return null;
        List<Item> Items(string key) =>
            [.. wire.Arr(key).Objects().Where(entry => entry.Str("id") is not null && entry.Str("title") is not null)
                .Select(entry => new Item(entry.Str("id")!, entry.Str("title")!))];
        return new ExtensionMenu(id, wire.Str("name") ?? id, Items("openers"), Items("views"), Items("commands"));
    }
}

/// <summary>
/// The panes a workspace's extensions fill, and the menu that opens them. It
/// carries what <c>views.js</c> in the extension host says to those panes,
/// and tells it in return which panes are where.
/// </summary>
internal sealed class ExtensionViews(WorkspaceController workspace, ExtensionHost host)
{
    public List<ExtensionMenu> Menus { get; private set; } = [];
    /// <summary>The menu the Extensions menu was last added to, for checking a build.</summary>
    internal static ContextMenu? Latest;
    /// <summary>The group whose menu was used last, where what it opens will go.</summary>
    private (string Group, DateTime Until)? chosen;
    private string reportedTabs = "";
    private bool refreshPending;

    public void Send(string method, JsonObject parameters) => host.NotifyHost(method, parameters);

    // ----- Lifecycle -----

    /// <summary>The panes that ask the host for a page, by id, so it keeps what they need.</summary>
    public IEnumerable<string> WaitingIds =>
        workspace.AllTabs.Where(tab => tab.Kind is PaneKind.Webview or PaneKind.ExtensionView).Select(tab => tab.Id);

    /// <summary>The host is up: every pane on screen gets its page. The others get theirs when shown.</summary>
    public void HostReady()
    {
        RefreshNow();
        foreach (var pane in workspace.Webviews.Where(pane => pane.IsOnScreen)) Attach(pane);
    }

    public void HostStopped()
    {
        Menus = [];
        reportedTabs = "";
        foreach (var pane in workspace.Webviews)
        {
            pane.Detach();
            if (pane.IsOnScreen) Attach(pane);
        }
        // A diff is between documents the host held.
        var diffs = workspace.AllTabs.Where(tab => tab.Kind == PaneKind.ExtensionDiff).ToList();
        if (diffs.Count > 0) workspace.RequestClose(diffs);
        Notices.PostExtensionMenusChanged(workspace);
    }

    /// <summary>Asks the host to fill a pane that has no page yet.</summary>
    public void Attach(WebviewPane pane)
    {
        if (pane.Attached) return;
        void Manage() => workspace.ShowTool(PaneKind.Extensions);
        if (!host.IsReady)
        {
            if (host.Problem is { } problem) pane.ShowNotice(problem, "Manage Extensions…", Manage);
            else pane.ShowNotice("Waiting for the extension to start…");
            return;
        }
        pane.Attached = true;
        var parameters = new JsonObject { ["id"] = pane.Ref.Id };
        if (pane.Ref.Kind == PaneKind.ExtensionView) parameters["view"] = pane.Ref.Id;
        host.Ask("webview.attach", parameters, (answer, failure) =>
        {
            if (!pane.Attached) return;
            if (failure is not null)
            {
                // The host stopping is dealt with in HostStopped.
                if (!host.IsReady) return;
                pane.Attached = false;
                pane.ShowNotice($"The extension could not show this: {failure.Message}", "Try Again", () => Attach(pane));
                return;
            }
            if (answer.Flag("gone") != true) return;
            pane.Attached = false;
            if (pane.Ref.Kind == PaneKind.Webview) workspace.RequestClose([pane.Ref]);
            else pane.ShowNotice("The extension that shows this is not installed, or is switched off.", "Manage Extensions…", Manage);
        });
    }

    public void Closed(WebviewPane pane)
    {
        if (pane.Attached) Send("webview.disposed", new JsonObject { ["id"] = pane.Ref.Id });
    }

    // ----- From the host -----

    private WebviewPane? PaneOf(JsonObject p)
    {
        if (p.Str("id") is not { } id) return null;
        // A tab that has not been shown since it was restored has no pane until now.
        foreach (var kind in new[] { PaneKind.Webview, PaneKind.ExtensionView })
        {
            var named = new PaneRef(kind, id);
            if (workspace.ExistingPane(named) is not null || workspace.Contains(named)) return workspace.PaneFor(named) as WebviewPane;
        }
        return null;
    }

    private static void SetOptions(WebviewPane? pane, JsonObject p) => pane?.SetOptions(p.Flag("scripts") ?? false, p.Arr("roots").Strings());

    /// <summary>Takes a notification that is about views. False means it is not.</summary>
    public bool Notified(string method, JsonObject p)
    {
        var focus = !(p.Flag("preserveFocus") ?? false);
        switch (method)
        {
            case "extensions.menu":
                Menus = [.. p.Arr("extensions").Objects().Select(ExtensionMenu.Read).OfType<ExtensionMenu>()];
                Notices.PostExtensionMenusChanged(workspace);
                break;
            case "webview.create":
                if (p.Str("id") is not { } id) break;
                var made = new PaneRef(PaneKind.Webview, id);
                if (workspace.PaneFor(made) is WebviewPane fresh)
                {
                    fresh.Attached = true;
                    SetOptions(fresh, p);
                    fresh.SetTitle(p.Str("title") ?? "");
                }
                Place(made, p.Int("column"), focus);
                break;
            case "webview.html":
                PaneOf(p)?.SetPage(p.Str("html") ?? "", p.Str("origin") ?? "extension", p.Str("state"));
                break;
            case "webview.options":
                SetOptions(PaneOf(p), p);
                break;
            case "webview.title":
                PaneOf(p)?.SetTitle(p.Str("title") ?? "");
                break;
            case "webview.icon":
                PaneOf(p)?.SetIcon(p.Str("path"));
                break;
            case "webview.reveal":
                if (PaneOf(p) is { } revealed) workspace.Activate(revealed.Ref, focus);
                break;
            case "webview.dispose":
                if (PaneOf(p) is { } ended)
                {
                    ended.Attached = false;
                    workspace.RequestClose([ended.Ref]);
                }
                break;
            default:
                return false;
        }
        return true;
    }

    /// <summary>Answers a request that is about views. False means it is not.</summary>
    public bool Requested(string method, JsonObject p, Action<JsonNode?, RpcFailure?> reply)
    {
        var focus = !(p.Flag("preserveFocus") ?? false);
        switch (method)
        {
            case "webview.post":
                var pane = PaneOf(p);
                pane?.Post(p.Str("message") ?? "null");
                reply(JsonValue.Create(pane is not null), null);
                return true;
            case "view.show":
                if (p.Str("id") is { } view) Show(view, focus);
                reply(JsonValue.Create(true), null);
                return true;
            case "diff.show":
                if (p.Str("id") is not { } id) return false;
                var named = new PaneRef(PaneKind.ExtensionDiff, id);
                var opening = p.Flag("open") ?? false;
                if ((opening || workspace.Contains(named)) && workspace.PaneFor(named) is ExtensionDiffPane diff)
                {
                    diff.Show(p.Str("title") ?? "", p.Str("before") ?? "", p.Str("after") ?? "");
                    if (opening) Place(named, p.Int("column"), focus, behind: p.Flag("background") ?? false);
                }
                // The extension looks for the tab as soon as it has this answer.
                RefreshNow();
                reply(JsonValue.Create(true), null);
                return true;
            case "tabs.close":
                var closing = new List<PaneRef>();
                foreach (var tab in p.Arr("tabs").Objects())
                {
                    if (tab.Str("kind") is { } kind && PaneKinds.Parse(kind) is { } known && tab.Str("id") is { } tabId) closing.Add(new PaneRef(known, tabId));
                }
                workspace.RequestClose(closing);
                RefreshNow();
                reply(JsonValue.Create(!closing.Any(workspace.Contains)), null);
                return true;
            default:
                return false;
        }
    }

    // ----- Where things open -----

    private static bool IsDocument(PaneRef pane) =>
        pane.Kind is PaneKind.Editor or PaneKind.Diff or PaneKind.Webview or PaneKind.ExtensionView or PaneKind.ExtensionDiff;

    /// <summary>The groups an extension knows as editor groups, left to right: those that show documents or pages.</summary>
    private List<(DockView Dock, DockNode Group)> EditorGroups =>
        [.. workspace.Docks.SelectMany(dock =>
            dock.Model.Groups.Where(group => group.IsEditorHome || group.Tabs.Any(IsDocument)).Select(group => (dock, group)))];

    /// <summary>
    /// What an extension means by the active editor: the document or page in
    /// use, or else the one on show where files open. Never a terminal or
    /// another tool, whatever has the keyboard.
    /// </summary>
    public PaneRef? ActiveDocument
    {
        get
        {
            if (workspace.ActiveDock.ActivePane is { } active && IsDocument(active)) return active;
            return workspace.Dock.Model.EditorHome().ActiveTab is { } home && IsDocument(home) ? home : null;
        }
    }

    /// <summary>Where the user last asked for something from a pane's menu, if that was just now.</summary>
    private (DockView Dock, DockNode Group)? TakeChosen()
    {
        var taken = chosen;
        chosen = null;
        if (taken is not { } last || last.Until < DateTime.UtcNow) return null;
        foreach (var dock in workspace.Docks)
        {
            if (dock.Model.GroupWithId(last.Group) is { } group) return (dock, group);
        }
        return null;
    }

    /// <summary>
    /// Opens a pane in the column an extension asked for: a number from 1, or
    /// -1 for the group in use and -2 for one beside it.
    /// </summary>
    private void Place(PaneRef pane, int? column, bool focus, bool behind = false)
    {
        if (workspace.Contains(pane))
        {
            if (!behind) workspace.Activate(pane, focus);
            return;
        }
        var columns = EditorGroups;
        var active = workspace.ActiveDock;
        var at = columns.FindIndex(place => place.Group.Id == active.ActiveGroupId);
        var home = at >= 0 ? columns[at] : (Dock: active, Group: active.Model.EditorHome());
        var wanted = column ?? -1;
        if (wanted == -2 || wanted > columns.Count)
        {
            var beside = wanted == -2 || columns.Count == 0 ? home : columns[^1];
            if (beside.Group.Tabs.Count > 0) beside.Dock.OpenBeside(pane, beside.Group, focus);
            else beside.Dock.Open(pane, beside.Group, focus);
            return;
        }
        var target = wanted > 0 ? columns[wanted - 1] : TakeChosen() ?? home;
        var before = target.Group.ActiveTab;
        target.Dock.Open(pane, target.Group, focus);
        if (behind && before is { } shown) target.Dock.Activate(shown, focus: false);
    }

    private void Show(string view, bool focus)
    {
        var pane = new PaneRef(PaneKind.ExtensionView, view);
        if (!workspace.Contains(pane) && TakeChosen() is { } target) target.Dock.Open(pane, target.Group, focus);
        else workspace.Show(pane, focus);
    }

    // ----- What the host is told -----

    /// <summary>Panes were opened, closed, moved or chosen. The host hears of it once, however many changes there were.</summary>
    public void Refresh()
    {
        if (refreshPending) return;
        refreshPending = true;
        Ui.Post(() =>
        {
            refreshPending = false;
            RefreshNow();
        });
    }

    /// <summary>The tabs in the editor groups, as the host is told of them.</summary>
    public JsonArray OpenTabs
    {
        get
        {
            var active = workspace.ActiveDock;
            return JsonX.List(EditorGroups.Select(place => (JsonNode?)new JsonObject
            {
                ["active"] = ReferenceEquals(place.Dock, active) && place.Dock.ActiveGroupId == place.Group.Id,
                ["tabs"] = JsonX.List(place.Group.Tabs.Select((tab, index) => (JsonNode?)new JsonObject
                {
                    ["kind"] = tab.Kind.RawValue(),
                    ["id"] = tab.Id,
                    ["label"] = workspace.PaneTitle(tab),
                    ["active"] = index == place.Group.Active,
                    ["dirty"] = workspace.PaneIsDirty(tab),
                })),
            }));
        }
    }

    public void RefreshNow()
    {
        if (!host.IsReady) return;
        var groups = OpenTabs;
        var text = groups.ToJsonString();
        if (text != reportedTabs)
        {
            reportedTabs = text;
            Send("tabs.update", new JsonObject { ["groups"] = groups });
        }
        var columns = EditorGroups;
        var dock = workspace.ActiveDock;
        foreach (var pane in workspace.Webviews.Where(pane => pane.Attached))
        {
            var visible = pane.IsOnScreen && workspace.IsActive;
            var active = visible && dock.ActivePane == pane.Ref;
            var column = Math.Max(0, columns.FindIndex(place => place.Group.Tabs.Contains(pane.Ref))) + 1;
            var report = $"{visible} {active} {column}";
            if (report == pane.Reported) continue;
            pane.Reported = report;
            Send("webview.state", new JsonObject { ["id"] = pane.Ref.Id, ["visible"] = visible, ["active"] = active, ["column"] = column });
        }
    }

    // ----- Menu -----

    /// <summary>
    /// Opens what an extension is for: the command it puts at the top of an
    /// editor in VS Code, or else its first view. False when it has neither.
    /// </summary>
    public bool Open(string extension)
    {
        if (Menus.FirstOrDefault(menu => menu.Id == extension) is not { } menu) return false;
        if (menu.Openers.FirstOrDefault() is { } opener) host.Run(opener.Id, fromMenu: true);
        else if (menu.Views.FirstOrDefault() is { } view) Show(view.Id, focus: true);
        else return false;
        return true;
    }

    /// <summary>Adds the Extensions menu: what each extension opens, then its other commands.</summary>
    public void AddItems(ContextMenu menu, DockView dock, DockNode group)
    {
        Latest = menu;
        if (menu.Items.Count > 0 && menu.Items[^1] is not Separator) menu.Items.Add(new Separator());
        void Here()
        {
            dock.ActiveGroupId = group.Id;
            chosen = (group.Id, DateTime.UtcNow.AddSeconds(20));
        }
        var sub = Make.Submenu("Extensions");
        menu.Items.Add(sub);
        void Line() => sub.Items.Add(new Separator());
        var offered = Menus.Where(entry => entry.HasPages || entry.Commands.Count > 0).ToList();
        foreach (var entry in offered)
        {
            var commands = entry.Commands.Where(command => entry.Openers.All(opener => opener.Id != command.Id)).ToList();
            MenuItem Commands(string title)
            {
                var list = Make.Submenu(title);
                foreach (var command in commands)
                {
                    list.Items.Add(Make.Item(command.Title, () =>
                    {
                        Here();
                        host.Run(command.Id);
                    }));
                }
                return list;
            }
            if (!entry.HasPages)
            {
                sub.Items.Add(Commands(entry.Name));
                Line();
                continue;
            }
            sub.Items.Add(Make.Heading(entry.Name));
            foreach (var opener in entry.Openers)
            {
                sub.Items.Add(Make.Item(opener.Title, () =>
                {
                    Here();
                    host.Run(opener.Id, fromMenu: true);
                }));
            }
            foreach (var view in entry.Views)
            {
                sub.Items.Add(Make.Item($"Show {view.Title}", () =>
                {
                    Here();
                    Show(view.Id, focus: true);
                }));
            }
            if (commands.Count > 0) sub.Items.Add(Commands("More Commands"));
            Line();
        }
        if (offered.Count == 0)
        {
            sub.Items.Add(Make.Heading(host.Problem ?? (host.IsRunning ? "Nothing to open" : "The extensions are starting…")));
            Line();
        }
        sub.Items.Add(Make.Item("Manage Extensions…", () => workspace.ShowTool(PaneKind.Extensions)));
    }
}

// ----- Diffs an extension shows -----

/// <summary>The difference between two documents that an extension supplied, such as an edit it proposes.</summary>
internal sealed class ExtensionDiffPane(WorkspaceController workspace, PaneRef pane) : Pane(workspace, pane)
{
    private readonly TextEditor text = DiffView.Make();
    private string label = "";
    private string raw = "";
    private int revision;

    public override FrameworkElement View => text;
    public override string Title => label.Length == 0 ? Ref.DefaultTitle : label;
    public override void Focus() => text.TextArea.Focus();

    public override void ApplyTheme()
    {
        DiffView.Style(text);
        Draw();
    }

    private void Draw() => text.Document.Text = raw;

    public void Show(string title, string before, string after)
    {
        label = title;
        var current = ++revision;
        // git compares files, so the two texts are put in a folder of their own for it.
        var folder = Path.Combine(Path.GetTempPath(), $"utopia-diff-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "before"), before);
            File.WriteAllText(Path.Combine(folder, "after"), after);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            raw = $"The two texts could not be compared: {error.Message}\n";
            Draw();
            return;
        }
        Git.Run(folder, ["diff", "--no-index", "--no-color", "--no-ext-diff", "--", "before", "after"], result =>
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            if (current != revision) return;
            // Only the changes are of interest, not the names of the two temporary files.
            var lines = result.Out.Split('\n');
            var first = Array.FindIndex(lines, line => line.StartsWith("@@", StringComparison.Ordinal));
            raw = first >= 0 ? string.Join('\n', lines[first..]) : result.Code is > 1 or < 0 ? result.Message + "\n" : "The two are the same.\n";
            Draw();
        });
    }
}
