using System.Globalization;
using ICSharpCode.AvalonEdit;

namespace Utopia;

/// <summary>
/// The commit graph: every branch drawn as a lane, with the branch list at
/// the side and the selected commit's files and diff below.
/// </summary>
internal sealed class GitGraphPane : Pane
{
    private const double LaneWidth = 14;
    private const double Inset = 12;

    private enum RefKind { Local, Remote, Tag, Stash }

    private sealed record RefItem(RefKind Kind, string Name, string Oid, bool Current = false, string Track = "");

    private sealed record RefGroup(string Title, List<RefItem> Items);

    private sealed record WipFile(GitFile File, bool Staged);

    private readonly DockPanel container = new();
    private readonly DockPanel toolbar = new() { Height = 34, LastChildFill = true };
    private readonly TextBlock countLabel = Make.Label("", 11, color: K.Muted);
    private readonly Button moreButton;
    private readonly RowList graph = new() { RowHeight = 24, TextColor = K.Fg };
    private readonly RowList refsList = new() { RowHeight = 21 };
    private readonly RowList filesList = new() { RowHeight = 21 };
    private readonly Grid refsHolder = new();
    private readonly DockPanel detailLeft = new();
    private readonly TextBlock detailHeader = new() { FontFamily = Ui.Font, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 8, 10, 6) };
    private readonly TextEditor diffText = DiffView.Make();

    private GraphLog log = new([], 1, null);
    private List<RefGroup> groups = [];
    private readonly HashSet<string> closedGroups = [];
    private List<CommitFile> files = [];
    private List<WipFile> wipFiles = [];
    private string? selectedId;
    private int limit = 1500;
    private bool loading;
    private bool stale;
    private readonly Debouncer reloadDebounce = new(0.25);
    private bool loadedOnce;

    public GitGraphPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        moreButton = Make.Button("Show More", () =>
        {
            limit += 3000;
            Reload();
        });
        BuildToolbar();
        graph.Painter = PaintCommit;
        graph.SelectionChanged = row =>
        {
            var id = (row?.Tag as GraphRow)?.Id;
            if (id == selectedId) return;
            selectedId = id;
            LoadDetail();
        };
        graph.MenuProvider = row => row?.Tag is GraphRow commit ? CommitMenu(commit) : null;
        graph.SizeChanged += (_, _) => graph.Redraw();
        System.Windows.Automation.AutomationProperties.SetAutomationId(graph, "GitGraph");

        refsList.Clicked = RefClicked;
        refsList.Toggled = RefClicked;
        refsList.DoubleClicked = row =>
        {
            if (row.Tag is RefItem item) Checkout(item);
            else RefClicked(row);
        };
        refsList.MenuProvider = row => row?.Tag is RefItem item ? RefMenu(item) : null;
        refsHolder.Children.Add(refsList);

        filesList.SelectionChanged = _ => LoadFileDiff();
        filesList.DoubleClicked = FileDoubleClicked;
        DockPanel.SetDock(detailHeader, Dock.Top);
        detailLeft.Children.Add(detailHeader);
        detailLeft.Children.Add(filesList);

        var inner = new SplitView(vertical: false, [detailLeft, diffText], [0.36, 0.64]);
        var right = new SplitView(vertical: true, [graph, inner], [0.6, 0.4]);
        var whole = new SplitView(vertical: false, [refsHolder, right], [0.2, 0.8]);
        DockPanel.SetDock(toolbar, Dock.Top);
        container.Children.Add(toolbar);
        container.Children.Add(whole);
    }

    public override FrameworkElement View => container;

    public override void Focus() => graph.Focus();

    public override void DidShow()
    {
        if (!loadedOnce) Reload();
    }

    public override void GitChanged() => reloadDebounce.Call(Reload);

    // ----- Building -----

    private void BuildToolbar()
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        void Add(string title, string tip, Action action)
        {
            var button = Make.Button(title, action);
            button.ToolTip = tip;
            button.Margin = new Thickness(0, 0, 4, 0);
            button.Padding = new Thickness(9, 2, 9, 3);
            button.MinHeight = 22;
            button.FontSize = 11.5;
            button.Focusable = false;
            System.Windows.Automation.AutomationProperties.SetName(button, title);
            buttons.Children.Add(button);
        }
        Add("Fetch", "Fetch from every remote", () => Workspace.RunGit(["fetch", "--all", "--prune"], "Fetching…"));
        Add("Pull", "Pull the current branch", () => Workspace.RunGit(["pull"], "Pulling…"));
        Add("Push", "Push the current branch", Push);
        Add("Branch", "Create a branch at HEAD", () => CreateBranch("HEAD"));
        Add("Stash", "Stash the uncommitted changes", () => Workspace.RunGit(["stash", "push", "--include-untracked"], "Stashing…"));
        Add("Pop", "Apply the latest stash and drop it", () => Workspace.RunGit(["stash", "pop"], "Applying the stash…"));
        DockPanel.SetDock(buttons, Dock.Left);
        moreButton.Visibility = Visibility.Collapsed;
        moreButton.Margin = new Thickness(8, 0, 8, 0);
        moreButton.MinHeight = 22;
        moreButton.FontSize = 11.5;
        DockPanel.SetDock(moreButton, Dock.Right);
        countLabel.TextAlignment = TextAlignment.Right;
        countLabel.Margin = new Thickness(8, 0, 10, 0);
        toolbar.Children.Add(buttons);
        toolbar.Children.Add(moreButton);
        toolbar.Children.Add(countLabel);
    }

    public override void ApplyTheme()
    {
        var theme = T.C;
        container.Background = theme.B(K.Bg);
        toolbar.Background = theme.B(K.TabBarBg);
        refsHolder.Background = theme.B(K.SidebarBg);
        detailLeft.Background = theme.B(K.SidebarBg);
        DiffView.Style(diffText);
        graph.Redraw();
        ShowRefs();
        ShowFiles();
        ShowHeader();
    }

    // ----- Loading -----

    public void Reload()
    {
        if (!Workspace.IsRepo && loadedOnce)
        {
            log = new GraphLog([], 1, null);
            ShowGraph();
            countLabel.Text = "Not a git repository";
            return;
        }
        if (loading)
        {
            stale = true;
            return;
        }
        loading = true;
        loadedOnce = true;
        var root = Workspace.GitRoot;
        var wip = Workspace.Git.Changed.Count > 0;
        Perf.Count("graph read");
        Core.Async<GraphLog>("git.log", new { root, limit, wip }, (loadedLog, _) =>
        {
            loading = false;
            if (loadedLog is not null)
            {
                log = loadedLog;
                var commits = log.Rows.Count(row => !row.IsWip);
                countLabel.Text = commits == 0 ? "No commits yet" : $"{commits} commit{(commits == 1 ? "" : "s")}";
                moreButton.Visibility = commits < limit ? Visibility.Collapsed : Visibility.Visible;
                ShowGraph();
                if (selectedId is { } id && log.Rows.FindIndex(row => row.Id == id) is var at and >= 0)
                {
                    graph.Select(at, reveal: false, tell: false);
                    if (id == "WIP") LoadDetail();
                }
                else if (selectedId is not null)
                {
                    selectedId = null;
                    LoadDetail();
                }
            }
            if (stale)
            {
                stale = false;
                Reload();
            }
        });
        Core.Async<GitRefs>("git.refs", new { root }, (refs, _) =>
        {
            if (refs is null) return;
            groups = new List<RefGroup>
            {
                new("LOCAL", [.. refs.Local.Select(r => new RefItem(RefKind.Local, r.Name, r.Oid, r.Current, r.Track))]),
                new("REMOTE", [.. refs.Remote.Select(r => new RefItem(RefKind.Remote, r.Name, r.Oid))]),
                new("TAGS", [.. refs.Tags.OrderByDescending(r => r.Time).Select(r => new RefItem(RefKind.Tag, r.Name, r.Oid))]),
                new("STASHES", [.. refs.Stashes.Select(s => new RefItem(RefKind.Stash, s.Name, s.Oid, Track: s.Subject))]),
            }.Where(group => group.Items.Count > 0).ToList();
            ShowRefs();
        });
    }

    private void ShowGraph()
    {
        graph.SetRows([.. log.Rows.Select(row => new Row { Tag = row, Tip = row.IsWip ? null : row.Subject })]);
    }

    /// <summary>How many commits the list shows, for checks.</summary>
    public int CommitCount => log.Rows.Count(row => !row.IsWip);

    /// <summary>Selects a commit by its position in the list.</summary>
    public void Select(int row)
    {
        if (row < 0 || row >= log.Rows.Count) return;
        graph.Select(row);
    }

    private GraphRow? SelectedRow => selectedId is null ? null : log.Rows.FirstOrDefault(row => row.Id == selectedId);

    // ----- Drawing a commit -----

    private double GraphWidth
    {
        get
        {
            var lanes = Math.Min(Math.Max(log.MaxCols, 1), 14);
            return Inset * 2 + (lanes - 1) * LaneWidth + 4;
        }
    }

    private void PaintCommit(DrawingContext dc, Row row, Rect bounds)
    {
        if (row.Tag is not GraphRow commit) return;
        var theme = T.C;
        var graphWidth = GraphWidth;
        var total = bounds.Width;
        var showAuthor = total >= 560;
        var showSha = total >= 420;
        const double authorWidth = 120, dateWidth = 78, shaWidth = 66;
        var fixedWidth = graphWidth + (showAuthor ? authorWidth : 0) + dateWidth + (showSha ? shaWidth : 0);
        var commitWidth = Math.Max(120, total - fixedWidth);

        // The lanes crossing this row, and the commit's dot.
        dc.PushClip(new RectangleGeometry(new Rect(bounds.X, bounds.Y, graphWidth, bounds.Height)));
        double X(int column) => bounds.X + Inset + column * LaneWidth;
        double Y(int v) => bounds.Y + (v == 0 ? 0 : v == 1 ? bounds.Height / 2 : bounds.Height);
        foreach (var line in commit.Lines)
        {
            if (line.Count != 5) continue;
            var from = new Point(X(line[0]), Y(line[1]));
            var to = new Point(X(line[2]), Y(line[3]));
            var pen = Theme.Lane(line[4]).Pen(2);
            if (line[0] == line[2])
            {
                dc.DrawLine(pen, from, to);
            }
            else
            {
                // Bend at the corner between the lane's end and the dot's height.
                var corner = line[1] == 1 ? new Point(to.X, from.Y) : new Point(from.X, to.Y);
                var path = new StreamGeometry();
                using (var context = path.Open())
                {
                    context.BeginFigure(from, isFilled: false, isClosed: false);
                    context.BezierTo(corner, corner, to, isStroked: true, isSmoothJoin: false);
                }
                path.Freeze();
                dc.DrawGeometry(null, pen, path);
            }
        }
        var center = new Point(X(commit.Col), bounds.Y + bounds.Height / 2);
        var color = Theme.Lane(commit.Color);
        var isHead = commit.Id == log.Head;
        var radius = isHead ? 5.5 : 4.5;
        if (commit.IsWip)
        {
            var dashed = new Pen(color.Brush(), 1.5) { DashStyle = new DashStyle([1.7, 1.3], 0) };
            dashed.Freeze();
            dc.DrawEllipse(theme.B(K.Bg), dashed, center, radius, radius);
        }
        else if (commit.Parents.Count > 1)
        {
            dc.DrawEllipse(theme.B(K.Bg), color.Pen(2), center, radius, radius);
        }
        else
        {
            dc.DrawEllipse(color.Brush(), null, center, radius, radius);
            if (isHead) dc.DrawEllipse(theme.B(K.Bg), null, center, 2, 2);
        }
        dc.Pop();

        // The branch and tag labels, then the subject line.
        var left = bounds.X + graphWidth;
        dc.PushClip(new RectangleGeometry(new Rect(left, bounds.Y, commitWidth, bounds.Height)));
        var x = left + 4;
        foreach (var named in commit.Refs)
        {
            var head = named.Kind == "head";
            var prefix = named.Kind == "tag" ? "◆ " : named.Kind == "remote" ? "☁ " : head ? "✓ " : "";
            Color background, foreground;
            switch (named.Kind)
            {
                case "head":
                    background = color;
                    foreground = color.IsDark() ? Colors.White : Colors.Black;
                    break;
                case "local":
                    background = color.WithAlpha(0.3);
                    foreground = theme[K.Fg];
                    break;
                case "tag":
                    background = theme[K.Muted].WithAlpha(0.25);
                    foreground = theme[K.Fg];
                    break;
                default:
                    background = theme[K.Bg];
                    foreground = color.Mixed(theme[K.Fg], 0.25);
                    break;
            }
            var label = Ui.Text(prefix + named.Name, 10.5, foreground.Brush(), graph, head ? FontWeights.Bold : FontWeights.Medium);
            var pill = new Rect(x, bounds.Y + (bounds.Height - 16) / 2, Math.Ceiling(label.Width) + 10, 16);
            if (pill.Right > left + commitWidth - 30) break;
            var outline = named.Kind is "remote" or "detached" ? color.WithAlpha(0.7).Pen(1) : null;
            dc.DrawRoundedRectangle(background.Brush(), outline, pill, 4, 4);
            dc.DrawText(label, new Point(pill.Left + 5, pill.Top + (16 - label.Height) / 2));
            x = pill.Right + 5;
        }
        var subjectColor = commit.IsWip ? theme[K.Modified] : commit.Parents.Count > 1 ? theme[K.Muted] : theme[K.Fg];
        var room = left + commitWidth - x - 8;
        if (room > 8)
        {
            var subject = Ui.Text(commit.Subject, 12.5, subjectColor.Brush(), graph, maxWidth: room);
            if (commit.IsWip) subject.SetFontStyle(FontStyles.Italic);
            dc.DrawText(subject, new Point(x + 2, bounds.Y + (bounds.Height - subject.Height) / 2));
        }
        dc.Pop();

        // Author, date and the short id.
        var column = left + commitWidth;
        void Cell(string text, double width, bool mono = false)
        {
            if (text.Length > 0)
            {
                var drawn = Ui.Text(text, mono ? 11 : 11.5, theme.B(K.Muted), graph, maxWidth: Math.Max(4, width - 8),
                    family: mono ? new FontFamily(ThemeManager.DefaultCodeFont) : null);
                dc.DrawText(drawn, new Point(column + 4, bounds.Y + (bounds.Height - drawn.Height) / 2));
            }
            column += width;
        }
        if (showAuthor) Cell(commit.Author, authorWidth);
        Cell(Paths.RelativeTime(commit.Time), dateWidth);
        if (showSha) Cell(commit.IsWip ? "" : commit.Id[..Math.Min(7, commit.Id.Length)], shaWidth, mono: true);
    }

    // ----- The selected commit -----

    private void ShowHeader()
    {
        var theme = T.C;
        detailHeader.Inlines.Clear();
        if (SelectedRow is { } row)
        {
            detailHeader.Inlines.Add(new System.Windows.Documents.Run(row.Subject) { FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = theme.B(K.Fg) });
            detailHeader.Inlines.Add(new System.Windows.Documents.LineBreak());
            string meta;
            if (row.IsWip)
            {
                meta = "Changes not yet committed";
            }
            else
            {
                var date = DateTimeOffset.FromUnixTimeSeconds((long)row.Time).LocalDateTime.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture);
                meta = $"{row.Author} · {date}\n{row.Id[..Math.Min(10, row.Id.Length)]}" + (row.Parents.Count > 1 ? $" · merge of {row.Parents.Count} parents" : "");
            }
            detailHeader.Inlines.Add(new System.Windows.Documents.Run(meta) { FontSize = 11.5, Foreground = theme.B(K.Muted) });
        }
        else
        {
            detailHeader.Inlines.Add(new System.Windows.Documents.Run("Select a commit to see what it changed.") { Foreground = theme.B(K.Muted) });
        }
    }

    private void LoadDetail()
    {
        ShowHeader();
        files = [];
        wipFiles = [];
        SetDiff("");
        if (SelectedRow is not { } row)
        {
            ShowFiles();
            return;
        }
        if (row.IsWip)
        {
            foreach (var file in Workspace.Git.Changed)
            {
                if (file.HasStaged) wipFiles.Add(new WipFile(file, true));
                if (file.HasUnstaged) wipFiles.Add(new WipFile(file, false));
            }
            ShowFiles();
            return;
        }
        ShowFiles();
        var id = row.Id;
        Core.Async<List<CommitFile>>("git.commit_files", new { root = Workspace.GitRoot, commit = id }, (found, _) =>
        {
            if (selectedId != id) return;
            files = found ?? [];
            ShowFiles();
            if (files.Count > 0) filesList.Select(0);
        });
    }

    private void ShowFiles()
    {
        var theme = T.C;
        var rows = new List<Row>();
        void Add(string path, string letter, object tag)
        {
            var trimmed = path.TrimEnd('/');
            var slash = trimmed.LastIndexOf('/');
            var row = new Row
            {
                Tag = tag,
                Indent = 6,
                Text = [new Span(slash < 0 ? trimmed : trimmed[(slash + 1)..], theme.B(K.SidebarFg))],
                Trailing = letter,
                TrailingBrush = SourceControlPane.ColorFor(letter).Brush(),
                Tip = path,
            };
            if (slash >= 0) row.Text.Add(new Span("  " + trimmed[..slash], theme.B(K.Muted), Size: 11.5));
            rows.Add(row);
        }
        if (SelectedRow?.IsWip == true)
        {
            foreach (var item in wipFiles)
            {
                var letter = item.File.Conflict ? "!" : item.File.IsUntracked ? "U" : (item.Staged ? item.File.X : item.File.Y);
                Add(item.File.Path, letter, item);
            }
        }
        else
        {
            foreach (var file in files) Add(file.Path, file.Status, file);
        }
        filesList.SetRows(rows, keepSelection: false);
    }

    private void SetDiff(string text)
    {
        diffText.Document.Text = text;
        diffText.ScrollToHome();
    }

    private void LoadFileDiff()
    {
        if (SelectedRow is not { } commit || filesList.SelectedRow is not { } row)
        {
            SetDiff("");
            return;
        }
        string[] args;
        switch (row.Tag)
        {
            case WipFile wip:
                args = wip.Staged ? ["diff", "--cached", "--", wip.File.Path]
                    : wip.File.IsUntracked ? ["diff", "--no-index", "--", "/dev/null", wip.File.Path]
                    : ["diff", "--", wip.File.Path];
                break;
            case CommitFile file:
                args = ["show", "--format=", "--diff-merges=first-parent", commit.Id, "--", file.Path];
                break;
            default:
                return;
        }
        var id = commit.Id;
        var tag = row.Tag;
        Git.Run(Workspace.GitRoot, args, result =>
        {
            if (selectedId != id || !ReferenceEquals(filesList.SelectedRow?.Tag, tag)) return;
            SetDiff(result.Out);
        });
    }

    private void FileDoubleClicked(Row row)
    {
        if (SelectedRow is not { } commit) return;
        switch (row.Tag)
        {
            case WipFile wip:
                Workspace.OpenFile(Paths.Join(Workspace.GitRoot, wip.File.Path));
                break;
            case CommitFile file:
                Workspace.OpenDiff(PaneRef.Diff("commit", file.Path, commit.Id));
                break;
        }
    }

    // ----- Branch list -----

    private void ShowRefs()
    {
        var theme = T.C;
        var rows = new List<Row>();
        foreach (var group in groups)
        {
            var open = !closedGroups.Contains(group.Title);
            rows.Add(new Row
            {
                Tag = group,
                Expanded = open,
                Text = [new Span($"{group.Title}  {group.Items.Count}", theme.B(K.Muted), Bold: true, Size: 10.5)],
            });
            if (!open) continue;
            foreach (var item in group.Items)
            {
                var symbol = item.Kind switch
                {
                    RefKind.Local => item.Current ? Icons.CheckCircle : Icons.Branch,
                    RefKind.Remote => Icons.Globe,
                    RefKind.Tag => Icons.Symbol,
                    _ => Icons.Archive,
                };
                var row = new Row
                {
                    Tag = item,
                    Indent = 8,
                    Icon = symbol,
                    IconBrush = item.Current ? theme.B(K.Accent) : theme.B(K.Muted),
                    Text = [new Span(item.Kind == RefKind.Stash ? item.Track : item.Name, theme.B(K.SidebarFg), Bold: item.Current, Size: 12)],
                    Tip = item.Name,
                };
                if (item.Kind == RefKind.Local && item.Track.Length > 0)
                {
                    row.Trailing = item.Track.Replace("[", "").Replace("]", "").Replace("ahead ", "↑").Replace("behind ", "↓").Replace(",", "");
                }
                rows.Add(row);
            }
        }
        refsList.SetRows(rows);
    }

    private void RefClicked(Row row)
    {
        if (row.Tag is RefGroup group)
        {
            if (!closedGroups.Remove(group.Title)) closedGroups.Add(group.Title);
            ShowRefs();
            return;
        }
        if (row.Tag is not RefItem item) return;
        var index = log.Rows.FindIndex(commit => commit.Id == item.Oid);
        if (index >= 0) graph.Select(index);
    }

    private void Checkout(RefItem item)
    {
        switch (item.Kind)
        {
            case RefKind.Local or RefKind.Tag:
                Workspace.RunGit(["checkout", item.Name], $"Checking out {item.Name}…");
                break;
            case RefKind.Remote:
                // origin/feature → a local "feature" that tracks it.
                var local = string.Join('/', item.Name.Split('/').Skip(1));
                var exists = groups.FirstOrDefault(group => group.Title == "LOCAL")?.Items.Any(other => other.Name == local) ?? false;
                Workspace.RunGit(exists ? ["checkout", local] : ["checkout", "--track", item.Name], $"Checking out {local}…");
                break;
            case RefKind.Stash:
                Workspace.RunGit(["stash", "apply", item.Name], $"Applying {item.Name}…");
                break;
        }
    }

    private ContextMenu RefMenu(RefItem item)
    {
        var ws = Workspace;
        var menu = new ContextMenu();
        switch (item.Kind)
        {
            case RefKind.Stash:
                menu.Items.Add(Make.Item("Apply", () => ws.RunGit(["stash", "apply", item.Name], "Applying the stash…")));
                menu.Items.Add(Make.Item("Pop", () => ws.RunGit(["stash", "pop", item.Name], "Applying the stash…")));
                menu.Items.Add(new Separator());
                menu.Items.Add(Make.Item("Drop…", () =>
                {
                    if (Dialog.Confirm($"Drop {item.Name}?", "The stashed changes will be deleted.", "Drop", destructive: true)) ws.RunGit(["stash", "drop", item.Name]);
                }));
                break;
            case RefKind.Tag:
                menu.Items.Add(Make.Item($"Checkout {item.Name}", () => Checkout(item)));
                menu.Items.Add(Make.Item("Copy Name", () => Shell32.Copy(item.Name)));
                menu.Items.Add(new Separator());
                menu.Items.Add(Make.Item("Delete Tag…", () =>
                {
                    if (Dialog.Confirm($"Delete the tag {item.Name}?", "Only the local tag is deleted.", "Delete", destructive: true)) ws.RunGit(["tag", "-d", item.Name]);
                }));
                break;
            default:
                menu.Items.Add(Make.Item($"Checkout {item.Name}", () => Checkout(item)));
                if (!item.Current)
                {
                    menu.Items.Add(Make.Item("Merge into Current Branch", () => ws.RunGit(["merge", item.Name], $"Merging {item.Name}…")));
                    menu.Items.Add(Make.Item("Rebase Current Branch onto This", () => ws.RunGit(["rebase", item.Name], "Rebasing…")));
                }
                menu.Items.Add(Make.Item("Copy Name", () => Shell32.Copy(item.Name)));
                if (item.Kind == RefKind.Local)
                {
                    menu.Items.Add(new Separator());
                    menu.Items.Add(Make.Item("Rename…", () =>
                    {
                        if (Dialog.Prompt($"Rename {item.Name}", value: item.Name, button: "Rename") is { } name && name != item.Name)
                        {
                            ws.RunGit(["branch", "-m", item.Name, name]);
                        }
                    }));
                    if (!item.Current)
                    {
                        menu.Items.Add(Make.Item("Delete…", () =>
                        {
                            if (Dialog.Confirm($"Delete the branch {item.Name}?", "Git refuses if it holds commits that are not merged anywhere else.", "Delete", destructive: true))
                            {
                                ws.RunGit(["branch", "-d", item.Name]);
                            }
                        }));
                    }
                }
                break;
        }
        return menu;
    }

    // ----- Commit actions -----

    private void Push()
    {
        var status = Workspace.Git;
        if (status.Upstream is null && status.Branch is { } branch && branch != "(detached)")
        {
            Workspace.RunGit(["push", "-u", "origin", branch], $"Publishing {branch}…");
        }
        else
        {
            Workspace.RunGit(["push"], "Pushing…");
        }
    }

    private void CreateBranch(string commit)
    {
        var name = Dialog.Prompt("New Branch", $"It starts at {commit[..Math.Min(10, commit.Length)]} and is checked out.", placeholder: "Branch name", button: "Create");
        if (name is not null) Workspace.RunGit(["checkout", "-b", name, commit], $"Creating {name}…");
    }

    private ContextMenu CommitMenu(GraphRow commit)
    {
        var ws = Workspace;
        var menu = new ContextMenu();
        if (commit.IsWip)
        {
            menu.Items.Add(Make.Item("Stash Changes", () => ws.RunGit(["stash", "push", "--include-untracked"], "Stashing…")));
            menu.Items.Add(Make.Item("Show Changes Pane", () => ws.ShowTool(PaneKind.SourceControl)));
            return menu;
        }
        var id = commit.Id;
        var shortId = id[..Math.Min(7, id.Length)];
        foreach (var named in commit.Refs.Where(named => named.Kind == "local"))
        {
            var name = named.Name;
            menu.Items.Add(Make.Item($"Checkout {name}", () => ws.RunGit(["checkout", name], $"Checking out {name}…")));
        }
        menu.Items.Add(Make.Item("Checkout This Commit", () => ws.RunGit(["checkout", id], $"Checking out {shortId}…")));
        menu.Items.Add(Make.Item("Create Branch Here…", () => CreateBranch(id)));
        menu.Items.Add(Make.Item("Create Tag Here…", () =>
        {
            if (Dialog.Prompt("New Tag", $"On commit {shortId}", placeholder: "Tag name", button: "Create") is { } name) ws.RunGit(["tag", name, id]);
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(Make.Item("Cherry-pick", () => ws.RunGit(["cherry-pick", id], $"Cherry-picking {shortId}…")));
        menu.Items.Add(Make.Item("Revert", () => ws.RunGit(["revert", "--no-edit", id], $"Reverting {shortId}…")));
        var branch = ws.Git.BranchLabel;
        var reset = new MenuItem { Header = $"Reset {branch} to Here".Replace("_", "__") };
        reset.Items.Add(Make.Item("Soft — keep the changes staged", () => ws.RunGit(["reset", "--soft", id])));
        reset.Items.Add(Make.Item("Mixed — keep the changes unstaged", () => ws.RunGit(["reset", "--mixed", id])));
        reset.Items.Add(Make.Item("Hard — discard the changes…", () =>
        {
            if (Dialog.Confirm($"Reset {branch} to {shortId} and discard all changes?",
                    "Uncommitted changes to tracked files will be lost. This cannot be undone.", "Reset and Discard", destructive: true))
            {
                ws.RunGit(["reset", "--hard", id]);
            }
        }));
        menu.Items.Add(reset);
        menu.Items.Add(new Separator());
        menu.Items.Add(Make.Item("Copy Commit ID", () => Shell32.Copy(id)));
        menu.Items.Add(Make.Item("Copy Message", () => Shell32.Copy(commit.Subject)));
        return menu;
    }
}
