using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Piper.Runtime;

/// <summary>
/// A Piper enum in JSON (the compiler puts this on each enum's C# base record). A variant without fields is its name,
/// <c>"Open"</c>; one with fields is an object naming it in <c>"kind"</c>, then its fields, <c>{"kind": "Closed",
/// "reason": "done"}</c>. Reading accepts either form for a fieldless variant. A string enum's variant is its text
/// (<see cref="PiperEnumTextAttribute"/>), <c>"innerHTML"</c>, rather than its name.
/// </summary>
public sealed class PiperEnumJsonConverterFactory : JsonConverterFactory
{
    /// <summary>The property naming a variant in its object.</summary>
    public const string Kind = "kind";

    // Only the enum's own base record, not its variants, which are serialized as ordinary records.
    public override bool CanConvert(Type type) => type.IsAbstract && Variants.Of(type).Count > 0;

    public override JsonConverter CreateConverter(Type type, JsonSerializerOptions options)
    {
        CheckNoFieldIsKind(type, options);
        return (JsonConverter)Activator.CreateInstance(typeof(EnumConverter<>).MakeGenericType(type))!;
    }

    /// <summary>
    /// A variant's field whose JSON name is <see cref="Kind"/> would be confused with the variant's name, so it's an
    /// error, reported the first time the enum is read or written. Its JSON name is as the options make it, so
    /// <c>[JsonPropertyName("type")]</c> on the field, or a naming policy, avoids it.
    /// </summary>
    private static void CheckNoFieldIsKind(Type type, JsonSerializerOptions options)
    {
        var comparison = options.PropertyNameCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var variant in Variants.Of(type).Values.Where(v => v.HasFields))
        {
            if (options.GetTypeInfo(variant.Type).Properties.FirstOrDefault(p => string.Equals(p.Name, Kind, comparison)) is { } clash)
            {
                throw new InvalidOperationException(
                    $"{type.Name}.{variant.Name} has a field that JSON names \"{clash.Name}\", which is where JSON names the variant. " +
                    $"Rename the field, or give it another JSON name with [JsonPropertyName(…)].");
            }
        }
    }

    private sealed class EnumConverter<TEnum> : JsonConverter<TEnum> where TEnum : class
    {
        public override TEnum? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var variants = Variants.Of(type);
            switch (reader.TokenType)
            {
                case JsonTokenType.String:
                {
                    var name = reader.GetString()!;
                    if (!variants.TryGetValue(name, out var variant) || variant.HasFields)
                        throw new JsonException($"'{name}' isn't a variant of {type.Name} without fields.");
                    return (TEnum)Activator.CreateInstance(variant.Type)!;
                }
                case JsonTokenType.StartObject:
                {
                    using var document = JsonDocument.ParseValue(ref reader);
                    if (!document.RootElement.TryGetProperty(Kind, out var kind) || kind.ValueKind != JsonValueKind.String)
                        throw new JsonException($"A {type.Name} needs a \"{Kind}\" naming its variant.");
                    if (!variants.TryGetValue(kind.GetString()!, out var variant))
                        throw new JsonException($"'{kind.GetString()}' isn't a variant of {type.Name}.");
                    try
                    {
                        return variant.Shape is { } shape
                            ? (TEnum)((IPiperJsonShape)document.RootElement.Deserialize(shape, options)!).Make()
                            : (TEnum)document.RootElement.Deserialize(variant.Type, options)!;
                    }
                    catch (ArgumentException e)
                    {
                        // A variant's invariants broken, as for a record: bad JSON (a 400 from ASP.NET Core), not a crash.
                        throw new JsonException(e.Message, e);
                    }
                }
                default:
                    throw new JsonException($"A {type.Name} is a variant's name or an object with a \"{Kind}\".");
            }
        }

        public override void Write(Utf8JsonWriter writer, TEnum value, JsonSerializerOptions options)
        {
            var variant = Variants.Of(typeof(TEnum)).Values.First(v => v.Type == value.GetType());
            if (!variant.HasFields)
            {
                writer.WriteStringValue(variant.Name);
                return;
            }
            writer.WriteStartObject();
            writer.WriteString(Kind, variant.Name);
            // The variant's fields, which its record declares; not the enum's members (`Name`, an extend block's
            // properties), which every variant inherits from the enum's base record.
            var fields = FieldNames(variant.Type, options);
            foreach (var field in JsonSerializer.SerializeToElement(value, variant.Type, options).EnumerateObject())
            {
                if (fields.Contains(field.Name))
                    field.WriteTo(writer);
            }
            writer.WriteEndObject();
        }

        /// <summary>The JSON names of the properties a variant's record declares itself: its fields.</summary>
        private static HashSet<string> FieldNames(Type variant, JsonSerializerOptions options) =>
            [.. options.GetTypeInfo(variant).Properties
                .Where(p => p.AttributeProvider is MemberInfo { DeclaringType: var declaring } && declaring == variant)
                .Select(p => p.Name)];
    }

    /// <summary>
    /// An enum's variants, by the name JSON gives them: its nested records deriving from it (constructed, for a generic
    /// enum), each named by its text in a string enum, otherwise by its own name.
    /// </summary>
    private static class Variants
    {
        private static readonly ConcurrentDictionary<Type, Dictionary<string, Variant>> Cache = new();

        public static Dictionary<string, Variant> Of(Type type) => Cache.GetOrAdd(type, t =>
            t.GetNestedTypes(BindingFlags.Public)
                .Select(nested => nested.IsGenericTypeDefinition && t.IsGenericType ? nested.MakeGenericType(t.GetGenericArguments()) : nested)
                .Where(nested => nested.BaseType == t)
                .Select(nested => new Variant(nested.GetCustomAttribute<PiperEnumTextAttribute>()?.Text ?? nested.Name, nested,
                    nested.GetConstructors().Any(c => c.GetParameters().Length > 0), ShapeOf(nested)))
                .ToDictionary(variant => variant.Name));

        private static Type? ShapeOf(Type variant) =>
            variant.GetNestedTypes(BindingFlags.NonPublic).FirstOrDefault(t => typeof(IPiperJsonShape).IsAssignableFrom(t)) is not { } shape ? null
            : shape.IsGenericTypeDefinition ? shape.MakeGenericType(variant.GetGenericArguments()) : shape;
    }

    /// <param name="Shape">What it's read as, if not itself (<see cref="IPiperJsonShape"/>).</param>
    private sealed record Variant(string Name, Type Type, bool HasFields, Type? Shape);
}

/// <summary>
/// A copy of an enum variant's fields without its invariants, which the compiler nests in one with a default .NET can't keep
/// (<c>days: int? = 7</c>): JSON makes it with its defaults, sets what's sent, and then makes the variant, checking it.
/// </summary>
public interface IPiperJsonShape
{
    /// <summary>The variant, or an <see cref="ArgumentException"/> if its invariants don't hold.</summary>
    object Make();
}
