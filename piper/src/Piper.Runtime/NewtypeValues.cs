namespace Piper.Runtime;

/// <summary>
/// Newtypes in an Option or a list, as their values, for an interpolation kind's hole: <c>{seller}</c>, an
/// <c>Option&lt;UserId&gt;</c> of an int, goes in a <c>sql$</c> hole as an <c>Option&lt;int&gt;</c>. The compiler passes
/// the function that takes the value out.
/// </summary>
public static class NewtypeValues
{
    public static Option<TValue> Of<T, TValue>(Option<T> value, Func<T, TValue> unwrap) =>
        value.IsSome ? Option<TValue>.Some(unwrap(value.Value)) : Option<TValue>.None;

    public static List<TValue> Of<T, TValue>(IEnumerable<T> values, Func<T, TValue> unwrap) => [.. values.Select(unwrap)];
}
