namespace Piper.Tests;

/// <summary><c>Patch&lt;Issue&gt;</c>: Issue's fields, each optional and None unless given, and <c>ApplyTo</c>.</summary>
public class PatchTypeTests
{
    private static string Run(string source)
    {
        var result = Compilation.Compile("using System.Text.Json;\nusing System.Text.Json.Serialization;\n" + source);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Empty(result.Diagnostics);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    private static string[] Codes(string source) =>
        [.. Compilation.Compile(source).Diagnostics.Select(d => d.Code)];

    private const string Issue = """
        record Issue([JsonPropertyName("name")] title: string, assignee: string?, points: int) requires points >= 0;

        """;

    [Fact]
    public void ApplyTo_changes_the_fields_given_and_checks_the_record_again()
    {
        var output = Run(Issue + """
            fn Main() {
                let issue = Issue("Fix", Some("ada"), 3);
                let renamed = Patch<Issue>(title: Some("Fix it"));
                PrintLine(renamed);
                PrintLine(renamed.ApplyTo(issue));
                PrintLine(Patch<Issue>(assignee: Some(None), points: Some(5)).ApplyTo(issue));
                PrintLine(Patch<Issue>(points: Some(-1)).ApplyTo(issue));
                PrintLine(Patch<Issue>().ApplyTo(issue));
            }
            """);
        Assert.Equal("""
            Patch<Issue> { title = Some(Fix it), assignee = None, points = None }
            Ok(Issue { title = Fix it, assignee = Some(ada), points = 3 })
            Ok(Issue { title = Fix, assignee = None, points = 5 })
            Err(Invariant failed: points >= 0 (points = -1))
            Ok(Issue { title = Fix, assignee = Some(ada), points = 3 })

            """, output);
    }

    [Fact]
    public void In_JSON_a_field_left_out_is_left_alone_and_null_clears_an_optional_one()
    {
        var output = Run(Issue + """"
            fn Describe(patch: Patch<Issue>) => string = match patch.assignee {
                Some(Some(a)) => $"assign {a}",
                Some(None) => "unassign",
                None => "leave",
            };

            fn Main() {
                let issue = Issue("Fix", Some("ada"), 3);
                let read = JsonSerializer.Deserialize<Patch<Issue>>("""{"name": "Renamed", "assignee": null}""") ?? Patch<Issue>();
                PrintLine(read);
                PrintLine(Describe(read));
                PrintLine(read.ApplyTo(issue));
                PrintLine(JsonSerializer.Serialize(read));
                let empty = JsonSerializer.Deserialize<Patch<Issue>>("{}") ?? Patch<Issue>();
                PrintLine(Describe(empty));
                PrintLine(JsonSerializer.Serialize(empty));
                PrintLine(Describe(JsonSerializer.Deserialize<Patch<Issue>>("""{"assignee": "bo"}""") ?? Patch<Issue>()));
            }
            """");
        Assert.Equal("""
            Patch<Issue> { title = Some(Renamed), assignee = Some(None), points = None }
            unassign
            Ok(Issue { title = Renamed, assignee = None, points = 3 })
            {"name":"Renamed","assignee":null}
            leave
            {}
            assign bo

            """, output);
    }

    [Fact]
    public void A_Patch_type_of_the_programs_own_is_the_one_meant()
    {
        Assert.Equal("Patch { value = 1 }\n", Run("""
            record Patch<T>(value: T);
            record Issue(title: string);
            fn Main() { let p: Patch<Issue>? = None; PrintLine(Patch<int>(1)); }
            """));
    }

    [Theory]
    [InlineData("fn Main() { let p: Patch<int> = Patch<int>(); }")]
    [InlineData("record Box<T>(value: T);\nfn Take(p: Patch<Box<int>>) { }")]
    [InlineData("newtype Id = int;\nfn Take(p: Patch<Id>) { }")]
    public void Only_a_plain_Piper_record_can_be_patched(string source)
    {
        Assert.Contains("PIP0416", Codes(source));
    }
}
