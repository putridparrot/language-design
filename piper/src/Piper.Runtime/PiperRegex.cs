using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Piper.Runtime;

/// <summary>
/// What Piper's regex literals compile to. <c>re"\d+"</c> is <see cref="Get"/>: each pattern is made once and kept, so a
/// literal in a loop or a hot function costs a lookup. As a pattern, <c>s is re"(?&lt;y&gt;\d+)"(y)</c> is
/// <c>TryMatch(s, @"(?&lt;y&gt;\d+)", "y", out var y)</c>: each group's text, or "" when the group didn't take part.
/// </summary>
public static class PiperRegex
{
    /// <summary>The most captures a regex pattern can bind; the compiler checks it.</summary>
    public const int MaxCaptures = 8;

    private static readonly ConcurrentDictionary<string, Regex> Cache = new();

    /// <summary>The pattern's <see cref="Regex"/>, made the first time it's asked for.</summary>
    public static Regex Get(string pattern) => Cache.GetOrAdd(pattern, static p => new Regex(p, RegexOptions.CultureInvariant));

    public static bool TryMatch(string input, string pattern) => Get(pattern).IsMatch(input);

    public static bool TryMatch(string input, string pattern, string group1, out string value1)
    {
        var match = Get(pattern).Match(input);
        value1 = match.Groups[group1].Value;
        return match.Success;
    }

    public static bool TryMatch(string input, string pattern, string group1, out string value1, string group2, out string value2)
    {
        var match = Get(pattern).Match(input);
        value1 = match.Groups[group1].Value;
        value2 = match.Groups[group2].Value;
        return match.Success;
    }

    public static bool TryMatch(string input, string pattern, string group1, out string value1, string group2, out string value2, string group3, out string value3)
    {
        var match = Get(pattern).Match(input);
        value1 = match.Groups[group1].Value;
        value2 = match.Groups[group2].Value;
        value3 = match.Groups[group3].Value;
        return match.Success;
    }

    public static bool TryMatch(string input, string pattern, string group1, out string value1, string group2, out string value2, string group3, out string value3, string group4, out string value4)
    {
        var match = Get(pattern).Match(input);
        value1 = match.Groups[group1].Value;
        value2 = match.Groups[group2].Value;
        value3 = match.Groups[group3].Value;
        value4 = match.Groups[group4].Value;
        return match.Success;
    }

    public static bool TryMatch(string input, string pattern, string group1, out string value1, string group2, out string value2, string group3, out string value3, string group4, out string value4, string group5, out string value5)
    {
        var match = Get(pattern).Match(input);
        value1 = match.Groups[group1].Value;
        value2 = match.Groups[group2].Value;
        value3 = match.Groups[group3].Value;
        value4 = match.Groups[group4].Value;
        value5 = match.Groups[group5].Value;
        return match.Success;
    }

    public static bool TryMatch(string input, string pattern, string group1, out string value1, string group2, out string value2, string group3, out string value3, string group4, out string value4, string group5, out string value5, string group6, out string value6)
    {
        var match = Get(pattern).Match(input);
        value1 = match.Groups[group1].Value;
        value2 = match.Groups[group2].Value;
        value3 = match.Groups[group3].Value;
        value4 = match.Groups[group4].Value;
        value5 = match.Groups[group5].Value;
        value6 = match.Groups[group6].Value;
        return match.Success;
    }

    public static bool TryMatch(string input, string pattern, string group1, out string value1, string group2, out string value2, string group3, out string value3, string group4, out string value4, string group5, out string value5, string group6, out string value6, string group7, out string value7)
    {
        var match = Get(pattern).Match(input);
        value1 = match.Groups[group1].Value;
        value2 = match.Groups[group2].Value;
        value3 = match.Groups[group3].Value;
        value4 = match.Groups[group4].Value;
        value5 = match.Groups[group5].Value;
        value6 = match.Groups[group6].Value;
        value7 = match.Groups[group7].Value;
        return match.Success;
    }

    public static bool TryMatch(string input, string pattern, string group1, out string value1, string group2, out string value2, string group3, out string value3, string group4, out string value4, string group5, out string value5, string group6, out string value6, string group7, out string value7, string group8, out string value8)
    {
        var match = Get(pattern).Match(input);
        value1 = match.Groups[group1].Value;
        value2 = match.Groups[group2].Value;
        value3 = match.Groups[group3].Value;
        value4 = match.Groups[group4].Value;
        value5 = match.Groups[group5].Value;
        value6 = match.Groups[group6].Value;
        value7 = match.Groups[group7].Value;
        value8 = match.Groups[group8].Value;
        return match.Success;
    }
}