using System.Windows.Controls.Primitives;

namespace Utopia;

/// <summary>Find in Files.</summary>
internal sealed class SearchPane : Pane
{
    private sealed record MatchItem(string Path, SearchMatch Match);

    private readonly DockPanel container = new();
    private readonly TextBox field;
    private readonly ToggleButton caseButton = Toggle("Aa", "Match case");
    private readonly ToggleButton wordButton = Toggle("W", "Whole word");
    private readonly ToggleButton regexButton = Toggle(".*", "Regular expression");
    private readonly TextBlock status = Make.Label("", 11, color: K.Muted);
    private readonly RowList list = new() { RowHeight = 21 };
    private List<SearchFile> files = [];
    private readonly HashSet<string> closed = new(Paths.Comparer);
    private bool startClosed;
    private int generation;

    private static ToggleButton Toggle(string title, string tip) => new()
    {
        Content = title,
        ToolTip = tip,
        FontFamily = new FontFamily(ThemeManager.DefaultCodeFont),
        FontSize = 10.5,
        MinWidth = 30,
        Height = 22,
        Padding = new Thickness(6, 0, 6, 0),
        Margin = new Thickness(0, 0, 4, 0),
        Focusable = false,
    };

    public SearchPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        field = Make.Field($"Search in {workspace.Name}");
        System.Windows.Automation.AutomationProperties.SetAutomationId(field, "SearchField");
        field.Margin = new Thickness(10, 10, 10, 6);
        field.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Run();
            e.Handled = true;
        };
        DockPanel.SetDock(field, Dock.Top);
        var options = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 10, 6) };
        foreach (var button in new[] { caseButton, wordButton, regexButton })
        {
            button.Click += (_, _) => Run();
            options.Children.Add(button);
        }
        status.Margin = new Thickness(6, 0, 0, 0);
        options.Children.Add(status);
        DockPanel.SetDock(options, Dock.Top);
        container.Children.Add(field);
        container.Children.Add(options);
        container.Children.Add(list);
        list.Clicked = Open;
        list.ReturnPressed = Open;
        list.Toggled = Open;
    }

    public override FrameworkElement View => container;

    public override void Focus()
    {
        field.Focus();
        field.SelectAll();
    }

    public int ResultCount => files.Sum(file => file.Matches.Count);

    /// <summary>Puts text in the field (for example the editor's selection) and searches.</summary>
    public void Search(string text)
    {
        field.Text = text;
        Run();
    }

    public override void ApplyTheme()
    {
        container.Background = T.B(K.SidebarBg);
        Show();
    }

    private void Run()
    {
        var query = field.Text;
        generation++;
        var stamp = generation;
        if (query.Length == 0)
        {
            files = [];
            status.Text = "";
            Show();
            return;
        }
        status.Text = "Searching…";
        var args = new
        {
            root = Workspace.Path,
            query,
            @case = caseButton.IsChecked == true,
            word = wordButton.IsChecked == true,
            regex = regexButton.IsChecked == true,
        };
        Core.Async<SearchReply>("search.text", args, (reply, failure) =>
        {
            if (generation != stamp) return;
            if (reply is not null)
            {
                files = reply.Files;
                var count = reply.Files.Count;
                status.Text = reply.Matches == 0
                    ? "No results"
                    : $"{reply.Matches}{(reply.Truncated ? "+" : "")} result{(reply.Matches == 1 ? "" : "s")} in {count} file{(count == 1 ? "" : "s")}";
            }
            else
            {
                files = [];
                status.Text = failure ?? "The search did not finish.";
            }
            closed.Clear();
            // Opening thousands of rows at once is slow, so large result sets start closed.
            startClosed = files.Count > 200;
            if (startClosed) foreach (var file in files) closed.Add(file.Path);
            Show();
        });
    }

    private void Show()
    {
        var theme = T.C;
        var rows = new List<Row>();
        var ink = theme.B(K.SidebarFg);
        var muted = theme.B(K.Muted);
        var line = theme[K.SidebarFg].Mixed(theme[K.SidebarBg], 0.15).Brush();
        var hit = theme.B(K.Accent);
        foreach (var file in files)
        {
            var open = !closed.Contains(file.Path);
            var slash = file.Rel.LastIndexOf('/');
            var name = slash < 0 ? file.Rel : file.Rel[(slash + 1)..];
            var folder = slash < 0 ? "" : file.Rel[..slash];
            var head = new Row
            {
                Tag = file,
                Expanded = open,
                Icon = Icons.ForFile(file.Rel, false),
                IconBrush = muted,
                Text = [new Span(name, ink, Bold: true)],
                Trailing = file.Matches.Count.ToString(),
            };
            if (folder.Length > 0) head.Text.Add(new Span("  " + folder, muted, Size: 11.5));
            rows.Add(head);
            if (!open) continue;
            foreach (var match in file.Matches)
            {
                var row = new Row { Tag = new MatchItem(Paths.Canonical(file.Path), match), Indent = 14, Trailing = match.Line.ToString() };
                var text = match.Text;
                // "pre" and "mlen" count the units a Mac's string does, which are this string's too.
                if (match.Pre >= 0 && match.Mlen > 0 && match.Pre + match.Mlen <= text.Length)
                {
                    row.Text.Add(new Span(text[..match.Pre], line));
                    row.Text.Add(new Span(text.Substring(match.Pre, match.Mlen), hit, Bold: true));
                    row.Text.Add(new Span(text[(match.Pre + match.Mlen)..], line));
                }
                else
                {
                    row.Text.Add(new Span(text, line));
                }
                rows.Add(row);
            }
        }
        list.SetRows(rows);
    }

    private void Open(Row row)
    {
        switch (row.Tag)
        {
            case MatchItem item:
                Workspace.OpenFile(item.Path, item.Match.Line, item.Match.Col, item.Match.Len);
                break;
            case SearchFile file:
                if (!closed.Remove(file.Path)) closed.Add(file.Path);
                Show();
                break;
        }
    }
}
