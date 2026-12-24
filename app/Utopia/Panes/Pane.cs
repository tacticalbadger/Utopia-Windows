using System.Runtime.InteropServices;

namespace Utopia;

/// <summary>One dockable pane. Subclasses supply the view.</summary>
internal abstract class Pane
{
    public WorkspaceController Workspace { get; }
    public PaneRef Ref { get; }

    protected Pane(WorkspaceController workspace, PaneRef pane)
    {
        Workspace = workspace;
        Ref = pane;
        // The ones that are gone are struck off as the list grows: a long day
        // of opening and closing leaves no more here than is still held.
        if (Made.Count >= tidyAt)
        {
            Made.RemoveAll(made => !made.TryGetTarget(out _));
            tidyAt = Math.Max(64, Made.Count * 2);
        }
        Made.Add(new WeakReference<Pane>(this));
    }

    // Every pane made, for as long as anything still holds it. Asked for
    // after tabs have been opened and closed many times, it says whether a
    // closed pane was let go: one that was not keeps its views, and a
    // terminal its eight thousand lines, for as long as the app runs.
    private static readonly List<WeakReference<Pane>> Made = [];
    private static int tidyAt = 64;

    /// <summary>How many panes of each kind are still held, counted on the window's thread after the memory has been tidied.</summary>
    public static string Alive()
    {
        Made.RemoveAll(made => !made.TryGetTarget(out _));
        var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var made in Made)
        {
            if (made.TryGetTarget(out var pane)) kinds[pane.GetType().Name] = kinds.GetValueOrDefault(pane.GetType().Name) + 1;
        }
        return string.Join(" ", kinds.Select(kind => $"{kind.Key}={kind.Value}"));
    }

    public abstract FrameworkElement View { get; }
    public virtual string Title => Ref.DefaultTitle;
    public virtual bool IsDirty => false;

    public virtual void ApplyTheme() { }
    /// <summary>The pane came to the front of its group.</summary>
    public virtual void DidShow() { }
    public virtual void Focus() => View.Focus();
    /// <summary>Return false to keep the pane open (for example, unsaved changes).</summary>
    public virtual bool ConfirmClose() => true;
    public virtual void Dispose() { }
    /// <summary>The repository's state was read again.</summary>
    public virtual void GitChanged() { }
    /// <summary>Files under the workspace changed on disk.</summary>
    public virtual void FilesChanged(IReadOnlyList<string> paths) { }

    /// <summary>The window the pane is shown in, for a question it asks.</summary>
    protected Window? Window => System.Windows.Window.GetWindow(View);
}

/// <summary>Makes the pane for a reference.</summary>
internal static class PaneFactory
{
    public static Pane Make(PaneRef pane, WorkspaceController workspace) => pane.Kind switch
    {
        PaneKind.Explorer => new ExplorerPane(workspace, pane),
        PaneKind.Search => new SearchPane(workspace, pane),
        PaneKind.SourceControl => new SourceControlPane(workspace, pane),
        PaneKind.GitGraph => new GitGraphPane(workspace, pane),
        PaneKind.Terminal => new TerminalPane(workspace, pane),
        PaneKind.Claude => new ClaudePane(workspace, pane),
        PaneKind.Editor => new EditorPane(workspace, pane),
        PaneKind.Diff => new DiffPane(workspace, pane),
        PaneKind.Settings => new SettingsPane(workspace, pane),
        PaneKind.Extensions => new ExtensionsPane(workspace, pane),
        PaneKind.Keys => new KeysPane(workspace, pane),
        PaneKind.Problems => new ProblemsPane(workspace, pane),
        PaneKind.Output => new OutputPane(workspace, pane),
        PaneKind.Debug => new DebugPane(workspace, pane),
        PaneKind.Alliance => new AlliancePane(workspace, pane),
        PaneKind.RemoteClaude => new RemoteClaudePane(workspace, pane),
        PaneKind.Webview or PaneKind.ExtensionView => new WebviewPane(workspace, pane),
        PaneKind.ExtensionDiff => new ExtensionDiffPane(workspace, pane),
        _ => throw new ArgumentOutOfRangeException(nameof(pane)),
    };
}

/// <summary>A strip across the top of a tool pane: a small heading and a few icon buttons at the right.</summary>
internal sealed class PaneHeader : DockPanel
{
    private readonly TextBlock title;
    private readonly List<IconButton> buttons = [];

    public PaneHeader(string text, params IconButton[] actions)
    {
        Height = 28;
        LastChildFill = true;
        title = new TextBlock
        {
            Text = text.ToUpperInvariant(),
            FontFamily = Ui.Font,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 4, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 6, 3) };
        SetDock(row, Dock.Right);
        foreach (var button in actions)
        {
            button.Tint = () => T.Of(K.Muted);
            buttons.Add(button);
            row.Children.Add(button);
        }
        Children.Add(row);
        Children.Add(title);
        Themed.Follow(this, () =>
        {
            title.Foreground = T.B(K.Muted);
            foreach (var button in buttons) button.InvalidateVisual();
        });
    }

    public string Text
    {
        get => title.Text;
        set => title.Text = value.ToUpperInvariant();
    }
}

/// <summary>Windows' Recycle Bin.</summary>
internal static class RecycleBin
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT operation);

    /// <summary>Moves a file or a folder to the Recycle Bin. Returns what went wrong, or null.</summary>
    public static string? Send(string path)
    {
        const uint FO_DELETE = 3;
        const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;
        var operation = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            // The list of names ends with two NULs.
            pFrom = path + "\0\0",
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        var result = SHFileOperationW(ref operation);
        if (result != 0) return $"Windows could not move it to the Recycle Bin (error {result}).";
        return operation.fAnyOperationsAborted ? "It was not moved." : null;
    }
}
