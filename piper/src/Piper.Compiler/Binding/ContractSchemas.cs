using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Piper.Binding;

/// <summary>
/// What a type's <c>requires</c> say, as JSON Schema: <c>code.Length &gt;= 2 &amp;&amp; code.Length &lt;= 10</c> is
/// <c>{"minLength":2,"maxLength":10}</c> on <c>code</c>. A client may refuse to send what a schema doesn't allow, so a
/// condition is translated only where the schema allows all that it does; what a schema can't say (or says only part of)
/// is put in the description, as its <c>else</c> message or, without one, as written.
/// </summary>
internal static class ContractSchemas
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// <c>{"fields":{"code":{"minLength":2}},"description":"…"}</c>: what to add to each field's schema, and to the type's
    /// own, for conditions over several fields. Null when there's nothing to say.
    /// </summary>
    /// <param name="variables">The variables <paramref name="contracts"/> are over, one for each of <paramref name="fields"/>.</param>
    public static string? Write(ImmutableArray<FieldSymbol> fields, ImmutableArray<VariableSymbol> variables, ImmutableArray<BoundContract> contracts)
    {
        var limits = fields.Select(_ => new Limits()).ToList();
        var said = new List<string>();
        foreach (var contract in contracts)
        {
            // Every part of an `&&` holds, so each is translated on its own.
            var exact = true;
            foreach (var part in Parts(contract.Condition))
                exact &= Translate(part, v => variables.IndexOf(v) is >= 0 and var at && !HasOwnJson(fields[at]) ? limits[at] : null);
            if (exact)
                continue;
            var text = contract.Message is { } message && ConstantFolding.Constant(message) is string own ? own : "Requires: " + OneLine(contract.Text);
            var about = contract.Subject is { } subject ? fields.IndexOf(fields.FirstOrDefault(f => f.Name == subject)!) : -1;
            (about >= 0 ? limits[about].Said : said).Add(text);
        }

        var described = new JsonObject();
        foreach (var (field, limit) in fields.Zip(limits))
        {
            if (limit.ToJson() is { Count: > 0 } schema)
                described[field.Name] = schema;
        }
        var result = new JsonObject();
        if (described.Count > 0)
            result["fields"] = described;
        if (said.Count > 0)
            result["description"] = string.Join("\n", said);
        return result.Count == 0 ? null : result.ToJsonString(Json);
    }

    private static string OneLine(string text) => text.Contains('\n') ? Regex.Replace(text, @"\s*\r?\n\s*", " ") : text;

    /// <summary>A field written in JSON some way of its own (<c>[property: JsonConverter(…)]</c>), so its limits may not be its JSON's.</summary>
    private static bool HasOwnJson(FieldSymbol field) =>
        field.Attributes.Any(a => a.Type is ClrTypeSymbol { Type.FullName: "System.Text.Json.Serialization.JsonConverterAttribute" });

    private static IEnumerable<BoundExpression> Parts(BoundExpression condition) =>
        condition is BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalAnd } and ? Parts(and.Left).Concat(Parts(and.Right)) : [condition];

    /// <summary>Adds what <paramref name="condition"/> says of a field to its limits; whether that's all it says.</summary>
    private static bool Translate(BoundExpression condition, Func<VariableSymbol, Limits?> limitsOf)
    {
        switch (condition)
        {
            case BoundBinaryExpression { Operator: var op } comparison:
                return Compare(comparison.Left, op, comparison.Right, limitsOf) ?? (Flip(op) is { } flipped && Compare(comparison.Right, flipped, comparison.Left, limitsOf) is true);

            // !string.IsNullOrEmpty(name), and IsNullOrWhiteSpace, which says more than a schema can.
            case BoundUnaryExpression
            {
                Operator: BoundUnaryOperatorKind.LogicalNot,
                Operand: BoundClrInvocationExpression { Receiver: null, Member: { DeclaringType.FullName: "System.String", Name: "IsNullOrEmpty" or "IsNullOrWhiteSpace" } test, Arguments: [var tested] },
            }:
                if (Field(tested) is not { } empty || empty.Type != TypeSymbol.String || limitsOf(empty) is not { } notEmpty)
                    return false;
                notEmpty.Length.AtLeast(1, exclusive: false);
                return test.Name == "IsNullOrEmpty";

            // value.Contains("@"): ordinal, unlike StartsWith and EndsWith, which go by the culture.
            case BoundClrInvocationExpression
            {
                Receiver: { } within, Member: { DeclaringType.FullName: "System.String", Name: "Contains" }, Arguments: [var sought],
            }:
                if (Field(within) is not { } searched || searched.Type != TypeSymbol.String || limitsOf(searched) is not { Pattern: null } found ||
                    ConstantFolding.Constant(sought)?.ToString() is not { Length: > 0 } text || text.Any(c => c is < ' ' or > '~'))
                    return false;
                found.Pattern = Regex.Replace(text, @"[\^$\\.*+?()\[\]{}|/]", @"\$0");
                return true;

            default:
                return false;
        }
    }

    private static BoundBinaryOperatorKind? Flip(BoundBinaryOperatorKind op) => op switch
    {
        BoundBinaryOperatorKind.Less => BoundBinaryOperatorKind.Greater,
        BoundBinaryOperatorKind.LessOrEqual => BoundBinaryOperatorKind.GreaterOrEqual,
        BoundBinaryOperatorKind.Greater => BoundBinaryOperatorKind.Less,
        BoundBinaryOperatorKind.GreaterOrEqual => BoundBinaryOperatorKind.LessOrEqual,
        BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals => op,
        _ => null,
    };

    /// <summary>
    /// <paramref name="subject"/> (a field, or its length) compared with a constant: whether that's now said in full, or null
    /// if it's no such comparison.
    /// </summary>
    private static bool? Compare(BoundExpression subject, BoundBinaryOperatorKind op, BoundExpression with, Func<VariableSymbol, Limits?> limitsOf)
    {
        if (Flip(op) is null || ConstantFolding.Constant(with) is not { } constant)
            return null;

        // name != "", name.Trim() != ""
        if (constant is string text)
        {
            if (text.Length > 0 || op != BoundBinaryOperatorKind.NotEquals || Trimmed(subject, out var trims) is not { } nonEmpty || limitsOf(nonEmpty) is not { } filled)
                return null;
            filled.Length.AtLeast(1, exclusive: false);
            return !trims;
        }
        if (Number(constant) is not { } value || op == BoundBinaryOperatorKind.NotEquals)
            return null;

        // name.Length, name.Trim().Length, tags.Count
        if (Unconverted(subject) is BoundClrMemberExpression { Receiver: { } measured, Member: PropertyInfo { Name: "Length" or "Count" } })
        {
            if (Trimmed(measured, out var trimmed) is { } name)
            {
                if (limitsOf(name) is not { } sized)
                    return null;
                // Trimming only shortens it: at least as long before, but how much longer isn't known.
                return sized.Length.Add(op, value, whole: true, atLeastOnly: trimmed) && !trimmed;
            }
            return Field(measured) is { } list && IsJsonArray(list.Type) && limitsOf(list) is { } counted ? counted.Items.Add(op, value, whole: true) : null;
        }

        // count, or (count ?? 1): what's compared when it's given, and what's said in full if leaving it out is allowed too.
        var otherwise = true;
        if (Unconverted(subject) is BoundNullCoalescingExpression { Left: var given, Right: var missing })
        {
            otherwise = ConstantFolding.Constant(missing) is { } instead && Number(instead) is { } number && Holds(number, op, value);
            subject = given;
            if (Field(subject) is not { Type: { IsOption: true } option } optional || !Comparable(option.TypeArguments[0], constant) || limitsOf(optional) is not { } limited)
                return null;
            return limited.Value.Add(op, value, option.TypeArguments[0].IsIntegral) && otherwise;
        }
        return Field(subject) is { } field && Comparable(field.Type, constant) && limitsOf(field) is { } bounds ? bounds.Value.Add(op, value, field.Type.IsIntegral) : null;
    }

    private static bool Holds(decimal left, BoundBinaryOperatorKind op, decimal right) => op switch
    {
        BoundBinaryOperatorKind.Less => left < right,
        BoundBinaryOperatorKind.LessOrEqual => left <= right,
        BoundBinaryOperatorKind.Greater => left > right,
        BoundBinaryOperatorKind.GreaterOrEqual => left >= right,
        _ => left == right,
    };

    /// <summary>
    /// Whether a number's JSON compares with the constant as the number does. A <c>float</c>'s doesn't always: 0.1's nearest
    /// is more than 0.1, so <c>x &gt; 0.1</c> allows it, though 0.1 is what's written. Nor does a <c>long</c> compared as a double.
    /// </summary>
    private static bool Comparable(TypeSymbol type, object constant)
    {
        if (type == TypeSymbol.Float)
            return Number(constant) is { } value && decimal.IsInteger(value) && Math.Abs(value) <= 1 << 24;
        if (type == TypeSymbol.Double)
            return constant is double;
        if (type == TypeSymbol.Decimal)
            return constant is decimal;
        return type.IsIntegral && (constant is not (float or double) || constant is double && type != TypeSymbol.Long && type != TypeSymbol.ULong);
    }

    private static BoundExpression Unconverted(BoundExpression expression) =>
        expression is BoundConversionExpression conversion ? Unconverted(conversion.Expression) : expression;

    private static VariableSymbol? Field(BoundExpression expression) => Unconverted(expression) is BoundVariableExpression variable ? variable.Variable : null;

    /// <summary>A string field, or it trimmed of white space.</summary>
    private static VariableSymbol? Trimmed(BoundExpression expression, out bool trimmed)
    {
        trimmed = false;
        if (Unconverted(expression) is BoundClrInvocationExpression
            {
                Receiver: { } inner, Member: { DeclaringType.FullName: "System.String", Name: "Trim" or "TrimStart" or "TrimEnd" }, Arguments: [],
            })
        {
            trimmed = true;
            expression = inner;
        }
        return Field(expression) is { } field && field.Type == TypeSymbol.String ? field : null;
    }

    /// <summary>
    /// A list JSON has an element for each of. Not a <c>byte[]</c>, which is a string, nor a set, which has fewer elements
    /// than its JSON if some are repeated.
    /// </summary>
    private static bool IsJsonArray(TypeSymbol type) =>
        type is ClrTypeSymbol clr && (clr.IsArray
            ? clr.Rank == 1 && clr.TypeArguments is [var element] && element != TypeSymbol.Byte
            : clr.Type.FullName?.Split('[')[0] is "System.Collections.Generic.List`1" or "System.Collections.Generic.IList`1" or "System.Collections.Generic.IReadOnlyList`1");

    /// <summary>A constant as a decimal, if it's exactly one.</summary>
    private static decimal? Number(object constant)
    {
        switch (constant)
        {
            case int or long or uint or ulong or byte or sbyte or short or ushort or decimal:
                return Convert.ToDecimal(constant, CultureInfo.InvariantCulture);
            case float or double:
                // As it's written, 0.1, and not the nearest double to it.
                var text = ((IFormattable)constant).ToString("R", CultureInfo.InvariantCulture);
                return decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) &&
                       (constant is double d ? (double)value == d : (float)value == (float)constant) ? value : null;
            default:
                return null;
        }
    }

    /// <summary>What a field's conditions allow, as JSON Schema's keywords.</summary>
    private sealed class Limits
    {
        public Range Value { get; } = new();

        public Range Length { get; } = new();

        public Range Items { get; } = new();

        public string? Pattern { get; set; }

        public List<string> Said { get; } = [];

        public JsonObject ToJson()
        {
            var schema = new JsonObject();
            if (Value.Low is { } low)
                schema[Value.LowExclusive ? "exclusiveMinimum" : "minimum"] = low;
            if (Value.High is { } high)
                schema[Value.HighExclusive ? "exclusiveMaximum" : "maximum"] = high;
            foreach (var (range, what) in new[] { (Length, "Length"), (Items, "Items") })
            {
                // Beyond these it says nothing, or that there can't be one.
                if (range.Low is > 0 and <= int.MaxValue)
                    schema["min" + what] = range.Low;
                if (range.High is >= 0 and <= int.MaxValue)
                    schema["max" + what] = range.High;
            }
            if (Pattern is not null)
                schema["pattern"] = Pattern;
            if (Said.Count > 0)
                schema["description"] = string.Join("\n", Said);
            return schema;
        }
    }

    /// <summary>The numbers allowed: the narrowest of each condition's.</summary>
    private sealed class Range
    {
        public decimal? Low { get; private set; }

        public bool LowExclusive { get; private set; }

        public decimal? High { get; private set; }

        public bool HighExclusive { get; private set; }

        /// <param name="whole">Only whole numbers are compared, so <c>&gt; 0</c> is <c>&gt;= 1</c>.</param>
        /// <param name="atLeastOnly">Only a least is known; a most isn't said.</param>
        /// <returns>Whether it's said.</returns>
        public bool Add(BoundBinaryOperatorKind op, decimal value, bool whole, bool atLeastOnly = false)
        {
            // So near the ends that a whole number beyond it can't be written.
            if (whole && Math.Abs(value) > ulong.MaxValue)
                return false;
            if (op is BoundBinaryOperatorKind.Greater or BoundBinaryOperatorKind.GreaterOrEqual or BoundBinaryOperatorKind.Equals)
            {
                if (op == BoundBinaryOperatorKind.Greater)
                    AtLeast(whole ? decimal.Floor(value) + 1 : value, exclusive: !whole);
                else
                    AtLeast(whole ? decimal.Ceiling(value) : value, exclusive: false);
            }
            if (op is BoundBinaryOperatorKind.Less or BoundBinaryOperatorKind.LessOrEqual or BoundBinaryOperatorKind.Equals)
            {
                if (atLeastOnly)
                    return false;
                if (op == BoundBinaryOperatorKind.Less)
                    AtMost(whole ? decimal.Ceiling(value) - 1 : value, exclusive: !whole);
                else
                    AtMost(whole ? decimal.Floor(value) : value, exclusive: false);
            }
            return true;
        }

        public void AtLeast(decimal value, bool exclusive)
        {
            if (Low is null || value > Low || value == Low && exclusive)
                (Low, LowExclusive) = (value, exclusive);
        }

        private void AtMost(decimal value, bool exclusive)
        {
            if (High is null || value < High || value == High && exclusive)
                (High, HighExclusive) = (value, exclusive);
        }
    }
}
