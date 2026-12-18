using System.Collections.Immutable;
using System.Text;
using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// <c>Patch&lt;Issue&gt;</c>, for a <c>PATCH</c> endpoint's body: a record the compiler writes, beside Issue in its file,
/// with each of Issue's fields optional and None unless given (a field that's already optional, <c>string?</c>, becomes
/// <c>string??</c>: left alone, set to None, or set to a value), and <c>ApplyTo(issue)</c>, which gives the changed Issue,
/// made again so its <c>requires</c> are checked, or why it can't be. In JSON, a field that isn't sent is None, and one
/// sent as <c>null</c> sets an optional field to None; a field that's None isn't written.
/// </summary>
internal static class PatchTypes
{
    public const string Name = "Patch";

    private const string JsonIgnore =
        "System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)";

    /// <summary>The units, with a patch record written beside each record the program names in a <c>Patch&lt;…&gt;</c>.</summary>
    public static ImmutableArray<CompilationUnitSyntax> Expand(ImmutableArray<CompilationUnitSyntax> units)
    {
        var nodes = units.SelectMany(unit => SyntaxWalker.DescendantsAndSelf(unit)).ToList();
        var patched = nodes.Select(PatchedName).OfType<string>().ToHashSet();
        // A program with a Patch type of its own means that one.
        if (patched.Count == 0 || nodes.Any(n => n is RecordDeclarationSyntax or ClassDeclarationSyntax or EnumDeclarationSyntax
                or TraitDeclarationSyntax or TypeAliasDeclarationSyntax && ((DeclarationSyntax)n).Name.Text == Name))
            return units;
        return [.. units.Select(unit =>
        {
            var records = unit.Declarations.OfType<RecordDeclarationSyntax>()
                .Where(r => patched.Contains(r.Name.Text) && r.TypeParameters.IsEmpty && r.Newtype is null && r.PatchOf is null && !r.Name.IsMissing)
                .ToList();
            return records.Count == 0 ? unit : unit with { Declarations = unit.Declarations.AddRange(records.SelectMany(r => Patch(r))) };
        })];
    }

    /// <summary>The C# name of a patch record, whose Piper name, <c>Patch&lt;Issue&gt;</c>, isn't an identifier.</summary>
    public static string CSharpName(string name) =>
        name.StartsWith(Name + "<", StringComparison.Ordinal) ? $"PiperPatch_{name[(Name.Length + 1)..^1]}" : name;

    /// <summary>The record named in <c>Patch&lt;Issue&gt;</c>, as a type or in an expression (<c>Patch&lt;Issue&gt;(…)</c>).</summary>
    private static string? PatchedName(SyntaxNode node) => node switch
    {
        NamedTypeSyntax { Qualifier.IsEmpty: true, Name.Text: Name, TypeArguments: [NamedTypeSyntax { TypeArguments.IsEmpty: true } target] } => target.Name.Text,
        NameExpressionSyntax { Identifier.Text: Name, TypeArguments: [NamedTypeSyntax { TypeArguments.IsEmpty: true } target] } => target.Name.Text,
        _ => null,
    };

    private static ImmutableArray<DeclarationSyntax> Patch(RecordDeclarationSyntax record)
    {
        var span = record.Name.Span;
        var template = new SyntaxTemplate(span);
        var name = record.Name with { Text = $"{Name}<{record.Name.Text}>", IsGenerated = true };
        var target = record.Name with { IsGenerated = true };

        // Each field optional, None unless given, and left out of JSON when it's None.
        var ignore = (AttributeSyntax)((RecordDeclarationSyntax)template.Declarations($"record R([{JsonIgnore}] x: int);")[0]).Fields[0].Attributes[0];
        // Copies the compiler wrote, so the user's names in them aren't recorded (for hovering and renaming) twice.
        var fields = record.Fields.Select(SyntaxTemplate.Generated).Select(field => field with
        {
            Type = new OptionalTypeSyntax(field.Type.Span, field.Type) { IsGenerated = true },
            Default = template.Expression("None"),
            Attributes = field.Attributes.Add(ignore),
            Params = null,
        }).ToList();

        // The record made again from the patch's fields where it has them, and the target's elsewhere.
        var arguments = new StringBuilder();
        foreach (var field in record.Fields)
            arguments.Append($"{(arguments.Length == 0 ? "" : ", ")}{field.Name.Text}: this.{field.Name.Text} ?? target.{field.Name.Text}");

        var declarations = template.Declarations($$"""
            record $patch($fields: unit);

            extend $patch {
                /// The target with the fields this patch gives changed, or, if that breaks one of its conditions, why.
                fn ApplyTo(target: $record) => Result<$record, string> {
                    mut changed: Result<$record, string> = Err("");
                    try {
                        changed = Ok($record({{arguments}}));
                    } catch (e: System.ArgumentException) {
                        changed = Err(e.Message);
                    }
                    changed
                }
            }
            """, ("patch", name), ("fields", fields), ("record", target));
        var patch = (RecordDeclarationSyntax)declarations[0] with
        {
            PatchOf = record,
            Private = record.Private,
            Public = record.Public,
            Documentation = $"Changes to a {record.Name.Text}: each field it gives (Some) replaces the {record.Name.Text}'s, by ApplyTo.",
        };
        return [patch, declarations[1]];
    }
}
