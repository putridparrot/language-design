namespace Piper.Runtime;

/// <summary>
/// A Piper enum without fields as text, for an interpolation kind's hole: <c>{status}</c>, an optional one or a list of
/// them, goes in as the variants' texts (their names, or a string enum's texts), as JSON and the data plugin hold them.
/// </summary>
public static class EnumText
{
    public static Option<string> Of<T>(Option<T> value) where T : notnull =>
        value.IsSome ? Option<string>.Some(value.Value.ToString()!) : Option<string>.None;

    public static List<string> Of<T>(IEnumerable<T> values) where T : notnull => [.. values.Select(v => v.ToString()!)];
}
