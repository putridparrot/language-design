using System.Collections.Immutable;
using Piper.Diagnostics;
using Piper.Syntax;

namespace Piper.Binding;

/// <summary>
/// <c>const</c> declarations: at the top level, in classes and in blocks. A constant's value is worked out when it's
/// first used (by another constant, a default value, …) or, at the latest, once functions are declared, so constants
/// can be declared in any order and any file. Uses are bound as the value itself.
/// </summary>
public sealed partial class Binder
{
    /// <summary>The program's own diagnostics: what a constant's value reports belongs there even if a Trial is the first to use it.</summary>
    private readonly DiagnosticBag _programDiagnostics;

    /// <summary>Where each constant not yet worked out was declared.</summary>
    private readonly Dictionary<ConstantSymbol, (FileContext File, Scope Scope)> _pendingConstants = [];

    private readonly HashSet<ConstantSymbol> _evaluatingConstants = [];

    /// <summary>Declares the constants of every file and class, before anything that could name one is bound.</summary>
    private ImmutableArray<ConstantSymbol> DeclareConstants(IEnumerable<ClassSymbol> classes)
    {
        var constants = ImmutableArray.CreateBuilder<ConstantSymbol>();
        foreach (var file in _files)
        {
            InFile(file);
            foreach (var syntax in file.Unit.Declarations.OfType<ConstDeclarationSyntax>())
            {
                var constant = new ConstantSymbol(syntax) { DeclaringFile = file.Source };
                _pendingConstants.Add(constant, (file, file.Scope));
                if (syntax.Name.IsMissing)
                    continue;
                Declare(constant, syntax, file);
                constants.Add(constant);
            }
        }
        foreach (var @class in classes)
        {
            var file = FileOf(@class);
            InFile(file);
            var scope = new Scope(file.Scope);
            var own = ImmutableArray.CreateBuilder<ConstantSymbol>();
            foreach (var syntax in @class.Declaration.Constants)
            {
                var constant = new ConstantSymbol(syntax) { Owner = @class, Documentation = syntax.Documentation, DeclaringFile = file.Source, Namespace = file.Namespace };
                _pendingConstants.Add(constant, (file, scope));
                if (syntax.Name.IsMissing)
                    continue;
                Declared(constant, syntax.Name);
                if (constant.Name == @class.Name || ReservedMemberNames.Contains(constant.Name) || !scope.TryDeclare(constant))
                    ReportMemberClash(syntax.Name);
                else
                    own.Add(constant);
            }
            @class.Constants = own.ToImmutable();
        }
        return constants.ToImmutable();
    }

    private void BindConstants()
    {
        foreach (var constant in _pendingConstants.Keys.ToList())
            Evaluate(constant);
    }

    /// <summary>A scope in which a class's type parameters and constants are visible.</summary>
    private static Scope ClassScope(ClassSymbol @class, FileContext file)
    {
        var scope = TypeParameterScope(@class, file);
        foreach (var constant in @class.Constants)
            scope.TryDeclare(constant);
        return scope;
    }

    /// <summary><c>const Max = 5;</c> in a block: declared once its value is bound, as a variable is.</summary>
    private BoundStatement BindConstStatement(ConstStatementSyntax syntax)
    {
        var constant = new ConstantSymbol(syntax.Declaration) { DeclaringFile = _file.Source };
        EvaluateIn(constant);
        Declared(constant, syntax.Declaration.Name);
        if (!syntax.Declaration.Name.IsMissing && !_scope.TryDeclare(constant))
            _diagnostics.ReportDuplicateDeclaration(syntax.Declaration.Name.Span, constant.Name);
        return new BoundBlockStatement([]);
    }

    /// <summary>A use of a constant: its value, as an expression of its own.</summary>
    private BoundExpression ConstantValue(ConstantSymbol constant)
    {
        Evaluate(constant);
        return constant.Value switch
        {
            null => new BoundErrorExpression(),
            BoundLiteralExpression literal => new BoundLiteralExpression(literal.Value, literal.Type),
            var value => value,
        };
    }

    private void Evaluate(ConstantSymbol constant)
    {
        if (_evaluatingConstants.Contains(constant))
        {
            // Reported at that constant, in its own file.
            var (source, name) = (_programDiagnostics.CurrentSource, constant.Declaration.Name);
            _programDiagnostics.CurrentSource = constant.DeclaringFile!;
            _programDiagnostics.ReportConstantCycle(name.Span, name.Text);
            _programDiagnostics.CurrentSource = source;
            return;
        }
        if (!_pendingConstants.TryGetValue(constant, out var declared))
            return;

        var (file, scope, diagnostics, @class, trials) = (_file, _scope, _diagnostics, _currentClass, _trials);
        var current = _programDiagnostics.CurrentSource;
        _evaluatingConstants.Add(constant);
        try
        {
            _diagnostics = _programDiagnostics;
            _trials = 0;
            InFile(declared.File);
            _scope = declared.Scope;
            _currentClass = constant.Owner as ClassSymbol;
            EvaluateIn(constant);
        }
        finally
        {
            _evaluatingConstants.Remove(constant);
            _pendingConstants.Remove(constant);
            _programDiagnostics.CurrentSource = current;
            (_file, _scope, _diagnostics, _currentClass, _trials) = (file, scope, diagnostics, @class, trials);
        }
    }

    /// <summary>Works out a constant's type and value in the current scope.</summary>
    private void EvaluateIn(ConstantSymbol constant)
    {
        var syntax = constant.Declaration;
        var declaredType = syntax.Type is null ? null : BindValueType(syntax.Type, "constant");
        if (declaredType is not null)
            constant.Type = declaredType;
        // Said before it's bound, as a call in it may be to a function that isn't declared yet.
        if (NotConstant(syntax.Value) is { } culprit)
        {
            _diagnostics.ReportNotConstant(culprit.Span, NotConstantReason);
            return;
        }
        int reported = _diagnostics.Count;
        var bound = RequireValue(BindExpression(syntax.Value, declaredType), syntax.Value.Span);
        if (declaredType is not null)
            bound = Convert(bound, declaredType, syntax.Value.Span);
        var type = declaredType ?? bound.Type;
        constant.Type = type;
        if (bound.Type == TypeSymbol.Error || type == TypeSymbol.Error)
            return;
        bool isEnum = type is ClrTypeSymbol { Type.IsEnum: true };
        if (!IsConstantType(type))
        {
            _diagnostics.ReportNotConstant(syntax.Type?.Span ?? syntax.Value.Span,
                $"A constant can't be a '{type}': only a number, bool, char, string, duration or .NET enum.");
            return;
        }
        if (isEnum)
            constant.Value = IsAttributeConstant(bound) ? bound : null;
        else if (ConstantFolding.Constant(bound) is { } value)
            constant.Value = new BoundLiteralExpression(value, type);
        // Overflow or division by zero has been said.
        if (constant.Value is null && _diagnostics.Count == reported)
            _diagnostics.ReportNotConstant(syntax.Value.Span, NotConstantReason);
    }

    /// <summary>What a constant can be: a number, bool, char, string, duration or .NET enum.</summary>
    private static bool IsConstantType(TypeSymbol type) =>
        type.IsNumeric || type == TypeSymbol.Bool || type == TypeSymbol.Char || type == TypeSymbol.String || IsDuration(type) ||
        type is ClrTypeSymbol { Type.IsEnum: true };

    /// <summary>
    /// A trait's <c>const Symbol: string;</c> (a static getter): its type must be one a constant can have, and its
    /// default, if it has one, a constant.
    /// </summary>
    private void CheckTraitConstant(FunctionDeclarationSyntax syntax, MethodSymbol getter)
    {
        if (getter.ReturnType != TypeSymbol.Error && !IsConstantType(getter.ReturnType))
            _diagnostics.ReportNotConstant(syntax.ReturnType!.Span, $"A constant can't be a '{getter.ReturnType}': only a number, bool, char, string, duration or .NET enum.");
        if (syntax.ExpressionBody is { } value && NotConstant(value) is { } culprit)
            _diagnostics.ReportNotConstant(culprit.Span, NotConstantReason);
    }

    /// <summary>
    /// The getters an extend block (or class) gets for the trait constants it gives with constants of its own:
    /// <c>extend Metre: Unit { const Symbol = "m"; }</c> implements <c>Unit</c>'s <c>const Symbol: string;</c> with a
    /// static getter of its value, which a bound reads (<c>T.Symbol</c>). The constant must be one the block or class
    /// declares, as the getter names it there.
    /// </summary>
    private IEnumerable<FunctionDeclarationSyntax> TraitConstantGetters(ExtendInfo extend)
    {
        // A trait's own extend block isn't one: a trait isn't a NamedTypeDefinition.
        if (extend.Target is not NamedTypeDefinition definition || extend.Traits.Count == 0)
            yield break;
        var scope = extend.StaticScope ?? extend.TypeParameterScope;
        var written = extend.Syntax.Methods.Select(m => m.Name.Text).ToHashSet();
        foreach (var trait in extend.Traits.SelectMany(t => WithAncestors(t.Trait)).Distinct().ToList())
        {
            // Only Piper's traits have constants; a .NET interface (IDisposable, say) has no trait definition.
            if (trait.TraitDefinition is not TraitSymbol traitDefinition)
                continue;
            var map = TypeSubstitution.MapFor(trait);
            foreach (var required in traitDefinition.Methods.Where(m => m.Declaration is { IsTraitConstant: true, AccessorOf: not null }))
            {
                var name = required.Declaration!.AccessorOf!;
                if (written.Contains(required.Name) || definition.Methods.Any(m => m.Name == required.Name) ||
                    scope.Lookup(name) is not ConstantSymbol { Owner: not null } constant || TypeSyntaxFor(TypeSubstitution.Substitute(required.ReturnType, map), constant.Declaration.Name.Span) is not { } type)
                    continue;
                written.Add(required.Name);
                var span = constant.Declaration.Name.Span;
                Token Generated(string text, TokenKind kind = TokenKind.Identifier) => new(kind, span, text) { IsGenerated = true };
                yield return new FunctionDeclarationSyntax(span, Generated(required.Name), [], Generated("static", TokenKind.StaticKeyword), [], type, null,
                    new NameExpressionSyntax(span, Generated(name)) { IsGenerated = true })
                {
                    AccessorOf = name,
                    IsTraitConstant = true,
                    IsGenerated = true,
                };
            }
        }
    }

    /// <summary>A constant's type written out, for a getter the binder makes: a builtin's name, or a .NET type's full name.</summary>
    private static TypeSyntax? TypeSyntaxFor(TypeSymbol type, Piper.Text.TextSpan span)
    {
        Token Generated(string text) => new(TokenKind.Identifier, span, text) { IsGenerated = true };
        if (TypeSymbol.Builtins.Contains(type))
            return new NamedTypeSyntax(span, [], Generated(type.Name), []) { IsGenerated = true };
        if (type is ClrTypeSymbol { Type: { IsNested: false, Namespace: { } ns } clr })
            return new NamedTypeSyntax(span, [.. ns.Split('.').Select(Generated)], Generated(clr.Name), []) { IsGenerated = true };
        return null;
    }

    private const string NotConstantReason =
        "A constant's value must be known when compiling: a literal, another constant, a .NET constant or enum member, or an operator on those. Use 'static let' in a class, or a function, for one worked out as the program runs.";

    /// <summary>The part of <paramref name="syntax"/> that couldn't be constant whatever it means: a call, a lambda, ….</summary>
    private static ExpressionSyntax? NotConstant(ExpressionSyntax syntax) => syntax switch
    {
        LiteralExpressionSyntax or NameExpressionSyntax or NameOfExpressionSyntax or ErrorExpressionSyntax => null,
        MemberAccessExpressionSyntax member => NotConstant(member.Target),
        ParenthesizedExpressionSyntax parenthesized => NotConstant(parenthesized.Expression),
        UnaryExpressionSyntax unary => NotConstant(unary.Operand),
        BinaryExpressionSyntax binary => NotConstant(binary.Left) ?? NotConstant(binary.Right),
        CastExpressionSyntax cast => NotConstant(cast.Operand),
        InterpolatedStringExpressionSyntax { Prefix: null } interpolated => interpolated.Parts.OfType<InterpolationSyntax>()
            .Select(hole => hole.Alignment is null && hole.Format is null ? NotConstant(hole.Expression) : hole.Expression).FirstOrDefault(e => e is not null),
        _ => syntax,
    };

    /// <summary>A type's constant (for a class, or one of its Piper base classes').</summary>
    private static ConstantSymbol? FindConstant(TypeSymbol type, string name) => type.OriginalDefinition switch
    {
        ClassSymbol @class => @class.SelfAndBases().SelectMany(c => c.Constants).FirstOrDefault(c => c.Name == name),
        NamedTypeDefinition definition => definition.Constants.FirstOrDefault(c => c.Name == name),
        _ => null,
    };

    /// <summary>
    /// The constants of an extend block whose type is declared in Piper (<c>extend Point { const Max = 10; }</c>),
    /// added to the type's: named <c>Point.Max</c>, or <c>Max</c> in the block.
    /// </summary>
    private void DeclareExtendConstants(ExtendDeclarationSyntax syntax, TypeSymbol target, FileContext file, Scope blockScope)
    {
        if (syntax.Constants.IsEmpty)
            return;
        if (target is not NamedTypeDefinition { IsRuntimeType: false } definition)
        {
            foreach (var constant in syntax.Constants)
                _diagnostics.ReportClassMember(constant.Name.Span,
                    $"Only a type declared in Piper can have constants of its own, not '{target.Name}'; declare this one at the top level.");
            return;
        }
        var own = definition.Constants.ToBuilder();
        foreach (var syntaxConstant in syntax.Constants)
        {
            var constant = new ConstantSymbol(syntaxConstant)
            {
                Owner = definition, InExtend = true, Documentation = syntaxConstant.Documentation, DeclaringFile = file.Source, Namespace = file.Namespace,
            };
            _pendingConstants.Add(constant, (file, blockScope));
            if (syntaxConstant.Name.IsMissing)
                continue;
            Declared(constant, syntaxConstant.Name);
            bool clashes = constant.Name == definition.Name || ReservedMemberNames.Contains(constant.Name) ||
                           own.Any(c => c.Name == constant.Name) || definition.Methods.Any(m => m.Name == constant.Name) ||
                           (definition is EnumSymbol @enum && @enum.FindVariant(constant.Name) is not null) ||
                           (definition is RecordSymbol record && record.Declaration.Fields.Any(f => f.Name.Text == constant.Name));
            if (clashes || !blockScope.TryDeclare(constant))
                ReportMemberClash(syntaxConstant.Name);
            else
                own.Add(constant);
        }
        definition.Constants = own.ToImmutable();
    }

    /// <summary>Records a use of a class's constant, which must be accessible here.</summary>
    private void UseClassConstant(ConstantSymbol constant, Token name)
    {
        Record(name, constant);
        if (constant.IsPublic)
            return;
        if (constant.Owner is ClassSymbol owner)
            CheckMemberAccessible(constant.Name, owner, constant.IsProtected, receiver: null, name.Span);
        // A private constant of an extend block is its file's, as a private extend method is.
        else if (constant.DeclaringFile != _file.Source)
            _diagnostics.ReportPrivateMember(name.Span, constant.Name, constant.Owner!.Name);
    }

    /// <summary>The constant a pattern names (<c>Max</c>, <c>Limits.Max</c>), if it names one.</summary>
    private ConstantSymbol? PatternConstant(PatternSyntax syntax)
    {
        switch (syntax)
        {
            case IdentifierPatternSyntax { IsBinding: false, Identifier: { IsMissing: false } name }:
                return _scope.Lookup(name.Text) as ConstantSymbol;
            case ConstructorPatternSyntax { HasArgumentList: false, Qualifier: { IsMissing: false } qualifier, Name: { IsMissing: false } name } constructor:
                return ResolvePatternQualifier(constructor.Namespace, qualifier, use: false) switch
                {
                    NamespaceSymbol @namespace => MemberOf(@namespace, name.Text) as ConstantSymbol,
                    NamedTypeDefinition type => FindConstant(type, name.Text),
                    _ => null,
                };
            default:
                return null;
        }
    }

    /// <summary>Records the names of a pattern that is <paramref name="constant"/>, which must be accessible here.</summary>
    private void UsePatternConstant(PatternSyntax syntax, ConstantSymbol constant)
    {
        if (syntax is IdentifierPatternSyntax { Identifier: var bare })
        {
            Record(bare, constant);
            return;
        }
        var qualified = (ConstructorPatternSyntax)syntax;
        Record(qualified.Qualifier!, ResolvePatternQualifier(qualified.Namespace, qualified.Qualifier!, use: true));
        if (constant.Owner is null)
            Record(qualified.Name, constant);
        else
            UseClassConstant(constant, qualified.Name);
    }
}
