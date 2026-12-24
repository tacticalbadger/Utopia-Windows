namespace Utopia;

internal sealed class FileNode(string path, string name, bool isDir)
{
    public string Path { get; } = path;
    public string Name { get; } = name;
    public bool IsDir { get; } = isDir;
    public List<FileNode>? Children;
}

/// <summary>The file tree of the workspace.</summary>
internal sealed class ExplorerPane : Pane
{
    private readonly FileNode root;
    private readonly RowList list = new();
    private readonly DockPanel container = new();
    private readonly PaneHeader header;
    private Dictionary<string, string> status = new(Paths.Comparer);
    private List<string> untrackedDirs = [];
    private HashSet<string> changedDirs = new(Paths.Comparer);
    private readonly HashSet<string> expanded = new(Paths.Comparer);

    public ExplorerPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        root = new FileNode(workspace.Path, workspace.Name, isDir: true);
        header = new PaneHeader(workspace.Name,
            new IconButton(Icons.Document, 12, "New File", () => NewItem(folder: false, near: null)),
            new IconButton(Icons.NewFolder, 12, "New Folder", () => NewItem(folder: true, near: null)),
            new IconButton(Icons.Refresh, 12, "Refresh", ReloadTree),
            new IconButton(Icons.ChevronUp, 11, "Collapse All", () =>
            {
                expanded.Clear();
                Show();
            }));
        DockPanel.SetDock(header, Dock.Top);
        container.Children.Add(header);
        container.Children.Add(list);
        list.Clicked = Activate;
        list.ReturnPressed = Activate;
        list.Toggled = row => Toggle((FileNode)row.Tag!);
        list.DeletePressed = row => Trash((FileNode)row.Tag!);
        list.MenuProvider = row => MenuFor(row?.Tag as FileNode);
        System.Windows.Automation.AutomationProperties.SetAutomationId(list, "ExplorerList");
        GitChanged();
        Show();
    }

    public override FrameworkElement View => container;

    public override void Focus() => list.Focus();

    public override void ApplyTheme()
    {
        container.Background = T.B(K.SidebarBg);
        Show();
    }

    // ----- Tree -----

    private List<FileNode> Read(FileNode node)
    {
        var hidden = AppState.Shared.Settings.ShowHiddenFiles;
        Perf.Count("folders listed");
        var entries = Core.Try<List<DirEntry>>("fs.list_dir", new { path = node.Path, show_hidden = hidden }) ?? [];
        var old = (node.Children ?? []).GroupBy(child => child.Name, Paths.Comparer).ToDictionary(group => group.Key, group => group.First(), Paths.Comparer);
        // Nodes that still exist are kept, with whatever was read below them.
        return [.. entries.Select(entry =>
            old.TryGetValue(entry.Name, out var existing) && existing.IsDir == entry.Dir && existing.Name == entry.Name
                ? existing
                : new FileNode(Paths.Canonical(entry.Path), entry.Name, entry.Dir))];
    }

    private List<FileNode> ChildrenOf(FileNode node) => node.Children ??= Read(node);

    private void Toggle(FileNode node)
    {
        if (!node.IsDir) return;
        if (!expanded.Remove(node.Path)) expanded.Add(node.Path);
        Show();
    }

    private void Activate(Row row)
    {
        var node = (FileNode)row.Tag!;
        if (node.IsDir) Toggle(node); else Workspace.OpenFile(node.Path);
    }

    /// <summary>Draws the tree as it stands: every folder that is open, to any depth.</summary>
    private void Show()
    {
        var theme = T.C;
        var rows = new List<Row>();
        var selected = (list.SelectedRow?.Tag as FileNode)?.Path;
        void Walk(FileNode parent, int depth)
        {
            foreach (var node in ChildrenOf(parent))
            {
                var mark = MarkFor(node);
                var tint = ColorFor(mark);
                var dirChanged = node.IsDir && changedDirs.Contains(node.Path);
                var textColor = tint ?? (dirChanged ? theme[K.Modified].Mixed(theme[K.SidebarFg], 0.35) : theme[K.SidebarFg]);
                var open = node.IsDir && expanded.Contains(node.Path);
                var row = new Row
                {
                    Tag = node,
                    Indent = depth * 13,
                    Expanded = node.IsDir ? open : null,
                    Icon = node.IsDir ? (open ? Icons.FolderOpen : Icons.Folder) : Icons.ForFile(node.Name, false),
                    IconBrush = (node.IsDir ? theme[K.Accent].Mixed(theme[K.SidebarFg], 0.35) : theme[K.Muted]).Brush(),
                    Text = [new Span(node.Name, textColor.Brush())],
                    Tip = Paths.AbbreviatingTilde(node.Path),
                };
                if (mark is not null && !node.IsDir)
                {
                    row.Trailing = mark;
                    row.TrailingBrush = textColor.Brush();
                }
                rows.Add(row);
                if (open) Walk(node, depth + 1);
            }
        }
        Walk(root, 0);
        list.SetRows(rows);
        if (selected is not null)
        {
            var index = rows.FindIndex(row => Paths.Same(((FileNode)row.Tag!).Path, selected));
            list.Select(index, reveal: false, tell: false);
        }
    }

    /// <summary>Reads every folder that is open in the tree again.</summary>
    private void Refresh()
    {
        void Reread(FileNode node)
        {
            if (node.Children is null) return;
            node.Children = Read(node);
            foreach (var child in node.Children.Where(child => child.IsDir)) Reread(child);
        }
        Reread(root);
        Show();
    }

    /// <summary>Forgets everything and reads the tree afresh.</summary>
    public void ReloadTree()
    {
        root.Children = null;
        Show();
    }

    /// <summary>
    /// Files changed on disk. Only the folders that are open in the tree and
    /// had something made, removed, renamed or written in them are read
    /// again, and the tree is drawn again only if one was: a build that
    /// fills a folder nobody has opened costs nothing here. With no paths
    /// given anything may have changed, and every open folder is read.
    /// </summary>
    public override void FilesChanged(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            Refresh();
            return;
        }
        var folders = new HashSet<string>(Paths.Comparer);
        foreach (var path in paths)
        {
            // More changed than the watcher could keep word of: it names the workspace itself.
            if (Paths.Same(path, root.Path))
            {
                Refresh();
                return;
            }
            folders.Add(Paths.Parent(path));
        }
        var any = false;
        void Reread(FileNode node)
        {
            if (node.Children is null) return;
            if (folders.Contains(node.Path))
            {
                node.Children = Read(node);
                any = true;
            }
            foreach (var child in node.Children.Where(child => child.IsDir)) Reread(child);
        }
        Reread(root);
        if (any) Show();
    }

    /// <summary>Opens a folder in the tree, and the folders that lead to it, as clicking each would.</summary>
    public void Open(string folder)
    {
        if (!Paths.IsInside(folder, root.Path)) return;
        var at = root.Path;
        foreach (var part in Paths.Relative(folder, root.Path).Split('/'))
        {
            at = Paths.Join(at, part);
            expanded.Add(at);
        }
        Show();
    }

    /// <summary>Selects a file in the tree, opening the folders that lead to it.</summary>
    public void Select(string path, bool reveal = true)
    {
        if (!Paths.IsInside(path, root.Path)) return;
        var node = root;
        foreach (var part in Paths.Relative(path, root.Path).Split('/'))
        {
            var next = ChildrenOf(node).FirstOrDefault(child => Paths.Same(child.Name, part));
            if (next is null) return;
            if (reveal && !ReferenceEquals(node, root)) expanded.Add(node.Path);
            node = next;
        }
        if (reveal) Show();
        var index = list.Rows.ToList().FindIndex(row => ReferenceEquals(row.Tag, node));
        if (index >= 0) list.Select(index, reveal, tell: false);
    }

    // ----- Git marks -----

    public override void GitChanged()
    {
        var map = new Dictionary<string, string>(Paths.Comparer);
        var dirs = new List<string>();
        var parents = new HashSet<string>(Paths.Comparer);
        var b = Workspace.GitRoot;
        foreach (var file in Workspace.Git.Changed)
        {
            var full = Paths.Join(b, file.Path.TrimEnd('/'));
            var letter = file.Conflict ? "!" : file.IsUntracked ? "U" : (file.Y != "." ? file.Y : file.X);
            if (file.Path.EndsWith('/')) dirs.Add(full);
            map[full] = letter;
            var parent = Paths.Parent(full);
            while (parent.Length >= root.Path.Length && parent.Length > 3)
            {
                if (!parents.Add(parent)) break;
                parent = Paths.Parent(parent);
            }
        }
        if (map.Count == status.Count && map.All(pair => status.TryGetValue(pair.Key, out var was) && was == pair.Value)) return;
        status = map;
        untrackedDirs = dirs;
        changedDirs = parents;
        Show();
    }

    private string? MarkFor(FileNode node)
    {
        if (status.TryGetValue(node.Path, out var mark)) return mark;
        return untrackedDirs.Any(dir => Paths.IsInside(node.Path, dir)) ? "U" : null;
    }

    private static Color? ColorFor(string? mark) => mark switch
    {
        "M" or "R" or "T" => T.Of(K.Modified),
        "A" => T.Of(K.Added),
        "D" => T.Of(K.Deleted),
        "U" => T.Of(K.Untracked),
        "!" => T.Of(K.Conflict),
        _ => null,
    };

    // ----- File actions -----

    private ContextMenu MenuFor(FileNode? node)
    {
        var menu = Make.Menu(
            Make.Item("New File…", () => NewItem(folder: false, near: node)),
            Make.Item("New Folder…", () => NewItem(folder: true, near: node)));
        if (node is null) return menu;
        menu.Items.Add(new Separator());
        if (!node.IsDir) menu.Items.Add(Make.Item("Open", () => Workspace.OpenFile(node.Path)));
        menu.Items.Add(Make.Item("Reveal in File Explorer", () => Shell32.Reveal(node.Path)));
        menu.Items.Add(Make.Item("Open in Terminal", () => Workspace.NewTerminal(node.IsDir ? node.Path : Paths.Parent(node.Path))));
        menu.Items.Add(Make.Item("Mention in Claude", () =>
            Workspace.SendToClaude($"@{Paths.Relative(node.Path, Workspace.Path)}{(node.IsDir ? "/" : "")} ")));
        menu.Items.Add(new Separator());
        menu.Items.Add(Make.Item("Copy Path", () => Shell32.Copy(node.Path)));
        menu.Items.Add(Make.Item("Copy Relative Path", () => Shell32.Copy(Paths.Relative(node.Path, Workspace.Path))));
        menu.Items.Add(new Separator());
        menu.Items.Add(Make.Item("Rename…", () => Rename(node)));
        menu.Items.Add(Make.Item("Move to Recycle Bin", () => Trash(node)));
        return menu;
    }

    private void NewItem(bool folder, FileNode? near)
    {
        var anchor = near ?? list.SelectedRow?.Tag as FileNode;
        var directory = anchor is null ? root.Path : anchor.IsDir ? anchor.Path : Paths.Parent(anchor.Path);
        var shown = Paths.Same(directory, root.Path) ? Workspace.Name : Paths.Relative(directory, root.Path);
        var name = Dialog.Prompt(folder ? "New Folder" : "New File", $"In {shown}", placeholder: "Name", button: "Create");
        if (name is null) return;
        var target = Paths.Canonical(Paths.Join(directory, name));
        if (File.Exists(target) || Directory.Exists(target))
        {
            Dialog.Error($"{name} already exists", "Choose another name.", Window);
            return;
        }
        try
        {
            if (folder)
            {
                Directory.CreateDirectory(target);
            }
            else
            {
                Directory.CreateDirectory(Paths.Parent(target));
                File.WriteAllBytes(target, []);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Dialog.Error($"{name} could not be created", error.Message, Window);
            return;
        }
        expanded.Add(directory);
        Refresh();
        Select(target);
        if (!folder) Workspace.OpenFile(target);
    }

    private void Rename(FileNode node)
    {
        var name = Dialog.Prompt($"Rename {node.Name}", value: node.Name, button: "Rename");
        if (name is null || name == node.Name) return;
        var target = Paths.Join(Paths.Parent(node.Path), name);
        try
        {
            if (node.IsDir) Directory.Move(node.Path, target); else File.Move(node.Path, target);
            Refresh();
            Select(target);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Dialog.Error($"{node.Name} could not be renamed", error.Message, Window);
        }
    }

    private void Trash(FileNode node)
    {
        if (!Dialog.Confirm($"Move “{node.Name}” to the Recycle Bin?", "You can put it back from the Recycle Bin.", "Move to Recycle Bin")) return;
        if (RecycleBin.Send(node.Path) is { } failure)
        {
            Dialog.Error($"{node.Name} could not be moved to the Recycle Bin", failure, Window);
            return;
        }
        Refresh();
    }
}
