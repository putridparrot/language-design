using System.Collections.Immutable;
using System.Reflection;
using Piper.Diagnostics;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

/// <summary>
/// Resolves names, checks types and enforces Piper's own rules (immutability, Bool conditions,
/// definite returns, exhaustive matches, trait conformance, visibility) that C# could not check for us.
/// A program is any number of files; binding happens in passes over all of them so declarations can
/// appear in any order and any file: type names, type parameters, trait conformances, fields, method and
/// function signatures, then bodies. After an error the offending expression gets the Error type, which
/// suppresses follow-on errors.
/// This file holds declarations and statements; see Binder.Expressions.cs, Binder.Patterns.cs and Binder.Interop.cs.
/// </summary>
public sealed partial class Binder
{
    /// <summary>Names every C# record already has as members; a field, variant or method with one of these names wouldn't compile.</summary>
    private static readonly HashSet<string> ReservedMemberNames =
    [
        "Equals", "GetHashCode", "ToString", "GetType", "EqualityContract", "PrintMembers", "Deconstruct",
        "MemberwiseClone", "Finalize", "ReferenceEquals",
    ];

    private DiagnosticBag _diagnostics;
    private readonly Scope _builtins;
    private readonly NamespaceSymbol _globalNamespace;
    private readonly List<FileContext> _files = [];

    /// <summary>Methods added to builtin and .NET types with <c>extend Int { … }</c>; user types keep theirs on the symbol.</summary>
    private readonly Dictionary<TypeSymbol, List<MethodSymbol>> _builtinMethods = [];

    /// <summary>
    /// Traits implemented by types C# can't make implement an interface: builtins, .NET types, and Option and Result (keyed
    /// by their definition, with traits written in terms of its type parameters).
    /// </summary>
    private readonly Dictionary<TypeSymbol, List<(TypeSymbol Trait, SourceText File)>> _externalConformances = [];

    /// <summary>The built-in <c>Option&lt;T&gt;</c> (<c>T?</c>) and <c>Result&lt;T, E&gt;</c>.</summary>
    private readonly EnumSymbol _option;
    private readonly EnumSymbol _result;

    /// <summary>The unwrapped values that <c>?.</c> chains currently being bound refer to.</summary>
    private readonly Stack<BoundExpression> _implicitReceivers = new();

    /// <summary>The object an initializer being bound is setting up, whose <c>init</c> properties can be set.</summary>
    private VariableSymbol? _initializing;

    /// <summary>The call an object initializer follows, while it's bound: the initializer checks its required members.</summary>
    private CallExpressionSyntax? _initializedCreation;

    private FileContext _file = null!;

    /// <summary>Where names, declarations and expression types are recorded for editor tooling, if anyone asked.</summary>
    private readonly SemanticModel? _semantic;
    private Scope _scope = null!;
    /// <summary>What `return` returns from: the current function or lambda.</summary>
    private ReturnContext? _return;

    /// <summary>Inside a finally block, control can't jump out (C# forbids it); loops opened inside are fine.</summary>
    private int _finallyLoopDepth = -1;

    /// <summary>
    /// Where <c>out let n</c> declares n, when not the current scope: while binding an if condition, the scope around
    /// the if (as in C#, where such variables outlive the if statement).
    /// </summary>
    private Scope? _outScope;

    /// <summary>
    /// The arguments of a call known to have returned true where its <c>out let</c> variables are used (an if or while
    /// condition, or <c>if !call(…) { return; }</c>), and the scope to declare them in. There, a
    /// <c>[MaybeNullWhen(false)]</c> variable such as TryGetValue's isn't optional.
    /// </summary>
    private (ImmutableArray<ExpressionSyntax> Arguments, Scope Scope)? _outsKnownTrue;

    /// <summary>While declarations are being bound: constraint checks to run once every conformance is known.</summary>
    private List<Action>? _deferredConstraintChecks;

    /// <summary>Trait properties classes may implement with fields, checked once their fields are bound.</summary>
    private readonly List<Action> _classPropertyConformances = [];

    /// <summary>True while binding a bound, a trait's parents or an extend's traits, where a trait with static methods may appear.</summary>
    private bool _bindingBound;

    /// <summary>
    /// The loops being bound, innermost last. Only the last <see cref="_loopDepth"/> are in reach: a lambda's or local
    /// function's body can't leave a loop around it.
    /// </summary>
    private readonly List<LoopFrame> _loops = [];

    /// <summary>The label after each labelled loop that `break label;` leaves from a loop inside it.</summary>
    private readonly Dictionary<Token, BoundLabel> _loopEnds = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether a value of <paramref name="type"/> holds a <paramref name="record"/> inline, as .NET lays structs out.</summary>
    private static bool HoldsInline(TypeSymbol type, RecordSymbol record, HashSet<RecordSymbol> seen) => type switch
    {
        _ when type.OriginalDefinition == record => true,
        TupleTypeSymbol tuple => tuple.ElementTypes.Any(e => HoldsInline(e, record, seen)),
        _ when type.IsOption || type.IsResult => type.TypeArguments.Any(a => HoldsInline(a, record, seen)),
        _ when type.OriginalDefinition is RecordSymbol { IsStruct: true } other && seen.Add(other) =>
            other.Fields.Any(f => HoldsInline(TypeSubstitution.FieldType(f, type), record, seen)),
        _ => false,
    };

    /// <summary>
    /// A loop being bound: its label, whether a `break` leaves it, and the labels that `break label;` and
    /// `continue label;` from a loop inside it jump to (C# has no labelled break or continue).
    /// </summary>
    private sealed class LoopFrame(Token? label)
    {
        public Token? Label { get; } = label;

        public bool Breaks { get; set; }

        public BoundLabel? BreakLabel { get; set; }

        public BoundLabel? ContinueLabel { get; set; }
    }

    /// <summary>
    /// <paramref name="Inferred"/> is set while binding a lambda whose return type isn't known yet: returned values
    /// are collected (not converted) so their common type can become the return type.
    /// </summary>
    /// <param name="IteratorElement">In an iterator, the type it yields; `return` isn't allowed there.</param>
    /// <param name="Constructor">In a class's constructor (not a lambda or local function in one): the class, whose `init` properties it can set.</param>
    private sealed record ReturnContext(
        TypeSymbol Type,
        string Name,
        List<TypeSymbol>? Inferred = null,
        bool IsAsync = false,
        TypeSymbol? IteratorElement = null,
        ClassSymbol? Constructor = null);
    private int _loopDepth;

    /// <summary>The types the program declares, for what looks them up by more than name (interpolation kinds).</summary>
    private IReadOnlyList<TypeSymbol> _programTypes = [];

    /// <summary>Everything about the file being bound: its namespace, private declarations and the scope chain its code sees.</summary>
    private sealed class FileContext(CompilationUnitSyntax unit, NamespaceSymbol @namespace)
    {
        public CompilationUnitSyntax Unit { get; } = unit;

        public SourceText Source => Unit.Source;

        public NamespaceSymbol Namespace { get; } = @namespace;

        public List<NamespaceSymbol> Usings { get; } = [];

        /// <summary>The file's private declarations: the head of its scope chain.</summary>
        public Scope Private { get; set; } = null!;

        /// <summary>
        /// Lookup chain, nearest first: private declarations → the namespace and each enclosing one →
        /// builtins → names imported by using directives → top-level namespaces (e.g. System).
        /// </summary>
        public Scope Scope => Private;
    }

    /// <summary>Resolution reached a dead end that has already been reported.</summary>
    private sealed class ErrorSymbol() : Symbol("?")
    {
        public static readonly ErrorSymbol Instance = new();
    }

    /// <summary>A name imported by more than one using directive.</summary>
    private sealed class AmbiguousSymbol(string name, IReadOnlyList<string> sources) : Symbol(name)
    {
        public IReadOnlyList<string> Sources { get; } = sources;
    }

    private Binder(DiagnosticBag diagnostics, SemanticModel? semantic, ClrTypeIndex clr)
    {
        _diagnostics = _programDiagnostics = diagnostics;
        _semantic = semantic;
        (_option, _result) = EnumSymbol.CreateBuiltins();

        _builtins = new Scope(parent: null);
        foreach (var type in TypeSymbol.Builtins)
            _builtins.TryDeclare(type);
        // `object` is a keyword for System.Object, as in C#.
        _builtins.TryDeclare("object", ClrTypeSymbol.For(typeof(object)));
        // What markup literals make (`<p>{name}</p>`): markup, as opposed to a string of text.
        _builtins.TryDeclare("Html", ClrTypeSymbol.For(typeof(Piper.Runtime.Html)));
        // What sql$"…" makes: SQL whose holes are parameters.
        _builtins.TryDeclare("Sql", ClrTypeSymbol.For(typeof(Piper.Runtime.Sql)));
        // What url$"…" makes: a URL whose holes are encoded for where they are.
        _builtins.TryDeclare("Url", ClrTypeSymbol.For(typeof(Piper.Runtime.Url)));
        // What shell$"…" makes: a program and its arguments, run without a shell.
        _builtins.TryDeclare("Shell", ClrTypeSymbol.For(typeof(Piper.Runtime.Shell)));
        // `[Transient]` on an error: worth trying again (see Piper.Runtime's PiperTransient), with no `using`.
        _builtins.TryDeclare("TransientAttribute", ClrTypeSymbol.For(typeof(Piper.Runtime.TransientAttribute)));
        foreach (var function in BuiltinFunctions.All)
            _builtins.TryDeclare(function);

        // Option and Result are part of the language: their variants can be used unqualified (Some(1), None, Ok(x), Err(e)).
        foreach (var @enum in new[] { _option, _result })
        {
            _builtins.TryDeclare(@enum);
            foreach (var variant in @enum.Variants)
                _builtins.TryDeclare(variant);
        }

        _globalNamespace = new NamespaceSymbol("", null, new Scope(null), clr);
    }

    /// <param name="clr">The .NET types the program can use (default: the platform's).</param>
    public static BoundProgram BindProgram(ImmutableArray<CompilationUnitSyntax> units, DiagnosticBag diagnostics, SemanticModel? semantic = null, ClrTypeIndex? clr = null) =>
        new Binder(diagnostics, semantic, clr ?? ClrTypeIndex.Platform).Bind(units);

    /// <param name="Traits">The traits it declares, bound in its type-parameter scope (`extend Box: Convert<T>`), with their syntax.</param>
    /// <param name="MemberScope">For a class's methods: where its instance methods are bound, seeing its fields by bare name.</param>
    private sealed record ExtendInfo(
        ExtendDeclarationSyntax Syntax, FileContext File, TypeSymbol Target, Scope TypeParameterScope, IReadOnlyList<(TypeSymbol Trait, TypeSyntax Syntax)> Traits,
        Scope? MemberScope = null, Scope? StaticScope = null);

    private sealed record FunctionInfo(FunctionSymbol Symbol, FunctionDeclarationSyntax Syntax, FileContext File, Scope SignatureScope);

    /// <summary>
    /// Records that <paramref name="name"/> refers to (or declares) <paramref name="symbol"/>, for editor tooling, and
    /// reports a use of an obsolete declaration.
    /// </summary>
    private void Record(Token name, Symbol? symbol, bool declaration = false)
    {
        if (symbol is null or ErrorSymbol || name.IsMissing)
            return;
        // A name a plugin wrote has its construct's span, but isn't there to hover, colour or rename.
        if (!name.IsGenerated)
            _semantic?.AddOccurrence(_file.Source, name.Span, symbol, declaration);
        // Nor is it the user's use of an obsolete declaration: an enum's generated Name, Values and Parse name every variant.
        if (!declaration && !name.IsGenerated)
            CheckObsolete(name, symbol);
    }

    /// <summary>Records <paramref name="symbol"/>'s declaration at <paramref name="name"/>, and returns it.</summary>
    private T Declared<T>(T symbol, Token name) where T : Symbol
    {
        Record(name, symbol, declaration: true);
        CheckReservedName(name);
        return symbol;
    }

    /// <summary>Words kept free for future keywords can't name anything, though they can still follow a dot (`json.type`).</summary>
    private void CheckReservedName(Token name)
    {
        if (!name.IsMissing && SyntaxFacts.ReservedWords.Contains(name.Text))
            _diagnostics.ReportReservedName(name.Span, name.Text);
    }

    private void InFile(FileContext file)
    {
        _file = file;
        _scope = file.Scope;
        _diagnostics.CurrentSource = file.Source;
    }

    private BoundProgram Bind(ImmutableArray<CompilationUnitSyntax> units)
    {
        units = PatchTypes.Expand(units);
        foreach (var unit in units)
            _files.Add(CreateFile(unit));
        foreach (var file in _files)
            BindUsings(file);

        var types = new List<TypeSymbol>();
        foreach (var file in _files)
            types.AddRange(DeclareTypes(file));
        _programTypes = types;
        foreach (var patch in types.OfType<RecordSymbol>().Where(r => r.Declaration.PatchOf is not null))
        {
            if (types.OfType<RecordSymbol>().FirstOrDefault(r => r.Declaration == patch.Declaration.PatchOf) is { } target)
                _patches[target] = patch;
        }

        // Type parameters (with their trait constraints) come next: everything below may mention them. All are declared
        // before any bound is bound, since a bound may name any generic type: `trait Comparable<T: Comparable<T>>`.
        _deferredConstraintChecks = [];
        var typeParameterSyntax = new List<(GenericTypeDefinition Definition, ImmutableArray<TypeParameterSyntax> Syntax, Scope Scope)>();
        foreach (var definition in types.OfType<GenericTypeDefinition>())
        {
            InFile(FileOf(definition));
            var (syntax, reserved) = definition switch
            {
                RecordSymbol r => (r.Declaration.TypeParameters, new HashSet<string> { r.Name }),
                ClassSymbol c => (c.Declaration.TypeParameters, new HashSet<string> { c.Name }),
                EnumSymbol e => (e.Declaration!.TypeParameters, [e.Name, .. e.Declaration.Variants.Select(v => v.Name.Text)]),
                TraitSymbol t => (t.Declaration.TypeParameters, new HashSet<string> { t.Name }),
                _ => throw new InvalidOperationException(),
            };
            var scope = new Scope(_file.Scope);
            definition.TypeParameters = DeclareTypeParameters(syntax, scope, reserved);
            typeParameterSyntax.Add((definition, syntax, scope));
        }
        // Aliases name types, generic ones included, so they come once types and their parameters are declared, and
        // before anything (bounds included) may use them.
        DeclareTypeAliases();
        var constants = DeclareConstants(types.OfType<ClassSymbol>());
        foreach (var (definition, syntax, scope) in typeParameterSyntax)
        {
            InFile(FileOf(definition));
            WithScope(scope, () => BindConstraints(definition.TypeParameters, syntax));
            if (definition is TraitSymbol trait)
                WithScope(scope, () => BindTraitParents(trait));
        }
        CheckInheritanceCycles(types.OfType<TraitSymbol>());

        // Conformances must be known before any generic type is instantiated, to check constraints.
        var extends = _files.SelectMany(BindExtendHeaders).ToList();
        extends.AddRange(_files.SelectMany(file => BindClassHeaders(file, types)));
        CheckClassCycles(types.OfType<ClassSymbol>());
        var deferred = _deferredConstraintChecks;
        _deferredConstraintChecks = null;
        deferred.ForEach(check => check());

        foreach (var type in types)
        {
            if (type is not NamedTypeDefinition definition)
                continue;
            InFile(FileOf(definition));
            WithScope(definition is ClassSymbol scoped ? ClassScope(scoped, _file) : TypeParameterScope(definition, _file), () =>
            {
                if (definition is RecordSymbol record)
                    record.Fields = BindFields(record.Declaration.Fields, record.Name);
                else if (definition is ClassSymbol @class)
                    BindClassParameters(@class);
                else
                    BindVariants((EnumSymbol)definition);
            });
        }

        // A record struct holds its fields inline, so it can't hold itself, directly or through an optional, a tuple or another record struct.
        foreach (var record in types.OfType<RecordSymbol>().Where(r => r.IsStruct))
        {
            if (record.Fields.FirstOrDefault(f => HoldsInline(f.Type, record, [])) is not { } field)
                continue;
            InFile(FileOf(record));
            _diagnostics.ReportRecursiveRecordStruct(record.Declaration.Name.Span, record.Name, field.Name);
        }

        var methods = new List<FunctionInfo>();
        foreach (var trait in types.OfType<TraitSymbol>())
            methods.AddRange(BindTraitMethods(trait));
        // `extend Trait` adds default methods to the trait, so they come before inheritance is checked.
        foreach (var extend in extends.Where(e => e.Target is TraitSymbol))
            methods.AddRange(BindExtendMethods(extend));
        CheckInheritedMethods([.. types.OfType<TraitSymbol>()]);
        // Inside a trait's methods, its instance methods and those it inherits are named bare (`Name()` is `this.Name()`).
        foreach (var trait in types.OfType<TraitSymbol>())
        {
            var instanceMethods = WithAncestors(trait.SelfType).SelectMany(t => t.TraitDefinition!.Methods).Where(m => !m.IsStatic && !m.IsHidden).ToList();
            foreach (var scope in trait.MemberScopes)
            {
                foreach (var method in instanceMethods)
                    scope.TryDeclare(method);
            }
        }
        foreach (var extend in extends.Where(e => e.Target is not TraitSymbol))
            methods.AddRange(BindExtendMethods(extend));
        methods.AddRange(BindNewtypeParsers(types));
        methods.AddRange(BindNewtypeMakers(types));
        CheckConformances(extends);

        var functions = new List<FunctionInfo>();
        foreach (var file in _files)
        {
            InFile(file);
            foreach (var declaration in file.Unit.Declarations.OfType<FunctionDeclarationSyntax>())
            {
                var info = BindFunctionSignature(declaration, file, file.Scope, containingType: null, thisType: null);
                if (!declaration.Name.IsMissing)
                    Declare(info.Symbol, declaration, file);
                functions.Add(info);
            }
        }

        BindConstants();

        // Field initializers can call functions, so classes' members come once every function is declared.
        BindClassMembers(types.OfType<ClassSymbol>());
        CheckClassMethods(types.OfType<ClassSymbol>());
        CheckPropertyConformances();
        foreach (var check in _classPropertyConformances)
            check();

        // Tests are functions no scope declares, so nothing can call them, marked for `piper test` to find.
        var tests = new List<(string Name, FunctionInfo Info, List<FunctionInfo> Generators, bool Simulate)>();
        var testNames = new HashSet<string>();
        foreach (var file in _files)
        {
            InFile(file);
            foreach (var test in file.Unit.Declarations.OfType<TestDeclarationSyntax>())
            {
                if (!testNames.Add(test.TestName))
                    _diagnostics.ReportDuplicateTest(test.Name.Span, test.TestName);
                var info = BindFunctionSignature(test.Function, file, file.Scope, containingType: null, thisType: null);
                info.Symbol.DeclaringFile = file.Source;
                info.Symbol.Namespace = file.Namespace;
                info.Symbol.Attributes =
                [
                    new BoundAttribute(ClrTypeSymbol.For(typeof(Piper.Runtime.PiperTestAttribute)), [new BoundLiteralExpression(test.TestName, TypeSymbol.String)],
                        [
                            .. test.Runs is { } runs ? [("Runs", (BoundExpression)new BoundLiteralExpression(runs, TypeSymbol.Int))] : Array.Empty<(string, BoundExpression)>(),
                            .. test.Simulate ? [("Simulate", (BoundExpression)new BoundLiteralExpression(true, TypeSymbol.Bool))] : Array.Empty<(string, BoundExpression)>(),
                        ]),
                ];
                var generators = new List<FunctionInfo>();
                foreach (var generator in test.Generators)
                {
                    // `x: T in 1..10` needs a T a range can give, said plainly rather than as PiperGen.Range's overloads.
                    var index = int.Parse(generator.Name.Text[(generator.Name.Text.LastIndexOf('_') + 1)..]);
                    var type = info.Symbol.Parameters[index].Type;
                    if (generator.ExpressionBody is CallExpressionSyntax { Callee: MemberAccessExpressionSyntax { Member.Text: "Range" or "RangeExclusive" } } &&
                        !type.IsIntegral && type != TypeSymbol.Char && type != TypeSymbol.Error)
                    {
                        _diagnostics.ReportTestRangeType(generator.Span, test.Function.Parameters[index].Name.Text, type);
                        continue;
                    }
                    var generatorInfo = BindFunctionSignature(generator, file, file.Scope, containingType: null, thisType: null);
                    generatorInfo.Symbol.DeclaringFile = file.Source;
                    generatorInfo.Symbol.Namespace = file.Namespace;
                    generators.Add(generatorInfo);
                }
                // `simulate(maxTime: 1h, …)`: a function giving the simulation's options, emitted beside the generators.
                if (test.SimulationOptions is { } options)
                {
                    var optionsInfo = BindFunctionSignature(options, file, file.Scope, containingType: null, thisType: null);
                    optionsInfo.Symbol.DeclaringFile = file.Source;
                    optionsInfo.Symbol.Namespace = file.Namespace;
                    generators.Add(optionsInfo);
                }
                tests.Add((test.TestName, info, generators, test.Simulate));
            }
        }

        BindAttributes(types, functions.Concat(methods));
        BindConstantAttributes(constants.Concat(types.OfType<NamedTypeDefinition>().SelectMany(c => c.Constants)));
        BindContracts(types, functions.Concat(methods));
        CheckExposure(types, functions, methods);

        // A function whose result has `_` is bound before its callers, which need the errors worked out from its body.
        var bodies = new Dictionary<FunctionInfo, BoundFunction?>();
        foreach (var info in OrderForInferredErrors([.. functions, .. methods]))
        {
            var bound = BindFunctionBody(info);
            ResolveInferredErrors(info.Symbol, bound, info.Syntax);
            bodies[info] = bound;
        }
        var boundFunctions = functions.Select(f => bodies[f]).OfType<BoundFunction>().ToImmutableArray();
        var boundMethods = methods.Select(m => bodies[m]).OfType<BoundFunction>().ToImmutableArray();
        var boundTests = tests.Select(t => (t.Name, Function: BindFunctionBody(t.Info), Generators: t.Generators.Select(BindFunctionBody).ToList(), t.Simulate))
            .Where(t => t.Function is not null && t.Generators.All(g => g is not null))
            .Select(t => new BoundTest(t.Name, t.Function!) { Generators = [.. t.Generators.Select(g => g!)], Simulate = t.Simulate })
            .ToImmutableArray();
        CheckSimulated(boundTests.Where(t => t.Simulate).Select(t => (t.Name, t.Function)), boundFunctions.Concat(boundMethods));
        CheckDeterministic(boundFunctions.Concat(boundMethods));

        var mains = functions.Select(f => f.Symbol).Where(f => f.Name == "Main").ToList();
        foreach (var extra in mains.Skip(1))
        {
            InFile(FileOf(extra));
            _diagnostics.ReportDuplicateMain(extra.Declaration!.Name.Span);
        }
        var main = mains.FirstOrDefault();
        // `fn Main()` or `fn Main(args: string[])` (the command-line arguments), maybe `async` (returning a plain Task).
        bool takesArguments = main?.Parameters is [{ Type: ClrTypeSymbol { IsArray: true, Rank: 1, TypeArguments: [var element] } }] && element == TypeSymbol.String;
        if (main is not null && ((main.Parameters.Length != 0 && !takesArguments) ||
                                 main.BodyReturnType != TypeSymbol.Unit || main.TypeParameters.Length != 0 || main.IteratorElementType is not null))
        {
            InFile(FileOf(main));
            _diagnostics.ReportInvalidMain(main.Declaration!.Name.Span);
        }

        CheckDataRaces([.. boundFunctions, .. boundMethods]);
        MarkGuardedFields(types, [.. boundFunctions, .. boundMethods]);
        CheckStaticFields(types);
        CheckUnobservedTasks([.. boundFunctions, .. boundMethods, .. boundTests.Select(t => t.Function)]);
        CheckUndisposedValues([.. boundFunctions, .. boundMethods, .. boundTests.Select(t => t.Function)]);
        CheckScopeEscapes([.. boundFunctions, .. boundMethods, .. boundTests.Select(t => t.Function)]);
        CheckRefStructs(types, [.. boundFunctions, .. boundMethods, .. boundTests.Select(t => t.Function)]);
        ContractFlow.Check(_diagnostics, [.. boundFunctions, .. boundMethods, .. boundTests.Select(t => t.Function)], _semantic);
        return new BoundProgram([.. units.Select(u => u.Source)], [.. _files.Select(f => f.Namespace)], [.. types], [_option, _result], boundFunctions, boundMethods, main)
        {
            ExternalConformances = [.. _externalConformances.SelectMany(e => e.Value.Select(c => new ExternalConformance(e.Key, c.Trait, c.File)))],
            Tests = boundTests,
            Constants = constants,
            IsA = Implements,
        };
    }

    private FileContext FileOf(Symbol symbol) => _files.First(f => f.Source == symbol.DeclaringFile);

    // Files, namespaces and using directives

    private FileContext CreateFile(CompilationUnitSyntax unit)
    {
        var @namespace = _globalNamespace;
        if (unit.Namespace is { Name: { IsMissing: false } name })
        {
            foreach (var part in name.Parts)
            {
                @namespace = @namespace.GetOrAddChild(part.Text, () => new Scope(null));
                @namespace.IsDeclaredInPiper = true;
            }
        }

        var file = new FileContext(unit, @namespace);

        // Build the chain from the far end: top-level namespaces ← usings ← builtins ← namespaces ← private.
        var roots = Scope.WithFallback(null, name => _globalNamespace.LookupMember(name, _option, NewMembers) as NamespaceSymbol);
        var imports = Scope.WithFallback(roots, name => LookupImported(file, name));
        Scope chain = Scope.View(_builtins, imports);
        var enclosing = new List<NamespaceSymbol>();
        for (var ns = @namespace; ns is not null; ns = ns.Parent)
            enclosing.Add(ns);
        for (int i = enclosing.Count - 1; i >= 0; i--)
            chain = Scope.View(enclosing[i].Members, chain);
        file.Private = new Scope(chain);
        return file;
    }

    private static Scope NewMembers() => new(null);

    private void BindUsings(FileContext file)
    {
        InFile(file);
        foreach (var directive in file.Unit.Usings)
        {
            if (directive.Name.IsMissing)
                continue;
            if (ResolveNamespace(directive.Name.Parts) is { } @namespace)
                file.Usings.Add(@namespace);
            else
                _diagnostics.ReportUnknownNamespace(directive.Name.Span, directive.Name.Text);
        }
    }

    private NamespaceSymbol? ResolveNamespace(ImmutableArray<Token> parts)
    {
        var current = _globalNamespace;
        foreach (var part in parts)
        {
            if (current.LookupMember(part.Text, _option, NewMembers) is not NamespaceSymbol next)
                return null;
            current = next;
        }
        return current;
    }

    /// <summary>A name imported into <paramref name="file"/> by its using directives (types and functions, not namespaces).</summary>
    private Symbol? LookupImported(FileContext file, string name)
    {
        var found = new List<(Symbol Symbol, NamespaceSymbol From)>();
        foreach (var @namespace in file.Usings)
        {
            var symbol = @namespace.LookupMember(name, _option, NewMembers);
            if (symbol is null or NamespaceSymbol || found.Any(f => ReferenceEquals(f.Symbol, symbol)))
                continue;
            found.Add((symbol, @namespace));
        }

        return found.Count switch
        {
            0 => ImplicitRuntimeNames.Contains(name) ? RuntimeNamespace()?.LookupMember(name, _option, NewMembers) : null,
            1 => found[0].Symbol,
            _ => new AmbiguousSymbol(name, [.. found.Select(f => f.From.FullName)]),
        };
    }

    /// <summary>
    /// Piper.Runtime's names a program uses without `using Piper.Runtime;`: <c>PiperGen</c> and <c>PiperGen&lt;T&gt;</c>, for
    /// property tests' generators, <c>PiperSimulation</c>, for simulated ones, and <c>TaskScope</c>, for structured
    /// concurrency. Only these, so the rest of Piper.Runtime (the compiler's helpers) stays out of sight.
    /// </summary>
    private static readonly HashSet<string> ImplicitRuntimeNames = ["PiperGen", "PiperSimulation", "TaskScope"];

    private NamespaceSymbol? RuntimeNamespace() =>
        _globalNamespace.LookupMember("Piper", _option, NewMembers) is NamespaceSymbol piper &&
        piper.LookupMember("Runtime", _option, NewMembers) is NamespaceSymbol runtime
            ? runtime
            : null;

    /// <summary>A member of <paramref name="namespace"/>, including this file's private declarations if it's the file's own namespace.</summary>
    private Symbol? MemberOf(NamespaceSymbol @namespace, string name)
    {
        if (@namespace == _file.Namespace && _file.Private.LookupLocal(name) is { } own)
            return own;
        return @namespace.LookupMember(name, _option, NewMembers);
    }

    /// <summary>Declares a top-level symbol in its file's namespace, or in the file's private scope.</summary>
    private void Declare(Symbol symbol, DeclarationSyntax declaration, FileContext file)
    {
        symbol.DeclaringFile = file.Source;
        symbol.Namespace = file.Namespace;
        symbol.IsPrivate = declaration.Private is not null;
        symbol.IsExported = declaration.Public is not null && declaration.Private is null;
        if (declaration is { Public: { } @public, Private: not null })
            _diagnostics.ReportConflictingVisibility(@public.Span, declaration.Name.Text);
        symbol.Documentation ??= declaration.Documentation;
        if (_semantic is not null && !declaration.Name.IsMissing)
            _semantic.AddOccurrence(file.Source, declaration.Name.Span, symbol, isDeclaration: true);
        CheckReservedName(declaration.Name);

        var name = symbol.Name;
        bool clash = file.Private.LookupLocal(name) is not null || file.Namespace.Members.LookupLocal(name) is not null;
        var scope = symbol.IsPrivate ? file.Private : file.Namespace.Members;
        if (clash || !scope.TryDeclare(symbol))
            _diagnostics.ReportDuplicateDeclaration(declaration.Name.Span, name);
    }

    /// <summary>For an undefined name: a private declaration elsewhere explains it better than "does not exist".</summary>
    private bool ReportIfPrivateElsewhere(Token name)
    {
        var owner = _files.FirstOrDefault(f => f != _file && f.Private.LookupLocal(name.Text) is not null);
        if (owner is null)
            return false;
        _diagnostics.ReportPrivateDeclaration(name.Span, name.Text, owner.Source.FileName);
        return true;
    }

    private void ReportAmbiguous(Token name, AmbiguousSymbol ambiguous) =>
        _diagnostics.ReportAmbiguousImport(name.Span, name.Text, ambiguous.Sources);

    private List<TypeSymbol> DeclareTypes(FileContext file)
    {
        InFile(file);
        var types = new List<TypeSymbol>();
        foreach (var declaration in file.Unit.Declarations)
        {
            TypeSymbol? type = declaration switch
            {
                RecordDeclarationSyntax record => new RecordSymbol(record),
                ClassDeclarationSyntax @class => new ClassSymbol(@class),
                EnumDeclarationSyntax @enum => new EnumSymbol(@enum),
                TraitDeclarationSyntax trait => new TraitSymbol(trait),
                _ => null,
            };
            if (type is null || declaration.Name.IsMissing)
                continue;

            if (type.Name is "Option" or "Result")
            {
                _diagnostics.ReportBuiltinTypeRedeclared(declaration.Name.Span, type.Name);
                continue;
            }

            Declare(type, declaration, file);
            types.Add(type);
        }
        return types;
    }

    private void WithScope(Scope scope, Action action)
    {
        var outer = _scope;
        _scope = scope;
        try
        {
            action();
        }
        finally
        {
            _scope = outer;
        }
    }

    /// <summary>A scope inside <paramref name="file"/> in which <paramref name="target"/>'s type parameters are visible.</summary>
    private static Scope TypeParameterScope(TypeSymbol target, FileContext file)
    {
        var scope = new Scope(file.Scope);
        if (target is GenericTypeDefinition definition)
        {
            foreach (var parameter in definition.TypeParameters)
                scope.TryDeclare(parameter);
        }
        return scope;
    }

    /// <summary>Declares type parameters in <paramref name="scope"/> and binds their trait constraints.</summary>
    private ImmutableArray<TypeParameterSymbol> BindTypeParameters(
        ImmutableArray<TypeParameterSyntax> syntax,
        Scope scope,
        IReadOnlySet<string> reservedNames)
    {
        var parameters = DeclareTypeParameters(syntax, scope, reservedNames);
        WithScope(scope, () => BindConstraints(parameters, syntax));
        return parameters;
    }

    /// <summary>Declares type parameters in <paramref name="scope"/>, without their bounds.</summary>
    private ImmutableArray<TypeParameterSymbol> DeclareTypeParameters(
        ImmutableArray<TypeParameterSyntax> syntax,
        Scope scope,
        IReadOnlySet<string> reservedNames)
    {
        var parameters = ImmutableArray.CreateBuilder<TypeParameterSymbol>();
        foreach (var parameterSyntax in syntax)
        {
            var name = parameterSyntax.Name;
            var parameter = Declared(new TypeParameterSymbol(name.IsMissing ? "?" : name.Text), name);
            if (!name.IsMissing && (reservedNames.Contains(name.Text) || !scope.TryDeclare(parameter)))
                _diagnostics.ReportDuplicateDeclaration(name.Span, name.Text);

            parameters.Add(parameter);
        }
        return parameters.ToImmutable();
    }

    /// <summary><c>trait Greeter: Named</c>: the parents, bound where the trait's type parameters are in scope.</summary>
    private void BindTraitParents(TraitSymbol trait)
    {
        var parents = new List<TypeSymbol>();
        foreach (var parentSyntax in trait.Declaration.Parents)
        {
            var parent = BindBound(parentSyntax);
            if (!parent.IsTrait)
            {
                if (parent != TypeSymbol.Error)
                    _diagnostics.ReportNotATrait(parentSyntax.Span, parent.Name);
            }
            else if (parents.Any(p => p.TraitDefinition == parent.TraitDefinition))
            {
                _diagnostics.ReportDuplicateDeclaration(parentSyntax.Span, parent.Name);
            }
            else
            {
                parents.Add(parent);
            }
        }
        trait.Parents = [.. parents];
    }

    /// <summary>A trait can't inherit from itself, directly or through others; such a trait's parents are dropped.</summary>
    private void CheckInheritanceCycles(IEnumerable<TraitSymbol> traits)
    {
        foreach (var trait in traits)
        {
            var seen = new HashSet<TraitSymbol>();
            var pending = new Stack<TraitSymbol>(trait.Parents.Select(p => p.TraitDefinition!));
            while (pending.TryPop(out var next))
            {
                if (next == trait)
                {
                    InFile(FileOf(trait));
                    _diagnostics.ReportTraitInheritsItself(trait.Declaration.Name.Span, trait.Name);
                    trait.Parents = [];
                    break;
                }
                if (seen.Add(next))
                {
                    foreach (var parent in next.Parents)
                        pending.Push(parent.TraitDefinition!);
                }
            }
        }
    }

    /// <summary>Binds each type parameter's bounds, in a scope where all of them are declared (`T: Comparable<T>`).</summary>
    private void BindConstraints(IReadOnlyList<TypeParameterSymbol> parameters, ImmutableArray<TypeParameterSyntax> syntax)
    {
        // A bound such as `Comparable<T>` is checked against Comparable's own bound, which needs T's bounds: wait for them.
        bool deferring = _deferredConstraintChecks is null;
        if (deferring)
            _deferredConstraintChecks = [];
        for (int i = 0; i < parameters.Count; i++)
        {
            var constraints = ImmutableArray.CreateBuilder<TypeSymbol>();
            foreach (var constraint in syntax[i].Constraints)
            {
                var type = BindBound(constraint);
                if (IsInterfaceType(type))
                    constraints.Add(type);
                else if (type != TypeSymbol.Error)
                    _diagnostics.ReportNotATrait(constraint.Span, type.Name);
            }
            parameters[i].Constraints = constraints.ToImmutable();
        }
        if (deferring)
        {
            var deferred = _deferredConstraintChecks!;
            _deferredConstraintChecks = null;
            deferred.ForEach(check => check());
        }
    }

    /// <summary>Binds fields of a record or variant named <paramref name="owner"/> in the current (type-parameter) scope.</summary>
    /// <summary>
    /// A parameter's or field's `= value`, which must be a constant C# allows as a default (a literal, a .NET constant
    /// or enum member, an operator on those) or `null` for an optional. Parameters with defaults come last, as in C#.
    /// </summary>
    /// <param name="forbiddenIn">What can't have defaults here (operators), or null.</param>
    /// <param name="isVariant">It's an enum variant's field, whose optional can only be null.</param>
    private ParameterDefault? BindDefault(ParameterSyntax syntax, TypeSymbol type, ref bool sawDefault, string? forbiddenIn, bool isVariant = false)
    {
        if (syntax.Default is not { } defaultSyntax)
        {
            // A `params` parameter can follow those with defaults, as in C#: left out, it's empty.
            if (sawDefault && !syntax.Name.IsMissing && syntax.Params is null)
                _diagnostics.ReportInvalidDefault(syntax.Name.Span, $"'{syntax.Name.Text}' needs a default value too: parameters with defaults must come last.");
            return null;
        }
        sawDefault = true;
        var value = Convert(RequireValue(BindExpression(defaultSyntax, type), defaultSyntax.Span), type, defaultSyntax.Span);
        if (forbiddenIn is not null)
        {
            _diagnostics.ReportInvalidDefault(defaultSyntax.Span, $"{forbiddenIn} can't have default parameter values.");
            return null;
        }
        if (value.Type == TypeSymbol.Error)
            return null;
        var @default = new ParameterDefault(value, _file.Source.ToString(defaultSyntax.Span));
        if (value is BoundVariantCreationExpression { Variant.Name: "None", Arguments.IsEmpty: true })
            return @default;
        if (@default.Some is not null && isVariant)
        {
            _diagnostics.ReportInvalidDefault(defaultSyntax.Span, "An enum variant's optional field can only have 'null' as its default.");
            return @default;
        }
        if (!IsAttributeConstant(@default.Some ?? value))
        {
            _diagnostics.ReportInvalidDefault(defaultSyntax.Span, "A default value must be a constant (a literal, or a .NET constant or enum member), or null for an optional.");
            return null;
        }
        // C# keeps a constant only of these types, whatever it converts to; calls may still leave it out, so that's all that's reported.
        var kept = @default.Some?.Type ?? type;
        if (type != TypeSymbol.Error && ClrTypes.ToClr(kept) is var clr && clr != typeof(string) && clr != typeof(decimal) &&
            clr is not ({ IsPrimitive: true } or { IsEnum: true }))
        {
            var written = _file.Source.ToString(syntax.Type.Span).TrimEnd('?');
            _diagnostics.ReportInvalidDefault(defaultSyntax.Span, $"The type '{written}' can't have a default value, as .NET keeps only a number, bool, char, string or enum member. Write '{syntax.Name.Text}: {written}? = null', and give the value with '??' where it's used.");
        }
        return @default;
    }

    private ImmutableArray<FieldSymbol> BindFields(ImmutableArray<ParameterSyntax> syntax, string owner, bool isVariant = false)
    {
        bool sawDefault = false;
        var fields = ImmutableArray.CreateBuilder<FieldSymbol>();
        var names = new HashSet<string>();
        foreach (var field in syntax)
        {
            var type = BindValueType(field.Type, "field");
            if (field.Name.IsMissing)
                continue;

            if (!names.Add(field.Name.Text))
                _diagnostics.ReportDuplicateDeclaration(field.Name.Span, field.Name.Text);
            else if (field.Name.Text == owner)
                _diagnostics.ReportFieldNamedAsRecord(field.Name.Span, owner);
            else if (ReservedMemberNames.Contains(field.Name.Text))
                _diagnostics.ReportReservedMemberName(field.Name.Span, field.Name.Text);
            else
                fields.Add(Declared(new FieldSymbol(field.Name.Text, type) { Documentation = field.Documentation, Default = BindDefault(field, type, ref sawDefault, null, isVariant) }, field.Name));
        }
        return fields.ToImmutable();
    }

    private void BindVariants(EnumSymbol @enum)
    {
        var declaration = @enum.Declaration!;
        if (declaration.Variants.IsEmpty)
            _diagnostics.ReportEmptyEnum(declaration.Name.Span, @enum.Name);

        var variants = ImmutableArray.CreateBuilder<VariantSymbol>();
        var names = new HashSet<string>();
        foreach (var syntax in declaration.Variants)
        {
            var name = syntax.Name;
            if (name.IsMissing)
                continue;

            if (!names.Add(name.Text))
                _diagnostics.ReportDuplicateDeclaration(name.Span, name.Text);
            else if (name.Text == @enum.Name)
                _diagnostics.ReportVariantNamedAsEnum(name.Span, @enum.Name);
            else if (ReservedMemberNames.Contains(name.Text))
                _diagnostics.ReportReservedMemberName(name.Span, name.Text);
            else
                variants.Add(Declared(new VariantSymbol(name.Text, @enum)
                {
                    Fields = BindFields(syntax.Fields, name.Text, isVariant: true),
                    Documentation = syntax.Documentation,
                    Text = syntax.Text?.Value as string,
                }, name));
        }
        @enum.Variants = variants.ToImmutable();
        CheckStringEnum(declaration);
    }

    /// <summary>
    /// A string enum, <c>enum Swap { InnerHtml = "innerHTML", None = "none" }</c>: every variant has its text, none has
    /// fields, the enum isn't generic, and no two variants share a text, as each text must name one variant.
    /// </summary>
    private void CheckStringEnum(EnumDeclarationSyntax declaration)
    {
        var withText = declaration.Variants.Where(v => v.Text is not null).ToList();
        if (withText.Count == 0)
            return;
        foreach (var variant in declaration.Variants.Where(v => !v.Name.IsMissing))
        {
            if (variant.Text is null)
                _diagnostics.ReportStringEnum(variant.Name.Span, $"'{variant.Name.Text}' needs its text, as the enum's other variants have theirs: {variant.Name.Text} = \"…\".");
            else if (!variant.Fields.IsEmpty)
                _diagnostics.ReportStringEnum(variant.Text.Span, $"'{variant.Name.Text}' has fields, so it can't be a string; a string enum's variants have none.");
        }
        if (!declaration.TypeParameters.IsEmpty)
            _diagnostics.ReportStringEnum(declaration.Name.Span, $"A string enum can't be generic, as its variants have no fields to use the type parameters.");
        foreach (var repeat in withText.GroupBy(v => v.Text!.Value as string).Where(g => g.Count() > 1).SelectMany(g => g.Skip(1)))
            _diagnostics.ReportStringEnum(repeat.Text!.Span, $"Another variant already has the text \"{repeat.Text.Value}\", so it couldn't be told apart in JSON or parsing.");
        foreach (var empty in withText.Where(v => v.Text!.Value is ""))
            _diagnostics.ReportStringEnum(empty.Text!.Span, "A variant's text can't be empty.");
    }

    // Traits and extend blocks

    /// <summary>Resolves each extend block's target type and records the traits it implements.</summary>
    private List<ExtendInfo> BindExtendHeaders(FileContext file)
    {
        InFile(file);
        var extends = new List<ExtendInfo>();
        foreach (var syntax in file.Unit.Declarations.OfType<ExtendDeclarationSyntax>())
        {
            var targetSyntax = (NamedTypeSyntax)syntax.Target;
            if (syntax.Name.IsMissing)
                continue;

            if (syntax.Private is { } @private)
                _diagnostics.ReportInvalidExtendTarget(@private.Span, "'private' applies to the methods in an extend block, not the block itself.");

            var symbol = ResolveTypeName(targetSyntax);
            // `public extend int { … }` exports what it adds to a type Piper doesn't declare; a Piper type's extend
            // methods are members of the type, so as visible as it is.
            if (syntax.Public is { } @public && symbol is GenericTypeDefinition and not NamedTypeDefinition { IsRuntimeType: true })
                _diagnostics.ReportInvalidExtendTarget(@public.Span,
                    $"'{symbol.Name}' is declared in Piper, so what this block adds is as visible as it is; make '{symbol.Name}' public instead.");
            TypeSymbol? target = symbol switch
            {
                NamedTypeDefinition definition => definition,
                TraitSymbol trait => trait,
                TypeSymbol builtin when ClrTypes.BuiltinTypes.ContainsKey(builtin) => builtin,
                ClrTypeSymbol { IsGenericDefinition: false } clr when !clr.Type.IsGenericType => clr,
                _ => null,
            };

            if (target is null)
            {
                if (symbol is TypeSymbol or ClrTypeGroupSymbol)
                    _diagnostics.ReportInvalidExtendTarget(targetSyntax.Span, $"'{symbol.Name}' cannot be extended.");
                else if (symbol is null && !ReportIfPrivateElsewhere(syntax.Name))
                    _diagnostics.ReportUndefinedType(syntax.Name.Span, syntax.Name.Text);
                continue;
            }

            if (!targetSyntax.TypeArguments.IsEmpty)
            {
                _diagnostics.ReportInvalidExtendTarget(targetSyntax.Span,
                    $"Write 'extend {target.Name}' without type arguments; its type parameters are in scope inside the block.");
            }

            var typeParameterScope = TypeParameterScope(target, file);
            var traits = new List<(TypeSymbol Trait, TypeSyntax Syntax)>();
            foreach (var traitSyntax in syntax.Traits)
            {
                if (target is TraitSymbol)
                {
                    _diagnostics.ReportInvalidExtendTarget(traitSyntax.Span,
                        $"A trait can't implement traits with extend; inherit them in its declaration ('trait {target.Name}: Parent').");
                    break;
                }
                var type = TypeSymbol.Error;
                WithScope(typeParameterScope, () => type = BindBound(traitSyntax));
                if (!IsInterfaceType(type))
                {
                    if (type != TypeSymbol.Error)
                        _diagnostics.ReportNotATrait(traitSyntax.Span, type.Name);
                    continue;
                }

                // Builtin, .NET and runtime types implement traits through a generated box (see PiperTraits), which can't
                // stand in for them where .NET expects one of its own interfaces.
                bool external = IsExternalTarget(target);
                if (external && !type.IsTrait)
                {
                    _diagnostics.ReportInvalidExtendTarget(traitSyntax.Span,
                        $"'{target.Name}' is a builtin, runtime or .NET type, so it can implement Piper traits but not .NET interfaces such as '{type}'.");
                    continue;
                }

                // Methods can't be overloaded, so a type can't have the methods of two instantiations of one trait.
                // That includes inherited traits: Ordered<int> brings Equatable<int>, which rules out Equatable<string>.
                var declared = traits.Select(t => t.Trait).Concat(DeclaredTraits(target)).ToList();
                var implemented = declared.SelectMany(WithAncestors).ToList();
                var conflict = WithAncestors(type)
                    .SelectMany(added => implemented.Where(e => e.OriginalDefinition == added.OriginalDefinition && e != added).Select(e => (e, added)))
                    .FirstOrDefault();
                if (declared.Contains(type))
                    _diagnostics.ReportDuplicateDeclaration(traitSyntax.Span, type.Name);
                else if (conflict.e is not null)
                    _diagnostics.ReportTraitImplementedTwice(traitSyntax.Span, target, conflict.e, conflict.added);
                else
                    traits.Add((type, traitSyntax));
            }

            if (IsExternalTarget(target))
            {
                if (traits.Count > 0)
                {
                    var list = _externalConformances.TryGetValue(target, out var existing) ? existing : _externalConformances[target] = [];
                    list.AddRange(traits.Select(t => (t.Trait, file.Source)));
                }
            }
            else if (target is NamedTypeDefinition named)
                named.Conformances = [.. named.Conformances, .. traits.Select(t => (t.Trait, (SourceText?)file.Source))];

            DeclareExtendConstants(syntax, target, file, typeParameterScope);
            extends.Add(new ExtendInfo(syntax, file, target, typeParameterScope, traits));
        }
        return extends;
    }

    /// <summary>A builtin, .NET or runtime (Option, Result) type: one whose C# declaration Piper doesn't write.</summary>
    private static bool IsExternalTarget(TypeSymbol target) => target is not NamedTypeDefinition { IsRuntimeType: false } && !target.IsTrait;

    /// <summary>The traits an `extend` has declared <paramref name="target"/> implements so far (not those they inherit).</summary>
    private IEnumerable<TypeSymbol> DeclaredTraits(TypeSymbol target) =>
        _externalConformances.TryGetValue(target, out var external)
            ? external.Select(c => c.Trait)
            : (target as NamedTypeDefinition)?.Traits ?? [];

    /// <summary>Each record named in a <c>Patch&lt;…&gt;</c>, with the record written for that (see <see cref="PatchTypes"/>).</summary>
    private readonly Dictionary<RecordSymbol, RecordSymbol> _patches = [];

    /// <summary><c>Patch&lt;Issue&gt;</c>: the record written for Issue's patches.</summary>
    private TypeSymbol PatchOf(TypeSymbol target, TextSpan span)
    {
        if (target == TypeSymbol.Error)
            return TypeSymbol.Error;
        if (target is RecordSymbol record && _patches.TryGetValue(record, out var patch))
            return patch;
        _diagnostics.ReportNotPatchable(span, target);
        return TypeSymbol.Error;
    }

    /// <summary>Trait methods without a body, which have no body to bind but may have <c>requires</c> clauses.</summary>
    private readonly List<FunctionInfo> _requiredTraitMethods = [];

    private IEnumerable<FunctionInfo> BindTraitMethods(TraitSymbol trait)
    {
        var file = FileOf(trait);
        InFile(file);
        var infos = new List<FunctionInfo>();
        var methods = ImmutableArray.CreateBuilder<MethodSymbol>();
        var names = new HashSet<string>();
        foreach (var syntax in trait.Declaration.Methods)
        {
            if (syntax.Private is { } @private)
                _diagnostics.ReportInvalidTraitMethod(@private.Span, $"Trait method '{syntax.Name.Text}' cannot be private.");

            var memberScope = new Scope(TypeParameterScope(trait, file));
            trait.MemberScopes.Add(memberScope);
            var info = BindFunctionSignature(syntax, file, memberScope, trait, trait.SelfType);
            var method = (MethodSymbol)info.Symbol;
            if (syntax.Name.IsMissing)
                continue;
            if (syntax.IsTraitConstant)
                CheckTraitConstant(syntax, method);
            if (syntax.Operator is not null)
            {
                _diagnostics.ReportInvalidOperator(syntax.Name.Span, "Operators can only be declared for records and enums declared in Piper, not traits.");
                continue;
            }
            if (!names.Add(method.Name) || ReservedMemberNames.Contains(method.Name))
            {
                ReportMemberClash(syntax.Name);
                continue;
            }

            methods.Add(method);
            if (syntax.HasBody)
                infos.Add(info);
            else
                _requiredTraitMethods.Add(info);
        }
        trait.Methods = methods.ToImmutable();
        return infos;
    }

    /// <summary>
    /// Separates each trait's overrides from its own methods. A method with an inherited name must override it: have a
    /// body and the same signature (not be static). Two parents can't both supply a method, since a call through the
    /// trait would be ambiguous, and an inherited method overridden in two unrelated parents must be overridden again.
    /// </summary>
    private void CheckInheritedMethods(IReadOnlyList<TraitSymbol> traits)
    {
        // First decide which methods are overrides, everywhere, so each trait's Methods hold only its new declarations.
        var overrides = traits.ToDictionary(t => t, t => t.Methods
            .Where(m => WithAncestors(t.SelfType).Skip(1).Any(a => a.TraitDefinition!.Methods.Any(p => p.Name == m.Name)))
            .ToList());
        foreach (var trait in traits)
            trait.Methods = [.. trait.Methods.Except(overrides[trait])];

        foreach (var trait in traits)
        {
            InFile(FileOf(trait));
            var inherited = new Dictionary<string, (MethodSymbol Method, TypeSymbol Parent)>();
            foreach (var ancestor in WithAncestors(trait.SelfType).Skip(1))
            {
                foreach (var method in ancestor.TraitDefinition!.Methods)
                {
                    if (inherited.TryGetValue(method.Name, out var first) && first.Parent.TraitDefinition != ancestor.TraitDefinition)
                        _diagnostics.ReportTraitMethodInheritedTwice(trait.Declaration.Name.Span, method.Name, first.Parent, ancestor);
                    inherited.TryAdd(method.Name, (method, ancestor));
                }
            }

            var valid = ImmutableArray.CreateBuilder<MethodSymbol>();
            foreach (var method in overrides[trait])
            {
                var (parentMethod, parent) = inherited[method.Name];
                var name = method.Declaration!.Name.Span;
                var map = TypeSubstitution.MapFor(parent);
                if (!method.Declaration.HasBody)
                    _diagnostics.ReportTraitMethodRedeclared(name, method.Name, parent);
                else if (method.IsStatic || parentMethod.IsStatic)
                    _diagnostics.ReportInvalidTraitMethod(name, $"Static method '{method.Name}' can't be overridden in a trait.");
                else if (!SignaturesMatch(method, parentMethod, map))
                    _diagnostics.ReportTraitSignatureMismatch(name, method.Name, parent, Signature(parentMethod, map));
                else
                {
                    method.Overrides = (parentMethod, parent);
                    valid.Add(method);
                }
            }
            trait.Overrides = valid.ToImmutable();
        }

        foreach (var trait in traits)
        {
            InFile(FileOf(trait));
            var ancestors = WithAncestors(trait.SelfType).ToList();
            foreach (var method in ancestors.Skip(1).SelectMany(a => a.TraitDefinition!.Methods).Distinct())
            {
                if (MostSpecificOverriders(ancestors, method) is [var first, var second, ..])
                    _diagnostics.ReportAmbiguousTraitOverride(trait.Declaration.Name.Span, method.Name, first, second, "in this trait");
            }
        }
    }

    /// <summary>
    /// Of <paramref name="traits"/>, those that override <paramref name="method"/> and don't inherit another that does.
    /// More than one means C# finds no most specific implementation.
    /// </summary>
    private List<TypeSymbol> MostSpecificOverriders(IReadOnlyList<TypeSymbol> traits, MethodSymbol method)
    {
        var overriders = traits.Where(t => t.TraitDefinition?.Overrides.Any(o => o.Overrides!.Value.Method == method) == true).ToList();
        return overriders
            .Where(t => !overriders.Any(other => other != t && WithAncestors(other).Skip(1).Any(a => a.TraitDefinition == t.TraitDefinition)))
            .ToList();
    }

    private IEnumerable<FunctionInfo> BindExtendMethods(ExtendInfo extend)
    {
        InFile(extend.File);
        var target = extend.Target;
        var thisType = target is GenericTypeDefinition definition ? definition.SelfType : target;
        var infos = new List<FunctionInfo>();
        foreach (var syntax in extend.Syntax.Methods.Concat(TraitConstantGetters(extend).ToList()))
        {
            // A class's instance methods see its fields and constructor parameters by bare name, and a trait's methods its
            // other methods.
            var outer = (syntax.Static is null ? extend.MemberScope : extend.StaticScope) ?? extend.TypeParameterScope;
            if (target is TraitSymbol extended)
            {
                outer = new Scope(outer);
                extended.MemberScopes.Add(outer);
            }
            var info = BindFunctionSignature(syntax, extend.File, outer, target, thisType);
            var method = (MethodSymbol)info.Symbol;
            method.IsExported = extend.Syntax.Public is not null && syntax.Private is null && IsExternalTarget(target);
            // A class's bodiless methods are checked with its other methods; nothing else may lack a body.
            if (!syntax.HasBody && target is not ClassSymbol)
                _diagnostics.ReportMissingBody(syntax.Name.Span, syntax.Name.Text);
            if (target is not ClassSymbol && syntax.Modifier is { } modifier && !OverridesToString(target, method))
            {
                _diagnostics.ReportInvalidOverride(modifier.Span, $"'{modifier.Text}' applies to a class's methods, and to a record's or enum's 'ToString'.");
                continue;
            }
            if (OverridesToString(target, method) && (method.IsStatic || !method.Parameters.IsEmpty || !method.TypeParameters.IsEmpty || method.ReturnType != TypeSymbol.String))
                _diagnostics.ReportInvalidOverride(syntax.Name.Span, "'ToString' must be 'override fn ToString() => string'.");
            if (target is TraitSymbol && syntax.Static is { } @static)
            {
                // A static method would make the trait usable only as a bound, which belongs in its declaration.
                _diagnostics.ReportInvalidTraitMethod(@static.Span, $"'extend {target.Name}' can only add instance methods; declare static method '{syntax.Name.Text}' in the trait.");
                continue;
            }
            if (target is TraitSymbol && syntax.Private is { } @private)
            {
                _diagnostics.ReportInvalidTraitMethod(@private.Span, $"Trait method '{syntax.Name.Text}' cannot be private.");
                continue;
            }
            if (syntax.Operator is not null)
            {
                if (RegisterOperator(target, method, syntax) && syntax.HasBody)
                    infos.Add(info);
                continue;
            }
            if (syntax.Name.IsMissing || !RegisterMethod(target, method, syntax.Name))
                continue;
            if (syntax.HasBody)
                infos.Add(info);
        }
        return infos;
    }

    /// <summary>
    /// <c>override fn ToString() => string</c> in an extend block for a record or (non-builtin) enum, replacing the one
    /// C# generates.
    /// </summary>
    private static bool OverridesToString(TypeSymbol target, MethodSymbol method) =>
        method.IsOverride && method.Name == "ToString" && target is RecordSymbol or EnumSymbol { BuiltinKind: BuiltinEnumKind.None };

    /// <summary>Adds an extend method to its type, rejecting names that clash with existing members.</summary>
    private bool RegisterMethod(TypeSymbol target, MethodSymbol method, Token name)
    {
        // The emitted Option/Result structs also have IsSome/IsOk/Value/Error members.
        bool reservedOnBuiltin = target is EnumSymbol { BuiltinKind: not BuiltinEnumKind.None } &&
                                 method.Name is "IsSome" or "IsOk" or "Value" or "Error";
        // A class can override object's virtual methods (`override fn ToString() => string`), which records generate.
        bool overridesObject = (target is ClassSymbol && method.IsOverride && method.Name is "ToString" or "Equals" or "GetHashCode") ||
                               OverridesToString(target, method);
        if (method.Name == "ToString" && !overridesObject && target is RecordSymbol or EnumSymbol { BuiltinKind: BuiltinEnumKind.None })
        {
            _diagnostics.ReportInvalidOverride(name.Span, "Every record has a 'ToString'; write 'override fn ToString() => string' to replace it.");
            return false;
        }
        if ((ReservedMemberNames.Contains(method.Name) && !overridesObject) || reservedOnBuiltin)
        {
            _diagnostics.ReportReservedMemberName(name.Span, method.Name);
            return false;
        }

        if (target is TraitSymbol trait)
        {
            // A method a parent trait declares becomes an override, checked with the trait's own methods.
            if (method.Name == trait.Name || trait.Methods.Any(m => m.Name == method.Name) || trait.TypeParameters.Any(p => p.Name == method.Name))
            {
                ReportMemberClash(name);
                return false;
            }
            trait.Methods = trait.Methods.Add(method);
            return true;
        }

        if (target is NamedTypeDefinition definition)
        {
            bool clash = method.Name == definition.Name ||
                         // Overloaded indexers each have a get_Item (and set_Item), and constructors are all .ctor; their parameters must
                         // differ (see BindClassIndexers and BindClassConstructors).
                         definition.Methods.Any(m => m.Name == method.Name && !(m.IsIndexerAccessor && method.IsIndexerAccessor) && !(m.IsConstructor && method.IsConstructor)) ||
                         definition.TypeParameters.Any(p => p.Name == method.Name) ||
                         (definition is RecordSymbol record && record.Fields.Any(f => f.Name == method.Name)) ||
                         (definition is ClassSymbol @class && @class.Declaration.Fields.Any(f => f.Name.Text == method.Name)) ||
                         // Variants inherit the enum's methods, so a method can't share a name with a variant's field either.
                         (definition is EnumSymbol @enum &&
                          (@enum.FindVariant(method.Name) is not null || @enum.Variants.Any(v => v.Fields.Any(f => f.Name == method.Name))));
            if (clash)
            {
                ReportMemberClash(name);
                return false;
            }
            definition.AddMethod(method);
            return true;
        }

        var methods = _builtinMethods.TryGetValue(target, out var list) ? list : _builtinMethods[target] = [];
        if (methods.Any(m => m.Name == method.Name))
        {
            ReportMemberClash(name);
            return false;
        }

        // An existing .NET member would win over a C# extension member, silently calling the wrong thing.
        var clrType = ClrTypes.ToClr(target)!;
        if (clrType.GetMember(method.Name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static).Length > 0)
        {
            _diagnostics.ReportExistingClrMember(name.Span, target, method.Name);
            return false;
        }

        methods.Add(method);
        return true;
    }

    private void ReportMemberClash(Token name) => _diagnostics.ReportDuplicateDeclaration(name.Span, name.Text);

    /// <summary>
    /// Every required trait method must be implemented, with exactly the trait's signature once the trait's type
    /// arguments are substituted: for <c>Convert&lt;string&gt;</c>, <c>fn convert() => string</c>.
    /// </summary>
    private void CheckConformances(List<ExtendInfo> extends)
    {
        var checkedByType = new Dictionary<TypeSymbol, HashSet<TypeSymbol>>();
        foreach (var extend in extends)
        {
            var definition = extend.Target;
            if (definition.IsTrait)
                continue;

            InFile(extend.File);
            // Implementing a trait means implementing the traits it inherits too (each checked once per type).
            var checkedTraits = checkedByType.TryGetValue(definition, out var set) ? set : checkedByType[definition] = [];
            foreach (var (declared, traitSyntax) in extend.Traits)
            foreach (var traitType in WithAncestors(declared).Where(checkedTraits.Add))
            {
                if (traitType.TraitDefinition is not { } trait)
                {
                    if (!CheckClrConformance((NamedTypeDefinition)definition, traitType, traitSyntax))
                        break;
                    continue;
                }
                var map = TypeSubstitution.MapFor(traitType);
                foreach (var required in trait.Methods)
                {
                    bool isSetter = required.IsAccessor && required.Name.StartsWith("set_", StringComparison.Ordinal);
                    // A settable property needs somewhere to store its value, which only a class has.
                    if (isSetter && definition is not ClassSymbol)
                    {
                        _diagnostics.ReportSettableTraitPropertyNeedsClass(traitSyntax.Span, definition, required.DisplayName, traitType);
                        continue;
                    }
                    // A class's property is checked once for a settable one, against the setter, which needs the getter too.
                    if (definition is ClassSymbol && required.IsAccessor && !isSetter &&
                        trait.Methods.Any(m => m.IsAccessor && m.Name == "set_" + required.DisplayName))
                    {
                        continue;
                    }
                    var implementation = OwnMethods(definition).FirstOrDefault(m => m.Name == required.Name);
                    // A class's property implements a trait's when it's public, of the same type, and, if the trait's can
                    // be set, settable by anyone. It may be an automatic property or public field, a C# property too,
                    // so that's checked once the class's fields are bound.
                    if (required.IsAccessor && required.IsAbstract && definition is ClassSymbol @class && (implementation is null || isSetter))
                    {
                        var (span, file) = (traitSyntax.Span, extend.File);
                        var type = TypeSubstitution.Substitute(isSetter ? required.Parameters[0].Type : required.ReturnType, map);
                        _classPropertyConformances.Add(() =>
                        {
                            var stored = @class.SelfAndBases().SelectMany(c => c.Fields).FirstOrDefault(f => f.Name == required.DisplayName);
                            if (stored is { IsPublic: true } && stored.Type == type &&
                                (!isSetter || stored is { IsMutable: true, HasPrivateSetter: false, HasProtectedSetter: false, IsInitOnly: false }))
                            {
                                return;
                            }
                            InFile(file);
                            if (stored is null)
                                _diagnostics.ReportMissingTraitMethod(span, @class, required.DisplayName, traitType);
                            else
                            {
                                _diagnostics.CurrentSource = stored.DeclaringFile;
                                _diagnostics.ReportTraitSignatureMismatch(stored.Owner!.Declaration.Fields.First(f => f.Name.Text == stored.Name).Name.Span,
                                    required.DisplayName, traitType, $"a public prop {required.DisplayName}: {type}{(isSetter ? " with a public 'set'" : "")}");
                                _diagnostics.CurrentSource = file.Source;
                            }
                        });
                        continue;
                    }
                    if (implementation is null)
                    {
                        // A trait the type implements may override the method, supplying (or replacing) its default.
                        var overriders = MostSpecificOverriders([.. TraitsOf(definition)], required);
                        if (overriders is [var first, var second, ..])
                            _diagnostics.ReportAmbiguousTraitOverride(traitSyntax.Span, required.DisplayName, first, second, "in the extend block");
                        else if (required.IsAbstract && overriders.Count == 0)
                            _diagnostics.ReportMissingTraitMethod(traitSyntax.Span, definition, required.DisplayName, traitType);
                        continue;
                    }

                    if (!SignaturesMatch(implementation, required, map))
                    {
                        _diagnostics.CurrentSource = implementation.DeclaringFile;
                        _diagnostics.ReportTraitSignatureMismatch(implementation.Declaration!.Name.Span, required.DisplayName, traitType,
                            required.IsAccessor ? $"prop {required.DisplayName}: {TypeSubstitution.Substitute(required.ReturnType, map)}" : Signature(required, map));
                        _diagnostics.CurrentSource = extend.File.Source;
                    }
                }
            }
        }
    }

    /// <summary>
    /// A generic method matches one with as many type parameters, renamed to the trait's (`fn map<U>` implements
    /// `fn map<R>`), and with the same bounds, as C# requires.
    /// </summary>
    /// <summary>The methods extend blocks give a type itself (not those it gets from traits).</summary>
    private IEnumerable<MethodSymbol> OwnMethods(TypeSymbol type) =>
        type is NamedTypeDefinition definition ? definition.Methods
        : _builtinMethods.TryGetValue(type, out var methods) ? methods
        : [];

    private static bool SignaturesMatch(MethodSymbol implementation, MethodSymbol required, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> traitMap)
    {
        if (implementation.IsStatic != required.IsStatic || implementation.TypeParameters.Length != required.TypeParameters.Length)
            return false;

        var map = new Dictionary<TypeParameterSymbol, TypeSymbol>(traitMap);
        for (int i = 0; i < required.TypeParameters.Length; i++)
            map[required.TypeParameters[i]] = implementation.TypeParameters[i];

        return implementation.ReturnType == TypeSubstitution.Substitute(required.ReturnType, map) &&
               implementation.Parameters.Select(p => p.Type).SequenceEqual(required.Parameters.Select(p => TypeSubstitution.Substitute(p.Type, map))) &&
               implementation.TypeParameters.Zip(required.TypeParameters).All(pair =>
                   pair.First.Constraints.ToHashSet().SetEquals(pair.Second.Constraints.Select(c => TypeSubstitution.Substitute(c, map))));
    }

    private static string Signature(MethodSymbol method, IReadOnlyDictionary<TypeParameterSymbol, TypeSymbol> map)
    {
        var parameters = string.Join(", ", method.Parameters.Select(p => $"{p.Name}: {TypeSubstitution.Substitute(p.Type, map)}"));
        var returnType = TypeSubstitution.Substitute(method.ReturnType, map);
        var result = returnType == TypeSymbol.Unit ? "" : $" => {returnType}";
        var typeParameters = method.TypeParameters.IsEmpty ? "" : "<" + string.Join(", ", method.TypeParameters.Select(p =>
            p.Constraints.IsEmpty ? p.Name : $"{p.Name}: {string.Join(" + ", p.Constraints.Select(c => TypeSubstitution.Substitute(c, map)))}")) + ">";
        return $"fn {method.Name}{typeParameters}({parameters}){result}";
    }

    /// <summary>
    /// A public declaration must not mention a private type: code in other files could see the declaration
    /// but not the type (C# rejects the same thing for file-local types).
    /// </summary>
    private void CheckExposure(List<TypeSymbol> types, List<FunctionInfo> functions, List<FunctionInfo> methods)
    {
        void Check(Symbol owner, Token name, IEnumerable<TypeSymbol> mentioned)
        {
            if (owner.IsPrivate || mentioned.FirstOrDefault(MentionsPrivateType) is not { } exposed)
                return;
            InFile(FileOf(owner));
            _diagnostics.ReportPrivateTypeExposed(name.Span, name.Text, PrivateTypeIn(exposed)!);
        }

        foreach (var type in types)
        {
            switch (type)
            {
                case RecordSymbol record:
                    Check(record, record.Declaration.Name, record.Fields.Select(f => f.Type));
                    break;
                case EnumSymbol @enum:
                    Check(@enum, @enum.Declaration!.Name, @enum.Variants.SelectMany(v => v.Fields.Select(f => f.Type)));
                    break;
                case TraitSymbol trait:
                    Check(trait, trait.Declaration.Name, trait.Methods.SelectMany(SignatureTypes));
                    break;
            }

            if (type is NamedTypeDefinition definition && !definition.IsPrivate)
            {
                foreach (var (trait, _) in definition.Conformances.Where(c => MentionsPrivateType(c.Trait)))
                {
                    InFile(FileOf(definition));
                    _diagnostics.ReportPrivateTypeExposed(NameOf(definition).Span, definition.Name, PrivateTypeIn(trait)!);
                }
            }
        }

        foreach (var info in functions)
            Check(info.Symbol, info.Syntax.Name, SignatureTypes(info.Symbol));

        foreach (var info in methods)
        {
            var method = (MethodSymbol)info.Symbol;
            if (!method.ContainingType.IsPrivate)
                Check(method, info.Syntax.Name, SignatureTypes(method));
        }

        CheckExports(types, functions, methods);
    }

    /// <summary>
    /// A public declaration is part of the library's API, so it can't mention a type that isn't public: code using the
    /// library could see the declaration but not the type (C# rejects the same, as inconsistent accessibility).
    /// </summary>
    private void CheckExports(List<TypeSymbol> types, List<FunctionInfo> functions, List<FunctionInfo> methods)
    {
        void Check(Symbol owner, Token name, IEnumerable<TypeSymbol> mentioned)
        {
            if (mentioned.Select(HiddenTypeIn).FirstOrDefault(n => n is not null) is not { } hidden)
                return;
            InFile(FileOf(owner));
            _diagnostics.ReportInternalTypeExposed(name.Span, name.Text, hidden);
        }

        foreach (var type in types.OfType<GenericTypeDefinition>().Where(t => t.IsExported))
        {
            switch (type)
            {
                case RecordSymbol record:
                    Check(record, record.Declaration.Name, record.Fields.Select(f => f.Type));
                    break;
                case EnumSymbol @enum:
                    Check(@enum, @enum.Declaration!.Name, @enum.Variants.SelectMany(v => v.Fields.Select(f => f.Type)));
                    break;
                case TraitSymbol trait:
                    Check(trait, trait.Declaration.Name, [.. trait.Parents, .. trait.Methods.SelectMany(SignatureTypes)]);
                    break;
                case ClassSymbol @class:
                    // Its base, its primary constructor's parameters, and the fields code outside it (or deriving from it) sees.
                    Check(@class, @class.Declaration.Name,
                    [
                        .. @class.Base is { } @base ? [@base] : Array.Empty<TypeSymbol>(),
                        .. @class.Parameters.Select(p => p.Type),
                        .. @class.Fields.Concat(@class.StaticFields).Where(f => f.IsPublic || f.IsProtected).Select(f => f.Type),
                    ]);
                    break;
            }
        }

        foreach (var info in functions.Where(f => f.Symbol.IsExported))
            Check(info.Symbol, info.Syntax.Name, SignatureTypes(info.Symbol));

        foreach (var info in methods)
        {
            var method = (MethodSymbol)info.Symbol;
            bool visible = (method.IsExported || method.ContainingType.IsExported) && !method.IsPrivate;
            if (visible)
                Check(method, info.Syntax.Name, SignatureTypes(method));
        }
    }

    /// <summary>The name of a Piper type <paramref name="type"/> mentions that isn't public (exported), if any.</summary>
    private static string? HiddenTypeIn(TypeSymbol type) => type switch
    {
        _ when type.OriginalDefinition is GenericTypeDefinition { DeclaringFile: not null, IsExported: false } hidden => hidden.Name,
        TupleTypeSymbol tuple => tuple.ElementTypes.Select(HiddenTypeIn).FirstOrDefault(n => n is not null),
        _ => type.TypeArguments.Select(HiddenTypeIn).FirstOrDefault(n => n is not null),
    };

    private static Token NameOf(NamedTypeDefinition definition) => definition switch
    {
        RecordSymbol record => record.Declaration.Name,
        EnumSymbol @enum => @enum.Declaration!.Name,
        _ => throw new InvalidOperationException(),
    };

    private static IEnumerable<TypeSymbol> SignatureTypes(FunctionSymbol function) =>
        [.. function.Parameters.Select(p => p.Type), function.ReturnType, .. function.TypeParameters.SelectMany(p => p.Constraints)];

    internal static bool MentionsPrivateType(TypeSymbol type) => PrivateTypeIn(type) is not null;

    private static string? PrivateTypeIn(TypeSymbol type) => type switch
    {
        _ when type.OriginalDefinition.IsPrivate => type.OriginalDefinition.Name,
        TupleTypeSymbol tuple => tuple.ElementTypes.Select(PrivateTypeIn).FirstOrDefault(n => n is not null),
        _ => type.TypeArguments.Select(PrivateTypeIn).FirstOrDefault(n => n is not null),
    };

    // Functions and methods

    /// <param name="containingType">The trait, record/enum definition or builtin a method belongs to; null for a top-level function.</param>
    /// <param name="thisType">The type of <c>this</c> inside an instance method.</param>
    /// <param name="isLocal">A local function, declared in a block.</param>
    private FunctionInfo BindFunctionSignature(
        FunctionDeclarationSyntax declaration,
        FileContext file,
        Scope outer,
        TypeSymbol? containingType,
        TypeSymbol? thisType,
        bool isLocal = false)
    {
        var scope = new Scope(outer);
        var typeParameters = BindTypeParameters(declaration.TypeParameters, scope, new HashSet<string> { declaration.Name.Text });

        var outerScope = _scope;
        _scope = scope;

        var parameters = ImmutableArray.CreateBuilder<VariableSymbol>();
        var names = new HashSet<string>();
        bool sawDefault = false;
        foreach (var parameter in declaration.Parameters)
        {
            var type = BindValueType(parameter.Type, "parameter");
            // A `params` parameter's default is reported below, as one it can't have.
            var @default = parameter is { Params: not null, Default: not null } ? null : BindDefault(parameter, type, ref sawDefault, declaration.Operator is not null ? "An operator" : null);
            if (parameter.Name.IsMissing)
                continue;
            if (!names.Add(parameter.Name.Text))
                _diagnostics.ReportDuplicateDeclaration(parameter.Name.Span, parameter.Name.Text);
            if (parameter.Params is { } @params)
            {
                if (parameter != declaration.Parameters[^1])
                    _diagnostics.ReportParamsParameter(@params.Span, "'params' goes on the last parameter, which takes the call's remaining arguments.");
                else if (type != TypeSymbol.Error && type is not ClrTypeSymbol { IsArray: true, Rank: 1 })
                    _diagnostics.ReportParamsParameter(parameter.Type.Span, $"A 'params' parameter is an array, such as 'params {parameter.Name.Text}: int[]'; '{type}' isn't one.");
                else if (parameter.Default is not null)
                    _diagnostics.ReportParamsParameter(parameter.Default.Span, "A 'params' parameter can't have a default: a call that gives no elements passes an empty array.");
                else if (declaration.Operator is not null)
                    _diagnostics.ReportParamsParameter(@params.Span, "An operator's parameters can't be 'params'.");
            }
            parameters.Add(Declared(new VariableSymbol(parameter.Name.Text, type, isMutable: false, VariableKind.Parameter)
            {
                Documentation = parameter.Documentation,
                Default = @default,
                IsParams = parameter.Params is not null && parameter == declaration.Parameters[^1],
            }, parameter.Name));
        }

        // An async function with no return type returns a Task, as a plain one returns unit.
        // `Result<T, _>` in a function's result: its errors, worked out from the body (see Binder.ErrorSets).
        _inferredErrorsRefused = RefusesInferredErrors(declaration, containingType) ?? (declaration.HasBody ? null : "A function without a body writes its errors out.");
        _inferredErrorsFor = _inferredErrorsRefused is null ? declaration : null;
        var returnType = declaration.ReturnType is null
            ? declaration.Async is null ? TypeSymbol.Unit : TaskType
            : BindType(declaration.ReturnType);
        (_inferredErrorsFor, _inferredErrorsRefused) = (null, null);
        _scope = outerScope;

        var bodyReturnType = returnType;
        TypeSymbol? iteratorElement = null;
        if (declaration.IsIterator)
        {
            // An iterator's body yields its values rather than producing one.
            iteratorElement = IteratorElementType(returnType, declaration.Async is not null);
            if (iteratorElement is null && returnType != TypeSymbol.Error)
                _diagnostics.ReportInvalidIteratorType(declaration.ReturnType?.Span ?? declaration.Name.Span, returnType, declaration.Async is not null);
            iteratorElement ??= TypeSymbol.Error;
            bodyReturnType = TypeSymbol.Unit;
        }
        else if (declaration.Async is { } @async)
        {
            if (!declaration.HasBody)
                _diagnostics.ReportAsyncWithoutBody(@async.Span);
            bodyReturnType = AsyncBodyType(returnType) ?? TypeSymbol.Error;
            if (bodyReturnType == TypeSymbol.Error && returnType != TypeSymbol.Error)
                _diagnostics.ReportInvalidAsyncReturnType(declaration.ReturnType!.Span, "function", returnType);
        }
        bool isAsync = declaration.Async is not null;

        if (containingType is null)
        {
            if (declaration.Static is { } @static)
                _diagnostics.ReportStaticOutsideExtend(@static.Span);
            if (!declaration.HasBody)
                _diagnostics.ReportMissingBody(declaration.Name.Span, declaration.Name.Text);
            var function = new FunctionSymbol(declaration.Name.Text, typeParameters, parameters.ToImmutable(), returnType, declaration)
            {
                IsAsync = isAsync,
                BodyReturnType = bodyReturnType,
                IteratorElementType = iteratorElement,
                Documentation = declaration.Documentation,
                IsLocal = isLocal,
            };
            return new FunctionInfo(function, declaration, file, scope);
        }

        // As in C#, methods are instance methods with an implicit `this` unless marked static.
        var thisVariable = declaration.Static is null
            ? new VariableSymbol("this", thisType!, isMutable: false, VariableKind.This)
            : null;
        var method = new MethodSymbol(
            declaration.Name.Text, typeParameters, parameters.ToImmutable(), returnType, declaration, containingType, thisVariable)
        {
            DeclaringFile = file.Source,
            Namespace = file.Namespace,
            IsPrivate = declaration.Private is not null,
            IsAsync = isAsync,
            BodyReturnType = bodyReturnType,
            IteratorElementType = iteratorElement,
            Documentation = declaration.Documentation,
        };
        // An accessor's name is its property's, which records the property.
        if (declaration.AccessorOf is null)
            Record(declaration.Name, method, declaration: true);
        return new FunctionInfo(method, declaration, file, scope);
    }

    private BoundFunction? BindFunctionBody(FunctionInfo info)
    {
        var (function, declaration, file, signatureScope) = info;
        if (!declaration.HasBody)
            return null;

        InFile(file);
        // A class's private members are usable in its methods (and in a local function or lambda inside one).
        if (function is MethodSymbol { ContainingType: ClassSymbol owner })
            _currentClass = owner;
        else if (!function.IsLocal)
            _currentClass = null;
        _return = new ReturnContext(function.BodyReturnType, function.Name, IsAsync: function.IsAsync, IteratorElement: function.IteratorElementType,
            Constructor: function is MethodSymbol { IsConstructor: true, ContainingType: ClassSymbol constructed } ? constructed : null);
        (_yieldReturnForbidden, _yieldBreakForbidden) = (null, null);
        _sawAwait = false;
        _finallyLoopDepth = -1;
        _loopDepth = 0;
        _scope = new Scope(signatureScope);
        if (function is MethodSymbol { This: { } @this })
            _scope.TryDeclare(@this);
        foreach (var parameter in function.Parameters)
            _scope.TryDeclare(parameter);

        var expected = function.BodyReturnType == TypeSymbol.Unit ? null : function.BodyReturnType;
        BoundBlockExpression body;
        ExpressionSyntax? trailingSyntax;
        if (declaration.ExpressionBody is { } expressionBody)
        {
            var expression = BindExpression(expressionBody, expected);
            body = new BoundBlockExpression([], expression, expression.Type);
            trailingSyntax = expressionBody;
        }
        else
        {
            body = BindBlock(declaration.BlockBody!, expected);
            trailingSyntax = declaration.BlockBody!.Trailing;
        }

        body = CheckFunctionResult(function, declaration, body, trailingSyntax);
        if (function.IsAsync && !_sawAwait && function.BodyReturnType != TypeSymbol.Error)
            _diagnostics.ReportAsyncWithoutAwait(declaration.Name.Span, "function");

        _scope = file.Scope;
        _return = null;
        if (!function.Preconditions.IsEmpty)
            body = new BoundBlockExpression([.. PreconditionChecks(function), .. body.Statements], body.Trailing, body.Type);
        return new BoundFunction(function, body, declaration.ExpressionBody is not null);
    }

    /// <summary>A function with a return type must end in a value (trailing expression) or never complete normally.</summary>
    private BoundBlockExpression CheckFunctionResult(
        FunctionSymbol function,
        FunctionDeclarationSyntax declaration,
        BoundBlockExpression body,
        ExpressionSyntax? trailingSyntax)
    {
        var returnType = function.BodyReturnType;
        if (returnType == TypeSymbol.Unit || returnType == TypeSymbol.Error)
            return body;

        if (body.Trailing is { Type: var trailingType } trailing && trailingType != TypeSymbol.Unit)
        {
            var converted = Convert(trailing, returnType, trailingSyntax!.Span);
            return new BoundBlockExpression(body.Statements, converted, returnType);
        }

        if (body.Type != TypeSymbol.Never)
            _diagnostics.ReportNotAllPathsReturn(declaration.Name.Span, function.Name);
        return body;
    }

    // Types

    private TypeSymbol BindType(TypeSyntax syntax)
    {
        var type = BindTypeCore(syntax);
        // C# can only reach a static trait method through a type parameter, so such a trait is only ever a bound.
        if (!_bindingBound && type.TraitDefinition is { } trait && HasStaticMethods(trait))
        {
            _diagnostics.ReportStaticTraitAsType(syntax.Span, type);
            return TypeSymbol.Error;
        }
        return type;
    }

    /// <summary>Binds a type used as a bound, where traits with static methods are allowed.</summary>
    private TypeSymbol BindBound(TypeSyntax syntax)
    {
        var outer = _bindingBound;
        _bindingBound = true;
        try
        {
            return BindType(syntax);
        }
        finally
        {
            _bindingBound = outer;
        }
    }

    /// <summary>A trait declaring static methods, itself or in a trait it inherits (read from the syntax, so it works early).</summary>
    private bool HasStaticMethods(TraitSymbol trait) =>
        WithAncestors(trait.SelfType).Any(t => t.TraitDefinition?.Declaration.Methods.Any(m => m.Static is not null) == true);

    private TypeSymbol BindTypeCore(TypeSyntax syntax)
    {
        if (syntax is OptionalTypeSyntax optional)
        {
            var inner = BindValueType(optional.Inner, "type argument");
            return inner == TypeSymbol.Error ? TypeSymbol.Error : _option.Construct([inner]);
        }

        if (syntax is TupleTypeSyntax tuple)
            return BindTupleType(tuple);

        if (syntax is ArrayTypeSyntax array)
        {
            var element = BindValueType(array.Element, "array element");
            return element == TypeSymbol.Error ? TypeSymbol.Error : ClrTypeSymbol.ArrayOf(element, array.Rank);
        }

        // (int, string) => bool is Func<int, string, bool>; a function returning unit is an Action.
        if (syntax is FunctionTypeSyntax function)
        {
            var parameters = function.Parameters.Select(p => BindValueType(p, "parameter")).ToList();
            return FunctionType(parameters, BindType(function.ReturnType));
        }

        if (syntax is ErrorSetTypeSyntax)
        {
            _diagnostics.ReportErrorSet(syntax.Span, "A set of errors ('A | B') goes only in a Result's error, as in 'Result<int, ParseError.Empty | ParseError.TooLong>'.");
            return TypeSymbol.Error;
        }

        var named = (NamedTypeSyntax)syntax;
        var name = named.Name;
        if (name.IsMissing || named.Qualifier.Any(q => q.IsMissing))
            return TypeSymbol.Error;
        // A Result's error position binds `_` itself (BindErrorType); anywhere else it's out of place.
        if (named is { Qualifier.IsEmpty: true, Name.Text: "_", TypeArguments.IsEmpty: true })
        {
            _diagnostics.ReportErrorSet(syntax.Span,
                "'_' stands for the errors a function can give back, worked out from its body: it goes only in a Result's error, in a function's result, as in 'fn Parse(text: string) => Result<int, _>'.");
            return TypeSymbol.Error;
        }

        var displayName = named.Qualifier.IsEmpty ? name.Text : $"{string.Join(".", named.Qualifier.Select(q => q.Text))}.{name.Text}";
        return BindNamedType(ResolveTypeName(named), name, displayName, named.TypeArguments, syntax.Span, isQualified: !named.Qualifier.IsEmpty);
    }

    /// <summary>`typeof(Point)`, or an open generic's, `typeof(Repository<>)`, which gives its definition.</summary>
    private BoundExpression BindTypeOf(TypeOfExpressionSyntax syntax)
    {
        if (syntax.Type is not NamedTypeSyntax { OpenArity: > 0 and var arity } open)
            return new BoundTypeOfExpression(BindType(syntax.Type));

        var symbol = ResolveTypeName(open);
        int parameters = symbol switch
        {
            ClrTypeGroupSymbol group => group.WithArity(arity) is null ? group.Types.Max(t => t.GetGenericArguments().Length) : arity,
            ClrTypeSymbol { IsGenericDefinition: true } clr => clr.Type.GetGenericArguments().Length,
            GenericTypeDefinition { IsGeneric: true } generic => generic.TypeParameters.Length,
            _ => 0,
        };
        if (parameters == 0)
        {
            // Not generic, or not a type: reported as it would be without its brackets.
            if (BindNamedType(symbol, open.Name, open.Name.Text, [], open.Span, isQualified: !open.Qualifier.IsEmpty) is var type && type != TypeSymbol.Error)
                _diagnostics.ReportNotGeneric(open.Span, type.Name);
            return new BoundTypeOfExpression(TypeSymbol.Error);
        }
        if (parameters != arity)
        {
            _diagnostics.ReportTypeArgumentCount(open.Span, open.Name.Text, parameters, arity);
            return new BoundTypeOfExpression(TypeSymbol.Error);
        }
        var definition = symbol is ClrTypeGroupSymbol types ? ClrTypeSymbol.For(types.WithArity(arity)!) : (TypeSymbol)symbol!;
        return new BoundTypeOfExpression(definition) { OpenArity = arity };
    }

    /// <summary>
    /// Applies written type arguments (possibly none) to a resolved type name: <c>List&lt;Int&gt;</c>, <c>Pair&lt;A, B&gt;</c>, <c>Int</c>.
    /// Also used for type names in expressions, such as <c>List&lt;Int&gt;()</c> and <c>Box&lt;Int&gt;.empty()</c>.
    /// </summary>
    private TypeSymbol BindNamedType(
        Symbol? symbol,
        Token name,
        string displayName,
        ImmutableArray<TypeSyntax> argumentSyntax,
        TextSpan span,
        bool isQualified)
    {
        // A Result's error can be a set (`IssueError.Invalid | IssueError.NoIssue`), or `_` in a function's result.
        bool isResult = symbol is EnumSymbol { BuiltinKind: BuiltinEnumKind.Result } && argumentSyntax.Length == 2;
        var arguments = argumentSyntax.Select((a, i) => isResult && i == 1 ? BindErrorType(a) : BindValueType(a, "type argument")).ToImmutableArray();

        // `List<Int>`: pick the .NET type with the right number of type parameters.
        if (symbol is ClrTypeGroupSymbol group)
        {
            if (group.WithArity(arguments.Length) is not { } chosen)
            {
                _diagnostics.ReportTypeArgumentCount(span, group.Name, group.Types.Max(t => t.GetGenericArguments().Length), arguments.Length);
                return TypeSymbol.Error;
            }
            symbol = ClrTypes.FromClr(chosen, new Dictionary<Type, TypeSymbol>(), _option) ?? ClrTypeSymbol.For(chosen);
        }

        switch (symbol)
        {
            case ErrorSymbol:
                return TypeSymbol.Error;

            case AmbiguousSymbol ambiguous:
                ReportAmbiguous(name, ambiguous);
                return TypeSymbol.Error;

            case ClrTypeSymbol clr when clr.IsGenericDefinition:
            {
                int arity = clr.Type.GetGenericArguments().Length;
                if (arity != arguments.Length)
                {
                    _diagnostics.ReportTypeArgumentCount(span, clr.Name, arity, arguments.Length);
                    return TypeSymbol.Error;
                }
                return arguments.Contains(TypeSymbol.Error) ? TypeSymbol.Error : clr.Construct(arguments);
            }

            case NamespaceSymbol:
                _diagnostics.ReportNotAType(name.Span, displayName, "namespace");
                return TypeSymbol.Error;
            case GenericTypeDefinition definition:
                if (definition.TypeParameters.Length != arguments.Length)
                {
                    if (definition.IsGeneric)
                        _diagnostics.ReportTypeArgumentCount(span, definition.Name, definition.TypeParameters.Length, arguments.Length);
                    else
                        _diagnostics.ReportNotGeneric(span, definition.Name);
                    return TypeSymbol.Error;
                }
                if (arguments.Contains(TypeSymbol.Error))
                    return TypeSymbol.Error;
                CheckConstraints(definition.TypeParameters, arguments, span);
                return definition.Construct(arguments);

            case TypeSymbol type when type != TypeSymbol.Never && type != TypeSymbol.Error:
                if (!arguments.IsEmpty)
                {
                    _diagnostics.ReportNotGeneric(span, type.Name);
                    return TypeSymbol.Error;
                }
                return type;

            // `Patch<Issue>`: the record generated for it (see PatchTypes), unless the program has a Patch of its own.
            case null when !isQualified && name.Text == PatchTypes.Name && arguments.Length == 1:
                return PatchOf(arguments[0], argumentSyntax[0].Span);

            case null when !isQualified && ReportIfPrivateElsewhere(name):
                return TypeSymbol.Error;

            case null:
                _diagnostics.ReportUndefinedType(name.Span, name.Text);
                return TypeSymbol.Error;

            // A type alias whose own type was in error, already reported.
            case TypeSymbol type when type == TypeSymbol.Error:
                return TypeSymbol.Error;

            default:
                _diagnostics.ReportNotAType(name.Span, name.Text, symbol is FunctionSymbol ? "function" : "value");
                return TypeSymbol.Error;
        }
    }

    /// <summary>
    /// Resolves a (possibly qualified) type name to a symbol without type arguments applied: a Piper type,
    /// a builtin, a .NET type or type group, or <see cref="ErrorSymbol"/> after reporting a bad qualifier.
    /// </summary>
    private Symbol? ResolveTypeName(NamedTypeSyntax syntax)
    {
        var symbol = ResolveTypeNameCore(syntax);
        Record(syntax.Name, symbol);
        return symbol;
    }

    private Symbol? ResolveTypeNameCore(NamedTypeSyntax syntax)
    {
        // A type position looks past functions and variables of the name, to a type further out.
        if (syntax.Qualifier.IsEmpty)
            return _scope.Lookup(syntax.Name.Text, symbol => symbol is not (FunctionSymbol or VariableSymbol or ConstantSymbol));

        if (_scope.Lookup(syntax.Qualifier[0].Text) is not NamespaceSymbol @namespace)
        {
            _diagnostics.ReportUnknownNamespace(syntax.Qualifier[0].Span, syntax.Qualifier[0].Text);
            return ErrorSymbol.Instance;
        }

        foreach (var part in syntax.Qualifier.Skip(1))
        {
            if (MemberOf(@namespace, part.Text) is not NamespaceSymbol next)
            {
                _diagnostics.ReportUnknownNamespace(part.Span, $"{@namespace.FullName}.{part.Text}");
                return ErrorSymbol.Instance;
            }
            @namespace = next;
        }

        if (MemberOf(@namespace, syntax.Name.Text) is { } member)
            return member;
        _diagnostics.ReportNotInNamespace(syntax.Name.Span, syntax.Name.Text, @namespace.FullName);
        return ErrorSymbol.Instance;
    }

    private TypeSymbol BindValueType(TypeSyntax syntax, string what)
    {
        var type = BindType(syntax);
        if (type != TypeSymbol.Unit)
            return type;
        _diagnostics.ReportInvalidUnitUsage(syntax.Span, what);
        return TypeSymbol.Error;
    }

    private void CheckConstraints(ImmutableArray<TypeParameterSymbol> parameters, IReadOnlyList<TypeSymbol> arguments, TextSpan span)
    {
        // While declarations are bound, conformances aren't all known yet (`extend Money: Comparable<Money>` checks
        // Money against Comparable's own bound), so the checks wait until they are.
        if (_deferredConstraintChecks is { } deferred)
        {
            var source = _diagnostics.CurrentSource;
            deferred.Add(() =>
            {
                _diagnostics.CurrentSource = source;
                CheckConstraintsNow(parameters, arguments, span);
            });
            return;
        }
        CheckConstraintsNow(parameters, arguments, span);
    }

    private void CheckConstraintsNow(ImmutableArray<TypeParameterSymbol> parameters, IReadOnlyList<TypeSymbol> arguments, TextSpan span)
    {
        // A bound may mention the type parameters themselves: `T: Comparable<T>` with T = Money needs Comparable<Money>.
        var map = parameters.Zip(arguments).ToDictionary(p => p.First, p => p.Second);
        for (int i = 0; i < parameters.Length; i++)
        {
            foreach (var constraint in parameters[i].Constraints)
            {
                var trait = TypeSubstitution.Substitute(constraint, map);
                if (!Implements(arguments[i], trait))
                    _diagnostics.ReportConstraintNotSatisfied(span, arguments[i], trait, parameters[i]);
            }
        }
    }

    /// <summary>
    /// True if values of <paramref name="type"/> can be used where <paramref name="trait"/> is expected: a trait, or a .NET
    /// interface (which .NET types implement themselves, and Piper types with <c>extend</c>).
    /// </summary>
    private bool Implements(TypeSymbol type, TypeSymbol trait) =>
        type == TypeSymbol.Error || trait == TypeSymbol.Error || type == trait || TraitsOf(type).Contains(trait) ||
        (trait is ClrTypeSymbol && IsClrBacked(type) && SelfAndBaseTypes(type).Contains(trait)) ||
        // A class implements what its base classes do: their traits, and a .NET base class's interfaces.
        (type.OriginalDefinition is ClassSymbol @class && SelfAndBaseTypes(type).Skip(1).Any(@base => Implements(@base, trait)));

    /// <summary>A trait or a .NET interface: what a type parameter can be bounded by and an <c>extend</c> can implement.</summary>
    private static bool IsInterfaceType(TypeSymbol type) => type.IsTrait || type is ClrTypeSymbol { Type.IsInterface: true };

    /// <summary>
    /// The traits and .NET interfaces <paramref name="type"/> is known to implement through Piper, instantiated for it:
    /// for a <c>Box&lt;int&gt;</c> declared with <c>extend Box: Convert&lt;T&gt;</c>, <c>Convert&lt;int&gt;</c>. A type
    /// parameter has its bounds; a trait itself. (What .NET types implement themselves comes from reflection instead.)
    /// </summary>
    private IEnumerable<TypeSymbol> TraitsOf(TypeSymbol type) => (type switch
    {
        TypeParameterSymbol parameter => parameter.Constraints,
        _ when type.IsTrait => [type],
        _ when type.OriginalDefinition is NamedTypeDefinition { IsRuntimeType: false } definition =>
            definition.Traits.Select(t => TypeSubstitution.Substitute(t, TypeSubstitution.MapFor(type))),
        _ when _externalConformances.TryGetValue(type.OriginalDefinition, out var external) =>
            external.Select(c => TypeSubstitution.Substitute(c.Trait, TypeSubstitution.MapFor(type))),
        _ => [],
    }).SelectMany(WithAncestors).Distinct();

    /// <summary>
    /// A trait or .NET interface followed by every one it inherits, directly or not, instantiated to match: for
    /// <c>trait Ordered&lt;T&gt;: Equatable&lt;T&gt;</c>, <c>Ordered&lt;int&gt;</c> gives <c>Ordered&lt;int&gt;, Equatable&lt;int&gt;</c>.
    /// </summary>
    private IEnumerable<TypeSymbol> WithAncestors(TypeSymbol trait)
    {
        var result = new List<TypeSymbol>();
        var pending = new Queue<TypeSymbol>([trait]);
        while (pending.TryDequeue(out var next))
        {
            if (result.Contains(next))
                continue;
            if (next.TraitDefinition is { } definition)
            {
                result.Add(next);
                var map = TypeSubstitution.MapFor(next);
                foreach (var parent in definition.Parents)
                    pending.Enqueue(TypeSubstitution.Substitute(parent, map));
            }
            else if (next is ClrTypeSymbol { Type.IsInterface: true })
            {
                // A .NET interface's base interfaces are already flattened by reflection.
                result.AddRange(SelfAndBaseTypes(next).Where(t => !result.Contains(t)));
            }
        }
        return result;
    }

    // Statements

    private BoundBlockExpression BindBlock(BlockExpressionSyntax syntax, TypeSymbol? expected = null)
    {
        var outer = _scope;
        _scope = new Scope(outer);

        // A local function can be called anywhere in its block, even before it (so local functions can call each
        // other), so the signatures come first; each body is bound where it's declared, seeing the variables before it.
        foreach (var local in syntax.Statements.OfType<LocalFunctionStatementSyntax>())
            DeclareLocalFunction(local);

        var statements = syntax.Statements.Select(s => (Syntax: s, Bound: BindStatement(s))).Where(s => s.Syntax is not ConstStatementSyntax).Select(s => s.Bound).ToImmutableArray();
        var trailing = syntax.Trailing is null ? null : BindExpression(syntax.Trailing, expected);

        _scope = outer;

        var type = trailing?.Type ?? (statements.Any(Diverges) ? TypeSymbol.Never : TypeSymbol.Unit);
        (statements, trailing) = ApplyDefers(statements, trailing, type);
        return new BoundBlockExpression(statements, trailing, type);
    }

    /// <summary>True if control never flows past <paramref name="statement"/>.</summary>
    private static bool Diverges(BoundStatement statement) => statement switch
    {
        BoundReturnStatement or BoundBreakStatement or BoundContinueStatement or BoundThrowStatement => true,
        BoundTryCatchStatement t => (Diverges(t.Body) && t.Catches.All(c => Diverges(c.Body))) || (t.Finally is { } f && Diverges(f)),
        BoundUsingStatement u => Diverges(u.Body),
        BoundLockStatement l => Diverges(l.Body),
        BoundWhileStatement { IsInfinite: true } => true,
        BoundYieldStatement { Value: null } => true,
        BoundExpressionStatement e => e.Expression.Type == TypeSymbol.Never,
        _ => false,
    };

    private BoundStatement BindStatement(StatementSyntax syntax)
    {
        var bound = BindStatementCore(syntax);
        bound.SourceSpan ??= syntax.Span;
        return bound;
    }

    private BoundStatement BindStatementCore(StatementSyntax syntax) => syntax switch
    {
        VariableDeclarationSyntax s => BindVariableDeclaration(s),
        ConstStatementSyntax s => BindConstStatement(s),
        LetElseStatementSyntax s => BindLetElse(s),
        DeconstructionDeclarationSyntax s => BindDeconstructionDeclaration(s),
        ExpressionStatementSyntax s => new BoundExpressionStatement(BindExpression(s.Expression)),
        WhileStatementSyntax s => AfterLoop(s.Label, BindWhile(s)),
        ForStatementSyntax s => AfterLoop(s.Label, BindFor(s)),
        ReturnStatementSyntax s => BindReturn(s),
        TryStatementSyntax s => BindTryCatch(s),
        YieldStatementSyntax s => BindYield(s),
        UsingStatementSyntax s => BindUsing(s),
        LockStatementSyntax s => BindLock(s),
        DeferStatementSyntax s => BindDefer(s),
        BreakStatementSyntax s => BindLoopJump(s.Keyword, s.Label),
        ContinueStatementSyntax s => BindLoopJump(s.Keyword, s.Label),
        LocalFunctionStatementSyntax s => BindLocalFunction(s),
        _ => throw new InvalidOperationException($"Unexpected statement {syntax.GetType().Name}"),
    };

    /// <summary>The local functions of the blocks being bound, declared (their signatures bound) as each block starts.</summary>
    private readonly Dictionary<LocalFunctionStatementSyntax, FunctionInfo> _localFunctions = new(ReferenceEqualityComparer.Instance);

    /// <summary>Binds a local function's signature, and declares it in the current block's scope.</summary>
    private void DeclareLocalFunction(LocalFunctionStatementSyntax syntax)
    {
        var declaration = syntax.Function;
        if (declaration.Operator is { } @operator)
            _diagnostics.ReportLocalFunction(@operator.Span, "An operator can't be declared in a block; declare it in an extend block.");
        if (declaration.Private is { } @private)
            _diagnostics.ReportLocalFunction(@private.Span, "A local function is visible only in its block already; remove 'private'.");

        var (scope, file) = (_scope, _file);
        var info = BindFunctionSignature(declaration, _file, _scope, containingType: null, thisType: null, isLocal: true);
        info.Symbol.DeclaringFile = file.Source;
        info.Symbol.Namespace = file.Namespace;
        BindContracts([], [info]);
        (_scope, _file, _diagnostics.CurrentSource) = (scope, file, file.Source);
        BindFunctionAttributes(info.Symbol, declaration);

        Record(declaration.Name, info.Symbol, declaration: true);
        if (!declaration.Name.IsMissing && !_scope.TryDeclare(info.Symbol))
            _diagnostics.ReportDuplicateDeclaration(declaration.Name.Span, declaration.Name.Text);
        _localFunctions[syntax] = info;
    }

    /// <summary>A local function's body, bound as a function of its own whose scope is inside the block, so it captures.</summary>
    private BoundStatement BindLocalFunction(LocalFunctionStatementSyntax syntax)
    {
        var saved = (_scope, _file, _return, _yieldReturnForbidden, _yieldBreakForbidden, _sawAwait, _finallyLoopDepth, _loopDepth, _outScope);
        _outScope = null;
        var info = _localFunctions[syntax];
        var function = BindFunctionBody(info);
        (_scope, _file, _return, _yieldReturnForbidden, _yieldBreakForbidden, _sawAwait, _finallyLoopDepth, _loopDepth, _outScope) = saved;
        _diagnostics.CurrentSource = _file.Source;
        // Its `_`, worked out here, where it's declared: calls after it see the set (one before it is reported).
        ResolveInferredErrors(info.Symbol, function, info.Syntax);
        return function is null ? new BoundBlockStatement([]) : new BoundLocalFunctionStatement(function);
    }

    /// <summary>
    /// `let Some(user) = Find(id) else { return; };`: the else block is bound first, so it can't see the pattern's
    /// variables, and must leave. The pattern's variables are then declared in this block, after the statement.
    /// </summary>
    private BoundStatement BindLetElse(LetElseStatementSyntax syntax)
    {
        if (syntax.Keyword.Kind == TokenKind.MutKeyword)
            _diagnostics.ReportLetElse(syntax.Keyword.Span, "A pattern in 'let' declares immutable variables; write 'let'.");
        var value = RequireValue(BindExpression(syntax.Initializer), syntax.Initializer.Span);
        BoundBlockExpression? @else = null;
        if (syntax.Else is { } elseSyntax)
        {
            @else = BindBlock(elseSyntax);
            if (@else.Type != TypeSymbol.Never && @else.Type != TypeSymbol.Error)
                _diagnostics.ReportLetElse(elseSyntax.Span, "The else block of 'let ... else' must leave: end it with return, break, continue or throw.");
        }
        var pattern = BindPattern(syntax.Pattern, value.Type, allowBindings: true);
        var missing = value.Type == TypeSymbol.Error ? null : Exhaustiveness.FindMissingPattern(value.Type, [pattern]);
        // With an else, a pattern that can't fail makes it pointless; without one, the pattern must not be able to fail.
        if (syntax.Else is not null && missing is null && value.Type != TypeSymbol.Error)
            _diagnostics.ReportIrrefutableLetElse(syntax.Pattern.Span);
        if (syntax.Else is null && missing is not null)
            _diagnostics.ReportRefutableLet(syntax.Pattern.Span, missing, _file.Source.ToString(syntax.Span).TrimEnd(';'));
        return new BoundLetElseStatement(pattern, value, @else);
    }

    private BoundStatement BindVariableDeclaration(VariableDeclarationSyntax syntax)
    {
        TypeSymbol type;
        BoundExpression initializer;
        if (syntax.Type is not null)
        {
            type = BindValueType(syntax.Type, "variable");
            initializer = Convert(BindExpression(syntax.Initializer, type), type, syntax.Initializer.Span);
        }
        else
        {
            initializer = RequireValue(BindExpression(syntax.Initializer), syntax.Initializer.Span);
            type = initializer.Type;
        }

        if (syntax.Using is not null)
            CheckDisposable(type, syntax.Initializer.Span, syntax.Await);

        // Declared after binding the initializer, so `let x = x + 1;` refers to the outer x. `let _ = f();` is a
        // discard, as `_` is in patterns: the value is computed (and disposed, with `using`) but nothing can name it, so
        // a block can have any number of them.
        var variable = Declared(new VariableSymbol(syntax.Name.Text, type, syntax.IsMutable, VariableKind.Local), syntax.Name);
        if (!syntax.Name.IsMissing && syntax.Name.Text != "_" && !_scope.TryDeclare(variable))
            _diagnostics.ReportDuplicateDeclaration(syntax.Name.Span, variable.Name);

        return new BoundVariableDeclaration(variable, initializer, isUsing: syntax.Using is not null) { IsAwait = syntax.Await is not null };
    }

    /// <summary><c>using (let r = open()) { … }</c>: r is in scope (and read-only) in the body only.</summary>
    /// <summary>
    /// <c>lock gate { … }</c>: the thing locked must be a .NET reference type, as in C#. The block can't await, since
    /// a lock is held by a thread and the code after an await may run on another; C# forbids it too.
    /// </summary>
    private BoundStatement BindLock(LockStatementSyntax syntax)
    {
        var target = RequireValue(BindExpression(syntax.Target), syntax.Target.Span);
        if (target.Type != TypeSymbol.Error && !ClrTypes.IsReferenceType(target.Type))
            _diagnostics.ReportLockOnValue(syntax.Target.Span, target.Type);
        var body = BindBlock(syntax.Body);
        foreach (var await in Awaits(syntax.Body))
            _diagnostics.ReportAwaitInLock(await.Span);
        return new BoundLockStatement(target, new BoundExpressionStatement(body));
    }

    /// <summary>The `await`s under <paramref name="node"/>, other than in lambdas and local functions, which run elsewhere.</summary>
    private static IEnumerable<AwaitExpressionSyntax> Awaits(SyntaxNode node) => node switch
    {
        AwaitExpressionSyntax await => [await, .. SyntaxWalker.ChildrenOf(await).SelectMany(Awaits)],
        LambdaExpressionSyntax or LocalFunctionStatementSyntax => [],
        _ => SyntaxWalker.ChildrenOf(node).SelectMany(Awaits),
    };

    private BoundStatement BindUsing(UsingStatementSyntax syntax)
    {
        var type = syntax.Type is null ? null : BindValueType(syntax.Type, "variable");
        var resource = RequireValue(BindExpression(syntax.Resource, type), syntax.Resource.Span);
        if (type is not null)
            resource = Convert(resource, type, syntax.Resource.Span);
        CheckDisposable(resource.Type, syntax.Resource.Span, syntax.Await);

        var outer = _scope;
        _scope = new Scope(outer);
        VariableSymbol? variable = null;
        if (syntax.Name is { } name)
        {
            variable = Declared(new VariableSymbol(name.Text, type ?? resource.Type, isMutable: false, VariableKind.Local), name);
            if (!name.IsMissing)
                _scope.TryDeclare(variable);
        }
        var body = BindBlock(syntax.Body);
        _scope = outer;
        return new BoundUsingStatement(variable, resource, new BoundExpressionStatement(body)) { IsAwait = syntax.Await is not null };
    }

    /// <param name="await">`await using`: the value must be an IAsyncDisposable, in an async function.</param>
    /// <remarks>
    /// An Option of one is disposed if it's Some, as C#'s <c>using</c> skips a null:
    /// <c>using let span = source.StartActivity("x");</c>, whose <c>Activity?</c> is None with nothing listening.
    /// </remarks>
    private void CheckDisposable(TypeSymbol type, TextSpan span, Token? await = null)
    {
        if (await is not null)
            CheckAwaitAllowed(await);
        if (type.IsOption)
            type = type.TypeArguments[0];
        var required = await is null ? typeof(IDisposable) : typeof(IAsyncDisposable);
        if (type != TypeSymbol.Error && !(ClrTypes.ToClr(type) is { } clr && required.IsAssignableFrom(clr)) && !Implements(type, ClrTypeSymbol.For(required)))
            _diagnostics.ReportNotDisposable(span, type, required.Name);
    }

    private BoundStatement BindWhile(WhileStatementSyntax syntax)
    {
        // Variables bound by `is` in the condition are in scope in the body.
        var outer = _scope;
        _scope = new Scope(outer);
        var condition = BindCondition(syntax.Condition, allowPatternBindings: true);
        var body = BindLoopBody(syntax.Body, syntax.Label, out bool breaks);
        _scope = outer;
        // `while true` with no `break` never finishes, so code after it is unreachable, as in C#.
        bool infinite = condition is BoundLiteralExpression { Value: true } && !breaks;
        return new BoundWhileStatement(condition, new BoundExpressionStatement(body)) { IsInfinite = infinite };
    }

    /// <summary>
    /// Binds a loop's body, noting whether a `break` leaves this loop (rather than an inner one). When a loop inside it
    /// says `continue label;`, the body ends with the label that jumps to, so the loop goes round again.
    /// </summary>
    private BoundBlockExpression BindLoopBody(BlockExpressionSyntax body, Token? label, out bool breaks)
    {
        if (label is not null && ReachableLoops().Any(l => l.Label?.Text == label.Text))
            _diagnostics.ReportDuplicateLoopLabel(label.Span, label.Text);

        var frame = new LoopFrame(label);
        _loopDepth++;
        _loops.Add(frame);
        var bound = BindBlock(body);
        _loops.RemoveAt(_loops.Count - 1);
        _loopDepth--;

        breaks = frame.Breaks;
        if (frame.BreakLabel is { } end)
            _loopEnds[label!] = end;
        if (frame.ContinueLabel is not { } next)
            return bound;
        var statements = bound.Trailing is null ? bound.Statements : bound.Statements.Add(new BoundExpressionStatement(bound.Trailing));
        return new BoundBlockExpression(statements.Add(new BoundLabelStatement(next)), null, TypeSymbol.Unit);
    }

    /// <summary>The loops a `break` or `continue` here can name, innermost last.</summary>
    private IEnumerable<LoopFrame> ReachableLoops() => _loops.Skip(_loops.Count - _loopDepth);

    /// <summary>A labelled loop that `break label;` leaves from a loop inside it is followed by the label that jumps to.</summary>
    private BoundStatement AfterLoop(Token? label, BoundStatement loop) =>
        label is not null && _loopEnds.Remove(label, out var end) ? new BoundBlockStatement([loop, new BoundLabelStatement(end)]) : loop;

    private BoundStatement BindFor(ForStatementSyntax syntax)
    {
        BoundExpression lower, upper;
        BoundExpression? step = null;
        TypeSymbol type;
        bool inclusive = false;
        if (syntax.Range is RangeExpressionSyntax { Start: null } or RangeExpressionSyntax { End: null })
        {
            // `for i in ..3`: a slice's open range, which says nowhere to start or stop counting.
            var open = (RangeExpressionSyntax)syntax.Range;
            if (open.Start is not null)
                BindExpression(open.Start);
            if (open.End is not null)
                BindExpression(open.End);
            if (syntax.Step is not null)
                BindExpression(syntax.Step);
            _diagnostics.ReportForRangeNeedsBothEnds(open.Span);
            BindLoopBody(syntax.Body, syntax.Label, out _);
            return new BoundExpressionStatement(new BoundErrorExpression());
        }
        if (syntax.Range is RangeExpressionSyntax { Start: { } start, End: { } end } range && syntax.Deconstruction is null && syntax.Await is null)
        {
            inclusive = range.IsInclusive;
            lower = BindExpression(start);
            upper = BindExpression(end);
            // Characters count as characters ('a'..'z'), but only from one to another: 'a'..122 is an error.
            type = lower.Type == TypeSymbol.Char && upper.Type == TypeSymbol.Char ? TypeSymbol.Char
                 : lower.Type == TypeSymbol.Long || upper.Type == TypeSymbol.Long ? TypeSymbol.Long : TypeSymbol.Int;
            if (syntax.Step is { } stepSyntax)
            {
                // A character range steps by a number of characters; a long step makes a long range.
                step = BindExpression(stepSyntax);
                if (type != TypeSymbol.Char && step.Type == TypeSymbol.Long)
                    type = TypeSymbol.Long;
                step = BindRangeBound(step, type == TypeSymbol.Char ? TypeSymbol.Int : type, stepSyntax.Span);
            }
            lower = BindRangeBound(lower, type, start.Span);
            upper = BindRangeBound(upper, type, end.Span);
            step = CheckRange(syntax, range, lower, upper, step);
        }
        else
        {
            if (syntax.Step is { } stepSyntax)
            {
                BindExpression(stepSyntax);
                _diagnostics.ReportStepNeedsRange(TextSpan.FromBounds(syntax.By!.Span.Start, stepSyntax.Span.End));
            }
            return BindForEach(syntax);
        }

        var outer = _scope;
        _scope = new Scope(outer);
        var variable = Declared(new VariableSymbol(syntax.Variable.Text, type, isMutable: false, VariableKind.LoopVariable), syntax.Variable);
        if (!syntax.Variable.IsMissing)
            _scope.TryDeclare(variable);

        var body = BindLoopBody(syntax.Body, syntax.Label, out bool breaks);
        _scope = outer;

        return new BoundForStatement(variable, lower, upper, inclusive, new BoundExpressionStatement(body), step);
    }

    /// <summary>
    /// A range's constant mistakes: a step of zero (an error), and a loop that can't run (a warning: `5..1`, which counts
    /// up from 5, or `0..10 by -1`). The step, or null for a constant step of one, the plain loop's.
    /// </summary>
    private BoundExpression? CheckRange(ForStatementSyntax syntax, RangeExpressionSyntax range, BoundExpression lower, BoundExpression upper, BoundExpression? step)
    {
        long? stepValue = step is null ? 1 : ConstantInteger(step);
        if (stepValue == 0)
        {
            _diagnostics.ReportZeroStep(syntax.Step!.Span);
            return step;
        }
        if (ConstantInteger(lower) is { } from && ConstantInteger(upper) is { } to && stepValue is { } by)
        {
            bool runs = by > 0 ? (range.IsInclusive ? from <= to : from < to) : (range.IsInclusive ? from >= to : from > to);
            // `0..<0` runs no times too, but says so plainly; only a range that starts past its end is reported.
            if (!runs && from != to)
            {
                var span = syntax.Step is null ? range.Span : TextSpan.FromBounds(range.Span.Start, syntax.Step.Span.End);
                _diagnostics.ReportRangeNeverRuns(span, by > 0
                    ? syntax.Step is null
                        ? "it counts up, and starts past its end. To count down, add 'by -1'."
                        : "it counts up, by a positive step, and starts past its end."
                    : "it counts down, by a negative step, and starts below its end.");
            }
        }
        // A constant step as its value (`-2`, not a negation the lowerer would keep in a variable).
        return stepValue switch
        {
            1 => null,
            { } constant when step!.Type == TypeSymbol.Long => new BoundLiteralExpression(constant, TypeSymbol.Long),
            { } constant => new BoundLiteralExpression((int)constant, TypeSymbol.Int),
            null => step,
        };
    }

    /// <summary>The value of an integer or character constant: <c>5</c>, <c>-1</c>, <c>'a'</c>, <c>int.MaxValue - 1</c>.</summary>
    private static long? ConstantInteger(BoundExpression expression) =>
        ConstantFolding.Constant(expression) is (int or long or char or short or byte or sbyte or ushort or uint) and var value
            ? System.Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture)
            : null;

    private BoundExpression BindRangeBound(BoundExpression bound, TypeSymbol type, TextSpan span)
    {
        if (bound.Type == TypeSymbol.Error || (type == TypeSymbol.Char ? bound.Type == TypeSymbol.Char : bound.Type.IsIntegral && bound.Type != TypeSymbol.Char))
            return Convert(bound, type, span);
        _diagnostics.ReportCannotConvert(span, bound.Type, type);
        return new BoundErrorExpression();
    }

    private BoundStatement BindReturn(ReturnStatementSyntax syntax)
    {
        var function = _return!;
        if (function.IteratorElement is not null)
            _diagnostics.ReportReturnInIterator(syntax.Keyword.Span);
        if (_finallyLoopDepth >= 0)
            _diagnostics.ReportJumpOutOfFinally(syntax.Keyword.Span, "return");

        if (function.Inferred is { } inferred)
        {
            if (syntax.Value is null)
            {
                inferred.Add(TypeSymbol.Unit);
                return new BoundReturnStatement(null);
            }
            var returned = RequireValue(BindExpression(syntax.Value), syntax.Value.Span);
            inferred.Add(returned.Type);
            return new BoundReturnStatement(returned);
        }
        if (syntax.Value is null)
        {
            if (function.Type != TypeSymbol.Unit && function.Type != TypeSymbol.Error)
                _diagnostics.ReportMissingReturnValue(syntax.Keyword.Span, function.Name, function.Type);
            return new BoundReturnStatement(null);
        }

        if (function.Type == TypeSymbol.Unit)
        {
            if (BindExpression(syntax.Value).Type != TypeSymbol.Error)
                _diagnostics.ReportUnexpectedReturnValue(syntax.Value.Span, function.Name);
            return new BoundReturnStatement(null);
        }

        var value = BindExpression(syntax.Value, function.Type);
        value = Convert(RequireValue(value, syntax.Value.Span), function.Type, syntax.Value.Span);
        return new BoundReturnStatement(value);
    }

    /// <summary>
    /// `break` or `continue`, of the innermost loop or (with a label) of the loop around it so labelled. Leaving an outer
    /// loop is a `goto` to a label after it, and going round one again a `goto` to a label at the end of its body.
    /// </summary>
    private BoundStatement BindLoopJump(Token keyword, Token? label)
    {
        bool isBreak = keyword.Kind == TokenKind.BreakKeyword;
        BoundStatement plain = isBreak ? new BoundBreakStatement() : new BoundContinueStatement();
        if (_loopDepth == 0)
        {
            _diagnostics.ReportOutsideLoop(keyword.Span, keyword.Text);
            return plain;
        }

        var loops = ReachableLoops().ToList();
        int depth = label is null ? loops.Count : loops.FindLastIndex(l => l.Label?.Text == label.Text) + 1;
        if (depth == 0)
        {
            _diagnostics.ReportUndefinedLoopLabel(label!.Span, keyword.Text, label.Text);
            return plain;
        }
        if (_finallyLoopDepth >= 0 && depth <= _finallyLoopDepth)
            _diagnostics.ReportJumpOutOfFinally(keyword.Span, keyword.Text);

        var target = loops[depth - 1];
        if (isBreak)
            target.Breaks = true;
        if (depth == loops.Count)
            return plain;
        return new BoundGotoStatement(isBreak
            ? target.BreakLabel ??= new BoundLabel($"{label!.Text}_break")
            : target.ContinueLabel ??= new BoundLabel($"{label!.Text}_continue"));
    }
}
