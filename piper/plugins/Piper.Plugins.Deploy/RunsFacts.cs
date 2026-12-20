using System.Reflection;
using Piper.Binding;

namespace Piper.Plugins.Deploy;

/// <summary>
/// What a role's <c>runs Stock</c> reads from the <c>server</c> or <c>host</c> it names: its probes' paths, its drain
/// and its shutdown. They're read from the function the declaration became, from the calls its clauses wrote
/// (<c>PiperHealth.Map(app, "/healthz", "/ready")</c>, <c>PiperHost.Drain(builder, TimeSpan.FromSeconds(5))</c>), so
/// it's what the program does, whichever plugin wrote it.
/// </summary>
/// <param name="IsServer">A web server (which takes requests, so drains), rather than a host.</param>
/// <param name="Drain">The drain's seconds: 0 without one, null when it isn't written as a number.</param>
/// <param name="Shutdown">The shutdown's seconds: 30 (.NET's) without one, null when it isn't written as a number.</param>
internal sealed record RunsFacts(string Name, bool IsServer, string? Health, string? Ready, bool Drains, double? Drain, double? Shutdown)
{
    /// <summary>
    /// How long Kubernetes should give the pod to stop: the drain and shutdown, and 5 seconds for the process to exit
    /// after them; null if either isn't known.
    /// </summary>
    public int? GracePeriod => Drain is { } drain && Shutdown is { } shutdown ? (int)Math.Ceiling(drain + shutdown) + ExitAllowance : null;

    /// <summary>Time for the process to exit once its host has stopped.</summary>
    public const int ExitAllowance = 5;

    /// <summary>The server or host called <paramref name="name"/> in <paramref name="program"/>, or null if there's no such.</summary>
    public static RunsFacts? Read(BoundProgram program, string name)
    {
        var function = program.Functions.FirstOrDefault(f => f.Symbol.Name == name && Kind(f.Symbol.ReturnType) is not null);
        if (function is null)
            return null;
        string? health = null, ready = null;
        bool drains = false;
        double? drain = 0, shutdown = 30;
        foreach (var call in BoundTreeWalker.DescendantsAndSelf(function.Body).OfType<BoundClrInvocationExpression>())
        {
            if (call.Member is not MethodInfo { DeclaringType.FullName: var type, Name: var method })
                continue;
            switch (type, method)
            {
                case ("Piper.Web.PiperHealth", "Map") when call.Arguments.Length == 3:
                    health = Text(call.Arguments[1]);
                    ready = Text(call.Arguments[2]);
                    break;
                case ("Piper.Hosting.PiperHost", "Drain") when call.Arguments.Length == 2:
                    drains = true;
                    drain = Seconds(call.Arguments[1]);
                    break;
                case ("Piper.Hosting.PiperHost", "ShutdownTimeout") when call.Arguments.Length == 2:
                    shutdown = Seconds(call.Arguments[1]);
                    break;
            }
        }
        return new RunsFacts(name, Kind(function.Symbol.ReturnType) == "server", health, ready, drains, drain, shutdown);
    }

    /// <summary>"server" for a function making a web app, "host" for one making a generic host, else null.</summary>
    private static string? Kind(TypeSymbol type) => type is ClrTypeSymbol { Type.FullName: var name }
        ? name switch
        {
            "Microsoft.AspNetCore.Builder.WebApplication" => "server",
            "Microsoft.Extensions.Hosting.IHost" => "host",
            _ => null,
        }
        : null;

    /// <summary>A string written out, through any conversion (to an Option, for <c>ready</c>); null for none.</summary>
    private static string? Text(BoundExpression expression) =>
        BoundTreeWalker.DescendantsAndSelf(expression).OfType<BoundLiteralExpression>().Select(l => l.Value).OfType<string>().FirstOrDefault();

    /// <summary><c>TimeSpan.FromSeconds((double)(5))</c> (or minutes, hours, milliseconds) as seconds, if its count is a number written out.</summary>
    private static double? Seconds(BoundExpression expression)
    {
        if (Unwrapped(expression) is not BoundClrInvocationExpression { Member: MethodInfo { DeclaringType: var declaring, Name: var unit } } call ||
            declaring != typeof(TimeSpan) || call.Arguments.Length != 1)
            return null;
        if (Unwrapped(call.Arguments[0]) is not BoundLiteralExpression { Value: var value } || value is not (int or long or double or decimal))
            return null;
        var count = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
        return unit switch
        {
            "FromMilliseconds" => count / 1000,
            "FromSeconds" => count,
            "FromMinutes" => count * 60,
            "FromHours" => count * 3600,
            _ => null,
        };
    }

    /// <summary>Through conversions and casts: a clause's <c>(double)(5)</c>.</summary>
    private static BoundExpression Unwrapped(BoundExpression expression) => expression switch
    {
        BoundConversionExpression conversion => Unwrapped(conversion.Expression),
        BoundCastExpression cast => Unwrapped(cast.Operand),
        _ => expression,
    };
}
