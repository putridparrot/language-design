namespace Piper.Tests;

/// <summary>Constants: duration arithmetic, .NET enum members in patterns, and constants in extend blocks.</summary>
public class ConstantLeftoverTests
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
    public void Duration_constants_can_be_worked_out_from_others()
    {
        var output = Run("""
            const Timeout = 30s;
            const Twice = 2 * Timeout;
            const Longer = Timeout + 500ms;
            const Half = Timeout / 2;
            const Back = -Timeout;
            const Ratio = Twice / Timeout;

            fn Main() {
                PrintLine($"{Twice} {Longer} {Half} {Back} {Ratio}");
            }
            """);
        Assert.Equal("00:01:00 00:00:30.5000000 00:00:15 -00:00:30 2\n", output);
    }

    [Fact]
    public void Dividing_a_duration_constant_by_zero_is_not_constant()
    {
        var result = Compilation.Compile("const Timeout = 30s; const Never = Timeout / 0;");
        Assert.Contains(result.Diagnostics, d => d.Code == "PIP0411");
    }

    [Fact]
    public void A_dotnet_enum_member_is_a_pattern_written_out_or_through_a_constant()
    {
        var output = Run("""
            using System;

            const Weekend = DayOfWeek.Saturday;

            fn Kind(day: DayOfWeek) => string = match day {
                DayOfWeek.Sunday => "rest",
                Weekend => "weekend",
                System.DayOfWeek.Friday => "nearly",
                _ => "work",
            };

            fn Main() {
                PrintLine($"{Kind(DayOfWeek.Sunday)} {Kind(DayOfWeek.Saturday)} {Kind(DayOfWeek.Friday)} {Kind(DayOfWeek.Monday)}");
                PrintLine(DayOfWeek.Tuesday is DayOfWeek.Monday | DayOfWeek.Tuesday);
            }
            """);
        Assert.Equal("rest weekend nearly work\nTrue\n", output);
    }

    [Fact]
    public void A_dotnet_enum_match_still_needs_a_catch_all()
    {
        var result = Compilation.Compile("using System; fn F(d: DayOfWeek) => int = match d { DayOfWeek.Sunday => 1 };");
        Assert.Equal(["PIP0230"], result.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public void A_repeated_dotnet_enum_arm_is_unreachable()
    {
        var result = Compilation.Compile("using System; fn F(d: DayOfWeek) => int = match d { DayOfWeek.Sunday => 1, DayOfWeek.Sunday => 2, _ => 3 };");
        Assert.Equal(["PIP0231"], result.Diagnostics.Select(d => d.Code));
    }

    [Fact]
    public void An_extend_block_declares_its_types_constants()
    {
        var output = Run("""
            using System;

            record Point(x: int, y: int);

            extend Point {
                const Max = 100;
                fn Clamp() => Point = Point(Math.Min(this.x, Max), Math.Min(this.y, Max));
            }

            enum Size { Small, Large }

            extend Size {
                const Count = 2;
            }

            fn Describe(n: int) => string = match n {
                Point.Max => "max",
                _ => "other",
            };

            fn Main() {
                PrintLine(Point(500, 7).Clamp());
                PrintLine(Point.Max + Size.Count);
                PrintLine(Describe(100));
            }
            """);
        Assert.Equal("Point { x = 100, y = 7 }\n102\nmax\n", output);
    }

    [Theory]
    [InlineData("record P(x: int); extend P { const x = 1; }")]
    [InlineData("enum E { A, B } extend E { const A = 1; }")]
    [InlineData("record P(x: int); extend P { const M = 1; const M = 2; }")]
    public void An_extend_constant_named_as_another_member_is_an_error(string program)
    {
        Assert.False(Compilation.Compile(program).Success);
    }

    [Fact]
    public void A_trait_constant_needs_a_type_and_a_dotnet_type_cant_have_constants()
    {
        // Each implementing type gives a trait's constant, so it's declared with its type rather than inferred from a value.
        Assert.Contains(Compilation.Compile("trait T { const M = 1; }").Diagnostics, d => d.Message.Contains("A trait's constant is given by each implementing type, so it needs a type"));
        Assert.Contains(Compilation.Compile("extend int { const M = 1; }").Diagnostics, d => d.Message.Contains("Only a type declared in Piper"));
    }
}
