namespace Utopia;

/// <summary>One problem a language server or an extension reported in a document.</summary>
internal sealed class Diagnostic
{
    public int Line { get; }
    public int Character { get; }
    public int EndLine { get; }
    public int EndCharacter { get; }
    /// <summary>1 error, 2 warning, 3 information, 4 hint.</summary>
    public int Severity { get; }
    public string Message { get; }
    public string Source { get; }
    public string Code { get; }
    /// <summary>As it arrived, to hand back when asking for fixes.</summary>
    public JsonObject Raw { get; }

    private Diagnostic(LspRange range, JsonObject d, string owner)
    {
        Line = range.Start.Line;
        Character = range.Start.Character;
        EndLine = range.End.Line;
        EndCharacter = range.End.Character;
        Severity = d.Int("severity") ?? 1;
        Message = d.Str("message") ?? "";
        Source = d.Str("source") ?? owner;
        Code = d["code"] is JsonValue code ? code.Text() : "";
        Raw = (JsonObject)d.DeepClone();
    }

    public static Diagnostic? From(JsonObject d, string owner) =>
        Lsp.Range(d.Get("range")) is { } range ? new Diagnostic(range, d, owner) : null;

    public Color Color => Severity switch
    {
        1 => T.Of(K.Error),
        2 => T.Of(K.Warning),
        3 => T.Of(K.Accent),
        _ => T.Of(K.Muted),
    };

    public string Symbol => Severity switch
    {
        1 => Icons.Error,
        2 => Icons.Warning,
        _ => Icons.Info,
    };
}

/// <summary>
/// The text that servers, extensions and debuggers print, by channel.
///
/// A channel's text is added to where it is kept. It used to be made
/// again whole for every line: with a few hundred thousand characters
/// kept, each line then cost a copy of them all, and a program that wrote
/// a few thousand lines at once held the window up for a second.
/// </summary>
internal sealed class OutputStore
{
    /// <summary>The most that is kept of a channel. Past it the oldest quarter goes.</summary>
    internal const int Limit = 400_000;

    private sealed class Channel
    {
        public readonly System.Text.StringBuilder Text = new();
        /// <summary>How many characters have gone from the front, ever.</summary>
        public long Dropped;
    }

    public List<string> Order { get; } = [];
    private readonly Dictionary<string, Channel> channels = [];

    /// <summary>Raised with the channel that changed.</summary>
    public event Action<string>? Changed;

    public void Append(string channel, string addition)
    {
        if (addition.Length == 0) return;
        if (!channels.TryGetValue(channel, out var kept))
        {
            Order.Add(channel);
            channels[channel] = kept = new Channel();
        }
        kept.Text.Append(addition);
        if (kept.Text.Length > Limit)
        {
            var cut = kept.Text.Length - Limit * 3 / 4;
            kept.Text.Remove(0, cut);
            kept.Dropped += cut;
        }
        Changed?.Invoke(channel);
    }

    public void Clear(string channel)
    {
        if (channels.TryGetValue(channel, out var kept))
        {
            kept.Dropped += kept.Text.Length;
            kept.Text.Clear();
        }
        Changed?.Invoke(channel);
    }

    public string Contents(string channel) => channels.TryGetValue(channel, out var kept) ? kept.Text.ToString() : "";

    /// <summary>
    /// Where what is kept of a channel starts and ends, counted from the
    /// first character ever written to it. A view that remembers the span
    /// it shows can tell what was added and what has gone, and need not
    /// take the whole text again.
    /// </summary>
    public (long Start, long End) Span(string channel) =>
        channels.TryGetValue(channel, out var kept) ? (kept.Dropped, kept.Dropped + kept.Text.Length) : (0, 0);

    /// <summary>What is kept of a channel from a place on, counted as <see cref="Span"/> counts.</summary>
    public string From(string channel, long position)
    {
        if (!channels.TryGetValue(channel, out var kept)) return "";
        var start = (int)Math.Clamp(position - kept.Dropped, 0, kept.Text.Length);
        return kept.Text.ToString(start, kept.Text.Length - start);
    }
}

/// <summary>A place in a file, for going back to.</summary>
internal readonly record struct CodeLocation(string Path, int Line, int Column);

/// <summary>
/// Code intelligence for one workspace: it starts language servers as files
/// need them, keeps them (and the extension host) up to date with what is
/// being typed, gathers their answers, and holds the problems they report.
/// </summary>
internal sealed class Intelligence
{
    public WorkspaceController Workspace { get; }
    public OutputStore Output { get; } = new();
    /// <summary>The extension host, when it is running.</summary>
    public ICodeProvider? Extensions;

    private readonly Dictionary<string, LanguageServer> servers = [];
    private readonly Dictionary<string, int> attempts = [];
    private readonly HashSet<string> notFound = [];
    private readonly Dictionary<string, WeakReference<EditorPane>> tracked = [];
    private readonly HashSet<string> dirty = [];
    private readonly Debouncer flushDebounce = new(0.25);
    private Dictionary<string, Dictionary<string, List<Diagnostic>>> store = [];
    private readonly Dictionary<string, string> progress = [];
    private readonly List<CodeLocation> history = [];
    private readonly List<CodeLocation> future = [];

    /// <summary>Raised with the address of the document whose problems changed, or null for "any".</summary>
    public event Action<string?>? DiagnosticsChanged;

    public Intelligence(WorkspaceController workspace)
    {
        Workspace = workspace;
        workspace.OnShutdown(StopAll);
        workspace.OnDiskChange(paths =>
        {
            foreach (var server in servers.Values.ToList()) server.FilesChanged(paths);
        });
    }

    // ----- Servers -----

    private LanguageServer? ServerFor(string languageId)
    {
        if (!AppState.Shared.Settings.CodeIntelligence || ServerSpec.ForLanguage(languageId) is not { } spec) return null;
        if (servers.TryGetValue(spec.Id, out var running) && running.State != LanguageServer.Status.Stopped) return running;
        if (attempts.GetValueOrDefault(spec.Id) >= 3) return null;
        if (spec.Resolved is null)
        {
            if (notFound.Add(spec.Id) && spec.Commands.Length > 0)
            {
                var tried = string.Join(", ", spec.Commands.Where(command => command.Length > 0).Select(command => command[0]));
                Log("Utopia", $"No language server for {languageId} was found on this PC (looked for: {tried}).\n");
            }
            return null;
        }
        attempts[spec.Id] = attempts.GetValueOrDefault(spec.Id) + 1;
        if (LanguageServer.Start(spec, Workspace.Path, this) is not { } started) return null;
        servers[spec.Id] = started;
        Workspace.Window?.WorkspaceUpdated(Workspace);
        return started;
    }

    public void ServerBecameReady(LanguageServer server) => Workspace.Window?.WorkspaceUpdated(Workspace);

    public void ServerStopped(LanguageServer server, bool unexpected)
    {
        if (servers.TryGetValue(server.Spec.Id, out var known) && ReferenceEquals(known, server)) servers.Remove(server.Spec.Id);
        ClearDiagnostics(server.Spec.Id);
        progress.Remove(server.Spec.Id);
        Workspace.Window?.WorkspaceUpdated(Workspace);
        if (!unexpected) return;
        // Start it again for the files it was serving, a limited number of times.
        Ui.After(1, () =>
        {
            foreach (var editor in OpenEditors.Where(editor => server.Spec.Languages.Contains(editor.LanguageId))) Sync(editor);
        });
    }

    public void StopAll()
    {
        foreach (var server in servers.Values.ToList()) server.Stop();
        servers.Clear();
    }

    /// <summary>Stops every server and starts afresh for the files that are open.</summary>
    public void Restart()
    {
        StopAll();
        attempts.Clear();
        notFound.Clear();
        store = store.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Where(owner => owner.Key.StartsWith("ext:", StringComparison.Ordinal)).ToDictionary(owner => owner.Key, owner => owner.Value));
        foreach (var editor in OpenEditors) Sync(editor);
        DiagnosticsChanged?.Invoke(null);
    }

    /// <summary>The names of the servers that are running, for the status bar.</summary>
    public List<string> Running => [.. servers.Values.Where(server => server.State != LanguageServer.Status.Stopped).Select(server => server.Spec.Id).Order()];

    public string? StatusText => progress.Values.Order().FirstOrDefault();

    private List<ICodeProvider> ProvidersFor(string languageId)
    {
        var list = new List<ICodeProvider>();
        if (Extensions is not null) list.Add(Extensions);
        if (ServerFor(languageId) is { } server) list.Add(server);
        return list;
    }

    // ----- Documents -----

    public void Opened(EditorPane editor)
    {
        tracked[editor.Uri] = new WeakReference<EditorPane>(editor);
        var held = new WeakReference<EditorPane>(editor);
        Shell.WhenReady(() =>
        {
            if (held.TryGetTarget(out var still)) Sync(still);
        });
    }

    /// <summary>The text changed: providers are told shortly, or at once when asked a question.</summary>
    public void Changed(EditorPane editor)
    {
        dirty.Add(editor.Uri);
        flushDebounce.Call(Flush);
    }

    private void Flush()
    {
        var uris = dirty.ToList();
        dirty.Clear();
        foreach (var uri in uris)
        {
            if (tracked.TryGetValue(uri, out var held) && held.TryGetTarget(out var editor)) Sync(editor);
        }
    }

    private void Sync(EditorPane editor)
    {
        if (!editor.IsTextDocument) return;
        dirty.Remove(editor.Uri);
        foreach (var provider in ProvidersFor(editor.LanguageId))
        {
            provider.Sync(editor.Uri, editor.LanguageId, editor.DocumentVersion, editor.Text);
        }
    }

    public void Saved(EditorPane editor)
    {
        Sync(editor);
        foreach (var provider in ProvidersFor(editor.LanguageId)) provider.Saved(editor.Uri, editor.Text);
    }

    public void Closed(EditorPane editor)
    {
        tracked.Remove(editor.Uri);
        dirty.Remove(editor.Uri);
        Extensions?.Close(editor.Uri);
        foreach (var server in servers.Values) server.Close(editor.Uri);
    }

    /// <summary>Every open document, for a provider that starts late.</summary>
    public List<EditorPane> OpenEditors
    {
        get
        {
            var editors = new List<EditorPane>();
            foreach (var held in tracked.Values)
            {
                if (held.TryGetTarget(out var editor)) editors.Add(editor);
            }
            return editors;
        }
    }

    /// <summary>Gives every provider the current text of every open document.</summary>
    public void ResyncAll()
    {
        foreach (var editor in OpenEditors) Sync(editor);
    }

    /// <summary>Who has reported problems: server ids, and "ext:" names for extensions.</summary>
    public HashSet<string> DiagnosticOwners => [.. store.Values.SelectMany(owners => owners.Keys)];

    public bool HasProvider(Feature feature, EditorPane editor) =>
        ProvidersFor(editor.LanguageId).Any(provider => provider.Offers(feature, editor.LanguageId));

    public HashSet<string> CompletionTriggers(EditorPane editor) =>
        [.. ProvidersFor(editor.LanguageId).SelectMany(provider => provider.CompletionTriggers(editor.LanguageId))];

    public HashSet<string> SignatureTriggers(EditorPane editor) =>
        [.. ProvidersFor(editor.LanguageId).SelectMany(provider => provider.SignatureTriggers(editor.LanguageId))];

    // ----- Asking -----

    /// <summary>
    /// Asks every provider that offers a feature for this document, and gives
    /// back each one's answer. Providers that take too long are left out.
    /// </summary>
    public void Ask(Feature feature, EditorPane editor, int? offset, JsonObject? extra, Action<List<(ICodeProvider Provider, JsonNode Answer)>> completion,
        double timeout = 4)
    {
        Sync(editor);
        var list = ProvidersFor(editor.LanguageId).Where(provider => provider.Offers(feature, editor.LanguageId)).ToList();
        if (list.Count == 0)
        {
            completion([]);
            return;
        }
        var parameters = new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = editor.Uri } };
        if (offset is { } at)
        {
            var p = editor.PositionAt(at);
            parameters["position"] = Lsp.Position(p.Line, p.Character);
        }
        if (extra is not null)
        {
            foreach (var (key, value) in extra) parameters[key] = value.Copy();
        }

        var answers = new List<(int Index, ICodeProvider Provider, JsonNode Answer)>();
        var remaining = list.Count;
        var finished = false;
        void Finish()
        {
            if (finished) return;
            finished = true;
            completion([.. answers.OrderBy(answer => answer.Index).Select(answer => (answer.Provider, answer.Answer))]);
        }
        for (var i = 0; i < list.Count; i++)
        {
            var index = i;
            var provider = list[i];
            provider.Ask(feature, parameters, answer =>
            {
                if (finished) return;
                if (answer is not null) answers.Add((index, provider, answer));
                remaining--;
                if (remaining == 0) Finish();
            });
        }
        Ui.After(timeout, Finish);
    }

    /// <summary>Asks about the whole workspace rather than one document.</summary>
    public void AskWorkspace(Feature feature, JsonObject parameters, Action<List<JsonNode>> completion)
    {
        var list = servers.Values.Where(server => server.State != LanguageServer.Status.Stopped).Cast<ICodeProvider>().ToList();
        if (Extensions is not null) list.Add(Extensions);
        if (list.Count == 0)
        {
            completion([]);
            return;
        }
        var answers = new List<JsonNode>();
        var remaining = list.Count;
        var finished = false;
        void Finish()
        {
            if (finished) return;
            finished = true;
            completion(answers);
        }
        foreach (var provider in list)
        {
            provider.Ask(feature, parameters, answer =>
            {
                if (answer is not null) answers.Add(answer);
                remaining--;
                if (remaining == 0) Finish();
            });
        }
        Ui.After(3, Finish);
    }

    // ----- Problems -----

    public void SetDiagnostics(string owner, string given, IReadOnlyList<JsonObject> items)
    {
        // Providers spell the same file's address in different ways; use one.
        var uri = Lsp.Normal(given);
        var list = items.Select(item => Diagnostic.From(item, owner)).Where(item => item is not null).Select(item => item!).ToList();
        if (list.Count == 0)
        {
            if (store.TryGetValue(uri, out var owners))
            {
                owners.Remove(owner);
                if (owners.Count == 0) store.Remove(uri);
            }
        }
        else
        {
            if (!store.TryGetValue(uri, out var owners)) store[uri] = owners = [];
            owners[owner] = list;
        }
        DiagnosticsChanged?.Invoke(uri);
        Workspace.Window?.WorkspaceUpdated(Workspace);
    }

    public void ClearDiagnostics(string owner)
    {
        foreach (var uri in store.Keys.ToList())
        {
            store[uri].Remove(owner);
            if (store[uri].Count == 0) store.Remove(uri);
        }
        DiagnosticsChanged?.Invoke(null);
    }

    public List<Diagnostic> DiagnosticsFor(string uri) =>
        store.TryGetValue(uri, out var owners)
            ? [.. owners.Values.SelectMany(items => items).OrderBy(item => item.Line).ThenBy(item => item.Character)]
            : [];

    /// <summary>Every document with problems, in order of position within each.</summary>
    public List<(string Uri, List<Diagnostic> Items)> AllDiagnostics =>
        [.. store.Keys.Order(StringComparer.Ordinal).Select(uri => (uri, DiagnosticsFor(uri))).Where(pair => pair.Item2.Count > 0)];

    public (int Errors, int Warnings) Counts
    {
        get
        {
            var errors = 0;
            var warnings = 0;
            foreach (var item in store.Values.SelectMany(owners => owners.Values).SelectMany(items => items))
            {
                if (item.Severity == 1) errors++;
                else if (item.Severity == 2) warnings++;
            }
            return (errors, warnings);
        }
    }

    // ----- Called by providers -----

    public void Log(string channel, string text) => Output.Append(channel, text);

    /// <summary>A message worth a moment in the status bar.</summary>
    public void Note(string message)
    {
        Log("Utopia", message + "\n");
        var line = message.Split('\n')[0];
        if (line.Length > 140) line = line[..140];
        Workspace.Window?.SetStatus(line);
        Ui.After(6, () => Workspace.Window?.ClearStatus(line));
    }

    public void SetProgress(string owner, string? text)
    {
        if (text is null) progress.Remove(owner);
        else progress[owner] = text.Length > 90 ? text[..90] : text;
        Workspace.Window?.WorkspaceUpdated(Workspace);
    }

    /// <summary>Settings a server asks for, by section, from the extension settings.</summary>
    public JsonNode? Configuration(string? section) => ExtensionSettings.Shared.Value(section, Workspace.Path);

    public void Reveal(string path, JsonObject? range)
    {
        var r = Lsp.Range(range);
        Workspace.OpenFile(path, r is { } found ? found.Start.Line + 1 : null, r?.Start.Character);
    }

    // ----- Going places -----

    /// <summary>Remembers where the user is, before jumping somewhere else.</summary>
    public void PushLocation()
    {
        if (Workspace.ActiveEditor is not { } editor) return;
        var p = editor.CursorPosition;
        var here = new CodeLocation(editor.FilePath, p.Line, p.Column - 1);
        if (history.Count == 0 || history[^1] != here) history.Add(here);
        if (history.Count > 100) history.RemoveAt(0);
        future.Clear();
    }

    public void GoBack() => Travel(history, future);

    public void GoForward() => Travel(future, history);

    private void Travel(List<CodeLocation> from, List<CodeLocation> to)
    {
        if (from.Count == 0)
        {
            Ui.Beep();
            return;
        }
        var target = from[^1];
        from.RemoveAt(from.Count - 1);
        if (Workspace.ActiveEditor is { } editor)
        {
            var p = editor.CursorPosition;
            to.Add(new CodeLocation(editor.FilePath, p.Line, p.Column - 1));
        }
        Workspace.OpenFile(target.Path, target.Line, target.Column);
    }

    /// <summary>Opens a location a provider gave, selecting what it points at.</summary>
    public void Open(string uri, JsonObject range)
    {
        if (Lsp.Path(uri) is not { } path || Lsp.Range(range) is not { } r) return;
        PushLocation();
        var length = r.Start.Line == r.End.Line ? Math.Max(0, r.End.Character - r.Start.Character) : 0;
        Workspace.OpenFile(path, r.Start.Line + 1, r.Start.Character, length);
    }

    // ----- Edits across files -----

    /// <summary>
    /// Applies a workspace edit: text changes to any number of files, and
    /// files created, renamed or deleted. Open files change in their editors
    /// (and can be undone there); others are rewritten on disk.
    /// </summary>
    public bool Apply(JsonObject edit)
    {
        var ok = true;
        if (edit.Arr("documentChanges") is { } changes)
        {
            foreach (var change in changes.Objects())
            {
                switch (change.Str("kind"))
                {
                    case "create":
                        if (Lsp.Path(change.Str("uri")) is { } created && !File.Exists(created))
                        {
                            ok = Try(() =>
                            {
                                Directory.CreateDirectory(Paths.Parent(created));
                                File.WriteAllBytes(created, []);
                            }) && ok;
                        }
                        break;
                    case "rename":
                        if (Lsp.Path(change.Str("oldUri")) is { } from && Lsp.Path(change.Str("newUri")) is { } to)
                        {
                            ok = Try(() =>
                            {
                                if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
                            }) && ok;
                        }
                        break;
                    case "delete":
                        if (Lsp.Path(change.Str("uri")) is { } deleted) ok = RecycleBin.Send(deleted) is null && ok;
                        break;
                    default:
                        if (change.Obj("textDocument").Str("uri") is { } uri && change.Arr("edits") is { } edits)
                        {
                            ok = Apply([.. edits.Objects()], uri) && ok;
                        }
                        break;
                }
            }
        }
        else if (edit.Obj("changes") is { } byFile)
        {
            foreach (var (uri, edits) in byFile)
            {
                ok = Apply([.. (edits as JsonArray).Objects()], uri) && ok;
            }
        }
        return ok;
    }

    private static bool Try(Action work)
    {
        try
        {
            work();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public bool Apply(IReadOnlyList<JsonObject> edits, string uri)
    {
        if (edits.Count == 0) return true;
        if (Lsp.Path(uri) is not { } path) return false;
        if (Workspace.ExistingPane(PaneRef.Editor(path)) is EditorPane editor)
        {
            editor.Apply(edits);
            return true;
        }
        return Try(() =>
        {
            var text = File.ReadAllText(path);
            File.WriteAllText(path, TextEdits.Apply(edits, text));
        });
    }
}

/// <summary>Applying the protocol's text edits to plain text.</summary>
internal static class TextEdits
{
    /// <summary>The offset of the start of every line.</summary>
    public static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n') starts.Add(i + 1);
        }
        return starts;
    }

    public static int Offset(string text, int line, int character, List<int> starts)
    {
        if (line < 0) return 0;
        if (line >= starts.Count) return text.Length;
        var lineEnd = line + 1 < starts.Count ? starts[line + 1] - 1 : text.Length;
        // A line of a file with Windows line endings ends before its "\r".
        if (lineEnd > starts[line] && lineEnd <= text.Length && lineEnd - 1 >= 0 && lineEnd - 1 < text.Length && text[lineEnd - 1] == '\r' && line + 1 < starts.Count)
        {
            lineEnd--;
        }
        return Math.Min(Math.Max(starts[line] + Math.Max(0, character), starts[line]), Math.Max(lineEnd, starts[line]));
    }

    /// <summary>
    /// The edits as places in the text, last first, so applying them in that
    /// order leaves the earlier places valid.
    /// </summary>
    public static List<(int Start, int Length, string Text)> Ranges(IReadOnlyList<JsonObject> edits, Func<int, int, int> offset)
    {
        var mapped = new List<(int Index, int Start, int Length, string Text)>();
        for (var i = 0; i < edits.Count; i++)
        {
            var edit = edits[i];
            if (Lsp.Range(edit.Get("range") ?? edit.Get("replace") ?? edit.Get("insert")) is not { } range) continue;
            var from = offset(range.Start.Line, range.Start.Character);
            var to = offset(range.End.Line, range.End.Character);
            mapped.Add((i, from, Math.Max(0, to - from), edit.Str("newText") ?? ""));
        }
        // Edits at one spot keep the order they were given in.
        mapped.Sort((a, b) => a.Start != b.Start ? b.Start.CompareTo(a.Start) : b.Index.CompareTo(a.Index));
        return [.. mapped.Select(item => (item.Start, item.Length, item.Text))];
    }

    public static string Apply(IReadOnlyList<JsonObject> edits, string text)
    {
        var starts = LineStarts(text);
        var result = new System.Text.StringBuilder(text);
        foreach (var (start, length, replacement) in Ranges(edits, (line, character) => Offset(text, line, character, starts)))
        {
            if (start + length > result.Length) continue;
            result.Remove(start, length).Insert(start, replacement);
        }
        return result.ToString();
    }
}
