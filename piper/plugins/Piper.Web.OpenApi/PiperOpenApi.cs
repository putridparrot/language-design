using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi;
using Piper.Runtime;

namespace Piper.Web.OpenApi;

/// <summary>OpenAPI documents describing Piper's types as they're written in JSON.</summary>
public static class PiperOpenApiExtensions
{
    /// <summary>
    /// An OpenAPI document (<c>app.MapOpenApi()</c> serves it at <c>/openapi/v1.json</c>) whose schemas describe Piper's
    /// types as Piper writes them: see <see cref="PiperSchemaTransformer"/>.
    /// </summary>
    public static IServiceCollection AddPiperOpenApi(this IServiceCollection services, string documentName = "v1") =>
        services.AddOpenApi(documentName, options => options.AddPiperSchemas());

    /// <summary>Piper's schemas, for a document set up some other way: <c>AddOpenApi(o => o.AddPiperSchemas())</c>.</summary>
    public static OpenApiOptions AddPiperSchemas(this OpenApiOptions options)
    {
        // A `Patch<Book>`, which C# knows as PiperPatch_Book, is the BookPatch schema.
        var named = options.CreateSchemaReferenceId;
        options.CreateSchemaReferenceId = info =>
            info.Type.Name.StartsWith("PiperPatch_", StringComparison.Ordinal) ? info.Type.Name["PiperPatch_".Length..] + "Patch" : named(info);
        return options.AddSchemaTransformer<PiperSchemaTransformer>().AddOperationTransformer<PiperParameterTransformer>();
    }
}

/// <summary>
/// A parameter read from the route, query or a header (<c>done: bool?</c>, <c>after: BookId</c>) is bound by its type's
/// <c>TryParse</c>, which ASP.NET Core describes as any string. This describes it as the value it takes: an Option's
/// (and isn't required, as None is the request leaving it out), or a newtype's.
/// </summary>
public sealed class PiperParameterTransformer : IOpenApiOperationTransformer
{
    public async Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        if (operation.Parameters is not { Count: > 0 } parameters)
            return;
        foreach (var description in context.Description.ParameterDescriptions)
        {
            if (description.Type is not { } type)
                continue;
            var (value, optional, newtypes) = ValueOf(type);
            if (value == type)
                continue;
            if (parameters.OfType<OpenApiParameter>().FirstOrDefault(p => string.Equals(p.Name, description.Name, StringComparison.OrdinalIgnoreCase)) is not { } parameter)
                continue;
            // A route constraint (`{id:int}`) has already described a route value; only the requirement is left.
            if (parameter.In != ParameterLocation.Path)
                parameter.Schema = await context.GetOrCreateSchemaAsync(value, null, cancellationToken);
            foreach (var newtype in newtypes)
            {
                if (parameter.Schema is OpenApiSchema described)
                    PiperSchemaTransformer.AddRequires(described, newtype);
            }
            if (optional)
                parameter.Required = false;
        }
    }

    /// <summary>
    /// The type a parameter's text is read as, through Options and newtypes, whether it may be left out, and those newtypes. An optional
    /// handler parameter is a <c>Nullable&lt;Option&lt;T&gt;&gt;</c>, so ASP.NET Core lets a request leave it out.
    /// </summary>
    private static (Type Value, bool Optional, List<Type> Newtypes) ValueOf(Type type)
    {
        var newtypes = new List<Type>();
        bool optional = false;
        while (true)
        {
            if (Nullable.GetUnderlyingType(type) is { } underlying)
            {
                optional = true;
                type = underlying;
            }
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Option<>))
            {
                optional = true;
                type = type.GetGenericArguments()[0];
            }
            else if (PiperNewtype.ValueType(type) is { } value)
            {
                newtypes.Add(type);
                type = value;
            }
            else
                return (type, optional, newtypes);
        }
    }
}

/// <summary>
/// Piper's types each have a JSON converter, which the OpenAPI generator can't see through, so on their own they're
/// described as anything. This describes them as Piper writes them:
/// <list type="bullet">
/// <item>an Option is its value or <c>null</c>;</item>
/// <item>a newtype is its value;</item>
/// <item>an enum is one of its variants: a fieldless one is its name, a string, and one with fields an object with
/// <c>kind</c> (its name) and its fields;</item>
/// <item>a record with invariants is an object of its fields, those that aren't optional required.</item>
/// </list>
/// What a <c>requires</c> says is said too: as limits (<c>minimum</c>, <c>maxLength</c>) where a schema has them, and
/// otherwise in the description.
/// </summary>
public sealed class PiperSchemaTransformer : IOpenApiSchemaTransformer
{
    private const string SchemaId = "x-schema-id";

    public async Task TransformAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context, CancellationToken cancellationToken)
    {
        var type = context.JsonTypeInfo.Type;
        var options = context.JsonTypeInfo.Options;
        Task<OpenApiSchema> SchemaOf(Type t) => context.GetOrCreateSchemaAsync(t, null, cancellationToken);

        // A record with a field that's None unless given is made by JSON through a constructor without parameters (which
        // .NET's schema writer can read), so it says here what ASP.NET Core would have from the record's own: a field
        // without a default is required, and one with a constant default shows it.
        if (context.JsonTypeInfo.Kind == JsonTypeInfoKind.Object && MadeWithoutParameters(type) && schema.Properties is { } properties)
        {
            schema.Required ??= new HashSet<string>();
            foreach (var (name, parameter) in Parameters(type, options))
            {
                if (!PiperDefaultAttribute.TryGet(parameter, out var value))
                    schema.Required.Add(name);
                else if (value is not null &&
                         properties.TryGetValue(name, out var property) && property is OpenApiSchema { Default: null } inline &&
                         JsonSerializer.SerializeToNode(value, parameter.ParameterType, options) is { } shown)
                    inline.Default = shown;
            }
        }

        // An ordinary record: ASP.NET Core requires each constructor parameter, but an optional field may be left out.
        if (context.JsonTypeInfo.Kind == JsonTypeInfoKind.Object && schema.Required is { Count: > 0 } required)
        {
            foreach (var property in context.JsonTypeInfo.Properties.Where(p => IsOption(p.PropertyType)))
                required.Remove(property.Name);
        }

        if (IsOption(type))
        {
            var value = await SchemaOf(type.GetGenericArguments()[0]);
            Clear(schema);
            if (IsComponent(value))
                schema.OneOf = [new OpenApiSchema { Type = JsonSchemaType.Null }, value];
            else
            {
                CopyInto(schema, value);
                schema.Type = (value.Type ?? 0) | JsonSchemaType.Null;
            }
            // Inline wherever it's used, rather than an "OptionOfString" component of its own.
            schema.Metadata?.Remove(SchemaId);
            return;
        }

        if (PiperNewtype.ValueType(type) is { } valueType)
        {
            var value = await SchemaOf(valueType);
            Clear(schema);
            if (IsComponent(value))
                schema.AllOf = [value];
            else
                CopyInto(schema, value);
            AddRequires(schema, type);
            return;
        }

        if (new PiperEnumJsonConverterFactory().CanConvert(type))
        {
            // Only fieldless variants: one of their names, as a C# enum written as a string is.
            if (Variants(type).All(v => !Parameters(v, options).Any()))
            {
                Clear(schema);
                schema.Type = JsonSchemaType.String;
                schema.Enum = [.. Variants(type).Select(v => (JsonNode)JsonValue.Create(v.Name))];
                return;
            }
            var variants = new List<IOpenApiSchema>();
            foreach (var variant in Variants(type))
            {
                var fields = Parameters(variant, options).ToList();
                if (fields.Count == 0)
                {
                    variants.Add(new OpenApiSchema { Type = JsonSchemaType.String, Enum = [JsonValue.Create(variant.Name)] });
                    continue;
                }
                var shape = new OpenApiSchema
                {
                    Type = JsonSchemaType.Object,
                    Properties = new Dictionary<string, IOpenApiSchema>
                    {
                        [PiperEnumJsonConverterFactory.Kind] = new OpenApiSchema { Type = JsonSchemaType.String, Enum = [JsonValue.Create(variant.Name)] },
                    },
                    Required = new HashSet<string> { PiperEnumJsonConverterFactory.Kind },
                };
                await AddFields(shape, variant, fields, SchemaOf, options);
                variants.Add(shape);
            }
            Clear(schema);
            schema.OneOf = variants;
            return;
        }

        if (HasPiperRecordConverter(type))
        {
            Clear(schema);
            schema.Type = JsonSchemaType.Object;
            schema.Properties = new Dictionary<string, IOpenApiSchema>();
            schema.Required = new HashSet<string>();
            await AddFields(schema, type, Parameters(type, options), SchemaOf, options);
        }
    }

    private static async Task AddFields(OpenApiSchema shape, Type record, IEnumerable<(string Name, ParameterInfo Parameter)> fields, Func<Type, Task<OpenApiSchema>> schemaOf, JsonSerializerOptions options)
    {
        var (limits, about) = PiperSchemaAttribute.Read(record);
        if (about is not null)
            shape.Description = PiperSchemaAttribute.Describe(shape.Description, about);
        foreach (var (name, parameter) in fields)
        {
            var type = parameter.ParameterType;
            var schema = await schemaOf(type);
            shape.Properties![name] = schema;
            if (limits.TryGetValue(parameter.Name!, out var limit))
            {
                // What's shared by every use of a type can't say what's so of this one, so the record does.
                if (!IsShared(schema))
                    Limit(schema, limit);
                else if ((string?)limit["description"] is { } said)
                    shape.Description = PiperSchemaAttribute.Describe(shape.Description, said);
            }
            if (!PiperDefaultAttribute.TryGet(parameter, out var value))
            {
                if (!IsOption(type))
                    shape.Required!.Add(name);
            }
            else if (value is not null && !IsComponent(schema) && JsonSerializer.SerializeToNode(value, type, options) is { } shown)
                schema.Default = shown;
        }
    }

    /// <summary>What a newtype's <c>requires</c> say, on the schema of its value.</summary>
    internal static void AddRequires(OpenApiSchema schema, Type newtype)
    {
        var (limits, about) = PiperSchemaAttribute.Read(newtype);
        foreach (var limit in limits.Values)
            Limit(schema, limit);
        if (about is not null)
            schema.Description = PiperSchemaAttribute.Describe(schema.Description, about);
    }

    private static void Limit(OpenApiSchema schema, JsonObject limits)
    {
        foreach (var (keyword, value) in limits)
        {
            switch (keyword)
            {
                case "minimum":
                    schema.Minimum = value!.ToJsonString();
                    break;
                case "exclusiveMinimum":
                    schema.ExclusiveMinimum = value!.ToJsonString();
                    break;
                case "maximum":
                    schema.Maximum = value!.ToJsonString();
                    break;
                case "exclusiveMaximum":
                    schema.ExclusiveMaximum = value!.ToJsonString();
                    break;
                case "minLength":
                    schema.MinLength = (int)value!;
                    break;
                case "maxLength":
                    schema.MaxLength = (int)value!;
                    break;
                case "minItems":
                    schema.MinItems = (int)value!;
                    break;
                case "maxItems":
                    schema.MaxItems = (int)value!;
                    break;
                case "pattern":
                    schema.Pattern = (string?)value;
                    break;
                case "description":
                    schema.Description = PiperSchemaAttribute.Describe(schema.Description, (string)value!);
                    break;
            }
        }
    }

    private static bool IsOption(Type type) => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Option<>);

    /// <summary>An enum's variants: its public nested records deriving from it.</summary>
    private static IEnumerable<Type> Variants(Type type) =>
        type.GetNestedTypes(BindingFlags.Public)
            .Select(nested => nested.IsGenericTypeDefinition && type.IsGenericType ? nested.MakeGenericType(type.GetGenericArguments()) : nested)
            .Where(nested => nested.BaseType == type);

    /// <summary>
    /// A record's (or variant's) fields as JSON names them: its primary constructor's parameters, which are its
    /// properties, named by <c>[JsonPropertyName]</c> or else the options' naming policy.
    /// </summary>
    private static IEnumerable<(string Name, ParameterInfo Parameter)> Parameters(Type record, JsonSerializerOptions options)
    {
        var constructor = record.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault();
        foreach (var parameter in constructor?.GetParameters() ?? [])
        {
            var property = record.GetProperty(parameter.Name!, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (property is null || property.IsDefined(typeof(JsonIgnoreAttribute)))
                continue;
            var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name
                       ?? options.PropertyNamingPolicy?.ConvertName(property.Name) ?? property.Name;
            yield return (name, parameter);
        }
    }

    /// <summary>A record whose JSON constructor is one without parameters, beside its own (one with a field that's None unless given).</summary>
    private static bool MadeWithoutParameters(Type type) =>
        type.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes) is { } constructor &&
        constructor.IsDefined(typeof(JsonConstructorAttribute)) &&
        type.GetConstructors().Any(c => c.GetParameters().Length > 0);

    /// <summary>A record the compiler gave a converter of its own (for its invariants): a nested PiperJsonConverter, or the generic factory.</summary>
    private static bool HasPiperRecordConverter(Type type) =>
        type.GetCustomAttribute<JsonConverterAttribute>()?.ConverterType is { } converter &&
        ((converter.Name == "PiperJsonConverter" && converter.DeclaringType == type) || converter == typeof(PiperRecordJsonConverterFactory));

    /// <summary>A schema the document keeps as a component (a record, an enum), which is referred to rather than copied.</summary>
    private static bool IsComponent(OpenApiSchema schema) =>
        schema.Metadata?.ContainsKey(SchemaId) == true && (schema.Properties?.Count > 0 || schema.OneOf?.Count > 0 || schema.AllOf?.Count > 0);

    /// <summary>One written once in the document, whatever it is: a newtype or an enum of names too.</summary>
    private static bool IsShared(OpenApiSchema schema) =>
        schema.Metadata is { } metadata && metadata.TryGetValue(SchemaId, out var id) && id is string { Length: > 0 };

    private static void Clear(OpenApiSchema schema)
    {
        schema.Type = null;
        schema.Format = null;
        schema.Properties = null;
        schema.Required = null;
        schema.Items = null;
        schema.OneOf = null;
        schema.AnyOf = null;
        schema.AllOf = null;
        schema.Enum = null;
        schema.AdditionalProperties = null;
        schema.Pattern = null;
        schema.Minimum = null;
        schema.ExclusiveMinimum = null;
        schema.Maximum = null;
        schema.ExclusiveMaximum = null;
        schema.MinLength = null;
        schema.MaxLength = null;
        schema.MinItems = null;
        schema.MaxItems = null;
    }

    private static void CopyInto(OpenApiSchema target, OpenApiSchema source)
    {
        target.Type = source.Type;
        target.Format = source.Format;
        target.Properties = source.Properties;
        target.Required = source.Required;
        target.Items = source.Items;
        target.OneOf = source.OneOf;
        target.AnyOf = source.AnyOf;
        target.AllOf = source.AllOf;
        target.Enum = source.Enum;
        target.AdditionalProperties = source.AdditionalProperties;
        target.Pattern = source.Pattern;
        target.Minimum = source.Minimum;
        target.ExclusiveMinimum = source.ExclusiveMinimum;
        target.Maximum = source.Maximum;
        target.ExclusiveMaximum = source.ExclusiveMaximum;
        target.MinLength = source.MinLength;
        target.MaxLength = source.MaxLength;
        target.MinItems = source.MinItems;
        target.MaxItems = source.MaxItems;
        target.Description = source.Description;
    }
}
