using System.Text.Json.Nodes;

namespace Piper.Mcp;

/// <summary>Something wrong with what a tool was asked, or that stopped it, said so the agent can put it right.</summary>
public sealed class ToolException(string message) : Exception(message);

/// <summary>One of a tool's arguments: a <c>string</c>, <c>integer</c> or <c>boolean</c>.</summary>
public sealed record McpParameter(string Name, string Type, string Description, bool Required = false);

/// <summary>A tool: what the client is told about it, and what it does with its arguments.</summary>
public sealed record McpTool(
    string Name, string Title, string Description, IReadOnlyList<McpParameter> Parameters,
    Func<McpArguments, CancellationToken, Task<string>> Run)
{
    /// <summary>Whether it only reads. One that doesn't runs the program's code, which can do anything.</summary>
    public bool ReadOnly { get; init; } = true;

    public JsonObject Describe()
    {
        var properties = new JsonObject();
        foreach (var parameter in Parameters)
            properties[parameter.Name] = new JsonObject { ["type"] = parameter.Type, ["description"] = parameter.Description };
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties, ["additionalProperties"] = false };
        if (Parameters.Any(p => p.Required))
            schema["required"] = new JsonArray([.. Parameters.Where(p => p.Required).Select(p => (JsonNode)p.Name)]);
        return new JsonObject
        {
            ["name"] = Name,
            ["title"] = Title,
            ["description"] = Description,
            ["inputSchema"] = schema,
            ["annotations"] = ReadOnly
                ? new JsonObject { ["readOnlyHint"] = true, ["openWorldHint"] = false }
                : new JsonObject { ["readOnlyHint"] = false, ["destructiveHint"] = true, ["openWorldHint"] = true },
        };
    }

    public Task<string> CallAsync(JsonObject arguments, CancellationToken cancellation)
    {
        foreach (var (name, _) in arguments)
        {
            if (!Parameters.Any(p => p.Name == name))
            {
                throw new ToolException(Parameters.Count == 0
                    ? $"'{Name}' takes no arguments."
                    : $"'{Name}' has no argument '{name}'; it takes {string.Join(", ", Parameters.Select(p => $"'{p.Name}'"))}.");
            }
        }
        foreach (var parameter in Parameters.Where(p => p.Required))
        {
            if (arguments[parameter.Name] is null)
                throw new ToolException($"'{Name}' needs '{parameter.Name}': {parameter.Description}");
        }
        return Run(new McpArguments(arguments), cancellation);
    }
}

/// <summary>A call's arguments, each read as the type it should be; one left out, or null, is null.</summary>
public sealed class McpArguments(JsonObject arguments)
{
    public string? Text(string name) => Read<string>(name, "a string");

    public int? Integer(string name) => arguments[name] is null ? null : Read<int>(name, "a whole number");

    public bool Flag(string name) => arguments[name] is not null && Read<bool>(name, "true or false");

    private T? Read<T>(string name, string what) =>
        arguments[name] switch
        {
            null => default,
            JsonValue value when value.TryGetValue<T>(out var read) => read,
            _ => throw new ToolException($"'{name}' should be {what}."),
        };
}
