using System.ComponentModel.Composition;
using Microsoft.VisualStudio.LanguageServer.Client;
using Microsoft.VisualStudio.Utilities;

namespace Piper.VisualStudio;

/// <summary>
/// The content type of <c>.piper</c> files. It's based on the language server client's own, so their text is coloured by
/// the TextMate grammar (<c>piper.pkgdef</c>) and the rest comes from the server.
/// </summary>
internal static class PiperContentType
{
    public const string Name = "piper";

#pragma warning disable CS0649 // MEF reads these fields' attributes; they never have a value.
    [Export]
    [Name(Name)]
    [BaseDefinition(CodeRemoteContentDefinition.CodeRemoteContentTypeName)]
    internal static ContentTypeDefinition? Definition;

    [Export]
    [FileExtension(".piper")]
    [ContentType(Name)]
    internal static FileExtensionToContentTypeDefinition? Extension;
#pragma warning restore CS0649
}
