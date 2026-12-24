using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Serialization;

namespace Utopia;

/// <summary>The core said no, or said nothing.</summary>
internal sealed class CoreFailure(string message) : Exception(message);

/// <summary>
/// The bridge to the Rust core (utopia_core.dll, built from core\). A call
/// is a method name and JSON arguments, and the reply is JSON: the same
/// three C functions the Mac app calls.
/// </summary>
internal static unsafe class Core
{
    private const string Library = "utopia_core";

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr utopia_call(byte* method, byte* args);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void utopia_free_string(IntPtr text);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern uint* utopia_highlight(byte* text, nuint length, byte* path, byte* themeId, nuint* outLength);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void utopia_free_u32(uint* values, nuint length);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void utopia_set_event_handler(IntPtr handler);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void EventHandler(IntPtr json);

    /// <summary>How replies are read: the core writes its keys in camel case.</summary>
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static byte[] Utf8Z(string text)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, 0, text.Length, bytes, 0);
        return bytes;
    }

    private static string Text(object? args) => args switch
    {
        null => "{}",
        string json => json,
        JsonNode node => node.ToJsonString(),
        _ => JsonSerializer.Serialize(args, Json),
    };

    /// <summary>Calls a core method and returns what is under "ok" in its reply.</summary>
    public static JsonNode? CallNode(string method, object? args = null)
    {
        // Said in the log if the window is kept waiting for it: see Perf.
        using var doing = Perf.Doing(method);
        JsonObject? envelope;
        fixed (byte* m = Utf8Z(method))
        fixed (byte* a = Utf8Z(Text(args)))
        {
            var pointer = utopia_call(m, a);
            if (pointer == IntPtr.Zero) throw new CoreFailure($"The core gave no reply to {method}");
            // Read as the bytes the core wrote. Made into a string first, a
            // long reply (a history, a search) was held three times over.
            try { envelope = JsonNode.Parse(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)pointer)) as JsonObject; }
            finally { utopia_free_string(pointer); }
        }
        if (envelope is null) throw new CoreFailure($"The core gave an empty reply to {method}");
        if (envelope["err"] is JsonValue error) throw new CoreFailure(error.ToString());
        return envelope["ok"];
    }

    /// <summary>Calls a core method and decodes its reply.</summary>
    public static T Call<T>(string method, object? args = null)
    {
        var node = CallNode(method, args) ?? throw new CoreFailure($"The core gave an empty reply to {method}");
        return node.Deserialize<T>(Json) ?? throw new CoreFailure($"The core gave an empty reply to {method}");
    }

    /// <summary>As <see cref="Call{T}"/>, with null for anything that goes wrong.</summary>
    public static T? Try<T>(string method, object? args = null) where T : class
    {
        try { return Call<T>(method, args); }
        catch (Exception error) when (error is CoreFailure or JsonException) { return null; }
    }

    /// <summary>
    /// As <see cref="Call{T}"/>, but off the window's thread. The completion
    /// runs on the window's thread, with the reply or with what went wrong.
    /// </summary>
    public static void Async<T>(string method, object? args, Action<T?, string?> completion) where T : class
    {
        var text = Text(args);
        Background(() =>
        {
            T? value = null;
            string? failure = null;
            try { value = Call<T>(method, text); }
            catch (Exception error) when (error is CoreFailure or JsonException) { failure = error.Message; }
            Ui.Post(() => completion(value, failure));
        });
    }

    /// <summary>Runs work on a thread of the pool.</summary>
    public static void Background(Action work) => ThreadPool.QueueUserWorkItem(_ =>
    {
        try { work(); }
        catch (Exception error) { Log.Error("background work failed", error); }
    });

    /// <summary>Colour spans for a document: groups of start, length (both in UTF-16 units), 0xRRGGBB and flags.</summary>
    public static uint[] Highlight(string text, string path, string themeId)
    {
        if (text.Length == 0) return [];
        var bytes = Encoding.UTF8.GetBytes(text);
        nuint count = 0;
        fixed (byte* t = bytes)
        fixed (byte* p = Utf8Z(path))
        fixed (byte* id = Utf8Z(themeId))
        {
            var pointer = utopia_highlight(t, (nuint)bytes.Length, p, id, &count);
            if (pointer == null || count == 0) return [];
            try
            {
                var spans = new uint[(int)count];
                new ReadOnlySpan<uint>(pointer, (int)count).CopyTo(spans);
                return spans;
            }
            finally { utopia_free_u32(pointer, count); }
        }
    }

    // ----- Events from helper programs -----

    // Kept so that the collector never takes the function the core calls.
    private static EventHandler? handler;

    /// <summary>
    /// What language servers, debug adapters, the extension host and an
    /// alliance's connection send. Raised on the core's own threads.
    /// </summary>
    public static event Action<JsonObject>? Event;

    /// <summary>Starts passing the core's events on. Called once, at start.</summary>
    public static void ListenForEvents()
    {
        if (handler is not null) return;
        handler = json =>
        {
            try
            {
                if (json == IntPtr.Zero) return;
                // Read as the bytes the core wrote, not made into a string first: see CallNode.
                if (JsonNode.Parse(MemoryMarshal.CreateReadOnlySpanFromNullTerminated((byte*)json)) is JsonObject message) Event?.Invoke(message);
            }
            catch (Exception error) { Log.Error("an event from the core could not be read", error); }
        };
        utopia_set_event_handler(Marshal.GetFunctionPointerForDelegate(handler));
    }
}

// ----- Replies -----

internal sealed record DirEntry(string Name, string Path, bool Dir);

internal sealed record FileHit(string Path, int Score);

internal sealed record SearchMatch(int Line, int Col, int Len, string Text, int Pre, int Mlen);

internal sealed record SearchFile(string Path, string Rel, List<SearchMatch> Matches);

internal sealed record SearchReply(List<SearchFile> Files, int Matches, bool Truncated);

internal sealed record GitFile(string Path, string X, string Y, string? Orig, bool Conflict)
{
    public bool IsUntracked => X == "?";
    /// <summary>Something is staged for commit.</summary>
    public bool HasStaged => !IsUntracked && !Conflict && X != ".";
    /// <summary>Something in the working tree is not staged.</summary>
    public bool HasUnstaged => IsUntracked || Conflict || Y != ".";
}

internal sealed record GitStatus(bool Repo, string? Root, string? Branch, string? Oid, string? Upstream, int? Ahead, int? Behind, List<GitFile>? Files)
{
    public static readonly GitStatus None = new(false, null, null, null, null, null, null, null);

    public IReadOnlyList<GitFile> Changed => (IReadOnlyList<GitFile>?)Files ?? [];

    public string BranchLabel
    {
        get
        {
            if (!Repo) return "";
            if (Branch == "(detached)") return (Oid ?? "")[..Math.Min(7, (Oid ?? "").Length)];
            return Branch ?? "";
        }
    }
}

internal sealed record GraphRef(string Name, string Kind);

internal sealed record GraphRow(string Id, List<string> Parents, string Author, string Email, double Time, string Subject,
    List<GraphRef> Refs, int Col, int Color, List<List<int>> Lines)
{
    public bool IsWip => Id == "WIP";
}

internal sealed record GraphLog(List<GraphRow> Rows, int MaxCols, string? Head);

internal sealed record GitRefEntry(string Name, string Full, string Oid, string Upstream, string Track, bool Current, double Time, string Subject);

internal sealed record GitStash(string Name, string Subject, string Oid);

internal sealed record GitRefs(List<GitRefEntry> Local, List<GitRefEntry> Remote, List<GitRefEntry> Tags, List<GitStash> Stashes);

internal sealed record CommitFile(string Status, string Path, string? Orig);

internal sealed record GitRun(int Code, string Out, string Err)
{
    public bool Ok => Code == 0;

    public string Message
    {
        get
        {
            var text = Err.Trim();
            return text.Length == 0 ? Out.Trim() : text;
        }
    }
}

internal sealed record ThemeInfo(string Id, string Name, string Kind, string Source, string Extension);

internal sealed record ThemeReply(string Id, string Name, Dictionary<string, JsonElement> Colors);

internal sealed record InstalledExtension(string Id, string Version, string Name, string Path, List<ThemeInfo> Themes,
    int Grammars, int Snippets, int IconThemes, bool RunsCode);

// ----- Git helpers -----

internal static class Git
{
    /// <summary>Runs git in <paramref name="root"/>, off the window's thread; the completion runs on it.</summary>
    public static void Run(string root, IEnumerable<string> args, Action<GitRun> completion)
    {
        Core.Async<GitRun>("git.run", new { root, args = args.ToArray() }, (result, failure) =>
            completion(result ?? new GitRun(-1, "", failure ?? "git could not be run")));
    }

    public static GitRun RunSync(string root, params string[] args) =>
        Core.Try<GitRun>("git.run", new { root, args }) ?? new GitRun(-1, "", "git could not be run");
}
