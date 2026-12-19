namespace Piper.Binding;

/// <summary>
/// What the program shares between threads, once it's bound:
/// <list type="bullet">
/// <item>which classes' fields are guarded by a <c>lock</c> (<see cref="FieldSymbol.IsGuarded"/>), which makes a class
/// with <c>mut</c> fields shareable (<see cref="Sharing"/>);</item>
/// <item>a static field holding what isn't shareable (PIP0421): one value for the whole program, which every thread
/// sees, so a <c>List</c> or a class with unguarded <c>mut</c> fields there can be changed by two at once. A static
/// <c>mut</c> field of a shareable type (<c>static mut issued = 0;</c>) isn't reported: it's the value that's
/// shared, and the data-race check (PIP0387) covers changing it from several threads.</item>
/// </list>
/// </summary>
public sealed partial class Binder
{
    /// <summary>
    /// Marks each private class field that <paramref name="functions"/> use only inside a <c>lock</c>, other than in its
    /// class's constructors. A use in a lambda or local function inside the lock doesn't count: it may run after the
    /// lock is let go. Any lock will do; that it's the same one for a field each time isn't checked.
    /// </summary>
    private static void MarkGuardedFields(IEnumerable<TypeSymbol> types, IEnumerable<BoundFunction> functions)
    {
        var unguarded = new HashSet<FieldSymbol>();
        foreach (var function in functions)
        {
            var constructing = function.Symbol is MethodSymbol { IsConstructor: true } constructor ? constructor.ContainingType.OriginalDefinition : null;
            var locked = LockedNodes(function.Body);
            foreach (var node in BoundTreeWalker.DescendantsAndSelf(function.Body))
            {
                // `this.count`, or `count` in the class's own code, which names the field as a variable.
                var field = node switch
                {
                    BoundFieldAccessExpression access => access.Field,
                    BoundFieldAssignmentExpression assignment => assignment.Field,
                    BoundVariableExpression { Variable.Field: { } named } => named,
                    BoundAssignmentExpression { Variable.Field: { } named } => named,
                    _ => null,
                };
                if (field is not null && !locked.Contains(node) && !ReferenceEquals(field.Owner, constructing))
                    unguarded.Add(field);
            }
        }
        foreach (var @class in types.OfType<ClassSymbol>())
        {
            // A public field or property can be used by code outside the program, which nothing here sees.
            foreach (var field in @class.Fields.Concat(@class.StaticFields))
                field.IsGuarded = !field.IsPublic && !field.IsProtected && !unguarded.Contains(field);
        }
    }

    /// <summary>
    /// The nodes under <paramref name="body"/> that run holding a lock: inside a <c>lock</c> statement's block, but not in
    /// a lambda or local function written there, which may run after the lock is let go.
    /// </summary>
    private static HashSet<BoundNode> LockedNodes(BoundNode body)
    {
        var locked = new HashSet<BoundNode>(ReferenceEqualityComparer.Instance);
        foreach (var @lock in BoundTreeWalker.DescendantsAndSelf(body).OfType<BoundLockStatement>())
        {
            var deferred = BoundTreeWalker.DescendantsAndSelf(@lock.Body)
                .Select(n => n switch { BoundLambdaExpression lambda => lambda.Body, BoundLocalFunctionStatement local => local.Function.Body, _ => null })
                .OfType<BoundNode>()
                .SelectMany(BoundTreeWalker.DescendantsAndSelf)
                .ToHashSet(ReferenceEqualityComparer.Instance);
            locked.UnionWith(BoundTreeWalker.DescendantsAndSelf(@lock.Body).Where(n => !deferred.Contains(n)));
        }
        return locked;
    }

    private void CheckStaticFields(IEnumerable<TypeSymbol> types)
    {
        foreach (var @class in types.OfType<ClassSymbol>())
        {
            foreach (var field in @class.StaticFields.Where(f => (!f.IsProperty || f.IsAutomatic) && !f.IsGuarded))
            {
                if (field.DeclaringFile is not { } file || Sharing.Check(field.Type, SharingLevel.Shareable) is not { } part ||
                    @class.Declaration.Fields.FirstOrDefault(f => f.Name.Text == field.Name) is not { } syntax || syntax.Name.IsGenerated)
                    continue;
                _diagnostics.CurrentSource = file;
                _diagnostics.ReportUnshareableStatic(syntax.Name.Span, field.Name, part);
            }
        }
    }
}
