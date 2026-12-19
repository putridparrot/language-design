using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace Piper.Binding;

/// <summary>Walks a bound tree by reflection, finding every node under a node, including those inside tuples and lists.</summary>
public static class BoundTreeWalker
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new();

    public static IEnumerable<BoundNode> DescendantsAndSelf(BoundNode node)
    {
        var pending = new Stack<object>();
        pending.Push(node);
        while (pending.TryPop(out var current))
        {
            switch (current)
            {
                case BoundNode bound:
                    yield return bound;
                    foreach (var property in Properties.GetOrAdd(bound.GetType(), ChildProperties))
                    {
                        if (property.GetValue(bound) is { } child)
                            pending.Push(child);
                    }
                    break;
                // A local function's body.
                case BoundFunction function:
                    pending.Push(function.Body);
                    break;
                case ITuple tuple:
                    for (int i = 0; i < tuple.Length; i++)
                    {
                        if (tuple[i] is { } element)
                            pending.Push(element);
                    }
                    break;
                case IEnumerable when current.GetType().GetProperty("IsDefault")?.GetValue(current) is true:
                    break;
                case IEnumerable items and not string:
                    foreach (var item in items)
                    {
                        if (item is not null)
                            pending.Push(item);
                    }
                    break;
            }
        }
    }

    /// <summary>
    /// The nodes directly under <paramref name="node"/>, in the order its type declares them (for most nodes, the order
    /// they're evaluated in), with lists and tuples opened up; a local function gives its body.
    /// </summary>
    public static IEnumerable<BoundNode> Children(BoundNode node)
    {
        foreach (var property in Properties.GetOrAdd(node.GetType(), ChildProperties))
        {
            foreach (var child in Flatten(property.GetValue(node)))
                yield return child;
        }

        static IEnumerable<BoundNode> Flatten(object? value)
        {
            switch (value)
            {
                case BoundNode bound:
                    yield return bound;
                    break;
                case BoundFunction function:
                    yield return function.Body;
                    break;
                case ITuple tuple:
                    for (int i = 0; i < tuple.Length; i++)
                    {
                        foreach (var item in Flatten(tuple[i]))
                            yield return item;
                    }
                    break;
                case IEnumerable when value.GetType().GetProperty("IsDefault")?.GetValue(value) is true:
                    break;
                case IEnumerable items and not string:
                    foreach (var element in items)
                    {
                        foreach (var item in Flatten(element))
                            yield return item;
                    }
                    break;
            }
        }
    }

    /// <summary>Whether a lambda or local function under <paramref name="node"/> uses <paramref name="variable"/>, so captures it.</summary>
    public static bool IsCapturedIn(VariableSymbol variable, BoundNode node) =>
        DescendantsAndSelf(node)
            .Select(n => n switch { BoundLambdaExpression lambda => lambda.Body, BoundLocalFunctionStatement local => local.Function.Body, _ => null })
            .OfType<BoundNode>()
            .Any(body => DescendantsAndSelf(body).Any(n => n is BoundVariableExpression { Variable: var used } && used == variable));

    /// <summary>The properties that can hold nodes: of a node type, or a list or tuple (which may hold them).</summary>
    private static PropertyInfo[] ChildProperties(Type type) =>
        [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetIndexParameters().Length == 0 && p.Name != nameof(BoundNode.SourceSpan) &&
                        (typeof(BoundNode).IsAssignableFrom(p.PropertyType) || p.PropertyType == typeof(BoundFunction) ||
                         (typeof(IEnumerable).IsAssignableFrom(p.PropertyType) && p.PropertyType != typeof(string)) ||
                         typeof(ITuple).IsAssignableFrom(p.PropertyType)))];
}
