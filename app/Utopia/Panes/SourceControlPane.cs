namespace Utopia;

/// <summary>Staging and committing: the working tree's changes, staged and unstaged.</summary>
internal sealed class SourceControlPane : Pane
{
    private sealed record FileItem(GitFile File, bool Staged);

    private readonly Grid container = new();
    private readonly DockPanel repoView = new();
    private readonly StackPanel emptyView = new() { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 40, 16, 0) };
    private readonly TextBlock branchLabel = Make.Label("", 12, FontWeights.Medium, K.SidebarFg);
    private readonly TextBox message;
    private readonly Button commitButton;
    private readonly TextBlock hint = Make.Label("", 12, color: K.Muted, wrap: true);
    private readonly TextBlock cleanHint = Make.Label("", 12, color: K.Muted, wrap: true);
    private readonly RowList list = new();
    private readonly List<IconButton> syncButtons;

    public SourceControlPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        syncButtons =
        [
            new IconButton(Icons.Refresh, 12, "Fetch", () => Sync(["fetch", "--all", "--prune"], "Fetching…")),
            new IconButton(Icons.Download, 12, "Pull", () => Sync(["pull"], "Pulling…")),
            new IconButton(Icons.Upload, 12, "Push", Push),
        ];
        var top = new DockPanel { Height = 30, LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 8, 4) };
        foreach (var button in syncButtons)
        {
            button.Tint = () => T.Of(K.Muted);
            buttons.Children.Add(button);
        }
        DockPanel.SetDock(buttons, Dock.Right);
        branchLabel.Margin = new Thickness(12, 0, 4, 0);
        top.Children.Add(buttons);
        top.Children.Add(branchLabel);
        DockPanel.SetDock(top, Dock.Top);

        message = Make.Field("Message (Ctrl+Enter commits)");
        message.AcceptsReturn = true;
        message.TextWrapping = TextWrapping.Wrap;
        message.VerticalContentAlignment = VerticalAlignment.Top;
        message.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        message.Height = 64;
        message.Margin = new Thickness(10, 2, 10, 6);
        System.Windows.Automation.AutomationProperties.SetAutomationId(message, "CommitMessage");
        message.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.Control) return;
            Commit();
            e.Handled = true;
        };
        Make.TextMenu(message, message, editable: true);
        DockPanel.SetDock(message, Dock.Top);
        commitButton = Make.Button("Commit", Commit);
        commitButton.Margin = new Thickness(10, 0, 10, 8);
        commitButton.HorizontalAlignment = HorizontalAlignment.Stretch;
        DockPanel.SetDock(commitButton, Dock.Top);
        cleanHint.TextAlignment = TextAlignment.Center;
        cleanHint.Margin = new Thickness(16, 16, 16, 0);
        cleanHint.Text = "No changes. The working tree is clean.";
        DockPanel.SetDock(cleanHint, Dock.Top);
        repoView.Children.Add(top);
        repoView.Children.Add(message);
        repoView.Children.Add(commitButton);
        repoView.Children.Add(cleanHint);
        repoView.Children.Add(list);

        hint.TextAlignment = TextAlignment.Center;
        hint.Text = "This folder is not a git repository yet.";
        var init = Make.Button("Initialize Repository", () => Workspace.RunGit(["init"], "Creating a repository…"));
        init.HorizontalAlignment = HorizontalAlignment.Center;
        init.Margin = new Thickness(0, 14, 0, 0);
        emptyView.Children.Add(hint);
        emptyView.Children.Add(init);

        container.Children.Add(repoView);
        container.Children.Add(emptyView);

        list.Clicked = row =>
        {
            if (row.Tag is not FileItem item || item.File.Path.EndsWith('/')) return;
            var mode = item.Staged ? "staged" : item.File.IsUntracked ? "untracked" : "work";
            Workspace.OpenDiff(PaneRef.Diff(mode, item.File.Path));
        };
        list.DoubleClicked = row =>
        {
            if (row.Tag is FileItem item) Workspace.OpenFile(Paths.Join(Workspace.GitRoot, item.File.Path));
        };
        list.MenuProvider = row => row?.Tag is FileItem item ? MenuFor(item) : null;
        GitChanged();
    }

    public override FrameworkElement View => container;

    public override void Focus() => message.Focus();

    public override string Title
    {
        get
        {
            var count = Workspace.Git.Changed.Count;
            return count > 0 ? $"Changes ({count})" : "Changes";
        }
    }

    public override void ApplyTheme()
    {
        container.Background = T.B(K.SidebarBg);
        foreach (var button in syncButtons) button.InvalidateVisual();
        Show();
    }

    // ----- State -----

    public override void GitChanged()
    {
        var status = Workspace.Git;
        var label = status.BranchLabel;
        if (status.Ahead is > 0) label += $"  ↑{status.Ahead}";
        if (status.Behind is > 0) label += $"  ↓{status.Behind}";
        if (status.Repo && status.Upstream is null) label += "  (not published)";
        branchLabel.Text = label;
        repoView.Visibility = status.Repo ? Visibility.Visible : Visibility.Collapsed;
        emptyView.Visibility = status.Repo ? Visibility.Collapsed : Visibility.Visible;
        Show();
        foreach (var dock in Workspace.Docks) dock.RefreshTabs();
    }

    private void Show()
    {
        var status = Workspace.Git;
        var theme = T.C;
        var staged = status.Changed.Where(file => file.HasStaged).ToList();
        var unstaged = status.Changed.Where(file => file.HasUnstaged).ToList();
        var rows = new List<Row>();
        void Section(string title, List<GitFile> files, bool isStaged)
        {
            if (files.Count == 0) return;
            rows.Add(new Row
            {
                Header = true,
                Indent = 6,
                Text = [new Span($"{title.ToUpperInvariant()}  {files.Count}")],
                Actions = [new RowAction(isStaged ? Icons.Remove : Icons.Add, isStaged ? "Unstage All" : "Stage All",
                    () => Workspace.RunGit(isStaged ? ["reset", "-q"] : ["add", "-A"]))],
            });
            foreach (var file in files)
            {
                var letter = file.Conflict ? "!" : file.IsUntracked ? "U" : (isStaged ? file.X : file.Y);
                var isDir = file.Path.EndsWith('/');
                var trimmed = file.Path.TrimEnd('/');
                var slash = trimmed.LastIndexOf('/');
                var name = slash < 0 ? trimmed : trimmed[(slash + 1)..];
                var folder = isDir || slash < 0 ? "" : trimmed[..slash];
                var item = new FileItem(file, isStaged);
                var row = new Row
                {
                    Tag = item,
                    Indent = 6,
                    Icon = Icons.ForFile(trimmed, isDir),
                    IconBrush = theme.B(K.Muted),
                    Text = [new Span(name, theme.B(K.SidebarFg))],
                    Trailing = letter,
                    TrailingBrush = ColorFor(letter).Brush(),
                    Actions = [new RowAction(isStaged ? Icons.Remove : Icons.Add, isStaged ? "Unstage" : "Stage", () => ToggleStage(item))],
                    Tip = file.Path,
                };
                if (folder.Length > 0) row.Text.Add(new Span("  " + folder, theme.B(K.Muted), Size: 11.5));
                rows.Add(row);
            }
        }
        Section("Staged", staged, isStaged: true);
        Section("Changes", unstaged, isStaged: false);
        list.SetRows(rows);
        cleanHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public static Color ColorFor(string letter) => letter switch
    {
        "A" => T.Of(K.Added),
        "D" => T.Of(K.Deleted),
        "U" or "?" => T.Of(K.Untracked),
        "!" => T.Of(K.Conflict),
        _ => T.Of(K.Modified),
    };

    private ContextMenu MenuFor(FileItem item)
    {
        var menu = Make.Menu(
            Make.Item(item.Staged ? "Unstage" : "Stage", () => ToggleStage(item)),
            Make.Item("Open File", () => Workspace.OpenFile(Paths.Join(Workspace.GitRoot, item.File.Path))),
            null,
            Make.Item(item.Staged ? "Unstage All" : "Stage All", () => Workspace.RunGit(item.Staged ? ["reset", "-q"] : ["add", "-A"])));
        if (!item.Staged)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Make.Item(item.File.IsUntracked ? "Move to Recycle Bin…" : "Discard Changes…", () => Discard(item.File)));
        }
        return menu;
    }

    // ----- Actions -----

    private void ToggleStage(FileItem item) =>
        Workspace.RunGit(item.Staged ? ["reset", "-q", "--", item.File.Path] : ["add", "--", item.File.Path]);

    private void Discard(GitFile file)
    {
        var name = Paths.Name(file.Path);
        if (file.IsUntracked)
        {
            if (!Dialog.Confirm($"Move “{name}” to the Recycle Bin?", "It is not tracked by git, so the Recycle Bin is the only copy.", "Move to Recycle Bin")) return;
            var target = Paths.Join(Workspace.GitRoot, file.Path.TrimEnd('/'));
            if (RecycleBin.Send(target) is { } failure)
            {
                Dialog.Error($"{name} could not be moved to the Recycle Bin", failure, Window);
            }
            Workspace.RefreshGit();
        }
        else
        {
            if (!Dialog.Confirm($"Discard the changes to “{name}”?",
                    "This cannot be undone: the file goes back to its last staged or committed state.", "Discard Changes", destructive: true)) return;
            Workspace.RunGit(["checkout", "--", file.Path]);
        }
    }

    private void Commit()
    {
        var text = message.Text.Trim();
        if (text.Length == 0)
        {
            Ui.Beep();
            Focus();
            return;
        }
        var changed = Workspace.Git.Changed;
        if (changed.Count == 0) return;
        if (changed.Any(file => file.HasStaged))
        {
            RunCommit(text);
        }
        else
        {
            if (!Dialog.Confirm("Nothing is staged", "Stage every change and commit them all?", "Stage All and Commit")) return;
            Workspace.RunGit(["add", "-A"], then: result =>
            {
                if (result.Ok) RunCommit(text);
            });
        }
    }

    private void RunCommit(string text) =>
        Workspace.RunGit(["commit", "-m", text], "Committing…", then: result =>
        {
            if (result.Ok) message.Text = "";
        });

    private void Sync(string[] args, string status) => Workspace.RunGit(args, status);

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
}
