using System.Text;
using System.Windows.Media.Imaging;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Indentation;
using ICSharpCode.AvalonEdit.Rendering;
using ICSharpCode.AvalonEdit.Search;

namespace Utopia;

// ----- Colours -----

/// <summary>
/// The syntax colours of a document, as the core gave them: groups of start,
/// length (both in UTF-16 units), 0xRRGGBB and flags (1 bold, 2 italic,
/// 4 underline). Between a keystroke and the next answer from the core the
/// groups are moved along with the text, so colours stay on their words.
/// </summary>
internal sealed class SpanColorizer : DocumentColorizingTransformer
{
    private uint[] spans = [];
    private int count;

    public void Set(uint[] next)
    {
        spans = next;
        count = next.Length / 4;
    }

    public void Clear() => Set([]);

    public bool IsEmpty => count == 0;

    /// <summary>The text changed: what lies after the change moves by the difference.</summary>
    public void Shift(int offset, int removed, int inserted)
    {
        if (count == 0) return;
        var delta = inserted - removed;
        var end = offset + removed;
        // The first group that ends after the change.
        var low = 0;
        var high = count;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (spans[mid * 4] + spans[mid * 4 + 1] <= offset) low = mid + 1; else high = mid;
        }
        for (var i = low; i < count; i++)
        {
            var start = (int)spans[i * 4];
            var length = (int)spans[i * 4 + 1];
            if (start >= end)
            {
                spans[i * 4] = (uint)Math.Max(0, start + delta);
            }
            else
            {
                // The change is inside this group, or cuts into it.
                var newStart = Math.Min(start, offset);
                var newEnd = Math.Max(newStart, start + length + delta);
                spans[i * 4] = (uint)newStart;
                spans[i * 4 + 1] = (uint)(newEnd - newStart);
            }
        }
    }

    protected override void ColorizeLine(DocumentLine line)
    {
        if (count == 0 || line.Length == 0) return;
        var from = line.Offset;
        var to = line.EndOffset;
        // The first group that ends after the start of the line.
        var low = 0;
        var high = count;
        while (low < high)
        {
            var mid = (low + high) / 2;
            if (spans[mid * 4] + spans[mid * 4 + 1] <= from) low = mid + 1; else high = mid;
        }
        for (var i = low; i < count; i++)
        {
            var start = (int)spans[i * 4];
            if (start >= to) break;
            var end = Math.Min(to, start + (int)spans[i * 4 + 1]);
            start = Math.Max(from, start);
            if (end <= start) continue;
            var brush = ColorExtensions.Rgb(spans[i * 4 + 2]).Brush();
            var flags = spans[i * 4 + 3];
            ChangeLinePart(start, end, element =>
            {
                element.TextRunProperties.SetForegroundBrush(brush);
                if ((flags & 3) != 0)
                {
                    var face = element.TextRunProperties.Typeface;
                    element.TextRunProperties.SetTypeface(new Typeface(face.FontFamily,
                        (flags & 2) != 0 ? FontStyles.Italic : face.Style,
                        (flags & 1) != 0 ? FontWeights.Bold : face.Weight, face.Stretch));
                }
                if ((flags & 4) != 0) element.TextRunProperties.SetTextDecorations(TextDecorations.Underline);
            });
        }
    }
}

/// <summary>Colours the lines of a unified diff: additions, removals, hunk and file headers.</summary>
internal sealed class DiffColorizer : DocumentColorizingTransformer
{
    protected override void ColorizeLine(DocumentLine line)
    {
        if (line.Length == 0) return;
        var text = CurrentContext.Document.GetText(line.Offset, Math.Min(line.Length, 12));
        var theme = T.C;
        if (text.StartsWith("+++", StringComparison.Ordinal) || text.StartsWith("---", StringComparison.Ordinal)
            || text.StartsWith("diff --git", StringComparison.Ordinal) || text.StartsWith("index ", StringComparison.Ordinal)
            || text.StartsWith("new file", StringComparison.Ordinal) || text.StartsWith("deleted file", StringComparison.Ordinal)
            || text.StartsWith("similarity", StringComparison.Ordinal) || text.StartsWith("rename ", StringComparison.Ordinal))
        {
            ChangeLinePart(line.Offset, line.EndOffset, element =>
            {
                element.TextRunProperties.SetForegroundBrush(theme.B(K.Muted));
                var face = element.TextRunProperties.Typeface;
                element.TextRunProperties.SetTypeface(new Typeface(face.FontFamily, face.Style, FontWeights.Bold, face.Stretch));
            });
        }
        else if (text.StartsWith("@@", StringComparison.Ordinal))
        {
            ChangeLinePart(line.Offset, line.EndOffset, element => element.TextRunProperties.SetForegroundBrush(theme.B(K.Accent)));
        }
    }
}

/// <summary>Fills the whole width of the added and removed lines of a diff.</summary>
internal sealed class DiffBands : IBackgroundRenderer
{
    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext dc)
    {
        if (textView.Document is not { } document) return;
        var theme = T.C;
        foreach (var visual in textView.VisualLines)
        {
            var line = visual.FirstDocumentLine;
            if (line.Length == 0) continue;
            var first = document.GetCharAt(line.Offset);
            if (first is not ('+' or '-')) continue;
            var head = document.GetText(line.Offset, Math.Min(line.Length, 3));
            if (head is "+++" or "---") continue;
            var y = visual.VisualTop - textView.VerticalOffset;
            dc.DrawRectangle(theme.B(first == '+' ? K.DiffAddBg : K.DiffDelBg), null, new Rect(0, y, textView.ActualWidth, visual.Height));
        }
    }
}

/// <summary>Draws what lies behind the text of an editor: where a debugged program stopped, and the marks under problems.</summary>
internal sealed class EditorMarks(EditorPane pane) : IBackgroundRenderer
{
    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView textView, DrawingContext dc)
    {
        if (textView.Document is not { } document || !textView.VisualLinesValid) return;
        var theme = T.C;
        // Where a program being debugged has stopped.
        if (pane.DebugLine is { } stopped && stopped >= 1 && stopped <= document.LineCount)
        {
            var visual = textView.GetVisualLine(stopped);
            if (visual is not null)
            {
                dc.DrawRectangle(theme[K.Warning].WithAlpha(0.22).Brush(), null,
                    new Rect(0, visual.VisualTop - textView.VerticalOffset, textView.ActualWidth, visual.Height));
            }
        }
        if (textView.VisualLines.Count == 0) return;
        var firstOffset = textView.VisualLines[0].FirstDocumentLine.Offset;
        var lastOffset = textView.VisualLines[^1].LastDocumentLine.EndOffset;
        // Hints first and errors last, so the worst colour ends up on top.
        foreach (var mark in pane.Assist.Marks)
        {
            if (mark.End <= firstOffset || mark.Start >= lastOffset || mark.End > document.TextLength) continue;
            var pen = new Pen(mark.Color.Brush(), mark.Severity <= 2 ? 1.6 : 1.0) { DashStyle = new DashStyle([1.0, 1.6], 0), DashCap = PenLineCap.Round };
            pen.Freeze();
            var segment = new TextSegment { StartOffset = mark.Start, EndOffset = mark.End };
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
            {
                var y = Math.Round(rect.Bottom) - 0.5;
                dc.DrawLine(pen, new Point(rect.Left, y), new Point(Math.Max(rect.Left + 4, rect.Right), y));
            }
        }
    }
}

// ----- Gutter -----

/// <summary>Line numbers, breakpoints and the marks of problems, drawn beside the text.</summary>
internal sealed class GutterMargin : AbstractMargin
{
    private readonly EditorPane pane;

    public GutterMargin(EditorPane pane)
    {
        this.pane = pane;
        Cursor = Cursors.Arrow;
    }

    private Typeface Face => new(pane.Editor.FontFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private double NumberSize => Math.Max(9, pane.Editor.FontSize - 1.5);

    protected override Size MeasureOverride(Size availableSize)
    {
        var digits = Math.Max(3, (pane.Editor.Document?.LineCount ?? 1).ToString().Length);
        var sample = new FormattedText(new string('8', digits), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Face, pane.Editor.FontSize, Brushes.Black, Ui.PixelsPerDip(this));
        return new Size(Math.Ceiling(sample.Width) + 30, 0);
    }

    protected override void OnTextViewChanged(TextView oldTextView, TextView newTextView)
    {
        if (oldTextView is not null) oldTextView.VisualLinesChanged -= Changed;
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null) newTextView.VisualLinesChanged += Changed;
        InvalidateVisual();
    }

    private void Changed(object? sender, EventArgs e) => InvalidateVisual();

    protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

    protected override void OnRender(DrawingContext dc)
    {
        var theme = T.C;
        dc.DrawRectangle(theme.B(K.Bg), null, new Rect(RenderSize));
        var textView = TextView;
        if (textView is null || !textView.VisualLinesValid) return;
        var current = pane.Editor.TextArea.Caret.Line;
        var face = Face;
        var size = NumberSize;
        var dip = Ui.PixelsPerDip(this);
        foreach (var visual in textView.VisualLines)
        {
            var number = visual.FirstDocumentLine.LineNumber;
            var y = visual.VisualTop - textView.VerticalOffset;
            var height = visual.TextLines.Count > 0 ? visual.TextLines[0].Height : visual.Height;
            var text = new FormattedText(number.ToString(), System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                face, size, number == current ? theme.B(K.LineNumberActive) : theme.B(K.LineNumber), dip);
            dc.DrawText(text, new Point(ActualWidth - text.Width - 10, y + (height - text.Height) / 2));
            var mid = y + height / 2;
            if (pane.HasBreakpoint(number))
            {
                dc.DrawEllipse(theme.B(K.Error), null, new Point(8, mid), 5, 5);
            }
            else if (pane.Assist.LineSeverity.TryGetValue(number - 1, out var severity))
            {
                var color = severity == 1 ? theme[K.Error] : severity == 2 ? theme[K.Warning] : theme[K.Accent];
                dc.DrawEllipse(color.Brush(), null, new Point(8, mid), 3, 3);
            }
            if (pane.DebugLine == number)
            {
                // An arrow at the line a debugged program has stopped on.
                var arrow = new StreamGeometry();
                using (var context = arrow.Open())
                {
                    context.BeginFigure(new Point(3, mid - 5), isFilled: true, isClosed: true);
                    context.LineTo(new Point(13, mid), true, false);
                    context.LineTo(new Point(3, mid + 5), true, false);
                }
                arrow.Freeze();
                dc.DrawGeometry(theme.B(K.Warning), null, arrow);
            }
        }
    }

    /// <summary>A click in the gutter sets or clears a breakpoint on that line.</summary>
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var textView = TextView;
        if (textView is null) return;
        var y = e.GetPosition(textView).Y + textView.VerticalOffset;
        var visual = textView.GetVisualLineFromVisualTop(y);
        if (visual is null) return;
        pane.ToggleBreakpoint(visual.FirstDocumentLine.LineNumber);
        e.Handled = true;
    }
}

/// <summary>A new line starts under the one before, and a step further in after an opening bracket or a colon.</summary>
internal sealed class CodeIndentation(EditorPane pane) : IIndentationStrategy
{
    public void IndentLine(TextDocument document, DocumentLine line)
    {
        var previous = line.PreviousLine;
        if (previous is null) return;
        var before = document.GetText(previous.Offset, previous.Length);
        var indent = new string([.. before.TakeWhile(c => c is ' ' or '\t')]);
        var trimmed = before.TrimEnd(' ', '\t');
        if (trimmed.Length > 0 && "{[(:".Contains(trimmed[^1])) indent += pane.IndentUnit;
        var existing = TextUtilities.GetLeadingWhitespace(document, line);
        document.Replace(existing.Offset, existing.Length, indent, OffsetChangeMappingType.RemoveAndInsert);
    }

    public void IndentLines(TextDocument document, int beginLine, int endLine) { }
}

// ----- Editor pane -----

internal sealed class EditorPane : Pane
{
    public string FilePath { get; }
    public TextEditor Editor { get; } = new();

    private readonly Grid container = new();
    private FrameworkElement? placeholder;
    private readonly SpanColorizer colorizer = new();
    private readonly GutterMargin gutter;
    private SearchPanel? searchPanel;

    private bool dirty;
    private Encoding encoding = Utf8;
    private bool hasBom;
    private DateTime? modified;
    private bool loaded;
    private bool settingText;
    private bool disposed;
    /// <summary>Where to go once the file has been read, asked for while it was still being read.</summary>
    private (int Line, int Column, int Select)? wanted;

    /// <summary>
    /// Set while a workspace's panes are put back: a file opened then is read
    /// on another thread and shown when it has been read, so that the window
    /// never waits for a file it is only putting back. A file a person or a
    /// command opens is read at once as ever, because what opened it may go
    /// on to use its text. The window's thread alone sets and reads this.
    /// </summary>
    internal static bool ReadsLater;

    private int version;
    private readonly Debouncer highlightDebounce = new(0.12);

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Above this size a file is shown without syntax colours.</summary>
    private const int MaxHighlightChars = 1_500_000;
    private const long MaxOpenBytes = 30_000_000;

    public string Language { get; private set; } = "Plain Text";

    public EditorPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        FilePath = pane.Id;
        Uri = Lsp.Uri(FilePath);
        LanguageId = Utopia.LanguageId.ForPath(FilePath);
        Assist = new CodeAssist(this);

        Editor.BorderThickness = new Thickness(0);
        Editor.Padding = new Thickness(0);
        Editor.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        Editor.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Editor.Options.EnableHyperlinks = false;
        Editor.Options.EnableEmailHyperlinks = false;
        Editor.Options.HighlightCurrentLine = true;
        Editor.Options.AllowScrollBelowDocument = true;
        Editor.Options.EnableRectangularSelection = true;
        Editor.TextArea.TextView.Margin = new Thickness(6, 0, 0, 0);
        Editor.TextArea.TextView.LineTransformers.Add(colorizer);
        Editor.TextArea.TextView.BackgroundRenderers.Add(new EditorMarks(this));
        Editor.TextArea.IndentationStrategy = new CodeIndentation(this);
        Editor.TextArea.SelectionCornerRadius = 0;
        Editor.TextArea.SelectionBorder = null;
        gutter = new GutterMargin(this);
        Editor.TextArea.LeftMargins.Add(gutter);
        System.Windows.Automation.AutomationProperties.SetAutomationId(Editor, "Editor");
        System.Windows.Automation.AutomationProperties.SetName(Editor, Paths.Name(FilePath));

        Editor.Document.Changing += (_, e) =>
        {
            if (!settingText) Assist.WillChange(e.InsertedText.Text, e.RemovalLength);
            colorizer.Shift(e.Offset, e.RemovalLength, e.InsertionLength);
        };
        Editor.Document.Changed += (_, _) =>
        {
            if (!settingText) TextDidChange();
        };
        Editor.TextArea.Caret.PositionChanged += (_, _) =>
        {
            gutter.InvalidateVisual();
            Workspace.Window?.CursorMoved(this);
            if (loaded) Assist.SelectionChanged();
        };
        Editor.TextArea.TextView.ScrollOffsetChanged += (_, _) =>
        {
            if (loaded) Assist.Scrolled();
        };
        Editor.TextArea.PreviewKeyDown += (_, e) =>
        {
            if (Assist.HandleKey(e)) e.Handled = true;
        };
        Editor.TextArea.PreviewMouseLeftButtonDown += (_, e) =>
        {
            Assist.DismissAll();
            // Ctrl-click goes to the definition of what was clicked.
            if (Keyboard.Modifiers != ModifierKeys.Control || e.ClickCount != 1) return;
            if (Editor.GetPositionFromPoint(e.GetPosition(Editor)) is not { } position) return;
            var offset = Editor.Document.GetOffset(position.Location);
            Editor.Select(offset, 0);
            Assist.GoTo(Feature.Definition, offset);
            e.Handled = true;
        };
        Editor.TextArea.TextView.MouseHover += (_, e) =>
        {
            var position = Editor.TextArea.TextView.GetPosition(e.GetPosition(Editor.TextArea.TextView) + Editor.TextArea.TextView.ScrollOffset);
            if (position is { } found) Assist.MouseHover(Editor.Document.GetOffset(found.Location));
        };
        Editor.TextArea.TextView.MouseHoverStopped += (_, _) => Assist.MouseLeft();
        Editor.TextArea.LostKeyboardFocus += (_, _) => Assist.FocusLost();
        Editor.ContextMenuOpening += (_, _) => Editor.ContextMenu = ContextItems();
        Editor.ContextMenu = new ContextMenu();

        container.Children.Add(Editor);
        ApplySettings();
        if (ReadsLater) LoadLater(); else Load();
    }

    public override FrameworkElement View => container;
    public override string Title => Paths.Name(FilePath);
    public override bool IsDirty => dirty;

    public string IndentUnit
    {
        get
        {
            var settings = AppState.Shared.Settings;
            return settings.InsertSpaces ? new string(' ', Math.Max(1, settings.TabWidth)) : "\t";
        }
    }

    public override void Focus()
    {
        if (placeholder is null)
        {
            Editor.TextArea.Focus();
            Keyboard.Focus(Editor.TextArea);
        }
    }

    // ----- Code intelligence -----

    /// <summary>Completion, hovers, problems and code commands for this editor.</summary>
    public CodeAssist Assist { get; }
    public string Uri { get; }
    public string LanguageId { get; }
    /// <summary>False for images, binary files and files too large to edit.</summary>
    public bool IsTextDocument => loaded && placeholder is null;
    public int DocumentVersion => version;
    public string Text => Editor.Document.Text;
    public int Length => Editor.Document.TextLength;

    private int? debugLine;

    /// <summary>The line (counting from 1) where a program being debugged has stopped.</summary>
    public int? DebugLine
    {
        get => debugLine;
        set
        {
            debugLine = value;
            Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
            gutter.InvalidateVisual();
        }
    }

    public void GutterNeedsDisplay()
    {
        gutter.InvalidateVisual();
        Editor.TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    }

    /// <summary>A place in the text as a language server names it: both counted from zero.</summary>
    public LspPosition PositionAt(int offset)
    {
        var at = Math.Clamp(offset, 0, Length);
        var line = Editor.Document.GetLineByOffset(at);
        return new LspPosition(line.LineNumber - 1, at - line.Offset);
    }

    public int Offset(int line, int character)
    {
        var document = Editor.Document;
        if (line < 0) return 0;
        if (line >= document.LineCount) return document.TextLength;
        var found = document.GetLineByNumber(line + 1);
        return found.Offset + Math.Clamp(character, 0, found.Length);
    }

    /// <summary>The zero-based line holding a place in the text.</summary>
    public int LineIndex(int offset) => Editor.Document.GetLineByOffset(Math.Clamp(offset, 0, Length)).LineNumber - 1;

    public int LineCount => Editor.Document.LineCount;

    public bool HasBreakpoint(int line) =>
        Workspace.Breakpoints.TryGetValue(FilePath, out var lines) && lines.Contains(line);

    public void ToggleBreakpoint(int line)
    {
        var lines = Workspace.Breakpoints.TryGetValue(FilePath, out var existing) ? existing.ToList() : [];
        if (!lines.Remove(line)) lines.Add(line);
        if (lines.Count == 0) Workspace.Breakpoints.Remove(FilePath);
        else Workspace.Breakpoints[FilePath] = [.. lines.Order()];
        gutter.InvalidateVisual();
        Workspace.BreakpointsChanged(FilePath);
    }

    /// <summary>Replaces several places at once, as a single change that undoes in one step.</summary>
    private void ReplaceAll(List<(int Start, int Length, string Text)> changes)
    {
        var document = Editor.Document;
        var length = document.TextLength;
        // Last first, so the earlier places stay where they are.
        var valid = changes.Where(change => change.Start + change.Length <= length).OrderByDescending(change => change.Start).ToList();
        if (valid.Count == 0) return;
        document.BeginUpdate();
        try
        {
            foreach (var (start, removed, text) in valid) document.Replace(start, removed, text);
        }
        finally { document.EndUpdate(); }
    }

    /// <summary>Applies text edits from a language server or an extension.</summary>
    public void Apply(IReadOnlyList<JsonObject> edits)
    {
        if (placeholder is not null) return;
        var changes = TextEdits.Ranges(edits, Offset);
        var cursor = Editor.CaretOffset;
        // The places are given last first; the insertion point is carried through them in order.
        foreach (var (start, removed, text) in changes.OrderBy(change => change.Start))
        {
            var delta = text.Length - removed;
            if (start + removed <= cursor) cursor += delta;
            else if (start < cursor) cursor = start + text.Length;
        }
        Assist.IsApplying = true;
        ReplaceAll(changes);
        Assist.IsApplying = false;
        Editor.Select(Math.Clamp(cursor, 0, Length), 0);
    }

    /// <summary>
    /// Inserts a completion over a stretch of text, along with any extra edits
    /// it brings (such as an import), and leaves a part of it selected.
    /// </summary>
    public void InsertCompletion(int start, int length, string text, (int Start, int Length)? selection, IReadOnlyList<JsonObject> additional)
    {
        var changes = TextEdits.Ranges(additional, Offset)
            .Where(change => (change.Start + change.Length <= start || change.Start >= start + length) && change.Start != start)
            .ToList();
        var shift = changes.Where(change => change.Start + change.Length <= start).Sum(change => change.Text.Length - change.Length);
        changes.Add((start, length, text));
        ReplaceAll(changes);
        var from = start + shift;
        var chosen = selection is { } s ? (Start: from + s.Start, s.Length) : (Start: from + text.Length, Length: 0);
        if (chosen.Start + chosen.Length <= Length)
        {
            Editor.Select(chosen.Start, chosen.Length);
            Editor.TextArea.Caret.BringCaretToView();
        }
    }

    public override void Dispose()
    {
        disposed = true;
        Assist.Dispose();
        Workspace.Intelligence.Closed(this);
    }

    // ----- Appearance -----

    public override void ApplyTheme()
    {
        var theme = T.C;
        container.Background = theme.B(K.Bg);
        Editor.Background = theme.B(K.Bg);
        Editor.Foreground = theme.B(K.Fg);
        Editor.TextArea.Caret.CaretBrush = theme.B(K.Cursor);
        Editor.TextArea.SelectionBrush = theme.B(K.Selection);
        Editor.TextArea.SelectionForeground = null;
        Editor.TextArea.TextView.CurrentLineBackground = theme.B(K.LineHighlight);
        Editor.TextArea.TextView.CurrentLineBorder = new Pen(Brushes.Transparent, 0);
        if (searchPanel is not null) searchPanel.MarkerBrush = theme[K.Accent].WithAlpha(0.35).Brush();
        gutter.InvalidateVisual();
        if (placeholder is Panel panel) panel.Background = theme.B(K.Bg);
        Rehighlight();
    }

    /// <summary>Applies the font, tab width and wrapping from the settings.</summary>
    public void ApplySettings()
    {
        var settings = AppState.Shared.Settings;
        Editor.FontFamily = ThemeManager.Shared.EditorFont;
        Editor.FontSize = ThemeManager.Shared.EditorFontSize;
        Editor.Options.IndentationSize = Math.Max(1, settings.TabWidth);
        Editor.Options.ConvertTabsToSpaces = settings.InsertSpaces;
        Editor.WordWrap = settings.WordWrap;
        Editor.HorizontalScrollBarVisibility = settings.WordWrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
        gutter?.InvalidateMeasure();
    }

    // ----- Loading and saving -----

    private void ShowPlaceholder(string message, ImageSource? image = null)
    {
        var holder = new Grid { Background = T.B(K.Bg) };
        if (image is not null)
        {
            holder.Children.Add(new Image { Source = image, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(12) });
        }
        else
        {
            var stack = new StackPanel { Margin = new Thickness(20, 60, 20, 0), VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Left };
            stack.Children.Add(Make.Label(message, 13, color: K.Muted));
            var open = Make.Button("Open in Default App", () => Shell32.Open(FilePath));
            open.HorizontalAlignment = HorizontalAlignment.Left;
            open.Margin = new Thickness(0, 12, 0, 0);
            stack.Children.Add(open);
            holder.Children.Add(stack);
        }
        Editor.Visibility = Visibility.Collapsed;
        container.Children.Add(holder);
        placeholder = holder;
    }

    private static DateTime? ModifiedAt(string path)
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static readonly HashSet<string> ImageTypes = ["png", "jpg", "jpeg", "gif", "tiff", "tif", "bmp", "ico", "webp"];

    /// <summary>What was found where the file should be: its bytes, or that it is too large to show, or neither when it could not be read.</summary>
    private readonly record struct FileRead(DateTime? Modified, byte[]? Data, long TooLarge);

    /// <summary>Reads a file. It waits for the disk, and touches nothing of the editor's: it may be called on any thread.</summary>
    private static FileRead Read(string path)
    {
        var modified = ModifiedAt(path);
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxOpenBytes) return new FileRead(modified, null, info.Length);
            return new FileRead(modified, File.ReadAllBytes(path), 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new FileRead(modified, null, 0);
        }
    }

    private void Load() => Show(Read(FilePath));

    /// <summary>As <see cref="Load"/>, with the reading done off the window's thread: see <see cref="ReadsLater"/>.</summary>
    private void LoadLater()
    {
        var path = FilePath;
        // Nothing is typed into a file that is not there yet.
        Editor.IsReadOnly = true;
        Core.Background(() =>
        {
            var read = Read(path);
            Ui.Post(() =>
            {
                if (disposed) return;
                Editor.IsReadOnly = false;
                Show(read);
                if (wanted is var (line, column, select))
                {
                    wanted = null;
                    GoTo(line, column, select);
                }
            });
        });
    }

    private void Show(FileRead read)
    {
        modified = read.Modified;
        if (read.TooLarge > 0)
        {
            ShowPlaceholder($"This file is {read.TooLarge / 1_000_000} MB, too large to edit here.");
            return;
        }
        if (read.Data is not { } data)
        {
            // A file that does not exist yet starts empty and is created on save.
            SetText("");
            loaded = true;
            return;
        }
        if (ImageTypes.Contains(Paths.Extension(FilePath)))
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(data);
                image.EndInit();
                image.Freeze();
                ShowPlaceholder("", image);
                return;
            }
            catch (Exception error) when (error is NotSupportedException or IOException or ArgumentException or InvalidOperationException) { }
        }
        if (data.AsSpan(0, Math.Min(8000, data.Length)).Contains((byte)0))
        {
            ShowPlaceholder("This is a binary file, so its contents are not shown.");
            return;
        }
        hasBom = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF;
        var body = hasBom ? data.AsSpan(3) : data.AsSpan();
        try
        {
            encoding = Utf8;
            SetText(Utf8.GetString(body));
        }
        catch (DecoderFallbackException)
        {
            encoding = Encoding.Latin1;
            SetText(Encoding.Latin1.GetString(body));
        }
        loaded = true;
    }

    private void SetText(string text)
    {
        settingText = true;
        try
        {
            Editor.Document.Text = text;
            Editor.Document.UndoStack.ClearAll();
        }
        finally { settingText = false; }
        dirty = false;
        TextChanged(initial: true);
        try { Language = Core.Call<string>("syntax.detect", new { path = FilePath, first_line = text.Length > 200 ? text[..200] : text }); }
        catch (Exception error) when (error is CoreFailure or JsonException) { Language = "Plain Text"; }
        if (loaded)
        {
            // Reloaded from disk: tell the language servers too.
            Workspace.Intelligence.Changed(this);
        }
        else
        {
            loaded = true;
            Workspace.Intelligence.Opened(this);
        }
        Assist.ApplyDiagnostics();
    }

    public void Save()
    {
        // A file still being read has nothing of its own to save yet.
        if (placeholder is not null || !loaded) return;
        if (AppState.Shared.Settings.FormatOnSave) Assist.Format(Write);
        else Write();
    }

    private void Write()
    {
        var text = Editor.Document.Text;
        try
        {
            Directory.CreateDirectory(Paths.Parent(FilePath));
            var bytes = encoding.GetBytes(text);
            // Written in place, so the file keeps what Windows knows about it besides its contents.
            using (var stream = new FileStream(FilePath, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                if (hasBom) stream.Write([0xEF, 0xBB, 0xBF]);
                stream.Write(bytes);
            }
            modified = ModifiedAt(FilePath);
            dirty = false;
            Workspace.PaneChanged(this);
            Workspace.RefreshGit();
            Workspace.Intelligence.Saved(this);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or EncoderFallbackException)
        {
            Dialog.Error($"{Paths.Name(FilePath)} could not be saved", error.Message, Window);
        }
    }

    public override void FilesChanged(IReadOnlyList<string> paths)
    {
        if (!loaded || placeholder is not null) return;
        if (paths.Count > 0 && !paths.Any(path => Paths.Same(path, FilePath))) return;
        var onDisk = ModifiedAt(FilePath);
        if (onDisk is null || onDisk == modified) return;
        modified = onDisk;
        // Unsaved work is never replaced by what is on disk.
        if (dirty) return;
        string text;
        try
        {
            var data = File.ReadAllBytes(FilePath);
            var body = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? data.AsSpan(3) : data.AsSpan();
            text = encoding.GetString(body);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException) { return; }
        if (text == Editor.Document.Text) return;
        var caret = Editor.CaretOffset;
        var scroll = Editor.VerticalOffset;
        SetText(text);
        Editor.Select(Math.Min(caret, Length), 0);
        Editor.ScrollToVerticalOffset(scroll);
    }

    public override bool ConfirmClose()
    {
        if (!dirty) return true;
        switch (Dialog.Choose($"Save the changes to {Paths.Name(FilePath)}?", "Your changes will be lost if you don't save them.", "Save", "Don't Save"))
        {
            case 0:
                Save();
                return !dirty;
            case 1:
                return true;
            default:
                return false;
        }
    }

    // ----- Text changes -----

    private void TextDidChange()
    {
        if (!dirty)
        {
            dirty = true;
            Workspace.PaneChanged(this);
        }
        TextChanged(initial: false);
        Workspace.Intelligence.Changed(this);
        Assist.DidChange();
    }

    private int knownDigits = 1;

    private void TextChanged(bool initial)
    {
        version++;
        var digits = LineCount.ToString().Length;
        if (digits != knownDigits)
        {
            knownDigits = digits;
            gutter.InvalidateMeasure();
        }
        gutter.InvalidateVisual();
        if (initial) Rehighlight(); else highlightDebounce.Call(Rehighlight);
    }

    /// <summary>The insertion point as one-based line and column.</summary>
    public (int Line, int Column) CursorPosition => (Editor.TextArea.Caret.Line, Editor.TextArea.Caret.Column);

    public string EncodingName => ReferenceEquals(encoding, Utf8) ? (hasBom ? "UTF-8 with BOM" : "UTF-8") : "Latin-1";

    /// <summary>The selection, as where it starts and how long it is.</summary>
    public (int Start, int Length) Selection => (Editor.SelectionStart, Editor.SelectionLength);

    public string SelectedText => Editor.SelectedText;

    // ----- Highlighting -----

    private void Rehighlight()
    {
        if (placeholder is not null) return;
        var theme = T.C;
        var length = Length;
        if (!theme.SyntaxEnabled || length == 0 || length > MaxHighlightChars)
        {
            if (!colorizer.IsEmpty)
            {
                colorizer.Clear();
                Editor.TextArea.TextView.Redraw();
            }
            return;
        }
        var text = Editor.Document.Text;
        var stamp = version;
        var file = FilePath;
        var themeId = theme.Id;
        Core.Background(() =>
        {
            var result = Core.Highlight(text, file, themeId);
            Ui.Post(() =>
            {
                if (version != stamp || T.C.Id != themeId) return;
                colorizer.Set(result);
                Editor.TextArea.TextView.Redraw();
            });
        });
    }

    // ----- Editing commands -----

    public void GoTo(int line, int column = 0, int select = 0)
    {
        if (placeholder is not null) return;
        if (!loaded)
        {
            // The file is still being read: gone to when it has been.
            wanted = (line, column, select);
            return;
        }
        var document = Editor.Document;
        var index = Math.Min(Math.Max(line, 1), document.LineCount);
        var found = document.GetLineByNumber(index);
        var location = Math.Min(found.Offset + Math.Max(0, column), document.TextLength);
        var length = Math.Min(Math.Max(0, select), document.TextLength - location);
        Editor.Select(location, length);
        Editor.TextArea.Caret.Offset = location + length;
        // Put the line a third of the way down instead of at the edge.
        void Place()
        {
            var top = Editor.TextArea.TextView.GetVisualTopByDocumentLine(index);
            var view = Editor.TextArea.TextView.ActualHeight;
            Editor.ScrollToVerticalOffset(Math.Max(0, top - view / 3));
        }
        if (Editor.IsLoaded && Editor.TextArea.TextView.ActualHeight > 0) Place();
        else Ui.Idle(Place);
    }

    public void PromptGoToLine()
    {
        var text = Dialog.Prompt("Go to Line", $"1 – {LineCount}", placeholder: "Line number", button: "Go");
        if (text is null || !int.TryParse(text.Split(':')[0], out var line)) return;
        GoTo(line);
        Focus();
    }

    /// <summary>Puts text where the selection is, as typing it would.</summary>
    public void Insert(string text)
    {
        if (placeholder is not null) return;
        Editor.Document.Replace(Editor.SelectionStart, Editor.SelectionLength, text);
        Editor.Select(Math.Min(Length, Editor.SelectionStart + (Editor.SelectionLength == 0 ? 0 : text.Length)), 0);
    }

    /// <summary>Types text one character at a time, as the keyboard would.</summary>
    public void Type(string text)
    {
        if (placeholder is not null) return;
        foreach (var ch in text)
        {
            var at = Editor.SelectionStart;
            Editor.Document.Replace(at, Editor.SelectionLength, ch.ToString());
            Editor.Select(at + 1, 0);
        }
    }

    public void NewLine()
    {
        if (placeholder is not null) return;
        Editor.TextArea.PerformTextInput("\n");
    }

    public void SelectAll() => Editor.SelectAll();

    public void SetCursor(int line, int column)
    {
        var at = Offset(line - 1, column - 1);
        Editor.Select(at, 0);
        Editor.TextArea.Caret.BringCaretToView();
    }

    /// <summary>The whole lines the selection touches: where they start, how long they are, and each line with what ends it.</summary>
    private (int Start, int Length, List<(string Text, string Ending)> Lines) SelectedLines()
    {
        var document = Editor.Document;
        var first = document.GetLineByOffset(Editor.SelectionStart);
        var endOffset = Editor.SelectionStart + Editor.SelectionLength;
        var last = document.GetLineByOffset(endOffset);
        // A selection that ends at the start of a line does not take that line.
        if (Editor.SelectionLength > 0 && endOffset == last.Offset && last.LineNumber > first.LineNumber) last = last.PreviousLine;
        var lines = new List<(string, string)>();
        for (var line = first; line is not null && line.LineNumber <= last.LineNumber; line = line.NextLine)
        {
            lines.Add((document.GetText(line.Offset, line.Length), document.GetText(line.EndOffset, line.DelimiterLength)));
        }
        return (first.Offset, last.Offset + last.TotalLength - first.Offset, lines);
    }

    private void ReplaceLines(int start, int length, IEnumerable<(string Text, string Ending)> lines)
    {
        var text = string.Concat(lines.Select(line => line.Text + line.Ending));
        Editor.Document.Replace(start, length, text);
        Editor.Select(start, text.Length);
    }

    public void ShiftLines(bool indent)
    {
        if (placeholder is not null) return;
        var (start, length, lines) = SelectedLines();
        var unit = IndentUnit;
        var width = Math.Max(1, AppState.Shared.Settings.TabWidth);
        ReplaceLines(start, length, lines.Select(line =>
        {
            var text = line.Text;
            if (indent) return (text.Length == 0 ? text : unit + text, line.Ending);
            if (text.StartsWith('\t')) return (text[1..], line.Ending);
            var spaces = text.TakeWhile(c => c == ' ').Count();
            return (text[Math.Min(spaces, width)..], line.Ending);
        }));
    }

    private static readonly HashSet<string> HashComments =
    [
        "py", "rb", "sh", "bash", "zsh", "fish", "yaml", "yml", "toml", "pl", "r", "conf", "ini", "cfg",
        "tf", "ps1", "psm1", "psd1", "nix", "ex", "exs", "cmake", "gitignore", "env", "gd", "properties", "dockerfile", "mk",
    ];

    private (string Open, string Close) CommentMarkers
    {
        get
        {
            var extension = Paths.Extension(FilePath);
            var name = Paths.Name(FilePath).ToLowerInvariant();
            if (HashComments.Contains(extension) || name is "makefile" or "dockerfile" or "gemfile" or "rakefile" or ".gitignore" or ".env") return ("#", "");
            if (extension is "sql" or "lua" or "hs" or "elm" or "ada") return ("--", "");
            if (extension is "lisp" or "clj" or "cljs" or "el" or "scm" or "asm" or "s" or "iss") return (";", "");
            if (extension is "tex" or "erl" or "m4") return ("%", "");
            if (extension is "bat" or "cmd") return ("rem", "");
            if (extension is "html" or "htm" or "xml" or "md" or "markdown" or "svg" or "vue" or "plist" or "xaml" or "csproj" or "props" or "targets") return ("<!--", "-->");
            if (extension is "css") return ("/*", "*/");
            return ("//", "");
        }
    }

    public void ToggleComment()
    {
        if (placeholder is not null) return;
        var (open, close) = CommentMarkers;
        var (start, length, lines) = SelectedLines();
        static bool Blank(string s) => s.Trim(' ', '\t').Length == 0;
        var content = lines.Where(line => !Blank(line.Text)).ToList();
        if (content.Count == 0) return;
        var commented = content.All(line => line.Text.TrimStart(' ', '\t').StartsWith(open, StringComparison.Ordinal));
        ReplaceLines(start, length, lines.Select(line =>
        {
            if (Blank(line.Text)) return line;
            var indent = new string([.. line.Text.TakeWhile(c => c is ' ' or '\t')]);
            var rest = line.Text[indent.Length..];
            if (commented)
            {
                rest = rest[open.Length..];
                if (rest.StartsWith(' ')) rest = rest[1..];
                if (close.Length > 0 && rest.EndsWith(close, StringComparison.Ordinal))
                {
                    rest = rest[..^close.Length];
                    if (rest.EndsWith(' ')) rest = rest[..^1];
                }
                return (indent + rest, line.Ending);
            }
            return (indent + open + " " + rest + (close.Length == 0 ? "" : " " + close), line.Ending);
        }));
    }

    /// <summary>The selection as a reference Claude Code understands: @path#L1-9.</summary>
    public string ClaudeReference
    {
        get
        {
            var relative = Paths.Relative(FilePath, Workspace.Path);
            var (start, length) = Selection;
            if (length == 0) return $"@{relative} ";
            var first = LineIndex(start) + 1;
            var last = LineIndex(Math.Max(start, start + length - 1)) + 1;
            return first == last ? $"@{relative}#L{first} " : $"@{relative}#L{first}-{last} ";
        }
    }

    private ContextMenu ContextItems()
    {
        var hasSelection = Editor.SelectionLength > 0;
        var menu = Make.Menu(
            Make.Item(hasSelection ? "Send Selection to Claude" : "Mention File in Claude", () => Workspace.SendToClaude(ClaudeReference)),
            Make.Item("Toggle Comment", ToggleComment),
            Make.Item("Reveal in File Explorer", () => Shell32.Reveal(FilePath)),
            null,
            Make.Item("Go to Definition", () => Assist.GoTo(Feature.Definition)),
            Make.Item("Find References", Assist.FindReferences),
            Make.Item("Rename Symbol…", () => Assist.Rename()),
            Make.Item("Quick Fix…", Assist.ShowCodeActions),
            Make.Item("Format Document", () => Assist.Format()),
            null,
            new MenuItem { Header = "Cut", Command = ApplicationCommands.Cut, CommandTarget = Editor.TextArea },
            new MenuItem { Header = "Copy", Command = ApplicationCommands.Copy, CommandTarget = Editor.TextArea },
            new MenuItem { Header = "Paste", Command = ApplicationCommands.Paste, CommandTarget = Editor.TextArea },
            new MenuItem { Header = "Select All", Command = ApplicationCommands.SelectAll, CommandTarget = Editor.TextArea });
        Ui.Ancestor<DockGroupView>(Editor)?.AddExtensionItems(menu);
        return menu;
    }

    // ----- Find -----

    private SearchPanel Finder()
    {
        if (searchPanel is null)
        {
            searchPanel = SearchPanel.Install(Editor.TextArea);
            searchPanel.MarkerBrush = T.Of(K.Accent).WithAlpha(0.35).Brush();
        }
        return searchPanel;
    }

    public void ShowFind()
    {
        if (placeholder is not null) return;
        var panel = Finder();
        var (_, length) = Selection;
        if (length is > 0 and < 200 && !SelectedText.Contains('\n')) panel.SearchPattern = SelectedText;
        panel.Open();
        panel.Reactivate();
    }

    public void FindNext(bool forward)
    {
        if (placeholder is not null) return;
        var panel = Finder();
        if (panel.IsClosed) panel.Open();
        if (forward) panel.FindNext(); else panel.FindPrevious();
    }

    public void UseSelectionForFind()
    {
        if (placeholder is not null || Editor.SelectionLength == 0) return;
        Finder().SearchPattern = SelectedText;
    }

    /// <summary>Asks what to find and what to put in its place, and replaces every occurrence in this file.</summary>
    public void PromptReplace()
    {
        if (placeholder is not null) return;
        var seed = Editor.SelectionLength is > 0 and < 200 && !SelectedText.Contains('\n') ? SelectedText : "";
        var find = Dialog.Prompt("Find and Replace", $"Find, in {Paths.Name(FilePath)}", value: seed, placeholder: "Find", button: "Next");
        if (find is null) return;
        var text = Editor.Document.Text;
        var count = 0;
        for (var at = text.IndexOf(find, StringComparison.Ordinal); at >= 0; at = text.IndexOf(find, at + find.Length, StringComparison.Ordinal)) count++;
        if (count == 0)
        {
            Dialog.Error($"“{find}” is not in this file", "The search matches upper and lower case exactly.", Window);
            return;
        }
        var (choice, replacement) = Dialog.PromptAllowingEmpty($"Replace {count} occurrence{(count == 1 ? "" : "s")} of “{find}”", "With", "Replace All");
        if (!choice) return;
        var changes = new List<(int, int, string)>();
        for (var at = text.IndexOf(find, StringComparison.Ordinal); at >= 0; at = text.IndexOf(find, at + find.Length, StringComparison.Ordinal))
        {
            changes.Add((at, find.Length, replacement));
        }
        ReplaceAll(changes);
    }
}

// ----- Diff pane -----

/// <summary>The changes to one file: unstaged, staged, or made by a commit.</summary>
internal sealed class DiffPane : Pane
{
    private readonly TextEditor text = DiffView.Make();
    private readonly string mode;
    private readonly string commit;
    private readonly string file;
    private string raw = "";
    private bool shown;

    public DiffPane(WorkspaceController workspace, PaneRef pane) : base(workspace, pane)
    {
        var parts = pane.Id.Split(PaneRef.Separator);
        mode = parts.Length > 0 ? parts[0] : "work";
        commit = parts.Length > 1 ? parts[1] : "";
        file = parts.Length > 2 ? parts[2] : "";
        Reload();
    }

    public override FrameworkElement View => text;

    public override string Title
    {
        get
        {
            var name = Paths.Name(file);
            return mode switch
            {
                "staged" => $"{name} (Staged)",
                "commit" => $"{name} ({commit[..Math.Min(7, commit.Length)]})",
                _ => $"{name} (Changes)",
            };
        }
    }

    public override void Focus() => text.TextArea.Focus();

    public override void ApplyTheme()
    {
        DiffView.Style(text);
        Show();
    }

    public override void GitChanged()
    {
        if (mode != "commit") Reload();
    }

    private void Show()
    {
        shown = true;
        text.Document.Text = raw.Length == 0 ? "No changes to show.\n" : raw;
    }

    public void Reload()
    {
        string[] args = mode switch
        {
            "staged" => ["diff", "--cached", "--", file],
            "commit" => ["show", "--format=", "--diff-merges=first-parent", commit, "--", file],
            // Git's own name for "nothing", which it knows on every system.
            "untracked" => ["diff", "--no-index", "--", "/dev/null", file],
            _ => ["diff", "--", file],
        };
        Git.Run(Workspace.GitRoot, args, result =>
        {
            if (result.Out == raw && shown) return;
            raw = result.Out;
            Show();
        });
    }
}

/// <summary>A read-only, scrolling view for showing diffs.</summary>
internal static class DiffView
{
    public static TextEditor Make()
    {
        var editor = new TextEditor
        {
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(6, 8, 6, 8),
        };
        editor.Options.EnableHyperlinks = false;
        editor.Options.EnableEmailHyperlinks = false;
        editor.TextArea.TextView.LineTransformers.Add(new DiffColorizer());
        editor.TextArea.TextView.BackgroundRenderers.Add(new DiffBands());
        editor.TextArea.SelectionCornerRadius = 0;
        editor.TextArea.SelectionBorder = null;
        SearchPanel.Install(editor.TextArea);
        Utopia.Make.TextMenu(editor, editor.TextArea, editable: false);
        Style(editor);
        return editor;
    }

    public static void Style(TextEditor editor)
    {
        var theme = T.C;
        editor.FontFamily = ThemeManager.Shared.EditorFont;
        editor.FontSize = ThemeManager.Shared.EditorFontSize;
        editor.Background = theme.B(K.Bg);
        editor.Foreground = theme.B(K.Fg);
        editor.TextArea.SelectionBrush = theme.B(K.Selection);
        editor.TextArea.SelectionForeground = null;
        editor.TextArea.TextView.Redraw();
    }
}
