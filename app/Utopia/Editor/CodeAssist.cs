using System.Text;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Rendering;

namespace Utopia;

// ----- Snippets -----

/// <summary>
/// Turns a completion snippet ("print(${1:value})$0") into plain text and the
/// part to leave selected: the first placeholder, or the final cursor stop.
/// </summary>
internal static class Snippet
{
    public static (string Text, (int Start, int Length)? Selection) Expand(string source)
    {
        var done = new StringBuilder();
        var stops = new Dictionary<int, (int Start, int Length)>();
        var i = 0;

        // Parses up to an unescaped terminator, returning the text produced.
        string Parse(char? terminator)
        {
            var text = new StringBuilder();
            while (i < source.Length)
            {
                var c = source[i];
                if (terminator is { } end && c == end)
                {
                    i++;
                    return text.ToString();
                }
                if (c == '\\' && i + 1 < source.Length && "$}\\,|".Contains(source[i + 1]))
                {
                    text.Append(source[i + 1]);
                    i += 2;
                    continue;
                }
                if (c != '$' || i + 1 >= source.Length)
                {
                    text.Append(c);
                    i++;
                    continue;
                }
                var start = done.Length + text.Length;
                var next = source[i + 1];
                if (char.IsAsciiDigit(next))
                {
                    i++;
                    var digits = new StringBuilder();
                    while (i < source.Length && char.IsAsciiDigit(source[i])) digits.Append(source[i++]);
                    if (int.TryParse(digits.ToString(), out var n) && !stops.ContainsKey(n)) stops[n] = (start, 0);
                }
                else if (next == '{')
                {
                    i += 2;
                    var name = new StringBuilder();
                    while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_')) name.Append(source[i++]);
                    var inner = "";
                    if (i < source.Length && source[i] == ':')
                    {
                        i++;
                        // The default may hold placeholders of its own.
                        var held = done.Length;
                        done.Append(text);
                        inner = Parse('}');
                        done.Length = held;
                    }
                    else if (i < source.Length && source[i] == '|')
                    {
                        i++;
                        var choice = new StringBuilder();
                        string? first = null;
                        while (i < source.Length && source[i] != '|')
                        {
                            if (source[i] == ',')
                            {
                                first ??= choice.ToString();
                                choice.Clear();
                            }
                            else
                            {
                                choice.Append(source[i]);
                            }
                            i++;
                        }
                        inner = first ?? choice.ToString();
                        i++;
                        if (i < source.Length && source[i] == '}') i++;
                    }
                    else
                    {
                        // "${1}", or a transform we do not apply: skip to the brace.
                        while (i < source.Length && source[i] != '}') i++;
                        if (i < source.Length) i++;
                    }
                    if (int.TryParse(name.ToString(), out var n) && !stops.ContainsKey(n)) stops[n] = (start, inner.Length);
                    // A variable such as TM_SELECTED_TEXT: its default stands in.
                    text.Append(inner);
                }
                else if (char.IsLetter(next) || next == '_')
                {
                    i++;
                    while (i < source.Length && (char.IsLetterOrDigit(source[i]) || source[i] == '_')) i++;
                }
                else
                {
                    text.Append(c);
                    i++;
                }
            }
            return text.ToString();
        }

        var result = Parse(null);
        var numbered = stops.Keys.Where(key => key > 0).ToList();
        if (numbered.Count > 0) return (result, stops[numbered.Min()]);
        return (result, stops.TryGetValue(0, out var final) ? final : null);
    }
}

// ----- Markdown -----

internal static class Markdown
{
    private static readonly FontFamily Mono = new(ThemeManager.DefaultCodeFont);

    /// <summary>Text with inline marks (`code`, **bold**, *italic*) in a base weight.</summary>
    private static void Inline(InlineCollection inlines, string text, double size, Brush color, FontWeight weight)
    {
        var plain = new StringBuilder();
        void Flush(bool bold = false, bool italic = false, bool code = false)
        {
            if (plain.Length == 0) return;
            var run = new Run(plain.ToString()) { FontSize = code ? size - 0.5 : size, Foreground = color, FontWeight = bold ? FontWeights.SemiBold : weight };
            if (italic) run.FontStyle = FontStyles.Italic;
            if (code) run.FontFamily = Mono;
            inlines.Add(run);
            plain.Clear();
        }
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\\' && i + 1 < text.Length && "\\`*_[]()#".Contains(text[i + 1]))
            {
                plain.Append(text[i + 1]);
                i += 2;
                continue;
            }
            if (c == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i)
                {
                    Flush();
                    plain.Append(text, i + 1, end - i - 1);
                    Flush(code: true);
                    i = end + 1;
                    continue;
                }
            }
            if (c == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    Flush();
                    plain.Append(text, i + 2, end - i - 2);
                    Flush(bold: true);
                    i = end + 2;
                    continue;
                }
            }
            if (c is '*' or '_' && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]) && (i == 0 || !char.IsLetterOrDigit(text[i - 1])))
            {
                var end = text.IndexOf(c, i + 1);
                if (end > i + 1 && !char.IsWhiteSpace(text[end - 1]))
                {
                    Flush();
                    plain.Append(text, i + 1, end - i - 1);
                    Flush(italic: true);
                    i = end + 1;
                    continue;
                }
            }
            // "[words](address)" keeps its words.
            if (c == '[')
            {
                var close = text.IndexOf("](", i + 1, StringComparison.Ordinal);
                var end = close > 0 ? text.IndexOf(')', close + 2) : -1;
                if (close > i && end > close)
                {
                    plain.Append(text, i + 1, close - i - 1);
                    i = end + 1;
                    continue;
                }
            }
            plain.Append(c);
            i++;
        }
        Flush();
    }

    /// <summary>Renders the modest markdown that hovers and documentation use.</summary>
    public static void Render(InlineCollection inlines, string source, double size, Brush color)
    {
        var inCode = false;
        var paragraph = new List<string>();
        var first = inlines.Count == 0;
        void Break()
        {
            if (!first) inlines.Add(new LineBreak());
            first = false;
        }
        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            foreach (var line in paragraph)
            {
                Break();
                Inline(inlines, line, size, color, FontWeights.Normal);
            }
            paragraph.Clear();
        }
        foreach (var raw in source.Replace("\r\n", "\n").Split('\n'))
        {
            var trimmed = raw.Trim(' ', '\t');
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                inCode = !inCode;
                continue;
            }
            if (inCode)
            {
                Break();
                inlines.Add(new Run(raw) { FontFamily = Mono, FontSize = size - 0.5, Foreground = color });
            }
            else if (raw.StartsWith('#'))
            {
                FlushParagraph();
                Break();
                Inline(inlines, raw.TrimStart('#', ' '), size + 1, color, FontWeights.SemiBold);
            }
            else if (trimmed == "---")
            {
                FlushParagraph();
                Break();
                inlines.Add(new Run(" ") { FontSize = 4 });
            }
            else if (trimmed.Length == 0)
            {
                FlushParagraph();
                if (!first)
                {
                    Break();
                    inlines.Add(new Run(" ") { FontSize = 4 });
                }
            }
            else
            {
                paragraph.Add(raw);
            }
        }
        FlushParagraph();
    }
}

// ----- Popups -----

/// <summary>A small floating box beside a place in the text: hovers, problems, signature help, the completion list.</summary>
internal sealed class TextPopup
{
    private readonly Popup popup;
    private readonly Border box;

    /// <summary>What it is showing: "hover" follows the mouse, "signature" the typing.</summary>
    public string Purpose = "hover";

    public TextPopup(FrameworkElement content)
    {
        box = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Child = content,
            Margin = new Thickness(10),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Direction = 270, Opacity = 0.4, Color = Colors.Black },
        };
        popup = new Popup
        {
            AllowsTransparency = true,
            StaysOpen = true,
            Focusable = false,
            Child = box,
            Placement = PlacementMode.Relative,
        };
    }

    public bool IsOpen => popup.IsOpen;

    /// <summary>
    /// Shows the box beside a rectangle of <paramref name="target"/>: below
    /// it, or above when asked or when there is no room below.
    /// </summary>
    public void Show(FrameworkElement target, Rect anchor, bool above, double maxWidth, double shiftLeft = 0)
    {
        var theme = T.C;
        box.Background = theme[K.SidebarBg].Mixed(theme[K.Fg], 0.05).Brush();
        box.BorderBrush = theme.B(K.Border);
        box.MaxWidth = maxWidth + 20;
        box.Measure(new Size(maxWidth + 20, 480));
        var height = box.DesiredSize.Height;
        // The margin around the box is room for its shadow.
        var below = anchor.Bottom + 4 - 10;
        var over = anchor.Top - 4 - height + 10;
        var roomBelow = target.ActualHeight - anchor.Bottom;
        var y = above ? over : below;
        if (!above && roomBelow < height - 16 && anchor.Top > height - 16) y = over;
        popup.PlacementTarget = target;
        popup.HorizontalOffset = Math.Max(-10, anchor.Left - shiftLeft - 10);
        popup.VerticalOffset = y;
        if (!popup.IsOpen) popup.IsOpen = true;
    }

    public void Close() => popup.IsOpen = false;
}

// ----- Code assistance for one editor -----

/// <summary>A stretch of text with a problem under it.</summary>
internal readonly record struct ProblemMark(int Start, int End, Color Color, int Severity);

/// <summary>
/// Everything code intelligence does inside one editor: completion as you
/// type, hovers, signature help, the marks under problems, and the commands
/// that go to definitions, rename, format and fix.
/// </summary>
internal sealed class CodeAssist
{
    private readonly EditorPane editor;
    private Intelligence Intelligence => editor.Workspace.Intelligence;
    private TextEditor Text => editor.Editor;

    private sealed record Entry(JsonObject Item, ICodeProvider Provider, string Label, string Filter, string Sort, string Detail, int Kind);

    private const double RowHeight = 21;
    private const int MaxRows = 10;

    private TextPopup? completion;
    private RowList? completionList;
    private TextBlock? completionDetail;
    private List<Entry> entries = [];
    private List<Entry> shown = [];
    private int wordStart;
    private bool incomplete;
    private int generation;
    private string? typed;

    /// <summary>True while the assist itself is editing, so its edits trigger nothing.</summary>
    public bool IsApplying;

    private TextPopup? info;
    private TextBlock? infoText;
    private (int Start, int End) hoverRange = (-1, -1);
    private int hoverGeneration;

    public List<Diagnostic> Diagnostics { get; private set; } = [];
    /// <summary>The worst severity on each line that has a problem, for the gutter. Lines count from zero.</summary>
    public Dictionary<int, int> LineSeverity { get; private set; } = [];
    /// <summary>Where the marks under problems go, hints first and errors last.</summary>
    public List<ProblemMark> Marks { get; private set; } = [];

    public CodeAssist(EditorPane editor)
    {
        this.editor = editor;
        Intelligence.DiagnosticsChanged += OnDiagnosticsChanged;
        if (Application.Current is { } app) app.Deactivated += OnDeactivated;
    }

    public void Dispose()
    {
        DismissAll();
        Intelligence.DiagnosticsChanged -= OnDiagnosticsChanged;
        if (Application.Current is { } app) app.Deactivated -= OnDeactivated;
    }

    private void OnDeactivated(object? sender, EventArgs e) => DismissAll();

    private int Cursor => Text.CaretOffset;

    private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

    private TextView View => Text.TextArea.TextView;

    /// <summary>The rectangle of a place in the text, in the text view's own coordinates.</summary>
    private Rect? RectOf(int offset)
    {
        var document = Text.Document;
        if (document is null || !View.IsLoaded) return null;
        var at = Math.Clamp(offset, 0, document.TextLength);
        View.EnsureVisualLines();
        var position = new TextViewPosition(document.GetLocation(at));
        var top = View.GetVisualPosition(position, VisualYPosition.LineTop) - View.ScrollOffset;
        var bottom = View.GetVisualPosition(position, VisualYPosition.LineBottom) - View.ScrollOffset;
        return new Rect(top.X, top.Y, 1, Math.Max(1, bottom.Y - top.Y));
    }

    // ----- Typing -----

    /// <summary>Called before the text changes, with what is about to go in.</summary>
    public void WillChange(string inserted, int removed)
    {
        if (IsApplying) return;
        typed = inserted;
    }

    /// <summary>Called after the text changed.</summary>
    public void DidChange()
    {
        if (IsApplying) return;
        HideInfo("hover");
        var text = typed;
        typed = null;
        if (text is not { Length: 1 })
        {
            // A deletion, a paste, or several characters at once.
            if (completion is not null) Ui.Post(Refilter);
            return;
        }
        var ch = text[0];
        // The insertion point moves after the text does; what follows needs it in its new place.
        Ui.Post(() =>
        {
            if (IsWord(ch))
            {
                if (completion is not null) Refilter(); else RequestCompletion(null);
            }
            else if (Intelligence.CompletionTriggers(editor).Contains(text))
            {
                RequestCompletion(text);
            }
            else
            {
                DismissCompletion();
            }
            if (text is "(" or "," || Intelligence.SignatureTriggers(editor).Contains(text)) RequestSignature(text);
            else if (text == ")") HideInfo("signature");
        });
    }

    public void SelectionChanged()
    {
        if (IsApplying || completion is null) return;
        var c = Cursor;
        var document = Text.Document;
        if (c < wordStart || c > document.TextLength || document.GetText(wordStart, c - wordStart).Any(ch => !IsWord(ch)))
        {
            DismissCompletion();
        }
    }

    public void Scrolled()
    {
        DismissCompletion();
        HideInfo(null);
    }

    public void FocusLost()
    {
        // A click on the completion list takes the keyboard for a moment; that is not leaving.
        Ui.Post(() =>
        {
            if (!Text.TextArea.IsKeyboardFocusWithin) DismissAll();
        });
    }

    /// <summary>Keys the completion list takes while it is open. True means handled.</summary>
    public bool HandleKey(KeyEventArgs e)
    {
        var plain = (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Windows)) == 0;
        if (!plain) return false;
        if (completion is not null)
        {
            switch (e.Key)
            {
                case Key.Down: Move(1); return true;
                case Key.Up: Move(-1); return true;
                case Key.PageDown: Move(MaxRows); return true;
                case Key.PageUp: Move(-MaxRows); return true;
                case Key.Enter or Key.Tab:
                    Accept();
                    return true;
                case Key.Escape:
                    DismissCompletion();
                    return true;
            }
        }
        else if (e.Key == Key.Escape && info is not null)
        {
            HideInfo(null);
            return true;
        }
        return false;
    }

    public void DismissAll()
    {
        DismissCompletion();
        HideInfo(null);
    }

    // ----- Completion -----

    /// <summary>Asks for completions at the insertion point.</summary>
    public void RequestCompletion(string? trigger)
    {
        if (!Intelligence.HasProvider(Feature.Completion, editor)) return;
        generation++;
        var stamp = generation;
        var at = Cursor;
        var document = Text.Document;
        var start = at;
        while (start > 0 && IsWord(document.GetCharAt(start - 1))) start--;
        wordStart = start;
        var context = trigger is null
            ? new JsonObject { ["triggerKind"] = 1 }
            : new JsonObject { ["triggerKind"] = 2, ["triggerCharacter"] = trigger };
        Intelligence.Ask(Feature.Completion, editor, at, new JsonObject { ["context"] = context }, answers =>
        {
            if (stamp != generation) return;
            var all = new List<Entry>();
            var partial = false;
            foreach (var (provider, answer) in answers)
            {
                IEnumerable<JsonObject> items = [];
                if (answer is JsonArray list)
                {
                    items = list.Objects();
                }
                else if (answer is JsonObject o)
                {
                    items = o.Arr("items").Objects();
                    partial = partial || (o.Flag("isIncomplete") ?? false);
                }
                foreach (var item in items.Take(3000))
                {
                    var label = item.Str("label") ?? "";
                    if (label.Length == 0) continue;
                    var labelDetail = item.Obj("labelDetails") is { } details
                        ? (details.Str("detail") ?? "") + (details.Str("description") is { } description ? "  " + description : "")
                        : "";
                    all.Add(new Entry((JsonObject)item.DeepClone(), provider, label, item.Str("filterText") ?? label, item.Str("sortText") ?? label,
                        item.Str("detail") ?? labelDetail, item.Int("kind") ?? 1));
                }
            }
            entries = all;
            incomplete = partial;
            Refilter();
        }, timeout: 3);
    }

    /// <summary>
    /// 0 for a prefix match, 1 for a match after a word break, 2 for the
    /// letters in order; null when the candidate does not match.
    /// </summary>
    private static int? Rank(string prefix, string candidate)
    {
        if (prefix.Length == 0) return 0;
        var c = candidate.ToLowerInvariant();
        if (c.StartsWith(prefix, StringComparison.Ordinal)) return 0;
        if (c.Contains(prefix, StringComparison.Ordinal)) return 1;
        var rest = c.AsSpan();
        foreach (var ch in prefix)
        {
            var i = rest.IndexOf(ch);
            if (i < 0) return null;
            rest = rest[(i + 1)..];
        }
        return 2;
    }

    private void Refilter()
    {
        var c = Cursor;
        var document = Text.Document;
        if (c < wordStart || c > document.TextLength)
        {
            DismissCompletion();
            return;
        }
        var prefix = document.GetText(wordStart, c - wordStart);
        if (prefix.Any(ch => !IsWord(ch)))
        {
            DismissCompletion();
            return;
        }
        var lower = prefix.ToLowerInvariant();
        shown =
        [
            .. entries
                .Select(entry => (Rank: Rank(lower, entry.Filter.Trim('.', ':', '>', ' ')), Entry: entry))
                .Where(pair => pair.Rank is not null)
                .OrderBy(pair => pair.Rank)
                .ThenBy(pair => pair.Entry.Sort, StringComparer.Ordinal)
                .ThenBy(pair => pair.Entry.Label, StringComparer.Ordinal)
                .Take(300)
                .Select(pair => pair.Entry),
        ];
        if (shown.Count == 0)
        {
            var again = incomplete && entries.Count > 0;
            DismissCompletion();
            // A list that was cut short may have more for what is typed now.
            if (again) RequestCompletion(null);
            return;
        }
        ShowCompletion();
    }

    /// <summary>A letter and a colour for each kind of completion.</summary>
    private static (string Letter, K Color) Badge(int kind) => kind switch
    {
        2 or 3 or 4 => ("ƒ", K.Accent),
        5 or 10 => ("•", K.Modified),
        6 => ("v", K.Untracked),
        7 or 8 or 22 or 25 => ("T", K.Warning),
        9 => ("M", K.Muted),
        13 or 20 => ("E", K.Warning),
        14 => ("K", K.Error),
        15 => ("≡", K.Muted),
        17 or 19 => ("/", K.Muted),
        21 => ("C", K.Untracked),
        _ => ("·", K.Muted),
    };

    private void ShowCompletion()
    {
        if (RectOf(wordStart) is not { } anchor) return;
        if (completion is null)
        {
            completionList = new RowList { RowHeight = RowHeight, TextSize = 12, TextColor = K.Fg, TakesFocus = false, Focusable = false };
            completionList.Clicked = row =>
            {
                completionList.Select(completionList.Rows.ToList().IndexOf(row), reveal: false, tell: false);
                Accept();
            };
            completionDetail = new TextBlock
            {
                FontFamily = Ui.Font, FontSize = 11, TextWrapping = TextWrapping.Wrap, MaxHeight = 30, Margin = new Thickness(10, 2, 10, 4),
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            var stack = new DockPanel { Margin = new Thickness(0, 3, 0, 3) };
            DockPanel.SetDock(completionDetail, Dock.Bottom);
            stack.Children.Add(completionDetail);
            stack.Children.Add(completionList);
            completion = new TextPopup(stack);
        }
        var theme = T.C;
        var rows = new List<Row>(shown.Count);
        foreach (var entry in shown)
        {
            var (letter, color) = Badge(entry.Kind);
            var row = new Row { Indent = 4 };
            row.Text.Add(new Span(letter + "  ", theme.B(color), Bold: true, Size: 11));
            row.Text.Add(new Span(entry.Label, theme.B(K.Fg)));
            if (entry.Detail.Length > 0) row.Trailing = entry.Detail.Length > 40 ? entry.Detail[..40] : entry.Detail;
            rows.Add(row);
        }
        completionList!.SetRows(rows, keepSelection: false);
        completionList.Select(0, reveal: true, tell: false);
        Place(anchor, 0);
    }

    private void Place(Rect anchor, int row)
    {
        if (completion is null || completionList is null || completionDetail is null) return;
        var detail = DetailText(row);
        completionDetail.Text = detail;
        completionDetail.Foreground = T.B(K.Muted);
        completionDetail.Visibility = detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var width = Math.Min(460, Math.Max(220, View.ActualWidth - 16));
        completionList.Width = width;
        completionList.Height = Math.Min(shown.Count, MaxRows) * RowHeight;
        completion.Show(View, anchor, above: false, maxWidth: width, shiftLeft: 26);
    }

    private string DetailText(int row)
    {
        if (row < 0 || row >= shown.Count) return "";
        var entry = shown[row];
        var documentation = Lsp.Markup(entry.Item["documentation"]).Split('\n')[0];
        return string.Join(" — ", new[] { entry.Detail, documentation }.Where(part => part.Length > 0));
    }

    private void Move(int delta)
    {
        if (shown.Count == 0 || completionList is null) return;
        var next = Math.Min(Math.Max(completionList.SelectedIndex + delta, 0), shown.Count - 1);
        completionList.Select(next, reveal: true, tell: false);
        if (RectOf(wordStart) is { } anchor) Place(anchor, next);
    }

    public void DismissCompletion()
    {
        generation++;
        completion?.Close();
        completion = null;
        completionList = null;
        completionDetail = null;
        entries = [];
        shown = [];
    }

    public bool IsCompleting => completion is not null;

    /// <summary>Inserts the selected completion.</summary>
    public void Accept()
    {
        var row = completionList?.SelectedIndex ?? -1;
        if (completion is null || row < 0 || row >= shown.Count)
        {
            DismissCompletion();
            return;
        }
        var entry = shown[row];
        var start = wordStart;
        DismissCompletion();
        // Imports and the like may only arrive when the item is resolved; do
        // not keep the user waiting long for them.
        var done = false;
        void Finish(JsonObject item)
        {
            if (done) return;
            done = true;
            Insert(item, entry.Provider, start);
        }
        if (entry.Item["additionalTextEdits"] is not null)
        {
            Finish(entry.Item);
        }
        else
        {
            entry.Provider.ResolveCompletion(entry.Item, Finish);
            Ui.After(0.5, () => Finish(entry.Item));
        }
    }

    private void Insert(JsonObject item, ICodeProvider provider, int start)
    {
        var at = Cursor;
        if (at < start) return;
        var from = start;
        var text = item.Str("insertText") ?? item.Str("label") ?? "";
        if (item.Obj("textEdit") is { } edit && edit.Str("newText") is { } newText)
        {
            text = newText;
            if (Lsp.Range(edit.Get("range") ?? edit.Get("insert") ?? edit.Get("replace")) is { } r)
            {
                var offset = editor.Offset(r.Start.Line, r.Start.Character);
                if (offset <= at) from = offset;
            }
        }
        (int Start, int Length)? selection = null;
        if (item.Int("insertTextFormat") == 2) (text, selection) = Snippet.Expand(text);
        // A snippet is written with plain line ends; the file may have Windows' own.
        IsApplying = true;
        try { editor.InsertCompletion(from, at - from, text, selection, [.. item.Arr("additionalTextEdits").Objects()]); }
        finally { IsApplying = false; }
        if (item.Obj("command") is { } command) provider.Execute(command);
    }

    // ----- Hover and signature help -----

    private void ShowInfo(Action<InlineCollection> fill, int offset, bool above, string purpose)
    {
        if (RectOf(offset) is not { } anchor) return;
        if (info is null)
        {
            infoText = new TextBlock { FontFamily = Ui.Font, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(10, 7, 10, 7), MaxHeight = 420 };
            info = new TextPopup(infoText);
        }
        infoText!.Inlines.Clear();
        fill(infoText.Inlines);
        if (infoText.Inlines.Count == 0)
        {
            HideInfo(null);
            return;
        }
        info.Purpose = purpose;
        var width = Math.Min(560, Math.Max(200, View.ActualWidth - 24));
        infoText.MaxWidth = width - 20;
        info.Show(View, anchor, above, width);
    }

    private void HideInfo(string? purpose)
    {
        if (info is null || (purpose is not null && info.Purpose != purpose)) return;
        info.Close();
        info = null;
        infoText = null;
        if (purpose != "signature") hoverRange = (-1, -1);
    }

    /// <summary>The mouse has rested on a place in the text.</summary>
    public void MouseHover(int offset)
    {
        if (completion is not null) return;
        if (info?.Purpose == "hover" && offset >= hoverRange.Start && offset < hoverRange.End) return;
        ShowHover(offset);
    }

    public void MouseLeft() => HideInfo("hover");

    /// <summary>
    /// Shows what is known about the symbol at a place: any problems
    /// reported there, then what the language server says.
    /// </summary>
    public void ShowHover(int index)
    {
        hoverGeneration++;
        var stamp = hoverGeneration;
        var document = Text.Document;
        if (index >= document.TextLength) return;
        var start = index;
        var end = index;
        while (start > 0 && IsWord(document.GetCharAt(start - 1))) start--;
        while (end < document.TextLength && IsWord(document.GetCharAt(end))) end++;
        var word = (Start: start, End: Math.Max(start + 1, end));

        var position = editor.PositionAt(index);
        var here = (position.Line, position.Character);
        var problems = Diagnostics.Where(d => (d.Line, d.Character).CompareTo(here) <= 0 && here.CompareTo((d.EndLine, d.EndCharacter)) <= 0).ToList();
        void Present(List<string> sections)
        {
            if (stamp != hoverGeneration) return;
            var theme = T.C;
            ShowInfo(inlines =>
            {
                foreach (var d in problems)
                {
                    if (inlines.Count > 0) inlines.Add(new LineBreak());
                    inlines.Add(new Run("● ") { FontSize = 10, Foreground = d.Color.Brush() });
                    var tail = string.Join(' ', new[] { d.Source, d.Code }.Where(part => part.Length > 0));
                    inlines.Add(new Run(d.Message + (tail.Length == 0 ? "" : $"  ({tail})")) { Foreground = theme.B(K.Fg) });
                }
                foreach (var section in sections.Where(section => section.Trim().Length > 0))
                {
                    if (inlines.Count > 0)
                    {
                        inlines.Add(new LineBreak());
                        inlines.Add(new Run(" ") { FontSize = 5 });
                    }
                    Markdown.Render(inlines, section.Trim('\n', '\r', ' '), 12, theme.B(K.Fg));
                }
            }, start, above: false, "hover");
            if (info is not null) hoverRange = word;
        }
        if (!Intelligence.HasProvider(Feature.Hover, editor))
        {
            Present([]);
            return;
        }
        Intelligence.Ask(Feature.Hover, editor, index, null, answers =>
            Present([.. answers.Select(answer => Lsp.Markup(answer.Answer.Get("contents")))]), timeout: 2.5);
    }

    private void RequestSignature(string? trigger)
    {
        if (!Intelligence.HasProvider(Feature.SignatureHelp, editor)) return;
        var at = Cursor;
        var context = new JsonObject { ["triggerKind"] = trigger is null ? 1 : 2, ["isRetrigger"] = info?.Purpose == "signature" };
        if (trigger is not null) context["triggerCharacter"] = trigger;
        Intelligence.Ask(Feature.SignatureHelp, editor, at, new JsonObject { ["context"] = context }, answers =>
        {
            var help = answers.Count > 0 ? answers[0].Answer as JsonObject : null;
            var signatures = help.Arr("signatures").Objects().ToList();
            if (help is null || signatures.Count == 0)
            {
                HideInfo("signature");
                return;
            }
            var active = Math.Min(Math.Max(help.Int("activeSignature") ?? 0, 0), signatures.Count - 1);
            var signature = signatures[active];
            var label = signature.Str("label") ?? "";
            var parameters = signature.Arr("parameters").Objects().ToList();
            var index = signature.Int("activeParameter") ?? help.Int("activeParameter") ?? 0;
            (int Start, int Length)? bold = null;
            if (index >= 0 && index < parameters.Count)
            {
                if (parameters[index]["label"] is JsonArray pair && pair.Count == 2 && pair[0].AsInt() is { } a && pair[1].AsInt() is { } b)
                {
                    bold = (a, b - a);
                }
                else if (parameters[index].Str("label") is { } name)
                {
                    var found = label.IndexOf(name, StringComparison.Ordinal);
                    if (found >= 0) bold = (found, name.Length);
                }
            }
            if (bold is { } range && (range.Start < 0 || range.Length < 0 || range.Start + range.Length > label.Length)) bold = null;
            var documentation = Lsp.Markup(signature["documentation"]);
            var theme = T.C;
            var mono = new FontFamily(ThemeManager.DefaultCodeFont);
            ShowInfo(inlines =>
            {
                Run Part(string text, bool strong) => new(text)
                {
                    FontFamily = mono,
                    Foreground = strong ? theme.B(K.Accent) : theme.B(K.Fg),
                    FontWeight = strong ? FontWeights.Bold : FontWeights.Normal,
                };
                if (bold is { } b)
                {
                    inlines.Add(Part(label[..b.Start], false));
                    inlines.Add(Part(label.Substring(b.Start, b.Length), true));
                    inlines.Add(Part(label[(b.Start + b.Length)..], false));
                }
                else
                {
                    inlines.Add(Part(label, false));
                }
                if (documentation.Length > 0)
                {
                    inlines.Add(new LineBreak());
                    inlines.Add(new Run(" ") { FontSize = 5 });
                    Markdown.Render(inlines, documentation.Length > 600 ? documentation[..600] : documentation, 11.5, theme.B(K.Muted));
                }
                if (signatures.Count > 1)
                {
                    inlines.Add(new Run($"   {active + 1} of {signatures.Count}") { FontSize = 10.5, Foreground = theme.B(K.Muted) });
                }
            }, at, above: true, "signature");
        }, timeout: 2);
    }

    // ----- Problems -----

    private void OnDiagnosticsChanged(string? uri)
    {
        if (uri is not null && uri != editor.Uri) return;
        ApplyDiagnostics();
    }

    /// <summary>Works out the marks under problems and the gutter's dots.</summary>
    public void ApplyDiagnostics()
    {
        Diagnostics = Intelligence.DiagnosticsFor(editor.Uri);
        var worst = new Dictionary<int, int>();
        foreach (var d in Diagnostics)
        {
            for (var line = d.Line; line <= Math.Max(d.Line, Math.Min(d.EndLine, d.Line + 200)); line++)
            {
                worst[line] = Math.Min(worst.GetValueOrDefault(line, 9), d.Severity);
            }
        }
        LineSeverity = worst;
        var document = Text.Document;
        var length = document.TextLength;
        var marks = new List<ProblemMark>();
        // Hints first and errors last, so the worst colour ends up on top.
        foreach (var d in Diagnostics.OrderByDescending(d => d.Severity))
        {
            var from = editor.Offset(d.Line, d.Character);
            var to = editor.Offset(d.EndLine, d.EndCharacter);
            if (to <= from)
            {
                // A problem at a point: mark the word there, or one character.
                to = from;
                while (to < length && IsWord(document.GetCharAt(to))) to++;
                if (to == from) to = Math.Min(length, from + 1);
            }
            if (to > from && to <= length) marks.Add(new ProblemMark(from, to, d.Color, d.Severity));
        }
        Marks = marks;
        editor.GutterNeedsDisplay();
    }

    // ----- Commands -----

    private string WordAt(int index)
    {
        var document = Text.Document;
        var start = Math.Min(index, document.TextLength);
        var end = start;
        while (start > 0 && IsWord(document.GetCharAt(start - 1))) start--;
        while (end < document.TextLength && IsWord(document.GetCharAt(end))) end++;
        return document.GetText(start, end - start);
    }

    private void Unavailable(string what)
    {
        Ui.Beep();
        Intelligence.Note($"{what} is not available for this file: no language server or extension offers it.");
    }

    /// <summary>Goes to where the symbol at a place is defined (or declared, or implemented).</summary>
    public void GoTo(Feature feature, int? index = null)
    {
        if (!Intelligence.HasProvider(feature, editor))
        {
            Unavailable($"Go to {feature.RawValue()}");
            return;
        }
        Intelligence.Ask(feature, editor, index ?? Cursor, null, answers =>
            Present([.. answers.SelectMany(answer => Lsp.Locations(answer.Answer))], "Go to"));
    }

    public void FindReferences()
    {
        if (!Intelligence.HasProvider(Feature.References, editor))
        {
            Unavailable("Find References");
            return;
        }
        var name = WordAt(Cursor);
        var extra = new JsonObject { ["context"] = new JsonObject { ["includeDeclaration"] = true } };
        Intelligence.Ask(Feature.References, editor, Cursor, extra, answers =>
            Present([.. answers.SelectMany(answer => Lsp.Locations(answer.Answer))], $"References to {name}", alwaysList: true));
    }

    private void Present(List<(string Uri, JsonObject Range)> locations, string title, bool alwaysList = false)
    {
        var seen = new HashSet<string>();
        var unique = locations.Where(location => seen.Add($"{location.Uri}#{location.Range.ToJsonString()}")).ToList();
        if (unique.Count == 0)
        {
            Ui.Beep();
            Intelligence.Note("Nothing found.");
            return;
        }
        if (unique.Count == 1 && !alwaysList)
        {
            Intelligence.Open(unique[0].Uri, unique[0].Range);
            return;
        }
        var workspace = editor.Workspace;
        var lines = new Dictionary<string, string[]>(Paths.Comparer);
        var items = new List<PaletteItem>();
        foreach (var location in unique)
        {
            var path = Lsp.Path(location.Uri) ?? location.Uri;
            var line = Lsp.Range(location.Range)?.Start.Line ?? 0;
            if (!lines.TryGetValue(path, out var text))
            {
                try { text = File.ReadAllLines(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { text = []; }
                lines[path] = text;
            }
            var preview = line >= 0 && line < text.Length ? text[line].Trim() : "";
            if (preview.Length > 90) preview = preview[..90];
            var held = location;
            items.Add(new PaletteItem($"{Paths.Relative(path, workspace.Path)}:{line + 1}", preview, Icons.ChevronRight,
                () => workspace.Intelligence.Open(held.Uri, held.Range)));
        }
        workspace.Window?.Pick($"{title} — {unique.Count} places", items);
    }

    /// <summary>
    /// Renames the symbol at the insertion point everywhere it is used,
    /// asking for the new name unless one is given.
    /// </summary>
    public void Rename(string? to = null)
    {
        if (!Intelligence.HasProvider(Feature.Rename, editor))
        {
            Unavailable("Rename");
            return;
        }
        var old = WordAt(Cursor);
        if (old.Length == 0) return;
        var name = to ?? Dialog.Prompt($"Rename “{old}”", "Every use the language server knows of is renamed.", value: old, button: "Rename");
        if (name is null || name == old) return;
        Intelligence.Ask(Feature.Rename, editor, Cursor, new JsonObject { ["newName"] = name }, answers =>
        {
            if (answers.Count == 0 || answers[0].Answer is not JsonObject edit)
            {
                Intelligence.Note("The rename could not be done.");
                return;
            }
            var ok = Intelligence.Apply(edit);
            Intelligence.Note(ok ? $"Renamed {old} to {name}." : "Some files could not be changed by the rename.");
        }, timeout: 10);
    }

    /// <summary>Reformats the document. <paramref name="then"/> runs afterwards, changed or not.</summary>
    public void Format(Action? then = null)
    {
        if (!Intelligence.HasProvider(Feature.Formatting, editor))
        {
            if (then is null) Unavailable("Format Document");
            then?.Invoke();
            return;
        }
        var settings = AppState.Shared.Settings;
        var options = new JsonObject { ["tabSize"] = settings.TabWidth, ["insertSpaces"] = settings.InsertSpaces };
        Intelligence.Ask(Feature.Formatting, editor, null, new JsonObject { ["options"] = options }, answers =>
        {
            var edits = answers.Select(answer => (answer.Answer as JsonArray).Objects().ToList()).FirstOrDefault(list => list.Count > 0);
            if (edits is not null) editor.Apply(edits);
            then?.Invoke();
        }, timeout: 6);
    }

    /// <summary>Offers the fixes and refactorings available at the insertion point.</summary>
    public void ShowCodeActions()
    {
        if (!Intelligence.HasProvider(Feature.CodeAction, editor))
        {
            Unavailable("Quick Fix");
            return;
        }
        var at = editor.Selection.Start;
        CodeActions(actions =>
        {
            if (actions.Count == 0)
            {
                Intelligence.Note("No fixes or refactorings here.");
                return;
            }
            var menu = new ContextMenu();
            foreach (var (title, run) in actions) menu.Items.Add(Make.Item(title, run));
            if (RectOf(at) is not { } anchor) return;
            menu.PlacementTarget = View;
            menu.Placement = PlacementMode.Relative;
            menu.HorizontalOffset = anchor.Left;
            menu.VerticalOffset = anchor.Bottom + 4;
            menu.IsOpen = true;
        });
    }

    /// <summary>The fixes and refactorings for the selection: each one's title and how to run it.</summary>
    public void CodeActions(Action<List<(string Title, Action Run)>> completion)
    {
        var (selectionStart, selectionLength) = editor.Selection;
        var start = editor.PositionAt(selectionStart);
        var end = editor.PositionAt(selectionStart + selectionLength);
        var relevant = Diagnostics.Where(d => d.Line <= end.Line && d.EndLine >= start.Line);
        var parameters = new JsonObject
        {
            ["range"] = Lsp.Range(start.Line, start.Character, end.Line, end.Character),
            ["context"] = new JsonObject
            {
                ["diagnostics"] = JsonX.List(relevant.Select(d => (JsonNode?)d.Raw.DeepClone())),
                ["triggerKind"] = 1,
            },
        };
        Intelligence.Ask(Feature.CodeAction, editor, null, parameters, answers =>
        {
            var found = new List<(string, Action)>();
            foreach (var (provider, answer) in answers)
            {
                foreach (var action in (answer as JsonArray).Objects())
                {
                    if (action.Str("title") is not { } title || action["disabled"] is not null) continue;
                    var held = (JsonObject)action.DeepClone();
                    found.Add((title, () => Run(held, provider)));
                }
            }
            completion(found);
        });
    }

    private void Run(JsonObject action, ICodeProvider provider)
    {
        // A bare command has its name as a string; an action carries an edit, a command, or both.
        if (action["command"] is JsonValue)
        {
            provider.Execute(action);
            return;
        }
        void Apply(JsonObject resolved)
        {
            if (resolved.Obj("edit") is { } edit) Intelligence.Apply(edit);
            if (resolved.Obj("command") is { } command) provider.Execute(command);
        }
        if (action["edit"] is null && action["command"] is null) provider.ResolveCodeAction(action, Apply);
        else Apply(action);
    }

    /// <summary>Lists the symbols of this file to jump to.</summary>
    public void ShowSymbols()
    {
        if (!Intelligence.HasProvider(Feature.DocumentSymbol, editor))
        {
            Unavailable("Go to Symbol");
            return;
        }
        var workspace = editor.Workspace;
        var uri = editor.Uri;
        Intelligence.Ask(Feature.DocumentSymbol, editor, null, null, answers =>
        {
            var items = new List<PaletteItem>();
            void Add(JsonObject symbol, string parent)
            {
                var name = symbol.Str("name") ?? "";
                var range = symbol.Obj("selectionRange") ?? symbol.Obj("range") ?? symbol.Obj("location").Obj("range");
                if (range is not null)
                {
                    var line = (Lsp.Range(range)?.Start.Line ?? 0) + 1;
                    var holder = parent.Length == 0 ? symbol.Str("containerName") ?? "" : parent;
                    var held = (JsonObject)range.DeepClone();
                    items.Add(new PaletteItem(name, holder, SymbolKinds.Symbol(symbol.Int("kind") ?? 0),
                        () => workspace.Intelligence.Open(uri, held), hint: line.ToString()));
                }
                foreach (var child in symbol.Arr("children").Objects()) Add(child, parent.Length == 0 ? name : $"{parent} › {name}");
            }
            foreach (var answer in answers)
            {
                foreach (var symbol in (answer.Answer as JsonArray).Objects()) Add(symbol, "");
            }
            if (items.Count == 0)
            {
                workspace.Intelligence.Note("No symbols found in this file.");
                return;
            }
            workspace.Window?.Pick($"Go to a symbol in {workspace.ActiveEditor?.Title ?? "this file"}", items);
        });
    }
}

internal static class SymbolKinds
{
    /// <summary>An icon for a language-server symbol kind.</summary>
    public static string Symbol(int kind) => kind switch
    {
        1 or 2 or 3 or 4 => Icons.Archive,
        5 or 10 or 11 or 23 => Icons.Puzzle,
        6 or 9 or 12 => Icons.Code,
        7 or 8 or 13 or 14 or 22 => Icons.Text,
        _ => Icons.Symbol,
    };
}
