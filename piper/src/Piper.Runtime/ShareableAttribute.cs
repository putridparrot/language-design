namespace Piper.Runtime;

/// <summary>
/// <c>[Shareable]</c> on a class: safe for several threads to use at once, by means the compiler can't see
/// (<c>Interlocked</c>, a <c>volatile</c> flag, a .NET type that's thread-safe inside), as Swift's
/// <c>@unchecked Sendable</c> says. It's taken on trust: the compiler stops checking the class's fields where a value
/// must be shareable (a singleton, a static field, an in-process actor's message). It doesn't make the class
/// immutable, or data to send to another process.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ShareableAttribute : Attribute;
