using System.Collections.Immutable;
using System.Reflection;
using Piper.Diagnostics;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// Calling .NET: static and instance methods, extension methods (such as LINQ), constructors, properties
/// and fields, found by reflection. Overloads are resolved with a simplified version of C#'s rules: identity
/// beats numeric widening, which beats a reference conversion, which beats <c>object</c>; then a normal form
/// beats a params expansion, fewer default arguments beat more, and a non-generic method beats a generic one.
/// Generic methods infer their type arguments from the arguments, including from lambda bodies, and lambdas
/// are bound against each candidate's delegate type, as in C#. Where .NET may produce null, Piper sees an
/// Option; where .NET accepts null, an Option may be passed (None becomes null).
/// Out and ref parameters take <c>out</c>/<c>ref</c> arguments, and events take handlers with <c>+=</c> and <c>-=</c>.
/// </summary>
public sealed partial class Binder
{
    /// <param name="IsOut">An <c>out</c> parameter: <see cref="Type"/> is what it produces.</param>
    /// <param name="NullWhenFalse">An out parameter marked <c>[MaybeNullWhen(false)]</c>: null only when the method returns false.</param>
    /// <param name="MayBeNull">For a delegate, a bit for each parameter it may be given null for (see <see cref="MayBeNull"/>): an Option to Piper.</param>
    private sealed record ClrParameter(TypeSymbol Type, ClrBoundary Boundary, bool IsOut = false, bool NullWhenFalse = false, bool IsRef = false, int MayBeNull = 0);

    /// <summary>A .NET method or constructor as Piper sees it. <see cref="ParamsElement"/> is set for a <c>params</c> array.</summary>
    private sealed record ClrCandidate(
        MethodBase Member,
        TypeSymbol Container,
        ImmutableArray<ClrParameter> Parameters,
        int RequiredCount,
        ClrParameter? ParamsElement,
        TypeSymbol ReturnType,
        ClrBoundary ReturnBoundary,
        ImmutableArray<TypeSymbol> TypeArguments);

    /// <summary>
    /// An argument: bound, or (for lambdas) bound later against each candidate's parameter type. An <c>out</c>
    /// argument (<see cref="Out"/>) is bound once a candidate is chosen; <see cref="OutVariable"/> is the existing
    /// variable it names, if any.
    /// </summary>
    private sealed record ClrArgument(BoundExpression? Bound, LambdaExpressionSyntax? Lambda, TextSpan Span)
    {
        public OutArgumentSyntax? Out { get; init; }

        /// <summary>`ref x`: <see cref="Bound"/> is the variable or array element passed.</summary>
        public RefArgumentSyntax? Ref { get; init; }

        public VariableSymbol? OutVariable { get; init; }

        /// <summary>The final `out` left off a `Try…` call, whose value the call gives as an Option (see <see cref="OmittedOut"/>).</summary>
        public bool IsOmittedOut { get; init; }

        /// <summary>`count: 2`: the parameter a named argument is for.</summary>
        public string? Name { get; init; }

        /// <summary>
        /// `None` (or `null`) written alone, which has no type of its own: it fits any parameter that takes null, and is
        /// bound once the overload is chosen, as a lambda is.
        /// </summary>
        public ExpressionSyntax? None { get; init; }

        public TypeSymbol? Type => Bound?.Type ?? OutVariable?.Type;
    }

    /// <summary>`None` or `null` with nothing to say what it's an Option of.</summary>
    private bool IsUntypedNone(ExpressionSyntax syntax) => syntax switch
    {
        LiteralExpressionSyntax { Literal.Kind: TokenKind.NullKeyword } => true,
        NameExpressionSyntax { Identifier.Text: "None", TypeArguments.IsEmpty: true } =>
            _scope.Lookup("None") is VariantSymbol { Enum.BuiltinKind: BuiltinEnumKind.Option },
        _ => false,
    };

    /// <summary>Whether a parameter takes null: a .NET `T?`, or an Option in a Piper-runtime method.</summary>
    private static bool TakesNone(ClrParameter parameter) =>
        parameter.Boundary != ClrBoundary.None || parameter.Type.IsOption;

    /// <param name="Names">Named arguments' names, by position (empty when all are positional), for C# to match the same way.</param>
    private sealed record ResolvedClrCall(ClrCandidate Candidate, ImmutableArray<BoundExpression> Arguments, ImmutableArray<string?> Names);

    private static bool IsClrBacked(TypeSymbol type) => type is ClrTypeSymbol || ClrTypes.BuiltinTypes.ContainsKey(type);

    private void CheckAccessible(MethodSymbol method, Token name, BoundExpression? receiver = null)
    {
        // A class's private method is private to the class (a protected one is for it and classes deriving from it); an
        // extend block's private method is private to its file.
        if (method.ContainingType is ClassSymbol owner)
        {
            if (method.IsPrivate || method.IsProtected)
                CheckMemberAccessible(method.Name, owner, method.IsProtected, method.IsStatic ? null : receiver, name.Span);
        }
        else if (method.IsPrivate && method.DeclaringFile != _file.Source)
            _diagnostics.ReportPrivateDeclaration(name.Span, method.Name, method.DeclaringFile!.FileName);
    }

    /// <summary>The reflection type whose members to search, and how its generic parameters map to Piper types.</summary>
    private static (Type Type, IReadOnlyDictionary<Type, TypeSymbol> Map) ClrContext(TypeSymbol type) => type switch
    {
        ClrTypeSymbol clr => (clr.Type, clr.GenericMap),
        // A class's .NET members are its .NET base class's: an Exception subclass's Message.
        _ when type.OriginalDefinition is ClassSymbol && TypeSubstitution.ClrBaseOf(type) is var clrBase => (clrBase.Type, clrBase.GenericMap),
        _ => (ClrTypes.BuiltinTypes[type], new Dictionary<Type, TypeSymbol>()),
    };

    private BoundExpression BindClrStaticMember(
        TypeSymbol type,
        Token member,
        ImmutableArray<ExpressionSyntax>? arguments,
        TextSpan span,
        ImmutableArray<TypeSymbol>? explicitTypeArguments)
    {
        var (clrType, map) = ClrContext(type);
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        if (arguments is null)
        {
            if (explicitTypeArguments is not null)
            {
                _diagnostics.ReportNotAValue(member.Span, member.Text, "method");
                return new BoundErrorExpression();
            }
            return BindClrMemberRead(null, type, member, StaticMembers(clrType, member.Text), map);
        }

        var methods = WithoutHidden(clrType.GetMethods(flags | BindingFlags.FlattenHierarchy).Where(m => m.Name == member.Text)).ToList();
        if (methods.Count == 0)
        {
            BindArgumentsForDiagnostics(arguments);
            _diagnostics.ReportUnknownMethod(member.Span, type, member.Text);
            return new BoundErrorExpression();
        }
        return BindClrInvocation(null, type, methods, $"{type}.{member.Text}", arguments.Value, [], span, map, explicitTypeArguments, member.Span);
    }

    private BoundExpression BindClrInstanceCall(
        BoundExpression receiver,
        Token member,
        ImmutableArray<ExpressionSyntax> arguments,
        TextSpan span,
        ImmutableArray<TypeSymbol>? explicitTypeArguments)
    {
        var (clrType, map) = ClrContext(receiver.Type);
        var methods = InstanceMethods(clrType, SeesProtected(receiver)).Where(m => m.Name == member.Text).ToList();
        // Extension methods from the namespaces this file imports: `numbers.Where(n => n > 2)`.
        var extensions = ImportedExtensionMethods(member.Text);
        BoundExpression Instance(bool canOmitOut = true) => BindClrInvocation(
            receiver, receiver.Type, methods, member.Text, arguments, [], span, map, explicitTypeArguments, member.Span, canOmitOut);
        BoundExpression Extension(bool canOmitOut = true) => BindClrInvocation(
            null, receiver.Type, extensions, member.Text, arguments, [receiver], span, new Dictionary<Type, TypeSymbol>(), explicitTypeArguments, canOmitOut: canOmitOut);

        if (methods.Count > 0 && extensions.Count > 0)
        {
            // As in C#, an extension method is only considered when no instance method applies: Proto.Actor's
            // `root.RequestAsync<T>(pid, message, timeout)` is an extension beside instance overloads of the same name.
            // One that applies as written comes before an instance `Try…` method with its `out` left off.
            BoundExpression instance = null!, extension = null!;
            var instanceDiagnostics = TrialDiagnostics(() => instance = Instance(canOmitOut: false));
            if (instanceDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) &&
                TrialDiagnostics(() => extension = Extension(canOmitOut: false)) is var extensionDiagnostics &&
                !extensionDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                _diagnostics.AddRange(extensionDiagnostics);
                return extension;
            }
            if (instanceDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) && methods.Concat(extensions).Any(TakesFinalOut))
            {
                instanceDiagnostics = TrialDiagnostics(() => instance = Instance());
                if (instanceDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error) && extensions.Any(TakesFinalOut))
                    return Extension();
            }
            _diagnostics.AddRange(instanceDiagnostics);
            return instance;
        }
        if (methods.Count > 0)
            return Instance();
        if (extensions.Count > 0)
            return Extension();

        BindArgumentsForDiagnostics(arguments);
        _diagnostics.ReportUnknownMethod(member.Span, receiver.Type, member.Text);
        return new BoundErrorExpression();
    }

    private List<MethodInfo> ImportedExtensionMethods(string name) =>
        [.. _file.Usings.Append(_file.Namespace)
            .Where(n => !n.IsGlobal)
            .Select(n => n.FullName)
            .Distinct()
            .SelectMany(n => _globalNamespace.Clr.ExtensionMethods(n, name))];

    /// <summary>
    /// Public instance methods, including those an interface type inherits from its base interfaces, and protected ones
    /// when <paramref name="protectedToo"/>.
    /// </summary>
    private static IEnumerable<MethodInfo> InstanceMethods(Type type, bool protectedToo = false)
    {
        var methods = protectedToo
            ? type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(m => m.IsPublic || IsProtected(m))
            : type.GetMethods(BindingFlags.Public | BindingFlags.Instance).AsEnumerable();
        if (type.IsInterface)
            methods = methods.Concat(type.GetInterfaces().SelectMany(i => i.GetMethods())).Concat(typeof(object).GetMethods());
        return WithoutHidden(methods);
    }

    /// <summary>
    /// Drops methods hidden by a same-signature method of a more derived type (C#'s <c>new</c>), which reflection
    /// still returns: <c>Exception.GetType()</c> hides <c>object.GetType()</c>.
    /// </summary>
    /// <summary>
    /// A .NET type's public static properties, fields and events named <paramref name="name"/>, its base classes' included
    /// as in C# (<c>ComboBox.SelectedIndexProperty</c> is declared by <c>SelectingItemsControl</c>), nearest first, so
    /// one a derived class redeclares hides the base's.
    /// </summary>
    private static MemberInfo[] StaticMembers(Type type, string name) =>
        [.. type.GetMember(name, BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .OrderBy(m => Distance(type, m.DeclaringType))];

    /// <summary>How many base classes up from <paramref name="type"/> <paramref name="declaring"/> is.</summary>
    private static int Distance(Type type, Type? declaring)
    {
        int distance = 0;
        for (var t = type; t is not null && t != declaring; t = t.BaseType)
            distance++;
        return distance;
    }

    private static IEnumerable<MethodInfo> WithoutHidden(IEnumerable<MethodInfo> methods) => methods
        .GroupBy(m => (m.Name, m.IsGenericMethodDefinition ? m.GetGenericArguments().Length : 0,
            string.Join(",", m.GetParameters().Select(p => p.ParameterType))))
        .SelectMany(group => group.Where(m => !group.Any(other =>
            other.DeclaringType != m.DeclaringType && m.DeclaringType!.IsAssignableFrom(other.DeclaringType))));

    private BoundExpression BindClrInstanceMember(BoundExpression receiver, Token member)
    {
        var (clrType, map) = ClrContext(receiver.Type);
        var members = SeesProtected(receiver)
            ? clrType.GetMember(member.Text, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).Where(IsPublicOrProtected).ToArray()
            : clrType.GetMember(member.Text, BindingFlags.Public | BindingFlags.Instance);
        // An interface's properties include those of the interfaces it inherits (`IContext.Message`), which reflection leaves out.
        if (clrType.IsInterface && members.Length == 0)
            members = [.. clrType.GetInterfaces().SelectMany(i => i.GetMember(member.Text, BindingFlags.Public | BindingFlags.Instance))];
        return BindClrMemberRead(receiver, receiver.Type, member, members, map);
    }

    /// <summary>Reads a property or field (<c>s.Length</c>, <c>Math.PI</c>); null-returning ones become optional.</summary>
    private BoundExpression BindClrMemberRead(
        BoundExpression? receiver,
        TypeSymbol container,
        Token name,
        MemberInfo[] members,
        IReadOnlyDictionary<Type, TypeSymbol> map)
    {
        var nullability = new NullabilityInfoContext();
        foreach (var member in members)
        {
            (Type Type, NullabilityInfo Info)? read = member switch
            {
                PropertyInfo { CanRead: true } property when property.GetIndexParameters().Length == 0 &&
                                                             (property.GetMethod!.IsPublic || (receiver is not null && SeesProtected(receiver) && IsProtected(property.GetMethod))) =>
                    (property.PropertyType, nullability.Create(property)),
                FieldInfo field => (field.FieldType, nullability.Create(field)),
                _ => null,
            };
            if (read is not { } value ||
                MapValue(value.Type, GenericAware(value.Info.ReadState, value.Type, member.CustomAttributes, member, "MaybeNull"), map,
                    ClrTypes.TupleNames(member.CustomAttributes)) is not { } mapped)
            {
                continue;
            }

            CheckClrObsolete(name.Span, member);
            if (member is PropertyInfo accessed)
            {
                if (_clrPropertyUse.Reads)
                    CheckClrObsolete(name.Span, accessed.GetMethod);
                if (_clrPropertyUse.Writes)
                    CheckClrObsolete(name.Span, accessed.SetMethod);
            }
            var access = new BoundClrMemberExpression(receiver, container, member, BoundaryInnerType(mapped));
            return FromClrBoundary(access, mapped);
        }

        if (members.OfType<MethodInfo>().Any())
            _diagnostics.ReportNotAValue(name.Span, name.Text, "method");
        else if (members.OfType<EventInfo>().Any())
            _diagnostics.ReportEventMisused(name.Span, name.Text);
        else
            _diagnostics.ReportUnknownMember(name.Span, container, name.Text);
        return new BoundErrorExpression();
    }

    /// <summary>
    /// <c>StringBuilder()</c>, <c>Random(42)</c>; a generic type such as <c>List</c> takes its type
    /// arguments from the expected type: <c>let names: List&lt;String&gt; = List();</c>.
    /// </summary>
    private BoundExpression BindClrConstruction(ClrTypeSymbol type, ImmutableArray<ExpressionSyntax> arguments, TextSpan span, TypeSymbol? expected)
    {
        TypeSymbol constructed = type;
        if (type.IsGenericDefinition)
        {
            if (expected is ClrTypeSymbol wanted && wanted.Definition == type)
            {
                constructed = wanted;
            }
            else
            {
                BindArgumentsForDiagnostics(arguments);
                _diagnostics.ReportCannotInferTypeArgument(span, type.Type.GetGenericArguments()[0].Name, type.Name);
                return new BoundErrorExpression();
            }
        }

        var constructors = type.Type.GetConstructors();
        if (constructors.Length == 0 || type.Type.IsAbstract)
        {
            BindArgumentsForDiagnostics(arguments);
            _diagnostics.ReportCannotConstruct(span, constructed);
            return new BoundErrorExpression();
        }
        return BindClrInvocation(null, constructed, constructors, constructed.Name, arguments, [], span, ((ClrTypeSymbol)constructed).GenericMap);
    }

    /// <param name="leadingArguments">The receiver of an extension method, passed as its first argument.</param>
    private BoundExpression BindClrInvocation(
        BoundExpression? receiver,
        TypeSymbol container,
        IEnumerable<MethodBase> members,
        string displayName,
        ImmutableArray<ExpressionSyntax> argumentSyntax,
        ImmutableArray<BoundExpression> leadingArguments,
        TextSpan span,
        IReadOnlyDictionary<Type, TypeSymbol> map,
        ImmutableArray<TypeSymbol>? explicitTypeArguments = null,
        TextSpan? nameSpan = null,
        bool canOmitOut = true)
    {
        if (ResolveClrOverload(members, container, displayName, argumentSyntax, leadingArguments, span, map, explicitTypeArguments, canOmitOut) is not { } resolved)
            return new BoundErrorExpression();

        var chosen = resolved.Candidate;
        CheckClrObsolete(nameSpan ?? span, chosen.Member);
        CheckFieldNames(chosen, argumentSyntax, leadingArguments.Length);
        // `log.LogInformation($"Reserved {quantity}")`: a template with named fields (Binder.Logging.cs).
        var (arguments, logLevel) = LoggingTemplate(chosen.Member, resolved.Arguments, resolved.Names);
        var call = new BoundClrInvocationExpression(
            receiver, chosen.Container, chosen.Member, arguments,
            BoundaryInnerType((chosen.ReturnType, chosen.ReturnBoundary)), chosen.TypeArguments)
        {
            ArgumentNames = resolved.Names,
            LogLevel = logLevel,
        };
        if (arguments is [.., BoundOutArgument { IsResult: true } omitted])
            return OmittedOut(call, omitted, displayName, span);
        // `await db.Users.FirstOrDefaultAsync(…)`: a task of a possibly-null result is a task of an Option.
        if (chosen.ReturnBoundary == ClrBoundary.None && NullableTaskResult(chosen) is { } optionTask)
            return new BoundNullableBoundaryExpression(call, NullableBoundaryKind.FromNullableTask, optionTask);
        // `[return: NotNullIfNotNull("text")]` (WebUtility.HtmlDecode, Path.GetFileName): given a value, not an Option,
        // it returns one too.
        if (chosen.ReturnBoundary == ClrBoundary.NullableReference && NotNullForArguments(chosen, resolved.Arguments, resolved.Names))
            return call;
        return FromClrBoundary(call, (chosen.ReturnType, chosen.ReturnBoundary));
    }

    /// <summary>
    /// Whether a .NET method can be called without its final <c>out</c> argument, giving an Option instead:
    /// <c>int.TryParse(text)</c>. One named <c>Try…</c> that returns whether it wrote its only <c>out</c> parameter, its last.
    /// </summary>
    private static bool TakesFinalOut(MethodBase member) =>
        member is MethodInfo method && method.Name.StartsWith("Try", StringComparison.Ordinal) && method.ReturnType == typeof(bool) &&
        method.GetParameters() is [.., { IsOut: true } last] parameters && parameters.Count(p => p.IsOut) == 1 &&
        !last.ParameterType.GetElementType()!.IsByRefLike;

    /// <summary>
    /// <c>int.TryParse(text)</c>, whose <c>out</c> was left off: Some of what it wrote if it returned true, otherwise None
    /// (also for a null that .NET wrote as its value).
    /// </summary>
    private BoundExpression OmittedOut(BoundClrInvocationExpression call, BoundOutArgument omitted, string displayName, TextSpan span)
    {
        // C# has no `out` variables in a tree, nor could a provider translate the call.
        if (_inExpressionTree && _trials == 0)
            _diagnostics.ReportNotInExpressionTree(span, $"'{displayName}' without its 'out' argument");
        // The checks that report a call (a data race, say) report it here.
        call.SourceSpan = span;
        // An `out int?` is an Option already.
        return omitted.Boundary == ClrBoundary.NullableValue
            ? new BoundNullableBoundaryExpression(call, NullableBoundaryKind.FromTryValue, omitted.Type)
            : new BoundNullableBoundaryExpression(call, NullableBoundaryKind.FromTry, _option.Construct([omitted.Type]));
    }

    /// <summary>
    /// A constant string given to a parameter marked <c>[PiperFieldName]</c> (Piper.Runtime) must name a field of the
    /// record it's about, a type argument of the method's type: <c>errors.For("title")</c> on a
    /// <c>FormErrors&lt;NewLot&gt;</c>. Strings made at run time aren't checked.
    /// </summary>
    private void CheckFieldNames(ClrCandidate chosen, ImmutableArray<ExpressionSyntax> argumentSyntax, int leading)
    {
        var parameters = chosen.Member.GetParameters();
        for (int i = 0; i < argumentSyntax.Length; i++)
        {
            var (name, written) = argumentSyntax[i] is NamedArgumentSyntax named ? (named.Name.Text, named.Value) : (null, argumentSyntax[i]);
            var index = name is null ? leading + i : Array.FindIndex(parameters, p => p.Name == name);
            if (written is not LiteralExpressionSyntax { Value: string field } || index < 0 || index >= parameters.Length ||
                parameters[index].CustomAttributes.FirstOrDefault(a => a.AttributeType.FullName == "Piper.Runtime.PiperFieldNameAttribute") is not { } attribute)
                continue;
            var argument = attribute.ConstructorArguments is [{ Value: int n }] ? n : 0;
            if (chosen.Container.TypeArguments.ElementAtOrDefault(argument)?.OriginalDefinition is not RecordSymbol record)
                continue;
            var fields = record.Fields.Select(f => f.Name).ToList();
            if (!fields.Contains(field))
                _diagnostics.ReportNotAField(written.Span, field, record.Name, fields);
        }
    }

    /// <summary>
    /// Whether the method's result is <c>[NotNullIfNotNull]</c> a parameter given a value that can't be null: one
    /// that isn't an Option (Piper's other values never are) nor converted from one.
    /// </summary>
    private static bool NotNullForArguments(ClrCandidate chosen, ImmutableArray<BoundExpression> arguments, ImmutableArray<string?> names)
    {
        if (chosen.Member is not MethodInfo method)
            return false;
        var parameters = method.GetParameters();
        foreach (var attribute in method.ReturnParameter.CustomAttributes.Where(a => a.AttributeType.Name == "NotNullIfNotNullAttribute"))
        {
            if (attribute.ConstructorArguments is not [{ Value: string parameter }] ||
                Array.FindIndex(parameters, p => p.Name == parameter) is var index && index < 0)
                continue;
            // An argument is its parameter's by name if it has one, otherwise by position (an extension's receiver first).
            var position = names.IsDefaultOrEmpty ? index : names.IndexOf(parameter) is >= 0 and var named ? named : index;
            if (position < arguments.Length && (names.IsDefaultOrEmpty || names[position] is null || names[position] == parameter) &&
                arguments[position] is not BoundNullableBoundaryExpression and { Type: var type } && !type.IsOption && type != TypeSymbol.Error)
                return true;
        }
        return false;
    }

    /// <summary>
    /// For a method returning <c>Task&lt;T?&gt;</c> or <c>ValueTask&lt;T?&gt;</c> where T is a reference type, the Piper
    /// type its call has instead: a task of <c>T?</c>, an Option. Null for any other method.
    /// </summary>
    private TypeSymbol? NullableTaskResult(ClrCandidate chosen)
    {
        if (chosen.Member is not MethodInfo method || !method.ReturnType.IsGenericType ||
            method.ReturnType.GetGenericTypeDefinition() is var task && task != typeof(Task<>) && task != typeof(ValueTask<>) ||
            chosen.ReturnType is not ClrTypeSymbol { TypeArguments: [var result] } returned || !ClrTypes.IsNullableAtBoundary(result) || result.IsOption)
        {
            return null;
        }

        var declared = method.ReturnType.GetGenericArguments()[0];
        var state = new NullabilityInfoContext().Create(method.ReturnParameter).GenericTypeArguments[0].ReadState;
        // An unconstrained `T` is "nullable" to NullabilityInfoContext whatever it's declared; only `T?` is.
        if (state == NullabilityState.Nullable && declared.IsGenericParameter)
            state = TypeArgumentFlag(method) == 2 ? NullabilityState.Nullable : NullabilityState.NotNull;
        return state == NullabilityState.Nullable ? returned.Definition.Construct([_option.Construct([result])]) : null;
    }

    /// <summary>The nullable flag of a method's return type's first type argument (`Task&lt;T?&gt;`'s T): 2 for nullable.</summary>
    private static byte? TypeArgumentFlag(MethodInfo method)
    {
        var attribute = method.ReturnParameter.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == "NullableAttribute");
        switch (attribute?.ConstructorArguments[0].Value)
        {
            case byte flag:
                return flag;
            case IReadOnlyList<CustomAttributeTypedArgument> flags when flags.Count > 1:
                return (byte)flags[1].Value!;
        }
        for (MemberInfo? scope = method; scope is not null; scope = scope.DeclaringType)
        {
            if (NullableFlag(scope.CustomAttributes, "NullableContextAttribute") is { } context)
                return context;
        }
        return null;
    }

    /// <summary>Picks the best overload for the arguments and binds them against it; reports and returns null if there's none.</summary>
    /// <param name="canOmitOut">Whether a `Try…` method can be called without its final `out` (see <see cref="TakesFinalOut"/>), if nothing takes the arguments as written.</param>
    private ResolvedClrCall? ResolveClrOverload(
        IEnumerable<MethodBase> members,
        TypeSymbol container,
        string displayName,
        ImmutableArray<ExpressionSyntax> argumentSyntax,
        ImmutableArray<BoundExpression> leadingArguments,
        TextSpan span,
        IReadOnlyDictionary<Type, TypeSymbol> map,
        ImmutableArray<TypeSymbol>? explicitTypeArguments = null,
        bool canOmitOut = false)
    {
        if (explicitTypeArguments?.Contains(TypeSymbol.Error) == true)
        {
            BindArgumentsForDiagnostics(argumentSyntax);
            return null;
        }

        // `name: value` arguments come after positional ones, as in C#.
        if (argumentSyntax.SkipWhile(a => a is not NamedArgumentSyntax).FirstOrDefault(a => a is not NamedArgumentSyntax) is { } misplaced)
        {
            _diagnostics.ReportNamedArgument(misplaced.Span, "Positional arguments must come before named ones.");
            BindArgumentsForDiagnostics([.. argumentSyntax.Select(a => a is NamedArgumentSyntax n ? n.Value : a)]);
            return null;
        }
        var arguments = leadingArguments.Select(a => new ClrArgument(a, null, span))
            .Concat(argumentSyntax.Select(written =>
            {
                var (name, a) = written is NamedArgumentSyntax named ? (named.Name.Text, named.Value) : (null, written);
                return (a switch
                {
                    LambdaExpressionSyntax lambda => new ClrArgument(null, lambda, a.Span),
                    _ when IsUntypedNone(a) => new ClrArgument(null, null, a.Span) { None = a },
                    OutArgumentSyntax output => new ClrArgument(null, null, a.Span) { Out = output, OutVariable = OutTarget(output) },
                    RefArgumentSyntax reference => new ClrArgument(BindRefTarget(reference), null, a.Span) { Ref = reference },
                    _ => new ClrArgument(RequireArgument(BindExpression(a), a.Span), null, a.Span),
                }) with { Name = name };
            }))
            .ToList();
        if (arguments.Any(a => a.Type == TypeSymbol.Error || (a.Out is { Declaration: null, IsDiscard: false } && a.OutVariable is null)))
            return null;

        // Why each generic method's type arguments couldn't be inferred, when it's for a mistake in a lambda.
        List<List<Diagnostic>>? lambdasFailed = null;

        List<(ClrCandidate Candidate, int[] Scores, bool Expanded, int[]? Positions)> Applicable(bool lambdaShapesOnly)
        {
            var applicable = new List<(ClrCandidate Candidate, int[] Scores, bool Expanded, int[]? Positions)>();
            foreach (var member in members)
            {
                var memberMap = map;
                if (explicitTypeArguments is { } written)
                {
                    // `Enumerable.Empty<Int>()`: only generic methods with that many type parameters, and nothing to infer.
                    if (member is not MethodInfo { IsGenericMethodDefinition: true } generic || generic.GetGenericArguments().Length != written.Length)
                        continue;
                    memberMap = new Dictionary<Type, TypeSymbol>(map.Concat(generic.GetGenericArguments().Zip(written, KeyValuePair.Create)));
                }
                else if (member is MethodInfo { IsGenericMethodDefinition: true } inferable)
                {
                    if (InferMethodTypeArguments(inferable, arguments, map, lambdasFailed) is not { } inferred || !MeetsConstraints(inferable, inferred))
                        continue;
                    memberMap = inferred;
                }

                if (Describe(member, container, memberMap) is not { } candidate)
                    continue;
                if (!Positions(candidate, arguments, out var positions))
                    continue;
                if (Score(candidate, arguments, expanded: false, positions, lambdaShapesOnly) is { } normal)
                    applicable.Add((candidate, normal, false, positions));
                else if (positions is null && candidate.ParamsElement is not null && Score(candidate, arguments, expanded: true, null, lambdaShapesOnly) is { } expanded)
                    applicable.Add((candidate, expanded, true, null));
            }
            return applicable;
        }

        var applicable = Applicable(lambdaShapesOnly: false);
        if (applicable.Count == 0 && canOmitOut && arguments.All(a => a.Out is null) && members.Where(TakesFinalOut).ToList() is { Count: > 0 } tries)
        {
            var asWritten = members;
            members = tries;
            var end = new TextSpan(span.End, 0);
            arguments.Add(new ClrArgument(null, null, end)
            {
                Out = new OutArgumentSyntax(end, new Token(TokenKind.Identifier, end, "out"), null, new Token(TokenKind.Identifier, end, "_")),
                IsOmittedOut = true,
            });
            applicable = Applicable(lambdaShapesOnly: false);
            if (applicable.Count == 0)
            {
                members = asWritten;
                arguments.RemoveAt(arguments.Count - 1);
            }
        }
        if (applicable.Count == 0)
        {
            lambdasFailed = [];
            if (!ReportLambdaErrors(Applicable(lambdaShapesOnly: true), arguments) && !ReportInferenceErrors(lambdasFailed))
            {
                if (TakesMissingRow(members, arguments, map) is { } function)
                {
                    _diagnostics.ReportMayBeMissing(function.Span, function.Type!);
                    return null;
                }
                var described = arguments.Select(a => a.Type ?? (a.None is not null ? _option : ClrTypeSymbol.For(typeof(Delegate))));
                // A markup literal's hole or attribute (a call to PiperHtml, which markup is written as) holding what
                // can't go in markup: said in markup's terms, at the hole.
                bool attribute = displayName == "PiperHtml.Attribute";
                var held = displayName == "PiperHtml.Hole" ? arguments.FirstOrDefault() : attribute ? arguments.ElementAtOrDefault(1) : null;
                if (held?.Type is { } heldType)
                    _diagnostics.ReportNotMarkup(held.Span, heldType, attribute);
                else if (held?.Lambda is not null)
                    _diagnostics.ReportNotMarkup(held.Span, ClrTypeSymbol.For(typeof(Delegate)), attribute);
                else
                    _diagnostics.ReportNoApplicableOverload(span, displayName, described);
            }
            return null;
        }

        // Keep the candidates no other candidate beats on every argument.
        var best = applicable
            .Where(a => !applicable.Any(b => !ReferenceEquals(a.Candidate, b.Candidate) && Beats(b, a)))
            .ToList();
        if (best.Count != 1)
        {
            _diagnostics.ReportAmbiguousOverload(span, displayName, best.Select(b => b.Candidate.Member.ToString() ?? displayName));
            return null;
        }

        var (chosen, _, isExpanded, chosenPositions) = best[0];
        var converted = arguments.Select((argument, i) =>
        {
            var parameter = ParameterFor(chosen, chosenPositions?[i] ?? i, isExpanded);
            if (argument.IsOmittedOut)
                return new BoundOutArgument(null, declares: false, parameter.Type, parameter.Boundary, parameter.Type) { IsResult = true };
            if (argument.Out is { } output)
                return BindOutArgument(output, argument.OutVariable, parameter);
            if (argument.Ref is not null)
                return new BoundRefArgument(argument.Bound!);
            // `None`, typed now that the parameter's known: an Option of what .NET takes as `T?`.
            if (argument.None is { } none)
            {
                var optional = parameter.Type.IsOption ? parameter.Type : _option.Construct([parameter.Type]);
                return ConvertClrArgument(BindExpression(none, optional), parameter);
            }
            if (argument.Lambda is { } lambda)
                return BindLambda(lambda, parameter.Type, parameter.MayBeNull);
            return IsNullableSequence(ClrParameterType(chosen, chosenPositions?[i] ?? i, isExpanded))
                ? ToNullableSequence(argument.Bound!, parameter.Type)
                : ConvertClrArgument(argument.Bound!, parameter);
        }).ToImmutableArray();
        // An omitted `out` after named arguments is named too, as C# may need.
        var names = arguments.Any(a => a.Name is not null)
            ? arguments.Select(a => a.IsOmittedOut ? chosen.Member.GetParameters()[^1].Name : a.Name).ToImmutableArray()
            : [];
        CheckInterpolatedSql(chosen.Member, members, [.. arguments.Select(a => a.Bound ?? new BoundErrorExpression())], chosenPositions);
        CheckMissingRows(chosen, arguments, chosenPositions, span);
        return new ResolvedClrCall(chosen, converted, names);
    }

    /// <summary>
    /// Warns of the two ways a join has a row that isn't there and doesn't say so: <c>LeftJoin</c> to values, which have no null
    /// to read as None, and LINQ's <c>DefaultIfEmpty()</c>, whose rows are typed as if none could be null.
    /// </summary>
    private void CheckMissingRows(ClrCandidate chosen, List<ClrArgument> arguments, int[]? positions, TextSpan span)
    {
        if (chosen.Member is not MethodInfo { IsGenericMethod: true } method)
            return;
        var parameters = method.GetParameters();
        if (method is { Name: "DefaultIfEmpty", DeclaringType.Namespace: "System.Linq" } && parameters.Length == 1 &&
            chosen.TypeArguments is [var row] && ClrTypes.IsNullableAtBoundary(row))
        {
            _diagnostics.ReportNullIfEmpty(span, row);
        }
        for (int i = 0; i < arguments.Count; i++)
        {
            int position = positions?[i] ?? i;
            if (position >= parameters.Length || MayBeNull(parameters[position], method) is not (not 0 and var nulls) ||
                DelegateSignature(LambdaTarget(chosen.Parameters[position].Type)) is not { } signature)
            {
                continue;
            }
            var given = LambdaTarget(parameters[position].ParameterType).GetMethod("Invoke")!.GetParameters();
            for (int p = 0; p < signature.Parameters.Length; p++)
            {
                var type = signature.Parameters[p];
                var name = arguments[i].Lambda?.Parameters[p];
                // An optional that's missing is None. One that isn't from a sequence, such as a state passed along, isn't missing.
                if ((nulls & (1 << p)) != 0 && !ClrTypes.IsNullableAtBoundary(type) && !type.IsOption && type != TypeSymbol.Error && name?.Name.Text != "_" &&
                    parameters.Any(s => s.ParameterType.IsGenericType && !s.ParameterType.IsSubclassOf(typeof(Delegate)) &&
                        s.ParameterType.GetGenericArguments() is [var element] && element == given[p].ParameterType))
                {
                    _diagnostics.ReportMissingValue(name?.Span ?? arguments[i].Span, type);
                }
            }
        }
    }

    /// <summary>
    /// Which of the candidate's parameters each argument goes to: null when all are positional (each to its own index),
    /// otherwise positional ones in order and named ones by name. False if the names don't fit the candidate: one it
    /// doesn't have, a parameter given twice, or a required one left out.
    /// </summary>
    private static bool Positions(ClrCandidate candidate, List<ClrArgument> arguments, out int[]? positions)
    {
        positions = null;
        if (!arguments.Any(a => a.Name is not null))
            return true;
        var names = candidate.Member.GetParameters().Select(p => p.Name).ToList();
        var result = new int[arguments.Count];
        var used = new HashSet<int>();
        for (int i = 0; i < arguments.Count; i++)
        {
            int index = arguments[i].Name is { } name ? names.IndexOf(name) : i;
            if (index < 0 || index >= candidate.Parameters.Length || !used.Add(index))
                return false;
            result[i] = index;
        }
        if (Enumerable.Range(0, candidate.RequiredCount).Any(i => !used.Contains(i)))
            return false;
        positions = result;
        return true;
    }

    /// <summary>The existing variable named by <c>out n</c>, or null (after reporting, unless it's <c>out _</c> or <c>out let n</c>).</summary>
    private VariableSymbol? OutTarget(OutArgumentSyntax syntax)
    {
        if (syntax.Declaration is not null || syntax.IsDiscard || syntax.Name.IsMissing)
            return null;
        if (_scope.Lookup(syntax.Name.Text) is VariableSymbol variable)
            return variable;
        if (!ReportIfPrivateElsewhere(syntax.Name))
            _diagnostics.ReportUndefinedName(syntax.Name.Span, syntax.Name.Text);
        return null;
    }

    /// <summary><c>ref x</c>: x must be something .NET can write to, a <c>var</c> variable or an array element.</summary>
    private BoundExpression BindRefTarget(RefArgumentSyntax syntax)
    {
        var target = BindExpression(syntax.Target);
        if (target is BoundVariableExpression { Variable.IsMutable: true } or BoundIndexExpression { Indexer: null, PiperIndexer: null } || target.Type == TypeSymbol.Error)
            return target;
        _diagnostics.ReportInvalidRefTarget(syntax.Target.Span);
        return new BoundErrorExpression();
    }


    /// <summary>The .NET interface properties classes must implement, checked once their members are bound.</summary>
    private readonly List<(ClassSymbol Class, TypeSymbol Interface, PropertyInfo Property, IReadOnlyDictionary<Type, TypeSymbol> Map, TypeSyntax Syntax, FileContext File)>
        _propertyConformances = [];

    private void CheckPropertyConformances()
    {
        foreach (var (@class, @interface, property, map, syntax, file) in _propertyConformances)
        {
            InFile(file);
            CheckClrPropertyConformance(@class, @interface, property, map, syntax);
        }
        foreach (var (@class, @interface, @event, map, syntax, file) in _eventConformances)
        {
            InFile(file);
            CheckClrEventConformance(@class, @interface, @event, map, syntax);
        }
    }

    /// <summary>The .NET interface events classes must implement, checked once their members are bound.</summary>
    private readonly List<(ClassSymbol Class, TypeSymbol Interface, EventInfo Event, IReadOnlyDictionary<Type, TypeSymbol> Map, TypeSyntax Syntax, FileContext File)>
        _eventConformances = [];

    /// <summary>
    /// A .NET interface's event (<c>INotifyPropertyChanged.PropertyChanged</c>), which a class implements with a public
    /// event of the same name and delegate type: <c>event PropertyChanged: PropertyChangedEventHandler;</c>.
    /// </summary>
    private void CheckClrEventConformance(ClassSymbol @class, TypeSymbol @interface, EventInfo required, IReadOnlyDictionary<Type, TypeSymbol> map, TypeSyntax syntax)
    {
        var type = ClrTypes.FromClr(required.EventHandlerType!, map, _option);
        var implementation = @class.SelfAndBases().SelectMany(c => c.Events).FirstOrDefault(e => e.Name == required.Name);
        if (implementation is null || type is null)
        {
            _diagnostics.ReportMissingTraitMethod(syntax.Span, @class, required.Name, @interface);
            return;
        }
        if (implementation.IsPrivate || implementation.Type != type)
        {
            _diagnostics.CurrentSource = implementation.DeclaringFile ?? _diagnostics.CurrentSource;
            var declared = implementation.Owner.Declaration.Events.First(e => e.Name.Text == required.Name);
            _diagnostics.ReportTraitSignatureMismatch(declared.Name.Span, required.Name, @interface, $"a public 'event {required.Name}: {type}'");
        }
    }

    /// <summary>
    /// A .NET interface's property (<c>IReadOnlyCollection&lt;T&gt;.Count</c>), which a class implements with a public
    /// property of the same name and type, settable from outside if the interface's is.
    /// </summary>
    private void CheckClrPropertyConformance(ClassSymbol @class, TypeSymbol @interface, PropertyInfo required, IReadOnlyDictionary<Type, TypeSymbol> map, TypeSyntax syntax)
    {
        var getter = Describe(required.GetMethod!, @interface, map);
        if (required.GetIndexParameters().Length > 0)
        {
            CheckClrIndexerConformance(@class, @interface, required, getter, syntax);
            return;
        }
        var implementation = @class.SelfAndBases().SelectMany(c => c.Fields).FirstOrDefault(f => f.Name == required.Name);
        if (getter is null || implementation is null)
        {
            _diagnostics.ReportMissingTraitMethod(syntax.Span, @class, required.Name, @interface);
            return;
        }
        var type = getter.ReturnType;
        bool settable = required.SetMethod is not null;
        if (implementation is { IsProperty: true, IsPublic: true } && implementation.Type == type &&
            (!settable || implementation is { IsMutable: true, HasPrivateSetter: false, HasProtectedSetter: false, IsInitOnly: false }))
        {
            // A `T?` in .NET is an Option in Piper, so C# needs an implementation that converts.
            if (getter.ReturnBoundary != ClrBoundary.None)
                @class.PropertyBridges.Add(new ClrPropertyBridge(implementation, @interface, type.TypeArguments[0], getter.ReturnBoundary, settable));
            return;
        }
        _diagnostics.CurrentSource = implementation.DeclaringFile;
        _diagnostics.ReportTraitSignatureMismatch(implementation.Owner!.Declaration.Fields.First(f => f.Name.Text == required.Name).Name.Span,
            required.Name, @interface, $"a public prop {required.Name}: {type}{(settable ? " with a public 'set'" : "")}");
        _diagnostics.CurrentSource = _file.Source;
    }

    /// <summary>
    /// A .NET interface's indexer (<c>IReadOnlyList&lt;T&gt;</c>'s <c>this[int]</c>), which a class implements with a public
    /// indexer taking the same parameter types, of the same type, settable from outside if the interface's is. Where .NET
    /// marks a parameter or the result as possibly null, the Piper indexer's is an Option (<c>prop this[key: string]: string?</c>
    /// for <c>string? this[string key]</c>), and a bridge is recorded for the emitter to convert.
    /// </summary>
    private void CheckClrIndexerConformance(ClassSymbol @class, TypeSymbol @interface, PropertyInfo required, ClrCandidate? getter, TypeSyntax syntax)
    {
        if (getter is null)
        {
            _diagnostics.ReportUnsupportedInterface(syntax.Span, @interface);
            return;
        }
        var parameters = getter.Parameters.Select(ImplementingParameterType).ToList();
        var implementation = @class.SelfAndBases().SelectMany(c => c.Indexers).FirstOrDefault(i => i.Parameters.Select(p => p.Type).SequenceEqual(parameters));
        var expected = $"prop this[{string.Join(", ", parameters)}]: {getter.ReturnType}";
        if (implementation is null)
        {
            _diagnostics.ReportMissingTraitMethod(syntax.Span, @class, expected, @interface);
            return;
        }
        bool settable = required.SetMethod is not null;
        if (implementation.IsPublic && implementation.Type == getter.ReturnType && (!settable || implementation is { Setter: not null, HasPrivateSetter: false }))
        {
            // C# needs an implementation with the interface's nullable types, which converts.
            if (getter.ReturnBoundary != ClrBoundary.None || getter.Parameters.Any(p => p.Boundary != ClrBoundary.None))
            {
                @class.IndexerBridges.Add(new ClrIndexerBridge(implementation, @interface,
                    [.. getter.Parameters.Select(p => (BridgedParameterType(p), p.Boundary))],
                    Unwrapped(getter.ReturnType, getter.ReturnBoundary), getter.ReturnBoundary, settable));
            }
            return;
        }
        _diagnostics.ReportTraitSignatureMismatch(syntax.Span, "this[]", @interface, $"a public {expected}{(settable ? " with a public 'set'" : "")}");
    }

    /// <summary>The C# type of a result crossing <paramref name="boundary"/>, without its <c>?</c>: T for an Option&lt;T&gt; that may be null.</summary>
    private static TypeSymbol Unwrapped(TypeSymbol type, ClrBoundary boundary) =>
        boundary == ClrBoundary.None ? type : type.TypeArguments[0];

    /// <summary>
    /// The type a Piper method or indexer implementing a .NET one takes for <paramref name="parameter"/>: an Option where
    /// .NET may pass null. (A <c>string?</c> parameter is described by its plain type, as a call can pass a string; an
    /// <c>int?</c> is already an Option.)
    /// </summary>
    private TypeSymbol ImplementingParameterType(ClrParameter parameter) =>
        parameter.Boundary == ClrBoundary.NullableReference ? _option.Construct([parameter.Type]) : parameter.Type;

    /// <summary>The C# type of <paramref name="parameter"/> in a bridge, without its <c>?</c>.</summary>
    private static TypeSymbol BridgedParameterType(ClrParameter parameter) =>
        parameter.Boundary == ClrBoundary.NullableValue ? parameter.Type.TypeArguments[0] : parameter.Type;

    /// <summary>
    /// <c>extend Money: IComparable&lt;Money&gt;</c>: each abstract method of the .NET interface needs a public Piper method of
    /// the same name whose signature is the .NET one as Piper sees it, with a parameter or return type that .NET marks as
    /// possibly null being an Option (<c>fn CompareTo(other: Money?) => int</c>). Where that makes the C# signatures
    /// differ, a bridge is recorded for the emitter. Interfaces with events, static or generic methods, or
    /// ref and out parameters, can't be implemented (nor properties, except by a class); false after reporting such an interface.
    /// </summary>
    private bool CheckClrConformance(NamedTypeDefinition definition, TypeSymbol @interface, TypeSyntax syntax)
    {
        var (clrType, map) = ClrContext(@interface);
        // IEnumerable<T> inherits the non-generic IEnumerable, which C# implements by delegating to the generic
        // GetEnumerator; so does Piper, rather than make the type declare both.
        if (clrType == typeof(System.Collections.IEnumerable) &&
            TraitsOf(definition).OfType<ClrTypeSymbol>().Any(t => t.Definition.Type == typeof(IEnumerable<>)))
        {
            // A missing or mismatched GetEnumerator is reported against IEnumerable<T>.
            if (definition.Methods.FirstOrDefault(m => m.Name == "GetEnumerator") is { Parameters.IsEmpty: true, ReturnType: ClrTypeSymbol { TypeArguments.Length: 1 } returned } generic &&
                returned.Definition.Type == typeof(IEnumerator<>))
            {
                definition.InterfaceBridges.Add(new ClrInterfaceBridge(
                    generic, @interface, [], ClrTypeSymbol.For(typeof(System.Collections.IEnumerator)), ClrBoundary.None));
            }
            return true;
        }
        var members = clrType.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m is not MethodInfo { IsAbstract: false })
            .ToList();
        // A class can implement an interface's properties with its own (their accessors are checked with them).
        var properties = definition is ClassSymbol
            ? members.OfType<PropertyInfo>().Where(p => p.GetMethod is { IsStatic: false }).ToList()
            : [];
        var accessors = properties.SelectMany(p => p.GetAccessors()).ToHashSet();
        // And its events with its own (`event PropertyChanged: PropertyChangedEventHandler;`), checked with its members.
        var events = definition is ClassSymbol ? members.OfType<EventInfo>().ToList() : [];
        accessors.UnionWith(events.SelectMany(e => new[] { e.AddMethod, e.RemoveMethod }).OfType<MethodInfo>());
        members = [.. members.Except(properties).Except(events).Where(m => m is not MethodInfo method || !accessors.Contains(method))];
        foreach (var @event in events)
            _eventConformances.Add(((ClassSymbol)definition, @interface, @event, map, syntax, _file));
        if (members.Any(m => m is not MethodInfo { IsStatic: false, IsSpecialName: false, IsGenericMethodDefinition: false }))
        {
            _diagnostics.ReportUnsupportedInterface(syntax.Span, @interface);
            return false;
        }
        // Checked once the class's members are bound (see CheckPropertyConformances).
        foreach (var property in properties)
            _propertyConformances.Add(((ClassSymbol)definition, @interface, property, map, syntax, _file));

        foreach (var required in members.Cast<MethodInfo>())
        {
            if (Describe(required, @interface, map) is not { } candidate || candidate.Parameters.Any(p => p.IsOut || p.IsRef))
            {
                _diagnostics.ReportUnsupportedInterface(syntax.Span, @interface);
                return false;
            }

            var implementation = definition.Methods.FirstOrDefault(m => m.Name == required.Name);
            if (implementation is null)
            {
                _diagnostics.ReportMissingTraitMethod(syntax.Span, definition, required.Name, @interface);
                continue;
            }

            var parameterTypes = candidate.Parameters.Select(ImplementingParameterType).ToList();
            bool matches = !implementation.IsStatic && !implementation.IsPrivate && implementation.TypeParameters.IsEmpty &&
                           implementation.ReturnType == candidate.ReturnType &&
                           implementation.Parameters.Select(p => p.Type).SequenceEqual(parameterTypes);
            if (!matches)
            {
                var expected = $"fn {required.Name}({string.Join(", ", required.GetParameters().Zip(parameterTypes, (p, t) => $"{p.Name}: {t}"))})" +
                               (candidate.ReturnType == TypeSymbol.Unit ? "" : $" => {candidate.ReturnType}");
                _diagnostics.CurrentSource = implementation.DeclaringFile;
                _diagnostics.ReportTraitSignatureMismatch(implementation.Declaration!.Name.Span, required.Name, @interface, $"a public {expected}");
                _diagnostics.CurrentSource = _file.Source;
                continue;
            }

            // IComparable<T> for the type itself gives it comparison operators.
            if (clrType.IsGenericType && clrType.GetGenericTypeDefinition() == typeof(IComparable<>) &&
                @interface.TypeArguments[0] == (definition is GenericTypeDefinition generic ? generic.SelfType : definition))
            {
                definition.CompareTo = implementation;
            }

            // C#'s own types: an Option stands for a .NET `T?`.
            var parameters = candidate.Parameters.Select(p => (BridgedParameterType(p), p.Boundary)).ToImmutableArray();
            if (candidate.ReturnBoundary != ClrBoundary.None || parameters.Any(p => p.Boundary != ClrBoundary.None))
            {
                definition.InterfaceBridges.Add(new ClrInterfaceBridge(
                    implementation, @interface, parameters, Unwrapped(candidate.ReturnType, candidate.ReturnBoundary), candidate.ReturnBoundary));
            }
        }
        return true;
    }
    /// <summary>The Piper type of what an <c>out</c> parameter produces: an Option where .NET may produce null.</summary>
    private TypeSymbol OutType(ClrParameter parameter) =>
        parameter.Boundary == ClrBoundary.NullableReference ? _option.Construct([parameter.Type]) : parameter.Type;

    /// <summary>
    /// <c>out let n</c> declares n, typed by the parameter, in the enclosing statement's scope (for an if condition, the
    /// scope around the if, so a guard like <c>if !Int.TryParse(s, out let n) { return; }</c> leaves n usable), as in C#.
    /// </summary>
    private BoundExpression BindOutArgument(OutArgumentSyntax syntax, VariableSymbol? existing, ClrParameter parameter)
    {
        var type = OutType(parameter);
        if (syntax.IsDiscard)
            return new BoundOutArgument(null, declares: false, parameter.Type, ClrBoundary.None, type);

        if (syntax.Declaration is { } keyword)
        {
            // Where the call is known to have returned true, `[MaybeNullWhen(false)] out` wrote a value.
            var scope = _outScope ?? _scope;
            var boundary = parameter.Boundary;
            if (parameter.NullWhenFalse && _outsKnownTrue is { } knownTrue && knownTrue.Arguments.Any(a => ReferenceEquals(a, syntax)))
                (type, boundary, scope) = (parameter.Type, ClrBoundary.None, knownTrue.Scope);

            var variable = Declared(new VariableSymbol(syntax.Name.Text, type, keyword.Kind == TokenKind.MutKeyword, VariableKind.Local), syntax.Name);
            if (!syntax.Name.IsMissing && !scope.TryDeclare(variable))
                _diagnostics.ReportDuplicateDeclaration(syntax.Name.Span, variable.Name);
            return new BoundOutArgument(variable, declares: true, parameter.Type, boundary, type);
        }

        if (!existing!.IsMutable)
            _diagnostics.ReportCannotAssignImmutable(syntax.Name.Span, existing);
        return new BoundOutArgument(existing, declares: false, parameter.Type, parameter.Boundary, type);
    }

    private static bool Beats(
        (ClrCandidate Candidate, int[] Scores, bool Expanded, int[]? Positions) a, (ClrCandidate Candidate, int[] Scores, bool Expanded, int[]? Positions) b)
    {
        // Per argument, negative when a's conversion is better: by score, then (as C#'s "better conversion target") the
        // more specific parameter type, so a List<Task<int>> goes to IEnumerable<Task<int>> rather than IEnumerable<Task>.
        var comparisons = a.Scores.Select((score, i) => score != b.Scores[i] ? score.CompareTo(b.Scores[i]) : TargetComparison(a, b, i)).ToList();
        bool allAtLeastAsGood = comparisons.All(c => c <= 0);
        // As in C#: a better conversion wins; then a normal form beats a params expansion, a candidate that
        // needs fewer default arguments beats one that needs more, and a non-generic method beats a generic one.
        bool someBetter = comparisons.Any(c => c < 0) ||
                          (!a.Expanded && b.Expanded) ||
                          (a.Expanded == b.Expanded && a.Candidate.Parameters.Length < b.Candidate.Parameters.Length) ||
                          (a.Candidate.TypeArguments.IsEmpty && !b.Candidate.TypeArguments.IsEmpty) ||
                          IsMoreSpecific(a.Candidate, b.Candidate);
        return allAtLeastAsGood && someBetter;
    }

    /// <summary>-1 if a's parameter type for argument <paramref name="index"/> converts to b's but not back (so is more specific), 1 if the reverse, else 0.</summary>
    private static int TargetComparison(
        (ClrCandidate Candidate, int[] Scores, bool Expanded, int[]? Positions) a, (ClrCandidate Candidate, int[] Scores, bool Expanded, int[]? Positions) b, int index)
    {
        if (ApproximateClr(ParameterFor(a.Candidate, a.Positions?[index] ?? index, a.Expanded).Type) is not { } first ||
            ApproximateClr(ParameterFor(b.Candidate, b.Positions?[index] ?? index, b.Expanded).Type) is not { } second || first == second)
        {
            return 0;
        }
        bool firstToSecond = second.IsAssignableFrom(first), secondToFirst = first.IsAssignableFrom(second);
        return firstToSecond && !secondToFirst ? -1 : secondToFirst && !firstToSecond ? 1 : 0;
    }

    /// <summary>
    /// The .NET type of <paramref name="type"/>, or for a .NET generic over Piper types, which have no .NET type here,
    /// the generic over <c>object</c> in their place: enough to see that <c>IEnumerable&lt;Person&gt;</c> is more specific
    /// than <c>IEnumerable</c>, so <c>people.AsQueryable()</c> picks <c>AsQueryable&lt;Person&gt;</c> as C# would.
    /// </summary>
    private static Type? ApproximateClr(TypeSymbol type)
    {
        if (ClrTypes.ToClr(type) is { } exact)
            return exact;
        if (type is not ClrTypeSymbol { Type.IsGenericTypeDefinition: true, TypeArguments.IsEmpty: false } generic ||
            generic.Type.GetGenericArguments().Length != generic.TypeArguments.Length)
        {
            return null;
        }
        try
        {
            return generic.Type.MakeGenericType([.. generic.TypeArguments.Select(t => ApproximateClr(t) ?? typeof(object))]);
        }
        catch (ArgumentException)
        {
            return null;   // a constraint `object` doesn't meet
        }
    }

    /// <summary>
    /// C#'s last tie-break: when two candidates take the same parameter types once their type arguments are filled in,
    /// the one whose declared parameter types are less generic wins. So <c>Task.Run(async () =&gt; 1)</c> picks
    /// <c>Run&lt;T&gt;(Func&lt;Task&lt;T&gt;&gt;)</c> over <c>Run&lt;T&gt;(Func&lt;T&gt;)</c>.
    /// </summary>
    private static bool IsMoreSpecific(ClrCandidate a, ClrCandidate b)
    {
        if (!a.Parameters.Select(p => p.Type).SequenceEqual(b.Parameters.Select(p => p.Type)))
            return false;
        var comparisons = a.Member.GetParameters().Zip(b.Member.GetParameters(), (x, y) => Specificity(x.ParameterType, y.ParameterType)).ToList();
        return comparisons.All(c => c >= 0) && comparisons.Any(c => c > 0);
    }

    /// <summary>1 if <paramref name="a"/> is more specific than <paramref name="b"/> (a type parameter is the least specific), -1 if less, 0 if neither.</summary>
    private static int Specificity(Type a, Type b)
    {
        if (a.IsGenericParameter || b.IsGenericParameter)
            return a.IsGenericParameter == b.IsGenericParameter ? 0 : a.IsGenericParameter ? -1 : 1;
        if (a.HasElementType && b.HasElementType)
            return Specificity(a.GetElementType()!, b.GetElementType()!);
        if (!a.IsGenericType || !b.IsGenericType || a.GetGenericTypeDefinition() != b.GetGenericTypeDefinition())
            return 0;
        var parts = a.GetGenericArguments().Zip(b.GetGenericArguments(), Specificity).ToList();
        return parts.All(p => p >= 0) && parts.Any(p => p > 0) ? 1 : parts.All(p => p <= 0) && parts.Any(p => p < 0) ? -1 : 0;
    }

    private static ClrParameter ParameterFor(ClrCandidate candidate, int index, bool expanded) =>
        expanded && index >= candidate.Parameters.Length - 1 ? candidate.ParamsElement! : candidate.Parameters[index];

    /// <summary>One score per argument (lower is a better conversion), or null if the candidate can't take these arguments.</summary>
    /// <summary>
    /// When no overload accepts the arguments because a lambda's body has errors (<paramref name="byShape"/> are the
    /// overloads that would accept them judging lambdas by their parameters alone), reports the lambdas' errors where
    /// they are rather than "no overload". A lambda that could be one of several delegate types (`Task.Run(() => …)` is
    /// an Action or a Func&lt;Task&gt;) gets the errors it has as every one of them, which are the user's, not a mismatch
    /// with one overload. False if there are none to report.
    /// </summary>
    private bool ReportLambdaErrors(List<(ClrCandidate Candidate, int[] Scores, bool Expanded, int[]? Positions)> byShape, List<ClrArgument> arguments)
    {
        if (byShape.Count == 0)
            return false;

        var errors = new List<Diagnostic>();
        for (int i = 0; i < arguments.Count; i++)
        {
            if (arguments[i].Lambda is not { } lambda)
                continue;
            var delegateTypes = byShape.Select(c => ParameterFor(c.Candidate, c.Positions?[i] ?? i, c.Expanded)).DistinctBy(p => (p.Type, p.MayBeNull));
            var common = delegateTypes
                .Select(parameter => TrialDiagnostics(() => BindLambda(lambda, parameter.Type, parameter.MayBeNull)).Where(d => d.Severity == DiagnosticSeverity.Error))
                .Aggregate((all, next) => all.Intersect(next).ToList());
            errors.AddRange(common);
        }
        _diagnostics.AddRange(errors);
        return errors.Count > 0;
    }

    /// <summary>
    /// When no overload accepts the arguments because a lambda's body has errors, so what it gives (`Select`'s TResult)
    /// can't be inferred, reports those errors: the ones it has for every overload it could be for. False if there are none.
    /// </summary>
    private bool ReportInferenceErrors(List<List<Diagnostic>> failed)
    {
        if (failed.Count == 0)
            return false;
        var common = failed.Aggregate((all, next) => [.. all.Intersect(next)]);
        _diagnostics.AddRange(common);
        return common.Count > 0;
    }

    /// <summary>
    /// A function given to <c>LeftJoin</c> that can't be told the row is missing, or null: <c>fn Show(i: Issue, p: Person)</c>, or any
    /// kept in a variable, which is one type of delegate and can't be made another.
    /// </summary>
    private ClrArgument? TakesMissingRow(IEnumerable<MethodBase> members, List<ClrArgument> arguments, IReadOnlyDictionary<Type, TypeSymbol> map)
    {
        foreach (var method in members.OfType<MethodInfo>().Where(m => m.IsGenericMethodDefinition))
        {
            var parameters = method.GetParameters();
            for (int i = 0; i < Math.Min(parameters.Length, arguments.Count); i++)
            {
                if (arguments[i] is { Bound: not null, Type: { } type } argument && MayBeNull(parameters[i], method) is not 0 and var nulls &&
                    DelegateSignature(LambdaTarget(type)) is { } signature &&
                    signature.Parameters.Where((p, n) => (nulls & (1 << n)) != 0).Any(p =>
                        ClrTypes.IsNullableAtBoundary(p) || argument.Bound is not BoundFunctionReferenceExpression && p.IsOption && ClrTypes.IsNullableAtBoundary(p.TypeArguments[0])))
                {
                    return argument;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Which parameters of the delegate that <paramref name="info"/> takes may be given null, a bit for each: those whose
    /// type is the method's own type parameter marked <c>?</c>, as the row that may be missing is in
    /// <c>LeftJoin(…, Func&lt;TOuter, TInner?, TResult&gt;)</c>.
    /// </summary>
    private static int MayBeNull(ParameterInfo info, MemberInfo member)
    {
        var type = LambdaTarget(info.ParameterType);
        if (!type.IsGenericType || !type.IsSubclassOf(typeof(MulticastDelegate)) || !type.GetGenericArguments().Any(a => a.IsGenericMethodParameter))
            return 0;
        // The compiler writes a flag for each type as it's written, outermost first (a value type has none unless it's
        // generic), or one flag for them all, or, when most are alike, leaves it to the method or its class.
        var written = info.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == "NullableAttribute")?.ConstructorArguments[0].Value;
        var flags = (written as IReadOnlyList<CustomAttributeTypedArgument>)?.Select(f => (byte)f.Value!).ToArray();
        byte? all = written as byte?;
        for (var scope = member; written is null && all is null && scope is not null; scope = scope.DeclaringType)
            all = NullableFlag(scope.CustomAttributes, "NullableContextAttribute");

        // The flag of each of the delegate's type arguments.
        int position = type == info.ParameterType ? 1 : 2;
        var nullable = new Dictionary<int, bool>();
        foreach (var (argument, index) in type.GetGenericArguments().Select((a, i) => (a, i)))
        {
            nullable[index] = argument.IsGenericMethodParameter && (flags is null ? all == 2 : position < flags.Length && flags[position] == 2);
            position += Flags(argument);
        }
        int result = 0;
        foreach (var (parameter, index) in type.GetGenericTypeDefinition().GetMethod("Invoke")!.GetParameters().Select((p, i) => (p, i)))
        {
            if (index < 32 && parameter.ParameterType is { IsGenericTypeParameter: true } own && nullable[own.GenericParameterPosition])
                result |= 1 << index;
        }
        return result;

        static int Flags(Type type) =>
            type.HasElementType ? (type.IsByRef ? 0 : 1) + Flags(type.GetElementType()!)
            : (type.IsValueType && !type.IsGenericType || Nullable.GetUnderlyingType(type) is not null ? 0 : 1) +
              (type.IsGenericType ? type.GetGenericArguments().Sum(Flags) : 0);
    }

    /// <summary>The diagnostics <paramref name="bind"/> reports, without reporting them.</summary>
    private List<Diagnostic> TrialDiagnostics(Action bind)
    {
        var real = _diagnostics;
        _diagnostics = new DiagnosticBag { CurrentSource = real.CurrentSource };
        try
        {
            bind();
            return [.. _diagnostics];
        }
        finally
        {
            _diagnostics = real;
        }
    }

    /// <param name="lambdaShapesOnly">Accept a lambda whose parameters fit the delegate, without binding its body.</param>
    private int[]? Score(ClrCandidate candidate, List<ClrArgument> arguments, bool expanded, int[]? positions, bool lambdaShapesOnly = false)
    {
        int fixedCount = expanded ? candidate.Parameters.Length - 1 : candidate.Parameters.Length;
        if (positions is null && (expanded ? arguments.Count < fixedCount : arguments.Count < candidate.RequiredCount || arguments.Count > fixedCount))
            return null;

        var scores = new int[arguments.Count];
        for (int i = 0; i < arguments.Count; i++)
        {
            var parameter = ParameterFor(candidate, positions?[i] ?? i, expanded);
            // An out argument goes only to an out parameter (an existing variable must have exactly its type), and vice versa.
            if (parameter.IsOut != arguments[i].Out is not null)
                return null;
            // Likewise ref: a ref argument must have exactly the parameter's type, since .NET may write to it.
            if (parameter.IsRef != arguments[i].Ref is not null)
                return null;
            int? score = arguments[i] switch
            {
                { Out: not null, OutVariable: { } variable } => variable.Type == OutType(parameter) ? 0 : null,
                { Out: not null } => 0,
                { Ref: not null, Bound: var target } => target!.Type == parameter.Type ? 0 : null,
                { None: not null } => TakesNone(parameter) ? 0 : null,
                { Lambda: { } lambda } when lambdaShapesOnly => FitsShape(lambda, parameter) ? 0 : null,
                { Lambda: { } lambda } => LambdaScore(lambda, parameter),
                // `IEnumerable<decimal?>` (Enumerable.Sum's): Piper reads it as a sequence of Options, but a Piper list
                // of them holds Option<decimal>, not Nullable<decimal>. A sequence is converted on the way (see
                // ToNullableValues); anything else holding a Nullable (a List<int?>, an int?[]) can't be given one.
                var argument when ClrParameterType(candidate, positions?[i] ?? i, expanded) is var clr && HoldsNullable(clr) =>
                    IsNullableSequence(clr) ? ConversionScore(argument.Bound!, parameter) : null,
                var argument => ConversionScore(argument.Bound!, parameter),
            };
            if (score is not { } value)
                return null;
            scores[i] = value;
        }
        return scores;
    }

    /// <summary>
    /// Binds the lambda against a candidate's delegate type without reporting anything; null if that fails.
    /// Ranks by how well the body's value fits the delegate's return type (C# prefers Func&lt;int&gt; to Func&lt;long&gt; for <c>() =&gt; 1</c>).
    /// </summary>
    private int? LambdaScore(LambdaExpressionSyntax lambda, ClrParameter parameter)
    {
        var delegateType = parameter.Type;
        // `app.MapGet("/", (id: int) => …)`: as in C#, a lambda whose parameters are all typed has a natural type (a Func
        // or Action), so it can be any Delegate. A specific delegate type matches better.
        if (TakesAnyDelegate(delegateType, lambda))
            return Trial(() => BindLambda(lambda, null), out bool natural) is BoundLambdaExpression && !natural ? 15 : null;
        if (DelegateSignature(LambdaTarget(delegateType)) is not { } signature || signature.Parameters.Length != lambda.Parameters.Length)
            return null;
        var bound = Trial(() => BindLambda(lambda, delegateType, parameter.MayBeNull), out bool failed);
        if (failed || bound is not BoundLambdaExpression { BodyType: var body, ReturnType: var returns })
            return null;
        if (body == returns || body == TypeSymbol.Never)
            return 0;
        if (returns == TypeSymbol.Unit)
            return 5;
        if (body.IsNumeric && returns.IsNumeric)
            return returns == TypeSymbol.Long ? 1 : 2;
        return 3;
    }

    /// <summary>
    /// Whether the lambda's parameters fit <paramref name="delegateType"/>, ignoring its body: as many of them, and any
    /// types they're annotated with the delegate's (so `(clock: Clock) => …` isn't a RequestDelegate's HttpContext).
    /// </summary>
    private bool FitsShape(LambdaExpressionSyntax lambda, ClrParameter parameter)
    {
        var delegateType = parameter.Type;
        if (TakesAnyDelegate(delegateType, lambda))
            return true;
        if (DelegateSignature(LambdaTarget(delegateType)) is not { } signature || signature.Parameters.Length != lambda.Parameters.Length)
            return false;
        return lambda.Parameters.Zip(signature.Parameters).All(pair =>
            pair.First.Type is not { } annotation || Trial(() => BindType(annotation), out _) is var type && (type == pair.Second || type == TypeSymbol.Error));
    }

    /// <summary>Whether <paramref name="type"/> is <c>System.Delegate</c> (or MulticastDelegate) and the lambda has a natural type there.</summary>
    private static bool TakesAnyDelegate(TypeSymbol type, LambdaExpressionSyntax lambda) =>
        ClrTypes.ToClr(type) is { } clr && (clr == typeof(Delegate) || clr == typeof(MulticastDelegate)) &&
        lambda.Parameters.All(p => p.Type is not null);

    /// <summary>The .NET type of a candidate's parameter <paramref name="index"/>: for an expanded <c>params</c>, its element type.</summary>
    private static Type? ClrParameterType(ClrCandidate candidate, int index, bool expanded)
    {
        var parameters = candidate.Member.GetParameters();
        if (expanded && index >= parameters.Length - 1)
            return parameters[^1].ParameterType.GetElementType();
        return index < parameters.Length ? parameters[index].ParameterType : null;
    }

    /// <summary>
    /// Whether a .NET type has a <c>Nullable&lt;T&gt;</c> inside it (<c>IEnumerable&lt;int?&gt;</c>, <c>int?[]</c>), as
    /// opposed to being one, which an Option crosses to and from. No Piper value is such a type.
    /// </summary>
    private static bool HoldsNullable(Type? type)
    {
        if (type is null || type.IsGenericParameter)
            return false;
        if (type.IsByRef || type.IsArray)
            return type.GetElementType() is { } element && (Nullable.GetUnderlyingType(element) is not null || HoldsNullable(element));
        if (Nullable.GetUnderlyingType(type) is { } underlying)
            return HoldsNullable(underlying);
        return type.IsGenericType && type.GetGenericArguments().Any(a => Nullable.GetUnderlyingType(a) is not null || HoldsNullable(a));
    }

    /// <summary><c>IEnumerable&lt;T?&gt;</c> of a value type, which Piper's sequences of Options are converted to.</summary>
    private static bool IsNullableSequence(Type? type) =>
        type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(IEnumerable<>) &&
        Nullable.GetUnderlyingType(type.GetGenericArguments()[0]) is { } underlying && !HoldsNullable(underlying);

    /// <summary>A sequence of Options, given as .NET's <c>IEnumerable&lt;T?&gt;</c>: <c>PiperInterop.ToNullableValues(xs)</c>.</summary>
    private static BoundExpression ToNullableSequence(BoundExpression argument, TypeSymbol parameter) =>
        new BoundClrInvocationExpression(
            null, ClrTypeSymbol.For(typeof(Piper.Runtime.PiperInterop)),
            typeof(Piper.Runtime.PiperInterop).GetMethod(nameof(Piper.Runtime.PiperInterop.ToNullableValues))!,
            [argument], parameter, [parameter.TypeArguments[0].TypeArguments[0]]);

    private int? ConversionScore(BoundExpression bound, ClrParameter parameter)
    {
        var argument = bound.Type;
        var target = parameter.Type;
        // A function for `LeftJoin` takes the row that may be missing as an optional, and is given it as one (see ConvertClrArgument).
        if (parameter.MayBeNull != 0 && DelegateSignature(LambdaTarget(argument)) is not null)
            return bound is BoundFunctionReferenceExpression && FitsDelegate(argument, target, parameter.MayBeNull) ? 1 : null;
        // An argument that never completes (`{ throw … }`) fits any parameter.
        if (argument == target || argument == TypeSymbol.Never)
            return 0;
        // `db.Lots.FromSql($"… {id}")`: a $"…" given for a FormattableString or an Sql, as C# converts one.
        if (InterpolatedArgumentScore(bound, target) is { } interpolated)
            return interpolated;
        // A function named as a value fits any delegate type with its signature, as a C# method group does:
        // `numbers.ConvertAll(Square)` (a Converter), `words.Sort(ByLength)` (a Comparison). Its own Func type wins.
        if (bound is BoundFunctionReferenceExpression && FitsDelegate(argument, target))
            return 1;
        // An optional value passed where .NET accepts null (or a Nullable<T>).
        if (parameter.Boundary == ClrBoundary.NullableReference && argument.IsOption && argument.TypeArguments[0] == target)
            return 0;
        if (parameter.Boundary == ClrBoundary.NullableValue && argument == target.TypeArguments[0])
            return 1;
        // Numeric widening, preferring the narrowest target as C# does (Int → Long beats Int → Double).
        if (Operators.IsArithmetic(argument) && target.IsNumeric && Operators.IsImplicitlyConvertible(argument, target))
            return 1 + Operators.NumericRank(target);
        // A constant that fits: `stream.WriteByte(7)`.
        if (ConstantFolding.FitsImplicitly(bound, target))
            return 1 + Operators.NumericRank(target);

        // A Piper type to a Piper trait it implements, or a class to its Piper base class, where a .NET generic has been
        // given one: `services.AddSingleton<Clock>(SystemClock())`, `shapes.Add(Circle(1.0))` on a List<Shape>.
        if ((target.IsTrait || target.OriginalDefinition is ClassSymbol) && IsConvertible(argument, target))
            return 12;
        // .NET variance with them: `shapes.AddRange(circles)`, a List<Circle> for an IEnumerable<Shape>.
        if (IsVariantConversion(argument, target))
            return 12;

        var targetClr = ClrTypes.ToClr(target);
        if (targetClr == typeof(object))
            return argument.IsValueType ? 20 : null;
        if (target is ClrTypeSymbol && SelfAndBaseTypes(argument).Contains(target))
            return 12;
        if (targetClr is not null && ClrTypes.ToClr(argument) is { } argumentClr && targetClr.IsAssignableFrom(argumentClr))
            return 12;
        // A Piper type implementing a .NET interface with extend: `words.Sort(ByLength())`.
        if (target is ClrTypeSymbol { Type.IsInterface: true } && Implements(argument, target))
            return 12;
        // A .NET implicit conversion, the last resort as in C#: `BigInteger.Pow(2, 70)`.
        if (ImplicitClrConversion(argument, target) is not null)
            return 30;
        return null;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(Type, Type), MethodInfo?> ImplicitConversions = new();

    /// <summary>
    /// A .NET implicit conversion operator (C#'s <c>implicit operator</c>, <c>op_Implicit</c>) from one type to the
    /// other, declared by either: int to BigInteger, string to ReadOnlySpan&lt;char&gt;, an array to Span&lt;T&gt;.
    /// </summary>
    private static MethodInfo? ImplicitClrConversion(TypeSymbol from, TypeSymbol to)
    {
        if (from == to || ClrTypes.ToClr(from) is not { } source || ClrTypes.ToClr(to) is not { } target || source == target)
            return null;
        return ImplicitConversions.GetOrAdd((source, target), key => key.Item1.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Concat(key.Item2.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .FirstOrDefault(m => m.Name == "op_Implicit" && m.ReturnType == key.Item2 && m.GetParameters() is [var p] && p.ParameterType == key.Item1));
    }

    /// <summary>
    /// Whether a function whose natural delegate type is <paramref name="natural"/> (a Func or Action) can be the delegate
    /// type <paramref name="target"/>: the same parameter types and result.
    /// </summary>
    private bool FitsDelegate(TypeSymbol natural, TypeSymbol target, int mayBeNull = 0) =>
        DelegateSignature(natural) is { } have && DelegateSignature(target) is { } want &&
        have.Parameters.SequenceEqual(want.Parameters.Select((p, i) => (mayBeNull & (1 << i)) != 0 ? _option.Construct([p]) : p)) && have.Return == want.Return;

    private BoundExpression ConvertClrArgument(BoundExpression argument, ClrParameter parameter)
    {
        if (ConvertInterpolatedArgument(argument, parameter.Type) is { } kind)
            return kind;
        // `people.LeftJoin(…, Show)`: `(i, p) => Show(i, p)`, with p None when it's null.
        if (argument is BoundFunctionReferenceExpression named && parameter.MayBeNull != 0 && DelegateSignature(argument.Type) is { } shown)
        {
            var given = shown.Parameters.Select((type, i) => new VariableSymbol($"arg{i}", type, isMutable: false, VariableKind.Parameter)).ToImmutableArray();
            var call = new BoundCallExpression(named.Function, named.TypeArguments, [.. given.Select(g => (BoundExpression)new BoundVariableExpression(g))], shown.Return);
            return new BoundLambdaExpression(given, new BoundBlockExpression([], call, shown.Return), shown.Return, shown.Return, isExpressionBodied: true, parameter.Type)
            {
                MayBeNull = [.. given.Where((_, i) => (parameter.MayBeNull & (1 << i)) != 0)],
            };
        }
        // A function named as a value becomes the delegate type the method takes; C# converts the method group too.
        if (argument is BoundFunctionReferenceExpression reference && argument.Type != parameter.Type && FitsDelegate(argument.Type, parameter.Type))
            return new BoundFunctionReferenceExpression(reference.Function, reference.TypeArguments, parameter.Type);

        if (argument.Type.IsOption && parameter.Boundary == ClrBoundary.NullableReference)
            return new BoundNullableBoundaryExpression(argument, NullableBoundaryKind.ToNullableReference, parameter.Type);
        if (argument.Type.IsOption && parameter.Boundary == ClrBoundary.NullableValue)
            return new BoundNullableBoundaryExpression(argument, NullableBoundaryKind.ToNullableValue, parameter.Type);

        // Numeric widening; other conversions (to object, to a base type or interface) are implicit in C# too.
        if (argument.Type.IsNumeric && parameter.Type.IsNumeric && argument.Type != parameter.Type)
            return new BoundConversionExpression(parameter.Type, argument);
        // A .NET implicit conversion is written out, so C# picks the overload Piper did.
        if (ImplicitClrConversion(argument.Type, parameter.Type) is not null)
            return new BoundCastExpression(parameter.Type, argument);
        // To a Piper trait or base class, converted as Piper converts: an int becomes a Shape through its box.
        if ((parameter.Type.IsTrait || parameter.Type.OriginalDefinition is ClassSymbol) && argument.Type != parameter.Type && argument.Type != TypeSymbol.Never)
            return Widen(argument, parameter.Type);
        return argument;
    }

    /// <summary>
    /// Infers a generic method's type arguments (adding them to <paramref name="map"/>): first from the
    /// ordinary arguments, then from lambdas whose parameter types are known by then (their bodies give the
    /// result type, as in <c>Select(x =&gt; x * 2)</c>). Null if some type argument can't be inferred.
    /// </summary>
    private Dictionary<Type, TypeSymbol>? InferMethodTypeArguments(MethodInfo method, List<ClrArgument> arguments, IReadOnlyDictionary<Type, TypeSymbol> map,
        List<List<Diagnostic>>? lambdasFailed = null)
    {
        var mistakes = new List<Diagnostic>();
        var generics = method.GetGenericArguments();
        var result = new Dictionary<Type, TypeSymbol>(map);
        var parameters = method.GetParameters();
        int count = Math.Min(parameters.Length, arguments.Count);

        // `params T[] items`: arguments past the fixed ones infer from the element type (`WhenAll(task1, task2)`).
        bool hasParams = parameters.Length > 0 && parameters[^1].IsDefined(typeof(ParamArrayAttribute)) && parameters[^1].ParameterType.IsArray;
        for (int i = 0; i < arguments.Count; i++)
        {
            if (arguments[i].Bound is not { } bound)
                continue;
            if (hasParams && i >= parameters.Length - 1 && !(bound.Type is ClrTypeSymbol { IsArray: true } && arguments.Count == parameters.Length))
                InferClr(parameters[^1].ParameterType.GetElementType()!, bound.Type, result, generics);
            // A function named as a value, for a delegate parameter of another type (`Converter<TInput, TOutput>`): its
            // parameters and result give the delegate's, matched through the delegate's Invoke.
            else if (i < parameters.Length && bound is BoundFunctionReferenceExpression &&
                     parameters[i].ParameterType.IsSubclassOf(typeof(MulticastDelegate)) && DelegateSignature(bound.Type) is { } signature &&
                     parameters[i].ParameterType.GetMethod("Invoke") is { } invoke && invoke.GetParameters().Length == signature.Parameters.Length)
            {
                foreach (var (parameter, type) in invoke.GetParameters().Zip(signature.Parameters))
                    InferClr(parameter.ParameterType, type, result, generics);
                if (invoke.ReturnType != typeof(void))
                    InferClr(invoke.ReturnType, signature.Return, result, generics);
            }
            else if (i < parameters.Length)
                InferClr(parameters[i].ParameterType is { IsByRef: true } byRef ? byRef.GetElementType()! : parameters[i].ParameterType, bound.Type, result, generics);
        }

        int LambdaMayBeNull(int i) => i < count ? MayBeNull(parameters[i], method) : 0;

        // A lambda's parameter: for one past the fixed ones, the `params` array's element (`First(stop => …, stop => …)`).
        Type? LambdaParameter(int i) =>
            hasParams && i >= parameters.Length - 1 ? parameters[^1].ParameterType.GetElementType()
            : i < count ? parameters[i].ParameterType
            : null;

        bool progress = true;
        while (progress)
        {
            progress = false;
            for (int i = 0; i < arguments.Count; i++)
            {
                if (LambdaParameter(i) is not { } parameterType)
                    continue;
                // `Expression<Func<T, R>>` (Queryable's) infers as its Func does.
                var delegateType = LambdaTarget(parameterType);
                if (arguments[i].Lambda is not { } lambda || !delegateType.IsSubclassOf(typeof(MulticastDelegate)))
                    continue;
                var invoke = delegateType.GetMethod("Invoke")!;
                if (!Unresolved(invoke.ReturnType, generics, result))
                    continue;

                var lambdaParameters = invoke.GetParameters().Select(p => ClrTypes.FromClr(p.ParameterType, result, _option)).ToList();
                if (lambdaParameters.Any(p => p is null) || lambdaParameters.Count != lambda.Parameters.Length)
                    continue;

                var bound = Trial(() => BindLambdaWith(lambda, lambdaParameters!, returnType: null, delegateType: null, LambdaMayBeNull(i)), out bool failed);
                if (failed || bound is not BoundLambdaExpression typed)
                {
                    if (failed && lambdasFailed is not null)
                    {
                        mistakes.AddRange(TrialDiagnostics(() => BindLambdaWith(lambda, lambdaParameters!, returnType: null, delegateType: null, LambdaMayBeNull(i)))
                            .Where(d => d.Severity == DiagnosticSeverity.Error));
                    }
                    continue;
                }
                // The delegate's return type: for an async lambda, the Task rather than its result.
                InferClr(invoke.ReturnType, DelegateSignature(typed.Type)?.Return ?? typed.ReturnType, result, generics);
                progress = !Unresolved(invoke.ReturnType, generics, result);
            }
        }

        bool inferred = generics.All(result.ContainsKey);
        if (inferred || mistakes.Count > 0)
            lambdasFailed?.Add([.. mistakes.Distinct()]);
        return inferred ? result : null;
    }

    /// <summary>
    /// Whether inferred type arguments meet a generic method's constraints, as C# requires: so a candidate whose
    /// arguments don't (an <c>Option</c> for <c>where T : IFormattable</c>) is passed over, for another overload or an
    /// error, rather than chosen and rejected by C# as an internal compiler error. Checked: base types and interfaces, and
    /// <c>struct</c> and <c>class</c>. A constraint naming type parameters (<c>IComparable&lt;T&gt;</c>) is left to C#.
    /// A newtype has what its value has (the emitter makes it formattable and comparable when its value is).
    /// </summary>
    private bool MeetsConstraints(MethodInfo method, IReadOnlyDictionary<Type, TypeSymbol> map)
    {
        foreach (var parameter in method.GetGenericArguments())
        {
            if (!map.TryGetValue(parameter, out var argument) || argument == TypeSymbol.Error || argument is TypeParameterSymbol)
                continue;
            var attributes = parameter.GenericParameterAttributes;
            if ((attributes & GenericParameterAttributes.NotNullableValueTypeConstraint) != 0 && ClrTypes.IsReferenceType(argument))
                return false;
            if ((attributes & GenericParameterAttributes.ReferenceTypeConstraint) != 0 && !ClrTypes.IsReferenceType(argument))
                return false;
            var checkedType = argument.OriginalDefinition is RecordSymbol { IsNewtype: true, Fields: [var value] } ? TypeSubstitution.FieldType(value, argument) : argument;
            foreach (var constraint in parameter.GetGenericParameterConstraints())
            {
                if (constraint.ContainsGenericParameters || constraint == typeof(ValueType))
                    continue;
                bool met = (ClrTypes.ToClr(checkedType) is { } clr && constraint.IsAssignableFrom(clr)) || Implements(checkedType, ClrTypeSymbol.For(constraint));
                if (!met)
                    return false;
            }
        }
        return true;
    }

    private static bool Unresolved(Type type, Type[] generics, Dictionary<Type, TypeSymbol> result) =>
        type.IsGenericParameter
            ? generics.Contains(type) && !result.ContainsKey(type)
            : type.HasElementType ? Unresolved(type.GetElementType()!, generics, result)
            : type.IsGenericType && type.GetGenericArguments().Any(a => Unresolved(a, generics, result));

    /// <summary>Matches a .NET parameter type (mentioning the method's type parameters) against an argument's Piper type.</summary>
    private void InferClr(Type parameter, TypeSymbol argument, Dictionary<Type, TypeSymbol> result, Type[] generics)
    {
        if (!argument.IsValueType || argument == TypeSymbol.Error)
            return;

        if (parameter.IsGenericParameter)
        {
            if (generics.Contains(parameter))
                result.TryAdd(parameter, argument);
            return;
        }

        if (!parameter.ContainsGenericParameters)
            return;

        if (parameter.IsArray)
        {
            if (argument is ClrTypeSymbol { IsArray: true } array && array.Rank == parameter.GetArrayRank())
                InferClr(parameter.GetElementType()!, array.TypeArguments[0], result, generics);
            return;
        }

        if (Nullable.GetUnderlyingType(parameter) is { } underlying)
        {
            InferClr(underlying, argument.IsOption ? argument.TypeArguments[0] : argument, result, generics);
            return;
        }

        if (!parameter.IsGenericType)
            return;

        var definition = parameter.GetGenericTypeDefinition();
        var parameterArguments = parameter.GetGenericArguments();
        // Piper.Runtime's Option<T> and Result<T, E> against Piper's own: `Hole<T>(Option<T> value)` given an `int?`.
        if ((definition.FullName == "Piper.Runtime.Option`1" && argument.IsOption) ||
            (definition.FullName == "Piper.Runtime.Result`2" && argument.IsResult))
        {
            for (int i = 0; i < parameterArguments.Length && i < argument.TypeArguments.Length; i++)
                InferClr(parameterArguments[i], argument.TypeArguments[i], result, generics);
            return;
        }

        // IEnumerable<TSource> against List<Point>: find the matching interface among the argument's base types.
        var match = SelfAndBaseTypes(argument)
            .OfType<ClrTypeSymbol>()
            .FirstOrDefault(t => t.Definition.Type == definition && t.TypeArguments.Length == parameterArguments.Length);
        if (match is null)
            return;
        for (int i = 0; i < parameterArguments.Length; i++)
            InferClr(parameterArguments[i], match.TypeArguments[i], result, generics);
    }

    /// <summary>Describes a .NET member in Piper types, or returns null if Piper can't call it.</summary>
    /// <param name="map">Maps the containing type's generic parameters, and a generic method's own, to Piper types.</param>
    private ClrCandidate? Describe(MethodBase member, TypeSymbol container, IReadOnlyDictionary<Type, TypeSymbol> map)
    {
        if (!member.IsPublic && !IsProtected(member))   // protected ones are only offered where they're visible
            return null;

        var typeArguments = ImmutableArray<TypeSymbol>.Empty;
        if (member is MethodInfo { IsGenericMethodDefinition: true } generic)
        {
            if (generic.GetGenericArguments().Any(g => !map.ContainsKey(g)))
                return null;
            typeArguments = [.. generic.GetGenericArguments().Select(g => map[g])];
        }

        // Extension methods are called through their declaring static class.
        if (member.IsStatic && member is MethodInfo && member.DeclaringType is { } declaring && ClrTypes.ToClr(container) != declaring &&
            member.IsDefined(typeof(System.Runtime.CompilerServices.ExtensionAttribute), false))
        {
            container = ClrTypeSymbol.For(declaring);
        }

        var nullability = new NullabilityInfoContext();
        var parameters = ImmutableArray.CreateBuilder<ClrParameter>();
        ClrParameter? paramsElement = null;
        int required = 0;
        var infos = member.GetParameters();
        for (int i = 0; i < infos.Length; i++)
        {
            var info = infos[i];
            bool isOut = info.ParameterType.IsByRef && info.IsOut;
            // An `in` or `ref readonly` parameter takes its argument like a value parameter; a `ref` one takes `ref x`.
            bool isRef = info.ParameterType.IsByRef && !isOut && !info.IsIn &&
                         !info.CustomAttributes.Any(a => a.AttributeType.Name == "RequiresLocationAttribute");
            var parameterType = info.ParameterType.IsByRef ? info.ParameterType.GetElementType()! : info.ParameterType;

            NullabilityState state;
            bool nullWhenFalse = false;
            if (isOut)
            {
                // What an out parameter produces may be null: `out string? s`, or `[MaybeNullWhen(false)] out TValue value`.
                state = GenericAware(nullability.Create(info).ReadState, parameterType, info.CustomAttributes, member, "MaybeNull");
                if (info.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == "MaybeNullWhenAttribute") is { } maybeNullWhen)
                {
                    nullWhenFalse = state != NullabilityState.Nullable && maybeNullWhen.ConstructorArguments is [{ Value: false }];
                    state = NullabilityState.Nullable;
                }
                // `[NotNullWhen(true)] out T? value` (HttpHeaders.TryGetValues) says the same thing the other way round.
                else if (state == NullabilityState.Nullable &&
                         info.CustomAttributes.FirstOrDefault(a => a.AttributeType.Name == "NotNullWhenAttribute") is { ConstructorArguments: [{ Value: true }] })
                    nullWhenFalse = true;
            }
            else if (isRef)
            {
                // A ref argument is a variable of exactly the parameter's type, so .NET's nullability for it is not used:
                // `Array.Resize(ref items, 10)` takes an `int[]` though its parameter is `T[]?`.
                state = NullabilityState.NotNull;
            }
            else
            {
                state = GenericAware(nullability.Create(info).WriteState, parameterType, info.CustomAttributes, member, "AllowNull");
            }
            if (MapValue(parameterType, state, map, ClrTypes.TupleNames(info.CustomAttributes)) is not { } mapped)
                return null;

            var (type, boundary) = mapped;
            // A parameter that accepts (or produces) null takes the plain type; the Option is converted at the call.
            var plain = boundary == ClrBoundary.NullableReference ? type.TypeArguments[0] : type;
            int mayBeNull = MayBeNull(info, member);
            if (mayBeNull != 0 && DelegateSignature(LambdaTarget(plain)) is { } signature)
            {
                for (int p = 0; p < signature.Parameters.Length; p++)
                {
                    if (!ClrTypes.IsNullableAtBoundary(signature.Parameters[p]))
                        mayBeNull &= ~(1 << p);
                }
            }
            parameters.Add(new ClrParameter(plain, boundary, isOut, nullWhenFalse, isRef, mayBeNull));
            if (!info.IsOptional)
                required = i + 1;

            if (i == infos.Length - 1 && info.IsDefined(typeof(ParamArrayAttribute)) && info.ParameterType.GetElementType() is { } element)
            {
                if (MapValue(element, NullabilityState.NotNull, map) is not { } elementType)
                    return null;
                paramsElement = new ClrParameter(elementType.Type, ClrBoundary.None);
                required = i;
            }
        }

        (TypeSymbol, ClrBoundary)? result = member switch
        {
            ConstructorInfo => (container, ClrBoundary.None),
            // A `ref` result (Span<T>'s indexer, `ref T this[int]`) is read as its value.
            MethodInfo method => MapValue(
                method.ReturnType.IsByRef ? method.ReturnType.GetElementType()! : method.ReturnType,
                GenericAware(nullability.Create(method.ReturnParameter).ReadState, method.ReturnType.IsByRef ? method.ReturnType.GetElementType()! : method.ReturnType,
                    method.ReturnParameter.CustomAttributes, method, "MaybeNull"),
                map,
                ClrTypes.TupleNames(method.ReturnParameter.CustomAttributes)),
            _ => null,
        };
        if (result is not { } returned)
            return null;

        return new ClrCandidate(member, container, parameters.ToImmutable(), required, paramsElement, returned.Item1, returned.Item2, typeArguments);
    }

    /// <summary>
    /// NullabilityInfoContext calls any unconstrained generic <c>T</c> nullable, since it could be instantiated with a
    /// nullable type. Piper substitutes the actual type argument, so only <c>T?</c> (nullable flag 2) or
    /// <paramref name="nullAttribute"/> (<c>[MaybeNull]</c>/<c>[AllowNull]</c>) mean null: <c>First()</c> isn't, <c>FirstOrDefault()</c> is.
    /// </summary>
    private static NullabilityState GenericAware(
        NullabilityState state,
        Type declared,
        IEnumerable<CustomAttributeData> attributes,
        MemberInfo context,
        string nullAttribute)
    {
        if (state != NullabilityState.Nullable || !declared.IsGenericParameter)
            return state;
        if (attributes.Any(a => a.AttributeType.Name == nullAttribute + "Attribute"))
            return state;

        var flag = NullableFlag(attributes, "NullableAttribute");
        for (var scope = context; flag is null && scope is not null; scope = scope.DeclaringType)
            flag = NullableFlag(scope.CustomAttributes, "NullableContextAttribute");
        return flag == 2 ? NullabilityState.Nullable : NullabilityState.NotNull;
    }

    /// <summary>The compiler's nullable flag (0 oblivious, 1 not null, 2 nullable) from a [Nullable]/[NullableContext] attribute.</summary>
    private static byte? NullableFlag(IEnumerable<CustomAttributeData> attributes, string attributeName) =>
        attributes.FirstOrDefault(a => a.AttributeType.Name == attributeName)?.ConstructorArguments[0].Value switch
        {
            byte flag => flag,
            IReadOnlyList<CustomAttributeTypedArgument> flags => (byte)flags[0].Value!,
            _ => null,
        };

    /// <summary>
    /// The Piper view of a .NET value: <c>Nullable&lt;T&gt;</c> and possibly-null references become <c>T?</c>
    /// (with the boundary recorded so the conversion can be emitted). Null if Piper can't represent the type.
    /// </summary>
    private (TypeSymbol Type, ClrBoundary Boundary)? MapValue(
        Type type, NullabilityState state, IReadOnlyDictionary<Type, TypeSymbol> map, IReadOnlyList<string?>? tupleNames = null)
    {
        if (ClrTypes.FromClr(type, map, _option, tupleNames) is not { } mapped)
            return null;
        if (Nullable.GetUnderlyingType(type) is not null)
            return (mapped, ClrBoundary.NullableValue);
        if (state == NullabilityState.Nullable && ClrTypes.IsNullableAtBoundary(mapped))
            return (_option.Construct([mapped]), ClrBoundary.NullableReference);
        return (mapped, ClrBoundary.None);
    }

    /// <summary>The type of the raw .NET expression before any null-to-Option conversion.</summary>
    private static TypeSymbol BoundaryInnerType((TypeSymbol Type, ClrBoundary Boundary) value) =>
        value.Boundary == ClrBoundary.NullableReference ? value.Type.TypeArguments[0] : value.Type;

    private static BoundExpression FromClrBoundary(BoundExpression raw, (TypeSymbol Type, ClrBoundary Boundary) value) => value.Boundary switch
    {
        ClrBoundary.NullableReference => new BoundNullableBoundaryExpression(raw, NullableBoundaryKind.FromNullableReference, value.Type),
        ClrBoundary.NullableValue => new BoundNullableBoundaryExpression(raw, NullableBoundaryKind.FromNullableValue, value.Type),
        _ => raw,
    };
}
