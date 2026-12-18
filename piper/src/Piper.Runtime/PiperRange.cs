using System.ComponentModel;

namespace Piper.Runtime;

/// <summary>
/// A stepped range's loop, <c>for i in start..end by step</c>, which compiles to
/// <c>for (var i = start; more; more = PiperRange.Next(ref i, end, step, inclusive))</c> with
/// <c>more = PiperRange.Starts(start, end, step, inclusive)</c>. A positive step counts up and a negative one down;
/// the loop never passes its end, and stops rather than wrapping around past the type's limits.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PiperRange
{
    /// <summary>Whether the loop runs at all: its start is on the way to its end. A zero step throws.</summary>
    public static bool Starts(int start, int end, int step, bool inclusive) =>
        Starts(start.CompareTo(end), step, inclusive);

    /// <inheritdoc cref="Starts(int, int, int, bool)"/>
    public static bool Starts(long start, long end, long step, bool inclusive) =>
        Starts(start.CompareTo(end), Math.Sign(step), inclusive);

    /// <inheritdoc cref="Starts(int, int, int, bool)"/>
    public static bool Starts(char start, char end, int step, bool inclusive) =>
        Starts(start.CompareTo(end), step, inclusive);

    /// <summary>Moves to the next value and says so, or says there's none before the end (or past the type's limits).</summary>
    public static bool Next(ref int value, int end, int step, bool inclusive)
    {
        // The distance left and the step's size, unsigned, so neither overflows (`end - value` is at most 2^32 - 1).
        uint left = step > 0 ? unchecked((uint)(end - value)) : unchecked((uint)(value - end));
        uint size = step > 0 ? (uint)step : unchecked((uint)-step);
        if (inclusive ? left < size : left <= size)
            return false;
        value = unchecked(value + step);
        return true;
    }

    /// <inheritdoc cref="Next(ref int, int, int, bool)"/>
    public static bool Next(ref long value, long end, long step, bool inclusive)
    {
        ulong left = step > 0 ? unchecked((ulong)(end - value)) : unchecked((ulong)(value - end));
        ulong size = step > 0 ? (ulong)step : unchecked((ulong)-step);
        if (inclusive ? left < size : left <= size)
            return false;
        value = unchecked(value + step);
        return true;
    }

    /// <inheritdoc cref="Next(ref int, int, int, bool)"/>
    public static bool Next(ref char value, char end, int step, bool inclusive)
    {
        int at = value;
        if (!Next(ref at, end, step, inclusive))
            return false;
        value = (char)at;
        return true;
    }

    private static bool Starts(int comparison, int step, bool inclusive)
    {
        if (step == 0)
            throw new ArgumentOutOfRangeException(nameof(step), "A range's step can't be zero: it would never reach its end.");
        // Counting up, the start mustn't be past the end; counting down, not before it.
        int toward = step > 0 ? -comparison : comparison;
        return inclusive ? toward >= 0 : toward > 0;
    }
}
