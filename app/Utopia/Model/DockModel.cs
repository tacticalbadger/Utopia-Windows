using System.Text.Json.Serialization;

namespace Utopia;

internal enum PaneKind
{
    Explorer, Search, SourceControl, GitGraph, Terminal, Claude, Editor, Diff, Settings, Extensions,
    Keys, Problems, Output, Debug,
    Alliance, RemoteClaude,
    // What an extension shows: a page in a tab, one of its side bar views (by
    // the view's id), and a diff between documents of its own.
    Webview, ExtensionView, ExtensionDiff,
}

internal static class PaneKinds
{
    /// <summary>The name a kind is saved under, and that a check names it by: "sourceControl".</summary>
    public static string RawValue(this PaneKind kind)
    {
        var name = kind.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    public static PaneKind? Parse(string raw) =>
        // A number is no name, though Enum.TryParse would take one.
        raw.Length > 0 && char.IsAsciiLetter(raw[0]) && Enum.TryParse<PaneKind>(raw, ignoreCase: true, out var kind) && Enum.IsDefined(kind) ? kind : null;
}

/// <summary>
/// Names one pane. Tool panes have one instance per workspace; editors are
/// keyed by file path, terminals by a unique id, diffs by what they show.
/// </summary>
internal readonly record struct PaneRef(PaneKind Kind, string Id)
{
    /// <summary>What separates the parts of a diff's id.</summary>
    public const char Separator = '\u001f';

    public static PaneRef Tool(PaneKind kind) => new(kind, kind.RawValue());
    public static PaneRef Editor(string path) => new(PaneKind.Editor, path);
    public static PaneRef NewTerminal() => new(PaneKind.Terminal, Guid.NewGuid().ToString().ToUpperInvariant());

    /// <summary>A diff of one file. <paramref name="mode"/> is "work" (unstaged), "staged" or "commit".</summary>
    public static PaneRef Diff(string mode, string path, string commit = "") =>
        new(PaneKind.Diff, string.Join(Separator, mode, commit, path));

    [JsonIgnore]
    public string DefaultTitle => Kind switch
    {
        PaneKind.Explorer => "Explorer",
        PaneKind.Search => "Search",
        PaneKind.SourceControl => "Changes",
        PaneKind.GitGraph => "Git Graph",
        PaneKind.Terminal => "Terminal",
        PaneKind.Claude => "Claude",
        PaneKind.Editor => Paths.Name(Id),
        PaneKind.Diff => Paths.Name(Id.Split(Separator)[^1]),
        PaneKind.Settings => "Settings",
        PaneKind.Extensions => "Extensions",
        PaneKind.Keys => "Keyboard Shortcuts",
        PaneKind.Problems => "Problems",
        PaneKind.Output => "Output",
        PaneKind.Debug => "Debug",
        PaneKind.Alliance => "Alliance",
        PaneKind.RemoteClaude => "Claude on the Worker",
        PaneKind.Webview or PaneKind.ExtensionView => "Extension",
        PaneKind.ExtensionDiff => "Diff",
        _ => Id,
    };

    /// <summary>The icon on the pane's tab.</summary>
    [JsonIgnore]
    public string Symbol => Kind switch
    {
        PaneKind.Explorer => Icons.Folder,
        PaneKind.Search => Icons.Search,
        PaneKind.SourceControl => Icons.Changes,
        PaneKind.GitGraph => Icons.Branch,
        PaneKind.Terminal => Icons.Terminal,
        PaneKind.Claude => Icons.Sparkle,
        PaneKind.Editor => Icons.Document,
        PaneKind.Diff => Icons.Diff,
        PaneKind.Settings => Icons.Settings,
        PaneKind.Extensions => Icons.Puzzle,
        PaneKind.Keys => Icons.Keyboard,
        PaneKind.Problems => Icons.Warning,
        PaneKind.Output => Icons.Lines,
        PaneKind.Debug => Icons.Bug,
        PaneKind.Alliance => Icons.Link,
        PaneKind.RemoteClaude => Icons.Sparkle,
        PaneKind.Webview or PaneKind.ExtensionView => Icons.Puzzle,
        PaneKind.ExtensionDiff => Icons.Diff,
        _ => Icons.Document,
    };
}

internal enum DockEdge { Left, Right, Top, Bottom }

internal static class DockEdges
{
    public static bool IsVertical(this DockEdge edge) => edge is DockEdge.Top or DockEdge.Bottom;
    public static bool IsLeading(this DockEdge edge) => edge is DockEdge.Left or DockEdge.Top;
}

/// <summary>
/// One node of the layout tree: either a split holding other nodes, or a
/// group of panes shown as tabs.
/// </summary>
internal sealed class DockNode : IJsonOnDeserialized
{
    public string Id { get; set; } = NewId();
    public bool IsSplit { get; set; }
    /// <summary>For a split: true stacks the children, false puts them side by side.</summary>
    public bool Vertical { get; set; }
    public List<DockNode> Children { get; set; } = [];
    public List<double> Fractions { get; set; } = [];
    public List<PaneRef> Tabs { get; set; } = [];
    public int Active { get; set; }
    /// <summary>The group files open in; it stays in place even when empty.</summary>
    public bool IsEditorHome { get; set; }

    [JsonIgnore] public DockNode? Parent { get; set; }

    private static string NewId() => Guid.NewGuid().ToString().ToUpperInvariant();

    public DockNode() { }

    public static DockNode Group(IEnumerable<PaneRef> tabs, bool editorHome = false) => new()
    {
        Tabs = [.. tabs],
        IsEditorHome = editorHome,
    };

    public static DockNode Split(IEnumerable<DockNode> children, bool vertical, IEnumerable<double> fractions)
    {
        var node = new DockNode { IsSplit = true, Vertical = vertical, Children = [.. children], Fractions = [.. fractions] };
        foreach (var child in node.Children) child.Parent = node;
        return node;
    }

    public void OnDeserialized()
    {
        if (string.IsNullOrEmpty(Id)) Id = NewId();
        Children ??= [];
        Fractions ??= [];
        Tabs ??= [];
        Children.RemoveAll(child => child is null);
        foreach (var child in Children) child.Parent = this;
        Repair();
    }

    /// <summary>Makes the numbers agree with the contents, whatever was saved.</summary>
    private void Repair()
    {
        if (IsSplit)
        {
            if (Fractions.Count != Children.Count || Fractions.Any(f => !double.IsFinite(f) || f <= 0))
            {
                Fractions = [.. Enumerable.Repeat(1.0 / Math.Max(Children.Count, 1), Children.Count)];
            }
        }
        else
        {
            Active = Math.Min(Math.Max(Active, 0), Math.Max(Tabs.Count - 1, 0));
        }
    }

    [JsonIgnore]
    public PaneRef? ActiveTab => Active >= 0 && Active < Tabs.Count ? Tabs[Active] : null;

    /// <summary>
    /// The tree in words, for logs and checks: <c>row(column(explorer, gitGraph), webview)</c>.
    /// A group is its panes' kinds joined by "+", a file is <c>editor:&lt;its id&gt;</c>,
    /// and a group with no panes is <c>empty</c>.
    /// </summary>
    [JsonIgnore]
    public string Outline
    {
        get
        {
            if (!IsSplit)
            {
                if (Tabs.Count == 0) return "empty";
                return string.Join("+", Tabs.Select(tab => tab.Kind == PaneKind.Editor ? $"editor:{tab.Id}" : tab.Kind.RawValue()));
            }
            return (Vertical ? "column" : "row") + "(" + string.Join(", ", Children.Select(child => child.Outline)) + ")";
        }
    }

    public DockNode Copy()
    {
        try
        {
            var text = JsonSerializer.Serialize(this, AppState.JsonFormat);
            return JsonSerializer.Deserialize<DockNode>(text, AppState.JsonFormat) ?? Group([], editorHome: true);
        }
        catch (JsonException) { return Group([], editorHome: true); }
    }
}

/// <summary>The layout tree of one workspace, and the ways it can be rearranged.</summary>
internal sealed partial class DockLayout
{
    public DockNode Root { get; set; }

    public DockLayout(DockNode root)
    {
        Root = root;
        root.Parent = null;
        Tidy();
    }

    /// <summary>The arrangement a workspace starts with.</summary>
    public static DockNode Standard(bool isRepo)
    {
        var side = DockNode.Group([PaneRef.Tool(PaneKind.Explorer), PaneRef.Tool(PaneKind.Search), PaneRef.Tool(PaneKind.SourceControl)]);
        var center = DockNode.Group(isRepo ? [PaneRef.Tool(PaneKind.GitGraph)] : [], editorHome: true);
        var bottom = DockNode.Group([PaneRef.NewTerminal()]);
        var middle = DockNode.Split([center, bottom], vertical: true, [0.7, 0.3]);
        var right = DockNode.Group([PaneRef.Tool(PaneKind.Claude)]);
        return DockNode.Split([side, middle, right], vertical: false, [0.2, 0.54, 0.26]);
    }

    // ----- Lookups -----

    public List<DockNode> Groups
    {
        get
        {
            var found = new List<DockNode>();
            void Walk(DockNode node)
            {
                if (node.IsSplit) node.Children.ForEach(Walk); else found.Add(node);
            }
            Walk(Root);
            return found;
        }
    }

    public List<PaneRef> AllTabs => [.. Groups.SelectMany(group => group.Tabs)];

    public DockNode? GroupWithId(string? id) => id is null ? null : Groups.FirstOrDefault(group => group.Id == id);

    public DockNode? GroupContaining(PaneRef pane) => Groups.FirstOrDefault(group => group.Tabs.Contains(pane));

    public bool Contains(PaneRef pane) => GroupContaining(pane) is not null;

    /// <summary>
    /// The group new files open in: the one marked as the editors' home, or
    /// failing that one that already shows files, or the first group.
    /// </summary>
    public DockNode EditorHome(string? preferred = null)
    {
        var all = Groups;
        if (preferred is not null && all.FirstOrDefault(group => group.Id == preferred) is { } wanted
            && (wanted.IsEditorHome || wanted.Tabs.Any(tab => tab.Kind is PaneKind.Editor or PaneKind.Diff)))
        {
            return wanted;
        }
        return all.FirstOrDefault(group => group.IsEditorHome)
            ?? all.FirstOrDefault(group => group.Tabs.Any(tab => tab.Kind == PaneKind.Editor))
            ?? all.FirstOrDefault()
            ?? Root;
    }

    // ----- Changes -----

    /// <summary>Adds a pane as a tab and makes it the active one.</summary>
    public void Add(PaneRef pane, DockNode group, int? index = null)
    {
        if (group.IsSplit) return;
        var at = Math.Min(Math.Max(index ?? group.Tabs.Count, 0), group.Tabs.Count);
        group.Tabs.Insert(at, pane);
        group.Active = at;
    }

    /// <summary>Takes a pane out of the tree, closing its group if that leaves it empty.</summary>
    public void Remove(PaneRef pane)
    {
        if (GroupContaining(pane) is not { } group) return;
        var at = group.Tabs.IndexOf(pane);
        group.Tabs.RemoveAt(at);
        if (at < group.Active || group.Active >= group.Tabs.Count)
        {
            group.Active = Math.Max(0, group.Active - 1);
        }
        Tidy();
    }

    /// <summary>Moves a pane into a group, at a tab position when one is given.</summary>
    public void Move(PaneRef pane, string groupId, int? index = null)
    {
        if (GroupWithId(groupId) is not { } target) return;
        var position = index;
        if (GroupContaining(pane) is { } source && ReferenceEquals(source, target))
        {
            var from = source.Tabs.IndexOf(pane);
            source.Tabs.RemoveAt(from);
            if (position is { } p && from < p) position = p - 1;
            Add(pane, target, position);
            return;
        }
        // The target is held so that tidying the source cannot drop it.
        var keep = target.IsEditorHome;
        target.IsEditorHome = true;
        Remove(pane);
        target.IsEditorHome = keep;
        Add(pane, target, position);
    }

    /// <summary>Puts a pane in a new group along one edge of an existing group.</summary>
    public void Split(string groupId, DockEdge edge, PaneRef pane)
    {
        if (GroupWithId(groupId) is not { } target) return;
        var keep = target.IsEditorHome;
        target.IsEditorHome = true;
        Remove(pane);
        target.IsEditorHome = keep;
        var fresh = DockNode.Group([pane]);
        if (target.Parent is { } parent && parent.Vertical == edge.IsVertical() && parent.Children.IndexOf(target) is var i and >= 0)
        {
            var half = parent.Fractions[i] / 2;
            parent.Fractions[i] = half;
            var at = edge.IsLeading() ? i : i + 1;
            parent.Children.Insert(at, fresh);
            parent.Fractions.Insert(at, half);
            fresh.Parent = parent;
        }
        else
        {
            var above = target.Parent;
            var split = DockNode.Split(edge.IsLeading() ? [fresh, target] : [target, fresh], edge.IsVertical(), [0.5, 0.5]);
            Replace(target, above, split);
        }
        Tidy();
    }

    /// <summary>Puts a pane in a new group along one edge of the whole layout.</summary>
    public void DockAtRoot(DockEdge edge, PaneRef pane)
    {
        Remove(pane);
        var fresh = DockNode.Group([pane]);
        if (Root.IsSplit && Root.Vertical == edge.IsVertical())
        {
            const double share = 0.22;
            Root.Fractions = [.. Root.Fractions.Select(f => f * (1 - share))];
            var at = edge.IsLeading() ? 0 : Root.Children.Count;
            Root.Children.Insert(at, fresh);
            Root.Fractions.Insert(at, share);
            fresh.Parent = Root;
        }
        else
        {
            var old = Root;
            Root = DockNode.Split(edge.IsLeading() ? [fresh, old] : [old, fresh], edge.IsVertical(),
                edge.IsLeading() ? [0.24, 0.76] : [0.76, 0.24]);
            Root.Parent = null;
        }
        Tidy();
    }

    private void Replace(DockNode old, DockNode? parent, DockNode replacement)
    {
        if (parent is not null && parent.Children.IndexOf(old) is var i and >= 0)
        {
            parent.Children[i] = replacement;
            replacement.Parent = parent;
        }
        else
        {
            Root = replacement;
            replacement.Parent = null;
        }
    }

    /// <summary>
    /// Removes empty groups, folds away splits with one child, and makes sure
    /// there is always somewhere for files to open.
    /// </summary>
    public void Tidy()
    {
        DockNode? Clean(DockNode node)
        {
            if (!node.IsSplit) return node.Tabs.Count == 0 && !node.IsEditorHome ? null : node;
            var kept = new List<DockNode>();
            var shares = new List<double>();
            for (var i = 0; i < node.Children.Count; i++)
            {
                if (Clean(node.Children[i]) is not { } child) continue;
                var share = i < node.Fractions.Count ? node.Fractions[i] : 1;
                // A split lying the same way as its parent is merged into it.
                if (child.IsSplit && child.Vertical == node.Vertical)
                {
                    for (var j = 0; j < child.Children.Count; j++)
                    {
                        kept.Add(child.Children[j]);
                        shares.Add(share * (j < child.Fractions.Count ? child.Fractions[j] : 1));
                    }
                }
                else
                {
                    kept.Add(child);
                    shares.Add(share);
                }
            }
            if (kept.Count == 0) return null;
            if (kept.Count == 1) return kept[0];
            var total = shares.Sum();
            node.Children = kept;
            node.Fractions = [.. shares.Select(s => total > 0 ? s / total : 1.0 / kept.Count)];
            foreach (var child in kept) child.Parent = node;
            return node;
        }

        Root = Clean(Root) ?? DockNode.Group([], editorHome: true);
        Root.Parent = null;
        var all = Groups;
        if (!all.Any(group => group.IsEditorHome))
        {
            // Prefer a group already showing files, else the first one.
            var home = all.FirstOrDefault(group => group.Tabs.Any(tab => tab.Kind == PaneKind.Editor)) ?? all.FirstOrDefault();
            if (home is not null) home.IsEditorHome = true;
        }
    }
}
