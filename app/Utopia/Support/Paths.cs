using System.Globalization;

namespace Utopia.Support;

/// <summary>
/// Paths as the app handles them. A file or folder is always written the
/// way Windows writes it, with backslashes and a capital drive letter, so
/// that one file has one name: panes are told apart by it. A path inside a
/// workspace is written the way git writes one, with "/".
/// </summary>
internal static class Paths
{
    /// <summary>Paths on Windows ignore case.</summary>
    public static readonly StringComparison Comparison = StringComparison.OrdinalIgnoreCase;

    public static readonly StringComparer Comparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>The full path in the one spelling the app uses. "~" at the front is the user's own folder.</summary>
    public static string Canonical(string path)
    {
        var expanded = ExpandingTilde(path.Trim());
        if (expanded.Length == 0) return expanded;
        string full;
        try { full = Path.GetFullPath(expanded); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return expanded.Replace('/', '\\');
        }
        if (full.Length > 3) full = Path.TrimEndingDirectorySeparator(full);
        if (full.Length >= 2 && full[1] == ':' && char.IsAsciiLetterLower(full[0]))
        {
            full = char.ToUpperInvariant(full[0]) + full[1..];
        }
        return full;
    }

    public static string ExpandingTilde(string path)
    {
        if (path == "~") return AppPaths.Home;
        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Combine(AppPaths.Home, path[2..]);
        }
        return path;
    }

    /// <summary>The path with the user's own folder written as "~", for showing.</summary>
    public static string AbbreviatingTilde(string path)
    {
        var home = AppPaths.Home;
        if (home.Length == 0) return path;
        if (path.Equals(home, Comparison)) return "~";
        if (path.StartsWith(home + "\\", Comparison)) return "~" + path[home.Length..];
        return path;
    }

    /// <summary>The last part of a path, whichever way its slashes lean.</summary>
    public static string Name(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var at = trimmed.LastIndexOfAny(['\\', '/']);
        return at < 0 ? trimmed : trimmed[(at + 1)..];
    }

    /// <summary>The path without its last part.</summary>
    public static string Parent(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var at = trimmed.LastIndexOfAny(['\\', '/']);
        if (at < 0) return "";
        // "C:\file" is in "C:\", not in "C:".
        if (at == 2 && trimmed[1] == ':') return trimmed[..3];
        return trimmed[..at];
    }

    /// <summary>The extension without its dot, in lower case; "" when there is none.</summary>
    public static string Extension(string path)
    {
        var name = Name(path);
        var dot = name.LastIndexOf('.');
        return dot <= 0 ? "" : name[(dot + 1)..].ToLowerInvariant();
    }

    /// <summary>A folder and a path inside it, which may be written with "/".</summary>
    public static string Join(string folder, string inside)
    {
        if (inside.Length == 0) return folder;
        var rest = inside.Replace('/', '\\').TrimStart('\\');
        return folder.EndsWith('\\') ? folder + rest : folder + "\\" + rest;
    }

    public static bool Same(string? one, string? other) => string.Equals(one, other, Comparison);

    /// <summary>Whether a path lies inside a folder (not: is that folder).</summary>
    public static bool IsInside(string path, string folder)
    {
        var prefix = folder.EndsWith('\\') ? folder : folder + "\\";
        return path.StartsWith(prefix, Comparison);
    }

    /// <summary>This path relative to <paramref name="root"/>, written with "/", when it lies inside it.</summary>
    public static string Relative(string path, string root)
    {
        if (Same(path, root)) return "";
        if (!IsInside(path, root)) return path;
        var prefix = root.EndsWith('\\') ? root.Length : root.Length + 1;
        return path[prefix..].Replace('\\', '/');
    }

    public static bool IsDirectory(string path)
    {
        try { return Directory.Exists(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A file's address as language servers and extensions name it: file:///c%3A/folder/file.</summary>
    public static string ToUri(string path)
    {
        var text = new System.Text.StringBuilder("file://");
        var slashed = path.Replace('\\', '/');
        if (!slashed.StartsWith('/')) text.Append('/');
        foreach (var part in slashed.Split('/').Select((value, index) => (value, index)))
        {
            if (part.index > 0) text.Append('/');
            // VS Code writes the drive letter in lower case and its colon escaped.
            if (part.value.Length == 2 && part.value[1] == ':' && char.IsAsciiLetter(part.value[0]))
            {
                text.Append(char.ToLowerInvariant(part.value[0])).Append("%3A");
            }
            else
            {
                text.Append(Uri.EscapeDataString(part.value));
            }
        }
        return text.ToString();
    }

    /// <summary>The file an address names, or null when it is not a file's.</summary>
    public static string? FromUri(string? uri)
    {
        if (string.IsNullOrEmpty(uri) || !uri.StartsWith("file://", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = uri[7..];
        // file://server/share/file: a network path.
        var network = rest.Length > 0 && rest[0] != '/';
        string decoded;
        try { decoded = Uri.UnescapeDataString(rest); }
        catch (UriFormatException) { decoded = rest; }
        if (network) return Canonical("\\\\" + decoded.Replace('/', '\\'));
        var local = decoded.TrimStart('/');
        return Canonical(local.Replace('/', '\\'));
    }

    /// <summary>How long ago, in a few letters.</summary>
    public static string RelativeTime(double seconds)
    {
        if (seconds <= 0) return "";
        var delta = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - seconds;
        if (delta < 60) return "just now";
        if (delta < 3600) return $"{(int)(delta / 60)}m ago";
        if (delta < 86400) return $"{(int)(delta / 3600)}h ago";
        if (delta < 86400 * 14) return $"{(int)(delta / 86400)}d ago";
        return DateTimeOffset.FromUnixTimeSeconds((long)seconds).LocalDateTime.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    public static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}

/// <summary>Watches a folder tree and reports the paths that changed, a batch at a time, on the window's thread.</summary>
internal sealed class FileWatcher(string path, Action<List<string>> onChange) : IDisposable
{
    private FileSystemWatcher? watcher;
    private readonly HashSet<string> pending = new(Paths.Comparer);
    private readonly object gate = new();
    private bool scheduled;

    public void Start()
    {
        if (watcher is not null) return;
        try
        {
            var created = new FileSystemWatcher(path)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024,
            };
            created.Changed += (_, e) => Note(e.FullPath);
            created.Created += (_, e) => Note(e.FullPath);
            created.Deleted += (_, e) => Note(e.FullPath);
            created.Renamed += (_, e) =>
            {
                Note(e.OldFullPath);
                Note(e.FullPath);
            };
            // More changed than the watcher could hold: say the folder itself did.
            created.Error += (_, _) => Note(path);
            created.EnableRaisingEvents = true;
            watcher = created;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException)
        {
            Log.Error($"files: {path} could not be watched", error);
        }
    }

    private void Note(string changed)
    {
        lock (gate)
        {
            pending.Add(changed);
            if (scheduled) return;
            scheduled = true;
        }
        // A save is often several events; they are handed on together.
        Ui.Post(() => Ui.After(0.35, Flush));
    }

    private void Flush()
    {
        List<string> batch;
        lock (gate)
        {
            batch = [.. pending];
            pending.Clear();
            scheduled = false;
        }
        if (watcher is not null && batch.Count > 0) onChange(batch);
    }

    public void Stop()
    {
        watcher?.Dispose();
        watcher = null;
    }

    public void Dispose() => Stop();
}
