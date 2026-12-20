using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Piper.Binding;

namespace Piper.Plugins;

/// <summary>What a compilation does with the shapes of what crosses the wire (see <see cref="PluginAnalysis.CheckWireShape"/>).</summary>
public enum WireShapeMode
{
    /// <summary>Compare with the recorded shape, if there is one, reporting breaking changes; never write (the editor, tests of the compiler).</summary>
    Check,

    /// <summary>Compare, and record the shape when there's none yet or the change is compatible (<c>piper build</c>, <c>run</c> and <c>test</c>).</summary>
    Record,

    /// <summary>Record the shape even over breaking changes (<c>--accept-breaking</c>): the change is deliberate.</summary>
    AcceptBreaking,

    /// <summary>
    /// Compare with a shape recorded earlier (on disk, or at a git tag: <see cref="CompilationOptions.ShapeBaseline"/>),
    /// collecting what changed in <see cref="CompilationResult.Shapes"/> rather than reporting it; never write
    /// (<c>piper check</c>).
    /// </summary>
    Compare,
}

/// <summary>
/// One thing a program answers over the wire, for a shape: an api's call (<c>GET /api/issues/{}</c>), or a message
/// another process sends. <paramref name="Key"/> is what identifies it on the wire (renaming it breaks callers);
/// <paramref name="Name"/> is for people. <paramref name="Inputs"/> are what callers send (an Option, or a value with a
/// default, may be left out); <paramref name="Output"/> describes the answer, made of <paramref name="OutputTypes"/>.
/// </summary>
public sealed record WireOperation(
    string Key, string Name, ImmutableArray<(string Name, TypeSymbol Type)> Inputs, string? Output, ImmutableArray<TypeSymbol> OutputTypes);

/// <summary>
/// The shape of a program's wire contract (an api's calls, and every record, enum and newtype they send or answer, with
/// which way each goes), as recorded in a checked-in <c>Name.shape.json</c>, and what makes a change to it breaking for
/// callers built against the old one: a rolling update, or a client already installed.
/// </summary>
public static class WireShapes
{
    private const string Request = "request", Response = "response";

    /// <summary>
    /// What a recorded shape holds: 2 adds each type's `requires` and a generic type's type parameters. A shape recorded
    /// before (no <c>format</c>) didn't record them, so its conditions aren't compared (they'd all look new), and its
    /// type parameters are taken to be the ones the program has now.
    /// </summary>
    private const int Format = 2;

    /// <summary>The shape of <paramref name="operations"/>, as the JSON that's recorded.</summary>
    public static JsonObject Describe(string name, IEnumerable<WireOperation> operations)
    {
        var types = new SortedDictionary<string, (TypeSymbol Type, bool Request, bool Response)>(StringComparer.Ordinal);
        void Walk(TypeSymbol type, bool request, bool response)
        {
            foreach (var argument in type.TypeArguments)
                Walk(argument, request, response);
            var definition = type.OriginalDefinition;
            if (definition is not (RecordSymbol or EnumSymbol { BuiltinKind: BuiltinEnumKind.None }))
                return;
            var key = definition.Name;
            if (types.TryGetValue(key, out var seen) && (seen.Request || !request) && (seen.Response || !response))
                return;
            types[key] = (definition, request || seen.Request, response || seen.Response);
            foreach (var field in FieldsOf(definition))
                Walk(field.Type, request, response);
        }

        var calls = new JsonObject();
        foreach (var operation in operations.OrderBy(o => o.Key, StringComparer.Ordinal))
        {
            var inputs = new JsonObject();
            foreach (var (inputName, type) in operation.Inputs.OrderBy(i => i.Name, StringComparer.Ordinal))
            {
                inputs[inputName] = type.ToString();
                Walk(type, request: true, response: false);
            }
            foreach (var type in operation.OutputTypes)
                Walk(type, request: false, response: true);
            calls[operation.Key] = new JsonObject { ["name"] = operation.Name, ["inputs"] = inputs, ["output"] = operation.Output };
        }

        var described = new JsonObject();
        foreach (var (key, (type, request, response)) in types)
        {
            var shape = new JsonObject { ["sent"] = request && response ? "both" : request ? Request : Response };
            switch (type)
            {
                case RecordSymbol { IsNewtype: true } newtype:
                    shape["kind"] = "newtype";
                    shape["value"] = newtype.Fields.IsEmpty ? "?" : Binding.TypeSubstitution.FieldType(newtype.Fields[0], type).ToString();
                    if (Conditions(newtype.Invariants) is { } newtypeRequires)
                        shape["requires"] = newtypeRequires;
                    break;
                case RecordSymbol record:
                    shape["kind"] = "record";
                    if (TypeParameters(record) is { } recordParameters)
                        shape["typeParameters"] = recordParameters;
                    shape["fields"] = Fields(record.Fields);
                    if (Conditions(record.Invariants) is { } recordRequires)
                        shape["requires"] = recordRequires;
                    break;
                case EnumSymbol @enum:
                    shape["kind"] = "enum";
                    if (TypeParameters(@enum) is { } enumParameters)
                        shape["typeParameters"] = enumParameters;
                    var variants = new JsonObject();
                    var variantRequires = new JsonObject();
                    foreach (var variant in @enum.Variants)
                    {
                        variants[variant.Name] = Fields(variant.Fields);
                        if (Conditions(variant.Invariants) is { } conditions)
                            variantRequires[variant.Name] = conditions;
                    }
                    shape["variants"] = variants;
                    if (variantRequires.Count > 0)
                        shape["requires"] = variantRequires;
                    break;
            }
            described[key] = shape;
        }
        return new JsonObject { ["name"] = name, ["format"] = Format, ["calls"] = calls, ["types"] = described };
    }

    private static IEnumerable<FieldSymbol> FieldsOf(TypeSymbol definition) => definition switch
    {
        RecordSymbol record => record.Fields,
        EnumSymbol @enum => @enum.Variants.SelectMany(v => v.Fields),
        _ => [],
    };

    /// <summary>Each field's type, and <c>" = default"</c> after one that has a default, so callers may leave it out.</summary>
    private static JsonObject Fields(IEnumerable<FieldSymbol> fields)
    {
        var shape = new JsonObject();
        foreach (var field in fields)
            shape[field.Name] = field.Default is null ? field.Type.ToString() : $"{field.Type} = default";
        return shape;
    }

    /// <summary>
    /// A generic type's type parameters, in order, so its fields (written in their terms, <c>List&lt;T&gt;</c>) are compared
    /// by position: renaming one changes nothing on the wire, but swapping two does. Nothing for a type that isn't generic,
    /// so its recorded shape is as it was.
    /// </summary>
    private static JsonArray? TypeParameters(NamedTypeDefinition type) =>
        type.IsGeneric ? new JsonArray([.. type.TypeParameters.Select(p => (JsonNode)p.Name)]) : null;

    /// <summary>Its `requires` conditions as written (each run of whitespace one space), or nothing if there are none.</summary>
    private static JsonArray? Conditions(ImmutableArray<BoundContract> contracts) =>
        contracts.IsEmpty ? null : new JsonArray([.. contracts.Select(c => (JsonNode)Normalize(c.Text))]);

    private static string Normalize(string condition) => Regex.Replace(condition.Trim(), @"\s+", " ");

    /// <summary>The recorded text: indented, its keys in a stable order, ending with a newline.</summary>
    public static string Write(JsonObject shape) =>
        shape.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            .ReplaceLineEndings("\n") + "\n";

    /// <summary>
    /// What in <paramref name="now"/> breaks callers built against <paramref name="before"/>: a call removed, an input
    /// they don't send, an answer of another type; a field or variant a side can't read; a type changed.
    /// </summary>
    public static ImmutableArray<string> Breaking(JsonObject before, JsonObject now) => Breaking(before, now, replayed: false);

    /// <summary>
    /// The same, for a contract whose "callers" are instances already running, replaying what they recorded (a
    /// workflow's steps, keyed by their place: <c>2: activity shop.Charge</c>): said so.
    /// </summary>
    public static ImmutableArray<string> Breaking(JsonObject before, JsonObject now, bool replayed)
    {
        var comparison = new Comparison(before, now, replayed ? "instances already running" : "callers built before");
        comparison.Calls(replayed);
        comparison.Types();
        return [.. comparison.Breaks];
    }

    /// <summary>
    /// What in <paramref name="now"/>'s records, enums and newtypes breaks <paramref name="callers"/> of
    /// <paramref name="before"/> (<c>"events saved already"</c>, for a contract of a plugin's own): a field or variant
    /// a side can't read, a type changed.
    /// </summary>
    public static ImmutableArray<string> BreakingTypes(JsonObject before, JsonObject now, string callers)
    {
        var comparison = new Comparison(before, now, callers);
        comparison.Types();
        return [.. comparison.Breaks];
    }

    /// <summary>
    /// One comparison of a recorded shape with the program's. Types are compared in pairs: each with the type of the same
    /// name, and each with the one that has taken its place where a call or a field used it (<c>IssueViewV1</c> answered
    /// where <c>IssueView</c> was), as JSON carries fields, not type names, so a type renamed isn't a change.
    /// </summary>
    private sealed class Comparison(JsonObject before, JsonObject now, string callers)
    {
        public List<string> Breaks { get; } = [];

        private readonly JsonObject _oldTypes = before["types"] as JsonObject ?? new JsonObject();
        private readonly JsonObject _newTypes = now["types"] as JsonObject ?? new JsonObject();

        /// <summary>Whether the recorded shape holds conditions and type parameters (see <see cref="Format"/>).</summary>
        private readonly bool _recorded = before["format"] is JsonValue format && format.TryGetValue<int>(out var version) && version >= Format;

        private readonly Queue<(string Old, string New)> _pending = new();
        private readonly HashSet<(string Old, string New)> _paired = [];

        public void Calls(bool replayed)
        {
            var oldCalls = before["calls"] as JsonObject ?? new JsonObject();
            var newCalls = now["calls"] as JsonObject ?? new JsonObject();
            foreach (var (key, oldCall) in oldCalls)
            {
                var name = Text(oldCall?["name"]) ?? key;
                if (newCalls[key] is not JsonObject newCall)
                {
                    Breaks.Add(replayed
                        ? $"step {key} is gone or has moved, but {callers} recorded it there, and would replay differently; add new steps after the old ones, or make this a new version (`version 2`), keeping the old code for them (`workflow FulfilV1 as Fulfil version 1`)"
                        : $"nothing answers {(name == key ? key : $"{key} ({name})")} any more, but {callers} still send it");
                    continue;
                }
                var oldInputs = oldCall?["inputs"] as JsonObject ?? new JsonObject();
                foreach (var (input, type) in newCall["inputs"] as JsonObject ?? new JsonObject())
                {
                    var typeText = Text(type) ?? "";
                    if (oldInputs[input] is not { } oldType)
                    {
                        if (!IsOptional(typeText))
                            Breaks.Add($"{name} now needs '{input}' ({typeText}), which {callers} don't send; make it optional");
                    }
                    else if (!Same(Text(oldType) ?? "", typeText))
                        Breaks.Add($"{name} takes '{input}' as {typeText}, but {callers} send {Text(oldType)}");
                }
                if (Text(oldCall?["output"]) is var oldOutput && Text(newCall["output"]) is var newOutput && oldOutput != newOutput
                    && (oldOutput is null || newOutput is null || !Same(oldOutput, newOutput)))
                    Breaks.Add($"{name} answers {newOutput}, but {callers} read {oldOutput}");
            }
        }

        public void Types()
        {
            foreach (var (typeName, _) in _oldTypes)
            {
                // A type no longer sent, and not renamed: whatever used it changed, and that's reported there.
                if (_newTypes.ContainsKey(typeName))
                    Pair(typeName, typeName);
            }
            while (_pending.TryDequeue(out var pair))
                Compare(pair.Old, pair.New);
        }

        private void Pair(string old, string current)
        {
            if (_paired.Add((old, current)))
                _pending.Enqueue((old, current));
        }

        /// <summary>
        /// Whether a type written <paramref name="oldText"/> before is the same on the wire as <paramref name="newText"/>
        /// now: the same, but that a recorded type may have another name (of the same kind), which pairs the two to be
        /// compared. Type parameters are compared by their place.
        /// </summary>
        private bool Same(string oldText, string newText, ImmutableArray<string> oldParameters = default, ImmutableArray<string> newParameters = default)
        {
            oldText = Positional(oldText, oldParameters.IsDefault ? [] : oldParameters);
            newText = Positional(newText, newParameters.IsDefault ? [] : newParameters);
            if (oldText == newText)
                return true;
            if (TypeText.Parse(oldText) is not { } old || TypeText.Parse(newText) is not { } current)
                return false;
            var renamed = new List<(string, string)>();
            if (!Match(old, current, renamed))
                return false;
            foreach (var (from, to) in renamed)
                Pair(from, to);
            return true;
        }

        private bool Match(TypeText old, TypeText current, List<(string, string)> renamed)
        {
            if (old.Arguments.Length != current.Arguments.Length)
                return false;
            if (old.Head != current.Head)
            {
                if (_oldTypes[old.Head] is not JsonObject oldType || _newTypes[current.Head] is not JsonObject newType
                    || Text(oldType["kind"]) != Text(newType["kind"]))
                    return false;
                renamed.Add((old.Head, current.Head));
            }
            for (int i = 0; i < old.Arguments.Length; i++)
            {
                if (!Match(old.Arguments[i], current.Arguments[i], renamed))
                    return false;
            }
            return true;
        }

        private void Compare(string oldName, string typeName)
        {
            if (_oldTypes[oldName] is not JsonObject oldType || _newTypes[typeName] is not JsonObject newType)
                return;
            var sent = new[] { Text(oldType["sent"]), Text(newType["sent"]) };
            bool request = sent.Any(s => s is Request or "both"), response = sent.Any(s => s is Response or "both");
            var kind = Text(newType["kind"]);
            if (Text(oldType["kind"]) != kind)
            {
                Breaks.Add($"{typeName} is now a{(kind is "enum" ? "n" : "")} {kind}, not a{(Text(oldType["kind"]) is "enum" ? "n" : "")} {Text(oldType["kind"])}");
                return;
            }
            // A shape recorded before type parameters were has none: take them to be today's.
            var typeParameters = Names(newType["typeParameters"]);
            var parameters = new Parameters(typeName, _recorded ? Names(oldType["typeParameters"]) : typeParameters, typeParameters);
            if (parameters.Before.Length != parameters.Now.Length)
            {
                Breaks.Add($"{typeName} now has {parameters.Now.Length} type parameters, not {parameters.Before.Length}");
                return;
            }
            switch (kind)
            {
                case "newtype":
                    if (!Same(Text(oldType["value"]) ?? "", Text(newType["value"]) ?? ""))
                        Breaks.Add($"{typeName} is now a {Text(newType["value"])}, not a {Text(oldType["value"])}");
                    if (_recorded)
                        CompareRequires(typeName, oldType["requires"] as JsonArray, newType["requires"] as JsonArray, request, response, Breaks, callers);
                    break;
                case "record":
                    CompareFields(typeName, oldType["fields"] as JsonObject ?? new JsonObject(), newType["fields"] as JsonObject ?? new JsonObject(), request, response, parameters);
                    if (_recorded)
                        CompareRequires(typeName, oldType["requires"] as JsonArray, newType["requires"] as JsonArray, request, response, Breaks, callers);
                    break;
                case "enum":
                    var oldVariants = oldType["variants"] as JsonObject ?? new JsonObject();
                    var newVariants = newType["variants"] as JsonObject ?? new JsonObject();
                    foreach (var (variant, fields) in oldVariants)
                    {
                        if (newVariants[variant] is JsonObject newFields)
                        {
                            CompareFields($"{typeName}.{variant}", fields as JsonObject ?? new JsonObject(), newFields, request, response, parameters);
                            if (_recorded)
                                CompareRequires($"{typeName}.{variant}", oldType["requires"]?[variant] as JsonArray, newType["requires"]?[variant] as JsonArray, request, response, Breaks, callers);
                        }
                        else if (request)
                            Breaks.Add($"{typeName}.{variant} is gone, but {callers} may still send it");
                    }
                    foreach (var (variant, _) in newVariants)
                    {
                        if (response && oldVariants[variant] is null)
                            Breaks.Add($"{typeName} has a new variant, {variant}, which {callers} can't read");
                    }
                    break;
            }
        }

        /// <summary>
        /// A field callers send (<paramref name="request"/>) can't become needed unless it may be left out; one they read
        /// (<paramref name="response"/>) can't go unless it could already be missing; and no field can change its type.
        /// </summary>
        private void CompareFields(string owner, JsonObject before, JsonObject now, bool request, bool response, Parameters parameters)
        {
            foreach (var (field, oldNode) in before)
            {
                var oldText = Text(oldNode) ?? "";
                if (now[field] is not { } newNode)
                {
                    if (response && !IsOptional(oldText))
                        Breaks.Add($"{owner}'s field '{field}' is gone, but {callers} need it");
                    continue;
                }
                var newText = Text(newNode) ?? "";
                if (!Same(TypeOf(oldText), TypeOf(newText), parameters.Before, parameters.Now))
                    Breaks.Add(TypeOf(oldText) == TypeOf(newText)
                        // The same text, but a type parameter that has moved: `Pair<A, B>` made `Pair<B, A>`.
                        ? $"{owner}'s field '{field}' is now {TypeOf(newText)} of {parameters.Type}<{string.Join(", ", parameters.Now)}>, not of {parameters.Type}<{string.Join(", ", parameters.Before)}>"
                        : $"{owner}'s field '{field}' is now {TypeOf(newText)}, not {TypeOf(oldText)}");
                else if (request && IsOptional(oldText) && !IsOptional(newText))
                    Breaks.Add($"{owner}'s field '{field}' no longer has a default, but {callers} may leave it out");
            }
            foreach (var (field, newNode) in now)
            {
                if (request && before[field] is null && !IsOptional(Text(newNode) ?? ""))
                    Breaks.Add($"{owner} has a new field, '{field}', which {callers} don't send; give it a default, or make it optional");
            }
        }
    }

    /// <summary>
    /// A type as a shape writes it (<c>Result&lt;List&lt;Book&gt;, ShelfError&gt;</c>, <c>int?</c>, <c>string[]</c>,
    /// <c>(int, string)</c>), as a tree: its <see cref="Head"/> a name, or <c>?</c>, <c>[]</c> or <c>()</c>.
    /// </summary>
    private sealed record TypeText(string Head, ImmutableArray<TypeText> Arguments)
    {
        /// <summary>The tree, or nothing if the text isn't one this reads (it's then compared as text).</summary>
        public static TypeText? Parse(string text)
        {
            var at = 0;
            var type = Type(text, ref at);
            Spaces(text, ref at);
            return at == text.Length ? type : null;
        }

        private static TypeText? Type(string text, ref int at)
        {
            Spaces(text, ref at);
            TypeText? type;
            if (at < text.Length && text[at] == '(')
            {
                at++;
                type = List(text, ref at, ')') is { } elements ? new TypeText("()", elements) : null;
            }
            else
            {
                var start = at;
                while (at < text.Length && (char.IsLetterOrDigit(text[at]) || text[at] is '_' or '.' or '#'))
                    at++;
                if (at == start)
                    return null;
                var name = text[start..at];
                Spaces(text, ref at);
                if (at < text.Length && text[at] == '<')
                {
                    at++;
                    type = List(text, ref at, '>') is { } arguments ? new TypeText(name, arguments) : null;
                }
                else
                    type = new TypeText(name, []);
            }
            while (type is not null)
            {
                Spaces(text, ref at);
                if (at < text.Length && text[at] == '?')
                {
                    at++;
                    type = new TypeText("?", [type]);
                }
                else if (at + 1 < text.Length && text[at] == '[' && text[at + 1] == ']')
                {
                    at += 2;
                    type = new TypeText("[]", [type]);
                }
                else
                    break;
            }
            return type;
        }

        private static ImmutableArray<TypeText>? List(string text, ref int at, char close)
        {
            var items = ImmutableArray.CreateBuilder<TypeText>();
            while (true)
            {
                if (Type(text, ref at) is not { } item)
                    return null;
                items.Add(item);
                Spaces(text, ref at);
                if (at >= text.Length)
                    return null;
                if (text[at] == close)
                {
                    at++;
                    return items.ToImmutable();
                }
                if (text[at] != ',')
                    return null;
                at++;
            }
        }

        private static void Spaces(string text, ref int at)
        {
            while (at < text.Length && text[at] == ' ')
                at++;
        }
    }

    /// <summary>A generic type's type parameters before and now, by name in order (none for a type that isn't generic).</summary>
    private sealed record Parameters(string Type, ImmutableArray<string> Before, ImmutableArray<string> Now);

    private static ImmutableArray<string> Names(JsonNode? node) =>
        node is JsonArray array ? [.. array.Select(Text).OfType<string>()] : [];

    /// <summary>A field's type with each type parameter written as its place (<c>List&lt;#0&gt;</c>), so a rename isn't a change.</summary>
    private static string Positional(string type, ImmutableArray<string> parameters)
    {
        if (parameters.IsEmpty)
            return type;
        return Regex.Replace(type, @"(?<![\w.])[A-Za-z_]\w*\b", m => parameters.IndexOf(m.Value) is >= 0 and var at ? $"#{at}" : m.Value);
    }

    /// <summary>
    /// A value callers send must still be accepted: a `requires` added (or changed) on a type sent to the program can
    /// refuse what they send, unless a condition it already had implies it (<c>count &gt; 0</c> before, <c>count &gt;= 0</c>
    /// now). And one callers read must still be accepted by them, as reading it runs their old constructor's
    /// conditions: one dropped (or loosened) on a type the program sends can give them what they refuse.
    /// </summary>
    private static void CompareRequires(string owner, JsonArray? before, JsonArray? now, bool request, bool response, List<string> breaks, string callers)
    {
        var old = before is null ? [] : before.Select(Text).OfType<string>().ToList();
        var current = now is null ? [] : now.Select(Text).OfType<string>().ToList();
        if (request)
        {
            foreach (var condition in current.Where(c => !old.Any(o => Implies(o, c))))
                breaks.Add($"{owner} now requires {condition}, which values {callers} send may not meet; loosen it, or check it where they're used");
        }
        if (response)
        {
            foreach (var condition in old.Where(o => !current.Any(c => Implies(c, o))))
                breaks.Add($"{owner} no longer requires {condition}, but {callers} still check it when they read one");
        }
    }

    /// <summary>
    /// Whether <paramref name="condition"/> holding means <paramref name="other"/> does: the same condition, or both a
    /// comparison of the same thing with a number (<c>count &gt;= 1</c> implies <c>count &gt; 0</c>). Anything else isn't
    /// known to, so a change to it is taken as breaking.
    /// </summary>
    public static bool Implies(string condition, string other)
    {
        if (condition == other)
            return true;
        if (Range(condition) is not { } a || Range(other) is not { } b || a.Of != b.Of)
            return false;
        bool lower = b.Low is null || a.Low is { } al && (al > b.Low || al == b.Low && (a.LowOpen || !b.LowOpen));
        bool upper = b.High is null || a.High is { } ah && (ah < b.High || ah == b.High && (a.HighOpen || !b.HighOpen));
        return lower && upper;
    }

    private sealed record Interval(string Of, decimal? Low, bool LowOpen, decimal? High, bool HighOpen);

    /// <summary><c>count &gt; 0</c> (or <c>0 &lt; count</c>) as the values it lets through; nothing for any other condition.</summary>
    private static Interval? Range(string condition)
    {
        var match = Regex.Match(condition, @"^(?<left>[^<>=!]+?)\s*(?<op><=|>=|==|<|>)\s*(?<right>[^<>=!]+)$");
        if (!match.Success)
            return null;
        var (left, op, right) = (match.Groups["left"].Value.Trim(), match.Groups["op"].Value, match.Groups["right"].Value.Trim());
        if (!Number(right, out var value))
        {
            if (!Number(left, out value))
                return null;
            (left, op) = (right, op switch { "<" => ">", ">" => "<", "<=" => ">=", ">=" => "<=", _ => op });
        }
        return op switch
        {
            ">" => new Interval(left, value, true, null, false),
            ">=" => new Interval(left, value, false, null, false),
            "<" => new Interval(left, null, false, value, true),
            "<=" => new Interval(left, null, false, value, false),
            _ => new Interval(left, value, false, value, false),
        };

        static bool Number(string text, out decimal value) =>
            decimal.TryParse(text.TrimEnd('m', 'M', 'L', 'l', 'd', 'D', 'f', 'F').Replace("_", ""),
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string TypeOf(string field) => field.EndsWith(" = default", StringComparison.Ordinal) ? field[..^" = default".Length] : field;

    /// <summary>An Option, or a field with a default: something a caller may leave out.</summary>
    private static bool IsOptional(string field) => field.EndsWith('?') || field.EndsWith(" = default", StringComparison.Ordinal);
}
