namespace Utopia;

/// <summary>
/// Whether the panes need telling after files changed and git was asked how
/// things stand. A build writes thousands of files that git ignores: git
/// then says exactly what it said before, and telling every pane so had the
/// git graph read again from git, and each diff, a few times a second for
/// as long as the build ran.
/// </summary>
internal static class GitChanges
{
    /// <summary>More changed paths than this are not gone through one by one: anything may have changed.</summary>
    public const int MostPaths = 5000;

    /// <summary>True if a path is one of git's own files that say where the repository stands: the branch, the index, a ref.</summary>
    public static bool IsGitsOwn(string path)
    {
        var at = path.IndexOf("\\.git\\", Paths.Comparison);
        if (at < 0) return false;
        var rest = path[(at + 6)..].Replace('\\', '/');
        return rest is "HEAD" or "index" or "MERGE_HEAD" or "ORIG_HEAD" || rest.StartsWith("refs/", StringComparison.Ordinal);
    }

    /// <summary>True if two answers from git say the same: the same branch, commit and upstream, and the same files changed in the same way.</summary>
    public static bool Same(GitStatus one, GitStatus other) =>
        one.Repo == other.Repo && one.Root == other.Root && one.Branch == other.Branch && one.Oid == other.Oid
        && one.Upstream == other.Upstream && one.Ahead == other.Ahead && one.Behind == other.Behind
        && one.Changed.SequenceEqual(other.Changed);

    /// <summary>
    /// True if any of the paths is a file git lists as changed: what such a
    /// file holds may have changed while what git says of it has not, and
    /// a diff of it is then out of date. A folder git lists as new is
    /// listed as one line whatever is in it, and nothing shown depends on
    /// what is: files changing inside one (a working copy being built
    /// there, say) touch nothing. With no paths, or too many to go
    /// through, anything may have changed.
    /// </summary>
    public static bool Touches(GitStatus status, IReadOnlyList<string> paths, string workspace)
    {
        if (paths.Count == 0 || paths.Count > MostPaths) return true;
        if (status.Changed.Count == 0) return false;
        var root = status.Root is { Length: > 0 } given ? Paths.Canonical(given) : workspace;
        var files = new HashSet<string>(Paths.Comparer);
        foreach (var file in status.Changed)
        {
            if (file.Path.EndsWith('/')) continue;
            files.Add(Paths.Join(root, file.Path));
            if (file.Orig is { Length: > 0 } was) files.Add(Paths.Join(root, was));
        }
        return files.Count > 0 && paths.Any(files.Contains);
    }
}
