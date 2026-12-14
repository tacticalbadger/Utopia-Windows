namespace Utopia.Support;

/// <summary>
/// Reading JSON whose shape is another program's: a language server's, a
/// debug adapter's, an extension's. Nothing here throws on a value that is
/// missing or of another kind; it gives null.
/// </summary>
internal static class JsonX
{
    /// <summary>A member of an object; null when there is none or this is not an object.</summary>
    public static JsonNode? Get(this JsonNode? node, string key) =>
        node is JsonObject o && o.TryGetPropertyValue(key, out var value) ? value : null;

    public static string? AsStr(this JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    public static string? Str(this JsonNode? node, string key) => node.Get(key).AsStr();

    public static int? AsInt(this JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<int>(out var whole)) return whole;
        if (value.TryGetValue<long>(out var wide)) return (int)Math.Clamp(wide, int.MinValue, int.MaxValue);
        if (value.TryGetValue<double>(out var real) && double.IsFinite(real)) return (int)Math.Clamp(real, int.MinValue, int.MaxValue);
        return null;
    }

    public static int? Int(this JsonNode? node, string key) => node.Get(key).AsInt();

    public static double? AsDouble(this JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (value.TryGetValue<double>(out var real)) return real;
        if (value.TryGetValue<long>(out var wide)) return wide;
        return null;
    }

    public static double? Double(this JsonNode? node, string key) => node.Get(key).AsDouble();

    public static bool? AsFlag(this JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    public static bool? Flag(this JsonNode? node, string key) => node.Get(key).AsFlag();

    public static JsonObject? Obj(this JsonNode? node, string key) => node.Get(key) as JsonObject;

    public static JsonArray? Arr(this JsonNode? node, string key) => node.Get(key) as JsonArray;

    /// <summary>The objects in a list; anything else in it is left out.</summary>
    public static IEnumerable<JsonObject> Objects(this JsonArray? list) => list?.OfType<JsonObject>() ?? [];

    public static IEnumerable<string> Strings(this JsonArray? list) =>
        list?.Select(item => item.AsStr()).Where(text => text is not null).Select(text => text!) ?? [];

    /// <summary>
    /// A copy that belongs to nothing. A value can sit in one object or list
    /// only, so what arrived in one message is copied before it goes into another.
    /// </summary>
    public static JsonNode? Copy(this JsonNode? node) => node?.DeepClone();

    /// <summary>A number or a string as text: an id, a code, a token.</summary>
    public static string Text(this JsonNode? node)
    {
        if (node is null) return "";
        if (node.AsStr() is { } text) return text;
        return node.ToJsonString();
    }

    public static JsonObject With(this JsonObject o, string key, JsonNode? value)
    {
        o[key] = value;
        return o;
    }

    /// <summary>An object from pairs, for building a message.</summary>
    public static JsonObject Make(params (string Key, JsonNode? Value)[] pairs)
    {
        var o = new JsonObject();
        foreach (var (key, value) in pairs) o[key] = value;
        return o;
    }

    public static JsonArray List(IEnumerable<JsonNode?> items)
    {
        var list = new JsonArray();
        foreach (var item in items) list.Add(item);
        return list;
    }

    public static JsonArray List(IEnumerable<string> items) => List(items.Select(item => (JsonNode?)JsonValue.Create(item)));

    /// <summary>Parses text; null when it is not JSON.</summary>
    public static JsonNode? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }
}
