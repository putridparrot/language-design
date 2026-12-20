using Piper.Text;

namespace Piper.Tests;

/// <summary><c>piper doc</c>'s API pages (<see cref="ApiDocs"/>): what's documented, where, and how it's linked.</summary>
public class DocTests
{
    private static ApiDocs.Result Document(bool all = false, params (string Name, string Text)[] files)
    {
        var analysis = Compilation.Analyze(files.Select(f => new SourceText(f.Text, f.Name)));
        Assert.DoesNotContain(analysis.Diagnostics, d => d.Severity == Diagnostics.DiagnosticSeverity.Error);
        return ApiDocs.Write(analysis.Program, new ApiDocs.Options("shapes API") { All = all });
    }

    private const string Shapes = """
        namespace Geometry;

        /// A shape that knows its area.
        public trait Shape {
            /// How much room it takes up.
            fn Area() => double;
            fn Describe() => string = $"a shape of {Area()}";
        }

        /// A point on the plane.
        public record Point(
            /// Across, from the left.
            x: double,
            y: double = 0.0);

        public enum Outline {
            /// A circle around a point.
            Circle(centre: Point, radius: double),
            Square(side: double),
        }

        extend Outline: Shape {
            fn Area() => double = match this {
                Circle(_, r) => 3.14159 * r * r,
                Square(s) => s * s,
            };
        }

        /// Draws a shape.
        ///
        /// ```
        /// Draw(Outline.Square(2.0));
        /// ```
        public fn Draw(shape: Shape) { PrintLine(shape.Describe()); }

        fn Helper() => int = 1;
        private fn Secret() => int = 2;

        public const Sides: int = 4;

        public extend string {
            /// Says it louder.
            fn Shout() => string = this.ToUpper();
        }
        """;

    private static readonly (string, string)[] Program =
    [
        ("shapes.piper", Shapes),
        ("main.piper", """
            using Geometry;

            /// The total area.
            public fn Total(shapes: Shape[]) => double { mut total = 0.0; for s in shapes { total += s.Area(); } return total; }

            fn Main() { PrintLine(Total([Outline.Square(1.0)])); }
            """),
    ];

    [Fact]
    public void Each_namespace_has_a_page_and_the_index_lists_them()
    {
        var pages = Document(files: Program).Pages;

        Assert.Equal(["Geometry.md", "index.md"], pages.Keys);
        Assert.Contains("- [Geometry](Geometry.md): 3 types, 1 function, 1 constant, 1 extension", pages["index.md"]);
        Assert.StartsWith("# Geometry\n\n[shapes API](index.md) › Geometry\n", pages["Geometry.md"]);
    }

    [Fact]
    public void Only_public_declarations_are_documented_by_default()
    {
        var page = Document(files: Program).Pages["Geometry.md"];

        Assert.Contains("### Draw", page);
        Assert.DoesNotContain("Helper", page);
        Assert.DoesNotContain("Secret", page);
        Assert.DoesNotContain("Main", Document(files: Program).Pages["index.md"]);
    }

    [Fact]
    public void All_documents_the_rest_and_marks_what_is_private()
    {
        var page = Document(all: true, Program).Pages["Geometry.md"];

        Assert.Contains("<pre>fn Helper() =&gt; int</pre>", page);
        Assert.Contains("<pre>fn Secret() =&gt; int</pre>\n\n*Private to `shapes.piper`.*", page);
        Assert.DoesNotContain("### Main", Document(all: true, Program).Pages["index.md"]);
    }

    [Fact]
    public void Signatures_link_the_types_they_name_on_this_page_or_another()
    {
        var pages = Document(files: Program).Pages;

        Assert.Contains("<pre>public fn Draw(shape: <a href=\"#shape\">Shape</a>)</pre>", pages["Geometry.md"]);
        Assert.Contains("<pre>public fn Total(shapes: <a href=\"Geometry.md#shape\">Shape</a>[]) =&gt; double</pre>", pages["index.md"]);
        // Not a link to itself.
        Assert.Contains("<pre>public trait Shape</pre>", pages["Geometry.md"]);
    }

    [Fact]
    public void Doc_comments_follow_their_signatures_and_unnamed_fences_are_piper()
    {
        var page = Document(files: Program).Pages["Geometry.md"];

        Assert.Contains("<pre>public fn Draw(shape: <a href=\"#shape\">Shape</a>)</pre>\n\nDraws a shape.\n\n```piper\nDraw(Outline.Square(2.0));\n```\n", page);
    }

    [Fact]
    public void Records_list_their_fields_and_enums_their_variants_with_their_comments()
    {
        var page = Document(files: Program).Pages["Geometry.md"];

        Assert.Contains("<pre>public record Point(x: double, y: double = 0.0)</pre>\n\nA point on the plane.\n", page);
        Assert.Contains("- <code>x: double</code>: Across, from the left.\n- <code>y: double = 0.0</code>\n", page);
        Assert.Contains("<pre>public enum Outline</pre>", page);
        Assert.Contains("- <code>Circle(centre: <a href=\"#point\">Point</a>, radius: double)</code>: A circle around a point.\n", page);
    }

    [Fact]
    public void Traits_list_their_methods_and_types_the_traits_they_implement()
    {
        var page = Document(files: Program).Pages["Geometry.md"];

        Assert.Contains("##### Area\n\n<pre>fn Area() =&gt; double</pre>\n\nHow much room it takes up.\n", page);
        Assert.Contains("##### Describe\n\n<pre>fn Describe() =&gt; string</pre>\n\n*Has a default.*\n", page);
        Assert.Contains("Implements <code><a href=\"#shape\">Shape</a></code>.", page);
    }

    [Fact]
    public void What_public_extend_adds_to_a_builtin_type_is_an_extension()
    {
        var page = Document(files: Program).Pages["Geometry.md"];

        Assert.Contains("## Extensions\n", page);
        Assert.Contains("### string\n\n#### Shout\n\n<pre>fn Shout() =&gt; string</pre>\n\nSays it louder.\n", page);
    }

    [Fact]
    public void Constants_show_their_values()
    {
        Assert.Contains("<pre>public const Sides: int = 4</pre>", Document(files: Program).Pages["Geometry.md"]);
    }

    [Fact]
    public void A_class_shows_what_code_outside_it_can_use()
    {
        var page = Document(files: ("main.piper", """
            /// Money held for someone.
            public class Account(owner: string, opening: decimal) requires opening >= 0m {
                mut balance = opening;
                /// Who it's for.
                public let name = owner;
                /// Puts money in.
                fn Deposit(amount: decimal) { balance += amount; }
                private fn Log(message: string) { PrintLine(message); }
                static fn Empty(owner: string) => Account = Account(owner, 0m);
            }

            fn Main() { Account.Empty("Ada").Deposit(1m); }
            """)).Pages["index.md"];

        Assert.Contains("<pre>public class Account(owner: string, opening: decimal)\n    requires opening &gt;= 0m</pre>\n\nMoney held for someone.\n", page);
        Assert.Contains("- <code>name: string</code>: Who it's for.", page);
        Assert.DoesNotContain("balance", page);
        Assert.Contains("##### Deposit\n\n<pre>fn Deposit(amount: decimal)</pre>\n\nPuts money in.\n", page);
        Assert.Contains("<pre>static fn Empty(owner: string) =&gt; <a href=\"#account\">Account</a></pre>", page);
        Assert.DoesNotContain("Log", page);
    }

    [Fact]
    public void A_program_with_nothing_public_says_how_to_document_it()
    {
        var result = Document(files: ("main.piper", "fn Helper() => int = 1; fn Main() { PrintLine(Helper()); }"));

        Assert.Equal(0, result.Documented);
        Assert.Contains("Mark its API `public`, or document everything with `piper doc --all`.", result.Pages["index.md"]);
        Assert.Contains("### Helper", Document(all: true, ("main.piper", "fn Helper() => int = 1; fn Main() { PrintLine(Helper()); }")).Pages["index.md"]);
    }
}
