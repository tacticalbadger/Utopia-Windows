using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows.Media;
using Utopia.Support;

namespace Utopia.Tests;

/// <summary>What extensions show: which files a page may read, what it is told of the theme, and the pictures on tabs.</summary>
public sealed class WebviewTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"utopia-webview-{Guid.NewGuid():N}");
    private readonly string root;
    private readonly string outside;

    public WebviewTests()
    {
        root = Path.Combine(folder, "root");
        outside = Path.Combine(folder, "root-beside");
        Directory.CreateDirectory(Path.Combine(root, "media"));
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(root, "media", "a b.js"), "inside");
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "outside");
    }

    public void Dispose()
    {
        // A junction is removed by itself, so that what it leads to stays.
        var link = Path.Combine(root, "link");
        if (Directory.Exists(link)) Directory.Delete(link);
        Directory.Delete(folder, recursive: true);
    }

    private static string Address(string file) => "utopia-webview://acme.tool/file/" + Uri.EscapeDataString(file.Replace('\\', '/')).Replace("%2F", "/");

    // ----- Files -----

    [Theory]
    [InlineData("utopia-webview://acme.tool/file/c%3A/work/a%20b.js", @"c:\work\a b.js")]
    [InlineData("utopia-webview://acme.tool/file/C:/work/a.js?v=1#x", @"C:\work\a.js")]
    [InlineData("utopia-webview://acme.tool/file/c%3A/work/../other/a.js", @"c:\other\a.js")]
    [InlineData("utopia-webview://acme.tool/file//server/share/a.js", @"\\server\share\a.js")]
    public void AnAddressNamesAFile(string address, string file) => Assert.Equal(file, WebviewFiles.Named(address));

    [Theory]
    [InlineData("utopia-webview://acme.tool/page/1")]
    [InlineData("utopia-webview://acme.tool")]
    [InlineData("https://acme.tool/file/c%3A/work/a.js")]
    [InlineData("utopia-webview://acme.tool/file/work/a.js")]
    [InlineData("utopia-webview://acme.tool/file/c%3A/work/a.js%3Ahidden")]
    [InlineData("utopia-webview://acme.tool/file///%3F/c%3A/work/a.js")]
    [InlineData("utopia-webview://acme.tool/file///./c%3A/work/a.js")]
    [InlineData("utopia-webview://acme.tool/file/c%3A/work/a%00.js")]
    public void AnAddressThatNamesNoFileIsRefused(string address) => Assert.Null(WebviewFiles.Named(address));

    [Fact]
    public void APageReadsWhatIsInItsFoldersAndNothingElse()
    {
        var files = new WebviewFiles();
        var inside = WebviewFiles.Named(Address(Path.Combine(root, "media", "a b.js")))!;
        Assert.Equal(403, files.Read(inside).Status);

        files.SetRoots([char.ToLowerInvariant(root[0]) + root[1..]]);
        Assert.Equal((200, "inside"), (files.Read(inside).Status, System.Text.Encoding.UTF8.GetString(files.Read(inside).Data)));
        // A folder whose name only begins as the allowed one's does is another folder.
        Assert.Equal(403, files.Read(Path.Combine(outside, "secret.txt")).Status);
        Assert.Equal(403, files.Read(WebviewFiles.Named(Address(root) + "/../root-beside/secret.txt")!).Status);
        Assert.Equal(403, files.Read(root).Status);
        Assert.NotEqual(200, files.Read(Path.Combine(root, "missing.js")).Status);
        Assert.NotEqual(200, files.Read(Path.Combine(root, "media")).Status);

        // With no folder allowed, not even those.
        files.SetRoots([]);
        Assert.Equal(403, files.Read(inside).Status);
    }

    [Fact]
    public void ALinkOutOfAFolderIsNotAWayOut()
    {
        var link = Path.Combine(root, "link");
        using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"") { CreateNoWindow = true })!;
        made.WaitForExit();
        Assert.True(File.Exists(Path.Combine(link, "secret.txt")));

        var files = new WebviewFiles();
        files.SetRoots([root]);
        Assert.Equal(403, files.Read(Path.Combine(link, "secret.txt")).Status);
        // A folder that is itself reached by a link is the folder it leads to.
        files.SetRoots([link]);
        Assert.Equal(200, files.Read(Path.Combine(link, "secret.txt")).Status);
    }

    [Theory]
    [InlineData("a.JS", "text/javascript")]
    [InlineData("a.woff2", "font/woff2")]
    [InlineData("a.svg", "image/svg+xml")]
    [InlineData("a", "application/octet-stream")]
    public void AFileHasAType(string name, string type) => Assert.Equal(type, WebviewFiles.TypeOf(name));

    // ----- The script a page starts with -----

    [Fact]
    public void WhatAPageSavedCannotBecomeScript()
    {
        var theme = new JsonObject { ["kind"] = "dark" };
        Assert.EndsWith("(3, {\"a\":1}, {\"kind\":\"dark\"});", WebviewBridge.Script(3, "{\"a\":1}", theme));
        Assert.EndsWith("(3, undefined, {\"kind\":\"dark\"});", WebviewBridge.Script(3, null, theme));
        Assert.EndsWith("(3, undefined, {\"kind\":\"dark\"});", WebviewBridge.Script(3, "alert(1)", theme));
    }

    [Fact]
    public void ColoursAndFontsAreWrittenAsAStyleSheetDoes()
    {
        Assert.Equal("#1a2b3c", WebviewTheme.Css(Color.FromRgb(0x1a, 0x2b, 0x3c)));
        Assert.Equal("rgba(255,0,10,0.502)", WebviewTheme.Css(Color.FromArgb(128, 255, 0, 10)));
        Assert.Equal("\"Cascadia Mono\", \"Consolas\", monospace", WebviewTheme.FontStack("Cascadia Mono, Consolas"));
        Assert.Equal("\"Odd Name\", monospace", WebviewTheme.FontStack("Odd \"Name\\"));
    }

    // ----- Menus and panes -----

    [Fact]
    public void AnExtensionsMenuIsReadAndWhatIsIncompleteIsLeftOut()
    {
        var wire = (JsonObject)JsonNode.Parse("""
            { "id": "acme.tool", "name": "Tool", "openers": [{ "id": "open", "title": "Open" }, { "id": "x" }],
              "views": [], "commands": [{ "id": "a", "title": "A" }, 7] }
            """)!;
        var menu = ExtensionMenu.Read(wire)!;
        Assert.Equal(("acme.tool", "Tool", true), (menu.Id, menu.Name, menu.HasPages));
        Assert.Equal("open", Assert.Single(menu.Openers).Id);
        Assert.Equal("A", Assert.Single(menu.Commands).Title);
        Assert.Null(ExtensionMenu.Read([]));
        Assert.False(ExtensionMenu.Read(new JsonObject { ["id"] = "acme.other" })!.HasPages);
    }

    [Fact]
    public void TheKindsHaveTheMacsNames()
    {
        // views.js in the extension host goes by these, and so does a saved layout.
        foreach (var (kind, name) in new[] { (PaneKind.Webview, "webview"), (PaneKind.ExtensionView, "extensionView"), (PaneKind.ExtensionDiff, "extensionDiff") })
        {
            Assert.Equal(name, kind.RawValue());
            Assert.Equal(kind, PaneKinds.Parse(name));
        }
    }

    // ----- Pictures -----

    private static Color ColourAt(ImageSource picture, double x, double y)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) dc.DrawImage(picture, new System.Windows.Rect(0, 0, 32, 32));
        var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var pixel = new byte[4];
        bitmap.CopyPixels(new System.Windows.Int32Rect((int)x, (int)y, 1, 1), pixel, 4, 0);
        return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }

    [Fact]
    public void AnSvgPictureIsDrawnWhereAndAsItSays()
    {
        var picture = SvgIcon.Parse("""
            <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 16 16" width="1em" fill="none">
              <title>Tool</title><defs><mask id="m"><rect width="16" height="16" fill="white"/></mask></defs>
              <g transform="translate(8 0)"><rect width="8" height="8" fill="#ff0000"/></g>
              <path d="M0 8h8v8H0z" style="fill: currentColor"/>
              <rect x="8" y="8" width="8" height="8"/>
            </svg>
            """, Colors.Lime)!;
        Assert.Equal(Colors.Red, ColourAt(picture, 24, 8));
        Assert.Equal(Colors.Lime, ColourAt(picture, 8, 24));
        Assert.Equal(0, ColourAt(picture, 8, 8).A);
        Assert.Equal(0, ColourAt(picture, 24, 24).A);
    }

    [Fact]
    public void APathInTheShortestNotationIsRead()
    {
        // As tools that shorten pictures write them: flags of an arc, and numbers, run together.
        var picture = SvgIcon.Parse("<svg viewBox=\"0 0 24 24\"><path fill=\"#D97757\" d=\"M2 12a10 10 0 0120 0a10 10 0 01-20 0m9.5.5.25.25z\"/></svg>", Colors.Lime)!;
        Assert.Equal(Color.FromRgb(0xD9, 0x77, 0x57), ColourAt(picture, 8, 16));
        Assert.Equal(0, ColourAt(picture, 1, 1).A);
    }

    [Theory]
    [InlineData("not a picture.svg", "not xml")]
    [InlineData("other.svg", "<html></html>")]
    [InlineData("path.svg", "<svg viewBox=\"0 0 1 1\"><path d=\"what\"/></svg>")]
    [InlineData("entities.svg", "<!DOCTYPE svg [<!ENTITY x SYSTEM \"file:///c:/windows/win.ini\">]><svg viewBox=\"0 0 1 1\"><title>&x;</title></svg>")]
    [InlineData("broken.png", "not a png")]
    public void APictureThatCannotBeReadIsNoPicture(string name, string contents)
    {
        var file = Path.Combine(folder, name);
        File.WriteAllText(file, contents);
        Assert.Null(SvgIcon.Load(file, Colors.Black));
        Assert.Null(SvgIcon.Load(file + ".missing", Colors.Black));
    }
}
