namespace Piper.Runtime;

/// <summary>
/// A string enum's variant's text, <c>InnerHtml = "innerHTML"</c> in Piper: the compiler puts this on the variant's
/// class, and <see cref="PiperEnumJsonConverterFactory"/> reads and writes the variant as its text.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PiperEnumTextAttribute(string text) : Attribute
{
    public string Text { get; } = text;
}
