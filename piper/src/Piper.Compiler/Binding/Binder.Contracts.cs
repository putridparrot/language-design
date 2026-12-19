using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

public sealed partial class Binder
{
    /// <summary>
    /// Binds every <c>requires</c> clause: functions' and methods' preconditions, in the scope their bodies see, and
    /// records' invariants, over their fields. This runs after all signatures and before any body, so a call can be
    /// checked against its callee's conditions whatever order they're declared in.
    /// </summary>
    private void BindContracts(IEnumerable<TypeSymbol> types, IEnumerable<FunctionInfo> functions)
    {
        // Required trait methods have no body, so they aren't among the functions; they're bound once, with the program's.
        var infos = functions.Concat(_requiredTraitMethods).ToList();
        _requiredTraitMethods.Clear();
        foreach (var info in infos)
        {
            if (info.Syntax.Requires.IsEmpty)
                continue;
            InFile(info.File);
            info.Symbol.Preconditions = BindConditions(info.Syntax.Requires, ContractScope(info, info.Symbol.Parameters.Select(p => p.Name)), info.Symbol.Parameters);
            foreach (var contract in info.Symbol.Preconditions)
                _contractOrigins[contract] = info;
        }

        // A trait method's conditions hold for every implementation, which checks them when it's called, however it's called.
        var byMethod = infos.Where(i => i.Symbol is MethodSymbol).ToDictionary(i => (MethodSymbol)i.Symbol);
        var inherited = new HashSet<MethodSymbol>();
        foreach (var info in infos)
        {
            if (info.Symbol is MethodSymbol method)
                InheritPreconditions(method, byMethod, inherited);
        }

        foreach (var record in types.OfType<RecordSymbol>().Where(r => !r.Declaration.Requires.IsEmpty))
        {
            InFile(FileOf(record));
            var scope = new Scope(TypeParameterScope(record, _file));
            var fields = record.Fields.Select(f => new VariableSymbol(f.Name, f.Type, isMutable: false, VariableKind.Parameter)).ToImmutableArray();
            foreach (var field in fields)
                scope.TryDeclare(field);
            record.InvariantFields = fields;
            record.Invariants = BindConditions(record.Declaration.Requires, scope, fields);
        }

        // A variant's are over its fields, as a record's.
        foreach (var @enum in types.OfType<EnumSymbol>().Where(e => e.Declaration is not null))
        {
            foreach (var syntax in @enum.Declaration!.Variants.Where(v => !v.Requires.IsEmpty))
            {
                // By name: a variant whose name was missing or repeated has no symbol of its own.
                if (@enum.Variants.FirstOrDefault(v => v.Name == syntax.Name.Text) is not { } variant)
                    continue;
                InFile(FileOf(@enum));
                if (variant.Fields.IsEmpty)
                {
                    _diagnostics.ReportInvalidRequires(syntax.Requires[0].Span, $"'{variant.Name}' has no fields for a 'requires' to check; a variant's conditions are over its fields.");
                    continue;
                }
                var scope = new Scope(TypeParameterScope(@enum, _file));
                var fields = variant.Fields.Select(f => new VariableSymbol(f.Name, f.Type, isMutable: false, VariableKind.Parameter)).ToImmutableArray();
                foreach (var field in fields)
                    scope.TryDeclare(field);
                variant.InvariantFields = fields;
                variant.Invariants = BindConditions(syntax.Requires, scope, fields);
            }
        }

        // A class's are over its constructor's parameters (and its static fields and methods), as they're checked before
        // any field is initialized.
        foreach (var @class in types.OfType<ClassSymbol>().Where(c => !c.Declaration.Requires.IsEmpty))
        {
            InFile(FileOf(@class));
            var statics = new Scope(ClassScope(@class, _file));
            foreach (var field in @class.StaticFields)
                statics.TryDeclare(StaticFieldVariable(field, @class.SelfType));
            // Instance methods too, so calling one is reported as needing an instance rather than as unknown.
            foreach (var method in @class.Methods.Where(m => !m.IsHidden))
                statics.TryDeclare(method);
            var scope = new Scope(statics);
            foreach (var parameter in @class.Parameters)
                scope.TryDeclare(parameter);
            var outerClass = _currentClass;
            _currentClass = @class;
            _bindingClassInvariants = true;
            @class.Invariants = BindConditions(@class.Declaration.Requires, scope, @class.Parameters);
            _bindingClassInvariants = false;
            _currentClass = outerClass;
        }

        _scope = _file.Scope;
    }

    /// <summary>Where each function's or method's own <c>requires</c> clause was written, to bind it again for an implementation.</summary>
    private readonly Dictionary<BoundContract, FunctionInfo> _contractOrigins = [];

    /// <summary>
    /// The scope <paramref name="info"/>'s conditions are bound in: its signature's, with its <c>this</c> and its
    /// parameters under the <paramref name="names"/> the conditions use for them (another method's, for its implementation).
    /// </summary>
    private static Scope ContractScope(FunctionInfo info, IEnumerable<string> names, FunctionSymbol? implementation = null)
    {
        var function = implementation ?? info.Symbol;
        var scope = new Scope(info.SignatureScope);
        if (function is MethodSymbol { This: { } self })
            scope.TryDeclare(self);
        foreach (var (name, parameter) in names.Zip(function.Parameters))
            scope.TryDeclare(name, parameter);
        return scope;
    }

    /// <summary>
    /// Gives <paramref name="method"/>, if it implements a trait's method (or a trait's overrides an inherited one), that
    /// method's conditions, bound again over its own parameters, ahead of its own. Its own must not demand more than the
    /// trait's do (Liskov's rule, as Eiffel's): code calling it through the trait can't know to meet them (PIP0415).
    /// </summary>
    private void InheritPreconditions(MethodSymbol method, Dictionary<MethodSymbol, FunctionInfo> infos, HashSet<MethodSymbol> done)
    {
        if (!done.Add(method) || method.IsAccessor || ImplementedTraitMethod(method) is not { } required ||
            required.Parameters.Length != method.Parameters.Length || !infos.TryGetValue(method, out var info))
            return;
        InheritPreconditions(required, infos, done);
        var own = method.Preconditions;
        if (required.Preconditions.IsEmpty && own.IsEmpty)
            return;

        // The trait's, each bound where it was written, with the implementation's parameters under the trait's names.
        var fromTrait = ImmutableArray.CreateBuilder<BoundContract>();
        foreach (var contract in required.Preconditions)
        {
            var origin = _contractOrigins[contract];
            InFile(origin.File);
            var names = origin.Symbol.Parameters.Select(p => p.Name).ToList();
            var syntax = origin.Syntax.Requires.First(r => (r is ContractMessageSyntax withMessage ? withMessage.Condition : r).Span == contract.Span);
            var rebound = BindConditions([syntax], ContractScope(origin, names, method), method.Parameters, names)[0];
            _contractOrigins[rebound] = origin;
            fromTrait.Add(rebound);
        }

        InFile(info.File);
        var traitTexts = required.Preconditions.Select(c => Normalized(c.Text, _contractOrigins[c].Symbol.Parameters)).ToHashSet();
        var added = new List<BoundContract>();
        foreach (var contract in own)
        {
            if (traitTexts.Contains(Normalized(contract.Text, method.Parameters)))
                continue;
            _diagnostics.ReportRequiresMoreThanTrait(contract.Span, method.Name, required.ContainingType, [.. required.Preconditions.Select(c => c.Text)]);
            added.Add(contract);
        }
        method.Preconditions = [.. fromTrait, .. added];
    }

    /// <summary>A condition's text with its parameters' names replaced by their positions, to compare conditions on methods whose parameters are named differently.</summary>
    private static string Normalized(string text, ImmutableArray<VariableSymbol> parameters)
    {
        text = Regex.Replace(text, @"\s+", "");
        for (int i = 0; i < parameters.Length; i++)
        {
            var position = $"#{i}#";
            text = Regex.Replace(text, $@"(?<![\w.]){Regex.Escape(parameters[i].Name)}\b", _ => position);
        }
        return text;
    }

    /// <summary>
    /// The trait method <paramref name="method"/> implements: for a trait's override, the one it overrides; for a
    /// type's method, the most specific of its traits' methods of that name.
    /// </summary>
    private MethodSymbol? ImplementedTraitMethod(MethodSymbol method)
    {
        if (method.Trait is not null)
            return method.Overrides?.Method;
        var candidates = TraitsOf(method.ContainingType)
            .Select(t => t.TraitDefinition).OfType<TraitSymbol>().Distinct()
            .SelectMany(t => t.Methods.Concat(t.Overrides))
            .Where(m => m.Name == method.Name && !m.IsAccessor && m.IsStatic == method.IsStatic)
            .ToList();
        return candidates.FirstOrDefault(c => !candidates.Any(other => other.Overrides?.Method == c));
    }

    /// <summary>
    /// Binds <paramref name="conditions"/> over <paramref name="variables"/>, which the text calls by their own names,
    /// or by <paramref name="names"/> (a trait method's condition bound for an implementation).
    /// </summary>
    private ImmutableArray<BoundContract> BindConditions(
        ImmutableArray<ExpressionSyntax> conditions, Scope scope, ImmutableArray<VariableSymbol> variables, IReadOnlyList<string>? names = null)
    {
        var outer = _scope;
        _scope = scope;
        var contracts = ImmutableArray.CreateBuilder<BoundContract>();
        foreach (var written in conditions)
        {
            var (syntax, messageSyntax) = written is ContractMessageSyntax withMessage ? (withMessage.Condition, withMessage.Message) : (written, null);
            // Like an if's condition, it can bind with `is` (`i is Some(v) && v > 0`), in a scope of its own.
            _scope = new Scope(scope);
            var condition = BindCondition(syntax, allowPatternBindings: true);
            var text = _file.Source.ToString(syntax.Span);
            string NameOf(VariableSymbol v) => names is not null && variables.IndexOf(v) is >= 0 and var at && at < names.Count ? names[at] : v.Name;
            bool Mentions(VariableSymbol v) => Regex.IsMatch(text, $@"(?<![\w.]){Regex.Escape(NameOf(v))}\b");
            // The values worth showing when it fails: those of the variables it mentions that print as their value.
            var mentioned = variables.Where(v => PrintsValue(v.Type) && Mentions(v)).ToImmutableArray();
            // `else "…"`: a string, in the condition's scope (it can name the fields or parameters, as in $"… {price}").
            var message = messageSyntax is null ? null : Convert(RequireValue(BindExpression(messageSyntax, TypeSymbol.String), messageSyntax.Span), TypeSymbol.String, messageSyntax.Span);
            contracts.Add(new BoundContract(condition, text, mentioned, syntax.Span)
            {
                Message = message,
                Subject = variables.Where(Mentions).ToList() is [var only] ? only.Name : null,
                Uses = [.. variables.Where(Mentions).Select(v => v.Name)],
                MentionedNames = [.. mentioned.Select(NameOf)],
            });
        }
        _scope = outer;
        return contracts.ToImmutable();
    }

    /// <summary>Builtin types, Piper records and enums, tuples and optionals print their values; .NET types like List print their type name.</summary>
    private static bool PrintsValue(TypeSymbol type) =>
        TypeSymbol.Builtins.Contains(type) || type.OriginalDefinition is NamedTypeDefinition ||
        (type is TupleTypeSymbol tuple && tuple.ElementTypes.All(PrintsValue)) || (type.IsOption && PrintsValue(type.TypeArguments[0]));

    /// <summary>
    /// A compile-time error for a call or construction whose arguments are constants that break one of the callee's
    /// conditions: <c>Sqrt(-1.0)</c>, <c>Percentage(150)</c>. Conditions that depend on anything else are left to run time.
    /// </summary>
    private void CheckContracts(
        ImmutableArray<BoundContract> contracts, IReadOnlyList<VariableSymbol> variables, IReadOnlyList<BoundExpression> arguments,
        TextSpan span, string owner, string kind)
    {
        if (contracts.IsEmpty)
            return;
        var values = new Dictionary<VariableSymbol, object>();
        for (int i = 0; i < variables.Count && i < arguments.Count; i++)
        {
            if (ConstantFolding.Evaluate(arguments[i], values) is { } value)
                values[variables[i]] = value;
        }
        foreach (var contract in contracts)
        {
            // Said with its own message, when that's plain text.
            if (ConstantFolding.Evaluate(contract.Condition, values) is false)
                _diagnostics.ReportContractBroken(span, owner, kind, contract.Message is BoundLiteralExpression { Value: string message } ? message : contract.Text);
        }
    }

    /// <summary>
    /// The statements that check a function's preconditions when it's called, put before its body: one call to the
    /// internal Require builtin per condition, with the condition's text and the values of the parameters it mentions.
    /// </summary>
    private static IEnumerable<BoundStatement> PreconditionChecks(FunctionSymbol function) =>
        // Each check maps to its condition's line, so a failure's stack trace points at the `requires`.
        function.Preconditions.Select(contract => (BoundStatement)new BoundExpressionStatement(new BoundCallExpression(
            BuiltinFunctions.Require,
            [],
            [
                contract.Condition,
                new BoundLiteralExpression(contract.Text, TypeSymbol.String),
                ContractValues(contract),
                new BoundLiteralExpression(contract.Message is null ? contract.Mentioned is [var only] ? only.Name : "" : contract.Subject ?? "", TypeSymbol.String),
                // `else "…"`: the message, which the emitter makes a lambda, so it's built only when the check fails.
                .. contract.Message is { } message ? [message] : Array.Empty<BoundExpression>(),
            ],
            TypeSymbol.Unit)) { SourceSpan = contract.Span });

    /// <summary><c>"x = {x}, y = {y}"</c>: the mentioned variables' values, as an interpolated string.</summary>
    internal static BoundExpression ContractValues(BoundContract contract)
    {
        var parts = new List<BoundExpression>();
        foreach (var (variable, name) in contract.Mentioned.Zip(contract.MentionedNames))
        {
            parts.Add(new BoundLiteralExpression((parts.Count == 0 ? "" : ", ") + name + " = ", TypeSymbol.String));
            parts.Add(new BoundVariableExpression(variable));
        }
        return parts.Count == 0 ? new BoundLiteralExpression("", TypeSymbol.String) : new BoundInterpolatedStringExpression([.. parts]);
    }
}
