namespace Piper.Runtime;

/// <summary>
/// On a function's or lambda's result, written by the compiler: the errors its <c>Result</c> can hold, where its C# type
/// says more because the error is a set (<c>IssueError.Invalid | IssueError.NoIssue</c> is a <c>Result&lt;T,
/// IssueError&gt;</c> in C#, and <c>StockError | string</c> a <c>Result&lt;T, object&gt;</c>). Each is a whole type, or an
/// enum variant's type (<c>IssueError.Invalid</c>). For what reads a handler by reflection, such as Piper.Web's OpenAPI
/// description, which lists only the statuses these give.
/// </summary>
[AttributeUsage(AttributeTargets.ReturnValue)]
public sealed class PiperErrorsAttribute(params Type[] errors) : Attribute
{
    public IReadOnlyList<Type> Errors { get; } = errors;
}
