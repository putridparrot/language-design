namespace Piper.Runtime;

/// <summary>Conversions between <c>Result</c>s that the compiler writes, where their C# types differ.</summary>
public static class PiperResults
{
    /// <summary>
    /// <paramref name="result"/> with its error converted to <typeparamref name="E2"/>: for an error that joins a set of
    /// several types (<c>Result&lt;T, StockError&gt;</c> to <c>Result&lt;T, object&gt;</c>), or leaves one for a type
    /// all its members convert to. The compiler has checked that the error converts, so the cast can't fail.
    /// </summary>
    public static Result<T, E2> WidenError<T, E1, E2>(Result<T, E1> result) =>
        result.IsOk ? Result<T, E2>.Ok(result.Value) : Result<T, E2>.Err((E2)(object)result.Error!);
}
