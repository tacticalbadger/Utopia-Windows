using System.Text;
using System.Windows.Input;
using Utopia.Terminal;

namespace Utopia.Tests;

/// <summary>The app's own logic that needs no window: the dock's model, paths, shortcuts, snippets and edits.</summary>
public class AppLogicTests
{
    // ----- The dock -----

    [Fact]
    public void TheStandardArrangementHasTheMacsPanes()
    {
        var layout = new DockLayout(DockLayout.Standard(isRepo: true));
        Assert.Equal(
            [PaneKind.Explorer, PaneKind.Search, PaneKind.SourceControl, PaneKind.GitGraph, PaneKind.Terminal, PaneKind.Claude],
            layout.AllTabs.Select(tab => tab.Kind));
        Assert.Equal(4, layout.Groups.Count);
        Assert.DoesNotContain(new DockLayout(DockLayout.Standard(isRepo: false)).AllTabs, tab => tab.Kind == PaneKind.GitGraph);
    }

    [Fact]
    public void AFileOpensInTheEditorHomeAndAnEmptyGroupThatIsNotItGoes()
    {
        var layout = new DockLayout(DockLayout.Standard(isRepo: true));
        var home = layout.EditorHome();
        Assert.Contains(PaneRef.Tool(PaneKind.GitGraph), home.Tabs);
        var file = PaneRef.Editor(@"C:\work\a.rs");
        layout.Add(file, home);
        Assert.Equal(home.Id, layout.GroupContaining(file)?.Id);
        Assert.Equal(file, home.ActiveTab);

        // Removing the only pane of a group removes the group; the editor home stays even when empty.
        layout.Remove(PaneRef.Tool(PaneKind.Claude));
        Assert.Equal(3, layout.Groups.Count);
        layout.Remove(file);
        layout.Remove(PaneRef.Tool(PaneKind.GitGraph));
        Assert.Equal(3, layout.Groups.Count);
        Assert.Empty(layout.EditorHome().Tabs);
    }

    [Fact]
    public void APaneMovesSplitsAndDocksWithoutBeingLostOrDoubled()
    {
        var layout = new DockLayout(DockLayout.Standard(isRepo: true));
        var search = PaneRef.Tool(PaneKind.Search);
        var before = layout.AllTabs.Count;

        var home = layout.EditorHome();
        layout.Move(search, home.Id);
        Assert.Equal(home.Id, layout.GroupContaining(search)?.Id);
        Assert.Equal(before, layout.AllTabs.Count);

        layout.Split(home.Id, DockEdge.Right, search);
        Assert.NotEqual(home.Id, layout.GroupContaining(search)?.Id);
        Assert.Equal(before, layout.AllTabs.Count);
        Assert.Equal(5, layout.Groups.Count);

        layout.DockAtRoot(DockEdge.Bottom, search);
        Assert.True(layout.Root.IsSplit && layout.Root.Vertical);
        Assert.Equal(search, layout.Root.Children[^1].Tabs.Single());
        Assert.Equal(before, layout.AllTabs.Count);
        Assert.Equal(before, layout.AllTabs.Distinct().Count());
    }

    [Fact]
    public void AnArrangementIsReadBackAsItWasSaved()
    {
        var layout = new DockLayout(DockLayout.Standard(isRepo: true));
        layout.Add(PaneRef.Editor(@"C:\work\a.rs"), layout.EditorHome());
        var saved = JsonSerializer.Serialize(layout.Root, AppState.JsonFormat);
        var read = new DockLayout(JsonSerializer.Deserialize<DockNode>(saved, AppState.JsonFormat)!);
        Assert.Equal(layout.AllTabs, read.AllTabs);
        Assert.Equal(layout.Groups.Select(group => group.Id), read.Groups.Select(group => group.Id));
        Assert.Equal(saved, JsonSerializer.Serialize(read.Root, AppState.JsonFormat));
    }

    [Fact]
    public void PaneKindsHaveTheNamesTheMacSaves()
    {
        Assert.Equal("sourceControl", PaneKind.SourceControl.RawValue());
        Assert.Equal("gitGraph", PaneKind.GitGraph.RawValue());
        Assert.Equal("remoteClaude", PaneKind.RemoteClaude.RawValue());
        foreach (var kind in Enum.GetValues<PaneKind>()) Assert.Equal(kind, PaneKinds.Parse(kind.RawValue()));
        Assert.Null(PaneKinds.Parse("nothing"));
        Assert.Null(PaneKinds.Parse("7"));
    }

    // ----- Paths -----

    [Fact]
    public void APathHasOneSpelling()
    {
        Assert.Equal(@"C:\Work\App", Paths.Canonical(@"c:\Work\App\"));
        Assert.Equal(@"C:\Work\App", Paths.Canonical("c:/Work/App"));
        Assert.Equal(@"C:\Work\b.txt", Paths.Canonical(@"C:\Work\App\..\b.txt"));
        Assert.Equal(@"C:\", Paths.Canonical(@"c:\"));
        Assert.Equal(AppPaths.Home, Paths.Canonical("~"));
        Assert.Equal(Path.Combine(AppPaths.Home, "Code"), Paths.Canonical("~/Code"));
    }

    [Fact]
    public void PathsInsideAFolderAreWrittenRelativeWithSlashes()
    {
        Assert.True(Paths.IsInside(@"C:\Work\App\src\a.rs", @"C:\Work\App"));
        Assert.True(Paths.IsInside(@"c:\work\app\src\a.rs", @"C:\Work\App"));
        Assert.False(Paths.IsInside(@"C:\Work\Apple\a.rs", @"C:\Work\App"));
        Assert.False(Paths.IsInside(@"C:\Work\App", @"C:\Work\App"));
        Assert.Equal("src/a.rs", Paths.Relative(@"C:\Work\App\src\a.rs", @"C:\Work\App"));
        Assert.Equal("", Paths.Relative(@"C:\Work\App", @"C:\Work\App"));
        Assert.Equal(@"D:\x", Paths.Relative(@"D:\x", @"C:\Work\App"));
        Assert.Equal("a.rs", Paths.Name(@"C:\Work\App\src\a.rs"));
        Assert.Equal("port", Paths.Name("/Users/someone/Code/port/"));
        Assert.Equal(@"C:\Work\App\src", Paths.Parent(@"C:\Work\App\src\a.rs"));
    }

    [Fact]
    public void AFilesAddressIsWrittenAsVsCodeWritesIt()
    {
        var uri = Paths.ToUri(@"C:\Work\My App\a#b.rs");
        Assert.Equal("file:///c%3A/Work/My%20App/a%23b.rs", uri);
        Assert.Equal(@"C:\Work\My App\a#b.rs", Paths.FromUri(uri));
        Assert.Equal(@"C:\Work\a.rs", Paths.FromUri("file:///C:/Work/a.rs"));
        Assert.Null(Paths.FromUri("https://example.com/a.rs"));
        Assert.Null(Paths.FromUri(null));
    }

    // ----- Shortcuts -----

    [Fact]
    public void AShortcutIsReadWrittenAndShown()
    {
        var shortcut = Shortcut.Parse("Ctrl+Shift+P")!.Value;
        Assert.Equal("p", shortcut.Key);
        Assert.Equal(ModifierKeys.Control | ModifierKeys.Shift, shortcut.Modifiers);
        Assert.Equal("ctrl+shift+p", shortcut.ToString());
        Assert.Equal("Ctrl+Shift+P", shortcut.Display);
        Assert.Equal(shortcut, Shortcut.Parse(shortcut.ToString()));
        Assert.Equal("+", Shortcut.Parse("ctrl++")!.Value.Key);
        Assert.Equal("f5", Shortcut.Parse("f5")!.Value.Key);
        Assert.Null(Shortcut.Parse(""));
        Assert.Null(Shortcut.Parse(null));
    }

    [Fact]
    public void ATerminalKeepsControlWithALetterAndTheAppKeepsTheRest()
    {
        Assert.True(Shortcut.Parse("ctrl+c")!.Value.IsTerminals);
        Assert.True(Shortcut.Parse("ctrl+r")!.Value.IsTerminals);
        Assert.True(Shortcut.Parse("ctrl+p")!.Value.IsTerminals);
        Assert.False(Shortcut.Parse("ctrl+shift+p")!.Value.IsTerminals);
        Assert.False(Shortcut.Parse("ctrl+alt+c")!.Value.IsTerminals);
        Assert.False(Shortcut.Parse("ctrl+1")!.Value.IsTerminals);
        Assert.False(Shortcut.Parse("ctrl+`")!.Value.IsTerminals);
        Assert.False(Shortcut.Parse("ctrl+,")!.Value.IsTerminals);
        Assert.False(Shortcut.Parse("f5")!.Value.IsTerminals);
    }

    // ----- Snippets and edits -----

    [Fact]
    public void ASnippetBecomesItsTextWithTheFirstStopSelected()
    {
        var (text, selection) = Snippet.Expand("for (${1:item} of ${2:list}) {\n\t$0\n}");
        Assert.Equal("for (item of list) {\n\t\n}", text);
        Assert.Equal((5, 4), selection);

        Assert.Equal(("plain", null), Snippet.Expand("plain"));
        var (escaped, _) = Snippet.Expand("cost: \\$5 \\} ${1:x}");
        Assert.Equal("cost: $5 } x", escaped);
        var (ended, at) = Snippet.Expand("call($0)");
        Assert.Equal("call()", ended);
        Assert.Equal((5, 0), at);
    }

    [Fact]
    public void EditsFromALanguageServerAreAppliedWhateverTheirOrder()
    {
        static JsonObject Edit(int line, int from, int endLine, int to, string text) => new()
        {
            ["range"] = new JsonObject
            {
                ["start"] = new JsonObject { ["line"] = line, ["character"] = from },
                ["end"] = new JsonObject { ["line"] = endLine, ["character"] = to },
            },
            ["newText"] = text,
        };
        const string source = "let a = 1;\nlet b = 2;\n";
        Assert.Equal("let alpha = 1;\nlet beta = 2;\n", TextEdits.Apply([Edit(0, 4, 0, 5, "alpha"), Edit(1, 4, 1, 5, "beta")], source));
        Assert.Equal("let alpha = 1;\nlet beta = 2;\n", TextEdits.Apply([Edit(1, 4, 1, 5, "beta"), Edit(0, 4, 0, 5, "alpha")], source));
        // An insertion, and a range that runs over a line end.
        Assert.Equal("// top\nlet a = 1;\nlet b = 2;\n", TextEdits.Apply([Edit(0, 0, 0, 0, "// top\n")], source));
        Assert.Equal("let a = 1; let b = 2;\n", TextEdits.Apply([Edit(0, 10, 1, 0, " ")], source));
        // A position past the end of its line stops at the line's end.
        Assert.Equal("let a = 1;!\nlet b = 2;\n", TextEdits.Apply([Edit(0, 99, 0, 99, "!")], source));
    }

    // ----- What a program is started with -----

    [System.Runtime.InteropServices.DllImport("shell32.dll", SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPWStr)] string line, out int count);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    /// <summary>A command line as Windows splits it for the program it starts.</summary>
    internal static List<string> Split(string line)
    {
        var list = CommandLineToArgvW(line, out var count);
        Assert.NotEqual(IntPtr.Zero, list);
        try
        {
            var parts = new List<string>();
            for (var index = 0; index < count; index++)
            {
                parts.Add(System.Runtime.InteropServices.Marshal.PtrToStringUni(System.Runtime.InteropServices.Marshal.ReadIntPtr(list, index * IntPtr.Size))!);
            }
            return parts;
        }
        finally { LocalFree(list); }
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("say \"hello\"")]
    [InlineData(@"ends with a backslash\")]
    [InlineData(@"C:\Program Files\App\")]
    [InlineData(@"a\\""b")]
    [InlineData("it's \"$HOME\" `id` $(id) \\ ;& | > x %PATH% ^ 'quoted' \u00E9 \\\"end\\")]
    public void AnArgumentReachesAProgramUnchanged(string argument)
    {
        var line = CommandLine.For(@"C:\Program Files\Some App\app.exe", ["--flag", argument]);
        Assert.Equal([@"C:\Program Files\Some App\app.exe", "--flag", argument], Split(line));
    }

    [Fact]
    public void ALineBreakInAnArgumentBecomesASpace()
    {
        // A command line is one line, and a program that npm installed is a
        // batch file, which would stop reading at the break.
        var line = CommandLine.For(@"C:\Tools\app.exe", ["first line\r\nsecond\nthird"]);
        Assert.Equal([@"C:\Tools\app.exe", "first line second third"], Split(line));
        var batch = CommandLine.For(@"C:\Tools\app.cmd", ["say \"this\" & that\nnext"]);
        Assert.Contains("/d /s /c", batch);
        Assert.Contains("\"say 'this' & that next\"", batch);
        Assert.DoesNotContain("\n", batch);
    }

    // ----- The terminal -----

    private static TerminalEmulator Fed(int cols, int rows, string text)
    {
        var terminal = new TerminalEmulator(cols, rows);
        terminal.Feed(Encoding.UTF8.GetBytes(text));
        return terminal;
    }

    private static string Row(TerminalEmulator terminal, int row)
    {
        // A line is named by its place on the screen; the lines above the screen have negative numbers.
        return terminal.TextBetween(row, 0, row, terminal.Cols).TrimEnd('\r', '\n').TrimEnd();
    }

    [Fact]
    public void TextGoesWhereTheCursorIsAndLinesWrap()
    {
        var terminal = Fed(10, 4, "hello\r\nworld");
        Assert.Equal("hello", Row(terminal, 0));
        Assert.Equal("world", Row(terminal, 1));
        Assert.Equal((5, 1), (terminal.CursorX, terminal.CursorY));

        // A line that fills the width exactly does not leave an empty line after it.
        terminal = Fed(5, 4, "abcde\r\nxy");
        Assert.Equal("abcde", Row(terminal, 0));
        Assert.Equal("xy", Row(terminal, 1));
        // One character more goes on the next line.
        terminal = Fed(5, 4, "abcdef");
        Assert.Equal("abcde", Row(terminal, 0));
        Assert.Equal("f", Row(terminal, 1));
    }

    [Fact]
    public void TheCursorMovesAndTextIsErased()
    {
        var terminal = Fed(20, 5, "one\r\ntwo\r\nthree\x1b[2;1Hzwei\x1b[1;1H\x1b[K\x1b[3;3H\x1b[1K");
        Assert.Equal("", Row(terminal, 0));
        Assert.Equal("zwei", Row(terminal, 1));
        Assert.Equal("   ee", Row(terminal, 2));
        terminal.Feed(Encoding.UTF8.GetBytes("\x1b[2J\x1b[Hfresh"));
        Assert.Equal("fresh", Row(terminal, 0));
        Assert.Equal("", Row(terminal, 1));
    }

    [Fact]
    public void WhatScrollsOffTheTopIsKept()
    {
        var terminal = Fed(10, 3, "1\r\n2\r\n3\r\n4\r\n5");
        Assert.Equal(2, terminal.ScrollbackCount);
        Assert.Equal("3", Row(terminal, 0));
        Assert.Equal("5", Row(terminal, 2));
        Assert.Equal("1", Row(terminal, -2));
        Assert.Equal("2", Row(terminal, -1));
    }

    [Fact]
    public void TheOtherScreenComesAndGoesAndTheFirstIsAsItWas()
    {
        var terminal = Fed(10, 3, "shell$ \x1b[?1049h\x1b[Hfull\x1b[2;1Hsecond");
        Assert.Equal("full", Row(terminal, 0));
        Assert.True(terminal.AltScreen);
        Assert.Equal("second", Row(terminal, 1));
        terminal.Feed(Encoding.UTF8.GetBytes("\x1b[?1049l"));
        Assert.False(terminal.AltScreen);
        Assert.Equal("shell$", Row(terminal, 0));
        Assert.Equal((7, 0), (terminal.CursorX, terminal.CursorY));
    }

    [Fact]
    public void AProgramIsAnsweredWhenItAsksWhereTheCursorIsAndTitlesAreHeard()
    {
        var terminal = new TerminalEmulator(20, 5);
        var replies = new List<string>();
        string? title = null;
        terminal.Reply = bytes => replies.Add(Encoding.ASCII.GetString(bytes));
        terminal.TitleChanged = heard => title = heard;
        terminal.Feed(Encoding.UTF8.GetBytes("ab\r\ncd\x1b[6n\x1b]0;My Title\a\x1b[?2004h"));
        Assert.Contains("\x1b[2;3R", replies);
        Assert.Equal("My Title", title);
        Assert.True(terminal.BracketedPaste);
    }

    [Fact]
    public void WideAndJoinedCharactersTakeTheRoomTheyAreDrawnIn()
    {
        var terminal = Fed(10, 2, "\u4E2D\u6587ab");
        Assert.Equal(6, terminal.CursorX);
        Assert.Equal("\u4E2D\u6587ab", Row(terminal, 0));
        // A sequence split between two reads is still one character.
        terminal = new TerminalEmulator(10, 2);
        var bytes = Encoding.UTF8.GetBytes("\u00E9!");
        terminal.Feed(bytes.AsSpan(0, 1));
        terminal.Feed(bytes.AsSpan(1));
        Assert.Equal("\u00E9!", Row(terminal, 0));
    }

    [Fact]
    public void ResizingKeepsWhatWasPrinted()
    {
        var terminal = Fed(20, 4, "first line\r\nsecond line\r\n$ ");
        terminal.Resize(40, 10);
        Assert.Equal((40, 10), (terminal.Cols, terminal.Rows));
        var all = terminal.TextBetween(-terminal.ScrollbackCount, 0, terminal.Rows - 1, terminal.Cols);
        Assert.Contains("first line", all);
        Assert.Contains("second line", all);
        terminal.Resize(8, 3);
        terminal.Feed(Encoding.UTF8.GetBytes("ok"));
        Assert.Equal((8, 3), (terminal.Cols, terminal.Rows));
    }

    // ----- The core -----

    [Fact]
    public void TheCoreAnswersAcrossTheBridge()
    {
        var folder = Directory.CreateTempSubdirectory("utopia-tests-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(folder, "src"));
            File.WriteAllText(Path.Combine(folder, "src", "main.rs"), "fn main() {\n    let needle = 1;\n}\n");
            File.WriteAllText(Path.Combine(folder, "b.txt"), "nothing here\n");

            var entries = Core.Call<List<DirEntry>>("fs.list_dir", new { path = folder, show_hidden = true });
            Assert.Equal(["src", "b.txt"], entries.Select(entry => entry.Name));
            Assert.True(entries[0].Dir);

            var found = Core.Call<SearchReply>("search.text", new { root = folder, query = "needle", @case = false, word = false, regex = false });
            var file = Assert.Single(found.Files);
            // Relative paths are written with "/" on every system.
            Assert.Equal("src/main.rs", file.Rel);
            Assert.Equal(2, Assert.Single(file.Matches).Line);

            var spans = Core.Highlight("fn main() {}\n", "main.rs", "builtin:utopia-dark");
            Assert.NotEmpty(spans);
            // Each span is four numbers: where, how long, the colour and the style.
            Assert.Equal(0, spans.Length % 4);

            var status = Core.Call<GitStatus>("git.status", new { root = folder });
            Assert.False(status.Repo);

            // A method the core does not have is a failure with its words, not a crash.
            var failure = Assert.Throws<CoreFailure>(() => Core.CallNode("no.such_method", new { }));
            Assert.Contains("no.such_method", failure.Message);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void TheThemeCatalogHasTheBuiltInThemesAndOneLoads()
    {
        var catalog = Core.Call<List<ThemeInfo>>("theme.catalog", new { dirs = new[] { Path.Combine(Path.GetTempPath(), "utopia-tests-no-such-folder") } });
        Assert.Contains(catalog, theme => theme.Id == "builtin:utopia-dark");
        Assert.Contains(catalog, theme => theme.Id == "builtin:utopia-light" && theme.Kind == "light");
    }
}
