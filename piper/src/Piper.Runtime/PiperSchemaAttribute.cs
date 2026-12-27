using System.Reflection;
using System.Text.Json.Nodes;

namespace Piper.Runtime;

/// <summary>
/// What a record's, newtype's or enum variant's <c>requires</c> say of its JSON, as JSON Schema: the compiler puts this
/// on the type, <c>{"fields":{"code":{"minLength":2}},"description":"…"}</c>, and what describes types to others (an
/// OpenAPI document, an MCP server's tools) adds it to its schemas. It's for those who'd send one: the conditions
/// themselves are still checked whenever one is made.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, Inherited = false)]
public sealed class PiperSchemaAttribute(string json) : Attribute
{
    public string Json { get; } = json;

    /// <summary>What's said of <paramref name="type"/>'s fields, by their Piper names, and of the type itself; nothing if there's no attribute.</summary>
    public static (IReadOnlyDictionary<string, JsonObject> Fields, string? Description) Read(Type type)
    {
        if (type.GetCustomAttribute<PiperSchemaAttribute>() is not { } attribute || JsonNode.Parse(attribute.Json) is not JsonObject said)
            return (new Dictionary<string, JsonObject>(), null);
        var fields = (said["fields"] as JsonObject ?? []).Where(f => f.Value is JsonObject).ToDictionary(f => f.Key, f => (JsonObject)f.Value!.DeepClone());
        return (fields, (string?)said["description"]);
    }

    /// <summary>A description with more to say after it.</summary>
    public static string Describe(string? description, string more) => string.IsNullOrEmpty(description) ? more : description + "\n" + more;
}
