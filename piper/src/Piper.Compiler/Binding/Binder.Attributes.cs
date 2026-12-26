using System.Collections.Immutable;
using System.Reflection;
using Piper.Syntax;

namespace Piper.Binding;

public sealed partial class Binder
{
    /// <summary>
    /// Binds the attributes of every type, field, function, method and parameter. They run after all signatures are
    /// bound, since their arguments can name any type (<c>AttributeTargets.Method</c>), and before bodies, which
    /// report uses of <c>[Obsolete]</c> declarations.
    /// </summary>
    private void BindAttributes(IEnumerable<TypeSymbol> types, IEnumerable<FunctionInfo> functions)
    {
        foreach (var type in types)
        {
            var (declaration, fields) = type switch
            {
                RecordSymbol record => ((DeclarationSyntax?)record.Declaration, record.Declaration.Fields.Select(f => (record.Fields, f))),
                EnumSymbol { Declaration: { } syntax } @enum => (syntax, syntax.Variants.Zip(@enum.Variants, (v, symbol) => (v, symbol))
                    .SelectMany(pair => pair.v.Fields.Select(f => (pair.symbol.Fields, f)))),
                TraitSymbol trait => (trait.Declaration, []),
                ClassSymbol @class => (@class.Declaration, []),
                _ => (null, []),
            };
            if (declaration is null)
                continue;
            InFile(FileOf(type));
            type.Attributes = BindAttributeList(declaration.Attributes, type is TraitSymbol ? AttributeTargets.Interface : AttributeTargets.Class, "a type",
                isAttributeClass: type is ClassSymbol { ClrBase.Type: var clrBase } && typeof(Attribute).IsAssignableFrom(clrBase));
            if (type is ClassSymbol classType)
                BindClassMemberAttributes(classType);
            if (type is EnumSymbol { Declaration: { } enumSyntax } variantsOf)
            {
                foreach (var (syntax, variant) in enumSyntax.Variants.Zip(variantsOf.Variants).Where(pair => !pair.First.Attributes.IsEmpty))
                    variant.Attributes = BindAttributeList(syntax.Attributes, AttributeTargets.Class, "a variant");
            }
            foreach (var (symbols, syntax) in fields)
            {
                if (symbols.FirstOrDefault(f => f.Name == syntax.Name.Text) is { } field)
                    field.Attributes = BindAttributeList(syntax.Attributes, AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, "a field");
            }

            // Required trait methods have no body, so they aren't among the functions below.
            if (type is TraitSymbol required)
            {
                foreach (var syntax in required.Declaration.Methods.Where(m => !m.HasBody))
                {
                    if (required.Methods.FirstOrDefault(m => m.Declaration == syntax) is { } method)
                        BindFunctionAttributes(method, syntax);
                }
            }
        }

        foreach (var function in functions)
        {
            InFile(function.File);
            BindFunctionAttributes(function.Symbol, function.Syntax);
        }
    }

    /// <summary>
    /// A class's field, property and indexer attributes. A public field or an automatic property is a C# property with a
    /// backing field, so an attribute goes on the property if it applies to properties, otherwise on the field
    /// (<c>[field: …]</c>); a property with accessors has no field; a private or protected field is a C# field. Its
    /// constructor's parameters are plain ones, whose attributes .NET reads there (<c>[FromKeyedServices("fast")]</c>).
    /// </summary>
    private void BindClassMemberAttributes(ClassSymbol @class)
    {
        foreach (var syntax in @class.Declaration.Parameters.Where(p => !p.Attributes.IsEmpty))
        {
            if (@class.Parameters.FirstOrDefault(p => p.Name == syntax.Name.Text) is { } parameter)
                parameter.Attributes = BindAttributeList(syntax.Attributes, AttributeTargets.Parameter, "a parameter");
        }
        foreach (var syntax in @class.Declaration.Fields.Where(f => !f.Attributes.IsEmpty))
        {
            if (syntax.IsIndexer)
            {
                if (@class.Indexers.FirstOrDefault(i => ReferenceEquals(i.Getter.Declaration!.Parameters.FirstOrDefault(), syntax.Parameters.FirstOrDefault())) is { } indexer)
                    indexer.Attributes = BindAttributeList(syntax.Attributes, AttributeTargets.Property, "an indexer");
                continue;
            }
            if (@class.Fields.Concat(@class.StaticFields).FirstOrDefault(f => f.Name == syntax.Name.Text) is not { } field)
                continue;
            var (targets, what) = field switch
            {
                { IsProperty: false, IsPublic: false } => (AttributeTargets.Field, "a field"),
                { IsProperty: true, IsAutomatic: false } => (AttributeTargets.Property, "a property"),
                _ => (AttributeTargets.Property | AttributeTargets.Field, field.IsProperty ? "a property" : "a field"),
            };
            field.Attributes = BindAttributeList(syntax.Attributes, targets, what);
        }
        // An event is a C# field-like event: an attribute goes on the event, or with `[field: …]` on its delegate field.
        foreach (var syntax in @class.Declaration.Events.Where(e => !e.Attributes.IsEmpty))
        {
            if (@class.Events.FirstOrDefault(e => e.Name == syntax.Name.Text) is { } @event)
                @event.Attributes = BindAttributeList(syntax.Attributes, AttributeTargets.Event | AttributeTargets.Field, "an event");
        }
    }

    private void BindFunctionAttributes(FunctionSymbol function, FunctionDeclarationSyntax syntax)
    {
        function.Attributes = BindAttributeList(syntax.Attributes, AttributeTargets.Method, "a function");
        foreach (var (parameter, parameterSyntax) in function.Parameters.Zip(syntax.Parameters))
            parameter.Attributes = BindAttributeList(parameterSyntax.Attributes, AttributeTargets.Parameter, "a parameter");
    }

    /// <param name="targets">
    /// Where the attributes go in C#. A field allows several: its attribute goes on the record's property if it applies to
    /// properties, otherwise its backing field, otherwise its constructor parameter.
    /// </param>
    /// <param name="isAttributeClass">Whether they're on a class deriving from <see cref="Attribute"/>, the only type some can go on.</param>
    private ImmutableArray<BoundAttribute> BindAttributeList(ImmutableArray<AttributeSyntax> syntax, AttributeTargets targets, string what, bool isAttributeClass = false)
    {
        var attributes = ImmutableArray.CreateBuilder<BoundAttribute>();
        foreach (var attribute in syntax)
        {
            // `[return: NotNull]` names where the attribute goes; without a target, the declaration's own place is chosen.
            AttributeTargets? written = null;
            if (attribute.Target is { } targetToken)
            {
                written = ExplicitTarget(targetToken.Text, targets);
                if (written is null)
                {
                    _diagnostics.ReportUnknownAttributeTarget(targetToken.Span, targetToken.Text, what,
                        [.. ExplicitTargetNames.Where(t => ExplicitTarget(t.Name, targets) is not null).Select(t => t.Name)]);
                    BindAttribute(attribute);
                    continue;
                }
            }
            if (BindAttribute(attribute) is not { } bound)
                continue;
            var type = ClrTypes.ToClr(bound.Type)!;
            var usage = type.GetCustomAttribute<AttributeUsageAttribute>(inherit: true) ?? new AttributeUsageAttribute(AttributeTargets.All);
            var target = written is { } chosen
                ? ((usage.ValidOn & chosen) == 0 ? null : chosen)
                : (usage.ValidOn & targets) switch
                {
                    0 => (AttributeTargets?)null,
                    // An event's delegate field takes an attribute only when `[field: …]` says so, as in C#.
                    var valid when targets.HasFlag(AttributeTargets.Event) => valid.HasFlag(AttributeTargets.Event) ? AttributeTargets.Event : null,
                    var valid when targets.HasFlag(AttributeTargets.Property) && valid.HasFlag(AttributeTargets.Property) => AttributeTargets.Property,
                    var valid when targets.HasFlag(AttributeTargets.Field) && valid.HasFlag(AttributeTargets.Field) => AttributeTargets.Field,
                    var valid => valid,
                };
            if (target is null)
            {
                _diagnostics.ReportAttributeTarget(attribute.Name.Span, bound.Type.Name,
                    written == AttributeTargets.ReturnValue ? "a return value" : what, usage.ValidOn);
                continue;
            }
            // Their own usage says any class; that it has to be an attribute's is C#'s rule.
            if (target == AttributeTargets.Class && !isAttributeClass && (type == typeof(AttributeUsageAttribute) || type == typeof(System.Diagnostics.ConditionalAttribute)))
            {
                _diagnostics.ReportNotAnAttributeClass(attribute.Name.Span, bound.Type.Name, what);
                continue;
            }
            var csharpTarget = CSharpTarget(target.Value, targets);
            if (!usage.AllowMultiple && attributes.Any(a => a.Type == bound.Type && a.Target == csharpTarget))
            {
                _diagnostics.ReportDuplicateAttribute(attribute.Name.Span, bound.Type.Name);
                continue;
            }
            attributes.Add(bound with { Target = csharpTarget });
        }
        return attributes.ToImmutable();
    }

    /// <summary>The targets Piper accepts in <c>[target: …]</c>, as C# spells them.</summary>
    private static readonly (string Name, AttributeTargets Target)[] ExplicitTargetNames =
    [
        ("type", AttributeTargets.Class | AttributeTargets.Interface),
        ("method", AttributeTargets.Method),
        ("return", AttributeTargets.ReturnValue),
        ("property", AttributeTargets.Property),
        ("field", AttributeTargets.Field),
        ("event", AttributeTargets.Event),
        ("param", AttributeTargets.Parameter),
    ];

    /// <summary>
    /// The place <c>[name: …]</c> means on a declaration whose attributes can go on <paramref name="targets"/>, or null if
    /// it can't go there: <c>return</c> needs a function; the rest must be among the declaration's own places.
    /// </summary>
    private static AttributeTargets? ExplicitTarget(string name, AttributeTargets targets)
    {
        if (ExplicitTargetNames.FirstOrDefault(t => t.Name == name) is not (not null, var target))
            return null;
        var place = target == AttributeTargets.ReturnValue
            ? (targets.HasFlag(AttributeTargets.Method) ? target : 0)
            : target & targets;
        return place == 0 ? null : place;
    }

    /// <summary>
    /// The C# target an attribute needs where it lands. A record field is a constructor parameter, so its property's
    /// attributes say <c>property:</c>; on a C# property, an attribute for its backing field says <c>field:</c>.
    /// </summary>
    private static string? CSharpTarget(AttributeTargets target, AttributeTargets targets) => target switch
    {
        AttributeTargets.ReturnValue => "return",
        AttributeTargets.Property when targets.HasFlag(AttributeTargets.Parameter) => "property",
        AttributeTargets.Field when targets.HasFlag(AttributeTargets.Property) || targets.HasFlag(AttributeTargets.Event) => "field",
        _ => null,
    };

    private BoundAttribute? BindAttribute(AttributeSyntax syntax)
    {
        if (syntax.Name.IsMissing)
            return null;
        if (ResolveAttributeType(syntax.Name) is not { } type)
        {
            _diagnostics.ReportUnknownAttribute(syntax.Name.Span, syntax.Name.Text);
            BindArgumentsForDiagnostics(syntax.Arguments);
            return null;
        }
        var clr = ClrTypes.ToClr(type)!;

        // `[A(1, Name = 2)]`: constructor arguments, then property and field assignments.
        static bool IsNamed(ExpressionSyntax argument) =>
            argument is AssignmentExpressionSyntax { Target: NameExpressionSyntax, Operator.Kind: TokenKind.Equals };
        int firstNamed = syntax.Arguments.IndexOf(syntax.Arguments.FirstOrDefault(IsNamed)!);
        if (firstNamed < 0)
            firstNamed = syntax.Arguments.Length;
        var positional = syntax.Arguments[..firstNamed];
        foreach (var misplaced in syntax.Arguments[firstNamed..].Where(a => !IsNamed(a)))
            _diagnostics.ReportAttributeArgument(misplaced.Span, "Constructor arguments must come before 'Name = value' assignments.");

        var constructors = clr.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        if (ResolveClrOverload(constructors, type, type.Name, positional, [], syntax.Span, new Dictionary<Type, TypeSymbol>()) is not { } resolved)
            return null;
        if (!resolved.Names.IsEmpty)
            _diagnostics.ReportNamedArgument(syntax.Span, "An attribute's constructor arguments can't be named; set its properties with 'Name = value'.");
        foreach (var argument in resolved.Arguments.Where(a => !IsAttributeConstant(a)))
            _diagnostics.ReportAttributeArgument(argument.SourceSpan ?? syntax.Span, "Attribute arguments must be constants: literals, .NET enum members or constant fields.");

        var named = ImmutableArray.CreateBuilder<(string, BoundExpression)>();
        foreach (var assignment in syntax.Arguments[firstNamed..].OfType<AssignmentExpressionSyntax>().Where(IsNamed))
        {
            var name = ((NameExpressionSyntax)assignment.Target).Identifier;
            Type? memberType = clr.GetMember(name.Text, BindingFlags.Public | BindingFlags.Instance).FirstOrDefault() switch
            {
                PropertyInfo { SetMethod.IsPublic: true } property => property.PropertyType,
                FieldInfo { IsInitOnly: false, IsLiteral: false } field => field.FieldType,
                _ => null,
            };
            if (memberType is null || ClrTypes.FromClr(memberType, new Dictionary<Type, TypeSymbol>(), _option) is not { } valueType)
            {
                _diagnostics.ReportUnknownMember(name.Span, type, name.Text);
                BindExpression(assignment.Value);
                continue;
            }
            var value = Convert(RequireValue(BindExpression(assignment.Value, valueType), assignment.Value.Span), valueType, assignment.Value.Span);
            if (!IsAttributeConstant(value))
                _diagnostics.ReportAttributeArgument(assignment.Value.Span, "Attribute arguments must be constants: literals, .NET enum members or constant fields.");
            named.Add((name.Text, value));
        }
        return new BoundAttribute(type, resolved.Arguments, named.ToImmutable());
    }

    /// <summary>
    /// The attribute type <paramref name="name"/> means: <c>Obsolete</c> is <c>ObsoleteAttribute</c> (tried first) or
    /// <c>Obsolete</c>, as in C#. It must be a non-abstract .NET type deriving from <see cref="Attribute"/>.
    /// </summary>
    private TypeSymbol? ResolveAttributeType(QualifiedNameSyntax name)
    {
        var last = name.Parts[^1];
        foreach (var candidate in new[] { last.Text + "Attribute", last.Text })
        {
            Symbol? symbol;
            if (name.Parts.Length == 1)
            {
                symbol = _scope.Lookup(candidate);
            }
            else
            {
                var container = _scope.Lookup(name.Parts[0].Text) as NamespaceSymbol;
                foreach (var part in name.Parts[1..^1])
                    container = container is null ? null : MemberOf(container, part.Text) as NamespaceSymbol;
                symbol = container is null ? null : MemberOf(container, candidate);
            }
            var type = symbol switch
            {
                ClrTypeGroupSymbol group => NonGenericMember(group),
                TypeSymbol t => t,
                _ => null,
            };
            if (type is not null && ClrTypes.ToClr(type) is { IsAbstract: false, ContainsGenericParameters: false } clr && typeof(Attribute).IsAssignableFrom(clr))
            {
                Record(last, type);
                return type;
            }
        }
        return null;
    }

    /// <summary>What C# accepts as an attribute argument: a literal, a `typeof`, an enum member or const field, or an operator on those.</summary>
    private static bool IsAttributeConstant(BoundExpression expression) => expression switch
    {
        BoundLiteralExpression { Value: not TimeSpan } or BoundTypeOfExpression => true,
        BoundClrMemberExpression { Receiver: null, Member: FieldInfo { IsLiteral: true } } => true,
        BoundConversionExpression conversion => IsAttributeConstant(conversion.Expression),
        BoundUnaryExpression unary => IsAttributeConstant(unary.Operand),
        BoundBinaryExpression binary => IsAttributeConstant(binary.Left) && IsAttributeConstant(binary.Right),
        _ => false,
    };

    private void BindConstantAttributes(IEnumerable<ConstantSymbol> constants)
    {
        foreach (var constant in constants)
        {
            InFile(FileOf(constant));
            constant.Attributes = BindAttributeList(constant.Declaration.Attributes, AttributeTargets.Field, "a constant");
        }
    }

    private readonly HashSet<(Piper.Text.SourceText, int)> _obsoleteReported = [];

    /// <summary>Warns about a use of a declaration marked <c>[Obsolete]</c> (an error with <c>[Obsolete("…", true)]</c>), as C# does.</summary>
    private void CheckObsolete(Token name, Symbol symbol)
    {
        // A .NET type: Piper's own types (and Option and Result) carry their attributes as symbols do.
        if (symbol is TypeSymbol type && type.OriginalDefinition is not GenericTypeDefinition && ClrTypes.ToClr(type) is { } clr)
        {
            CheckClrObsolete(name.Span, clr);
            return;
        }
        if (symbol.Attributes.FirstOrDefault(a => ClrTypes.ToClr(a.Type) == typeof(ObsoleteAttribute)) is not { } obsolete ||
            !_obsoleteReported.Add((_file.Source, name.Span.Start)))
        {
            return;
        }
        var message = obsolete.Arguments.FirstOrDefault() is BoundLiteralExpression { Value: string text } ? text : null;
        bool isError = obsolete.Arguments.Length > 1 && obsolete.Arguments[1] is BoundLiteralExpression { Value: true };
        _diagnostics.ReportObsolete(name.Span, symbol.Name, message, isError);
    }

    /// <summary>
    /// The same for a .NET type, method, constructor, property, field or event, or a property's getter or setter (named
    /// as the property: C# 8 lets one be obsolete on its own). Otherwise C# would report it in the generated code: a
    /// warning nobody sees, or for an error an internal compiler error.
    /// </summary>
    private void CheckClrObsolete(Piper.Text.TextSpan span, MemberInfo? member)
    {
        if (member?.GetCustomAttribute<ObsoleteAttribute>(inherit: false) is not { } obsolete ||
            RequiredMembers.IsObsoleteOnlyForOlderCompilers(member) || !_obsoleteReported.Add((_file.Source, span.Start)))
            return;
        var name = member switch
        {
            Type type => type.Name.Split('`')[0],
            ConstructorInfo constructor => constructor.DeclaringType!.Name.Split('`')[0],
            MethodInfo { IsSpecialName: true } accessor when accessor.Name.IndexOf('_') is > 0 and var underscore &&
                                                             accessor.Name[..underscore] is "get" or "set" =>
                $"{member.DeclaringType?.Name.Split('`')[0]}.{accessor.Name[(underscore + 1)..]}",
            _ => $"{member.DeclaringType?.Name.Split('`')[0]}.{member.Name}",
        };
        _diagnostics.ReportObsolete(span, name, obsolete.Message, obsolete.IsError);
    }
}
