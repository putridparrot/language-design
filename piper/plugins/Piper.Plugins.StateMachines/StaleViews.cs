using Piper.Binding;
using Piper.Plugins;
using Piper.Text;

namespace Piper.Plugins.StateMachines;

/// <summary>A machine's typestate, as its expansion noted it: each state's view, by class name, and its events.</summary>
internal sealed record Typestate(string Machine, IReadOnlyDictionary<string, IReadOnlySet<string>> Views);

/// <summary>
/// Warns about an event called on a typed view after an earlier event was called on it: the first moved the machine on,
/// so the view is out of date and the second throws. Followed by flow, as definite assignment is, through branches,
/// loops, <c>return</c>, <c>break</c> and <c>throw</c>, for views in local variables, parameters and pattern variables.
/// Reassigning a <c>mut</c> view makes it current again; lambdas and local functions aren't followed.
/// </summary>
internal sealed class StaleViews
{
    private readonly Dictionary<string, (string Machine, IReadOnlySet<string> Events)> _views;
    private readonly PluginAnalysis _analysis;
    private readonly SourceText _file;
    private readonly HashSet<BoundNode> _reported;

    /// <summary>
    /// The views an event was called on, each with that event, on some path to here; null where nothing reaches (after
    /// a <c>return</c>).
    /// </summary>
    private Dictionary<VariableSymbol, string>? _used = [];

    private readonly Stack<(List<Dictionary<VariableSymbol, string>> Breaks, List<Dictionary<VariableSymbol, string>> Continues)> _loops = new();

    private StaleViews(Dictionary<string, (string, IReadOnlySet<string>)> views, PluginAnalysis analysis, SourceText file, HashSet<BoundNode> reported)
    {
        _views = views;
        _analysis = analysis;
        _file = file;
        _reported = reported;
    }

    public static void Check(PluginAnalysis analysis, IReadOnlyList<Typestate> machines)
    {
        if (machines.Count == 0)
            return;
        var views = new Dictionary<string, (string, IReadOnlySet<string>)>(StringComparer.Ordinal);
        foreach (var machine in machines)
        {
            foreach (var (view, events) in machine.Views)
                views[view] = (machine.Machine, events);
        }
        var reported = new HashSet<BoundNode>();
        var program = analysis.Program;
        foreach (var function in program.Functions.Concat(program.Methods).Concat(program.Tests.Select(t => t.Function)))
        {
            // The views' own methods call the machine, never a view.
            if (function.Symbol.DeclaringFile is { } file && !(function.Symbol is MethodSymbol { ContainingType.Name: var owner } && views.ContainsKey(owner)))
                new StaleViews(views, analysis, file, reported).Visit(function.Body);
        }
    }

    private bool IsView(VariableSymbol variable) =>
        variable.Kind is VariableKind.Local or VariableKind.Parameter or VariableKind.PatternVariable &&
        variable.Type is ClassSymbol { Name: var name } && _views.ContainsKey(name);

    private void Visit(BoundNode? node)
    {
        if (node is null || _used is null)
            return;
        switch (node)
        {
            case BoundLambdaExpression or BoundLocalFunctionStatement or BoundDeferStatement:
                break;

            case BoundVariableDeclaration declaration:
                Visit(declaration.Initializer);
                _used?.Remove(declaration.Variable);
                break;

            case BoundAssignmentExpression assignment:
                Visit(assignment.Value);
                _used?.Remove(assignment.Variable);
                break;

            case BoundMethodCallExpression { Receiver: BoundVariableExpression { Variable: var view } } call
                when IsView(view) && _views[((ClassSymbol)view.Type).Name].Events.Contains(call.Method.Name):
                foreach (var argument in call.Arguments)
                    Visit(argument);
                if (_used is null)
                    break;
                if (_used.TryGetValue(view, out var earlier) && call.SourceSpan is { } span && _reported.Add(call))
                {
                    var machine = _views[((ClassSymbol)view.Type).Name].Machine;
                    _analysis.ReportWarning(_file, span,
                        $"'{view.Name}' is out of date here: '{earlier}' was called on it before, which moves the {machine} on, " +
                        $"so this throws. Call '{call.Method.Name}' on the view '{earlier}' gave back.");
                }
                _used[view] = call.Method.Name;
                break;

            case BoundIfStatement statement:
                Branches(statement.Condition, statement.Then, statement.Else);
                break;
            case BoundIfExpression expression:
                Branches(expression.Condition, expression.Then, expression.Else);
                break;
            case BoundConditionalExpression conditional:
                Branches(conditional.Condition, conditional.WhenTrue, conditional.WhenFalse);
                break;

            case BoundMatchExpression match:
            {
                Visit(match.Scrutinee);
                var before = _used;
                Dictionary<VariableSymbol, string>? after = null;
                foreach (var arm in match.Arms)
                {
                    _used = Copy(before);
                    Visit(arm.Guard);
                    Visit(arm.Body);
                    after = Join(after, _used);
                }
                _used = after;
                break;
            }

            case BoundLetElseStatement letElse:
            {
                Visit(letElse.Initializer);
                var matched = Copy(_used);
                Visit(letElse.Else);
                _used = Join(matched, _used);
                break;
            }

            case BoundWhileStatement loop:
                Loop([], loop.Condition, loop.Body);
                break;
            case BoundForStatement loop:
                Loop([loop.Lower, loop.Upper, loop.Step], null, loop.Body);
                break;
            case BoundForEachStatement loop:
                Loop([loop.Collection], null, loop.Body);
                break;

            case BoundTryCatchStatement attempt:
            {
                // A catch can start before anything in the body ran, so it starts from where the body did.
                var before = Copy(_used);
                Visit(attempt.Body);
                var after = _used;
                foreach (var clause in attempt.Catches)
                {
                    _used = Copy(before);
                    Visit(clause.Body);
                    after = Join(after, _used);
                }
                _used = after;
                Visit(attempt.Finally);
                break;
            }

            case BoundReturnStatement { Value: var value }:
                Visit(value);
                _used = null;
                break;
            case BoundThrowStatement { Exception: var exception }:
                Visit(exception);
                _used = null;
                break;
            case BoundThrowExpression { Exception: var exception }:
                Visit(exception);
                _used = null;
                break;
            case BoundBreakStatement:
                if (_loops.TryPeek(out var breaking))
                    breaking.Breaks.Add(_used);
                _used = null;
                break;
            case BoundContinueStatement:
                if (_loops.TryPeek(out var continuing))
                    continuing.Continues.Add(_used);
                _used = null;
                break;

            default:
                foreach (var child in BoundTreeWalker.Children(node))
                    Visit(child);
                break;
        }
    }

    private void Branches(BoundExpression condition, BoundNode then, BoundNode? otherwise)
    {
        Visit(condition);
        var before = Copy(_used);
        Visit(then);
        var afterThen = _used;
        _used = before;
        Visit(otherwise);
        _used = Join(afterThen, _used);
    }

    /// <summary>
    /// A loop's body, run twice so what the end of one pass leaves reaches the start of the next; it's left with what
    /// skipping it, finishing it, or a <c>break</c> leaves.
    /// </summary>
    private void Loop(IEnumerable<BoundExpression?> header, BoundExpression? condition, BoundNode body)
    {
        foreach (var expression in header)
            Visit(expression);
        _loops.Push(([], []));
        var start = _used;
        for (int pass = 0; pass < 2 && start is not null; pass++)
        {
            _used = Copy(start);
            Visit(condition);
            var entered = Copy(_used);
            Visit(body);
            foreach (var next in _loops.Peek().Continues)
                _used = Join(_used, next);
            start = Join(Join(start, entered), _used);
        }
        var (breaks, _) = _loops.Pop();
        _used = start;
        foreach (var exit in breaks)
            _used = Join(_used, exit);
    }

    private static Dictionary<VariableSymbol, string>? Copy(Dictionary<VariableSymbol, string>? used) => used is null ? null : new(used);

    /// <summary>Where two paths meet: a view used on either is used.</summary>
    private static Dictionary<VariableSymbol, string>? Join(Dictionary<VariableSymbol, string>? a, Dictionary<VariableSymbol, string>? b)
    {
        if (a is null)
            return Copy(b);
        if (b is null)
            return Copy(a);
        var joined = new Dictionary<VariableSymbol, string>(a);
        foreach (var (view, @event) in b)
            joined.TryAdd(view, @event);
        return joined;
    }
}
