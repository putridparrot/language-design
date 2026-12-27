using System.Text.Json;
using System.Text.RegularExpressions;

namespace Piper.Tests;

/// <summary>
/// What the compiler says of <c>requires</c> as JSON Schema, for the documents and tools that describe a program's types.
/// A client may refuse to send what a schema doesn't allow, so one must allow all that the condition does.
/// </summary>
public class ContractSchemaTests
{
    /// <summary>The schema put on the type <c>R</c>, as JSON; empty if there's none.</summary>
    private static string SchemaOf(string program)
    {
        var result = Compilation.Compile("using System.Linq;\nusing System.Collections.Generic;\n" + program + "\nfn Main() { }");
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var attribute = Regex.Match(result.CSharp!, "PiperSchemaAttribute\\((\"(?:[^\"\\\\]|\\\\.)*\")\\)");
        // Its C# escapes are JSON's too.
        return attribute.Success ? JsonSerializer.Deserialize<string>(attribute.Groups[1].Value)! : "";
    }

    private static string Field(string type, string condition) =>
        SchemaOf($"record R(x: {type}) requires {condition};") is { Length: > 0 } schema
            ? JsonDocument.Parse(schema).RootElement.GetProperty("fields").GetProperty("x").GetRawText().Replace("\"", "")
            : "";

    [Theory]
    [InlineData("int", "x > 0", "{minimum:1}")]
    [InlineData("int", "0 < x", "{minimum:1}")]
    [InlineData("int", "x >= -5 && x < 10", "{minimum:-5,maximum:9}")]
    [InlineData("int", "x > 0 && x >= 7 && x < 100 && x <= 50", "{minimum:7,maximum:50}")]
    [InlineData("int", "x == 4", "{minimum:4,maximum:4}")]
    [InlineData("int", "x > 0.5", "{minimum:1}")]
    [InlineData("int", "x < 2.5m", "{maximum:2}")]
    [InlineData("int", "x < 2 * 60", "{maximum:119}")]
    [InlineData("int", "x < int.MaxValue", "{maximum:2147483646}")]
    [InlineData("byte", "x > 1", "{minimum:2}")]
    [InlineData("long", "x <= 5_000_000_000L", "{maximum:5000000000}")]
    [InlineData("ulong", "x < ulong.MaxValue", "{maximum:18446744073709551614}")]
    [InlineData("double", "x > 0.1 && x <= 1.0", "{exclusiveMinimum:0.1,maximum:1}")]
    [InlineData("double", "x >= 1.0 && x > 1.0", "{exclusiveMinimum:1}")]
    [InlineData("decimal", "x > 0m && x < 9.99m", "{exclusiveMinimum:0,exclusiveMaximum:9.99}")]
    [InlineData("float", "x > 1.0", "{exclusiveMinimum:1}")]
    [InlineData("int?", "(x ?? 1) > 0", "{minimum:1}")]
    [InlineData("string", "x.Length >= 2 && x.Length < 11", "{minLength:2,maxLength:10}")]
    [InlineData("string", "x.Length > 0", "{minLength:1}")]
    [InlineData("string", "x.Length == 3", "{minLength:3,maxLength:3}")]
    [InlineData("string", "x != \"\"", "{minLength:1}")]
    [InlineData("string", "!string.IsNullOrEmpty(x)", "{minLength:1}")]
    [InlineData("string", "x.Contains(\"a.b\")", @"{pattern:a\\.b}")]
    [InlineData("string", "x.Contains('@')", "{pattern:@}")]
    [InlineData("List<string>", "x.Count > 0", "{minItems:1}")]
    [InlineData("IReadOnlyList<int>", "x.Count <= 3", "{maxItems:3}")]
    [InlineData("int[]", "x.Length <= 3", "{maxItems:3}")]
    public void A_condition_a_schema_can_say_is_its_keywords(string type, string condition, string schema) => Assert.Equal(schema, Field(type, condition));

    /// <summary>Part of what these say, or none: they're in words, with whatever limits do follow.</summary>
    [Theory]
    [InlineData("string", "x.Trim().Length > 0", "minLength:1,")]
    [InlineData("string", "x.Trim().Length <= 5", "")]
    [InlineData("string", "x.Trim() != \"\"", "minLength:1,")]
    [InlineData("string", "!string.IsNullOrWhiteSpace(x)", "minLength:1,")]
    [InlineData("string", "x.Length <= 5 && x.All(c => char.IsAsciiDigit(c))", "maxLength:5,")]
    [InlineData("string", "x.StartsWith(\"a\")", "")]
    [InlineData("string", "x.ToUpper().Length > 1", "")]
    [InlineData("string", "x != \"root\"", "")]
    [InlineData("string", "x == \"\"", "")]
    [InlineData("string", "x.Contains(\"é\")", "")]
    [InlineData("string", "x.Contains('a') && x.Contains('b')", "pattern:a,")]
    [InlineData("int", "x != 0", "")]
    [InlineData("int", "x % 2 == 0", "")]
    [InlineData("int", "-x < 5", "")]
    [InlineData("int", "x < 0 || x > 10", "")]
    [InlineData("int", "!(x > 0)", "")]
    [InlineData("int?", "(x ?? 0) > 0", "minimum:1,")]
    // 0.1's nearest float is more than 0.1, and allowed; what's written is 0.1.
    [InlineData("float", "x > 0.1", "")]
    [InlineData("long", "x < 9007199254740993.0", "")]
    [InlineData("double", "x < double.PositiveInfinity", "")]
    // A string of base 64 in JSON; and a set, of which some may be repeated.
    [InlineData("byte[]", "x.Length <= 3", "")]
    [InlineData("HashSet<int>", "x.Count <= 3", "")]
    [InlineData("Dictionary<string, int>", "x.Count <= 3", "")]
    [InlineData("char", "x > 'a'", "")]
    public void Any_other_is_said_in_words(string type, string condition, string limits) =>
        Assert.Equal($"{{{limits}description:Requires: {condition}}}".Replace("\"", ""), Field(type, condition).Replace("\\", ""));

    [Fact]
    public void What_requires_says_in_its_message_is_said_rather_than_the_condition()
    {
        Assert.Equal("""{"fields":{"x":{"minLength":1,"description":"Give a name."}}}""", SchemaOf("record R(x: string) requires x.Trim().Length > 0 else \"Give a name.\";"));
        // A schema that says it all needs no words, and a message made as it fails can't be said before.
        Assert.Equal("""{"fields":{"x":{"minimum":1}}}""", SchemaOf("record R(x: int) requires x > 0 else \"More.\";"));
        Assert.Equal("""{"fields":{"x":{"description":"Requires: x != 3"}}}""", SchemaOf("record R(x: int) requires x != 3 else $\"not {x}\";"));
    }

    [Fact]
    public void A_condition_over_several_fields_is_said_of_the_type()
    {
        Assert.Equal("""{"fields":{"low":{"minimum":0}},"description":"Requires: low <= high"}""",
            SchemaOf("record R(low: int, high: int) requires low <= high requires low >= 0;"));
        // Both parts are of one field each.
        Assert.Equal("""{"fields":{"a":{"minimum":1},"b":{"maximum":4}}}""", SchemaOf("record R(a: int, b: int) requires a > 0 && b < 5;"));
        Assert.Equal("""{"description":"Requires: a > 0 || b > 0"}""", SchemaOf("record R(a: int, b: int)\n    requires a > 0 ||\n        b > 0;"));
    }

    [Fact]
    public void Newtypes_variants_and_generic_records_say_it_too()
    {
        Assert.Equal("""{"fields":{"value":{"minimum":1}}}""", SchemaOf("newtype R = int requires value > 0;"));
        Assert.Equal("""{"fields":{"n":{"minimum":1}}}""", SchemaOf("enum R { A, B(n: int) requires n > 0 }"));
        Assert.Equal("""{"fields":{"items":{"minItems":1}}}""", SchemaOf("record R<T>(items: List<T>) requires items.Count > 0;"));
        Assert.Equal("", SchemaOf("record R(x: int);"));
    }

    /// <summary>One written some other way in JSON isn't described by what it is in Piper.</summary>
    [Fact]
    public void What_has_its_own_JSON_has_no_limits()
    {
        const string converter = "System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))";
        Assert.Equal("", SchemaOf($"[{converter}] record R(x: int) requires x > 0;"));
        Assert.Equal("""{"fields":{"x":{"description":"Requires: x > 0"}}}""", SchemaOf($"record R([property: {converter}] x: int) requires x > 0;"));
    }

    /// <summary>Whatever a condition accepts, the schema allows; and where it says it all, only that.</summary>
    [Fact]
    public void A_schema_allows_all_that_the_condition_does()
    {
        (string Type, string Condition, bool Exact)[] cases =
        [
            ("int", "x > 0", true), ("int", "3 >= x", true), ("int", "x > -2 && x < 3", true), ("int", "x < 2.5", true), ("int", "x > 0.5m", true), ("int", "x == 2", true),
            ("double", "x > 0.5", true), ("double", "x <= 2.0", true), ("double", "1.0 > x", true), ("float", "x >= 1.0", true), ("decimal", "x < 0.5m", true),
            ("string", "x.Length > 1", true), ("string", "3 > x.Length", true), ("string", "x.Trim().Length > 1", false), ("string", "x.Contains(\"a.\")", true), ("string", "x.Trim() != \"\"", false),
        ];
        string[] numbers = ["-3", "-2", "-1", "0", "1", "2", "3", "4"], fractions = ["-1.5", "0.0", "0.49", "0.5", "1.0", "1.5", "2.0", "2.5"], texts = ["", " ", "a", " a ", "ab", "a.", "abc", "xa.y", "    "];
        string[] Samples(string type) => type switch { "int" => numbers, "string" => [.. texts.Select(t => $"\"{t}\"")], "decimal" => [.. fractions.Select(f => f + "m")], "float" => [.. fractions.Select(f => f + "f")], _ => fractions };

        var program = string.Concat(cases.Select((c, i) => $"record R{i}(x: {c.Type}) requires {c.Condition};\nfn T{i}(x: {c.Type}) => string {{ try {{ let _ = R{i}(x); return \"1\"; }} catch (_: System.ArgumentException) {{ return \"0\"; }} }}\n"));
        program += "fn Main() {\n" + string.Concat(cases.Select((c, i) => $"let r{i} = [{string.Join(", ", Samples(c.Type).Select(s => $"T{i}(id({s}))"))}];\nPrintLine(string.Concat(r{i}));\n")) + "}\nfn id<T>(x: T) => T = x;";
        var compiled = Compilation.Compile(program);
        Assert.True(compiled.Success, string.Join("\n", compiled.FormattedDiagnostics));
        var accepted = Runner.Run(compiled.Files).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.Trim()).ToList();

        foreach (var (i, (type, condition, exact)) in cases.Index())
        {
            var schema = JsonDocument.Parse(SchemaOf($"record R(x: {type}) requires {condition};")).RootElement.GetProperty("fields").GetProperty("x");
            foreach (var (at, sample) in Samples(type).Index())
            {
                var allowed = schema.EnumerateObject().All(k => k.Name switch
                {
                    "minimum" => Number(sample) >= k.Value.GetDecimal(),
                    "exclusiveMinimum" => Number(sample) > k.Value.GetDecimal(),
                    "maximum" => Number(sample) <= k.Value.GetDecimal(),
                    "exclusiveMaximum" => Number(sample) < k.Value.GetDecimal(),
                    "minLength" => sample.Length - 2 >= k.Value.GetInt32(),
                    "maxLength" => sample.Length - 2 <= k.Value.GetInt32(),
                    "pattern" => Regex.IsMatch(sample[1..^1], k.Value.GetString()!, RegexOptions.ECMAScript),
                    "description" => true,
                    _ => throw new InvalidOperationException(k.Name),
                });
                var accepts = accepted[i][at] == '1';
                Assert.True(exact ? allowed == accepts : allowed || !accepts, $"{condition} for {sample}: {(accepts ? "accepted" : "refused")}, but {schema}");
            }
        }
        // It did accept some, and refuse some, of each.
        Assert.All(accepted, a => Assert.True(a.Contains('0') && a.Contains('1')));

        static decimal Number(string sample) => decimal.Parse(sample.TrimEnd('m', 'f'), System.Globalization.CultureInfo.InvariantCulture);
    }
}
