using System.Collections;
using Piper.Binding;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Diagnostics;

/// <summary>
/// Collects diagnostics from every compiler phase. Each kind of error has its own Report method
/// so codes and wording stay consistent. Codes: PIP00xx lexer, PIP01xx parser, PIP02xx binder, PIP05xx plugins.
/// </summary>
public sealed class DiagnosticBag : IEnumerable<Diagnostic>
{
    private readonly List<Diagnostic> _diagnostics = [];

    public int Count => _diagnostics.Count;

    public bool HasErrors => _diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);

    public IEnumerator<Diagnostic> GetEnumerator() => _diagnostics.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    /// <summary>The file that spans in newly reported diagnostics refer to; set by whichever phase is processing a file.</summary>
    public SourceText? CurrentSource { get; set; }

    /// <summary>Adds diagnostics already reported elsewhere, such as in a trial binding whose result is kept.</summary>
    public void AddRange(IEnumerable<Diagnostic> diagnostics) => _diagnostics.AddRange(diagnostics);

    private void Error(string code, TextSpan span, string message) =>
        _diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Error, span, message) { Source = CurrentSource });

    private void Warning(string code, TextSpan span, string message) =>
        _diagnostics.Add(new Diagnostic(code, DiagnosticSeverity.Warning, span, message) { Source = CurrentSource });

    // Lexer

    public void ReportUnexpectedCharacter(TextSpan span, string text) =>
        Error("PIP0001", span, $"Unexpected character '{text}'.");

    public void ReportUnterminatedString(TextSpan span) =>
        Error("PIP0002", span, "Unterminated string literal.");

    public void ReportRawStringLayout(TextSpan span, string message) =>
        Error("PIP0010", span, message);

    public void ReportInvalidCharacterLiteral(TextSpan span) =>
        Error("PIP0003", span, "A character literal must contain exactly one character, e.g. 'a' or '\\n'.");

    public void ReportInvalidEscapeSequence(TextSpan span, string text) =>
        Error("PIP0004", span, $"Invalid escape sequence '{text}'.");

    public void ReportInvalidNumber(TextSpan span, string text) =>
        Error("PIP0005", span, $"Invalid numeric literal '{text}'.");

    public void ReportInvalidDuration(TextSpan span, string text, string reason) =>
        Error("PIP0011", span, $"Invalid duration '{text}': {reason}.");

    public void ReportUnterminatedComment(TextSpan span) =>
        Error("PIP0006", span, "Unterminated block comment.");

    public void ReportIntegerTooLarge(TextSpan span, string text, string typeName) =>
        Error("PIP0007", span, typeName == "int"
            ? $"Integer literal '{text}' is too large for int; add an 'L' suffix to make it a long."
            : $"Integer literal '{text}' is too large for {typeName}.");

    public void ReportUnterminatedInterpolation(TextSpan span) =>
        Error("PIP0008", span, "Unterminated interpolation; expected '}'. Use '\\{' for a literal brace.");

    public void ReportEmptyInterpolation(TextSpan span) =>
        Error("PIP0009", span, "Empty interpolation '{}'. Use '\\{' for a literal brace.");

    // Parser

    public void ReportExpectedToken(TextSpan span, TokenKind expected, Token actual) =>
        Error("PIP0100", span, $"Expected {SyntaxFacts.Describe(expected)} but found {Describe(actual)}.");

    public void ReportExpectedExpression(TextSpan span, Token actual) =>
        Error("PIP0101", span, $"Expected an expression but found {Describe(actual)}.");

    public void ReportExpectedDeclaration(TextSpan span, Token actual) =>
        Error("PIP0102", span, $"Expected 'fn', 'record', 'class', 'enum', 'trait', 'extend' or 'const' but found {Describe(actual)}.");

    public void ReportExpectedType(TextSpan span, Token actual) =>
        Error("PIP0103", span, $"Expected a type but found {Describe(actual)}.");

    public void ReportUnexpectedTokenInInterpolation(TextSpan span, Token actual) =>
        Error("PIP0104", span, $"Unexpected {Describe(actual)} in interpolation.");

    public void ReportMisplacedDirective(TextSpan span, string directive) =>
        Error("PIP0106", span, directive == "namespace"
            ? "A file can have one 'namespace' declaration, before any other declarations."
            : "'using' directives must come before the file's declarations.");

    public void ReportExpectedPattern(TextSpan span, Token actual) =>
        Error("PIP0105", span, $"Expected a pattern but found {Describe(actual)}.");

    public void ReportUsingDeconstruction(TextSpan span) =>
        Error("PIP0108", span, "A 'using' declaration declares a single variable; it can't deconstruct.");

    /// <summary>A syntax error in a class's body.</summary>
    public void ReportClassMember(TextSpan span, string message) =>
        Error("PIP0109", span, message);

    public void ReportParamsNotAllowed(TextSpan span) =>
        Error("PIP0111", span, "Only a function's or method's last parameter can be 'params'; not a field's, constructor's or indexer's.");

    public void ReportEventType(TextSpan span, TypeSymbol type) =>
        Error("PIP0385", span, $"An event's type is a delegate that returns nothing, such as 'EventHandler', 'EventHandler<T>' or '(string) => unit'; '{type}' isn't one.");

    public void ReportEventRaisedOutside(TextSpan span, string name, string owner) =>
        Error("PIP0386", span, $"Only '{owner}' raises '{name}', in its methods; elsewhere, add a handler with '+=' or remove one with '-='.");

    public void ReportDataRace(TextSpan span, string message) =>
        Warning("PIP0387", span, message);

    public void ReportUnshareableStatic(TextSpan span, string field, string part) =>
        Warning("PIP0421", span, $"'{field}' is static, so every thread shares the one value, but it holds a {part}, which several " +
            "threads at once could corrupt. Use it only inside a 'lock', or use a concurrent collection (ConcurrentDictionary) " +
            "or an immutable one, or keep the state in an instance that one thread owns; if it's a class that's safe by " +
            "means the compiler can't see (Interlocked), mark it [Shareable].");

    /// <summary>A mistake in writing what a function can fail with: <c>_</c> or <c>A | B</c> in the wrong place, and so on.</summary>
    public void ReportErrorSet(TextSpan span, string message) => Error("PIP0422", span, message);

    /// <summary>A call or construction whose condition can't hold on the path it's on, from what the code there knows.</summary>
    public void ReportContractRefuted(TextSpan span, string owner, string kind, string condition, string facts) =>
        Warning("PIP0425", span, $"This always fails: {owner}'s {kind} '{condition}' can't hold, as {facts}.");

    /// <summary>
    /// A ref struct (<c>Span&lt;T&gt;</c>, <c>ReadOnlySpan&lt;T&gt;</c>, <c>Utf8JsonReader</c>) where it can't be: it lives
    /// only on the stack, so it can't be kept anywhere that outlives the call it's in. <paramref name="message"/> says which rule.
    /// </summary>
    public void ReportRefStruct(TextSpan span, string message) => Error("PIP0426", span, message);

    public void ReportNeverFails(TextSpan span, string function) =>
        Warning("PIP0423", span, $"'{function}' never gives back an 'Err', so its error set is empty: it needn't return a Result.");

    public void ReportVariantNotInErrorSet(TextSpan span, VariantSymbol variant, TypeSymbol set) =>
        Error("PIP0424", span, $"'{variant.QualifiedName}' isn't one of the errors here ({set}), so this pattern never matches.");

    public void ReportNullCoalescingAssignmentNotOptional(TextSpan span, TypeSymbol type) =>
        Error("PIP0388", span, $"'??=' sets an optional that has no value, but '{type}' isn't optional.");

    public void ReportBindingInNotPattern(TextSpan span) =>
        Error("PIP0390", span, "A 'not' pattern matches only when its pattern doesn't, so it can't bind variables; use '_' for parts you don't need.");

    public void ReportDuplicateDictionaryKey(TextSpan span, string key) =>
        Error("PIP0395", span, $"The key {key} is already in this dictionary literal.");

    public void ReportDictionaryElement(TextSpan span, string message) =>
        Error("PIP0396", span, message);

    public void ReportRecursiveRecordStruct(TextSpan span, string record, string field) =>
        Error("PIP0394", span, $"'{record}' is a record struct, which holds its fields inline, so it can't hold itself (through '{field}'); make it a 'record', which holds a reference.");

    public void ReportPatternNeverMatches(TextSpan span) =>
        Error("PIP0393", span, "No value matches this pattern.");

    public void ReportDuplicateLoopLabel(TextSpan span, string label) =>
        Error("PIP0391", span, $"A loop around this one is already labelled '{label}'; give this one another name.");

    public void ReportUndefinedLoopLabel(TextSpan span, string keyword, string label) =>
        Error("PIP0392", span, $"No loop around this '{keyword}' is labelled '{label}'.");

    public void ReportNullCoalescingAssignmentTarget(TextSpan span) =>
        Error("PIP0389", span, "'??=' reads its target and may set it again, so the target must be a name, a member of one ('a.b') or an index of one ('a[i]'); put anything longer in a 'let' first.");

    public void ReportLockOnValue(TextSpan span, TypeSymbol type) =>
        Error("PIP0383", span, $"'{type}' values can't be locked: a value is copied, so each lock would hold a different one. Lock an object, such as a 'System.Threading.Lock'.");

    public void ReportAwaitInLock(TextSpan span) =>
        Error("PIP0384", span, "A 'lock' block can't 'await': the lock belongs to a thread, and the code after an await may run on another. Use a 'SemaphoreSlim' and 'await WaitAsync()' instead.");

    public void ReportParamsParameter(TextSpan span, string message) =>
        Error("PIP0382", span, message);

    public void ReportLabelNotOnLoop(TextSpan span, string label) =>
        Error("PIP0112", span, $"Only a loop can be labelled, as in '{label}: for x in xs {{ … }}', for 'break {label};' and 'continue {label};' to name.");

    public void ReportGenericTypeAlias(TextSpan span) =>
        Error("PIP0110", span, "A type alias can't have type parameters, as in C#; name a constructed type instead: 'type Names = List<string>;'.");

    public void ReportInvalidMarkup(TextSpan span, string message) =>
        Error("PIP0114", span, message);

    public void ReportNotAFormField(TextSpan span, string name, string record, IReadOnlyList<string> fields) =>
        Error("PIP0510", span, $"'{name}' isn't a field of {record}, which this form is read into; its fields are {string.Join(", ", fields.Select(f => $"'{f}'"))}.");

    public void ReportNotAField(TextSpan span, string name, string record, IReadOnlyList<string> fields) =>
        Error("PIP0511", span, $"'{name}' isn't a field of {record}; its fields are {string.Join(", ", fields.Select(f => $"'{f}'"))}.");

    public void ReportNotSimulated(TextSpan span, string test, string path, string why) =>
        Warning("PIP0512", span, $"The simulated test '{test}' reaches this{(path.Length == 0 ? "" : $" (through {path})")}, which its simulation can't run: {why}.");

    public void ReportNotDeterministic(TextSpan span, string function, string path, string why, string when = "it's replayed") =>
        Error("PIP0513", span, $"{function} must do the same every time {when}{(path.Length == 0 ? "" : $" (this is reached through {path})")}, but {why}.");

    public void ReportNotMarkup(TextSpan span, TypeSymbol type, bool attribute)
    {
        bool function = type is ClrTypeSymbol { Type.FullName: "System.Delegate" } or ClrTypeSymbol { Type.BaseType.FullName: "System.MulticastDelegate" };
        var hint = type switch
        {
            ClrTypeSymbol { Type.Name: "Task" or "Task`1" or "ValueTask" or "ValueTask`1" } => " Did you mean to await it?",
            _ when function => " Did you mean to call it?",
            _ when type == TypeSymbol.Bool && !attribute => " Show something for it with an if: {if done { <b>done</b> }}.",
            _ => " Make it text first: {value.Name}, or {$\"…\"}.",
        };
        var what = attribute ? "An attribute's value can be text, Html, a bool, or a number, date or other formattable value"
                             : "Markup can hold Html, text (escaped), or a number, date or other formattable value";
        var shown = function ? "function" : $"'{type}'";
        Error("PIP0509", span, $"A {shown} can't be put in markup. {what}; a list of Html, or {{for x in xs {{ … }}}}, for several.{hint}");
    }

    public void ReportUnknownInterpolationKind(TextSpan span, string prefix) =>
        Error("PIP0400", span, $"No kind of string is written '{prefix}$\"…\"'. sql$\"…\" makes an Sql; a library's kind is found by a 'using' of its namespace.");

    public void ReportAmbiguousInterpolationKind(TextSpan span, string prefix, IEnumerable<string> types) =>
        Error("PIP0401", span, $"'{prefix}$\"…\"' could make any of {string.Join(", ", types.Select(t => $"'{t}'"))}; leave out the 'using' of all but one.");

    public void ReportNotInInterpolationKind(TextSpan span, TypeSymbol type, string prefix, string? holds)
    {
        var what = holds is null ? "" : $" Its holes can be {holds}.";
        Error("PIP0402", span, $"A '{type}' can't go in a hole of {prefix}$\"…\".{what}");
    }

    public void ReportSecretInString(TextSpan span) =>
        Error("PIP0407", span, "A Secret can't go in a string's hole: it would show as ***, or, revealed, leak its value into " +
                               "the text (a log, a message, a page). Pass it where it's meant to go; if it's really meant to be here, write .Reveal().");

    public void ReportInterpolationKindFormat(TextSpan span, string prefix, bool alignment) =>
        Error("PIP0403", span, alignment
            ? $"A hole of {prefix}$\"…\" can't have an alignment."
            : $"A hole of {prefix}$\"…\" can't have a format; format the value first: {{value.ToString(\"N2\")}}.");

    public void ReportInvalidInterpolationKind(TextSpan span, TypeSymbol type, string missing) =>
        Error("PIP0404", span, $"'{type}' is marked [InterpolationKind] but has no {missing}, so it can't be made from a string.");

    public void ReportInterpolatedRawSql(TextSpan span, string method, string safe) =>
        Warning("PIP0405", span, $"This interpolated string's holes go into the SQL as text, so '{method}' can be given SQL by whoever supplies them. Use {safe}, whose holes are parameters.");

    public void ReportStringOverloadChosen(TextSpan span, string method, string saferType, string? prefix) =>
        Warning("PIP0406", span, $"'{method}' has an overload taking a {saferType} here, which would check this string's holes, " +
                                 $"but a $\"…\" picks the one taking a string, as in C#. " +
                                 (prefix is null ? $"Make it a {saferType} first to choose it." : $"Write {prefix}$\"…\" to choose it."));

    public void ReportTypeAliasCycle(TextSpan span, string name) =>
        Error("PIP0381", span, $"The type alias '{name}' refers to itself, through its own type or another alias's.");

    public void ReportTupleTooShort(TextSpan span) =>
        Error("PIP0107", span, "A tuple needs at least two elements; for a function type, add a return type, e.g. '(int) => bool'.");

    private static string Describe(Token token) => token.Kind switch
    {
        TokenKind.EndOfFile => "end of file",
        TokenKind.Identifier or TokenKind.IntegerLiteral or TokenKind.DoubleLiteral or TokenKind.DurationLiteral => $"'{token.Text}'",
        _ when token.Text.Length > 0 && token.Text.Length <= 20 => $"'{token.Text}'",
        _ => SyntaxFacts.Describe(token.Kind),
    };

    // Binder

    public void ReportUndefinedName(TextSpan span, string name) =>
        Error("PIP0200", span, $"The name '{name}' does not exist in the current scope.");

    public void ReportDuplicateDeclaration(TextSpan span, string name) =>
        Error("PIP0201", span, $"'{name}' is already declared in this scope.");

    public void ReportCannotConvert(TextSpan span, TypeSymbol from, TypeSymbol to) =>
        Error("PIP0202", span, $"Cannot convert type '{from}' to '{to}'.");

    public void ReportUndefinedBinaryOperator(TextSpan span, string op, TypeSymbol left, TypeSymbol right, string hint = "") =>
        Error("PIP0203", span, $"Operator '{op}' is not defined for types '{left}' and '{right}'.{hint}");

    public void ReportUndefinedUnaryOperator(TextSpan span, string op, TypeSymbol operand) =>
        Error("PIP0204", span, $"Operator '{op}' is not defined for type '{operand}'.");

    public void ReportWrongArgumentCount(TextSpan span, string name, int expected, int actual) =>
        Error("PIP0205", span, $"'{name}' expects {expected} argument{(expected == 1 ? "" : "s")} but was given {actual}.");

    /// <param name="what">A quoted name such as <c>'x'</c>, or "This expression".</param>
    public void ReportNotCallable(TextSpan span, string what) =>
        Error("PIP0206", span, $"{what} is not a function or record and cannot be called.");

    public void ReportCannotAssignImmutable(TextSpan span, VariableSymbol variable) =>
        Error("PIP0207", span, variable.Kind switch
        {
            VariableKind.Parameter => $"Cannot assign to parameter '{variable.Name}'; parameters are immutable.",
            VariableKind.LoopVariable => $"Cannot assign to loop variable '{variable.Name}'.",
            VariableKind.PatternVariable => $"Cannot assign to pattern variable '{variable.Name}'.",
            VariableKind.This => "Cannot assign to 'this'.",
            _ when variable.Field is { IsProperty: true } => $"Cannot assign to property '{variable.Name}' because it has no 'set'.",
            _ => $"Cannot assign to '{variable.Name}' because it is immutable; declare it with 'mut' instead of 'let'.",
        });

    public void ReportInvalidAssignmentTarget(TextSpan span) =>
        Error("PIP0208", span, "The left-hand side of an assignment must be a variable.");

    public void ReportImmutableField(TextSpan span, string field) =>
        Error("PIP0208", span, $"Cannot assign to field '{field}'; record fields are immutable.");

    public void ReportNotAllPathsReturn(TextSpan span, string function) =>
        Error("PIP0209", span, $"Not all code paths in '{function}' return a value.");

    public void ReportConditionNotBool(TextSpan span, TypeSymbol actual) =>
        Error("PIP0210", span, $"A condition must be of type 'bool' but is '{actual}'.");

    public void ReportUndefinedType(TextSpan span, string name) =>
        Error("PIP0211", span, $"The type '{name}' does not exist.");

    public void ReportUnknownMember(TextSpan span, TypeSymbol type, string member) =>
        Error("PIP0212", span, type.IsOption
            ? $"Type '{type}' has no member '{member}'; use '?.{member}' to reach the value inside the optional."
            : $"Type '{type}' has no member '{member}'.");

    public void ReportOutsideLoop(TextSpan span, string keyword) =>
        Error("PIP0213", span, $"'{keyword}' can only be used inside a loop.");

    public void ReportExpressionHasNoValue(TextSpan span) =>
        Error("PIP0214", span, "This expression does not produce a value.");

    public void ReportInvalidUnitUsage(TextSpan span, string what) =>
        Error("PIP0214", span, $"A {what} cannot be of type 'unit'.");

    public void ReportUnexpectedReturnValue(TextSpan span, string function) =>
        Error("PIP0215", span, $"'{function}' returns unit, so 'return' cannot have a value.");

    public void ReportMissingReturnValue(TextSpan span, string function, TypeSymbol type) =>
        Error("PIP0215", span, $"'{function}' must return a value of type '{type}'.");

    public void ReportRangeOutsideFor(TextSpan span) =>
        Error("PIP0216", span, "Ranges can only be used in 'for' loops, and to slice, as in 'xs[1..3]'.");

    public void ReportSpreadWithTwoDots(TextSpan span, string example) =>
        Error("PIP0116", span, $"Piper spreads with '...', as in '{example}'; '..' is a range.");

    public void ReportFromEndOutsideIndex(TextSpan span) =>
        Error("PIP0373", span, "'^' counts from the end of what's indexed, so it's only used in '[…]', as in 'xs[^1]' for the last element.");

    public void ReportCannotCountFromEnd(TextSpan span, TypeSymbol type) =>
        Error("PIP0374", span, $"Can't count from the end of a '{type}': only arrays, strings and .NET types with an int indexer and a Length or Count can be.");

    public void ReportCannotSlice(TextSpan span, TypeSymbol type) =>
        Error("PIP0375", span, $"Can't slice a '{type}': only arrays, strings and .NET types with a 'Slice(int, int)' method and a Length or Count (such as List<T>) can be.");

    public void ReportSliceNotAlone(TextSpan span) =>
        Error("PIP0376", span, "A slice or a '^' index is the only thing in '[…]': 'xs[1..3]', 'xs[^1]'.");

    public void ReportPastTheEnd(TextSpan span) =>
        Error("PIP0377", span, "'^0' is past the end: the last element is '^1'.");

    public void ReportExclusiveRangeWithoutEnd(TextSpan span) =>
        Error("PIP0378", span, "'..<' stops before an end, so it needs one; for the rest from a start, write 'xs[2..]'.");

    public void ReportNameOfNeedsName(TextSpan span) =>
        Error("PIP0380", span, "'nameof' takes a name: a variable, function, type, member or namespace, as in 'nameof(order.Total)'.");

    public void ReportForRangeNeedsBothEnds(TextSpan span) =>
        Error("PIP0379", span, "A 'for' loop's range needs a start and an end, as in 'for i in 0..<n'.");

    public void ReportStepNeedsRange(TextSpan span) =>
        Error("PIP0417", span, "'by' steps through a range of numbers or characters, as in 'for i in 0..<n by 2'; a collection has no step.");

    public void ReportZeroStep(TextSpan span) =>
        Error("PIP0418", span, "A range's step can't be zero: it would never reach its end.");

    public void ReportRangeNeverRuns(TextSpan span, string why) =>
        Warning("PIP0419", span, $"This loop runs no times: {why}");

    public void ReportForRequiresRange(TextSpan span) =>
        Error("PIP0216", span, "A 'for' loop must iterate over a range, e.g. 'for i in 0..10'.");

    public void ReportNotAValue(TextSpan span, string name, string kind) =>
        Error("PIP0217", span, $"'{name}' is a {kind}, not a value.");

    public void ReportInvalidMain(TextSpan span) =>
        Error("PIP0219", span, "'Main' must take no parameters, or one 'string[]' (the command-line arguments), and return unit.");

    public void ReportFieldNamedAsRecord(TextSpan span, string name) =>
        Error("PIP0220", span, $"A field cannot have the same name as its record '{name}'.");

    public void ReportIncompatibleBranches(TextSpan span, TypeSymbol thenType, TypeSymbol elseType, bool conditional = false) =>
        Error("PIP0221", span, conditional
            ? $"The two results of '? :' have incompatible types '{thenType}' and '{elseType}'."
            : $"The 'if' and 'else' branches have incompatible types '{thenType}' and '{elseType}'.");

    public void ReportIncompatibleElements(TextSpan span, TypeSymbol expected, TypeSymbol actual) =>
        Error("PIP0221", span, $"This element has type '{actual}', which is incompatible with the earlier elements' type '{expected}'; give the collection a type if they share one, as in 'let items: List<Shape> = [...]'.");

    public void ReportIncompatibleArms(TextSpan span, TypeSymbol expected, TypeSymbol actual) =>
        Error("PIP0221", span, $"This match arm has type '{actual}', which is incompatible with the earlier arms' type '{expected}'.");

    public void ReportReservedMemberName(TextSpan span, string name) =>
        Error("PIP0222", span, $"'{name}' is reserved (it clashes with a member every record has) and cannot be used here.");

    // Enums and pattern matching

    public void ReportNonExhaustiveMatch(TextSpan span, string missing) =>
        Error("PIP0230", span, $"The match is not exhaustive; '{missing}' is not covered.");

    public void ReportUnreachableArm(TextSpan span) =>
        Warning("PIP0231", span, "This match arm is unreachable; earlier arms already cover every value it matches.");

    public void ReportVariantRequiresArguments(TextSpan span, string variant, string fields) =>
        Error("PIP0232", span, $"Variant '{variant}' has fields and must be constructed with arguments: {variant}({fields}).");

    public void ReportVariantHasNoFields(TextSpan span, string variant) =>
        Error("PIP0232", span, $"Variant '{variant}' has no fields; write '{variant}' without parentheses.");

    public void ReportPatternTypeMismatch(TextSpan span, string pattern, TypeSymbol expected) =>
        Error("PIP0234", span, $"{pattern} cannot match a value of type '{expected}'.");

    public void ReportUnknownVariant(TextSpan span, TypeSymbol enumType, string name) =>
        Error("PIP0235", span, $"Enum '{enumType}' has no variant '{name}'.");

    public void ReportUnknownConstructorPattern(TextSpan span, string name, TypeSymbol expected) =>
        Error("PIP0235", span, $"'{name}' is neither a variant of '{expected}' nor a record.");

    public void ReportPatternArity(TextSpan span, string name, int expected, int actual) =>
        Error("PIP0236", span, $"'{name}' has {expected} field{(expected == 1 ? "" : "s")} but the pattern has {actual}.");

    public void ReportBindingInOrPattern(TextSpan span) =>
        Error("PIP0237", span, "Variables can only be bound inside '|' patterns in a match arm, not in an 'is' test.");

    public void ReportEmptyEnum(TextSpan span, string name) =>
        Error("PIP0238", span, $"Enum '{name}' must have at least one variant.");

    public void ReportVariantNamedAsEnum(TextSpan span, string name) =>
        Error("PIP0238", span, $"A variant cannot have the same name as its enum '{name}'.");

    public void ReportInvalidRangePattern(TextSpan span, TypeSymbol type) =>
        Error("PIP0239", span, $"Range patterns need integer or char bounds, not '{type}'.");

    // Generics, traits and methods

    public void ReportCannotInferTypeArgument(TextSpan span, string parameter, string callee) =>
        Error("PIP0240", span, $"Cannot infer type argument '{parameter}' for '{callee}'; write the type arguments, e.g. '{callee}<int>', or add a type annotation, e.g. 'let x: Option<int> = ...'.");

    public void ReportNotGeneric(TextSpan span, string name) =>
        Error("PIP0241", span, $"'{name}' is not generic and takes no type arguments.");

    public void ReportTypeArgumentCount(TextSpan span, string name, int expected, int actual) =>
        Error("PIP0241", span, $"'{name}' takes {expected} type argument{(expected == 1 ? "" : "s")} but was given {actual}.");

    public void ReportConstraintNotSatisfied(TextSpan span, TypeSymbol argument, TypeSymbol trait, TypeParameterSymbol parameter) =>
        Error("PIP0242", span, $"'{argument}' does not implement '{trait}', which type parameter '{parameter}' requires.");

    public void ReportUnknownMethod(TextSpan span, TypeSymbol type, string name) =>
        Error("PIP0243", span, type.IsOption
            ? $"Type '{type}' has no method '{name}'; use '?.{name}(...)' to call it on the value inside the optional."
            : $"Type '{type}' has no method '{name}'.");

    public void ReportThisOutsideInstanceMethod(TextSpan span) =>
        Error("PIP0244", span, "'this' can only be used inside instance (non-static) methods of a trait or extend block.");

    public void ReportLocalFunction(TextSpan span, string message) =>
        Error("PIP0348", span, message);

    // Classes

    public void ReportInvalidBase(TextSpan span, string message) =>
        Error("PIP0349", span, message);

    public void ReportAbstractInstantiation(TextSpan span, string name) =>
        Error("PIP0350", span, $"'{name}' is abstract, so it can't be made itself; make one of the classes that derive from it.");

    public void ReportPrivateMember(TextSpan span, string member, string owner) =>
        Error("PIP0351", span, $"'{member}' is private to class '{owner}'; mark it 'public' to use it elsewhere.");

    public void ReportInvalidOverride(TextSpan span, string message) =>
        Error("PIP0352", span, message);

    public void ReportAbstractNotImplemented(TextSpan span, string name, string method, string owner) =>
        Error("PIP0353", span, $"'{name}' must override '{method}', which '{owner}' declares abstract, or be abstract itself.");

    public void ReportInvalidClassMember(TextSpan span, string message) =>
        Error("PIP0354", span, message);

    public void ReportInvalidProperty(TextSpan span, string message) =>
        Error("PIP0355", span, message);

    public void ReportPrivateSetter(TextSpan span, string property, string owner, bool isProtected = false) =>
        Error("PIP0356", span, isProtected
            ? $"'{property}' can only be set inside class '{owner}' and classes deriving from it, as its 'set' is protected."
            : $"'{property}' can only be set inside class '{owner}', as its 'set' is private.");

    /// <param name="isPiper">Whether <paramref name="owner"/> is a Piper class, whose constructors can set it too.</param>
    public void ReportInitOnly(TextSpan span, string property, string owner, bool isPiper = true) =>
        Error("PIP0359", span, $"'{property}' has an 'init', so it can only be set while the object is made: in braces after the call that makes it, '{owner}(…) {{ {property}: … }}'" +
            (isPiper ? $", or in a constructor of '{owner}' (or a class deriving from it), on 'this'." : "."));

    public void ReportConflictingVisibility(TextSpan span, string name) =>
        Error("PIP0362", span, $"'{name}' can't be both public and private: 'public' exports it from a library, and 'private' keeps it to its file.");

    public void ReportInternalTypeExposed(TextSpan span, string name, string type) =>
        Error("PIP0363", span, $"'{name}' is public, so it can't mention '{type}', which isn't: code using the library would see '{name}' but not '{type}'. Make '{type}' public too, or '{name}' not.");

    public void ReportInPlaceInitializerNotMember(TextSpan span, string name) =>
        Error("PIP0364", span, $"'{name}' isn't a property or field, so it can't be set up in braces.");

    public void ReportInPlaceInitializerOptional(TextSpan span, string member, TypeSymbol type) =>
        Error("PIP0365", span, $"'{member}' may be None, so its object can't be changed in braces; give it a new one: '{member}: {type}() {{ … }}'.");

    public void ReportInPlaceInitializerValueType(TextSpan span, string member, TypeSymbol type) =>
        Error("PIP0366", span, $"'{member}' is a '{type}', a value type, so changing it in braces would only change a copy; give it a new value: '{member}: …'.");

    public void ReportNotACollection(TextSpan span, string member, TypeSymbol type) =>
        Error("PIP0367", span, $"'{member}' is a '{type}', which isn't a collection (it doesn't implement IEnumerable), so nothing can be added to it in braces.");

    public void ReportCollectionAddUnusable(TextSpan span, string member) =>
        Error("PIP0368", span, $"This element can't be added to '{member}': only a method called 'Add', on it or as an extension, can be.");

    public void ReportRequiredMembersNotSet(TextSpan span, TypeSymbol type, IReadOnlyList<string> members) =>
        Error("PIP0369", span, members.Count == 1
            ? $"'{type}' requires '{members[0]}' to be set when it's made: '{type}(…) {{ {members[0]}: … }}'."
            : $"'{type}' requires {string.Join(", ", members.SkipLast(1).Select(m => $"'{m}'"))} and '{members[^1]}' to be set when it's made: " +
              $"'{type}(…) {{ {string.Join(", ", members.Select(m => $"{m}: …"))} }}'.");

    public void ReportRequiredMemberInPlace(TextSpan span, string member) =>
        Error("PIP0370", span, $"'{member}' is required, so it must be given a value here ('{member}: …'), not changed in braces.");

    public void ReportSettableTraitPropertyNeedsClass(TextSpan span, TypeSymbol type, string property, TypeSymbol trait) =>
        Error("PIP0371", span, $"'{trait}' has a settable property, '{property}', which only a class can implement, with a property of its own; '{type}' has nowhere to store its value.");

    public void ReportCompoundThroughExpression(TextSpan span, string op, string property) =>
        Error("PIP0372", span, $"'{property}' belongs to a trait, so '{op}' reads it and sets it again, which would evaluate the expression before '.' twice; put that in a 'let' first.");

    public void ReportInitializerNeedsCall(TextSpan span, string type) =>
        Error("PIP0360", span, $"An object initializer follows the call that makes the object: '{type}() {{ … }}'.");

    public void ReportInitializerNotConstruction(TextSpan span, TypeSymbol type) =>
        Error("PIP0361", span, type.OriginalDefinition is RecordSymbol
            ? $"A record's fields are given to its constructor, '{type}(…)', not set in braces after it; to change some, copy it: '{{ ...value, field: … }}'."
            : $"Properties can be set in braces only after a call to a class's constructor; this call isn't one, though it gives a '{type}'.");

    public void ReportInvalidConstructor(TextSpan span, string message) =>
        Error("PIP0358", span, message);

    public void ReportProtectedMember(TextSpan span, string member, string owner) =>
        Error("PIP0357", span, $"'{member}' is protected in class '{owner}': only '{owner}' and classes deriving from it can use it, and only through an instance of their own class.");

    public void ReportStaticOutsideExtend(TextSpan span) =>
        Error("PIP0244", span, "'static' can only be used on methods in an extend block; top-level functions are already static.");

    public void ReportStaticMethodOnInstance(TextSpan span, string method, TypeSymbol type) =>
        Error("PIP0244", span, $"'{method}' is static; call it on the type: {type.OriginalDefinition}.{method}(...).");

    public void ReportInstanceMethodCalledStatically(TextSpan span, string method) =>
        Error("PIP0244", span, $"'{method}' is an instance method; call it on a value: value.{method}(...).");

    public void ReportMissingTraitMethod(TextSpan span, TypeSymbol type, string method, TypeSymbol trait) =>
        Error("PIP0245", span, $"'{type}' does not implement '{method}', which trait '{trait}' requires.");

    public void ReportTraitSignatureMismatch(TextSpan span, string method, TypeSymbol trait, string expected) =>
        Error("PIP0246", span, $"'{method}' does not match its declaration in trait '{trait}': expected {expected}.");

    public void ReportInvalidExtendTarget(TextSpan span, string reason) =>
        Error("PIP0247", span, reason);

    public void ReportNotATrait(TextSpan span, string name) =>
        Error("PIP0248", span, $"'{name}' is not a trait.");

    public void ReportInvalidTraitMethod(TextSpan span, string reason) =>
        Error("PIP0250", span, reason);

    public void ReportMissingBody(TextSpan span, string name) =>
        Error("PIP0251", span, $"'{name}' needs a body; only trait methods can be declared without one.");

    public void ReportExistingClrMember(TextSpan span, TypeSymbol type, string name) =>
        Error("PIP0252", span, $"'{type}' already has a member named '{name}', which would hide this method; give the method another name.");

    // Null safety

    public void ReportNullWithoutOptionalType(TextSpan span) =>
        Error("PIP0260", span, "'null' needs an optional type here, e.g. 'let x: int? = null;'. Piper has no null references; 'null' means None.");

    public void ReportRequiresOptional(TextSpan span, string op, TypeSymbol type) =>
        Error("PIP0261", span, op switch
        {
            "?." => $"'?.' needs an optional value but '{type}' is not optional; use '.' instead.",
            "?>" => $"'?>' needs an optional value or a Result but '{type}' is neither; use '|>' instead.",
            _ => $"The left side of '??' must be optional but '{type}' is not.",
        });

    public void ReportIsBindingOutsideCondition(TextSpan span) =>
        Error("PIP0262", span, "Variables bound by 'is' can only be used in an if or while condition (optionally joined with '&&').");

    public void ReportTryOutsideOptionalFunction(TextSpan span, string kind) =>
        Error("PIP0263", span, kind == "Option"
            ? "'?' on an optional value can only be used in a function that returns an optional value."
            : "'?' on a Result can only be used in a function that returns a Result.");

    public void ReportTryOperandNotOptional(TextSpan span, TypeSymbol type) =>
        Error("PIP0263", span, type == TypeSymbol.Bool
            ? $"'?' needs an optional value or a Result, not 'bool'; for a conditional, write 'condition ? a : b'."
            : $"'?' needs an optional value or a Result, not '{type}'.");

    public void ReportBuiltinTypeRedeclared(TextSpan span, string name) =>
        Error("PIP0264", span, $"'{name}' is built into Piper and cannot be redeclared.");

    // Namespaces, visibility and .NET interop

    public void ReportPrivateTypeExposed(TextSpan span, string declaration, string privateType) =>
        Error("PIP0270", span, $"'{declaration}' is visible outside its file but uses '{privateType}', which is private to it; make '{declaration}' private too, or '{privateType}' not private.");

    public void ReportPrivateDeclaration(TextSpan span, string name, string file) =>
        Error("PIP0271", span, $"'{name}' is private to {Path.GetFileName(file)}.");

    public void ReportUnknownNamespace(TextSpan span, string name) =>
        Error("PIP0272", span, $"The namespace '{name}' does not exist (in Piper code or the .NET libraries).");

    public void ReportNotInNamespace(TextSpan span, string name, string @namespace) =>
        Error("PIP0272", span, $"The namespace '{@namespace}' has no member '{name}'.");

    public void ReportAmbiguousImport(TextSpan span, string name, IReadOnlyList<string> namespaces) =>
        Error("PIP0273", span, $"'{name}' is ambiguous: it is imported from {string.Join(" and ", namespaces.Select(n => $"'{n}'"))}. Qualify it, e.g. {namespaces[0]}.{name}.");

    public void ReportMayBeMissing(TextSpan span, TypeSymbol function) =>
        Error("PIP0274", span, $"A '{function}' can't be passed here, as what it's given may be missing. Write a lambda instead, whose parameter for that is optional.");

    public void ReportMissingValue(TextSpan span, TypeSymbol type) =>
        Warning("PIP0427", span, $"Where nothing matches there's no '{type}' to give this, and it has no null to say so: it's the default, such as 0, as if that were found, or a query throws. " +
            "Join to the rows the values come from: the lambda is given an optional row, so 'row?.id' is optional too.");

    public void ReportNullIfEmpty(TextSpan span, TypeSymbol type) =>
        Warning("PIP0428", span, $"With nothing in it, this gives a null as if it were a '{type}'. Use 'LeftJoin', which gives its lambda an optional row, or say what to give: 'DefaultIfEmpty(…)'.");

    public void ReportNoApplicableOverload(TextSpan span, string member, IEnumerable<TypeSymbol> arguments) =>
        Error("PIP0274", span, $"No overload of '{member}' accepts arguments ({string.Join(", ", arguments)}).");

    public void ReportAmbiguousOverload(TextSpan span, string member, IEnumerable<string> candidates) =>
        Error("PIP0275", span, $"The call to '{member}' is ambiguous between: {string.Join("; ", candidates)}.");

    public void ReportDuplicateMain(TextSpan span) =>
        Error("PIP0276", span, "A program can only have one 'Main' function.");

    public void ReportNotAType(TextSpan span, string name, string kind) =>
        Error("PIP0277", span, $"'{name}' is a {kind}, not a type.");

    public void ReportCannotConstruct(TextSpan span, TypeSymbol type) =>
        Error("PIP0278", span, $"'{type}' has no public constructors.");

    // Lambdas, collections and exceptions

    /// <summary>Something an expression-tree lambda (a query's, which a provider such as EF Core reads) can't contain.</summary>
    public void ReportNotInExpressionTree(TextSpan span, string what) =>
        Error("PIP0397", span, $"This lambda is an expression tree (a query a provider such as EF Core translates, to SQL say), which can't contain {what}.");

    public void ReportCannotInferLambda(TextSpan span) =>
        Error("PIP0280", span, "Can't infer this lambda's parameter types; annotate them, e.g. '(x: int) => …', or use it where a function type is expected.");

    public void ReportLambdaParameterCount(TextSpan span, TypeSymbol delegateType, int expected, int actual) =>
        Error("PIP0281", span, $"A '{delegateType}' takes {expected} parameter{(expected == 1 ? "" : "s")} but the lambda has {actual}.");

    public void ReportLambdaParameterType(TextSpan span, string name, TypeSymbol expected, TypeSymbol actual) =>
        Error("PIP0281", span, $"Lambda parameter '{name}' is declared as '{actual}' but must be '{expected}' here.");

    public void ReportNotIterable(TextSpan span, TypeSymbol type) =>
        Error("PIP0282", span, $"A 'for' loop needs a range (0..10) or a collection, but '{type}' is neither.");

    public void ReportNotAnException(TextSpan span, TypeSymbol type) =>
        Error("PIP0283", span, $"'{type}' is not an exception type (it doesn't derive from System.Exception).");

    public void ReportJumpOutOfFinally(TextSpan span, string keyword) =>
        Error("PIP0284", span, $"'{keyword}' cannot leave a finally or defer block.");

    public void ReportNotIndexable(TextSpan span, TypeSymbol type) =>
        Error("PIP0285", span, $"'{type}' cannot be indexed.");

    public void ReportReadOnlyMember(TextSpan span, string member) =>
        Error("PIP0285", span, $"'{member}' cannot be assigned; it has no public setter.");

    public void ReportUnreachableCatch(TextSpan span) =>
        Error("PIP0287", span, "This catch clause is unreachable: an earlier clause already catches its exceptions.");

    public void ReportCannotInferCollection(TextSpan span) =>
        Error("PIP0286", span, "Can't infer the element type of an empty collection; add a type annotation, e.g. 'let xs: List<int> = [];'.");

    public void ReportArrayOfNullDefaults(TextSpan span, TypeSymbol element, bool skipsInvariants = false) =>
        Error("PIP0288", span, $"An array of '{element}' can't be created empty, as its elements would be {(skipsInvariants ? $"all-zero values that skip '{element}''s invariants" : "null")}; use a collection literal ([…]), Enumerable.Repeat(value, n).ToArray(), or an array of '{element}?'.");

    public void ReportCannotDeconstruct(TextSpan span, TypeSymbol type, int count) =>
        Error("PIP0289", span, $"A '{type}' can't be deconstructed into {count} parts; tuples, records and .NET types with a matching Deconstruct method can.");

    public void ReportDuplicateTupleName(TextSpan span, string name) =>
        Error("PIP0290", span, $"Tuple element name '{name}' is used more than once.");

    public void ReportReservedTupleName(TextSpan span, string name) =>
        Error("PIP0290", span, $"'{name}' can't name a tuple element: Item1, Item2, … are reserved for element positions.");

    public void ReportMisplacedOut(TextSpan span) =>
        Error("PIP0291", span, "'out' can only pass a variable to a .NET method's out parameter; Piper functions return several values as a tuple instead.");

    public void ReportMisplacedRef(TextSpan span) =>
        Error("PIP0311", span, "'ref' can only pass a variable to a .NET method's ref parameter.");

    public void ReportInvalidRefTarget(TextSpan span) =>
        Error("PIP0312", span, "'ref' needs a variable declared with 'mut', or an element of an array, since .NET may write to it.");

    public void ReportEventMisused(TextSpan span, string name) =>
        Error("PIP0313", span, $"'{name}' is an event: add a handler with '+=' or remove one with '-='.");

    public void ReportTraitImplementedTwice(TextSpan span, TypeSymbol type, TypeSymbol first, TypeSymbol second) =>
        Error("PIP0314", span, $"'{type}' already implements '{first}', so it can't implement '{second}' too: a type implements each generic trait once, since its methods can't be overloaded.");

    public void ReportTraitInheritsItself(TextSpan span, string trait) =>
        Error("PIP0315", span, $"Trait '{trait}' inherits from itself.");

    public void ReportTraitMethodRedeclared(TextSpan span, string method, TypeSymbol parent) =>
        Error("PIP0316", span, $"'{method}' is already declared by '{parent}', which this trait inherits; a trait can override an inherited method only by giving it a body with the same signature.");

    public void ReportTraitMethodInheritedTwice(TextSpan span, string method, TypeSymbol first, TypeSymbol second) =>
        Error("PIP0317", span, $"This trait inherits '{method}' from both '{first}' and '{second}', so calls to it would be ambiguous.");

    public void ReportUnsupportedInterface(TextSpan span, TypeSymbol @interface) =>
        Error("PIP0318", span, $"'{@interface}' can't be implemented in Piper: only interfaces whose members are all instance methods, without ref or out parameters or type parameters of their own, can.");

    public void ReportStaticTraitAsType(TextSpan span, TypeSymbol trait) =>
        Error("PIP0319", span, $"'{trait}' has static methods, so it can only be a bound ('T: {trait}'), not the type of a value.");

    public void ReportStaticTraitMethodCall(TextSpan span, string method, TypeSymbol type) =>
        Error("PIP0320", span, $"Static method '{method}' can't be called on trait '{type}' itself; call it on a type that implements the trait, or a type parameter bounded by it.");

    public void ReportAmbiguousTraitOverride(TextSpan span, string method, TypeSymbol first, TypeSymbol second, string where) =>
        Error("PIP0321", span, $"'{first}' and '{second}' both override '{method}', so neither is the most specific; override it {where}.");

    public void ReportListPatternType(TextSpan span, TypeSymbol type) =>
        Error("PIP0322", span, $"A list pattern can't match a value of type '{type}'; it needs an array, a string, a List or another .NET collection with a Count and an indexer.");

    public void ReportSlicePattern(TextSpan span, string problem) =>
        Error("PIP0323", span, problem);

    public void ReportPropertyPatternType(TextSpan span, TypeSymbol type) =>
        Error("PIP0324", span, $"A property pattern can't match a value of type '{type}'; it needs a record, an enum variant or a .NET type.");

    public void ReportDuplicateProperty(TextSpan span, string name) =>
        Error("PIP0325", span, $"'{name}' is matched more than once in this pattern.");

    public void ReportNullablePropertyPattern(TextSpan span, string name) =>
        Error("PIP0326", span, $"'{name}' can be null, which a property pattern can't match; read it into a variable (an optional) and match that.");

    public void ReportRelationalPatternType(TextSpan span, string op, TypeSymbol type) =>
        Error("PIP0327", span, $"A '{op}' pattern can't match a value of type '{type}'; relational patterns need a number or a char.");

    public void ReportEmptyRelationalPattern(TextSpan span, TypeSymbol type) =>
        Error("PIP0328", span, $"This pattern matches no '{type}' values.");

    public void ReportContractBroken(TextSpan span, string owner, string kind, string condition) =>
        Error("PIP0340", span, $"This call breaks {owner}'s {kind} '{condition}'.");

    public void ReportInvalidRequires(TextSpan span, string problem) =>
        Error("PIP0341", span, problem);

    public void ReportNotPatchable(TextSpan span, TypeSymbol type) =>
        Error("PIP0416", span, $"Patch<…> takes a record declared in Piper, without type parameters and not a newtype, named as it's declared (not through an alias); '{type}' isn't one.");

    public void ReportRequiresMoreThanTrait(TextSpan span, string method, TypeSymbol trait, IReadOnlyList<string> traitConditions) =>
        Warning("PIP0415", span, $"'{method}' implements {trait}'s, so code calling it through {trait} may not know to meet this condition, " +
                                 (traitConditions.Count == 0
                                     ? $"which {trait}'s doesn't have. Put it on {trait}'s method, which all its implementations then check."
                                     : $"which isn't one of {trait}'s ({string.Join(", ", traitConditions.Select(c => $"'{c}'"))}). Put it on {trait}'s method, or leave it out: the trait's are checked here already."));

    public void ReportInvalidDefault(TextSpan span, string problem) =>
        Error("PIP0345", span, problem);

    public void ReportNamedArgument(TextSpan span, string problem) =>
        Error("PIP0346", span, problem);

    public void ReportLetElse(TextSpan span, string problem) =>
        Error("PIP0343", span, problem);

    public void ReportRefutableLet(TextSpan span, string missing, string statement) =>
        Error("PIP0347", span, $"This pattern doesn't match '{missing}', so 'let' needs an else: {statement} else {{ ... }};");

    public void ReportIrrefutableLetElse(TextSpan span) =>
        Warning("PIP0344", span, "This pattern always matches, so the else block never runs; use a plain 'let'.");

    public void ReportInvalidAlignment(TextSpan span) =>
        Error("PIP0342", span, "An interpolation's alignment, after ',', must be a whole number, such as {name,-10}.");

    public void ReportInvalidOperator(TextSpan span, string problem) =>
        Error("PIP0339", span, problem);

    public void ReportUnknownSimulationSetting(TextSpan span, string name, IEnumerable<string> settings) =>
        Error("PIP0520", span, $"'{name}' isn't a setting of a simulated test; its settings are {string.Join(", ", settings.Select(s => $"'{s}'"))}.");

    public void ReportDuplicateSimulationSetting(TextSpan span, string name) =>
        Error("PIP0521", span, $"'{name}' is set twice.");

    public void ReportSimulationRunsInPropertyTest(TextSpan span) =>
        Error("PIP0522", span, "A simulated property test says how many cases with 'runs' after 'for (…)': each case is one run.");

    public void ReportInvalidTestRuns(TextSpan span) =>
        Error("PIP0115", span, "A property test's 'runs' is how many cases must pass, a whole number above 0: runs 500.");

    public void ReportInterpolatedTestName(TextSpan span) =>
        Error("PIP0337", span, "A test's name must be a plain string, without interpolation.");

    public void ReportOpenTestRange(TextSpan span) =>
        Error("PIP0398", span, "A property test's range needs a start and an end, such as 1..100.");

    public void ReportTestRangeType(TextSpan span, string parameter, TypeSymbol type) =>
        Error("PIP0399", span, $"A range gives integers or chars, but '{parameter}' is a '{type}'; give it a collection to choose from instead.");

    public void ReportDuplicateTest(TextSpan span, string name) =>
        Error("PIP0338", span, $"There's already a test named \"{name}\".");

    public void ReportAssertEqualTypes(TextSpan span, TypeSymbol expected, TypeSymbol actual) =>
        Error("PIP0336", span, $"AssertEqual compares values of one type, but got '{expected}' and '{actual}'.");

    public void ReportReservedName(TextSpan span, string name) =>
        Error("PIP0335", span, name == "requires" ? "'requires' is a keyword, so it can't be used as a name." : $"'{name}' is reserved for future use, so it can't be used as a name.");

    public void ReportUnknownAttribute(TextSpan span, string name) =>
        Error("PIP0329", span, $"There's no attribute type '{name}' (or '{name}Attribute'); attributes are .NET types deriving from System.Attribute. Is a 'using' missing?");

    public void ReportAttributeArgument(TextSpan span, string problem) =>
        Error("PIP0330", span, problem);

    public void ReportAttributeTarget(TextSpan span, string attribute, string what, System.AttributeTargets validOn) =>
        Error("PIP0331", span, $"'{attribute}' can't be applied to {what}; it's valid on: {validOn}.");

    public void ReportNotAnAttributeClass(TextSpan span, string attribute, string what) =>
        Error("PIP0331", span, $"'{attribute}' can't be applied to {what}, unless it's a class that derives from System.Attribute.");

    public void ReportCompilersAttribute(TextSpan span, string attribute, string instead) =>
        Error("PIP0331", span, $"'{attribute}' can't be written: the C# compiler adds it itself, where it's needed.{instead}");

    public void ReportMisplacedAttribute(TextSpan span, string attribute, string why) =>
        Error("PIP0331", span, $"'{attribute}' can't be applied here: {why}.");

    public void ReportConditionalAsValue(TextSpan span, string name, string parameters) =>
        Error("PIP0523", span, $"'{name}' is [Conditional], so calls to it can be left out, and it can't be used as a value. Call it in a lambda: '({parameters}) => {name}({parameters})'.");

    public void ReportUnknownAttributeTarget(TextSpan span, string target, string what, IReadOnlyList<string> allowed) =>
        Error("PIP0514", span, $"'{target}:' isn't an attribute target for {what}; use {string.Join(" or ", allowed.Select(a => $"'{a}:'"))}.");

    public void ReportDuplicateAttribute(TextSpan span, string attribute) =>
        Error("PIP0332", span, $"'{attribute}' can only be applied once here.");

    public void ReportObsolete(TextSpan span, string name, string? message, bool isError)
    {
        var text = message is null ? $"'{name}' is obsolete." : $"'{name}' is obsolete: {message}";
        if (isError)
            Error("PIP0334", span, text);
        else
            Warning("PIP0333", span, text);
    }

    public void ReportConstantOverflow(TextSpan span) =>
        Error("PIP0292", span, "This constant expression overflows. Constant arithmetic is checked, as in C#; use a long or a variable if wrapping around is intended.");

    public void ReportNotConstant(TextSpan span, string reason) =>
        Error("PIP0411", span, reason);

    public void ReportConstantCycle(TextSpan span, string name) =>
        Error("PIP0412", span, $"The value of the constant '{name}' depends on itself.");

    public void ReportConstantDivisionByZero(TextSpan span) =>
        Error("PIP0293", span, "Division by constant zero.");

    public void ReportNotDisposable(TextSpan span, TypeSymbol type, string requiredInterface) =>
        Error("PIP0294", span, $"'{type}' can't be used with 'using': it doesn't implement System.{requiredInterface}.");

    public void ReportNotAsyncIterable(TextSpan span, TypeSymbol type) =>
        Error("PIP0302", span, $"'await for' needs an IAsyncEnumerable<T>, but '{type}' isn't one.");

    public void ReportCannotCast(TextSpan span, TypeSymbol from, TypeSymbol to) =>
        Error("PIP0295", span, $"Cannot cast '{from}' to '{to}'.");

    public void ReportOrPatternBinding(TextSpan span, string name, string problem) =>
        Error("PIP0296", span, $"'{name}' {problem}: each alternative of a '|' pattern must bind the same variables, with the same types.");

    public void ReportInvalidAsyncReturnType(TextSpan span, string what, TypeSymbol type) =>
        Error("PIP0297", span, $"An async {what} must return Task, Task<T>, ValueTask or ValueTask<T>, not '{type}'.");

    public void ReportUnclosedShellQuote(TextSpan span, char quote) =>
        Error("PIP0414", span, $"This {quote} isn't closed, so the command's words can't be told apart: close it, or put the text in a hole, which is one argument whatever it holds.");

    public void ReportUndisposed(TextSpan span, TypeSymbol type, string? variable) =>
        Warning("PIP0413", span, variable is null
            ? $"This {type} is made and dropped without being disposed: keep it with 'using let x = …;', or dispose it."
            : $"'{variable}' holds a {type} that's never disposed: declare it with 'using let', write 'defer {variable}.Dispose();', or hand it to what should own it.");

    public void ReportUnobservedTask(TextSpan span, TypeSymbol type) =>
        Warning("PIP0409", span, $"Nothing waits for this {type}, so if it fails, its exception is lost: 'await' it, start it in a TaskScope (scope.Start) to run alongside, or write 'let _ = …;' to drop it on purpose.");

    public void ReportScopeEscapes(TextSpan span, string scope) =>
        Warning("PIP0410", span, $"'{scope}' outlives its TaskScope.Run here, but once Run has finished it can't start tasks, and cancelling it does nothing: use it inside the body, or pass it to the functions the body calls.");

    public void ReportAsyncWithoutAwait(TextSpan span, string what) =>
        Warning("PIP0298", span, $"This async {what} has no 'await', so it runs synchronously.");

    public void ReportAwaitOutsideAsync(TextSpan span) =>
        Error("PIP0299", span, "'await' can only be used in an async function or lambda; mark it 'async' and return a Task.");

    public void ReportNotAwaitable(TextSpan span, TypeSymbol type) =>
        Error("PIP0300", span, $"A '{type}' can't be awaited; await a Task, a ValueTask, or anything with a GetAwaiter() method.");

    public void ReportAsyncWithoutBody(TextSpan span) =>
        Error("PIP0301", span, "A required trait method can't be 'async'; mark the implementations async instead.");
    public void ReportInvalidIteratorType(TextSpan span, TypeSymbol type, bool isAsync) =>
        Error("PIP0303", span, isAsync
            ? $"An async function that yields must return IAsyncEnumerable<T> or IAsyncEnumerator<T>, not '{type}'."
            : $"A function that yields must return IEnumerable<T> or IEnumerator<T> (or IAsyncEnumerable<T> if async), not '{type}'.");

    public void ReportYieldOutsideIterator(TextSpan span) =>
        Error("PIP0304", span, "'yield' can only be used in a function's body (a lambda can't be an iterator), as in C#.");

    public void ReportReturnInIterator(TextSpan span) =>
        Error("PIP0305", span, "An iterator can't 'return'; use 'yield return value;' to produce a value or 'yield break;' to stop.");

    public void ReportYieldInTry(TextSpan span, string where) =>
        Error("PIP0306", span, $"'yield' can't be used {where}, as in C#.");
    public void ReportSpreadNotRecord(TextSpan span, TypeSymbol type) =>
        Error("PIP0307", span, $"Only a record can be spread into a copy ({{ ...value, field: … }}); '{type}' isn't one.");

    public void ReportFieldUpdatedTwice(TextSpan span, string field) =>
        Error("PIP0308", span, $"Field '{field}' is set more than once.");

    public void ReportStringEnum(TextSpan span, string problem) =>
        Error("PIP0517", span, problem);

    public void ReportInvalidRegex(TextSpan span, string problem) =>
        Error("PIP0518", span, $"This regex isn't valid: {problem}");

    public void ReportRegexPattern(TextSpan span, string problem) =>
        Error("PIP0519", span, problem);

    public void ReportNestedUpdateNeedsValue(TextSpan span, string path) =>
        Error("PIP0515", span, $"'{path}' needs a value: '{path}: …'. Only a field written alone takes the variable of its name.");

    public void ReportCantUpdateItem(TextSpan span, string field, TypeSymbol type) =>
        Error("PIP0420", span, $"'{field}' is a '{type}', whose items a spread can't update: that needs an immutable collection, " +
            "which gives a changed copy with SetItem (ImmutableList, ImmutableArray, ImmutableDictionary). Set '" + field + "' itself instead.");

    public void ReportNestedUpdateNotRecord(TextSpan span, string field, TypeSymbol type) =>
        Error("PIP0516", span, type.IsOption
            ? $"'{field}' is optional ('{type}'), so its fields can't be updated in a spread; it may hold no record. Set '{field}' itself, from a match or '?.'."
            : $"'{field}' is a '{type}', not a record, so its fields can't be updated in a spread.");

    public void ReportSpreadNotEnumerable(TextSpan span, TypeSymbol type) =>
        Error("PIP0309", span, $"Only a sequence (an IEnumerable<T>) can be spread into a collection ([...items]); '{type}' isn't one.");

    public void ReportSpreadElementConversion(TextSpan span, TypeSymbol from, TypeSymbol to) =>
        Error("PIP0310", span, $"Can't spread '{from}' items into a collection of '{to}'.");

    public void ReportEmptyRangePattern(TextSpan span) =>
        Error("PIP0239", span, "This range pattern is empty: its lower bound is above its upper bound (or equal to it, with '..<').");

    // Plugins

    public void ReportPluginLoadFailed(string path, string reason) =>
        Error("PIP0500", default, $"Can't load plugin '{path}': {reason}");

    public void ReportPluginKeywordInvalid(string plugin, string keyword) =>
        Error("PIP0501", default, $"Plugin '{plugin}' can't add the keyword '{keyword}': a plugin keyword must be a name that isn't already a Piper keyword or reserved word.");

    public void ReportPluginKeywordClash(string keyword, string first, string second) =>
        Error("PIP0502", default, $"Plugins '{first}' and '{second}' both add the keyword '{keyword}'.");

    /// <summary>An error a plugin found in its own syntax.</summary>
    public void ReportPluginError(TextSpan span, string plugin, string message) =>
        Error("PIP0503", span, $"{message} ({plugin})");

    public void ReportPluginFailed(TextSpan span, string plugin, string keyword, string reason) =>
        Error("PIP0504", span, $"Plugin '{plugin}' failed while reading '{keyword}': {reason}");

    /// <summary>A warning a plugin's analysis found.</summary>
    public void ReportPluginWarning(TextSpan span, string plugin, string message) =>
        Warning("PIP0505", span, $"{message} ({plugin})");

    public void ReportPluginAnalysisFailed(string plugin, string reason) =>
        Error("PIP0506", default, $"Plugin '{plugin}' failed while analyzing the program: {reason}");

    /// <summary>A marker decorator where the type decorator that reads it isn't.</summary>
    public void ReportMarkerUnread(TextSpan span, string plugin, string marker, string readBy) =>
        Error("PIP0508", span, $"'{marker}' (plugin '{plugin}') only means something on a member of a class with [{readBy}].");

    /// <summary>A decorator on something it can't rewrite: <paramref name="accepts"/> says what it can.</summary>
    public void ReportDecoratorMisplaced(TextSpan span, string plugin, string decorator, string accepts, string what) =>
        Error("PIP0507", span, $"The decorator '{decorator}' (plugin '{plugin}') can only be used on {accepts}, not {what}.");
}
