namespace Utopia;

/// <summary>What code intelligence can be asked for.</summary>
internal enum Feature
{
    Completion, Hover, Definition, TypeDefinition, Implementation, References,
    DocumentSymbol, WorkspaceSymbol, CodeAction, Formatting, Rename, SignatureHelp,
}

internal static class Features
{
    public static string RawValue(this Feature feature)
    {
        var name = feature.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>The language-server method for it.</summary>
    public static string Method(this Feature feature) =>
        feature == Feature.WorkspaceSymbol ? "workspace/symbol" : $"textDocument/{feature.RawValue()}";

    /// <summary>Where a server says whether it offers it.</summary>
    public static string Capability(this Feature feature) =>
        feature == Feature.Formatting ? "documentFormattingProvider" : $"{feature.RawValue()}Provider";
}

/// <summary>
/// Something that answers code-intelligence questions about documents: a
/// language server, or the extension host on behalf of its extensions.
/// </summary>
internal interface ICodeProvider
{
    string Name { get; }
    bool Offers(Feature feature, string languageId);
    HashSet<string> CompletionTriggers(string languageId);
    HashSet<string> SignatureTriggers(string languageId);
    /// <summary>Makes sure the provider has this text for the document, opening it if need be.</summary>
    void Sync(string uri, string languageId, int version, string text);
    void Saved(string uri, string text);
    void Close(string uri);
    /// <summary>
    /// Asks a question. The parameters are in the language-server protocol's
    /// shape, and so is the answer; null means "nothing to say".
    /// </summary>
    void Ask(Feature feature, JsonObject parameters, Action<JsonNode?> completion);
    void ResolveCompletion(JsonObject item, Action<JsonObject> completion);
    void ResolveCodeAction(JsonObject action, Action<JsonObject> completion);
    void Execute(JsonObject command);
}

internal readonly record struct LspPosition(int Line, int Character);

internal readonly record struct LspRange(LspPosition Start, LspPosition End);

internal static class Lsp
{
    public static string Uri(string path) => Paths.ToUri(path);

    public static string? Path(string? uri) => Paths.FromUri(uri);

    /// <summary>The one spelling of a file's address the app keeps things under, whatever a provider wrote.</summary>
    public static string Normal(string uri) => Path(uri) is { } path ? Uri(path) : uri;

    public static LspPosition? Position(JsonNode? value) =>
        value.Int("line") is { } line && value.Int("character") is { } character ? new LspPosition(line, character) : null;

    public static LspRange? Range(JsonNode? value) =>
        Position(value.Get("start")) is { } start && Position(value.Get("end")) is { } end ? new LspRange(start, end) : null;

    public static JsonObject Position(int line, int character) => new() { ["line"] = line, ["character"] = character };

    public static JsonObject Range(int startLine, int startCharacter, int endLine, int endCharacter) => new()
    {
        ["start"] = Position(startLine, startCharacter),
        ["end"] = Position(endLine, endCharacter),
    };

    /// <summary>A location, whichever of the protocol's shapes it came in.</summary>
    public static (string Uri, JsonObject Range)? Location(JsonNode? value)
    {
        if (value is not JsonObject) return null;
        if (value.Str("uri") is { } uri && value.Obj("range") is { } range) return (uri, range);
        if (value.Str("targetUri") is { } target && (value.Obj("targetSelectionRange") ?? value.Obj("targetRange")) is { } targetRange)
        {
            return (target, targetRange);
        }
        return null;
    }

    public static List<(string Uri, JsonObject Range)> Locations(JsonNode? value)
    {
        var found = new List<(string, JsonObject)>();
        if (value is JsonArray list)
        {
            foreach (var item in list)
            {
                if (Location(item) is { } location) found.Add(location);
            }
        }
        else if (Location(value) is { } single)
        {
            found.Add(single);
        }
        return found;
    }

    /// <summary>Plain text from the protocol's several ways of carrying documentation.</summary>
    public static string Markup(JsonNode? value)
    {
        if (value.AsStr() is { } text) return text;
        if (value is JsonObject o)
        {
            if (o.Str("language") is { } language && o.Str("value") is { } code) return $"```{language}\n{code}\n```";
            return o.Str("value") ?? "";
        }
        if (value is JsonArray list) return string.Join("\n\n", list.Select(Markup).Where(part => part.Length > 0));
        return "";
    }
}

/// <summary>Maps file names to the language ids that servers and extensions use.</summary>
internal static class LanguageId
{
    /// <summary>Languages that extensions add: id, file extensions, exact file names.</summary>
    public static List<(string Id, List<string> Extensions, List<string> Names)> Contributed = [];

    private static readonly Dictionary<string, string> ByExtension = new()
    {
        ["swift"] = "swift", ["rs"] = "rust", ["c"] = "c", ["h"] = "c", ["cpp"] = "cpp", ["cc"] = "cpp", ["cxx"] = "cpp", ["hpp"] = "cpp", ["hh"] = "cpp",
        ["hxx"] = "cpp", ["m"] = "objective-c", ["mm"] = "objective-cpp", ["py"] = "python", ["pyi"] = "python", ["js"] = "javascript",
        ["mjs"] = "javascript", ["cjs"] = "javascript", ["jsx"] = "javascriptreact", ["ts"] = "typescript", ["mts"] = "typescript",
        ["cts"] = "typescript", ["tsx"] = "typescriptreact", ["go"] = "go", ["json"] = "json", ["jsonc"] = "jsonc", ["yaml"] = "yaml",
        ["yml"] = "yaml", ["html"] = "html", ["htm"] = "html", ["css"] = "css", ["scss"] = "scss", ["less"] = "less", ["md"] = "markdown",
        ["markdown"] = "markdown", ["sh"] = "shellscript", ["bash"] = "shellscript", ["zsh"] = "shellscript", ["lua"] = "lua", ["zig"] = "zig",
        ["rb"] = "ruby", ["java"] = "java", ["kt"] = "kotlin", ["kts"] = "kotlin", ["cs"] = "csharp", ["php"] = "php", ["toml"] = "toml",
        ["xml"] = "xml", ["sql"] = "sql", ["dart"] = "dart", ["ex"] = "elixir", ["exs"] = "elixir", ["hs"] = "haskell", ["tf"] = "terraform",
        ["vue"] = "vue", ["svelte"] = "svelte", ["ps1"] = "powershell", ["psm1"] = "powershell", ["psd1"] = "powershell", ["r"] = "r",
        ["nix"] = "nix", ["gd"] = "gdscript", ["bicep"] = "bicep",
        ["txt"] = "plaintext", ["tex"] = "latex", ["scala"] = "scala", ["erl"] = "erlang", ["clj"] = "clojure", ["fs"] = "fsharp",
        ["xaml"] = "xml", ["csproj"] = "xml", ["props"] = "xml", ["targets"] = "xml", ["bat"] = "bat", ["cmd"] = "bat", ["iss"] = "ini",
    };

    private static readonly Dictionary<string, string> ByName = new()
    {
        ["Dockerfile"] = "dockerfile", ["Makefile"] = "makefile", ["makefile"] = "makefile", ["CMakeLists.txt"] = "cmake",
        ["Cargo.lock"] = "toml", ["Package.resolved"] = "json", [".gitignore"] = "ignore", ["Gemfile"] = "ruby", ["Rakefile"] = "ruby",
    };

    public static string ForPath(string path)
    {
        var name = Paths.Name(path);
        var extension = Paths.Extension(path);
        foreach (var language in Contributed)
        {
            if (language.Names.Contains(name) || (extension.Length > 0 && language.Extensions.Contains("." + extension))) return language.Id;
        }
        if (ByName.TryGetValue(name, out var id)) return id;
        return ByExtension.GetValueOrDefault(extension, "plaintext");
    }
}

/// <summary>A language server Utopia knows how to start.</summary>
/// <param name="Commands">Command lines to try, in order; the first whose program exists is used.</param>
internal sealed record ServerSpec(string Id, string[] Languages, string[][] Commands)
{
    public static readonly ServerSpec[] Builtin =
    [
        new("sourcekit-lsp", ["swift"], [["sourcekit-lsp"]]),
        new("clangd", ["c", "cpp", "objective-c", "objective-cpp"], [["clangd", "--background-index"]]),
        new("rust-analyzer", ["rust"], [["rust-analyzer"]]),
        new("gopls", ["go"], [["gopls"]]),
        new("python", ["python"], [["basedpyright-langserver", "--stdio"], ["pyright-langserver", "--stdio"], ["pylsp"], ["ruff", "server"]]),
        new("typescript", ["typescript", "typescriptreact", "javascript", "javascriptreact"],
            [["vtsls", "--stdio"], ["typescript-language-server", "--stdio"]]),
        new("json", ["json", "jsonc"], [["vscode-json-language-server", "--stdio"]]),
        new("html", ["html"], [["vscode-html-language-server", "--stdio"]]),
        new("css", ["css", "scss", "less"], [["vscode-css-language-server", "--stdio"]]),
        new("yaml", ["yaml"], [["yaml-language-server", "--stdio"]]),
        new("bash", ["shellscript"], [["bash-language-server", "start"]]),
        new("powershell", ["powershell"], []),
        new("lua", ["lua"], [["lua-language-server"]]),
        new("zig", ["zig"], [["zls"]]),
        new("ruby", ["ruby"], [["ruby-lsp"], ["solargraph", "stdio"]]),
        new("toml", ["toml"], [["taplo", "lsp", "stdio"]]),
        new("php", ["php"], [["intelephense", "--stdio"], ["phpactor", "language-server"]]),
        new("csharp", ["csharp"], [["csharp-ls"], ["OmniSharp", "-lsp"]]),
        new("dart", ["dart"], [["dart", "language-server"]]),
        new("elixir", ["elixir"], [["elixir-ls"], ["expert"]]),
        new("haskell", ["haskell"], [["haskell-language-server-wrapper", "--lsp"]]),
        new("terraform", ["terraform"], [["terraform-ls", "serve"]]),
        new("kotlin", ["kotlin"], [["kotlin-language-server"], ["kotlin-lsp", "--stdio"]]),
        new("java", ["java"], [["jdtls"]]),
        new("nix", ["nix"], [["nil"], ["nixd"]]),
        new("gdscript", [], []),
    ];

    /// <summary>The server for a language: the user's own if they set one, else a built-in one.</summary>
    public static ServerSpec? ForLanguage(string languageId)
    {
        if (AppState.Shared.Settings.LanguageServers.TryGetValue(languageId, out var line) && line.Trim().Length > 0)
        {
            return new ServerSpec($"user-{languageId}", [languageId], [[.. Shell.Words(line)]]);
        }
        return Builtin.FirstOrDefault(spec => spec.Languages.Contains(languageId));
    }

    /// <summary>The first command whose program is installed.</summary>
    public (string Program, string[] Args)? Resolved
    {
        get
        {
            foreach (var command in Commands)
            {
                if (command.Length == 0 || Shell.Which(command[0]) is not { } program) continue;
                return (program, command[1..]);
            }
            return null;
        }
    }
}

/// <summary>One running language server, for one workspace.</summary>
internal sealed class LanguageServer : ICodeProvider
{
    public enum Status { Starting, Ready, Stopped }

    public ServerSpec Spec { get; }
    public string Root { get; }
    public Status State { get; private set; } = Status.Starting;

    private RpcPeer? peer;
    private JsonObject capabilities = [];
    private readonly HashSet<string> registered = [];
    private List<Action> waiting = [];
    private readonly Dictionary<string, int> open = [];
    private readonly Intelligence intelligence;
    private readonly Dictionary<string, string> progress = [];

    public string Name => Spec.Id;

    private LanguageServer(ServerSpec spec, string root, Intelligence intelligence)
    {
        Spec = spec;
        Root = root;
        this.intelligence = intelligence;
    }

    /// <summary>Starts the server; null when its program is not installed or could not be started.</summary>
    public static LanguageServer? Start(ServerSpec spec, string root, Intelligence intelligence)
    {
        if (spec.Resolved is not var (program, args)) return null;
        var server = new LanguageServer(spec, root, intelligence);
        try
        {
            var transport = Transport.Start(program, args, root);
            var peer = new RpcPeer(transport);
            server.peer = peer;
            transport.OnStderr = server.Log;
            transport.OnExit = server.Exited;
            peer.OnNotification = server.Notified;
            peer.OnRequest = server.Requested;
            server.Log($"Started {program} {string.Join(' ', args)}\n");
            server.Initialize();
            return server;
        }
        catch (CoreFailure error)
        {
            intelligence.Log(spec.Id, $"Could not start: {error.Message}\n");
            return null;
        }
    }

    private void Log(string text) => intelligence.Log(Spec.Id, text);

    private JsonArray Folders() => [new JsonObject { ["uri"] = Lsp.Uri(Root), ["name"] = Paths.Name(Root) }];

    private void Initialize()
    {
        var parameters = new JsonObject
        {
            ["processId"] = Environment.ProcessId,
            ["clientInfo"] = new JsonObject { ["name"] = "Utopia", ["version"] = AppVersion.Current.Version },
            ["rootPath"] = Root,
            ["rootUri"] = Lsp.Uri(Root),
            ["workspaceFolders"] = Folders(),
            ["capabilities"] = JsonNode.Parse(ClientCapabilities),
        };
        peer?.Request("initialize", parameters, (value, failure) =>
        {
            if (failure is not null)
            {
                Log($"initialize failed: {failure.Message}\n");
                Stop();
                return;
            }
            capabilities = value.Obj("capabilities")?.Copy() as JsonObject ?? [];
            peer?.Notify("initialized", new JsonObject());
            State = Status.Ready;
            var work = waiting;
            waiting = [];
            foreach (var item in work) item();
            intelligence.ServerBecameReady(this);
        });
    }

    private const string ClientCapabilities = """
        {
          "general": {"positionEncodings": ["utf-16"]},
          "textDocument": {
            "synchronization": {"didSave": true, "dynamicRegistration": false},
            "completion": {
              "completionItem": {
                "snippetSupport": true, "documentationFormat": ["markdown", "plaintext"], "deprecatedSupport": true,
                "insertReplaceSupport": true, "labelDetailsSupport": true,
                "resolveSupport": {"properties": ["documentation", "detail", "additionalTextEdits"]}
              },
              "contextSupport": true
            },
            "hover": {"contentFormat": ["markdown", "plaintext"]},
            "signatureHelp": {
              "signatureInformation": {"documentationFormat": ["markdown", "plaintext"], "parameterInformation": {"labelOffsetSupport": true},
                                       "activeParameterSupport": true},
              "contextSupport": true
            },
            "definition": {"linkSupport": true}, "typeDefinition": {"linkSupport": true}, "implementation": {"linkSupport": true},
            "references": {},
            "documentSymbol": {"hierarchicalDocumentSymbolSupport": true},
            "codeAction": {
              "codeActionLiteralSupport": {"codeActionKind": {"valueSet": ["", "quickfix", "refactor", "refactor.extract", "refactor.inline",
                                                                           "refactor.rewrite", "source", "source.organizeImports"]}},
              "resolveSupport": {"properties": ["edit"]}, "dataSupport": true, "isPreferredSupport": true
            },
            "formatting": {}, "rename": {"prepareSupport": false},
            "publishDiagnostics": {"relatedInformation": true, "versionSupport": true, "codeDescriptionSupport": true,
                                   "tagSupport": {"valueSet": [1, 2]}}
          },
          "workspace": {
            "applyEdit": true, "configuration": true, "workspaceFolders": true,
            "workspaceEdit": {"documentChanges": true, "resourceOperations": ["create", "rename", "delete"]},
            "symbol": {}, "executeCommand": {},
            "didChangeWatchedFiles": {"dynamicRegistration": true}
          },
          "window": {"workDoneProgress": true, "showMessage": {}, "showDocument": {"support": true}}
        }
        """;

    /// <summary>Runs work once the server has answered <c>initialize</c>.</summary>
    private void WhenReady(Action work)
    {
        switch (State)
        {
            case Status.Ready: work(); break;
            case Status.Starting: waiting.Add(work); break;
        }
    }

    public void Stop()
    {
        if (State == Status.Stopped) return;
        var wasReady = State == Status.Ready;
        State = Status.Stopped;
        waiting = [];
        if (wasReady)
        {
            // Ask nicely first; the transport is stopped a moment later regardless.
            var current = peer;
            current?.Request("shutdown", null, (_, _) => current.Notify("exit"));
            var transport = current?.Transport;
            Ui.After(1.5, () => transport?.Stop());
        }
        else
        {
            peer?.Transport.Stop();
        }
        peer?.FailAll("The language server stopped");
    }

    private void Exited(int? code)
    {
        Log($"Exited{(code is { } value ? $" with code {value}" : "")}\n");
        var unexpected = State != Status.Stopped;
        State = Status.Stopped;
        peer?.FailAll("The language server exited");
        intelligence.ServerStopped(this, unexpected);
    }

    // ----- From the server -----

    private void Notified(string method, JsonNode? p)
    {
        switch (method)
        {
            case "textDocument/publishDiagnostics":
                if (p.Str("uri") is { } uri)
                {
                    intelligence.SetDiagnostics(Spec.Id, uri, [.. p.Arr("diagnostics").Objects()]);
                }
                break;
            case "window/logMessage":
                if (p.Str("message") is { } logged) Log(logged + "\n");
                break;
            case "window/showMessage":
                if (p.Str("message") is { } shown)
                {
                    Log(shown + "\n");
                    intelligence.Note($"{Spec.Id}: {shown}");
                }
                break;
            case "$/progress":
                if (p.Obj("value") is not { } value) return;
                var token = p.Get("token").Text();
                switch (value.Str("kind"))
                {
                    case "begin":
                        progress[token] = value.Str("title") ?? Spec.Id;
                        intelligence.SetProgress(Spec.Id, string.Join(": ", new[] { progress[token], value.Str("message") }.Where(part => part is not null)));
                        break;
                    case "report":
                        if (value.Str("message") is { } message)
                        {
                            intelligence.SetProgress(Spec.Id, string.Join(": ", new[] { progress.GetValueOrDefault(token), message }.Where(part => part is not null)));
                        }
                        break;
                    default:
                        progress.Remove(token);
                        if (progress.Count == 0) intelligence.SetProgress(Spec.Id, null);
                        break;
                }
                break;
        }
    }

    private void Requested(string method, JsonNode? p, Action<JsonNode?, RpcFailure?> reply)
    {
        switch (method)
        {
            case "workspace/configuration":
                reply(JsonX.List(p.Arr("items").Objects().Select(item => intelligence.Configuration(item.Str("section")))), null);
                break;
            case "client/registerCapability":
                foreach (var registration in p.Arr("registrations").Objects())
                {
                    if (registration.Str("method") is { } name) registered.Add(name);
                }
                reply(null, null);
                break;
            case "client/unregisterCapability":
                foreach (var registration in (p.Arr("unregisterations") ?? p.Arr("unregistrations")).Objects())
                {
                    if (registration.Str("method") is { } name) registered.Remove(name);
                }
                reply(null, null);
                break;
            case "window/workDoneProgress/create" or "workspace/semanticTokens/refresh" or "workspace/inlayHint/refresh"
                or "workspace/codeLens/refresh" or "workspace/diagnostic/refresh" or "workspace/inlineValue/refresh":
                reply(null, null);
                break;
            case "workspace/applyEdit":
                var applied = p.Obj("edit") is { } edit && intelligence.Apply(edit);
                reply(new JsonObject { ["applied"] = applied }, null);
                break;
            case "workspace/workspaceFolders":
                reply(Folders(), null);
                break;
            case "window/showMessageRequest":
                if (p.Str("message") is { } message) intelligence.Note($"{Spec.Id}: {message}");
                reply(null, null);
                break;
            case "window/showDocument":
                if (Lsp.Path(p.Str("uri")) is { } path)
                {
                    intelligence.Reveal(path, p.Obj("selection"));
                    reply(new JsonObject { ["success"] = true }, null);
                }
                else
                {
                    reply(new JsonObject { ["success"] = false }, null);
                }
                break;
            default:
                reply(null, new RpcFailure(-32601, $"{method} is not supported"));
                break;
        }
    }

    // ----- ICodeProvider -----

    private bool Has(string key) => capabilities[key] switch
    {
        JsonValue value => value.AsFlag() ?? false,
        JsonObject => true,
        _ => false,
    };

    public bool Offers(Feature feature, string languageId)
    {
        if (State == Status.Stopped || !Spec.Languages.Contains(languageId)) return false;
        // Until the server has said what it can do, assume it can.
        if (State == Status.Starting) return true;
        return Has(feature.Capability()) || registered.Contains(feature.Method());
    }

    private HashSet<string> Triggers(string key) => [.. capabilities.Obj(key).Arr("triggerCharacters").Strings()];

    public HashSet<string> CompletionTriggers(string languageId) => Triggers("completionProvider");

    public HashSet<string> SignatureTriggers(string languageId) => Triggers("signatureHelpProvider");

    public void Sync(string uri, string languageId, int version, string text)
    {
        if (State == Status.Stopped) return;
        if (open.TryGetValue(uri, out var known))
        {
            if (known == version) return;
            open[uri] = version;
            WhenReady(() => peer?.Notify("textDocument/didChange", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["version"] = version },
                ["contentChanges"] = new JsonArray(new JsonObject { ["text"] = text }),
            }));
        }
        else
        {
            open[uri] = version;
            WhenReady(() => peer?.Notify("textDocument/didOpen", new JsonObject
            {
                ["textDocument"] = new JsonObject { ["uri"] = uri, ["languageId"] = languageId, ["version"] = version, ["text"] = text },
            }));
        }
    }

    public void Saved(string uri, string text)
    {
        if (!open.ContainsKey(uri)) return;
        WhenReady(() => peer?.Notify("textDocument/didSave", new JsonObject
        {
            ["textDocument"] = new JsonObject { ["uri"] = uri },
            ["text"] = text,
        }));
    }

    public void Close(string uri)
    {
        if (!open.Remove(uri)) return;
        WhenReady(() => peer?.Notify("textDocument/didClose", new JsonObject { ["textDocument"] = new JsonObject { ["uri"] = uri } }));
    }

    public void Ask(Feature feature, JsonObject parameters, Action<JsonNode?> completion)
    {
        if (State == Status.Stopped)
        {
            completion(null);
            return;
        }
        var sent = false;
        WhenReady(() =>
        {
            sent = true;
            if (peer is null)
            {
                completion(null);
                return;
            }
            peer.Request(feature.Method(), parameters.Copy(), (value, _) => completion(value));
        });
        _ = sent;
    }

    public void ResolveCompletion(JsonObject item, Action<JsonObject> completion)
    {
        var resolves = capabilities.Obj("completionProvider").Flag("resolveProvider") ?? false;
        if (!resolves || State != Status.Ready || peer is null)
        {
            completion(item);
            return;
        }
        peer.Request("completionItem/resolve", item.Copy(), (value, _) => completion(value as JsonObject ?? item));
    }

    public void ResolveCodeAction(JsonObject action, Action<JsonObject> completion)
    {
        var resolves = capabilities.Obj("codeActionProvider").Flag("resolveProvider") ?? false;
        if (!resolves || State != Status.Ready || peer is null)
        {
            completion(action);
            return;
        }
        peer.Request("codeAction/resolve", action.Copy(), (value, _) => completion(value as JsonObject ?? action));
    }

    public void Execute(JsonObject command)
    {
        if (command.Str("command") is not { } id) return;
        var arguments = command["arguments"].Copy() ?? new JsonArray();
        WhenReady(() => peer?.Request("workspace/executeCommand", new JsonObject { ["command"] = id, ["arguments"] = arguments }, (_, _) => { }));
    }

    /// <summary>Tells the server that files it is watching changed on disk.</summary>
    public void FilesChanged(IReadOnlyList<string> paths)
    {
        if (State != Status.Ready || !registered.Contains("workspace/didChangeWatchedFiles")) return;
        var changes = new JsonArray();
        foreach (var path in paths.Take(200))
        {
            changes.Add(new JsonObject { ["uri"] = Lsp.Uri(path), ["type"] = File.Exists(path) || Directory.Exists(path) ? 2 : 3 });
        }
        peer?.Notify("workspace/didChangeWatchedFiles", new JsonObject { ["changes"] = changes });
    }
}
