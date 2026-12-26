using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using Microsoft.EntityFrameworkCore.Storage;
using Piper.Runtime;

namespace Piper.Data;

/// <summary>
/// Lets EF Core translate queries comparing an Option column: <c>c.email == None</c> to <c>"email" IS NULL</c>, and
/// <c>c.email == wanted</c> to <c>"email" = @p</c>, or <c>IS NULL</c> when it's None. EF Core sees Option as an ordinary
/// struct, so on its own it would compare the column with a NULL parameter, which SQL never finds true.
/// <para>
/// Each query is rewritten (<see cref="OptionComparisons"/>) before EF Core takes the variables out of it as parameters,
/// as only then can an Option variable be made a value that's null for None, which EF Core knows to write as
/// <c>IS NULL</c>. That's here, as a query's only way in. Internal to EF Core, as <see cref="PiperStateManager"/>'s base is.
/// </para>
/// </summary>
#pragma warning disable EF1001
internal sealed class PiperQueryCompiler(
    IQueryContextFactory contexts, ICompiledQueryCache cache, ICompiledQueryCacheKeyGenerator keys, IDatabase database,
    IDiagnosticsLogger<DbLoggerCategory.Query> logger, ICurrentDbContext current, IEvaluatableExpressionFilter filter, IModel model)
    : QueryCompiler(contexts, cache, keys, database, logger, current, filter, model)
{
    private readonly IModel _model = model;

    public override TResult Execute<TResult>(Expression query) => base.Execute<TResult>(new OptionComparisons(_model).Visit(query));

    public override TResult ExecuteAsync<TResult>(Expression query, CancellationToken cancellationToken = default) =>
        base.ExecuteAsync<TResult>(new OptionComparisons(_model).Visit(query), cancellationToken);

    public override Func<QueryContext, TResult> CreateCompiledQuery<TResult>(Expression query)
    {
        var options = new OptionComparisons(_model);
        return WithNulls(base.CreateCompiledQuery<TResult>(options.Visit(query)), options.Parameters);
    }

    public override Func<QueryContext, TResult> CreateCompiledAsyncQuery<TResult>(Expression query)
    {
        var options = new OptionComparisons(_model);
        return WithNulls(base.CreateCompiledAsyncQuery<TResult>(options.Visit(query)), options.Parameters);
    }

    /// <summary>
    /// A compiled query's Option parameters are given as it runs, so each one compared is given twice: as it is, and
    /// under another name as a value that's null for None (or, compared with None itself, whether it is).
    /// </summary>
    private static Func<QueryContext, TResult> WithNulls<TResult>(Func<QueryContext, TResult> query, IReadOnlyDictionary<string, (string Parameter, Func<object?, object?> Value)> parameters) =>
        parameters.Count == 0 ? query : context =>
        {
            foreach (var (name, (parameter, value)) in parameters)
                context.Parameters[name] = value(context.Parameters[parameter]);
            return query(context);
        };
}
#pragma warning restore EF1001

/// <summary>
/// Refuses a comparison of an Option column that <see cref="PiperQueryCompiler"/> didn't rewrite, once EF Core has taken
/// the parameters out: it would quietly find nothing for None.
/// </summary>
public sealed class PiperQueries : IQueryExpressionInterceptor
{
    public static PiperQueries Instance { get; } = new();

    public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData)
    {
        new Unseen().Visit(queryExpression);
        return queryExpression;
    }

    private sealed class Unseen : ExpressionVisitor
    {
        protected override Expression VisitBinary(BinaryExpression node)
        {
            if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && (IsParameter(node.Left) || IsParameter(node.Right)))
            {
                throw new InvalidOperationException(
                    "A query compares an optional column with an optional value that Piper can't see in it, so None wouldn't be found. Choose the query by the value: " +
                    "`if wanted is Some(w) { q.Where(c => c.email == Some(w)) } else { q.Where(c => c.email == None) }`.");
            }
            return base.VisitBinary(node);
        }

        private static bool IsParameter(Expression expression) => expression is QueryParameterExpression && OptionComparisons.OptionValueType(expression.Type) is not null;

        // EF Core's own nodes, such as a query's root, have nothing of the program's in them.
        protected override Expression VisitExtension(Expression node) => node;
    }
}

/// <summary>
/// Rewrites a query's comparisons of Option columns, by what each side is:
/// <list type="bullet">
/// <item><c>None</c>: the column's stored value, <c>EF.Property&lt;string&gt;(c, "email")</c>, is compared with null.</item>
/// <item>An Option that isn't from a row, <c>wanted</c> or <c>Some("a@b")</c>: the column as a nullable Option, compared
/// with one that's null for None (<see cref="Nullable{T}(Option{T})"/>), which EF Core makes a parameter, and the column's
/// converter the value in it.</item>
/// <item>A value from a row, <c>i.ownerId == Some(p.id)</c>: the column's stored value is compared with <c>p.id</c> itself.</item>
/// </list>
/// A join by an optional column is made one by such a comparison.
/// </summary>
internal sealed class OptionComparisons(IModel model) : ExpressionVisitor
{
    private static readonly MethodInfo Property = typeof(EF).GetMethod(nameof(EF.Property))!;

    private readonly Dictionary<string, (string Parameter, Func<object?, object?> Value)> _parameters = [];

    /// <summary>The parameters added to a compiled query, by name: the Option parameter each is made from, and how.</summary>
    public IReadOnlyDictionary<string, (string Parameter, Func<object?, object?> Value)> Parameters => _parameters;

    /// <summary><c>Option&lt;T&gt;.Some(x)</c>.</summary>
    private static bool IsSome(Expression expression) =>
        expression is MethodCallExpression { Object: null, Method.Name: "Some" } call && OptionValueType(call.Type) is not null;

    private static bool IsNone(Expression expression) =>
        expression is MemberExpression { Expression: null, Member.Name: "None" } || expression is ConstantExpression { Value: { } constant } &&
        !(bool)constant.GetType().GetProperty("IsSome")!.GetValue(constant)!;

    protected override Expression VisitBinary(BinaryExpression node) =>
        node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual && Comparison(node.NodeType, node.Left, node.Right) is { } comparison
            ? comparison
            : base.VisitBinary(node);

    private Expression? Comparison(ExpressionType operation, Expression left, Expression right)
    {
        if (left.Type != right.Type || OptionValueType(left.Type) is not { } stored)
            return null;
        // Two values of the program's own EF Core works out itself, but for a compiled query's: `wanted == None || …`.
        if ((IsNone(right) ? left : IsNone(left) ? right : null) is QueryParameterExpression asked)
        {
            // Its value alone, with no column beside it, has no type for the database to send it as, so whether it's None is sent.
            var isNone = NullForNone(asked, nameof(IsEmpty), typeof(bool));
            return operation == ExpressionType.Equal ? isNone : Expression.Not(isNone);
        }
        // Two columns are as EF Core has them.
        if ((IsColumn(left) || IsRowValue(left)) == (IsColumn(right) || IsRowValue(right)) && !(IsRowValue(left) || IsRowValue(right)))
            return null;
        // A column and an Option of the program's own keep the column's converter, for the value to be stored as its are.
        if (IsColumn(left) && !UsesRows(right) || IsColumn(right) && !UsesRows(left))
        {
            var nullable = typeof(Nullable<>).MakeGenericType(left.Type);
            return Expression.MakeBinary(operation, Side(left), Side(right));

            Expression Side(Expression side) =>
                IsColumn(side) ? Column(side, nullable)! : IsNone(side) ? Expression.Constant(null, nullable) : NullForNone(side, nameof(Nullable), nullable);
        }
        return StoredValue(left, stored) is { } l && StoredValue(right, stored) is { } r ? Expression.MakeBinary(operation, l, r) : null;
    }

    /// <summary>The value stored for one side of a comparison, null for None; null if it's none of those.</summary>
    private Expression? StoredValue(Expression side, Type stored) =>
        IsNone(side) ? Expression.Constant(null, stored)
        : side is ConditionalExpression choice && UsesRows(choice) ? Chosen(choice, stored)
        : IsColumn(side) ? Column(side, stored)
        : IsRowValue(side) ? Expression.Convert(Visit(((MethodCallExpression)side).Arguments[0]), stored)
        : IsOwn(side) ? NullForNone(side, stored.IsValueType ? nameof(StoredStruct) : nameof(StoredClass), stored)
        : null;

    /// <summary>
    /// `i.who?.Trim()`, which the compiler writes as `i.who.IsSome ? Some(i.who.Value.Trim()) : None`, as the value or null. A
    /// column in it is read as the type it holds (see <see cref="OptionMembers"/>), to suit the values beside it.
    /// </summary>
    private Expression? Chosen(ConditionalExpression choice, Type stored) =>
        Branch(choice.IfTrue, stored) is { } whenTrue && Branch(choice.IfFalse, stored) is { } whenFalse ? Expression.Condition(Visit(choice.Test), whenTrue, whenFalse) : null;

    private Expression? Branch(Expression branch, Type stored) =>
        IsColumn(branch) ? Expression.Convert(Expression.Property(Visit(branch), nameof(Option<int>.Value)), stored) : StoredValue(branch, stored);

    /// <summary>
    /// What a row holds: an entity's property (<c>c.email</c>), a group's key, or the row itself, when a column was selected.
    /// </summary>
    private static bool IsColumn(Expression expression) =>
        expression is ParameterExpression || expression is MemberExpression { Expression: { } target, Member: PropertyInfo or FieldInfo } && UsesRows(target);

    /// <summary>A row's value made an Option, <c>Some(p.id)</c>, or read from one, <c>i.who?.Trim()</c>.</summary>
    private static bool IsRowValue(Expression expression) => (IsSome(expression) || expression is ConditionalExpression) && UsesRows(expression);

    /// <summary>An Option of the program's own, that no row is in: a variable, a function's result, or <c>Some("a@b")</c>.</summary>
    private static bool IsOwn(Expression expression) => !IsNone(expression) && !UsesRows(expression);

    /// <summary>
    /// A column as <paramref name="type"/>: <c>EF.Property&lt;string&gt;(c, "email")</c>. One that isn't a table's own, a
    /// group's key say, has no name for EF Core to find it by, so it can only be a nullable Option; null otherwise.
    /// </summary>
    private Expression? Column(Expression column, Type type) =>
        column is MemberExpression { Expression: { } row, Member.Name: var name } && model.FindEntityType(row.Type)?.FindProperty(name) is not null
            ? Expression.Call(Property.MakeGenericMethod(type), Visit(row), Expression.Constant(name))
        : type == typeof(Nullable<>).MakeGenericType(column.Type) ? Expression.Convert(Visit(column), type)
        : null;

    /// <summary>
    /// An Option of the program's own (or several, of <paramref name="optionType"/>) as <paramref name="type"/>, null for None, by the method here named
    /// <paramref name="method"/>, which EF Core calls to make it a parameter. A compiled query's is a parameter already.
    /// </summary>
    private Expression NullForNone(Expression option, string method, Type type, Type? optionType = null)
    {
        var call = GetType().GetMethods(BindingFlags.Static | BindingFlags.NonPublic).Single(m => m.Name == method).MakeGenericMethod((optionType ?? option.Type).GetGenericArguments());
        if (option is not QueryParameterExpression parameter)
            return Expression.Call(call, option);
        var name = $"{parameter.Name}_{method}";
        _parameters[name] = (parameter.Name, value => call.Invoke(null, [value]));
        return new QueryParameterExpression(name, type);
    }

    internal static Option<T>? Nullable<T>(Option<T> option) => option.IsSome ? option : null;

    internal static bool IsEmpty<T>(Option<T> option) => !option.IsSome;

    internal static T? StoredClass<T>(Option<T> option) where T : class => option.IsSome ? option.Value : null;

    internal static T? StoredStruct<T>(Option<T> option) where T : struct => option.IsSome ? option.Value : null;

    internal static List<Option<T>?> Nullables<T>(IEnumerable<Option<T>> options) => [.. options.Select(Nullable)];

    internal static List<T?> StoredClasses<T>(IEnumerable<Option<T>> options) where T : class => [.. options.Select(StoredClass)];

    internal static List<T?> StoredStructs<T>(IEnumerable<Option<T>> options) where T : struct => [.. options.Select(StoredStruct)];

    protected override Expression VisitMethodCall(MethodCallExpression node)
    {
        if (Join(node) is { } join)
            return join;
        if (Contains(node) is { } contains)
            return contains;
        if (Ordered(node) is { } ordered)
            return ordered;
        return Inlined(node) ?? base.VisitMethodCall(node);
    }

    /// <summary><c>OrderBy(i =&gt; i.who?.Length)</c>, by the value or null: SQL can't order by an Option made in the query.</summary>
    private Expression? Ordered(MethodCallExpression node)
    {
        if (node.Method.DeclaringType != typeof(Queryable) || node.Method.Name is not ("OrderBy" or "OrderByDescending" or "ThenBy" or "ThenByDescending") ||
            node.Arguments is not [var source, UnaryExpression { Operand: LambdaExpression { Body: ConditionalExpression body } by }] ||
            OptionValueType(body.Type) is not { } stored || !UsesRows(body) || Chosen(body, stored) is not { } key)
        {
            return null;
        }
        return Expression.Call(typeof(Queryable), node.Method.Name, [by.Parameters[0].Type, stored], Visit(source), Expression.Quote(Expression.Lambda(key, by.Parameters)));
    }

    /// <summary>
    /// Looking for an Option among others, with None found as any other is:
    /// <list type="bullet">
    /// <item>In the program's own, <c>names.Contains(i.who)</c>, <c>names.Any(n =&gt; n == i.who)</c> or its opposite,
    /// <c>names.All(n =&gt; n != i.who)</c>: they're made
    /// null for None, for EF Core to write <c>IN (…) OR … IS NULL</c>. SQL's <c>IN</c> alone never finds a NULL, and its
    /// <c>NOT IN</c> finds nothing at all when given one.</item>
    /// <item>In a query, <c>db.Issues.Select(i =&gt; i.who).Contains(wanted)</c>: whether any is equal to it.</item>
    /// </list>
    /// </summary>
    private Expression? Contains(MethodCallExpression node)
    {
        var (source, item) = node switch
        {
            { Method.Name: "Contains", Object: { } own, Arguments: [var only] } => (own, only),
            { Method.Name: "Contains", Object: null, Arguments: [var own, var only] } => (own, only),
            { Method.Name: "Any" or "All", Object: null, Arguments: [var own, LambdaExpression { Parameters: [var each], Body: BinaryExpression equal }] }
                when equal.NodeType == (node.Method.Name == "Any" ? ExpressionType.Equal : ExpressionType.NotEqual) =>
                equal.Left == each && !Uses(equal.Right, each) ? (own, equal.Right) : equal.Right == each && !Uses(equal.Left, each) ? (own, equal.Left) : default,
            _ => default,
        };
        if (item is null || OptionValueType(item.Type) is not { } stored || !typeof(IEnumerable<>).MakeGenericType(item.Type).IsAssignableFrom(source.Type))
            return null;
        if (node.Method.DeclaringType == typeof(Queryable))
        {
            if (UsesRows(item))
                return null;
            var row = Expression.Parameter(item.Type, "x");
            return Expression.Call(typeof(Queryable), nameof(Queryable.Any), [item.Type],
                Visit(source), Expression.Quote(Expression.Lambda(Comparison(ExpressionType.Equal, row, item)!, row)));
        }
        // One written out with a row's column in it, or a compiled query's parameter, is each of them compared in turn.
        if (Items(source) is { Count: > 0 } items && items.Any(i => UsesRows(i) || i is QueryParameterExpression))
            return Result(items.Select(i => Comparison(ExpressionType.Equal, i, item) ?? Expression.Equal(Visit(i), Visit(item))).Aggregate(Expression.OrElse));
        if (UsesRows(source))
            return null;
        var (method, type) = IsRowValue(item) ? (stored.IsValueType ? nameof(StoredStructs) : nameof(StoredClasses), stored) : (nameof(Nullables), typeof(Nullable<>).MakeGenericType(item.Type));
        var found = IsRowValue(item) ? StoredValue(item, stored) : IsColumn(item) ? Column(item, type) : null;
        return found is null ? null : Result(Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [type],
            NullForNone(source, method, typeof(List<>).MakeGenericType(type), item.Type), found));

        Expression Result(Expression any) => node.Method.Name == "All" ? Expression.Not(any) : any;

        // What a list or array written in the query holds: `[i.who, None]`.
        static IReadOnlyList<Expression>? Items(Expression list) => list switch
        {
            NewArrayExpression { NodeType: ExpressionType.NewArrayInit } array => array.Expressions,
            ListInitExpression init when init.Initializers.All(i => i.Arguments.Count == 1) => [.. init.Initializers.Select(i => i.Arguments[0])],
            UnaryExpression { NodeType: ExpressionType.Convert } convert => Items(convert.Operand),
            _ => null,
        };
    }

    /// <summary>
    /// A join by an optional column, <c>db.Issues.Join(db.People, i =&gt; i.ownerId, p =&gt; Some(p.id), …)</c>, as each
    /// issue's people whose id is its owner's, which EF Core makes the same <c>INNER JOIN</c>. Given the join itself,
    /// it would find that an Option is never the value it holds. A row whose column is None joins none, as in SQL.
    /// <c>LeftJoin</c> has none of them as one that's null, <c>RightJoin</c> is one the other way round, and <c>GroupJoin</c> is given them all.
    /// </summary>
    private Expression? Join(MethodCallExpression node)
    {
        if (node.Method.DeclaringType != typeof(Queryable) || node.Method.Name is not ("Join" or "LeftJoin" or "RightJoin" or "GroupJoin") || node.Arguments.Count != 5 ||
            node.Method.GetGenericArguments() is not [var outer, var inner, var key, var result] || OptionValueType(key) is not { } stored ||
            Lambda(node.Arguments[2]) is not { } outerKey || Lambda(node.Arguments[3]) is not { } innerKey || Lambda(node.Arguments[4]) is not { } made ||
            JoinedBy(outerKey.Body, stored) is not { } outerValue || JoinedBy(innerKey.Body, stored) is not { } innerValue)
        {
            return null;
        }
        // None on both sides isn't a match, as NULL isn't in a join, though it is in a query's `==`.
        var match = Expression.AndAlso(Expression.NotEqual(outerValue, Expression.Constant(null, stored)), Expression.Equal(outerValue, innerValue));
        // `people.RightJoin(issues, …)` is `issues.LeftJoin(people, …)`, given its rows the other way round.
        if (node.Method.Name == "RightJoin")
        {
            var people = Expression.Call(typeof(Queryable), nameof(Queryable.DefaultIfEmpty), [outer], Expression.Call(typeof(Queryable), nameof(Queryable.Where), [outer],
                Visit(node.Arguments[0]), Expression.Quote(Expression.Lambda(match, outerKey.Parameters))));
            return Expression.Call(typeof(Queryable), nameof(Queryable.SelectMany), [inner, outer, result], Visit(node.Arguments[1]),
                Expression.Quote(Expression.Lambda(typeof(Func<,>).MakeGenericType(inner, typeof(IEnumerable<>).MakeGenericType(outer)), people, innerKey.Parameters)),
                Expression.Quote(Expression.Lambda(Visit(made.Body), made.Parameters[1], made.Parameters[0])));
        }
        Expression matching = Expression.Call(typeof(Queryable), nameof(Queryable.Where), [inner],
            Visit(node.Arguments[1]), Expression.Quote(Expression.Lambda(match, innerKey.Parameters)));
        if (node.Method.Name == "GroupJoin")
        {
            var body = new Replaced(new() { [made.Parameters[0]] = outerKey.Parameters[0], [made.Parameters[1]] = matching }).Visit(Visit(made.Body));
            return Expression.Call(typeof(Queryable), nameof(Queryable.Select), [outer, result],
                Visit(node.Arguments[0]), Expression.Quote(Expression.Lambda(body, outerKey.Parameters)));
        }
        if (node.Method.Name == "LeftJoin")
            matching = Expression.Call(typeof(Queryable), nameof(Queryable.DefaultIfEmpty), [inner], matching);
        var matches = Expression.Lambda(typeof(Func<,>).MakeGenericType(outer, typeof(IEnumerable<>).MakeGenericType(inner)), matching, outerKey.Parameters);
        return Expression.Call(typeof(Queryable), nameof(Queryable.SelectMany), [outer, inner, result],
            Visit(node.Arguments[0]), Expression.Quote(matches), Visit(node.Arguments[4]));

        static LambdaExpression? Lambda(Expression argument) =>
            argument is UnaryExpression { NodeType: ExpressionType.Quote, Operand: LambdaExpression lambda } ? lambda : null;

        Expression? JoinedBy(Expression value, Type type) => IsColumn(value) || IsRowValue(value) ? StoredValue(value, type) : null;
    }

    protected override Expression VisitMember(MemberExpression node)
    {
        // `wanted ?? "nobody"`, of a compiled query's parameter.
        if (node.Expression is QueryParameterExpression option && OptionValueType(option.Type) is { } stored)
        {
            return node.Member.Name switch
            {
                nameof(Option<int>.IsSome) => Expression.Not(NullForNone(option, nameof(IsEmpty), typeof(bool))),
                nameof(Option<int>.Value) => Expression.Convert(NullForNone(option, stored.IsValueType ? nameof(StoredStruct) : nameof(StoredClass), stored), node.Type),
                _ => base.VisitMember(node),
            };
        }
        return Inlined(node) ?? base.VisitMember(node);
    }

    /// <summary>
    /// <c>i.priority ?? Priority.Low</c>: a Piper enum's variant is an object, which EF Core won't keep in a query it selects
    /// from, so it's given as a variable would be.
    /// </summary>
    protected override Expression VisitConditional(ConditionalExpression node) =>
        base.VisitConditional(node.Update(node.Test, Given(node.IfTrue), Given(node.IfFalse)));

    private static Expression Given(Expression value)
    {
        var made = value is UnaryExpression { NodeType: ExpressionType.Convert, Operand: var operand } ? operand : value;
        if (made is not NewExpression { Arguments.Count: 0, Type.BaseType: { } type } || !PiperEnumConverter.IsFieldlessPiperEnum(type) || value.Type != type)
            return value;
        var holder = Activator.CreateInstance(typeof(Holder<>).MakeGenericType(type), Activator.CreateInstance(made.Type))!;
        return Expression.Field(Expression.Constant(holder), nameof(Holder<int>.Value));
    }

    private sealed class Holder<T>(T value)
    {
        public readonly T Value = value;
    }

    /// <summary>
    /// A query of the program's own used in this one (<c>let open = db.Issues.Where(…);</c>, a function's), as what it
    /// asks, as EF Core would make it, but only after this has looked for comparisons.
    /// </summary>
    private Expression? Inlined(Expression node)
    {
        if (!typeof(IQueryable).IsAssignableFrom(node.Type) || UsesRows(node) ||
            node is MethodCallExpression { Method.DeclaringType: { } type } && (type == typeof(Queryable) || type.Assembly == typeof(EF).Assembly || type.Assembly == typeof(RelationalQueryableExtensions).Assembly))
        {
            return null;
        }
        var query = Expression.Lambda<Func<object?>>(Expression.Convert(node, typeof(object))).Compile(preferInterpretation: true)();
        // One that isn't EF Core's (a list's `AsQueryable`) stays as it is.
        return query is IQueryable { Provider: EntityQueryProvider, Expression: var asked } ? Visit(asked) : null;
    }

    // EF Core's own nodes, such as a query's root, have nothing of the program's in them.
    protected override Expression VisitExtension(Expression node) => node;

    /// <summary>
    /// Whether <paramref name="expression"/> refers to a lambda's parameter (a row), or asks another query, so it can't be
    /// read before the query runs.
    /// </summary>
    private static bool UsesRows(Expression expression)
    {
        var finder = new ParameterFinder();
        finder.Visit(expression);
        return finder.Found;
    }

    private static bool Uses(Expression expression, ParameterExpression parameter)
    {
        var replaced = new Replaced(new() { [parameter] = Expression.Parameter(parameter.Type) }).Visit(expression);
        return replaced != expression;
    }

    private sealed class ParameterFinder : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found = true;
            return node;
        }

        protected override Expression VisitMethodCall(MethodCallExpression node)
        {
            Found |= node.Method.DeclaringType == typeof(Queryable);
            return base.VisitMethodCall(node);
        }

        protected override Expression VisitExtension(Expression node)
        {
            Found |= node is QueryRootExpression;
            return node;
        }
    }

    private sealed class Replaced(Dictionary<ParameterExpression, Expression> with) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => with.GetValueOrDefault(node, node);
    }

    /// <summary>For <c>Option&lt;T&gt;</c>, the type its column holds: T for a reference type, <c>T?</c> for a value type.</summary>
    internal static Type? OptionValueType(Type type)
    {
        if (!type.IsGenericType || type.GetGenericTypeDefinition() != typeof(Option<>))
            return null;
        var inner = type.GetGenericArguments()[0];
        return inner.IsValueType ? typeof(Nullable<>).MakeGenericType(inner) : inner;
    }
}
