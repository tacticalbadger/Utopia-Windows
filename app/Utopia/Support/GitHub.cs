using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;

namespace Utopia.Support;

/// <summary>
/// GitHub with the owner's own sign-in. That sign-in is what lets a draft
/// release be seen, and a private repository be read at all: this app's own
/// repository is private, so its updates are fetched this way too.
///
/// The sign-in is not the app's: it is the one GitHub's command-line tool
/// keeps (<c>gh auth token</c>) or, where that is not installed, the one Git
/// keeps for github.com (Git Credential Manager). It is asked for when it
/// is needed, sent to api.github.com and nowhere else, and never written
/// down or logged.
/// </summary>
internal static partial class GitHub
{
    private static readonly object Gate = new();
    private static string? cached;
    private static DateTime cachedAt;

    /// <summary>Runs a program without a window and gives back what it printed, or null when it could not be run or took too long.</summary>
    private static string? Run(string program, IEnumerable<string> arguments, string? input, IReadOnlyDictionary<string, string>? environment, int seconds)
    {
        try
        {
            var start = new ProcessStartInfo(program)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            if (environment is not null)
            {
                foreach (var (key, value) in environment) start.Environment[key] = value;
            }
            using var process = Process.Start(start);
            if (process is null) return null;
            // Read as it comes, so that a full pipe never holds the program up.
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (input is not null) process.StandardInput.Write(input);
            process.StandardInput.Close();
            if (!process.WaitForExit(seconds * 1000))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
                return null;
            }
            return process.ExitCode == 0 ? output.GetAwaiter().GetResult() : null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>
    /// The owner's sign-in to GitHub, or null when there is none to be had.
    /// It waits for another program, so it is called off the window's thread.
    /// </summary>
    public static string? Token()
    {
        lock (Gate)
        {
            if (cached is not null && DateTime.UtcNow - cachedAt < TimeSpan.FromMinutes(10)) return cached;
        }
        string? token = null;
        if (Shell.Which("gh") is { } gh)
        {
            token = Run(gh, ["auth", "token", "--hostname", "github.com"], null, null, 15)?.Trim();
        }
        if (string.IsNullOrEmpty(token) && Shell.Which("git") is { } git)
        {
            // Git is asked the way it asks itself. It must answer from what it
            // already keeps: a sign-in window from a look nobody asked for
            // would be a window out of nowhere.
            var quiet = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "never", ["GIT_ASKPASS"] = "" };
            var said = Run(git, ["credential", "fill"], "protocol=https\nhost=github.com\n\n", quiet, 15);
            token = said?.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.StartsWith("password=", StringComparison.Ordinal))?[9..];
        }
        if (string.IsNullOrEmpty(token)) return null;
        lock (Gate)
        {
            cached = token;
            cachedAt = DateTime.UtcNow;
        }
        return token;
    }

    /// <summary>Forgets the sign-in, after GitHub has refused it: the next call asks for it afresh.</summary>
    public static void Forget()
    {
        lock (Gate) cached = null;
    }

    public const string NoSignIn =
        "No sign-in to GitHub was found on this PC. Install GitHub's command-line tool and sign in with “gh auth login”, or sign in to GitHub from Git";

    private static readonly HttpClient Web = MakeClient();

    private static HttpClient MakeClient()
    {
        var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 8, ConnectTimeout = TimeSpan.FromSeconds(20) })
        {
            Timeout = TimeSpan.FromSeconds(40),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Utopia");
        return client;
    }

    /// <summary>A request to GitHub's API that carries the sign-in. <paramref name="path"/> is what follows "https://api.github.com/".</summary>
    public static HttpRequestMessage Request(string token, string path, string accept = "application/vnd.github+json")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/" + path.TrimStart('/'));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.ParseAdd(accept);
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        return request;
    }

    /// <summary>
    /// What GitHub's API says at a path, read with the owner's sign-in:
    /// the text, or the reason there is none. It waits for GitHub, so it is
    /// called off the window's thread.
    /// </summary>
    public static (string? Text, string? Error) Api(string path)
    {
        if (Token() is not { } token) return (null, NoSignIn + ".");
        try
        {
            using var request = Request(token, path);
            using var response = Web.Send(request, HttpCompletionOption.ResponseContentRead);
            var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            if (response.IsSuccessStatusCode) return (text, null);
            if ((int)response.StatusCode == 401) Forget();
            var said = JsonX.Parse(text).Str("message");
            return (null, $"GitHub answered {(int)response.StatusCode}{(said is null ? "" : ": " + said)}.");
        }
        catch (Exception error) when (error is HttpRequestException or TaskCanceledException or IOException)
        {
            return (null, $"GitHub could not be reached: {error.Message}");
        }
    }

    [GeneratedRegex(@"^https://github\.com/(?<owner>[A-Za-z0-9._-]+)/(?<repo>[A-Za-z0-9._-]+)/releases/(?:latest/download|download/(?<tag>[^/]+))/(?<name>[^/?#]+)$")]
    private static partial Regex ReleaseFile();

    /// <summary>
    /// The request that fetches a file of a release with the owner's
    /// sign-in, given the address the file has for anyone when the
    /// repository is public. Null when the address is not such a one, there
    /// is no sign-in, or the release has no such file. It asks GitHub, so it
    /// is called off the window's thread.
    /// </summary>
    public static HttpRequestMessage? ReleaseFileRequest(string address)
    {
        var match = ReleaseFile().Match(address);
        if (!match.Success || Token() is not { } token) return null;
        var repository = $"{match.Groups["owner"].Value}/{match.Groups["repo"].Value}";
        var release = match.Groups["tag"].Success
            ? $"repos/{repository}/releases/tags/{Uri.EscapeDataString(Uri.UnescapeDataString(match.Groups["tag"].Value))}"
            : $"repos/{repository}/releases/latest";
        var (text, _) = Api(release);
        var name = Uri.UnescapeDataString(match.Groups["name"].Value);
        var asset = JsonX.Parse(text).Arr("assets").Objects().FirstOrDefault(entry => entry.Str("name") == name);
        // The file's own address in the API, as GitHub gives it.
        const string api = "https://api.github.com/";
        if (asset.Str("url") is not { } url || !url.StartsWith(api + $"repos/{repository}/releases/assets/", StringComparison.OrdinalIgnoreCase)) return null;
        return Request(token, url[api.Length..], "application/octet-stream");
    }
}

/// <summary>Reads a repository's releases from GitHub, with the owner's own sign-in.</summary>
internal static class GitHubReleases
{
    /// <summary>
    /// The newest 30 releases, drafts included, or the reason they could not
    /// be read. It waits for GitHub, so it is called off the window's thread.
    /// </summary>
    public static (List<Alliance.Release>? Releases, string? Error) Read(string repository)
    {
        // The name becomes part of a request, so it is checked once more.
        if (!Alliance.RunRules.IsRepository(repository)) return (null, $"“{repository}” is not the name of a repository on GitHub.");
        // A check run reads a folder of files in place of GitHub.
        if (Environment.GetEnvironmentVariable("UTOPIA_ALLIANCE_RELEASES") is { Length: > 0 } folder)
        {
            try { return Decode(File.ReadAllText(Path.Combine(folder, repository.Replace("/", "__") + ".json")), repository); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return (null, $"The releases of {repository} could not be read.");
            }
        }
        var (text, failure) = GitHub.Api($"repos/{repository}/releases?per_page=30");
        return text is null ? (null, failure) : Decode(text, repository);
    }

    private static (List<Alliance.Release>?, string?) Decode(string text, string repository) =>
        Alliance.Release.ListFrom(text) is { } releases
            ? (releases, null)
            : (null, $"What GitHub said about the releases of {repository} could not be understood.");
}
