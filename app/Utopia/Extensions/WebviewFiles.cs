using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Utopia;

/// <summary>
/// What a page may read: the files under the folders its extension named, by
/// the addresses <c>asWebviewUri</c> in views.js gives them,
/// <c>utopia-webview://&lt;extension&gt;/file/c%3A/folder/name</c>.
/// </summary>
internal sealed class WebviewFiles
{
    public const string Scheme = "utopia-webview";

    /// <summary>A folder as it was named, and where it really is once links are followed.</summary>
    private List<(string Named, string Real)> roots = [];

    public void SetRoots(IEnumerable<string> folders)
    {
        roots = [.. folders.Select(Paths.Canonical).Where(folder => folder.Length > 0).Select(folder => (folder, Real(folder) ?? folder))];
    }

    /// <summary>The part of one of our addresses after its extension: "/page/3". Null when it is another's.</summary>
    public static string? PathOf(string address)
    {
        const string start = Scheme + "://";
        if (!address.StartsWith(start, StringComparison.OrdinalIgnoreCase)) return null;
        var slash = address.IndexOf('/', start.Length);
        if (slash < 0) return "/";
        var end = address.IndexOfAny(['?', '#'], slash);
        return end < 0 ? address[slash..] : address[slash..end];
    }

    /// <summary>The file an address names, written as Windows writes it. Null when it names none.</summary>
    public static string? Named(string address)
    {
        if (PathOf(address) is not { } path || !path.StartsWith("/file/", StringComparison.Ordinal)) return null;
        var rest = Uri.UnescapeDataString(path["/file".Length..]);
        string file;
        if (rest.Length > 3 && char.IsAsciiLetter(rest[1]) && rest[2] == ':' && rest[3] == '/') file = rest[1..];
        else if (rest.StartsWith("//", StringComparison.Ordinal) && rest.Length > 2 && char.IsLetterOrDigit(rest[2])) file = rest;
        else return null;
        // A colon further on names a stream hidden inside a file, and never a file.
        if (file.IndexOf(':', 2) >= 0 || file.Contains('\0')) return null;
        try { return Path.GetFullPath(file.Replace('/', '\\')); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return null; }
    }

    /// <summary>
    /// The real path of a file, if a page may read it: inside one of its
    /// folders by name, and still inside once links are followed. The name is
    /// looked at first, so that nothing is asked of a disk, or of another
    /// computer, that the page has no business with.
    /// </summary>
    public string? Allowed(string file)
    {
        if (!roots.Any(root => Paths.IsInside(file, root.Named) || Paths.IsInside(file, root.Real))) return null;
        return Real(file) is { } real && roots.Any(root => Paths.IsInside(real, root.Real)) ? real : null;
    }

    /// <summary>A file for a page, with how it went as the web says it: 200, 403 when the page may not have it, 404 when it cannot be had.</summary>
    public (int Status, byte[] Data) Read(string file)
    {
        if (Allowed(file) is not { } real) return (403, []);
        try
        {
            using var stream = new FileStream(real, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var data = new byte[stream.Length];
            stream.ReadExactly(data);
            return (200, data);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return (404, []); }
    }

    private static readonly Dictionary<string, string> Types = new()
    {
        ["js"] = "text/javascript", ["mjs"] = "text/javascript", ["css"] = "text/css", ["html"] = "text/html", ["htm"] = "text/html", ["svg"] = "image/svg+xml",
        ["json"] = "application/json", ["map"] = "application/json", ["wasm"] = "application/wasm",
        ["woff"] = "font/woff", ["woff2"] = "font/woff2", ["ttf"] = "font/ttf", ["otf"] = "font/otf",
        ["png"] = "image/png", ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg", ["gif"] = "image/gif", ["webp"] = "image/webp", ["avif"] = "image/avif",
        ["ico"] = "image/x-icon", ["bmp"] = "image/bmp", ["mp3"] = "audio/mpeg", ["wav"] = "audio/wav", ["ogg"] = "audio/ogg",
        ["mp4"] = "video/mp4", ["webm"] = "video/webm", ["pdf"] = "application/pdf", ["txt"] = "text/plain", ["md"] = "text/markdown", ["xml"] = "text/xml",
    };

    public static string TypeOf(string file) => Types.GetValueOrDefault(Paths.Extension(file), "application/octet-stream");

    // ----- Where a path really leads -----

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    /// <summary>The path with every link in it followed, or null when there is nothing there.</summary>
    internal static string? Real(string path)
    {
        const uint shareAll = 7, openExisting = 3, backupSemantics = 0x0200_0000;
        using var handle = CreateFileW(path, 0, shareAll, IntPtr.Zero, openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var buffer = new char[1024];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length > buffer.Length)
        {
            buffer = new char[length];
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        }
        if (length == 0 || length > buffer.Length) return null;
        var real = new string(buffer, 0, (int)length);
        if (real.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) return @"\\" + real[8..];
        return real.StartsWith(@"\\?\", StringComparison.Ordinal) ? real[4..] : real;
    }
}
