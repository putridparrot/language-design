namespace Piper.Tests;

/// <summary>
/// A trait's constants (<c>const Symbol: string;</c>): each implementing type gives one with a constant of its own, or
/// takes the trait's default, and generic code reads it through a bound (<c>T.Symbol</c>).
/// </summary>
public class TraitConstantTests
{
    private static string Run(string program)
    {
        var result = Compilation.Compile(program);
        Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
        var run = Runner.Run(result.Files);
        Assert.True(run.Success, string.Join("\n", run.Errors));
        return run.Output.ReplaceLineEndings("\n");
    }

    [Fact]
    public void A_trait_constant_given_in_an_extend_block_is_read_through_a_bound()
    {
        var output = Run("""
            trait Unit {
                const Symbol: string;
                const Scale: double;
            }

            record Metre(value: double);
            extend Metre: Unit {
                const Symbol = "m";
                const Scale = 1.0;
            }

            record Kilometre(value: double);
            extend Kilometre: Unit {
                const Symbol = "km";
                const Scale = 1000.0;
            }

            fn Label<T: Unit>(amount: double) => string = $"{amount}{T.Symbol} = {amount * T.Scale}m";

            fn Main() {
                PrintLine(Label<Metre>(2.5));
                PrintLine(Label<Kilometre>(1.5));
            }
            """);
        Assert.Equal("2.5m = 2.5m\n1.5km = 1500m\n", output);
    }

    [Fact]
    public void A_class_gives_a_trait_constant_with_a_constant_of_its_own()
    {
        var output = Run("""
            trait Currency {
                const Code: string;
            }

            class Pound: Currency {
                const Code = "GBP";
            }

            fn CodeOf<T: Currency>() => string = T.Code;

            fn Main() {
                PrintLine(CodeOf<Pound>());
            }
            """);
        Assert.Equal("GBP\n", output);
    }

    [Fact]
    public void A_type_that_gives_no_value_takes_the_trait_constants_default()
    {
        var output = Run("""
            trait Limited {
                const Max: int = 10;
            }

            record Small(n: int);
            extend Small: Limited { const Max = 3; }

            record Usual(n: int);
            extend Usual: Limited { }

            fn MaxOf<T: Limited>() => int = T.Max;

            fn Main() {
                PrintLine($"{MaxOf<Small>()} {MaxOf<Usual>()}");
            }
            """);
        Assert.Equal("3 10\n", output);
    }

    [Fact]
    public void The_implementing_types_constant_can_still_be_read_by_its_name()
    {
        var output = Run("""
            trait Unit {
                const Symbol: string;
            }

            record Metre(value: double);
            extend Metre: Unit {
                const Symbol = "m";
            }

            fn Main() {
                PrintLine(Metre.Symbol);
            }
            """);
        Assert.Equal("m\n", output);
    }
}
