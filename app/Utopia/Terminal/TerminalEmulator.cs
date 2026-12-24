using System.Text;

namespace Utopia.Terminal;

/// <summary>One character cell of a terminal's screen.</summary>
internal struct Cell
{
    /// <summary>The character, as a Unicode code point; 0 or 32 for nothing.</summary>
    public int Rune;
    /// <summary>-1 for the terminal's own colour, 0 to 255 for one of the palette, or <see cref="Rgb"/> with a colour in it.</summary>
    public int Fg;
    public int Bg;
    public byte Flags;
    /// <summary>1, or 2 for a wide character; the cell after a wide character is 0.</summary>
    public byte Width;

    public const int Rgb = 1 << 24;

    public const byte Bold = 1, Dim = 2, Italic = 4, Underline = 8, Inverse = 16, Hidden = 32, Strike = 64;

    public static Cell Blank(int bg = -1) => new() { Rune = ' ', Fg = -1, Bg = bg, Width = 1 };
}

internal sealed class TermLine(int cols, int bg = -1)
{
    public Cell[] Cells = MakeCells(cols, bg);
    /// <summary>The text ran on into the next line: the two are one line of the program's.</summary>
    public bool Wrapped;

    private static Cell[] MakeCells(int cols, int bg)
    {
        var cells = new Cell[cols];
        Array.Fill(cells, Cell.Blank(bg));
        return cells;
    }

    /// <summary>Makes the line blank again, to be used as a new one.</summary>
    public void Clear(int bg)
    {
        Array.Fill(Cells, Cell.Blank(bg));
        Wrapped = false;
    }

    public void Resize(int cols)
    {
        if (cols == Cells.Length) return;
        var next = new Cell[cols];
        Array.Fill(next, Cell.Blank());
        Array.Copy(Cells, next, Math.Min(cols, Cells.Length));
        // A wide character cut in half at the new edge is dropped.
        if (cols > 0 && cols < Cells.Length && next[cols - 1].Width == 2) next[cols - 1] = Cell.Blank(next[cols - 1].Bg);
        Cells = next;
    }
}

/// <summary>
/// What a program in a terminal sees: a screen of cells, a cursor, and the
/// escape sequences that move one and write on the other. It is the part of
/// a terminal that needs no window; <see cref="TerminalView"/> draws it.
/// It understands what xterm does, as far as shells, git, editors and
/// Claude Code use it.
/// </summary>
internal sealed class TerminalEmulator
{
    public const int MaxScrollback = 8000;

    public int Cols { get; private set; }
    public int Rows { get; private set; }

    private List<TermLine> screen;
    private List<TermLine>? saved;
    // The lines that scrolled off the top, the oldest at scrollbackStart: a
    // ring, so that a line is added and the oldest let go without any other
    // being moved. A flood of output adds a line for every line printed.
    private TermLine?[] scrollback = new TermLine?[256];
    private int scrollbackStart, scrollbackCount;

    public int CursorX { get; private set; }
    public int CursorY { get; private set; }
    public bool CursorVisible { get; private set; } = true;
    public bool AltScreen => saved is not null;
    public bool ApplicationCursor { get; private set; }
    public bool BracketedPaste { get; private set; }
    public bool FocusEvents { get; private set; }
    /// <summary>0, or 1000 (clicks), 1002 (and drags), 1003 (and every move).</summary>
    public int MouseMode { get; private set; }
    public bool MouseSgr { get; private set; }
    public string Title { get; private set; } = "";

    /// <summary>What the terminal answers to a question the program asked, to be written to the program.</summary>
    public Action<byte[]>? Reply;
    public Action<string>? TitleChanged;
    public Action? Bell;
    /// <summary>The colours the view draws its own text and background in, for a program that asks.</summary>
    public Func<bool, (byte R, byte G, byte B)>? DefaultColor;

    // The pen.
    private int fg = -1, bg = -1;
    private byte flags;
    private bool pendingWrap;
    private int scrollTop, scrollBottom;
    private bool originMode, autoWrap = true, insertMode;
    private (int X, int Y, int Fg, int Bg, byte Flags) savedCursor;
    private (int X, int Y, int Fg, int Bg, byte Flags) savedMain;
    private bool lineDrawing;
    private bool[] tabs = [];

    public TerminalEmulator(int cols, int rows)
    {
        Cols = Math.Max(2, cols);
        Rows = Math.Max(1, rows);
        screen = NewScreen();
        scrollBottom = Rows - 1;
        ResetTabs();
    }

    private List<TermLine> NewScreen()
    {
        var lines = new List<TermLine>(Rows);
        for (var i = 0; i < Rows; i++) lines.Add(new TermLine(Cols));
        return lines;
    }

    private void ResetTabs()
    {
        tabs = new bool[Cols];
        for (var i = 8; i < Cols; i += 8) tabs[i] = true;
    }

    // ----- What the view reads -----

    public int ScrollbackCount => AltScreen ? 0 : scrollbackCount;

    /// <summary>A line by its place: 0 to Rows-1 on the screen, negative for the lines that scrolled off the top.</summary>
    public TermLine? Line(int index)
    {
        if (index >= 0) return index < screen.Count ? screen[index] : null;
        var at = scrollbackCount + index;
        return !AltScreen && at >= 0 && at < scrollbackCount ? scrollback[(scrollbackStart + at) % scrollback.Length] : null;
    }

    /// <summary>The text between two places, each a line (as for <see cref="Line"/>) and a column, the end not included.</summary>
    public string TextBetween(int startLine, int startCol, int endLine, int endCol)
    {
        var text = new StringBuilder();
        for (var index = startLine; index <= endLine; index++)
        {
            if (Line(index) is not { } line) continue;
            var from = index == startLine ? Math.Clamp(startCol, 0, line.Cells.Length) : 0;
            var to = index == endLine ? Math.Clamp(endCol, 0, line.Cells.Length) : line.Cells.Length;
            var part = new StringBuilder();
            for (var x = from; x < to; x++)
            {
                var cell = line.Cells[x];
                if (cell.Width == 0) continue;
                part.Append(cell.Rune < 32 ? " " : char.ConvertFromUtf32(cell.Rune));
            }
            var whole = index != endLine || to == line.Cells.Length;
            var written = whole && !line.Wrapped ? part.ToString().TrimEnd(' ') : part.ToString();
            text.Append(written);
            if (index != endLine && !line.Wrapped) text.Append("\r\n");
        }
        return text.ToString();
    }

    // ----- Size -----

    public void Resize(int cols, int rows)
    {
        cols = Math.Max(2, cols);
        rows = Math.Max(1, rows);
        if (cols == Cols && rows == Rows) return;
        void Fit(List<TermLine> lines, bool main, ref int cursorY)
        {
            // Fewer rows: lines leave by the top (into the scrollback, for the
            // main screen) until the cursor's line fits; blank ones below it go first.
            while (lines.Count > rows)
            {
                var last = lines[^1];
                if (lines.Count - 1 > cursorY && last.Cells.All(cell => cell.Rune is 0 or ' ' && cell.Bg == -1))
                {
                    lines.RemoveAt(lines.Count - 1);
                    continue;
                }
                if (main) Push(lines[0]);
                lines.RemoveAt(0);
                cursorY = Math.Max(0, cursorY - 1);
            }
            while (lines.Count < rows) lines.Add(new TermLine(cols));
            foreach (var line in lines) line.Resize(cols);
        }
        var y = CursorY;
        if (saved is not null)
        {
            var mainY = savedMain.Y;
            Fit(saved, main: true, ref mainY);
            savedMain.Y = Math.Min(mainY, rows - 1);
            savedMain.X = Math.Min(savedMain.X, cols - 1);
            Fit(screen, main: false, ref y);
        }
        else
        {
            Fit(screen, main: true, ref y);
        }
        Cols = cols;
        Rows = rows;
        CursorY = Math.Min(y, rows - 1);
        CursorX = Math.Min(CursorX, cols - 1);
        scrollTop = 0;
        scrollBottom = rows - 1;
        pendingWrap = false;
        ResetTabs();
    }

    /// <summary>
    /// Keeps a line that left the top of the screen, to scroll back to. When
    /// there are as many as are kept, the oldest gives up its place and is
    /// handed back, for whoever needs a line to use again.
    /// </summary>
    private TermLine? Push(TermLine line)
    {
        if (scrollbackCount == scrollback.Length && scrollback.Length < MaxScrollback)
        {
            // Room for more: the ring is laid out again from its oldest line.
            var larger = new TermLine?[Math.Min(MaxScrollback, scrollback.Length * 2)];
            for (var i = 0; i < scrollbackCount; i++) larger[i] = scrollback[(scrollbackStart + i) % scrollback.Length];
            scrollback = larger;
            scrollbackStart = 0;
        }
        if (scrollbackCount < scrollback.Length)
        {
            scrollback[(scrollbackStart + scrollbackCount) % scrollback.Length] = line;
            scrollbackCount++;
            return null;
        }
        var oldest = scrollback[scrollbackStart];
        scrollback[scrollbackStart] = line;
        scrollbackStart = (scrollbackStart + 1) % scrollback.Length;
        return oldest;
    }

    private void ForgetScrollback()
    {
        Array.Clear(scrollback);
        scrollbackStart = scrollbackCount = 0;
    }

    /// <summary>
    /// A blank line for the screen: one that has just left it for good, made
    /// blank again, when there is one of the right width, and else a new one.
    /// A program that prints without end then makes no new lines at all.
    /// </summary>
    private TermLine Fresh(TermLine? spare)
    {
        if (spare is null || spare.Cells.Length != Cols) return new TermLine(Cols, bg);
        spare.Clear(bg);
        return spare;
    }

    // ----- Reading what the program writes -----

    private enum State { Ground, Escape, EscapeIntermediate, Csi, Osc, OscEscape, String, StringEscape, Charset }

    private State state = State.Ground;
    private readonly List<int> parameters = [];
    private int parameter = -1;
    private char prefix;
    private char intermediate;
    private readonly StringBuilder osc = new();
    private readonly List<byte> oscBytes = [];
    private char charsetSlot;

    // UTF-8, which may arrive cut anywhere.
    private int utf8Need;
    private int utf8Rune;

    /// <summary>Takes what the program wrote and changes the screen accordingly.</summary>
    public void Feed(ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            if (state is State.Osc or State.OscEscape)
            {
                FeedOsc(b);
                continue;
            }
            if (utf8Need > 0)
            {
                if ((b & 0xC0) == 0x80)
                {
                    utf8Rune = (utf8Rune << 6) | (b & 0x3F);
                    if (--utf8Need == 0) Rune(utf8Rune);
                    continue;
                }
                // Not a continuation: what came before was cut short.
                utf8Need = 0;
                Rune(0xFFFD);
            }
            if (b < 0x80) Rune(b);
            else if ((b & 0xE0) == 0xC0) { utf8Rune = b & 0x1F; utf8Need = 1; }
            else if ((b & 0xF0) == 0xE0) { utf8Rune = b & 0x0F; utf8Need = 2; }
            else if ((b & 0xF8) == 0xF0) { utf8Rune = b & 0x07; utf8Need = 3; }
            else Rune(0xFFFD);
        }
    }

    private void FeedOsc(byte b)
    {
        if (state == State.OscEscape)
        {
            state = State.Ground;
            if (b == '\\') FinishOsc();
            else
            {
                // An escape that was not the end of the string starts something new.
                FinishOsc();
                state = State.Escape;
                Rune(b);
            }
            return;
        }
        switch (b)
        {
            case 0x07:
                state = State.Ground;
                FinishOsc();
                break;
            case 0x1B:
                state = State.OscEscape;
                break;
            case 0x18 or 0x1A:
                state = State.Ground;
                oscBytes.Clear();
                break;
            default:
                if (oscBytes.Count < 8192) oscBytes.Add(b);
                break;
        }
    }

    private void Rune(int rune)
    {
        switch (state)
        {
            case State.Ground:
                if (rune < 0x20 || rune == 0x7F) Control(rune); else Print(rune);
                break;
            case State.Escape:
                Escape(rune);
                break;
            case State.EscapeIntermediate:
                // ESC # 8 and the like: one more character, then done.
                if (intermediate == '#' && rune == '8') FillWithE();
                state = State.Ground;
                break;
            case State.Charset:
                if (charsetSlot == '(') lineDrawing = rune == '0';
                state = State.Ground;
                break;
            case State.Csi:
                Csi(rune);
                break;
            case State.String:
                if (rune == 0x1B) state = State.StringEscape;
                else if (rune is 0x07 or 0x18 or 0x1A) state = State.Ground;
                break;
            case State.StringEscape:
                state = rune == '\\' ? State.Ground : State.String;
                if (rune == 0x1B) state = State.StringEscape;
                break;
        }
    }

    private void Control(int c)
    {
        switch (c)
        {
            case 0x07: Bell?.Invoke(); break;
            case 0x08:
                if (CursorX > 0) CursorX--;
                pendingWrap = false;
                break;
            case 0x09: Tab(1); break;
            case 0x0A or 0x0B or 0x0C: LineFeed(); break;
            case 0x0D:
                CursorX = 0;
                pendingWrap = false;
                break;
            case 0x0E: lineDrawing = true; break;
            case 0x0F: lineDrawing = false; break;
            case 0x1B: state = State.Escape; break;
        }
    }

    private void Escape(int c)
    {
        state = State.Ground;
        switch (c)
        {
            case '[':
                state = State.Csi;
                parameters.Clear();
                parameter = -1;
                prefix = '\0';
                intermediate = '\0';
                break;
            case ']':
                state = State.Osc;
                oscBytes.Clear();
                break;
            case 'P' or 'X' or '^' or '_':
                state = State.String;
                break;
            case '(' or ')' or '*' or '+':
                charsetSlot = (char)c;
                state = State.Charset;
                break;
            case '#' or ' ' or '%':
                intermediate = (char)c;
                state = State.EscapeIntermediate;
                break;
            case '7': SaveCursor(); break;
            case '8': RestoreCursor(); break;
            case 'D': LineFeed(); break;
            case 'E':
                CursorX = 0;
                LineFeed();
                break;
            case 'H':
                if (CursorX < Cols) tabs[CursorX] = true;
                break;
            case 'M': ReverseIndex(); break;
            case 'c': Reset(); break;
            case '=' or '>': break;
            case 0x1B: state = State.Escape; break;
            default:
                if (c < 0x20) Control(c);
                break;
        }
    }

    private void Csi(int c)
    {
        if (c is >= '0' and <= '9')
        {
            parameter = Math.Min((parameter < 0 ? 0 : parameter) * 10 + (c - '0'), 99999);
            return;
        }
        if (c is ';' or ':')
        {
            parameters.Add(parameter);
            parameter = -1;
            return;
        }
        if (c is '?' or '>' or '<' or '=')
        {
            prefix = (char)c;
            return;
        }
        if (c is >= 0x20 and <= 0x2F)
        {
            intermediate = (char)c;
            return;
        }
        if (c < 0x20)
        {
            // A control character in the middle of a sequence is carried out and the sequence goes on.
            if (c == 0x1B) state = State.Escape; else Control(c);
            return;
        }
        parameters.Add(parameter);
        state = State.Ground;
        if (c is >= 0x40 and <= 0x7E) Dispatch((char)c);
    }

    /// <summary>A parameter, or what it is when it was left out.</summary>
    private int P(int index, int missing) => index < parameters.Count && parameters[index] >= 0 ? parameters[index] : missing;

    /// <summary>A count, which is never less than one.</summary>
    private int N(int index = 0) => Math.Max(1, P(index, 1));

    private void Dispatch(char final)
    {
        if (prefix == '?')
        {
            if (final is 'h' or 'l')
            {
                foreach (var mode in parameters.Where(mode => mode >= 0)) PrivateMode(mode, final == 'h');
            }
            else if (final == 'n' && P(0, 0) == 6)
            {
                Send($"\u001b[?{CursorY + 1};{CursorX + 1}R");
            }
            else if (final == 'p' && intermediate == '$')
            {
                // Asked whether a mode is known: say what is set, and "not known" for the rest.
                var mode = P(0, 0);
                var value = mode switch
                {
                    1 => ApplicationCursor ? 1 : 2,
                    25 => CursorVisible ? 1 : 2,
                    1004 => FocusEvents ? 1 : 2,
                    2004 => BracketedPaste ? 1 : 2,
                    1049 => AltScreen ? 1 : 2,
                    _ => 0,
                };
                Send($"\u001b[?{mode};{value}$y");
            }
            return;
        }
        if (prefix == '>')
        {
            if (final == 'c') Send("\u001b[>0;10;1c");
            return;
        }
        if (prefix != '\0') return;
        if (intermediate == '!' && final == 'p')
        {
            SoftReset();
            return;
        }
        if (intermediate != '\0') return;
        switch (final)
        {
            case 'A': Move(CursorX, CursorY - N(), clampToRegion: true); break;
            case 'B' or 'e': Move(CursorX, CursorY + N(), clampToRegion: true); break;
            case 'C' or 'a': Move(CursorX + N(), CursorY); break;
            case 'D': Move(CursorX - N(), CursorY); break;
            case 'E': Move(0, CursorY + N(), clampToRegion: true); break;
            case 'F': Move(0, CursorY - N(), clampToRegion: true); break;
            case 'G' or '`': Move(N() - 1, CursorY); break;
            case 'd': Move(CursorX, Origin + N() - 1); break;
            case 'H' or 'f': Move(N(1) - 1, Origin + N(0) - 1); break;
            case 'I': Tab(N()); break;
            case 'Z': Tab(-N()); break;
            case 'J': EraseDisplay(P(0, 0)); break;
            case 'K': EraseLine(P(0, 0)); break;
            case 'L': InsertLines(N()); break;
            case 'M': DeleteLines(N()); break;
            case 'P': DeleteChars(N()); break;
            case '@': InsertChars(N()); break;
            case 'X': EraseChars(N()); break;
            case 'S': ScrollUp(N()); break;
            case 'T': ScrollDown(N()); break;
            case 'b': Repeat(N()); break;
            case 'm': Sgr(); break;
            case 'r':
                var top = N(0) - 1;
                var bottom = P(1, Rows) - 1;
                if (top < bottom && bottom < Rows)
                {
                    scrollTop = top;
                    scrollBottom = bottom;
                }
                else
                {
                    scrollTop = 0;
                    scrollBottom = Rows - 1;
                }
                Move(0, Origin);
                break;
            case 's': SaveCursor(); break;
            case 'u': RestoreCursor(); break;
            case 'h' or 'l':
                foreach (var mode in parameters)
                {
                    if (mode == 4) insertMode = final == 'h';
                }
                break;
            case 'n':
                if (P(0, 0) == 5) Send("\u001b[0n");
                else if (P(0, 0) == 6) Send($"\u001b[{CursorY - Origin + 1};{CursorX + 1}R");
                break;
            case 'c':
                // What kind of terminal this is: a VT200 with the usual extras, and no pictures.
                if (P(0, 0) == 0) Send("\u001b[?62;6;7;21;22;28;32c");
                break;
            case 'g':
                if (P(0, 0) == 0 && CursorX < Cols) tabs[CursorX] = false;
                else if (P(0, 0) == 3) Array.Clear(tabs);
                break;
            case 't':
                // Asked for the size in cells.
                if (P(0, 0) == 18) Send($"\u001b[8;{Rows};{Cols}t");
                break;
        }
    }

    private int Origin => originMode ? scrollTop : 0;

    private void Send(string text) => Reply?.Invoke(Encoding.ASCII.GetBytes(text));

    private void PrivateMode(int mode, bool on)
    {
        switch (mode)
        {
            case 1: ApplicationCursor = on; break;
            case 6:
                originMode = on;
                Move(0, Origin);
                break;
            case 7: autoWrap = on; break;
            case 25: CursorVisible = on; break;
            case 47 or 1047: SwitchScreen(on, saveCursor: false); break;
            case 1048:
                if (on) SaveCursor(); else RestoreCursor();
                break;
            case 1049: SwitchScreen(on, saveCursor: true); break;
            case 1000 or 1002 or 1003: MouseMode = on ? mode : 0; break;
            case 1004: FocusEvents = on; break;
            case 1006: MouseSgr = on; break;
            case 2004: BracketedPaste = on; break;
        }
    }

    private void SwitchScreen(bool alternate, bool saveCursor)
    {
        if (alternate == AltScreen) return;
        if (alternate)
        {
            savedMain = (CursorX, CursorY, fg, bg, flags);
            saved = screen;
            screen = NewScreen();
            if (!saveCursor) (CursorX, CursorY) = (savedMain.X, savedMain.Y);
        }
        else
        {
            screen = saved!;
            saved = null;
            if (saveCursor) (CursorX, CursorY, fg, bg, flags) = savedMain;
            CursorX = Math.Min(CursorX, Cols - 1);
            CursorY = Math.Min(CursorY, Rows - 1);
        }
        scrollTop = 0;
        scrollBottom = Rows - 1;
        pendingWrap = false;
    }

    private void SaveCursor() => savedCursor = (CursorX, CursorY, fg, bg, flags);

    private void RestoreCursor()
    {
        (CursorX, CursorY, fg, bg, flags) = savedCursor;
        CursorX = Math.Clamp(CursorX, 0, Cols - 1);
        CursorY = Math.Clamp(CursorY, 0, Rows - 1);
        pendingWrap = false;
    }

    private void SoftReset()
    {
        fg = bg = -1;
        flags = 0;
        originMode = false;
        autoWrap = true;
        insertMode = false;
        CursorVisible = true;
        scrollTop = 0;
        scrollBottom = Rows - 1;
        lineDrawing = false;
        pendingWrap = false;
    }

    private void Reset()
    {
        SoftReset();
        if (saved is not null)
        {
            screen = saved;
            saved = null;
        }
        screen = NewScreen();
        ForgetScrollback();
        CursorX = CursorY = 0;
        ApplicationCursor = BracketedPaste = FocusEvents = MouseSgr = false;
        MouseMode = 0;
        ResetTabs();
    }

    // ----- The cursor -----

    private void Move(int x, int y, bool clampToRegion = false)
    {
        CursorX = Math.Clamp(x, 0, Cols - 1);
        var top = originMode || (clampToRegion && CursorY >= scrollTop && CursorY <= scrollBottom) ? scrollTop : 0;
        var bottom = originMode || (clampToRegion && CursorY >= scrollTop && CursorY <= scrollBottom) ? scrollBottom : Rows - 1;
        CursorY = Math.Clamp(y, top, bottom);
        pendingWrap = false;
    }

    private void Tab(int count)
    {
        pendingWrap = false;
        var step = Math.Sign(count);
        for (var i = 0; i < Math.Abs(count); i++)
        {
            var x = CursorX + step;
            while (x > 0 && x < Cols - 1 && !tabs[x]) x += step;
            CursorX = Math.Clamp(x, 0, Cols - 1);
        }
    }

    private void LineFeed()
    {
        pendingWrap = false;
        if (CursorY == scrollBottom) ScrollUp(1);
        else if (CursorY < Rows - 1) CursorY++;
    }

    private void ReverseIndex()
    {
        pendingWrap = false;
        if (CursorY == scrollTop) ScrollDown(1);
        else if (CursorY > 0) CursorY--;
    }

    // ----- Writing -----

    private static readonly string LineDrawing = "◆▒␉␌␍␊°±␤␋┘┐┌└┼⎺⎻─⎼⎽├┤┴┬│≤≥π≠£·";

    private int lastRune = ' ';

    private void Print(int rune)
    {
        if (lineDrawing && rune is >= 0x60 and <= 0x7E) rune = LineDrawing[rune - 0x60];
        var width = Widths.Of(rune);
        // What joins the character before it (an accent, a joiner) has no cell of its own here.
        if (width == 0) return;
        lastRune = rune;
        if (pendingWrap && autoWrap)
        {
            screen[CursorY].Wrapped = true;
            CursorX = 0;
            LineFeed();
        }
        pendingWrap = false;
        if (width == 2 && CursorX == Cols - 1)
        {
            if (autoWrap)
            {
                screen[CursorY].Wrapped = true;
                CursorX = 0;
                LineFeed();
            }
            else
            {
                return;
            }
        }
        var line = screen[CursorY];
        if (insertMode) InsertChars(width);
        // Writing over half of a wide character blanks its other half.
        if (line.Cells[CursorX].Width == 0 && CursorX > 0) line.Cells[CursorX - 1] = Cell.Blank(line.Cells[CursorX - 1].Bg);
        if (line.Cells[CursorX].Width == 2 && CursorX + 1 < Cols) line.Cells[CursorX + 1] = Cell.Blank(line.Cells[CursorX + 1].Bg);
        line.Cells[CursorX] = new Cell { Rune = rune, Fg = fg, Bg = bg, Flags = flags, Width = (byte)width };
        if (width == 2 && CursorX + 1 < Cols)
        {
            if (line.Cells[CursorX + 1].Width == 2 && CursorX + 2 < Cols) line.Cells[CursorX + 2] = Cell.Blank(bg);
            line.Cells[CursorX + 1] = new Cell { Rune = 0, Fg = fg, Bg = bg, Flags = flags, Width = 0 };
        }
        if (CursorX + width >= Cols)
        {
            CursorX = Cols - 1;
            pendingWrap = true;
        }
        else
        {
            CursorX += width;
        }
    }

    private void Repeat(int count)
    {
        for (var i = 0; i < Math.Min(count, Cols * Rows); i++) Print(lastRune);
    }

    private void FillWithE()
    {
        foreach (var line in screen)
        {
            for (var x = 0; x < Cols; x++) line.Cells[x] = new Cell { Rune = 'E', Fg = -1, Bg = -1, Width = 1 };
        }
    }

    // ----- Erasing, inserting, scrolling -----

    private void Blank(TermLine line, int from, int to)
    {
        for (var x = Math.Max(0, from); x < Math.Min(Cols, to); x++) line.Cells[x] = Cell.Blank(bg);
    }

    private void EraseLine(int mode)
    {
        pendingWrap = false;
        var line = screen[CursorY];
        switch (mode)
        {
            case 0:
                Blank(line, CursorX, Cols);
                line.Wrapped = false;
                break;
            case 1: Blank(line, 0, CursorX + 1); break;
            case 2:
                Blank(line, 0, Cols);
                line.Wrapped = false;
                break;
        }
    }

    private void EraseDisplay(int mode)
    {
        pendingWrap = false;
        switch (mode)
        {
            case 0:
                EraseLine(0);
                for (var y = CursorY + 1; y < Rows; y++) ClearLine(y);
                break;
            case 1:
                EraseLine(1);
                for (var y = 0; y < CursorY; y++) ClearLine(y);
                break;
            case 2:
                for (var y = 0; y < Rows; y++) ClearLine(y);
                break;
            case 3:
                ForgetScrollback();
                break;
        }
    }

    private void ClearLine(int y)
    {
        Blank(screen[y], 0, Cols);
        screen[y].Wrapped = false;
    }

    private void EraseChars(int count)
    {
        pendingWrap = false;
        Blank(screen[CursorY], CursorX, CursorX + count);
    }

    private void DeleteChars(int count)
    {
        pendingWrap = false;
        var cells = screen[CursorY].Cells;
        count = Math.Min(count, Cols - CursorX);
        Array.Copy(cells, CursorX + count, cells, CursorX, Cols - CursorX - count);
        Blank(screen[CursorY], Cols - count, Cols);
    }

    private void InsertChars(int count)
    {
        pendingWrap = false;
        var cells = screen[CursorY].Cells;
        count = Math.Min(count, Cols - CursorX);
        Array.Copy(cells, CursorX, cells, CursorX + count, Cols - CursorX - count);
        Blank(screen[CursorY], CursorX, CursorX + count);
    }

    private void ScrollUp(int count)
    {
        count = Math.Min(count, scrollBottom - scrollTop + 1);
        for (var i = 0; i < count; i++)
        {
            var gone = screen[scrollTop];
            screen.RemoveAt(scrollTop);
            // Only what leaves the top of the whole main screen is kept to scroll back to.
            var spare = scrollTop == 0 && !AltScreen ? Push(gone) : gone;
            screen.Insert(scrollBottom, Fresh(spare));
        }
    }

    private void ScrollDown(int count)
    {
        count = Math.Min(count, scrollBottom - scrollTop + 1);
        for (var i = 0; i < count; i++)
        {
            var gone = screen[scrollBottom];
            screen.RemoveAt(scrollBottom);
            screen.Insert(scrollTop, Fresh(gone));
        }
    }

    private void InsertLines(int count)
    {
        if (CursorY < scrollTop || CursorY > scrollBottom) return;
        pendingWrap = false;
        count = Math.Min(count, scrollBottom - CursorY + 1);
        for (var i = 0; i < count; i++)
        {
            screen.RemoveAt(scrollBottom);
            screen.Insert(CursorY, new TermLine(Cols, bg));
        }
        CursorX = 0;
    }

    private void DeleteLines(int count)
    {
        if (CursorY < scrollTop || CursorY > scrollBottom) return;
        pendingWrap = false;
        count = Math.Min(count, scrollBottom - CursorY + 1);
        for (var i = 0; i < count; i++)
        {
            screen.RemoveAt(CursorY);
            screen.Insert(scrollBottom, new TermLine(Cols, bg));
        }
        CursorX = 0;
    }

    // ----- Colours and styles -----

    private void Sgr()
    {
        for (var i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i] < 0 ? 0 : parameters[i];
            switch (p)
            {
                case 0: fg = bg = -1; flags = 0; break;
                case 1: flags |= Cell.Bold; break;
                case 2: flags |= Cell.Dim; break;
                case 3: flags |= Cell.Italic; break;
                case 4 or 21: flags |= Cell.Underline; break;
                case 7: flags |= Cell.Inverse; break;
                case 8: flags |= Cell.Hidden; break;
                case 9: flags |= Cell.Strike; break;
                case 22: flags &= unchecked((byte)~(Cell.Bold | Cell.Dim)); break;
                case 23: flags &= unchecked((byte)~Cell.Italic); break;
                case 24: flags &= unchecked((byte)~Cell.Underline); break;
                case 27: flags &= unchecked((byte)~Cell.Inverse); break;
                case 28: flags &= unchecked((byte)~Cell.Hidden); break;
                case 29: flags &= unchecked((byte)~Cell.Strike); break;
                case >= 30 and <= 37: fg = p - 30; break;
                case 38: fg = Extended(ref i, fg); break;
                case 39: fg = -1; break;
                case >= 40 and <= 47: bg = p - 40; break;
                case 48: bg = Extended(ref i, bg); break;
                case 49: bg = -1; break;
                case >= 90 and <= 97: fg = p - 90 + 8; break;
                case >= 100 and <= 107: bg = p - 100 + 8; break;
            }
        }
    }

    /// <summary>The colour after 38 or 48: "5;n" for one of the palette, "2;r;g;b" for any.</summary>
    private int Extended(ref int i, int current)
    {
        if (i + 1 >= parameters.Count) return current;
        var kind = parameters[i + 1];
        if (kind == 5 && i + 2 < parameters.Count)
        {
            var index = parameters[i + 2];
            i += 2;
            return index is >= 0 and <= 255 ? index : current;
        }
        if (kind == 2)
        {
            // Written with colons there is a place for a colour space before the three numbers; it is empty.
            var start = i + 2;
            if (parameters.Count - start >= 4 && parameters[start] < 0) start++;
            if (start + 2 < parameters.Count)
            {
                int Part(int value) => Math.Clamp(value < 0 ? 0 : value, 0, 255);
                var color = Cell.Rgb | (Part(parameters[start]) << 16) | (Part(parameters[start + 1]) << 8) | Part(parameters[start + 2]);
                i = start + 2;
                return color;
            }
        }
        i = parameters.Count;
        return current;
    }

    // ----- Titles and questions about colours -----

    private void FinishOsc()
    {
        var text = Encoding.UTF8.GetString([.. oscBytes]);
        oscBytes.Clear();
        var semicolon = text.IndexOf(';');
        var code = semicolon < 0 ? text : text[..semicolon];
        var rest = semicolon < 0 ? "" : text[(semicolon + 1)..];
        switch (code)
        {
            case "0" or "2":
                Title = rest;
                TitleChanged?.Invoke(rest);
                break;
            case "10" or "11":
                if (rest == "?" && DefaultColor is not null)
                {
                    var (r, g, b) = DefaultColor(code == "11");
                    Send($"\u001b]{code};rgb:{r:x2}{r:x2}/{g:x2}{g:x2}/{b:x2}{b:x2}\u001b\\");
                }
                break;
        }
    }
}

/// <summary>How many cells a character takes.</summary>
internal static class Widths
{
    public static int Of(int rune)
    {
        if (rune < 0x300) return 1;
        // Marks that join the character before them.
        if (rune is (>= 0x300 and <= 0x36F) or (>= 0x1AB0 and <= 0x1AFF) or (>= 0x1DC0 and <= 0x1DFF) or (>= 0x20D0 and <= 0x20FF)
            or (>= 0xFE00 and <= 0xFE0F) or (>= 0xFE20 and <= 0xFE2F) or 0x200B or 0x200C or 0x200D or 0x2060 or 0xFEFF
            or (>= 0xE0100 and <= 0xE01EF) or (>= 0x1F3FB and <= 0x1F3FF))
        {
            return 0;
        }
        // East Asian wide and full-width characters, and emoji.
        if (rune is (>= 0x1100 and <= 0x115F) or (>= 0x2E80 and <= 0x303E) or (>= 0x3041 and <= 0x33FF) or (>= 0x3400 and <= 0x4DBF)
            or (>= 0x4E00 and <= 0x9FFF) or (>= 0xA000 and <= 0xA4CF) or (>= 0xAC00 and <= 0xD7A3) or (>= 0xF900 and <= 0xFAFF)
            or (>= 0xFE30 and <= 0xFE4F) or (>= 0xFF00 and <= 0xFF60) or (>= 0xFFE0 and <= 0xFFE6)
            or (>= 0x1F300 and <= 0x1F64F) or (>= 0x1F680 and <= 0x1F6FF) or (>= 0x1F900 and <= 0x1F9FF) or (>= 0x1FA70 and <= 0x1FAFF)
            or (>= 0x20000 and <= 0x3FFFD))
        {
            return 2;
        }
        return 1;
    }
}
