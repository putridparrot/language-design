using Piper.Diagnostics;

namespace Piper.Tests;

/// <summary>Attributes on a class's own events: on the C# event, or with <c>[field: …]</c> on its delegate field.</summary>
public class EventAttributeTests
{
    private const string Account = """
        using System;
        using System.ComponentModel;

        class Account {
            [Obsolete("Use Updated")]
            event Changed: EventHandler;

            [field: NonSerialized]
            [Description("after a change")]
            event Updated: EventHandler;

            fn Touch() {
                Updated(this, EventArgs.Empty);
            }
        }

        """;

    private static CompilationResult Compile(string main) => Compilation.Compile(Account + main);

    [Fact]
    public void Attributes_go_on_the_event_or_with_field_on_its_delegate_field()
    {
        var result = Compile("""
            fn Main() {
                let account = Account();
                account.Updated += (_, _) => PrintLine("updated");
                account.Touch();
                let updated = typeof(Account).GetEvent("Updated");
                PrintLine(updated?.GetCustomAttributes(false).Length);
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Contains("[global::System.ObsoleteAttribute(\"Use Updated\")]\n    public event global::System.EventHandler? Changed;", result.CSharp!.ReplaceLineEndings("\n"));
        Assert.Contains("[field: global::System.NonSerializedAttribute]", result.CSharp);
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        Assert.Equal("updated\nSome(1)\n", run.Output.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Subscribing_to_an_obsolete_event_is_a_warning()
    {
        var result = Compile("""
            fn Main() {
                let account = Account();
                account.Changed += (_, _) => { };
                account.Changed -= (_, _) => { };
            }
            """);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        Assert.Equal(
            [("PIP0333", DiagnosticSeverity.Warning, "'Changed' is obsolete: Use Updated"), ("PIP0333", DiagnosticSeverity.Warning, "'Changed' is obsolete: Use Updated")],
            result.Diagnostics.Select(d => (d.Code, d.Severity, d.Message)));
    }

    [Fact]
    public void An_event_obsolete_as_an_error_is_an_error_where_it_is_raised_too()
    {
        var result = Compilation.Compile("""
            using System;

            class Door {
                [Obsolete("Gone", true)]
                event Closed: EventHandler;

                fn Shut() {
                    Closed(this, EventArgs.Empty);
                }
            }
            """);
        Assert.Equal([("PIP0334", DiagnosticSeverity.Error)], result.Diagnostics.Select(d => (d.Code, d.Severity)));
    }

    [Fact]
    public void An_attribute_that_cannot_go_on_an_event_is_reported()
    {
        var result = Compilation.Compile("""
            using System;
            using System.Text.Json.Serialization;

            class Door {
                [JsonPropertyName("closed")]
                event Closed: EventHandler;
            }
            """);
        Assert.Equal(["PIP0331"], result.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public void An_attribute_target_other_than_event_or_field_is_reported()
    {
        var result = Compilation.Compile("""
            using System;

            class Door {
                [property: Obsolete]
                event Closed: EventHandler;
            }
            """);
        Assert.Equal(["PIP0514"], result.Diagnostics.Select(d => d.Code));
    }
}
