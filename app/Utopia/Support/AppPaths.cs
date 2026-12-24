namespace Utopia.Support;

/// <summary>
/// Where the app keeps its files. Settings and the workspace list are in
/// one folder, as on the Mac (there: ~/Library/Application Support/Utopia).
/// <c>UTOPIA_SUPPORT_DIR</c> points a run at a folder of its own, so that a
/// check never touches the real settings.
/// </summary>
internal static class AppPaths
{
    public const string SupportDirectoryVariable = "UTOPIA_SUPPORT_DIR";
    public const string LogPathVariable = "UTOPIA_LOG_PATH";
    public const string HomeDirectoryVariable = "UTOPIA_HOME_DIR";

    private static string? Override(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value : null;

    // Static fields are initialised in the order written: these come first,
    // so nothing below ever sees them unset.
    private static readonly string? Trial = Override(SupportDirectoryVariable);

    private static readonly string Local = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Utopia");

    /// <summary>The folder was given by <c>UTOPIA_SUPPORT_DIR</c>: a check, or a try.</summary>
    public static bool IsTrial => Trial is not null;

    /// <summary>state.json, extension-settings.json, installed extensions.</summary>
    public static string SupportDirectory { get; } = Made(Trial ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Utopia"));

    public static string StatePath => Path.Combine(SupportDirectory, "state.json");

    public static string ExtensionsDirectory => Path.Combine(SupportDirectory, "extensions");

    /// <summary>
    /// The log. It is about this copy on this PC, so it is not beside the
    /// settings, which may roam; a trial run keeps its own in its own folder.
    /// </summary>
    public static string LogPath { get; } = Override(LogPathVariable)
        ?? Path.Combine(Trial ?? Local, "utopia.log");

    /// <summary>What the app keeps about updates: when it last looked, and what it has downloaded.</summary>
    public static string UpdatesDirectory => Path.Combine(Trial ?? Local, "updates");

    /// <summary>
    /// What the web view keeps for the pages extensions draw. It is large, and
    /// about this PC, so it does not roam; a trial run's is in its own folder.
    /// </summary>
    public static string WebviewDirectory => Path.Combine(Trial ?? Local, "webview");

    /// <summary>
    /// The user's own folder, which "~" stands for in what is shown, and where
    /// VS Code keeps the extensions it was given. A run on a settings folder
    /// of its own may name another (<c>UTOPIA_HOME_DIR</c>), so that a check
    /// can say what VS Code has installed; the everyday app takes no such word.
    /// </summary>
    public static string Home { get; } = (Trial is not null ? Override(HomeDirectoryVariable) : null)
        ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string Made(string folder)
    {
        try { Directory.CreateDirectory(folder); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return folder;
    }
}
