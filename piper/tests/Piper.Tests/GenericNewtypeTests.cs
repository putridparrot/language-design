namespace Piper.Tests;

/// <summary>Newtypes with type parameters: <c>newtype Id&lt;T&gt; = int;</c>, so an Id&lt;Issue&gt; isn't an Id&lt;Project&gt;.</summary>
public class GenericNewtypeTests
{
    private static string Run(string source)
    {
        var result = Compilation.Compile(source);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    [Fact]
    public void A_phantom_typed_id_stands_for_its_value()
    {
        var output = Run("""
            using System.Text.Json;
            using Piper.Runtime;

            record Issue(title: string);

            newtype Id<T> = int requires value > 0;

            fn Describe(id: Id<Issue>) => string = $"issue {id}";

            fn Main() {
                let issue = Id<Issue>(5);
                PrintLine(Describe(issue));
                PrintLine(issue < Id<Issue>(7));
                PrintLine(JsonSerializer.Serialize(issue));
                PrintLine(JsonSerializer.Deserialize<Id<Issue>>("12"));
                PrintLine(Id<Issue>.Parse("42"));
                PrintLine(Id<Issue>.Parse("-1"));
                PrintLine($"{issue:D4}");
                let ids = [Id<Issue>(1), Id<Issue>(2)];
                let maybe: Option<Id<Issue>> = Some(issue);
                PrintLine(string.Join(",", sql$"id = {issue} or id in ({ids}) or parent = {maybe}".Parameters));
            }
            """);
        Assert.Equal("issue 5\nTrue\n5\n12\nSome(42)\nNone\n0005\n5,1,2,5\n", output);
    }

    [Fact]
    public void A_newtype_of_its_type_parameter_stands_for_that_value()
    {
        var output = Run("""
            using System.Text.Json;
            using Piper.Runtime;

            newtype Tagged<T> = T;

            fn Main() {
                let t = Tagged<string>("hi");
                PrintLine(t);
                PrintLine(JsonSerializer.Serialize(t));
                PrintLine(JsonSerializer.Deserialize<Tagged<int>>("3").value + 1);
                PrintLine(sql$"x = {t}".Parameters[0]);
            }
            """);
        Assert.Equal("hi\n\"hi\"\n4\nhi\n", output);
    }

    [Fact]
    public void Ids_of_different_types_cant_be_mixed_up()
    {
        var result = Compilation.Compile("""
            record Issue(title: string);
            record Project(name: string);
            newtype Id<T> = int;
            fn Describe(id: Id<Issue>) => string = $"issue {id}";
            fn Main() {
                Describe(Id<Project>(5));
                let same = Id<Issue>(5) == Id<Project>(5);
                let bare = Id(5);
            }
            """);
        Assert.Equal(["PIP0202", "PIP0203", "PIP0240"], result.Diagnostics.Select(d => d.Code).Order());
    }
}
