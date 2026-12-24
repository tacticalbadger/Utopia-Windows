using ICSharpCode.AvalonEdit;

namespace Utopia;

/// <summary>Every problem the language servers and extensions have reported, by file.</summary>
internal sealed class ProblemsPane : Pane
{
    private sealed record FileItem(string Uri, string Path, List<Diagnostic> Items);

    private sealed record ProblemItem(string Uri, Diagnostic Diagnostic);

    private readonly DockPanel container = new();
    private readonly TextBlock summary = Make.Label("", 11.5, color: K.Muted);
    private readonly RowList list = new() { TextColor = K.Fg };
    private List<FileItem> files = [];
    private readonly HashSet<string> closed = [];
    private readonly Debouncer reloadDebounce = new(0.15);

    public ProblemsPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        summary.Margin = new Thickness(12, 7, 12, 5);
        DockPanel.SetDock(summary, Dock.Top);
        container.Children.Add(summary);
        container.Children.Add(list);
        list.Clicked = Open;
        list.ReturnPressed = Open;
        list.Toggled = Open;
        workspace.Intelligence.DiagnosticsChanged += Changed;
        Reload();
    }

    public override FrameworkElement View => container;

    public override void Focus() => list.Focus();

    public override void Dispose() => Workspace.Intelligence.DiagnosticsChanged -= Changed;

    public override string Title
    {
        get
        {
            var counts = Workspace.Intelligence.Counts;
            var total = counts.Errors + counts.Warnings;
            return total > 0 ? $"Problems ({total})" : "Problems";
        }
    }

    public override void ApplyTheme()
    {
        container.Background = T.B(K.PanelBg);
        Show();
    }

    private void Changed(string? uri) => reloadDebounce.Call(Reload);

    private void Reload()
    {
        var intelligence = Workspace.Intelligence;
        files = [.. intelligence.AllDiagnostics.Select(entry => new FileItem(entry.Uri, Lsp.Path(entry.Uri) ?? entry.Uri, entry.Items))];
        var counts = intelligence.Counts;
        var servers = intelligence.Running;
        if (files.Count == 0)
        {
            summary.Text = servers.Count == 0
                ? "No problems. No language server is running for the files that are open."
                : $"No problems reported by {string.Join(", ", servers)}.";
        }
        else
        {
            summary.Text = $"{counts.Errors} error{(counts.Errors == 1 ? "" : "s")}, {counts.Warnings} warning{(counts.Warnings == 1 ? "" : "s")} in {files.Count} file{(files.Count == 1 ? "" : "s")}";
        }
        Show();
        Workspace.PaneChanged(this);
    }

    private void Show()
    {
        var theme = T.C;
        var rows = new List<Row>();
        foreach (var file in files)
        {
            var relative = Paths.Relative(file.Path, Workspace.Path);
            var slash = relative.LastIndexOf('/');
            var name = slash < 0 ? Paths.Name(relative) : relative[(slash + 1)..];
            var folder = slash < 0 ? "" : relative[..slash];
            var open = !closed.Contains(file.Uri);
            var head = new Row
            {
                Tag = file,
                Expanded = open,
                Icon = Icons.ForFile(file.Path, false),
                IconBrush = theme.B(K.Muted),
                Text = [new Span(name, theme.B(K.Fg), Bold: true)],
                Trailing = file.Items.Count.ToString(),
            };
            if (folder.Length > 0) head.Text.Add(new Span("  " + folder, theme.B(K.Muted), Size: 11.5));
            rows.Add(head);
            if (!open) continue;
            foreach (var d in file.Items)
            {
                var row = new Row
                {
                    Tag = new ProblemItem(file.Uri, d),
                    Indent = 12,
                    Icon = d.Symbol,
                    IconBrush = d.Color.Brush(),
                    Text = [new Span(d.Message.Replace('\n', ' ').Replace("\r", ""), theme.B(K.Fg), Size: 12)],
                    Trailing = $"{d.Line + 1}:{d.Character + 1}",
                    Tip = d.Message,
                };
                var tail = string.Join(' ', new[] { d.Source, d.Code }.Where(part => part.Length > 0));
                if (tail.Length > 0) row.Text.Add(new Span("  " + tail, theme.B(K.Muted), Size: 11));
                rows.Add(row);
            }
        }
        list.SetRows(rows);
    }

    private void Open(Row row)
    {
        switch (row.Tag)
        {
            case ProblemItem problem:
                var d = problem.Diagnostic;
                Workspace.Intelligence.Open(problem.Uri, Lsp.Range(d.Line, d.Character, d.EndLine, d.EndCharacter));
                break;
            case FileItem file:
                if (!closed.Remove(file.Uri)) closed.Add(file.Uri);
                Show();
                break;
        }
    }
}

/// <summary>What language servers, extensions and debugged programs print.</summary>
internal sealed class OutputPane : Pane
{
    private readonly DockPanel container = new();
    private readonly ComboBox picker = new() { FontFamily = Ui.Font, FontSize = 11.5, MinWidth = 160, MaxWidth = 260, Height = 26 };
    private readonly TextEditor text = DiffView.Make();
    private string channel = "";
    // The span of the channel's text that is on show, as the store counts it.
    private long shownStart;
    private long shownEnd;
    private bool filling;
    private bool changePending;

    public OutputPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        // Output is plain text: the diff view's colours for "+" and "-" lines do not belong here.
        text.TextArea.TextView.LineTransformers.Clear();
        text.TextArea.TextView.BackgroundRenderers.Clear();
        text.Padding = new Thickness(8, 4, 6, 6);
        var top = new DockPanel { Margin = new Thickness(10, 4, 10, 4), LastChildFill = false };
        var clear = Make.Button("Clear", () => Workspace.Intelligence.Output.Clear(channel));
        DockPanel.SetDock(clear, Dock.Right);
        top.Children.Add(clear);
        top.Children.Add(picker);
        DockPanel.SetDock(top, Dock.Top);
        container.Children.Add(top);
        container.Children.Add(text);
        picker.SelectionChanged += (_, _) =>
        {
            if (filling || picker.SelectedItem is not string name) return;
            channel = name;
            Show(full: true);
        };
        workspace.Intelligence.Output.Changed += Changed;
        ReloadChannels();
    }

    public override FrameworkElement View => container;

    public override void Focus() => text.TextArea.Focus();

    public override void DidShow() => ReloadChannels();

    public override void Dispose() => Workspace.Intelligence.Output.Changed -= Changed;

    public override void ApplyTheme()
    {
        container.Background = T.B(K.PanelBg);
        DiffView.Style(text);
        text.Background = T.B(K.PanelBg);
        text.FontSize = 11.5;
        Show(full: true);
    }

    /// <summary>Shows a channel, for "Show Output" commands.</summary>
    public void Select(string name)
    {
        channel = name;
        ReloadChannels();
    }

    private void ReloadChannels()
    {
        var names = Workspace.Intelligence.Output.Order;
        filling = true;
        try
        {
            picker.Items.Clear();
            if (names.Count == 0) picker.Items.Add("Nothing has been printed yet");
            foreach (var name in names) picker.Items.Add(name);
            if (!names.Contains(channel)) channel = names.Count > 0 ? names[^1] : "";
            picker.SelectedItem = channel.Length > 0 ? channel : picker.Items[0];
        }
        finally { filling = false; }
        Show(full: true);
    }

    /// <summary>
    /// Something was printed. A program that prints a thousand lines says
    /// so a thousand times: they are shown together, a moment later.
    /// </summary>
    private void Changed(string name)
    {
        if (changePending) return;
        changePending = true;
        Ui.After(0.05, () =>
        {
            changePending = false;
            var order = Workspace.Intelligence.Output.Order;
            if (!order.Contains(channel) || !picker.Items.OfType<string>().SequenceEqual(order)) ReloadChannels();
            else Show(full: false);
        });
    }

    private void Show(bool full)
    {
        var output = Workspace.Intelligence.Output;
        var (start, end) = output.Span(channel);
        var document = text.Document;
        var atEnd = text.VerticalOffset + text.ViewportHeight >= text.ExtentHeight - 30;
        if (!full && start >= shownStart && start <= shownEnd && end >= shownEnd && document.TextLength == shownEnd - shownStart)
        {
            // Only what is new is added, and what the store let go of is
            // let go of here, so long logs stay quick.
            if (start > shownStart) document.Remove(0, (int)(start - shownStart));
            if (end > shownEnd) document.Insert(document.TextLength, output.From(channel, shownEnd));
        }
        else
        {
            document.Text = output.Contents(channel);
        }
        (shownStart, shownEnd) = (start, end);
        if (atEnd || full) text.ScrollToEnd();
    }
}
