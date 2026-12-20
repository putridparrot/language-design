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
    public void Newtypes_are_json_dictionary_keys_as_their_values()
    {
        var output = Run("""
            using System;
            using System.Collections.Generic;
            using System.Text.Json;

            record Issue(title: string);
            newtype IssueId = int requires value > 0;
            newtype Email = string;
            newtype Ref = Guid;
            newtype Id<T> = long;
            newtype Outer = IssueId;

            fn Main() {
                let byId = Dictionary<IssueId, string>();
                byId[IssueId(5)] = "five";
                byId[IssueId(7)] = "seven";
                let text = JsonSerializer.Serialize(byId);
                PrintLine(text);
                let back = JsonSerializer.Deserialize<Dictionary<IssueId, string>>(text) ?? Dictionary<IssueId, string>();
                PrintLine(back[IssueId(7)]);

                let byEmail = Dictionary<Email, int>();
                byEmail[Email("ada@example.com")] = 1;
                PrintLine(JsonSerializer.Serialize(byEmail));
                let byRef = Dictionary<Ref, int>();
                byRef[Ref(Guid.Empty)] = 2;
                PrintLine(JsonSerializer.Serialize(byRef));

                let byGeneric = Dictionary<Id<Issue>, int>();
                byGeneric[Id<Issue>(9)] = 3;
                let g = JsonSerializer.Serialize(byGeneric);
                let gb = JsonSerializer.Deserialize<Dictionary<Id<Issue>, int>>(g) ?? Dictionary<Id<Issue>, int>();
                PrintLine($"{g} {gb[Id<Issue>(9)]}");

                let nested = Dictionary<Outer, int>();
                nested[Outer(IssueId(4))] = 4;
                PrintLine(JsonSerializer.Serialize(nested));

                try {
                    JsonSerializer.Deserialize<Dictionary<IssueId, string>>("{\"-1\": \"bad\"}");
                } catch (e: JsonException) {
                    PrintLine("rejected");
                }
            }
            """);
        Assert.Equal(
            "{\"5\":\"five\",\"7\":\"seven\"}\nseven\n{\"ada@example.com\":1}\n{\"00000000-0000-0000-0000-000000000000\":2}\n" +
            "{\"9\":3} 3\n{\"4\":4}\nrejected\n",
            output);
    }

    [Fact]
    public void A_newtype_of_a_guid_makes_new_time_ordered_ids()
    {
        var output = Run("""
            using System;
            using System.Threading;

            record Order(total: decimal);
            newtype OrderRef = Guid;
            newtype Id<T> = Guid;
            newtype Fixed = Guid;

            extend Fixed {
                static fn New() => Fixed = Fixed(Guid.Empty);
            }

            fn Main() {
                let first = OrderRef.New();
                Thread.Sleep(2);
                let second = OrderRef.New();
                PrintLine($"{first != second} {first.value.Version} {first < second}");
                PrintLine(OrderRef.Parse($"{first}") == Some(first));
                let order = Id<Order>.New();
                PrintLine($"{order.value.Version} {order.value != Guid.Empty}");
                PrintLine(Fixed.New());
            }
            """);
        Assert.Equal("True 7 True\nTrue\n7 True\n00000000-0000-0000-0000-000000000000\n", output);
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
