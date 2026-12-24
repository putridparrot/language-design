namespace Piper.Binding;

/// <summary>Describes symbols in Piper syntax, for the editor's hovers and completion details and <c>piper doc</c>: <c>fn area() =&gt; double</c>.</summary>
public static class SymbolDisplay
{
    /// <remarks>An exported top-level declaration (or a method a <c>public extend</c> adds) shows its <c>public</c>.</remarks>
    public static string Describe(Symbol symbol) =>
        (symbol.IsExported && symbol is GenericTypeDefinition or FunctionSymbol ? "public " : "") + DescribeCore(symbol);

    /// <summary>
    /// A type's member as it's written in the type, without the type's name in front: <c>fn area() =&gt; double</c>, not
    /// <c>fn Shape.area() =&gt; double</c>. For pages that list members under their type.
    /// </summary>
    public static string DescribeMember(Symbol member) => member switch
    {
        MethodSymbol { IsAccessor: true, IsIndexerAccessor: false } getter when getter.Name.StartsWith("get_", StringComparison.Ordinal) =>
            $"{(getter.IsStatic ? "static " : "")}prop {getter.DisplayName} => {getter.ReturnType} {{ get; }}",
        MethodSymbol { IsConstructor: false } method => Function(method, ""),
        _ => DescribeCore(member),
    };

    private static string DescribeCore(Symbol symbol) => symbol switch
    {
        ConstantSymbol c => $"const {c.Name}: {c.Type}{(c.Value is BoundLiteralExpression literal ? $" = {ConstantText(literal.Value)}" : "")}",
        VariableSymbol { Kind: VariableKind.Parameter } v => $"{v.Name}: {v.Type}",
        VariableSymbol { Kind: VariableKind.This } v => $"this: {v.Type}",
        VariableSymbol { Kind: VariableKind.StaticField } v => $"static {(v.IsMutable ? "mut" : "let")} {v.Name}: {v.Type}",
        VariableSymbol v => $"{(v.IsMutable ? "mut" : "let")} {v.Name}: {v.Type}",
        // A trait's or extend block's property, which is its getter to the compiler.
        MethodSymbol { IsAccessor: true, IsIndexerAccessor: false } getter when getter.Name.StartsWith("get_", StringComparison.Ordinal) =>
            $"{(getter.IsStatic ? "static " : "")}prop {getter.ContainingType}.{getter.DisplayName} => {getter.ReturnType} {{ get; }}",
        MethodSymbol { IsConstructor: true } c =>
            $"{(c.IsPrivate ? "private " : c.IsProtected ? "protected " : "")}{c.ContainingType}({string.Join(", ", c.Parameters.Select(p => $"{p.Name}: {p.Type}"))})",
        MethodSymbol m => Function(m, $"{m.ContainingType}."),
        FunctionSymbol f => Function(f, ""),
        RecordSymbol { IsNewtype: true, Fields: [var value] } r => $"newtype {r.Name}{TypeParameters(r.TypeParameters)} = {value.Type}{Requires(r.Invariants)}",
        RecordSymbol r => $"record {(r.IsStruct ? "struct " : "")}{r.Name}{TypeParameters(r.TypeParameters)}({Fields(r.Fields)}){Requires(r.Invariants)}",
        EnumSymbol e => $"enum {e.Name}{TypeParameters(e.TypeParameters)} {{ {string.Join(", ", e.Variants.Select(Variant))} }}",
        TraitSymbol t => Trait(t),
        VariantSymbol v => $"{v.Enum.Name}.{Variant(v)}",
        // As they're written: one that computes its value as a function is (`=> T`), one that stores it as a field is (`: T`).
        IndexerSymbol i =>
            $"{Access(i.IsPublic, i.IsProtected)}prop this[{string.Join(", ", i.Parameters.Select(p => $"{p.Name}: {p.Type}"))}] => {i.Type} " +
            $"{{ get;{(i.Setter is null ? "" : i.HasPrivateSetter ? " private set;" : i.HasProtectedSetter ? " protected set;" : " set;")} }}",
        FieldSymbol { IsProperty: true } p =>
            $"{Access(p.IsPublic, p.IsProtected)}{(p.IsStatic ? "static " : "")}prop {p.Name}{(p.IsAutomatic ? ":" : " =>")} {p.Type} " +
            $"{{ get;{(!p.IsMutable ? "" : $" {(p.HasPrivateSetter ? "private " : p.HasProtectedSetter ? "protected " : "")}{(p.IsInitOnly ? "init" : "set")};")} }}",
        FieldSymbol { IsStatic: true } f => $"static {(f.IsMutable ? "mut" : "let")} {f.Name}: {f.Type}",
        FieldSymbol f => $"{f.Name}: {f.Type}",
        TypeParameterSymbol p => p.Constraints.IsEmpty ? $"type parameter {p.Name}" : $"type parameter {p.Name}: {string.Join(" + ", p.Constraints)}",
        // Taken on trust, so it says so: the compiler doesn't check what the class shares.
        ClassSymbol c when Sharing.IsMarkedShareable(c) => $"[Shareable] {c.Name}{TypeParameters(c.TypeParameters)} (safe on several threads, taken on trust)",
        ClrTypeSymbol clr => $".NET {Kind(clr.Type)} {clr.Type.FullName ?? clr.Name}",
        TypeSymbol type when ClrTypes.ToClr(type) is { } clr => $"{type.Name} (.NET {clr.FullName})",
        TypeSymbol type => type.Name,
        NamespaceSymbol n => $"namespace {n.FullName}",
        _ => symbol.Name,
    };

    private static string ConstantText(object value) => value switch
    {
        string s => $"\"{s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n")}\"",
        char c => $"'{c}'",
        bool b => b ? "true" : "false",
        _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!,
    };

    private static string Access(bool isPublic, bool isProtected) => isPublic ? "" : isProtected ? "protected " : "private ";

    private static string Function(FunctionSymbol function, string owner)
    {
        var modifiers = (function is MethodSymbol { IsStatic: true } ? "static " : "") + (function.IsAsync ? "async " : "");
        var parameters = string.Join(", ", function.Parameters.Select(p => $"{p.Name}: {p.Type}{(p.Default is { } d ? $" = {d.Text}" : "")}"));
        var result = function.ReturnType == TypeSymbol.Unit ? "" : $" => {function.ReturnType}";
        if (function is MethodSymbol { IsOperator: true })
            return $"{modifiers}operator {function.Name}({parameters}){result}{Requires(function.Preconditions)}";
        return $"{modifiers}fn {owner}{function.Name}{TypeParameters(function.TypeParameters)}({parameters}){result}{Requires(function.Preconditions)}";
    }

    /// <summary>A function's or record's `requires` clauses, one per line.</summary>
    private static string Requires(IEnumerable<BoundContract> contracts) => string.Concat(contracts.Select(c => $"\n    requires {c.Text}"));

    private static string Trait(TraitSymbol trait)
    {
        var parents = trait.Parents.IsEmpty ? "" : $": {string.Join(", ", trait.Parents)}";
        var methods = trait.Methods.Select(m => "    " + Function(m, "") + (m.IsAbstract ? ";" : " = …;"));
        return $"trait {trait.Name}{TypeParameters(trait.TypeParameters)}{parents} {{\n{string.Join("\n", methods)}\n}}";
    }

    private static string Variant(VariantSymbol variant) => variant.Fields.IsEmpty ? variant.Name : $"{variant.Name}({Fields(variant.Fields)})";

    private static string Fields(IEnumerable<FieldSymbol> fields) =>
        string.Join(", ", fields.Select(f => $"{f.Name}: {f.Type}{(f.Default is { } d ? $" = {d.Text}" : "")}"));

    public static string TypeParameters(IReadOnlyCollection<TypeParameterSymbol> parameters) =>
        parameters.Count == 0
            ? ""
            : $"<{string.Join(", ", parameters.Select(p => p.Constraints.IsEmpty ? p.Name : $"{p.Name}: {string.Join(" + ", p.Constraints)}"))}>";

    private static string Kind(Type type) =>
        type.IsInterface ? "interface" : type.IsEnum ? "enum" : type.IsValueType ? "struct" : "class";
}
