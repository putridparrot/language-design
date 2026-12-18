using Piper.Text;

namespace Piper.Tests;

/// <summary>Interpolation kinds declared in Piper: a record or class marked [InterpolationKind], with a Piper builder.</summary>
public class PiperInterpolationKindTests
{
    private const string Ldap = """
        using System.Text;
        using Piper.Runtime;

        /// What can go in a hole of ldap$"…": escaped for a filter.
        trait LdapValue { fn LdapText() => string; }
        extend string: LdapValue {
            fn LdapText() => string = this.Replace("*", "\\2a").Replace("(", "\\28").Replace(")", "\\29");
        }
        extend int: LdapValue { fn LdapText() => string = this.ToString(); }

        [InterpolationKind("ldap", Holds = "text or a number, escaped")]
        record Ldap(filter: string);
        extend Ldap { static fn Builder() => LdapBuilder = LdapBuilder(); }

        class LdapBuilder {
            let text = StringBuilder();
            fn Text(part: string) => LdapBuilder { this.text.Append(part); return this; }
            fn Hole(value: LdapValue) => LdapBuilder { this.text.Append(value.LdapText()); return this; }
            fn Build() => Ldap = Ldap(this.text.ToString());
        }

        """;

    private static string Run(string source)
    {
        var result = Compilation.Compile(source);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    [Fact]
    public void A_kind_declared_in_piper_is_made_by_its_builder()
    {
        var output = Run(Ldap + """
            fn ByName(name: string) => Ldap = $"(cn={name})";

            fn Main() {
                let name = "a*)(uid=*";
                PrintLine(ldap$"(&(cn={name})(age>={42}))".filter);
                PrintLine(ByName("b(ob)").filter);
            }
            """);
        Assert.Equal("(&(cn=a\\2a\\29\\28uid=\\2a)(age>=42))\n(cn=b\\28ob\\29)\n", output);
    }

    [Fact]
    public void What_cant_go_in_a_hole_is_an_error_there()
    {
        var source = Ldap + """
            record Point(x: int, y: int);
            fn Main() {
                let a = ldap$"(x={true})";
                let b = ldap$"(x={Point(1, 2)})";
                let c = ldap$"(x={"s":X2})";
                let d = ldap$"(x={missing})";
            }
            """;
        var diagnostics = Compilation.Compile(source).Diagnostics;
        Assert.Equal(["PIP0402", "PIP0402", "PIP0403", "PIP0200"], diagnostics.Select(d => d.Code));
        Assert.Equal("true", source[diagnostics[0].Span.Start..diagnostics[0].Span.End]);
        Assert.Contains("text or a number, escaped", diagnostics[0].Message);
    }

    [Fact]
    public void A_hole_can_be_a_bounded_type_parameter()
    {
        var output = Run("""
            using System;
            using System.Text;
            using Piper.Runtime;

            [InterpolationKind("csv")]
            class Csv(line: string) {
                prop Line => string = line;
                static fn Builder() => CsvBuilder = CsvBuilder();
            }

            class CsvBuilder {
                let text = StringBuilder();
                fn Text(part: string) => CsvBuilder { this.text.Append(part); return this; }
                fn Hole<T: IFormattable>(value: T) => CsvBuilder {
                    this.text.Append(value.ToString(None, System.Globalization.CultureInfo.InvariantCulture));
                    return this;
                }
                fn Build() => Csv = Csv(this.text.ToString());
            }

            fn Main() {
                PrintLine(csv$"{1.5},{2}".Line);
            }
            """);
        Assert.Equal("1.5,2\n", output);
    }

    [Fact]
    public void A_kind_without_a_builder_says_what_it_needs()
    {
        var result = Compilation.Compile("""
            using Piper.Runtime;
            [InterpolationKind("half")]
            record Half(text: string);
            fn Main() { let h = half$"{1}"; }
            """);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("PIP0404", diagnostic.Code);
        Assert.Contains("static fn Builder()", diagnostic.Message);
    }

    [Fact]
    public void The_programs_own_kind_comes_before_piper_runtimes()
    {
        var output = Run("""
            using Piper.Runtime;

            [InterpolationKind("sql")]
            record Query(text: string);
            extend Query { static fn Builder() => QueryBuilder = QueryBuilder(""); }
            class QueryBuilder(text: string) {
                fn Text(part: string) => QueryBuilder = QueryBuilder(text + part);
                fn Hole(value: int) => QueryBuilder = QueryBuilder(text + "?");
                fn Build() => Query = Query(text);
            }

            fn Main() { PrintLine(sql$"select {1}".text); }
            """);
        Assert.Equal("select ?\n", output);
    }

    [Fact]
    public void A_kind_in_a_namespace_is_seen_where_it_is_imported()
    {
        const string kind = """
            namespace Directory;
            using System.Text;
            using Piper.Runtime;

            [InterpolationKind("ldap")]
            record Ldap(filter: string);
            extend Ldap { static fn Builder() => LdapBuilder = LdapBuilder(); }
            class LdapBuilder {
                let text = StringBuilder();
                fn Text(part: string) => LdapBuilder { this.text.Append(part); return this; }
                fn Hole(value: string) => LdapBuilder { this.text.Append(value); return this; }
                fn Build() => Ldap = Ldap(this.text.ToString());
            }
            """;
        var imported = Compilation.Compile([new SourceText(kind, "ldap.piper"), new SourceText("using Directory;\nfn Main() { PrintLine(ldap$\"(cn={\"ada\"})\".filter); }", "main.piper")]);
        Assert.True(imported.Success, string.Join("\n", imported.FormattedDiagnostics));
        var run = Runner.Run(imported.Files);
        Assert.Equal("(cn=ada)\n", run.Output.ReplaceLineEndings("\n"));

        var notImported = Compilation.Compile([new SourceText(kind, "ldap.piper"), new SourceText("fn Main() { let l = ldap$\"x\"; }", "main.piper")]);
        Assert.Equal(["PIP0400"], notImported.Diagnostics.Select(d => d.Code));
    }
}
