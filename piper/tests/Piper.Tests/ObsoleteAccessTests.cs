using Piper.Diagnostics;

namespace Piper.Tests.ObsoleteFixtures
{
    /// <summary>.NET members obsolete as a whole, or a property's getter or setter alone (C# 8 allows that), for Piper code to use.</summary>
    public class Gauge
    {
        [Obsolete("Use Changed")]
        public event EventHandler? Moved;

        public int Level
        {
            get => 0;
            [Obsolete("Use SetLevel")]
            set { }
        }

        public int Reading
        {
            [Obsolete("Use Read")]
            get => 0;
            set { }
        }

        [Obsolete("Use Level")]
        public int Old { get; set; }

        [Obsolete("Use Ticked")]
        public static event EventHandler? Tick;

        internal void Raise() { Moved?.Invoke(this, EventArgs.Empty); Tick?.Invoke(this, EventArgs.Empty); }
    }
}

namespace Piper.Tests
{
    public class ObsoleteAccessTests
    {
        private static readonly ProgramReferences Fixtures = new([typeof(ObsoleteFixtures.Gauge).Assembly.Location], []);

        private static string[] Warnings(string body)
        {
            var result = Compilation.Compile($$"""
                using Piper.Tests.ObsoleteFixtures;
                fn F(gauge: Gauge) {
                {{body}}
                }
                """, "<input>", new CompilationOptions { References = Fixtures });
            Assert.True(result.Success, string.Join("\n", result.FormattedDiagnostics));
            Assert.All(result.Diagnostics, d => Assert.Equal(("PIP0333", DiagnosticSeverity.Warning), (d.Code, d.Severity)));
            return [.. result.Diagnostics.Select(d => d.Message)];
        }

        [Fact]
        public void Subscribing_to_an_obsolete_event_is_a_warning() =>
            Assert.Equal(
                ["'Gauge.Moved' is obsolete: Use Changed", "'Gauge.Moved' is obsolete: Use Changed", "'Gauge.Tick' is obsolete: Use Ticked"],
                Warnings("""
                    gauge.Moved += (_, _) => { };
                    gauge.Moved -= (_, _) => { };
                    Gauge.Tick += (_, _) => { };
                    """));

        [Fact]
        public void An_obsolete_property_is_reported_when_set_as_when_read() =>
            Assert.Equal(
                ["'Gauge.Old' is obsolete: Use Level", "'Gauge.Old' is obsolete: Use Level"],
                Warnings("""
                    gauge.Old = 1;
                    let x = gauge.Old;
                    """));

        [Fact]
        public void An_obsolete_setter_is_reported_for_setting_only() =>
            Assert.Equal(
                ["'Gauge.Level' is obsolete: Use SetLevel", "'Gauge.Level' is obsolete: Use SetLevel"],
                Warnings("""
                    let x = gauge.Level;
                    gauge.Level = 1;
                    gauge.Level += 1;
                    """));

        [Fact]
        public void An_obsolete_getter_is_reported_for_reading_only() =>
            Assert.Equal(
                ["'Gauge.Reading' is obsolete: Use Read", "'Gauge.Reading' is obsolete: Use Read"],
                Warnings("""
                    gauge.Reading = 1;
                    let x = gauge.Reading;
                    gauge.Reading += 1;
                    """));

        [Fact]
        public void An_obsolete_setter_is_reported_in_an_object_initializer() =>
            Assert.Equal(
                ["'Gauge.Level' is obsolete: Use SetLevel"],
                Warnings("""
                    let made = Gauge() { Level: 1, Reading: 2 };
                    """));
    }
}
