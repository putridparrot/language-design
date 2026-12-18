using System.Reflection;

namespace Piper.Binding;

/// <summary>
/// Warns about a disposable made here and never disposed (PIP0413): <c>let reader = StreamReader(path);</c> whose
/// variable is only read from (<c>reader.ReadLine()</c>), or a construction whose value is thrown away. The value is
/// taken care of when it's disposed (<c>reader.Dispose()</c>, <c>DisposeAsync</c> or <c>Close</c>), deferred, or used
/// any other way than calling it or reading its members: returned, stored, passed to something (which may own it from
/// then on, as a <c>StreamReader</c> owns its stream), matched, or captured by a lambda. <c>using let</c> needs nothing.
/// Only constructions count, since a method may give a value it still owns (a service provider's, a pool's), and
/// <c>mut</c> variables are left alone, as what they hold changes.
/// </summary>
public sealed partial class Binder
{
    /// <summary>Disposable, but with nothing to release (or, for HttpClient, meant to be kept), as .NET's guidance says.</summary>
    private static readonly HashSet<Type> NeedsNoDisposal =
    [
        typeof(Task), typeof(System.IO.MemoryStream), typeof(System.IO.StringReader), typeof(System.IO.StringWriter),
        typeof(System.Net.Http.HttpClient),
    ];

    private static readonly HashSet<string> DisposingMethods = ["Dispose", "DisposeAsync", "Close"];

    private void CheckUndisposedValues(IEnumerable<BoundFunction> functions)
    {
        foreach (var function in functions)
        {
            if (function.Symbol.DeclaringFile is not { } file)
                continue;
            _diagnostics.CurrentSource = file;

            var made = new List<(VariableSymbol Variable, BoundExpression Construction)>();
            var receivers = new HashSet<BoundVariableExpression>(ReferenceEqualityComparer.Instance);
            var disposed = new HashSet<VariableSymbol>();
            var escaping = new HashSet<BoundVariableExpression>(ReferenceEqualityComparer.Instance);
            var uses = new List<BoundVariableExpression>();

            foreach (var node in BoundTreeWalker.DescendantsAndSelf(function.Body))
            {
                switch (node)
                {
                    case BoundVariableDeclaration { IsUsing: false, Variable: { IsMutable: false } variable, Initializer: { } initializer }
                        when Construction(initializer) is { } construction && NeedsDisposal(construction.Type):
                        made.Add((variable, construction));
                        break;
                    case BoundExpressionStatement { Expression: var dropped }
                        when Construction(dropped) is { } construction && NeedsDisposal(construction.Type) && construction.SourceSpan is { } span:
                        _diagnostics.ReportUndisposed(span, construction.Type, variable: null);
                        break;
                    // A deferred statement or a lambda runs later, so what it does with a variable isn't followed.
                    case BoundDeferStatement or BoundLambdaExpression:
                        escaping.UnionWith(BoundTreeWalker.DescendantsAndSelf(node).OfType<BoundVariableExpression>());
                        break;
                    case BoundVariableExpression use:
                        uses.Add(use);
                        break;
                }

                if (Receiver(node) is { } receiver)
                {
                    receivers.Add(receiver);
                    if (MethodName(node) is { } name && DisposingMethods.Contains(name))
                        disposed.Add(receiver.Variable);
                }
            }

            foreach (var (variable, construction) in made)
            {
                if (disposed.Contains(variable))
                    continue;
                var used = uses.Where(u => u.Variable == variable).ToList();
                if (used.Any(u => escaping.Contains(u) || !receivers.Contains(u)))
                    continue;
                if (construction.SourceSpan is { } span)
                    _diagnostics.ReportUndisposed(span, construction.Type, variable.Name);
            }
        }
    }

    /// <summary>A new object: a Piper class's, or a .NET constructor's.</summary>
    private static BoundExpression? Construction(BoundExpression expression) => expression switch
    {
        BoundConversionExpression conversion => Construction(conversion.Expression),
        BoundObjectCreationExpression creation => creation,
        BoundClrInvocationExpression { Member: ConstructorInfo } creation => creation,
        _ => null,
    };

    private bool NeedsDisposal(TypeSymbol type)
    {
        var clr = ClrTypes.ToClr(type);
        if (clr is not null && (NeedsNoDisposal.Contains(clr) || (clr.IsGenericType && clr.GetGenericTypeDefinition() == typeof(Task<>))))
            return false;
        return (clr is not null && (typeof(IDisposable).IsAssignableFrom(clr) || typeof(IAsyncDisposable).IsAssignableFrom(clr))) ||
               Implements(type, ClrTypeSymbol.For(typeof(IDisposable))) || Implements(type, ClrTypeSymbol.For(typeof(IAsyncDisposable)));
    }

    /// <summary>The variable a call or member access is made on: <c>reader</c> in <c>reader.ReadLine()</c>.</summary>
    private static BoundVariableExpression? Receiver(BoundNode node) => node switch
    {
        BoundMethodCallExpression { Receiver: var receiver } => Unconverted(receiver),
        BoundClrInvocationExpression { Receiver: var receiver } => Unconverted(receiver),
        BoundClrMemberExpression { Receiver: var receiver } => Unconverted(receiver),
        _ => null,
    };

    private static BoundVariableExpression? Unconverted(BoundExpression? expression) => expression switch
    {
        BoundConversionExpression conversion => Unconverted(conversion.Expression),
        BoundVariableExpression variable => variable,
        _ => null,
    };

    private static string? MethodName(BoundNode node) => node switch
    {
        BoundMethodCallExpression call => call.Method.Name,
        BoundClrInvocationExpression { Member: MethodInfo method } => method.Name,
        _ => null,
    };
}
