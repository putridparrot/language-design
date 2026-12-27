using System.Reflection;
using System.Runtime.CompilerServices;

namespace Piper.Runtime;

/// <summary>
/// Which <c>services</c> blocks have registered their services in a collection. Two blocks can include the same third, and a
/// program use all of them, but what it registers is registered once: with <c>many</c>, a handler registered twice would run twice.
/// </summary>
public static class PiperServices
{
    // Nothing is added to the collection itself, and one that's no longer used isn't kept.
    private static readonly ConditionalWeakTable<object, HashSet<MethodInfo>> Registered = new();

    /// <summary>Whether <paramref name="block"/>, a block's own function, is yet to register its services in <paramref name="services"/>; it's then said to have.</summary>
    public static bool Begin(object services, Delegate block)
    {
        var blocks = Registered.GetValue(services, _ => []);
        lock (blocks)
            return blocks.Add(block.Method);
    }
}
