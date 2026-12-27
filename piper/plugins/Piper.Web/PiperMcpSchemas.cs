using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Piper.Runtime;

namespace Piper.Web;

/// <summary>
/// JSON schemas for what a tool takes and answers, describing types as they're written in JSON with the app's options.
/// .NET's own schema writer sees only "anything" behind a converter, and Piper's types have them, so it's used for the
/// simple values, and this for what's made of them: an Option is its value or null, a newtype its value, an enum its
/// variants (a name, or an object with <c>kind</c> and its fields), and a record its fields.
/// <para>
/// A type is written out where it's used, as not every client follows references; only one that contains itself (a
/// tree) is written once, in <c>$defs</c>. So a writer is for one schema.
/// </para>
/// </summary>
/// <param name="options">How the app reads and writes JSON.</param>
/// <param name="reading">For what's read (a tool's arguments), so a property that can't be set is left out, rather than for what's written.</param>
internal sealed class PiperMcpSchemas(JsonSerializerOptions options, bool reading)
{
    // The app reads a number from a string too, as web JSON does, which would say every number may be either.
    private readonly JsonSerializerOptions _values = new(options) { NumberHandling = JsonNumberHandling.Strict };

    private readonly List<Type> _within = [];
    private readonly HashSet<Type> _recursive = [];
    private readonly Dictionary<string, JsonObject> _definitions = [];
    private readonly NullabilityInfoContext _nullability = new();

    /// <summary>The schema of <paramref name="type"/>. Its recursive types are in <see cref="AddDefinitions"/>.</summary>
    public JsonObject Of(Type type)
    {
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return OrNull(Of(underlying));
        if (OptionValue(type) is { } value)
            return OrNull(Of(value));
        if (PiperNewtype.ValueType(type) is { } newtype)
        {
            var (limits, about) = Requires(type);
            return Limited(Limited(Of(newtype), limits.Values.FirstOrDefault()), about);
        }

        if (_within.Contains(type))
        {
            _recursive.Add(type);
            return Reference(type);
        }
        _within.Add(type);
        try
        {
            var schema = Write(type);
            if (!_recursive.Contains(type))
                return schema;
            _definitions[DefinitionName(type)] = schema;
            return Reference(type);
        }
        finally
        {
            _within.RemoveAt(_within.Count - 1);
        }
    }

    /// <summary>Adds the types that contain themselves to a finished schema, whose references are to them.</summary>
    public void AddDefinitions(JsonObject schema)
    {
        if (_definitions.Count > 0)
            schema["$defs"] = new JsonObject(_definitions.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d => KeyValuePair.Create(d.Key, (JsonNode?)d.Value.DeepClone())));
    }

    /// <summary>Whether a schema is an object's, through a reference to a type that contains itself.</summary>
    public bool IsObject(JsonObject schema) =>
        McpText(schema["$ref"]) is { } reference
            ? _definitions.TryGetValue(Unescape(reference["#/$defs/".Length..]), out var definition) && IsObject(definition)
            : McpText(schema["type"]) == "object";

    private static string? McpText(JsonNode? node) => Piper.Mcp.McpProtocol.Text(node);

    private JsonObject Write(Type type)
    {
        if (new PiperEnumJsonConverterFactory().CanConvert(type))
            return Enum(type);
        if (HasPiperRecordConverter(type))
            return Limited(Object(Fields(type)), Requires(type).Description);

        JsonTypeInfo info;
        try
        {
            info = options.GetTypeInfo(type);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException)
        {
            return [];   // JSON can't write it: nothing to say of it
        }
        switch (info.Kind)
        {
            case JsonTypeInfoKind.Object when info.PolymorphismOptions is null:
                return Object(Properties(info));
            case JsonTypeInfoKind.Enumerable when info.ElementType is { } element:
                return new JsonObject { ["type"] = "array", ["items"] = Of(element) };
            case JsonTypeInfoKind.Dictionary when info.ElementType is { } element:
                return new JsonObject { ["type"] = "object", ["additionalProperties"] = Of(element) };
            case JsonTypeInfoKind.None:
                return Simple(type);
            default:
                return [];
        }
    }

    /// <summary>A simple value's, as .NET describes it, but for a time it says is in a form it may not be.</summary>
    private JsonObject Simple(Type type)
    {
        // JSON Schema's `time` has a time zone, which a TimeOnly never does, and refuses in what it reads.
        if (type == typeof(TimeOnly))
            return new JsonObject { ["type"] = "string", ["description"] = "A time of day, such as 09:30:00." };
        var schema = _values.GetJsonSchemaAsNode(type, new JsonSchemaExporterOptions { TreatNullObliviousAsNonNullable = true }) as JsonObject ?? [];
        // Its `date-time` has one too, but a DateTime that doesn't say whether it's UTC is written without, and a client
        // that checks answers would refuse it.
        if (type == typeof(DateTime) && !reading)
        {
            schema.Remove("format");
            schema["description"] = "A date and time, such as 2026-12-27T09:30:00Z; its time zone may not be given.";
        }
        return schema;
    }

    private sealed record Field(string Name, JsonObject Schema, bool Required, JsonNode? Default);

    private static JsonObject Object(IEnumerable<Field> fields)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var field in fields)
        {
            if (field.Default is not null)
                field.Schema["default"] = field.Default;
            properties[field.Name] = field.Schema;
            if (field.Required)
                required.Add(field.Name);
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Count > 0)
            schema["required"] = required;
        return schema;
    }

    /// <summary>
    /// Only fieldless variants are one of their names, a string; one with fields is an object with <c>kind</c>, its name.
    /// </summary>
    private JsonObject Enum(Type type)
    {
        static JsonObject Name(Type variant) => new() { ["type"] = "string", ["enum"] = new JsonArray(variant.Name) };

        var variants = type.GetNestedTypes(BindingFlags.Public)
            .Select(nested => nested.IsGenericTypeDefinition && type.IsGenericType ? nested.MakeGenericType(type.GetGenericArguments()) : nested)
            .Where(nested => nested.BaseType == type).ToList();
        var fieldless = variants.Where(v => !Constructor(v).Any()).ToList();
        var choices = new List<JsonObject>();
        if (fieldless.Count > 0)
            choices.Add(new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. fieldless.Select(v => (JsonNode)v.Name)]) });
        foreach (var variant in variants.Except(fieldless))
            choices.Add(Limited(Object([new Field(PiperEnumJsonConverterFactory.Kind, Name(variant), true, null), .. Fields(variant)]), Requires(variant).Description));
        return choices.Count == 1 ? choices[0] : new JsonObject { ["anyOf"] = new JsonArray([.. choices]) };
    }

    /// <summary>A Piper record's or variant's fields, which are its primary constructor's parameters.</summary>
    private IEnumerable<Field> Fields(Type record)
    {
        var limits = Requires(record).Fields;
        foreach (var parameter in Constructor(record))
        {
            var property = record.GetProperty(parameter.Name!, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (property is null || property.IsDefined(typeof(JsonIgnoreAttribute)))
                continue;
            var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                       ?? options.PropertyNamingPolicy?.ConvertName(property.Name) ?? property.Name;
            var field = Of(name, parameter);
            yield return field with { Schema = Limited(field.Schema, limits.GetValueOrDefault(parameter.Name!)) };
        }
    }

    /// <summary>
    /// What a type's `requires` say of it, for what's read: it says how to be accepted. An answer has already met them, and
    /// a client that checks answers has nothing to gain by checking them again.
    /// </summary>
    private (IReadOnlyDictionary<string, JsonObject> Fields, string? Description) Requires(Type type) =>
        reading ? PiperSchemaAttribute.Read(type) : (new Dictionary<string, JsonObject>(), null);

    /// <summary>A schema with a field's limits added. They're for numbers, strings and lists alone, so null is still allowed beside one.</summary>
    private static JsonObject Limited(JsonObject schema, JsonObject? limits)
    {
        foreach (var (keyword, value) in limits ?? [])
        {
            if (keyword == "description")
                Limited(schema, (string?)value);
            else
                schema[keyword] = value?.DeepClone();
        }
        return schema;
    }

    private static JsonObject Limited(JsonObject schema, string? description)
    {
        if (description is not null)
            schema["description"] = PiperSchemaAttribute.Describe((string?)schema["description"], description);
        return schema;
    }

    /// <summary>What JSON reads or writes of any other type: its properties, those its constructor needs being required.</summary>
    private IEnumerable<Field> Properties(JsonTypeInfo info)
    {
        var parameters = Constructor(info.Type).ToLookup(p => p.Name!, StringComparer.OrdinalIgnoreCase);
        foreach (var property in info.Properties)
        {
            var member = property.AttributeProvider as MemberInfo;
            var parameter = member is null ? null : parameters[member.Name].FirstOrDefault(p => p.ParameterType == property.PropertyType);
            if (reading ? property.Set is null && parameter is null : property.Get is null)
                continue;
            if (parameter is not null)
            {
                yield return Of(property.Name, parameter);
                continue;
            }
            var schema = Of(property.PropertyType);
            // A C# type's `string?`; one that doesn't say is taken not to be null.
            if (member is PropertyInfo declared && !declared.PropertyType.IsValueType && _nullability.Create(declared) is var state &&
                (reading ? state.WriteState : state.ReadState) == NullabilityState.Nullable)
                schema = OrNull(schema);
            yield return new Field(property.Name, schema, property.IsRequired, null);
        }
    }

    /// <summary>A field with a default, or an optional one, may be left out; a constant default is shown.</summary>
    private Field Of(string name, ParameterInfo parameter)
    {
        var type = parameter.ParameterType;
        var schema = Of(type);
        if (!type.IsValueType && _nullability.Create(parameter).WriteState == NullabilityState.Nullable)
            schema = OrNull(schema);
        if (!PiperDefaultAttribute.TryGet(parameter, out var value))
            return new Field(name, schema, !MayBeLeftOut(type), null);
        return new Field(name, schema, false, value is null ? null : JsonSerializer.SerializeToNode(value, type, options));
    }

    /// <summary>A record's own constructor's parameters: the longest, as one JSON makes it with may have none.</summary>
    private static IEnumerable<ParameterInfo> Constructor(Type type) =>
        type.GetConstructors().Select(c => c.GetParameters()).OrderByDescending(p => p.Length).FirstOrDefault() ?? [];

    /// <summary>The T of an <c>Option&lt;T&gt;</c>; otherwise null.</summary>
    public static Type? OptionValue(Type type) =>
        type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Option<>) ? type.GetGenericArguments()[0] : null;

    public static bool MayBeLeftOut(Type type) => OptionValue(type) is not null || Nullable.GetUnderlyingType(type) is not null;

    /// <summary>A record the compiler gave a converter of its own, for its invariants.</summary>
    private static bool HasPiperRecordConverter(Type type) =>
        type.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType is { } converter &&
        (converter.Name == "PiperJsonConverter" && converter.DeclaringType == type || converter == typeof(PiperRecordJsonConverterFactory));

    private static JsonObject OrNull(JsonObject schema)
    {
        // Anything already allows null.
        if (schema.Count == 0)
            return schema;
        if (McpText(schema["type"]) is { } type && !schema.ContainsKey("enum"))
        {
            schema["type"] = new JsonArray(type, "null");
            return schema;
        }
        if (schema["type"] is JsonArray types)
        {
            if (!types.Any(t => McpText(t) == "null"))
                types.Add("null");
            return schema;
        }
        return new JsonObject { ["anyOf"] = new JsonArray(schema, new JsonObject { ["type"] = "null" }) };
    }

    private JsonObject Reference(Type type) => new() { ["$ref"] = "#/$defs/" + Escape(DefinitionName(type)) };

    private readonly Dictionary<Type, string> _names = [];

    /// <summary>A type's name in <c>$defs</c>: its own, unless another there has it.</summary>
    private string DefinitionName(Type type)
    {
        if (_names.TryGetValue(type, out var name))
            return name;
        var own = type.Name.Split('`')[0];
        name = own;
        for (var i = 2; _names.ContainsValue(name); i++)
            name = own + i;
        return _names[type] = name;
    }

    // A reference is a JSON pointer in a URI's fragment; names are identifiers, of any script.
    private static string Escape(string name) => Uri.EscapeDataString(name);

    private static string Unescape(string name) => Uri.UnescapeDataString(name);
}
