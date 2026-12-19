using System.Collections.Immutable;
using Piper.Binding;
using Piper.Text;

namespace Piper.Tests;

/// <summary>
/// The compiler's model of sharing (<see cref="Sharing"/>): what's immutable, shareable between threads, or data to send
/// between processes, and the part named when something isn't. The plugins' checks ask it; their own tests cover what
/// they report.
/// </summary>
public class SharingTests
{
    private static readonly Lazy<ImmutableArray<TypeSymbol>> Types = new(() =>
    {
        var analysis = Compilation.Analyze([new SourceText("""
            using System.Collections.Generic;
            using System.Collections.Immutable;
            trait Shape { fn Area() => double; }
            record Point(x: int, y: int);
            record Order(id: int, lines: List<string>);
            record Tagged(at: System.DateTime, id: System.Guid, tags: ImmutableList<string>, maybe: int?);
            record Nested(order: Order);
            record Chain(value: int, next: Chain?);
            record Drawing(shape: Shape);
            record Many(points: Point[]);
            enum Message { Ping, Add(n: int), Bad(items: List<int>) }
            """, "main.piper")]);
        Assert.Empty(analysis.Diagnostics);
        return [.. analysis.Program.Types];
    });

    private static TypeSymbol Type(string name) => Types.Value.Single(t => t.Name == name);

    [Theory]
    [InlineData(SharingLevel.Immutable)]
    [InlineData(SharingLevel.Shareable)]
    [InlineData(SharingLevel.Data)]
    public void Builtins_records_enums_and_immutable_dotnet_types_are_every_level(SharingLevel level)
    {
        foreach (var type in new[] { TypeSymbol.Int, TypeSymbol.String, Type("Point"), Type("Tagged"), Type("Chain"),
                     ClrTypeSymbol.For(typeof(TimeSpan)), ClrTypeSymbol.For(typeof(DayOfWeek)) })
            Assert.Null(Sharing.Check(type, level));
    }

    [Theory]
    [InlineData("Order", "List<string>")]
    [InlineData("Nested", "List<string>")]
    [InlineData("Message", "List<int>")]
    [InlineData("Many", "Point[]")]
    public void The_part_that_can_change_is_named(string type, string part)
    {
        foreach (var level in Enum.GetValues<SharingLevel>())
            Assert.Equal(part, Sharing.Check(Type(type), level));
    }

    [Fact]
    public void A_trait_is_shareable_but_not_data()
    {
        Assert.True(Sharing.Is(Type("Drawing"), SharingLevel.Immutable));
        Assert.True(Sharing.Is(Type("Drawing"), SharingLevel.Shareable));
        Assert.Equal("Shape", Sharing.Check(Type("Drawing"), SharingLevel.Data));
    }

    [Fact]
    public void Types_known_shareable_here_count_as_shareable()
    {
        var order = Type("Order");
        Assert.NotNull(Sharing.Check(order, SharingLevel.Shareable));
        Assert.Null(Sharing.Check(Type("Nested"), SharingLevel.Shareable, new HashSet<TypeSymbol> { order }));
    }
}
