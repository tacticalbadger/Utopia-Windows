using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace Utopia.Terminal;

/// <summary>
/// A terminal on screen: it draws a <see cref="TerminalEmulator"/>'s cells
/// and turns keys and the mouse into what the program reads. What feeds it
/// and what takes its input is not its business, so the same view shows a
/// shell on this PC and Claude Code running on an allied machine.
/// </summary>
internal sealed class TerminalView : Grid
{
    public TerminalEmulator Emulator { get; private set; }

    /// <summary>Bytes for the program: keys typed, text pasted, answers to its questions.</summary>
    public Action<byte[]>? Input;
    /// <summary>The view has room for another number of columns and rows.</summary>
    public Action<int, int>? Resized;
    public Action<string>? TitleChanged;

    /// <summary>
    /// Shift+Enter sends Escape then Return, which Claude Code reads as "a
    /// new line in what I am typing". A shell would read the Escape as "throw
    /// the line away", so only Claude's panes switch this on.
    /// </summary>
    public bool ShiftEnterIsNewLine { get; set; }

    private readonly Surface surface;
    private readonly ScrollBar bar;
    private int viewOffset;
    private bool settingBar;

    // Colours and font, from the theme.
    private Color foreground = Colors.White, background = Colors.Black, cursorColor = Colors.White, selectionColor = Colors.Gray;
    private Color[] palette = new Color[256];
    private FontFamily family = new(ThemeManager.DefaultCodeFont);
    private double fontSize = 12.5;

    // The selection, in lines as the emulator numbers them (negative above the screen) and columns.
    private (int Line, int Col)? anchor;
    private (int Line, int Col)? caret;
    private bool selecting;

    public TerminalView(int cols = 80, int rows = 24)
    {
        Emulator = Wire(new TerminalEmulator(cols, rows));
        surface = new Surface(this);
        bar = new ScrollBar { Orientation = Orientation.Vertical, Width = 10, HorizontalAlignment = HorizontalAlignment.Right, Opacity = 0.7, Visibility = Visibility.Collapsed, Minimum = 0 };
        bar.ValueChanged += (_, _) =>
        {
            if (settingBar) return;
            viewOffset = Math.Clamp(Emulator.ScrollbackCount - (int)Math.Round(bar.Value), 0, Emulator.ScrollbackCount);
            surface.InvalidateVisual();
        };
        Children.Add(surface);
        Children.Add(bar);
        Focusable = true;
        FocusVisualStyle = null;
        // Copy and Paste in the Edit menu, when a terminal has the keyboard.
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Copy, (_, _) => CopySelection(), (_, e) => e.CanExecute = HasSelection));
        CommandBindings.Add(new CommandBinding(ApplicationCommands.Paste, (_, _) => PasteClipboard(), (_, e) => e.CanExecute = true));
        Cursor = Cursors.IBeam;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.None);
        KeyboardNavigation.SetDirectionalNavigation(this, KeyboardNavigationMode.None);
        InputMethod.SetIsInputMethodEnabled(this, true);
        SizeChanged += (_, _) => Fit();
        BuildPalette([]);
    }

    private TerminalEmulator Wire(TerminalEmulator emulator)
    {
        emulator.Reply = bytes => Input?.Invoke(bytes);
        emulator.TitleChanged = title => TitleChanged?.Invoke(title);
        emulator.DefaultColor = isBackground =>
        {
            var color = isBackground ? background : foreground;
            return (color.R, color.G, color.B);
        };
        return emulator;
    }

    /// <summary>Starts again with an empty screen, for a program that is started again.</summary>
    public void Reset()
    {
        Emulator = Wire(new TerminalEmulator(Emulator.Cols, Emulator.Rows));
        viewOffset = 0;
        anchor = caret = null;
        Refresh();
    }

    // ----- Appearance -----

    public void SetColors(Color fg, Color bg, Color cursor, Color selection, Color[] ansi)
    {
        foreground = fg;
        background = bg;
        cursorColor = cursor;
        selectionColor = selection;
        BuildPalette(ansi);
        surface.InvalidateVisual();
    }

    private void BuildPalette(Color[] ansi)
    {
        // The sixteen named colours are the theme's; xterm's own stand in where it gives none.
        uint[] standard =
        [
            0x000000, 0xcd3131, 0x0dbc79, 0xe5e510, 0x2472c8, 0xbc3fbc, 0x11a8cd, 0xe5e5e5,
            0x666666, 0xf14c4c, 0x23d18b, 0xf5f543, 0x3b8eea, 0xd670d6, 0x29b8db, 0xffffff,
        ];
        for (var i = 0; i < 16; i++) palette[i] = i < ansi.Length ? ansi[i] : ColorExtensions.Rgb(standard[i]);
        // A cube of 216 colours, then 24 greys.
        byte[] steps = [0, 95, 135, 175, 215, 255];
        for (var i = 0; i < 216; i++) palette[16 + i] = Color.FromRgb(steps[i / 36], steps[i / 6 % 6], steps[i % 6]);
        for (var i = 0; i < 24; i++)
        {
            var level = (byte)(8 + i * 10);
            palette[232 + i] = Color.FromRgb(level, level, level);
        }
    }

    public void SetFont(FontFamily fontFamily, double size)
    {
        family = fontFamily;
        fontSize = Math.Max(6, size);
        surface.ResetFont();
        Fit();
        surface.InvalidateVisual();
    }

    // ----- Size -----

    public int Columns => Emulator.Cols;
    public int RowCount => Emulator.Rows;

    private void Fit()
    {
        var (cellWidth, cellHeight) = surface.CellSize;
        if (cellWidth <= 0 || cellHeight <= 0 || ActualWidth < cellWidth * 4 || ActualHeight < cellHeight * 2) return;
        var cols = Math.Max(2, (int)Math.Floor((ActualWidth - 12) / cellWidth));
        var rows = Math.Max(1, (int)Math.Floor(ActualHeight / cellHeight));
        if (cols == Emulator.Cols && rows == Emulator.Rows) return;
        Emulator.Resize(cols, rows);
        viewOffset = Math.Min(viewOffset, Emulator.ScrollbackCount);
        Resized?.Invoke(cols, rows);
        Refresh();
    }

    // ----- Output -----

    /// <summary>Takes what the program printed. Called on the window's thread.</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        var began = Stopwatch.GetTimestamp();
        var before = Emulator.ScrollbackCount;
        Emulator.Feed(data);
        TerminalStats.Took(data.Length, began);
        // While the user is looking at earlier lines, they stay where they are.
        if (viewOffset > 0) viewOffset = Math.Min(Emulator.ScrollbackCount, viewOffset + Math.Max(0, Emulator.ScrollbackCount - before));
        Changed();
    }

    /// <summary>
    /// The least time between two drawings of what a program printed. A
    /// display shows no more than this, and a program can print a thousand
    /// pieces in a second: drawn for each, the window did little else.
    /// </summary>
    internal static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(16);
    private long shownAt;
    private DispatcherTimer? showLater;

    /// <summary>
    /// What the program printed has changed the screen. It is drawn now if
    /// nothing was drawn lately, and else once, when a frame's time is up,
    /// however much more arrives before then.
    /// </summary>
    private void Changed()
    {
        if (showLater is { IsEnabled: true }) return;
        var since = Stopwatch.GetElapsedTime(shownAt);
        if (since >= Frame)
        {
            Refresh();
            return;
        }
        if (showLater is null)
        {
            // At the priority of drawing: ahead of the next piece of output, which waits behind it.
            showLater = new DispatcherTimer(DispatcherPriority.Render, Dispatcher);
            showLater.Tick += (_, _) => Refresh();
        }
        showLater.Interval = Frame - since;
        showLater.Start();
    }

    /// <summary>Draws the screen as it is now, and puts the scroll bar where it belongs.</summary>
    private void Refresh()
    {
        showLater?.Stop();
        shownAt = Stopwatch.GetTimestamp();
        var count = Emulator.ScrollbackCount;
        var rows = Emulator.Rows;
        var visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var large = Math.Max(1, rows - 1);
        var value = count - viewOffset;
        // The bar is told only what has changed: each of these has it lay itself out again.
        settingBar = true;
        if (bar.Visibility != visibility) bar.Visibility = visibility;
        if (bar.Maximum != count) bar.Maximum = count;
        if (bar.ViewportSize != rows) bar.ViewportSize = rows;
        if (bar.LargeChange != large) bar.LargeChange = large;
        if (bar.Value != value) bar.Value = value;
        settingBar = false;
        surface.InvalidateVisual();
    }

    /// <summary>What is on the screen now, as text, for checks.</summary>
    public string ScreenText => Emulator.TextBetween(0, 0, Emulator.Rows - 1, Emulator.Cols);

    // ----- Input -----

    private void Send(string text)
    {
        if (text.Length == 0) return;
        ScrollToBottom();
        Input?.Invoke(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>Types text at the prompt, as if on the keyboard.</summary>
    public void Type(string text) => Send(text);

    private void ScrollToBottom()
    {
        if (viewOffset == 0) return;
        viewOffset = 0;
        Refresh();
    }

    /// <summary>Pastes text, telling the program it is a paste when it has asked to be told.</summary>
    public void Paste(string text)
    {
        if (text.Length == 0) return;
        // A program reads Return as "end of line", whatever the text came with.
        var plain = text.Replace("\r\n", "\r").Replace('\n', '\r');
        if (Emulator.BracketedPaste)
        {
            // The markers themselves must not be in what is pasted.
            plain = plain.Replace("\u001b[201~", "").Replace("\u001b[200~", "");
            Send("\u001b[200~" + plain + "\u001b[201~");
        }
        else
        {
            Send(plain);
        }
    }

    private void PasteClipboard()
    {
        try
        {
            if (Clipboard.ContainsText()) Paste(Clipboard.GetText());
        }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    public bool HasSelection => anchor is not null && caret is not null && anchor != caret;

    private ((int Line, int Col) Start, (int Line, int Col) End)? Ordered()
    {
        if (anchor is not { } a || caret is not { } c || a == c) return null;
        return a.Line < c.Line || (a.Line == c.Line && a.Col <= c.Col) ? (a, c) : (c, a);
    }

    public string SelectedText => Ordered() is { } range ? Emulator.TextBetween(range.Start.Line, range.Start.Col, range.End.Line, range.End.Col) : "";

    private void CopySelection()
    {
        var text = SelectedText;
        if (text.Length > 0) Shell32.Copy(text);
        anchor = caret = null;
        surface.InvalidateVisual();
    }

    private static int Modifier()
    {
        var m = 1;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) m += 1;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) m += 2;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) m += 4;
        return m;
    }

    /// <summary>The sequence for a cursor key: "ESC [ A", "ESC O A" in application mode, "ESC [ 1 ; 5 A" with Ctrl held.</summary>
    private string CursorKey(char final)
    {
        var m = Modifier();
        if (m > 1) return $"\u001b[1;{m}{final}";
        return Emulator.ApplicationCursor ? $"\u001bO{final}" : $"\u001b[{final}";
    }

    private static string TildeKey(int number)
    {
        var m = Modifier();
        return m > 1 ? $"\u001b[{number};{m}~" : $"\u001b[{number}~";
    }

    private static string FunctionKey(int number)
    {
        var m = Modifier();
        if (number <= 4)
        {
            var final = (char)('P' + number - 1);
            return m > 1 ? $"\u001b[1;{m}{final}" : $"\u001bO{final}";
        }
        int[] codes = [15, 17, 18, 19, 20, 21, 23, 24];
        return TildeKey(codes[number - 5]);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? Key.None : e.Key;
        var mods = Keyboard.Modifiers;
        var ctrl = mods.HasFlag(ModifierKeys.Control);
        var shift = mods.HasFlag(ModifierKeys.Shift);
        var alt = mods.HasFlag(ModifierKeys.Alt);

        // Copy and paste, as Windows' own terminals have them.
        if (ctrl && shift && !alt && key == Key.C) { CopySelection(); e.Handled = true; return; }
        if (ctrl && shift && !alt && key == Key.V) { PasteClipboard(); e.Handled = true; return; }
        if (ctrl && !shift && !alt && key == Key.C && HasSelection) { CopySelection(); e.Handled = true; return; }
        if (ctrl && !shift && !alt && key == Key.V) { PasteClipboard(); e.Handled = true; return; }
        if (shift && !ctrl && !alt && key == Key.Insert) { PasteClipboard(); e.Handled = true; return; }

        // Shift with Page Up and Page Down looks back through what has scrolled away.
        if (shift && !ctrl && !alt && key is Key.PageUp or Key.PageDown && !Emulator.AltScreen)
        {
            ScrollBy(key == Key.PageUp ? Emulator.Rows - 1 : -(Emulator.Rows - 1));
            e.Handled = true;
            return;
        }

        string? sequence = key switch
        {
            Key.Enter => shift && ShiftEnterIsNewLine ? "\u001b\r" : alt ? "\u001b\r" : "\r",
            Key.Back => ctrl ? "\u0008" : alt ? "\u001b\u007f" : "\u007f",
            Key.Tab => shift ? "\u001b[Z" : "\t",
            Key.Escape => "\u001b",
            Key.Up => CursorKey('A'),
            Key.Down => CursorKey('B'),
            Key.Right => CursorKey('C'),
            Key.Left => CursorKey('D'),
            Key.Home => CursorKey('H'),
            Key.End => CursorKey('F'),
            Key.Insert => TildeKey(2),
            Key.Delete => TildeKey(3),
            Key.PageUp => TildeKey(5),
            Key.PageDown => TildeKey(6),
            >= Key.F1 and <= Key.F12 => FunctionKey(key - Key.F1 + 1),
            _ => null,
        };
        if (sequence is null && ctrl && !alt)
        {
            // Ctrl with a letter is a control character: Ctrl+C is 3, Ctrl+Z is 26.
            if (key is >= Key.A and <= Key.Z) sequence = ((char)(key - Key.A + 1)).ToString();
            else sequence = key switch
            {
                Key.Space or Key.D2 => "\0",
                Key.OemOpenBrackets => "\u001b",
                Key.OemPipe or Key.OemBackslash => "\u001c",
                Key.OemCloseBrackets => "\u001d",
                Key.D6 => "\u001e",
                Key.OemQuestion or Key.OemMinus => "\u001f",
                _ => null,
            };
        }
        if (sequence is null && alt && !ctrl)
        {
            // Alt with a key is Escape and then the key.
            if (key is >= Key.A and <= Key.Z)
            {
                var letter = (char)((shift ? 'A' : 'a') + (key - Key.A));
                sequence = "\u001b" + letter;
            }
            else if (key is >= Key.D0 and <= Key.D9)
            {
                sequence = "\u001b" + (char)('0' + (key - Key.D0));
            }
            else if (key is Key.OemPeriod) sequence = "\u001b.";
            else if (key is Key.OemComma) sequence = "\u001b,";
        }
        if (sequence is null) return;
        anchor = caret = null;
        Send(sequence);
        e.Handled = true;
    }

    protected override void OnPreviewTextInput(TextCompositionEventArgs e)
    {
        base.OnPreviewTextInput(e);
        if (e.Handled || string.IsNullOrEmpty(e.Text)) return;
        // Control characters were sent by the key itself.
        var text = new string([.. e.Text.Where(c => c >= ' ' && c != '\u007f')]);
        if (text.Length == 0) return;
        anchor = caret = null;
        Send(text);
        e.Handled = true;
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        if (Emulator.FocusEvents) Input?.Invoke("\u001b[I"u8.ToArray());
        surface.InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        if (Emulator.FocusEvents) Input?.Invoke("\u001b[O"u8.ToArray());
        surface.InvalidateVisual();
    }

    // ----- Mouse -----

    private void ScrollBy(int lines)
    {
        var next = Math.Clamp(viewOffset + lines, 0, Emulator.ScrollbackCount);
        if (next == viewOffset) return;
        viewOffset = next;
        Refresh();
    }

    /// <summary>The cell under a point: its line as the emulator numbers it, and its column.</summary>
    private (int Line, int Col) CellAt(Point p, bool roundColumn)
    {
        var (cellWidth, cellHeight) = surface.CellSize;
        var x = (p.X - Surface.Inset) / cellWidth;
        var col = Math.Clamp(roundColumn ? (int)Math.Round(x) : (int)Math.Floor(x), 0, Emulator.Cols);
        var row = Math.Clamp((int)Math.Floor(p.Y / cellHeight), 0, Emulator.Rows - 1);
        return (row - viewOffset, col);
    }

    /// <summary>Tells the program about the mouse, when it has asked to be told and Shift is not held.</summary>
    private bool Report(int button, Point p, bool pressed, bool motion = false)
    {
        if (Emulator.MouseMode == 0 || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return false;
        var (line, col) = CellAt(p, roundColumn: false);
        var x = Math.Clamp(col, 0, Emulator.Cols - 1) + 1;
        var y = Math.Clamp(line + viewOffset, 0, Emulator.Rows - 1) + 1;
        var code = button + (motion ? 32 : 0);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) code += 8;
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) code += 16;
        if (Emulator.MouseSgr)
        {
            Input?.Invoke(Encoding.ASCII.GetBytes($"\u001b[<{code};{x};{y}{(pressed ? 'M' : 'm')}"));
        }
        else if (x <= 223 && y <= 223)
        {
            Input?.Invoke([0x1b, (byte)'[', (byte)'M', (byte)(32 + (pressed ? code : 3)), (byte)(32 + x), (byte)(32 + y)]);
        }
        return true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var lines = Math.Max(1, Math.Abs(e.Delta) / 40);
        var up = e.Delta > 0;
        e.Handled = true;
        if (Emulator.MouseMode != 0 && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            for (var i = 0; i < Math.Min(lines, 3); i++) Report(up ? 64 : 65, e.GetPosition(surface), pressed: true);
            return;
        }
        if (Emulator.AltScreen)
        {
            // A full-screen program has nothing to scroll back to: the wheel is its arrow keys.
            var key = up ? (Emulator.ApplicationCursor ? "\u001bOA" : "\u001b[A") : (Emulator.ApplicationCursor ? "\u001bOB" : "\u001b[B");
            Input?.Invoke(Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(key, Math.Min(lines, 5)))));
            return;
        }
        ScrollBy(up ? lines : -lines);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();
        Keyboard.Focus(this);
        var p = e.GetPosition(surface);
        if (Report(0, p, pressed: true))
        {
            e.Handled = true;
            return;
        }
        var cell = CellAt(p, roundColumn: true);
        if (e.ClickCount == 2)
        {
            SelectWord(CellAt(p, roundColumn: false));
        }
        else if (e.ClickCount >= 3)
        {
            anchor = (cell.Line, 0);
            caret = (cell.Line, Emulator.Cols);
        }
        else
        {
            anchor = caret = cell;
            selecting = true;
            CaptureMouse();
        }
        surface.InvalidateVisual();
        e.Handled = true;
    }

    private void SelectWord((int Line, int Col) at)
    {
        if (Emulator.Line(at.Line) is not { } line) return;
        static bool Part(Cell cell) => cell.Width == 0 || (cell.Rune > ' ' && !"\"'`()[]{}<>|;,".Contains((char)Math.Min(cell.Rune, 0xFFFF)));
        var col = Math.Clamp(at.Col, 0, line.Cells.Length - 1);
        if (!Part(line.Cells[col])) return;
        var start = col;
        var end = col + 1;
        while (start > 0 && Part(line.Cells[start - 1])) start--;
        while (end < line.Cells.Length && Part(line.Cells[end])) end++;
        anchor = (at.Line, start);
        caret = (at.Line, end);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (selecting)
        {
            var p = e.GetPosition(surface);
            caret = CellAt(p, roundColumn: true);
            // Dragging past the top or bottom brings more lines into view.
            if (p.Y < 0) ScrollBy(1);
            else if (p.Y > surface.ActualHeight) ScrollBy(-1);
            surface.InvalidateVisual();
        }
        else if (Emulator.MouseMode >= 1002 && e.LeftButton == MouseButtonState.Pressed)
        {
            Report(0, e.GetPosition(surface), pressed: true, motion: true);
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (selecting)
        {
            selecting = false;
            ReleaseMouseCapture();
            if (anchor == caret) anchor = caret = null;
            surface.InvalidateVisual();
        }
        else
        {
            Report(0, e.GetPosition(surface), pressed: false);
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if (Emulator.MouseMode != 0 && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) return;
        // With Ctrl, the pane's menu, as a right-click gives in every other pane.
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        // As in Windows' own console: with something selected a right-click copies it, otherwise it pastes.
        if (HasSelection) CopySelection(); else PasteClipboard();
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton == MouseButton.Middle)
        {
            PasteClipboard();
            e.Handled = true;
        }
    }

    // ----- Drawing -----

    /// <summary>The part that draws the cells.</summary>
    private sealed class Surface : FrameworkElement
    {
        public const double Inset = 6;

        private readonly TerminalView owner;
        private GlyphTypeface? regular, bold, italic, boldItalic;
        private double cellWidth, cellHeight, baseline;
        private bool measured;

        public Surface(TerminalView owner)
        {
            this.owner = owner;
            ClipToBounds = true;
        }

        public void ResetFont() => measured = false;

        public (double Width, double Height) CellSize
        {
            get
            {
                Measure();
                return (cellWidth, cellHeight);
            }
        }

        private GlyphTypeface? Glyphs(FontWeight weight, FontStyle style)
        {
            var face = new Typeface(owner.family, style, weight, FontStretches.Normal);
            return face.TryGetGlyphTypeface(out var found) ? found : null;
        }

        private void Measure()
        {
            if (measured) return;
            measured = true;
            regular = Glyphs(FontWeights.Normal, FontStyles.Normal);
            bold = Glyphs(FontWeights.Bold, FontStyles.Normal) ?? regular;
            italic = Glyphs(FontWeights.Normal, FontStyles.Italic) ?? regular;
            boldItalic = Glyphs(FontWeights.Bold, FontStyles.Italic) ?? bold;
            var size = owner.fontSize;
            var dip = Ui.PixelsPerDip(this);
            if (regular is not null && regular.CharacterToGlyphMap.TryGetValue('M', out var glyph))
            {
                cellWidth = regular.AdvanceWidths[glyph] * size;
                cellHeight = regular.Height * size;
                baseline = regular.Baseline * size;
            }
            else
            {
                var sample = new FormattedText("M", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    new Typeface(owner.family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, Brushes.Black, dip);
                cellWidth = sample.WidthIncludingTrailingWhitespace;
                cellHeight = sample.Height;
                baseline = sample.Baseline;
            }
            // Whole device pixels, so that the lines of a box meet.
            cellWidth = Math.Max(1, Math.Round(cellWidth * dip) / dip);
            cellHeight = Math.Max(1, Math.Ceiling(cellHeight * dip) / dip);
        }

        protected override HitTestResult HitTestCore(PointHitTestParameters hit) => new PointHitTestResult(this, hit.HitPoint);

        private Color Resolve(int value, Color normal) =>
            value < 0 ? normal
            : (value & Cell.Rgb) != 0 ? Color.FromRgb((byte)((value >> 16) & 0xff), (byte)((value >> 8) & 0xff), (byte)(value & 0xff))
            : owner.palette[value & 0xff];

        protected override void OnRender(DrawingContext dc)
        {
            var began = Stopwatch.GetTimestamp();
            Measure();
            var emulator = owner.Emulator;
            var dip = Ui.PixelsPerDip(this);
            dc.DrawRectangle(owner.background.Brush(), null, new Rect(RenderSize));
            var selection = owner.Ordered();
            var focused = owner.IsKeyboardFocusWithin;
            var indices = new List<ushort>(emulator.Cols);
            var advances = new List<double>(emulator.Cols);

            for (var row = 0; row < emulator.Rows; row++)
            {
                var index = row - owner.viewOffset;
                if (emulator.Line(index) is not { } line) continue;
                var y = row * cellHeight;
                var cells = line.Cells;
                var count = Math.Min(cells.Length, emulator.Cols);

                // Backgrounds, a run of one colour at a time.
                var x = 0;
                while (x < count)
                {
                    var cell = cells[x];
                    var back = Background(cell, index, x, selection);
                    var end = x + 1;
                    while (end < count && Background(cells[end], index, end, selection) == back) end++;
                    if (back != owner.background)
                    {
                        dc.DrawRectangle(back.Brush(), null, new Rect(Inset + x * cellWidth, y, (end - x) * cellWidth, cellHeight));
                    }
                    x = end;
                }

                // Text, a run of one colour and style at a time.
                x = 0;
                while (x < count)
                {
                    var cell = cells[x];
                    if (cell.Width == 0 || cell.Rune <= ' ' || (cell.Flags & Cell.Hidden) != 0)
                    {
                        x++;
                        continue;
                    }
                    var ink = Ink(cell);
                    var style = (byte)(cell.Flags & (Cell.Bold | Cell.Italic));
                    var face = style switch
                    {
                        Cell.Bold => bold,
                        Cell.Italic => italic,
                        Cell.Bold | Cell.Italic => boldItalic,
                        _ => regular,
                    };
                    indices.Clear();
                    advances.Clear();
                    var start = x;
                    while (x < count)
                    {
                        var next = cells[x];
                        if (next.Width == 0)
                        {
                            // The second half of a wide character: its room is added to the one before.
                            if (advances.Count > 0) advances[^1] += cellWidth;
                            x++;
                            continue;
                        }
                        if (next.Rune <= ' ' && next.Rune != 0)
                        {
                            // A space inside a run keeps the run going, when the font has one.
                            if (face is null || !face.CharacterToGlyphMap.TryGetValue(' ', out var space) || Ink(next) != ink
                                || (byte)(next.Flags & (Cell.Bold | Cell.Italic)) != style) break;
                            indices.Add(space);
                            advances.Add(cellWidth);
                            x++;
                            continue;
                        }
                        if (Ink(next) != ink || (byte)(next.Flags & (Cell.Bold | Cell.Italic)) != style || (next.Flags & Cell.Hidden) != 0) break;
                        if (face is null || next.Rune > 0xFFFF || !face.CharacterToGlyphMap.TryGetValue(next.Rune, out var glyph)) break;
                        indices.Add(glyph);
                        advances.Add(cellWidth);
                        x++;
                    }
                    if (indices.Count > 0 && face is not null)
                    {
                        var origin = new Point(Inset + start * cellWidth, y + baseline);
                        var run = new GlyphRun(face, 0, false, owner.fontSize, (float)dip, [.. indices], origin, [.. advances],
                            null, null, null, null, null, null);
                        dc.DrawGlyphRun(ink.Brush(), run);
                    }
                    if (indices.Count == 0 && x < count)
                    {
                        // The font has no picture for this character: Windows finds a font that does.
                        var odd = cells[x];
                        var text = new FormattedText(char.ConvertFromUtf32(odd.Rune), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                            new Typeface(owner.family, (odd.Flags & Cell.Italic) != 0 ? FontStyles.Italic : FontStyles.Normal,
                                (odd.Flags & Cell.Bold) != 0 ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
                            owner.fontSize, Ink(odd).Brush(), dip);
                        var room = cellWidth * Math.Max(1, (int)odd.Width);
                        dc.PushClip(new RectangleGeometry(new Rect(Inset + x * cellWidth, y, room, cellHeight)));
                        dc.DrawText(text, new Point(Inset + x * cellWidth + Math.Max(0, (room - text.Width) / 2), y + (cellHeight - text.Height) / 2));
                        dc.Pop();
                        x++;
                    }
                }

                // Underlines and strike-throughs.
                for (x = 0; x < count; x++)
                {
                    var cell = cells[x];
                    if ((cell.Flags & (Cell.Underline | Cell.Strike)) == 0) continue;
                    var brush = Ink(cell).Brush();
                    if ((cell.Flags & Cell.Underline) != 0)
                    {
                        dc.DrawRectangle(brush, null, new Rect(Inset + x * cellWidth, y + Math.Min(cellHeight - 1, baseline + 1.5), cellWidth, 1));
                    }
                    if ((cell.Flags & Cell.Strike) != 0)
                    {
                        dc.DrawRectangle(brush, null, new Rect(Inset + x * cellWidth, y + baseline * 0.62, cellWidth, 1));
                    }
                }
            }

            // The cursor: a block while the terminal has the keyboard, an outline while it does not.
            if (emulator.CursorVisible && owner.viewOffset == 0)
            {
                var at = new Rect(Inset + emulator.CursorX * cellWidth, emulator.CursorY * cellHeight, cellWidth, cellHeight);
                if (focused)
                {
                    dc.DrawRectangle(owner.cursorColor.Brush(), null, at);
                    var under = emulator.Line(emulator.CursorY)?.Cells is { } row && emulator.CursorX < row.Length ? row[emulator.CursorX] : default;
                    if (under.Rune > ' ' && under.Width != 0)
                    {
                        var text = new FormattedText(char.ConvertFromUtf32(under.Rune), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                            new Typeface(owner.family, FontStyles.Normal, (under.Flags & Cell.Bold) != 0 ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal),
                            owner.fontSize, owner.background.Brush(), dip);
                        dc.DrawText(text, new Point(at.X, at.Y + (cellHeight - text.Height) / 2));
                    }
                }
                else
                {
                    dc.DrawRectangle(null, owner.cursorColor.Pen(1), new Rect(at.X + 0.5, at.Y + 0.5, Math.Max(0, at.Width - 1), Math.Max(0, at.Height - 1)));
                }
            }
            TerminalStats.Drew(emulator.Rows, began);
        }

        private Color Ink(Cell cell)
        {
            var inverse = (cell.Flags & Cell.Inverse) != 0;
            var color = inverse ? Resolve(cell.Bg, owner.background) : Resolve(cell.Fg, owner.foreground);
            if ((cell.Flags & Cell.Dim) != 0) color = color.Mixed(inverse ? Resolve(cell.Fg, owner.foreground) : Resolve(cell.Bg, owner.background), 0.45);
            return color;
        }

        private Color Background(Cell cell, int line, int col, ((int Line, int Col) Start, (int Line, int Col) End)? selection)
        {
            if (selection is { } s)
            {
                var after = line > s.Start.Line || (line == s.Start.Line && col >= s.Start.Col);
                var before = line < s.End.Line || (line == s.End.Line && col < s.End.Col);
                if (after && before) return owner.selectionColor;
            }
            return (cell.Flags & Cell.Inverse) != 0 ? Resolve(cell.Fg, owner.foreground) : Resolve(cell.Bg, owner.background);
        }
    }
}
