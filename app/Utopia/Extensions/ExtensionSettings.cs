namespace Utopia;

/// <summary>
/// Settings for language servers and extensions, in VS Code's own form: a
/// JSON object keyed by dotted names such as "yaml.format.enable". They are
/// read from Utopia's <c>extension-settings.json</c>, and a workspace's own
/// <c>.vscode/settings.json</c> is laid over that.
/// </summary>
internal sealed class ExtensionSettings
{
    public static ExtensionSettings Shared { get; } = new();

    public static string UserFile => Path.Combine(AppPaths.SupportDirectory, "extension-settings.json");

    /// <summary>What was read of each file. Read on more than one thread: the extension host reads its settings before it starts, off the window's.</summary>
    private readonly Dictionary<string, (DateTime Modified, JsonObject Value)> cache = new(Paths.Comparer);

    /// <summary>A settings file as an object. The files may hold comments and trailing commas; the core strips them.</summary>
    private static JsonObject? Parse(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            return Core.CallNode("jsonc.parse", new { text }) as JsonObject;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CoreFailure or JsonException)
        {
            return null;
        }
    }

    private JsonObject Read(string path)
    {
        DateTime modified;
        try
        {
            if (!File.Exists(path)) return [];
            modified = File.GetLastWriteTimeUtc(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return []; }
        lock (cache)
        {
            if (cache.TryGetValue(path, out var known) && known.Modified == modified) return known.Value;
        }
        var nested = Nest(Parse(path) ?? []);
        lock (cache) cache[path] = (modified, nested);
        return nested;
    }

    /// <summary>{"a.b": 1} becomes {"a": {"b": 1}}, merged with anything already nested.</summary>
    public static JsonObject Nest(JsonObject flat)
    {
        var result = new JsonObject();
        void Insert(ReadOnlySpan<string> parts, JsonNode? value, JsonObject into)
        {
            if (parts.Length == 0) return;
            var first = parts[0];
            if (parts.Length == 1)
            {
                if (value is JsonObject incoming)
                {
                    into[first] = into[first] is JsonObject existing ? Merge(existing, Nest(incoming)) : Nest(incoming);
                }
                else
                {
                    into[first] = value.Copy();
                }
                return;
            }
            if (into[first] is not JsonObject child)
            {
                child = [];
                into[first] = child;
            }
            Insert(parts[1..], value, child);
        }
        foreach (var (key, value) in flat)
        {
            Insert(key.Split('.', StringSplitOptions.RemoveEmptyEntries), value, result);
        }
        return result;
    }

    public static JsonObject Merge(JsonObject under, JsonObject over)
    {
        var result = (JsonObject)under.DeepClone();
        foreach (var (key, value) in over)
        {
            result[key] = result[key] is JsonObject b && value is JsonObject o ? Merge(b, o) : value.Copy();
        }
        return result;
    }

    /// <summary>Every setting that applies in a workspace, as a nested object.</summary>
    public JsonObject All(string? workspace)
    {
        var merged = Read(UserFile);
        if (workspace is not null) merged = Merge(merged, Read(Path.Combine(workspace, ".vscode", "settings.json")));
        return merged;
    }

    /// <summary>Saves one setting, by its dotted name, in Utopia's own settings file. Null removes it.</summary>
    public void Set(string key, JsonNode? value)
    {
        var path = UserFile;
        var flat = Parse(path) ?? [];
        if (value is null) flat.Remove(key); else flat[key] = value.Copy();
        try
        {
            var sorted = new JsonObject();
            foreach (var name in flat.Select(pair => pair.Key).Order(StringComparer.Ordinal).ToList()) sorted[name] = flat[name].Copy();
            File.WriteAllText(path, sorted.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("settings: extension-settings.json could not be written", error);
        }
        lock (cache) cache.Remove(path);
    }

    /// <summary>The value at a dotted section, or everything when there is none.</summary>
    public JsonNode? Value(string? section, string? workspace)
    {
        JsonNode? current = All(workspace);
        if (string.IsNullOrEmpty(section)) return current.Copy();
        foreach (var part in section.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Get(part);
            if (current is null) return null;
        }
        return current.Copy();
    }
}
