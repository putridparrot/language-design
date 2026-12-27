using System.Collections.Immutable;
using Piper.Plugins;
using Piper.Syntax;
using Piper.Text;

namespace Piper.Binding;

public sealed partial class Binder
{
    /// <param name="expected">
    /// The type the context wants, if known (a variable's annotation, a parameter, the return type).
    /// It is only a hint, used to infer type arguments such as the T in <c>let x: Option&lt;Int&gt; = Option.None;</c>;
    /// callers still convert the result.
    /// </param>
    private BoundExpression BindExpression(ExpressionSyntax syntax, TypeSymbol? expected = null)
    {
        var bound = BindExpressionCore(syntax, expected);
        bound.SourceSpan ??= syntax.Span;
        // Code a plugin wrote isn't in the source, so the editor learns nothing from it (it has the construct's span).
        if (!syntax.IsGenerated)
            _semantic?.AddExpression(_file.Source, syntax.Span, bound.Type, _scope);
        return bound;
    }

    private BoundExpression BindExpressionCore(ExpressionSyntax syntax, TypeSymbol? expected) => syntax switch
    {
        LiteralExpressionSyntax s => BindLiteral(s),
        RegexExpressionSyntax s => BindRegex(s),
        InterpolatedStringExpressionSyntax s => BindInterpolatedString(s, expected),
        NullLiteralExpressionSyntax s => BindNull(s, expected),
        NamedArgumentSyntax s => BindMisplacedNamedArgument(s, expected),
        NameExpressionSyntax s => BindName(s, expected),
        IsExpressionSyntax s => BindIs(s, allowBindings: false),
        ConditionalAccessExpressionSyntax s => BindConditionalAccess(s),
        ImplicitReceiverSyntax => _implicitReceivers.Peek(),
        TryExpressionSyntax s => BindTry(s),
        LambdaExpressionSyntax s => BindLambda(s, expected),
        IndexExpressionSyntax s => BindIndex(s),
        CollectionExpressionSyntax s => BindCollection(s, expected),
        TupleExpressionSyntax s => BindTuple(s, expected),
        RecordSpreadExpressionSyntax s => BindRecordSpread(s, expected),
        ObjectInitializerExpressionSyntax s => BindObjectInitializer(s, expected),
        NestedInitializerSyntax or CollectionInitializerSyntax => BindUncheckedInPlaceInitializer(syntax),
        ThrowExpressionSyntax s => BindThrow(s),
        AwaitExpressionSyntax s => BindAwait(s),
        OutArgumentSyntax s => ReportMisplacedOut(s),
        RefArgumentSyntax s => ReportMisplacedRef(s),
        UnaryExpressionSyntax s => BindUnary(s),
        CastExpressionSyntax s => BindCast(s),
        BinaryExpressionSyntax s => BindBinary(s),
        RangeExpressionSyntax s => BindRange(s),
        TypeOfExpressionSyntax s => BindTypeOf(s),
        NameOfExpressionSyntax s => BindNameOf(s),
        MarkupFormSyntax s => BindMarkupForm(s),
        MarkupComponentSyntax s => BindMarkupComponent(s, expected),
        AssignmentExpressionSyntax s => BindAssignment(s),
        CallExpressionSyntax s => BindCall(s, expected),
        PipeExpressionSyntax s => BindPipe(s, expected),
        MemberAccessExpressionSyntax s => BindMemberAccess(s, expected),
        ParenthesizedExpressionSyntax s => BindExpression(s.Expression, expected),
        IfExpressionSyntax s => BindIf(s, expected),
        MatchExpressionSyntax s => BindMatch(s, expected),
        BlockExpressionSyntax s => BindBlock(s, expected),
        ErrorExpressionSyntax => new BoundErrorExpression(),
        _ => throw new InvalidOperationException($"Unexpected expression {syntax.GetType().Name}"),
    };

    private static BoundExpression BindLiteral(LiteralExpressionSyntax syntax) => syntax.Value switch
    {
        int value => new BoundLiteralExpression(value, TypeSymbol.Int),
        long value => new BoundLiteralExpression(value, TypeSymbol.Long),
        uint value => new BoundLiteralExpression(value, TypeSymbol.UInt),
        ulong value => new BoundLiteralExpression(value, TypeSymbol.ULong),
        float value => new BoundLiteralExpression(value, TypeSymbol.Float),
        decimal value => new BoundLiteralExpression(value, TypeSymbol.Decimal),
        double value => new BoundLiteralExpression(value, TypeSymbol.Double),
        char value => new BoundLiteralExpression(value, TypeSymbol.Char),
        string value => new BoundLiteralExpression(value, TypeSymbol.String),
        bool value => new BoundLiteralExpression(value, TypeSymbol.Bool),
        TimeSpan value => new BoundLiteralExpression(value, ClrTypeSymbol.For(typeof(TimeSpan))),
        _ => new BoundErrorExpression(),
    };

    private BoundExpression BindName(NameExpressionSyntax syntax, TypeSymbol? expected = null)
    {
        var name = syntax.Identifier;
        if (name.IsMissing)
            return new BoundErrorExpression();
        if (name.Text == "base")
            return BindBase(name);

        return BindSymbolAsValue(_scope.Lookup(name.Text), name, syntax.Span, expected, syntax.TypeArguments);
    }

    /// <summary>
    /// `{ ...p, y: 5, height }`: a copy of the record `p` with the named fields replaced, as C#'s `p with { … }`.
    /// The result has p's type; each value converts to its field's type (for a generic record, as instantiated).
    /// </summary>
    private BoundExpression BindRecordSpread(RecordSpreadExpressionSyntax syntax, TypeSymbol? expected)
    {
        var source = RequireValue(BindExpression(syntax.Source, expected), syntax.Source.Span);
        var record = source.Type.OriginalDefinition as RecordSymbol;
        if (record is null && source.Type != TypeSymbol.Error)
            _diagnostics.ReportSpreadNotRecord(syntax.Source.Span, source.Type);
        if (record is null)
        {
            foreach (var update in syntax.Updates)
                BindUpdateValueForDiagnostics(update);
            return new BoundErrorExpression();
        }

        // `address.city: x` reads the source's address to copy it, so a source that isn't a variable is held in one,
        // to be evaluated once. So is one with an item to update (`cells[i]: x`), which the update reads by name.
        BoundVariableDeclaration? held = null;
        var receiver = source;
        var updates = syntax.Updates;
        bool items = updates.Any(u => !u.Tail.IsEmpty);
        if ((updates.Any(u => !u.Path.IsEmpty) && source is not BoundVariableExpression) || items)
        {
            var variable = new VariableSymbol(items ? $"spread#{_spreadNames++}" : "spread", source.Type, isMutable: false, VariableKind.Temporary);
            held = new BoundVariableDeclaration(variable, source);
            receiver = new BoundVariableExpression(variable);
        }
        var outer = _scope;
        if (items)
        {
            _scope = new Scope(outer);
            _scope.TryDeclare(held!.Variable);
            updates = WithItemUpdates(updates, held.Variable.Name);
        }
        try
        {
            var copy = BindSpreadUpdates(receiver, record, [.. updates.Select(u => (u, 0))]);
            return held is null ? copy : new BoundBlockExpression([held], copy, copy.Type);
        }
        finally
        {
            _scope = outer;
        }
    }

    /// <summary>The names of the variables a spread updating items holds its source, keys and collections in, which no program can write.</summary>
    private int _spreadNames;

    /// <summary>
    /// <paramref name="updates"/> with those of a collection's items (<c>cells[i].worker: "a"</c>) made updates of the
    /// collection's field, to a copy with the items changed by its <c>SetItem</c>, as an immutable collection is
    /// changed: <c>cells: { let k = i; source.cells.SetItem(k, { ...source.cells[k], worker: "a" }) }</c>. Updates of one
    /// collection share a copy, and of one item (by the same key, as written) a copy of the item. Each item is read from
    /// the collection as the spread found it. <paramref name="source"/> names the variable holding the spread's source.
    /// </summary>
    private ImmutableArray<FieldUpdateSyntax> WithItemUpdates(ImmutableArray<FieldUpdateSyntax> updates, string source)
    {
        var result = new List<FieldUpdateSyntax>();
        var done = new HashSet<string>();
        foreach (var update in updates)
        {
            if (update.Tail.IsEmpty)
            {
                result.Add(update);
                continue;
            }
            // The collection's field, by its path: every update of an item of it, wherever written, goes in one.
            string Where(FieldUpdateSyntax u) => string.Join(".", [u.Name.Text, .. u.Path.Select(p => p.Text)]);
            var where = Where(update);
            if (!done.Add(where))
                continue;
            var group = updates.Where(u => !u.Tail.IsEmpty && Where(u) == where).ToList();

            // The collection as the spread found it: `source.cells`, written by the compiler.
            ExpressionSyntax collection = Name(source, update.Name.Span);
            foreach (var field in (Token[])[update.Name, .. update.Path])
                collection = new MemberAccessExpressionSyntax(field.Span, collection, field with { IsGenerated = true });

            var trialType = TypeSymbol.Error;
            TrialDiagnostics(() => trialType = BindExpression(collection).Type);
            if (trialType != TypeSymbol.Error && !UpdatesItems(trialType))
            {
                _diagnostics.ReportCantUpdateItem(update.Tail[0].Span, where, trialType);
                foreach (var other in group)
                    BindItemUpdateForDiagnostics(other.Tail, other.Value);
                continue;
            }
            var value = ItemsUpdated(collection, [.. group.Select(u => (u.Tail, u.Value, u.Span))], update.Span);
            result.Add(new FieldUpdateSyntax(update.Span, update.Name, value) { Path = update.Path });
        }
        return [.. result];
    }

    /// <summary>
    /// <paramref name="collection"/> with the items the <paramref name="updates"/> name (each path starting with its
    /// index) changed: a block that takes each key once and calls <c>SetItem</c> for each item, in the order written.
    /// </summary>
    private ExpressionSyntax ItemsUpdated(
        ExpressionSyntax collection, List<(ImmutableArray<SpreadStepSyntax> Tail, ExpressionSyntax? Value, TextSpan Span)> updates, TextSpan span)
    {
        var template = new SyntaxTemplate(span);
        var statements = ImmutableArray.CreateBuilder<StatementSyntax>();
        ExpressionSyntax current = collection;
        foreach (var item in updates.GroupBy(u => _file.Source.ToString(u.Tail[0].Index!.Span)))
        {
            var members = item.ToList();
            var key = $"spread#{_spreadNames++}";
            statements.Add(template.Statement("let $key = $index;", ("key", key), ("index", members[0].Tail[0].Index!)));
            // The item as the collection held it, `collection[key]`.
            var read = new IndexExpressionSyntax(span, SyntaxTemplate.Generated(collection), [Name(key, span)]);
            var rests = members.Select(m => (Tail: m.Tail[1..], m.Value, m.Span)).ToList();

            ExpressionSyntax? changed;
            if (rests.FindIndex(r => r.Tail.IsEmpty) is var whole and >= 0)
            {
                // The whole item replaced: then nothing else of it can be.
                foreach (var other in rests.Where((_, i) => i != whole))
                {
                    _diagnostics.ReportFieldUpdatedTwice(other.Span, $"{Text(collection)}[{item.Key}]");
                    BindItemUpdateForDiagnostics(other.Tail, other.Value);
                }
                changed = rests[whole].Value;
                if (changed is null)
                    _diagnostics.ReportNestedUpdateNeedsValue(rests[whole].Span, $"{Text(collection)}[{item.Key}]");
            }
            else if (rests.All(r => r.Tail[0].Index is not null))
            {
                // An item that's a collection: `rows[r][c]: x`.
                changed = ItemsUpdated(read, rests, span);
            }
            else
            {
                // An item that's a record: a spread of it, whose updates may update items in turn.
                var fields = rests.Where(r => r.Tail[0].Field is not null).Select(r =>
                {
                    var path = r.Tail.Skip(1).TakeWhile(s => s.Field is not null).Select(s => s.Field!).ToImmutableArray();
                    return new FieldUpdateSyntax(r.Span, r.Tail[0].Field!, r.Value) { Path = path, Tail = r.Tail[(1 + path.Length)..] };
                }).ToImmutableArray();
                foreach (var other in rests.Where(r => r.Tail[0].Field is null))
                {
                    _diagnostics.ReportFieldUpdatedTwice(other.Span, $"{Text(collection)}[{item.Key}]");
                    BindItemUpdateForDiagnostics(other.Tail, other.Value);
                }
                changed = new RecordSpreadExpressionSyntax(span, read, fields);
            }
            if (changed is null)
                continue;
            var next = $"spread#{_spreadNames++}";
            statements.Add(template.Statement("let $next = $items.SetItem($key, $item);",
                ("next", next), ("items", SyntaxTemplate.Generated(current)), ("key", key), ("item", changed)));
            current = Name(next, span);
        }
        return new BlockExpressionSyntax(span, statements.ToImmutable(), current);

        string Text(ExpressionSyntax e) => e switch
        {
            MemberAccessExpressionSyntax member => member.Target is NameExpressionSyntax { Identifier.Text: var t } && t.StartsWith("spread#")
                ? member.Member.Text
                : $"{Text(member.Target)}.{member.Member.Text}",
            IndexExpressionSyntax index => $"{Text(index.Target)}[…]",
            _ => "",
        };
    }

    /// <summary>A name the compiler wrote, for one of its own variables.</summary>
    private static NameExpressionSyntax Name(string name, TextSpan span) =>
        new(span, new Token(TokenKind.Identifier, span, name, null) { IsGenerated = true });

    /// <summary>
    /// Whether a spread can update an item of a <paramref name="type"/>: one with an indexer and a <c>SetItem</c> that
    /// gives a changed copy, as .NET's immutable collections have (<c>ImmutableList</c>, <c>ImmutableArray</c>,
    /// <c>ImmutableDictionary</c>).
    /// </summary>
    private static bool UpdatesItems(TypeSymbol type) =>
        (type.OriginalDefinition as ClrTypeSymbol ?? type as ClrTypeSymbol)?.Type
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
            .Any(m => m.Name == "SetItem" && m.GetParameters().Length == 2) == true;

    /// <summary>Binds what an item update that goes nowhere holds, for its own errors: its indexes and value.</summary>
    private void BindItemUpdateForDiagnostics(ImmutableArray<SpreadStepSyntax> tail, ExpressionSyntax? value)
    {
        foreach (var step in tail)
        {
            if (step.Index is { } index)
                BindExpression(index);
        }
        if (value is not null)
            BindExpression(value);
    }

    /// <summary>
    /// A copy of <paramref name="receiver"/>, a <paramref name="record"/>, with the fields its updates name at
    /// <c>Depth</c> along their paths changed: <c>address.city: x</c> at depth 0 changes <c>address</c> to a copy of
    /// <c>receiver.address</c> with <c>city: x</c>, so updates of one record within it share a copy.
    /// </summary>
    private BoundRecordSpreadExpression BindSpreadUpdates(BoundExpression receiver, RecordSymbol record,
        List<(FieldUpdateSyntax Update, int Depth)> updates)
    {
        static Token At((FieldUpdateSyntax Update, int Depth) u) => u.Depth == 0 ? u.Update.Name : u.Update.Path[u.Depth - 1];
        static bool IsLast((FieldUpdateSyntax Update, int Depth) u) => u.Depth == u.Update.Path.Length;

        var changed = ImmutableArray.CreateBuilder<(FieldSymbol, BoundExpression)>();
        foreach (var group in updates.GroupBy(u => At(u).Text))
        {
            var name = At(group.First());
            var field = name.IsMissing ? null : record.Fields.FirstOrDefault(f => f.Name == name.Text);
            if (field is null)
            {
                if (!name.IsMissing)
                    _diagnostics.ReportUnknownMember(name.Span, receiver.Type, name.Text);
                foreach (var (update, _) in group)
                    BindUpdateValueForDiagnostics(update);
                continue;
            }

            // A field is set once: by a value, or by updates of the record in it, not both.
            var members = group.ToList();
            var first = members.FindIndex(IsLast) is var whole and >= 0 ? whole : 0;
            foreach (var (other, i) in members.Select((m, i) => (m, i)).Where(p => p.i != first && (IsLast(p.m) || IsLast(members[first]))))
            {
                _diagnostics.ReportFieldUpdatedTwice(At(other).Span, field.Name);
                BindUpdateValueForDiagnostics(other.Update);
            }

            var fieldType = TypeSubstitution.FieldType(field, receiver.Type);
            if (IsLast(members[first]))
            {
                var update = members[first].Update;
                // `height` alone means `height: height`; `address.city` alone has no variable to mean.
                if (update.Value is null && !update.Path.IsEmpty)
                {
                    _diagnostics.ReportNestedUpdateNeedsValue(update.Span, string.Join(".", [update.Name.Text, .. update.Path.Select(p => p.Text)]));
                    continue;
                }
                var valueSyntax = update.Value ?? new NameExpressionSyntax(update.Name.Span, update.Name);
                var value = RequireValue(BindExpression(valueSyntax, fieldType), valueSyntax.Span);
                changed.Add((field, Convert(value, fieldType, valueSyntax.Span)));
                continue;
            }

            if (fieldType.OriginalDefinition is not RecordSymbol inner)
            {
                if (fieldType != TypeSymbol.Error)
                    _diagnostics.ReportNestedUpdateNotRecord(name.Span, field.Name, fieldType);
                foreach (var (update, _) in members)
                    BindUpdateValueForDiagnostics(update);
                continue;
            }
            var current = new BoundFieldAccessExpression(receiver, field, fieldType);
            changed.Add((field, BindSpreadUpdates(current, inner, [.. members.Select(m => (m.Update, m.Depth + 1))])));
        }
        return new BoundRecordSpreadExpression(receiver, changed.ToImmutable());
    }

    /// <summary>Binds an update's value that has nowhere to go, for its own errors.</summary>
    private void BindUpdateValueForDiagnostics(FieldUpdateSyntax update)
    {
        if (update.Value is { } value)
            BindExpression(value);
        else if (update.Path.IsEmpty && !update.Name.IsMissing)
            BindExpression(new NameExpressionSyntax(update.Name.Span, update.Name));
    }

    /// <summary>
    /// `Window() { Title: "x", Width: 640 }`: a new object with some of its properties and fields set, as C#'s object
    /// initializers. Each is set as `w.Title = "x"` would be (so private setters and read-only properties are reported),
    /// except that `init` properties can be set here too.
    /// </summary>
    private BoundExpression BindObjectInitializer(ObjectInitializerExpressionSyntax syntax, TypeSymbol? expected)
    {
        BoundExpression creation;
        if (syntax.Creation is CallExpressionSyntax call)
        {
            var outer = _initializedCreation;
            _initializedCreation = call;
            creation = RequireValue(BindExpression(syntax.Creation, expected), syntax.Creation.Span);
            _initializedCreation = outer;
        }
        else
        {
            // `Window { … }`: binding the type name as a value would only say it isn't one.
            var typeName = syntax.Creation is MemberAccessExpressionSyntax qualified ? qualified.Member.Text : ((NameExpressionSyntax)syntax.Creation).Identifier.Text;
            _diagnostics.ReportInitializerNeedsCall(syntax.Creation.Span, typeName);
            creation = new BoundErrorExpression();
        }

        bool constructs = creation is BoundObjectCreationExpression or BoundClrInvocationExpression { Member: System.Reflection.ConstructorInfo };
        if (!constructs && creation.Type != TypeSymbol.Error)
            _diagnostics.ReportInitializerNotConstruction(syntax.Creation.Span, creation.Type);

        var initialized = new VariableSymbol("initialized", creation.Type, isMutable: false, VariableKind.Temporary);
        var members = BindInitializerMembers(syntax.Members, initialized, constructs);
        if (!constructs)
            return new BoundErrorExpression();

        // A required member changed in place hasn't been given a value, as C# requires.
        var required = RequiredMembersOf(creation);
        foreach (var member in syntax.Members)
        {
            if (member.Value is NestedInitializerSyntax or CollectionInitializerSyntax && required.Contains(member.Name.Text))
                _diagnostics.ReportRequiredMemberInPlace(member.Name.Span, member.Name.Text);
        }
        CheckRequiredMembers(creation, syntax.Creation.Span, [.. syntax.Members.Select(m => m.Name.Text)]);
        return new BoundObjectInitializerExpression(creation, members);
    }

    /// <summary>
    /// Reports the .NET <c>required</c> members of the object <paramref name="creation"/> makes (C# 11) that aren't
    /// among those <paramref name="set"/> by its initializer, if it makes one.
    /// </summary>
    private void CheckRequiredMembers(BoundExpression creation, TextSpan span, ImmutableArray<string> set)
    {
        var missing = RequiredMembersOf(creation).Except(set).ToList();
        if (missing.Count > 0)
            _diagnostics.ReportRequiredMembersNotSet(span, creation.Type, missing);
    }

    /// <summary>
    /// The required members whoever makes an object this way must set: none unless <paramref name="creation"/> is a
    /// constructor call, and none if the constructor sets them itself (<c>[SetsRequiredMembers]</c>). A Piper class has
    /// those of the .NET class it derives from.
    /// </summary>
    private static string[] RequiredMembersOf(BoundExpression creation) => creation switch
    {
        BoundClrInvocationExpression { Member: System.Reflection.ConstructorInfo constructor } when !RequiredMembers.AreSetBy(constructor) =>
            RequiredMembers.Of(constructor.DeclaringType!),
        BoundObjectCreationExpression { Class.SetsRequiredMembers: false } =>
            RequiredMembers.Of(TypeSubstitution.ClrBaseOf(creation.Type).Type),
        _ => [],
    };

    /// <summary>
    /// The members of an initializer, each bound as an assignment through <paramref name="initialized"/>, a stand-in
    /// for the object being set up. When <paramref name="check"/> is false (there's no such object) the values are
    /// only bound, for their own errors. Its `init` properties can be set only if it's being <paramref name="made"/>:
    /// in C#, not those of an object a nested initializer changes.
    /// </summary>
    private ImmutableArray<(string Member, BoundExpression Value)> BindInitializerMembers(
        ImmutableArray<FieldUpdateSyntax> syntax, VariableSymbol initialized, bool check, bool made = true)
    {
        var (outerInitializing, members, seen) = (_initializing, ImmutableArray.CreateBuilder<(string, BoundExpression)>(), new HashSet<string>());
        _initializing = made ? initialized : null;
        _implicitReceivers.Push(new BoundVariableExpression(initialized));
        foreach (var member in syntax)
        {
            var value = member.Value ?? new ErrorExpressionSyntax(member.Name.Span);
            if (!check || member.Name.IsMissing)
            {
                BindExpression(value);
                continue;
            }
            if (!seen.Add(member.Name.Text))
                _diagnostics.ReportFieldUpdatedTwice(member.Name.Span, member.Name.Text);

            var target = new MemberAccessExpressionSyntax(member.Name.Span, new ImplicitReceiverSyntax(new TextSpan(member.Name.Span.Start, 0)), member.Name);
            if (value is NestedInitializerSyntax or CollectionInitializerSyntax)
            {
                if (BindInPlaceInitializer(target, value) is var (name, inPlace))
                    members.Add((name, inPlace));
                continue;
            }

            var equals = new Token(TokenKind.Equals, new TextSpan(member.Name.Span.End, 0), "=");
            switch (BindAssignment(new AssignmentExpressionSyntax(member.Span, target, equals, value)))
            {
                case BoundFieldAssignmentExpression field:
                    members.Add((field.Field.Name, field.Value));
                    break;
                case BoundClrAssignmentExpression { Target: BoundClrMemberExpression clr, CompoundOperator: null } assignment:
                    members.Add((clr.Member.Name, assignment.Value));
                    break;
            }
        }
        _implicitReceivers.Pop();
        _initializing = outerInitializing;
        return members.ToImmutable();
    }

    /// <summary>
    /// `Font: { Size: 12 }` or `Items: { "a", "b" }`: a member whose object is changed in place rather than replaced, so
    /// it's read (as `w.Font` would be) and must hold an object: not a value type (whose copy would change) and not an
    /// optional (which may hold nothing). Null if it can't be.
    /// </summary>
    private (string Member, BoundExpression Value)? BindInPlaceInitializer(MemberAccessExpressionSyntax target, ExpressionSyntax value)
    {
        var read = BindExpression(target);
        string? name = read switch
        {
            BoundFieldAccessExpression field => field.Field.Name,
            BoundClrMemberExpression clr => clr.Member.Name,
            _ => null,
        };
        var type = read.Type;
        bool usable = false;
        if (type == TypeSymbol.Error)
        {
            // Already reported.
        }
        else if (name is null)
            _diagnostics.ReportInPlaceInitializerNotMember(target.Member.Span, target.Member.Text);
        else if (type.IsOption)
            _diagnostics.ReportInPlaceInitializerOptional(target.Member.Span, name, type.TypeArguments[0]);
        else if (!ClrTypes.IsReferenceType(type))
            _diagnostics.ReportInPlaceInitializerValueType(target.Member.Span, name, type);
        else if (value is CollectionInitializerSyntax && !IsCollection(type))
            _diagnostics.ReportNotACollection(target.Member.Span, name, type);
        else
            usable = true;

        var held = new VariableSymbol(name ?? "held", usable ? type : TypeSymbol.Error, isMutable: false, VariableKind.Temporary);
        if (value is NestedInitializerSyntax nested)
        {
            var members = BindInitializerMembers(nested.Members, held, usable, made: false);
            return usable ? (name!, new BoundNestedInitializer(members, type)) : null;
        }

        var elements = BindCollectionInitializer((CollectionInitializerSyntax)value, held, usable);
        return usable ? (name!, new BoundCollectionInitializer(elements, type)) : null;
    }

    /// <summary>
    /// The elements of `Items: { "a", { "k", 1 } }`, each the arguments of a call to <paramref name="held"/>'s `Add`,
    /// bound as `held.Add("k", 1)` would be. An extension `Add` is fine, as in C#.
    /// </summary>
    private ImmutableArray<ImmutableArray<BoundExpression>> BindCollectionInitializer(CollectionInitializerSyntax syntax, VariableSymbol held, bool check)
    {
        var elements = ImmutableArray.CreateBuilder<ImmutableArray<BoundExpression>>();
        _implicitReceivers.Push(new BoundVariableExpression(held));
        foreach (var element in syntax.Elements)
        {
            if (!check)
            {
                foreach (var argument in element.Arguments)
                    BindExpression(argument);
                continue;
            }

            var start = new TextSpan(element.Span.Start, 0);
            var add = new MemberAccessExpressionSyntax(start, new ImplicitReceiverSyntax(start), new Token(TokenKind.Identifier, start, "Add"));
            switch (BindCall(new CallExpressionSyntax(element.Span, add, element.Arguments), expected: null))
            {
                case BoundClrInvocationExpression { Receiver: { } receiver } call when IsVariable(receiver, held):
                    elements.Add(call.Arguments);
                    break;
                case BoundClrInvocationExpression { Receiver: null, Arguments: [var receiver, .. var rest] } when IsVariable(receiver, held):
                    elements.Add([.. rest]);
                    break;
                case BoundMethodCallExpression { Receiver: { } receiver } call when IsVariable(receiver, held):
                    elements.Add(call.Arguments);
                    break;
                case BoundErrorExpression:
                    break;
                default:
                    _diagnostics.ReportCollectionAddUnusable(element.Span, held.Name);
                    break;
            }
        }
        _implicitReceivers.Pop();
        return elements.ToImmutable();

        static bool IsVariable(BoundExpression expression, VariableSymbol variable) =>
            (expression is BoundConversionExpression conversion ? conversion.Expression : expression) is BoundVariableExpression { Variable: var used } && used == variable;
    }

    /// <summary>
    /// `{ Size: 12 }` or `{ "a" }` as a member's value in an initializer that already has an error: only its values are
    /// bound, for their own errors.
    /// </summary>
    private BoundExpression BindUncheckedInPlaceInitializer(ExpressionSyntax syntax)
    {
        var held = new VariableSymbol("held", TypeSymbol.Error, isMutable: false, VariableKind.Temporary);
        if (syntax is NestedInitializerSyntax nested)
            BindInitializerMembers(nested.Members, held, check: false);
        else
            BindCollectionInitializer((CollectionInitializerSyntax)syntax, held, check: false);
        return new BoundErrorExpression();
    }

    /// <summary>A type C# lets a collection initializer add to: one implementing <c>IEnumerable</c>.</summary>
    private bool IsCollection(TypeSymbol type) =>
        SelfAndBaseTypes(type).OfType<ClrTypeSymbol>().Any(t => t.Type == typeof(System.Collections.IEnumerable) || t.Definition.Type == typeof(IEnumerable<>));
    /// <summary>The type arguments written in <c>f&lt;Int&gt;</c>, or null when there are none.</summary>
    private ImmutableArray<TypeSymbol>? ExplicitTypeArguments(ImmutableArray<TypeSyntax> syntax) =>
        syntax.IsEmpty ? null : [.. syntax.Select(t => BindValueType(t, "type argument"))];

    /// <summary>
    /// Puts explicit type arguments for <paramref name="parameters"/> into an inference map; reports and returns
    /// false if their number is wrong. Does nothing when none were written.
    /// </summary>
    private bool ApplyExplicitTypeArguments(
        ImmutableArray<TypeSymbol>? explicitArguments,
        ImmutableArray<TypeParameterSymbol> parameters,
        Dictionary<TypeParameterSymbol, TypeSymbol> map,
        TextSpan span,
        string name)
    {
        if (explicitArguments is not { } arguments)
            return true;
        if (arguments.Length != parameters.Length)
        {
            if (parameters.IsEmpty)
                _diagnostics.ReportNotGeneric(span, name);
            else
                _diagnostics.ReportTypeArgumentCount(span, name, parameters.Length, arguments.Length);
            return false;
        }
        for (int i = 0; i < parameters.Length; i++)
            map[parameters[i]] = arguments[i];
        return true;
    }

    /// <summary>Uses a resolved name as a value: a variable, or a fieldless built-in variant such as <c>None</c>.</summary>
    private BoundExpression BindSymbolAsValue(
        Symbol? symbol,
        Token name,
        TextSpan span,
        TypeSymbol? expected,
        ImmutableArray<TypeSyntax> typeArguments = default)
    {
        Record(name, symbol);
        // `let h = Changed`: an event only takes handlers, or is raised by its class.
        if (symbol is EventSymbol @event)
        {
            _diagnostics.ReportEventMisused(name.Span, @event.Name);
            return new BoundErrorExpression();
        }
        var explicitArguments = ExplicitTypeArguments(typeArguments.IsDefault ? [] : typeArguments);
        if (explicitArguments is not null && symbol is not (FunctionSymbol or null or ErrorSymbol or AmbiguousSymbol))
        {
            _diagnostics.ReportNotGeneric(span, name.Text);
            return new BoundErrorExpression();
        }

        switch (symbol)
        {
            // A class's field, where there's no instance: in a static method or a field initializer.
            case VariableSymbol { Kind: VariableKind.Field } field when _scope.Lookup("this") is null:
                _diagnostics.ReportInvalidClassMember(span,
                    $"'{field.Name}' is a field of an instance, which a static method or field initializer has none of; a field initializer can use the class's parameters.");
                return new BoundErrorExpression();
            case VariableSymbol variable:
                return new BoundVariableExpression(variable);
            case ConstantSymbol constant:
                return ConstantValue(constant);
            case VariantSymbol variant:
                // A built-in variant used bare: `None`.
                return BindVariantCreation(variant.Enum, variant, null, span, expected);
            case FunctionSymbol function when explicitArguments is not null:
                return BindFunctionReference(function, expected, explicitArguments, span) ?? new BoundErrorExpression();
            case FunctionSymbol function when BindFunctionReference(function, expected, null, span) is { } reference:
                return reference;
            case FunctionSymbol:
                _diagnostics.ReportNotAValue(name.Span, name.Text, "function");
                return new BoundErrorExpression();
            case TypeSymbol or ClrTypeGroupSymbol:
                _diagnostics.ReportNotAValue(name.Span, name.Text, "type");
                return new BoundErrorExpression();
            case NamespaceSymbol:
                _diagnostics.ReportNotAValue(name.Span, name.Text, "namespace");
                return new BoundErrorExpression();
            case AmbiguousSymbol ambiguous:
                ReportAmbiguous(name, ambiguous);
                return new BoundErrorExpression();
            case ErrorSymbol:
                return new BoundErrorExpression();
            default:
                if (name.Kind == TokenKind.ThisKeyword)
                    _diagnostics.ReportThisOutsideInstanceMethod(name.Span);
                else if (InheritedClrMember(name) is { } inherited)
                    return BindExpression(inherited, expected);
                // In a trait's or extend block's method, its own properties are named bare: `Area` is `this.Area`.
                else if (_scope.Lookup("this") is VariableSymbol { Kind: VariableKind.This } self &&
                         BindPropertyGetter(new BoundVariableExpression(self), name, self.Type, span) is { } property)
                    return property;
                else if (!ReportClassMemberOutOfScope(name) && !ReportIfPrivateElsewhere(name))
                    _diagnostics.ReportUndefinedName(name.Span, name.Text);
                return new BoundErrorExpression();
        }
    }

    private BoundExpression BindUnary(UnaryExpressionSyntax syntax)
    {
        // `^1` means something only as an index (see BindIndex).
        if (syntax.Operator.Kind == TokenKind.Caret)
        {
            BindExpression(syntax.Operand);
            _diagnostics.ReportFromEndOutsideIndex(syntax.Operator.Span);
            return new BoundErrorExpression();
        }

        var operand = RequireValue(BindExpression(syntax.Operand), syntax.Operand.Span);
        if (operand.Type == TypeSymbol.Error)
            return new BoundErrorExpression();

        var kind = Operators.GetUnaryKind(syntax.Operator.Kind)!.Value;
        var type = Operators.ResolveUnary(kind, operand.Type);
        if (type is null && kind != BoundUnaryOperatorKind.LogicalNot && FindUserOperator(syntax.Operator.Text, [operand]) is var (operandTypes, resultType))
            return new BoundUnaryExpression(kind, Convert(operand, operandTypes[0], syntax.Operand.Span), resultType);
        if (type is null)
        {
            _diagnostics.ReportUndefinedUnaryOperator(syntax.Operator.Span, syntax.Operator.Text, operand.Type);
            return new BoundErrorExpression();
        }
        if (kind == BoundUnaryOperatorKind.Negate && ConstantFolding.Value(operand) is { } constant &&
            ConstantFolding.Negate(constant, out _) == ConstantFolding.Failure.Overflow)
        {
            _diagnostics.ReportConstantOverflow(syntax.Span);
        }
        // `-b` on a Byte is an Int, as in C#.
        return new BoundUnaryExpression(kind, Widen(operand, type), type);
    }

    private BoundExpression BindBinary(BinaryExpressionSyntax syntax)
    {
        if (syntax.Operator.Kind == TokenKind.QuestionQuestion)
            return BindNullCoalescing(syntax);

        var kind = Operators.GetBinaryKind(syntax.Operator.Kind)!.Value;
        bool isEquality = kind is BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals;

        // `x == null`: bind the other side first so `null` knows which optional type it is.
        BoundExpression left, right;
        if (isEquality && syntax.Left is NullLiteralExpressionSyntax)
        {
            right = RequireValue(BindExpression(syntax.Right), syntax.Right.Span);
            left = BindExpression(syntax.Left, right.Type);
        }
        else
        {
            left = RequireValue(BindExpression(syntax.Left), syntax.Left.Span);
            right = RequireValue(BindExpression(syntax.Right, isEquality ? left.Type : null), syntax.Right.Span);
        }
        if (left.Type == TypeSymbol.Error || right.Type == TypeSymbol.Error)
            return new BoundErrorExpression();

        // `maybe == 5` compares with Some(5), as C# compares an int? with an int.
        if (isEquality && left.Type != right.Type)
        {
            if (left.Type.IsOption && IsConvertible(right.Type, left.Type))
                right = Convert(right, left.Type, syntax.Right.Span);
            else if (right.Type.IsOption && IsConvertible(left.Type, right.Type))
                left = Convert(left, right.Type, syntax.Left.Span);
            // `shape == circle`: a value compares with a trait it implements, as that trait.
            else if (left.Type.IsTrait && !right.Type.IsTrait && IsConvertible(right.Type, left.Type))
                right = Convert(right, left.Type, syntax.Right.Span);
            else if (right.Type.IsTrait && !left.Type.IsTrait && IsConvertible(left.Type, right.Type))
                left = Convert(left, right.Type, syntax.Left.Span);
            // `(1, 2) == pair`: tuples whose names or element types differ compare at their common type.
            else if (left.Type is TupleTypeSymbol && right.Type is TupleTypeSymbol &&
                     CommonType([left.Type, right.Type], null, out _) is TupleTypeSymbol common)
            {
                left = Convert(left, common, syntax.Left.Span);
                right = Convert(right, common, syntax.Right.Span);
            }
        }

        var resolution = Operators.ResolveBinary(kind, left.Type, right.Type);
        // `a + b` on a record with `operator +`; C# finds the operator the emitter writes.
        if (resolution is null && FindUserOperator(syntax.Operator.Text, [left, right]) is var (operandTypes, resultType))
        {
            return new BoundBinaryExpression(
                Convert(left, operandTypes[0], syntax.Left.Span), kind, Convert(right, operandTypes[1], syntax.Right.Span), resultType);
        }
        if (resolution is null)
        {
            var hint = left.Type == right.Type && left.Type.OriginalDefinition is RecordSymbol or EnumSymbol { BuiltinKind: BuiltinEnumKind.None } or ClassSymbol &&
                       syntax.Operator.Text is "<" or "<=" or ">" or ">="
                ? $" Implement IComparable<{left.Type}> to compare them."
                : "";
            _diagnostics.ReportUndefinedBinaryOperator(syntax.Operator.Span, syntax.Operator.Text, left.Type, right.Type, hint);
            return new BoundErrorExpression();
        }

        var binary = new BoundBinaryExpression(
            Widen(left, resolution.OperandType), kind, Widen(right, resolution.RightOperandType), resolution.ResultType);
        CheckConstantArithmetic(binary, syntax.Span);
        return binary;
    }

    /// <summary>As C# would at compile time: arithmetic on constants mustn't overflow or divide by zero.</summary>
    private void CheckConstantArithmetic(BoundBinaryExpression binary, TextSpan span)
    {
        if (ConstantFolding.Value(binary.Left) is not { } left || ConstantFolding.Value(binary.Right) is not { } right)
            return;
        switch (ConstantFolding.Binary(binary.Operator, left, right, out _))
        {
            case ConstantFolding.Failure.Overflow:
                _diagnostics.ReportConstantOverflow(span);
                break;
            case ConstantFolding.Failure.DivideByZero:
                _diagnostics.ReportConstantDivisionByZero(span);
                break;
        }
    }

    private BoundExpression BindRange(RangeExpressionSyntax syntax)
    {
        if (syntax.Start is not null)
            BindExpression(syntax.Start);
        if (syntax.End is not null)
            BindExpression(syntax.End);
        _diagnostics.ReportRangeOutsideFor(syntax.Span);
        return new BoundErrorExpression();
    }

    private BoundExpression BindAssignment(AssignmentExpressionSyntax syntax)
    {
        if (syntax.Operator.Kind == TokenKind.QuestionQuestionEquals)
            return BindNullCoalescingAssignment(syntax);

        // `account.Changed += handler`: a Piper class's event.
        if (BindEventSubscription(syntax) is { } subscription)
            return subscription;

        // `(a, b) = (b, a)`: deconstruction into existing variables.
        if (syntax.Target is TupleExpressionSyntax tupleTarget)
            return BindDeconstructionAssignment(syntax, tupleTarget);

        // `Account.count = 0`, `Account.count += 1`: a class's static field.
        if (syntax.Target is MemberAccessExpressionSyntax { TypeArguments.IsEmpty: true } staticTarget &&
            Trial(() => ResolveContainer(staticTarget.Target), out _) is TypeSymbol { OriginalDefinition: ClassSymbol } && ResolveContainer(staticTarget.Target) is TypeSymbol container &&
            FindStaticField(container, staticTarget.Member.Text) is not null)
        {
            if (BindStaticFieldAccess(container, staticTarget.Member) is BoundVariableExpression { Variable: var staticField })
                return BindAssignmentTo(staticField, syntax, staticTarget.Member.Span);
            BindExpression(syntax.Value);
            return new BoundErrorExpression();
        }

        // `pet.Name = "Rex"`: a trait's settable property, through a value of the trait or a type parameter it bounds.
        if (syntax.Target is MemberAccessExpressionSyntax settable && BindPropertySetter(settable, syntax) is { } set)
            return set;

        // `n.IsEven = …`, `int.Answer = …`: a trait's or extend block's property, which can only be read.
        if (syntax.Target is MemberAccessExpressionSyntax readOnly && ReadOnlyPropertyOwner(readOnly) is { } owner)
        {
            BindExpression(syntax.Value);
            _diagnostics.ReportReadOnlyMember(readOnly.Member.Span, $"{owner}.{readOnly.Member.Text}");
            return new BoundErrorExpression();
        }

        // `account.count = 0` where `count` is static: reported, as it belongs to the class.
        if (syntax.Target is MemberAccessExpressionSyntax instanceTarget && Trial(() => BindExpression(instanceTarget.Target), out bool failed) is var instance &&
            !failed && FindField(instance.Type, instanceTarget.Member.Text) is null && ReportStaticFieldThroughInstance(instance.Type, instanceTarget.Member))
        {
            BindExpression(syntax.Value);
            return new BoundErrorExpression();
        }

        // `this.owner = owner`, `other.count += 1`: a class's mutable field, through an instance.
        if (syntax.Target is MemberAccessExpressionSyntax memberTarget && ClassFieldTarget(memberTarget) is { } classField)
        {
            var receiver = RequireValue(BindExpression(memberTarget.Target), memberTarget.Target.Span);
            Record(memberTarget.Member, classField);
            CheckFieldAccessible(classField, memberTarget.Member, receiver);
            return BindAssignmentTo(FieldVariable(classField, TypeSubstitution.FieldType(classField, receiver.Type)), syntax, memberTarget.Member.Span, receiver) is BoundAssignmentExpression assignment
                ? new BoundFieldAssignmentExpression(receiver, classField, assignment.CompoundOperator, assignment.Value)
                : new BoundErrorExpression();
        }

        // .NET properties and indexers can be assigned: `sb.Length = 0`, `ages["Ada"] = 37`.
        if (syntax.Target is IndexExpressionSyntax or MemberAccessExpressionSyntax && BindClrAssignment(syntax) is { } clrAssignment)
            return clrAssignment;

        if (syntax.Target is not NameExpressionSyntax name)
        {
            BindExpression(syntax.Value);
            BindExpression(syntax.Target);
            if (syntax.Target is MemberAccessExpressionSyntax member)
                _diagnostics.ReportImmutableField(member.Member.Span, member.Member.Text);
            else
                _diagnostics.ReportInvalidAssignmentTarget(syntax.Target.Span);
            return new BoundErrorExpression();
        }

        Record(name.Identifier, _scope.Lookup(name.Identifier.Text));
        if (_scope.Lookup(name.Identifier.Text) is not VariableSymbol variable)
        {
            BindExpression(syntax.Value);
            if (_scope.Lookup(name.Identifier.Text) is null)
                BindName(name);
            else
                _diagnostics.ReportInvalidAssignmentTarget(syntax.Target.Span);
            return new BoundErrorExpression();
        }
        return BindAssignmentTo(variable, syntax, name.Span);
    }

    /// <summary>A class's field named by <paramref name="target"/> (<c>this.count</c>), if that's what it names.</summary>
    private FieldSymbol? ClassFieldTarget(MemberAccessExpressionSyntax target)
    {
        var receiver = Trial(() => BindExpression(target.Target), out bool failed);
        return !failed && FindField(receiver.Type, target.Member.Text) is { Owner: not null } field ? field : null;
    }

    /// <summary>`x = value` or `x op= value` into <paramref name="variable"/>, which must be mutable.</summary>
    /// <param name="receiver">For a class field or property set through an instance (<c>other.count = 1</c>): that instance.</param>
    private BoundExpression BindAssignmentTo(VariableSymbol variable, AssignmentExpressionSyntax syntax, TextSpan targetSpan, BoundExpression? receiver = null)
    {
        if (!variable.IsMutable)
            _diagnostics.ReportCannotAssignImmutable(targetSpan, variable);
        else if (variable.Field is { HasPrivateSetter: true, Owner: { } owner } property && _currentClass != owner)
            _diagnostics.ReportPrivateSetter(targetSpan, property.Name, owner.Name);
        else if (variable.Field is { HasProtectedSetter: true, Owner: { } baseOwner } protectedSet && !CanUseProtected(baseOwner, null))
            _diagnostics.ReportPrivateSetter(targetSpan, protectedSet.Name, baseOwner.Name, isProtected: true);
        else if (variable.Field is { IsInitOnly: true, Owner: { } initOwner } initOnly && !IsInitializing(receiver) &&
                 !(_return?.Constructor is { } constructed && constructed.SelfAndBases().Contains(initOwner) &&
                   receiver is null or BoundVariableExpression { Variable.Kind: VariableKind.This }))
            _diagnostics.ReportInitOnly(targetSpan, initOnly.Name, initOwner.Name);

        var value = RequireValue(BindExpression(syntax.Value, variable.Type), syntax.Value.Span);

        if (SyntaxFacts.GetCompoundAssignmentOperator(syntax.Operator.Kind) is not { } compound)
            return new BoundAssignmentExpression(variable, null, Convert(value, variable.Type, syntax.Value.Span));

        var kind = Operators.GetBinaryKind(compound)!.Value;
        if (value.Type == TypeSymbol.Error || variable.Type == TypeSymbol.Error)
            return new BoundAssignmentExpression(variable, kind, value);

        var resolution = Operators.ResolveBinary(kind, variable.Type, value.Type);
        // `total += v` with a user-defined `+`, whose result must fit back in the variable.
        if (resolution is null &&
            FindUserOperator(Operators.GetText(kind), [new BoundVariableExpression(variable), value]) is var (operandTypes, resultType))
        {
            if (operandTypes[0] != variable.Type || !IsConvertible(resultType, variable.Type))
                _diagnostics.ReportCannotConvert(syntax.Value.Span, resultType, variable.Type);
            return new BoundAssignmentExpression(variable, kind, Convert(value, operandTypes[1], syntax.Value.Span));
        }
        if (resolution is null)
            _diagnostics.ReportUndefinedBinaryOperator(syntax.Operator.Span, syntax.Operator.Text, variable.Type, value.Type);
        else if (!CompoundResultFits(resolution, variable.Type, value))
            _diagnostics.ReportCannotConvert(syntax.Value.Span, resolution.ResultType, variable.Type);
        else
            value = Widen(value, resolution.RightOperandType);

        return new BoundAssignmentExpression(variable, kind, value);
    }

    /// <summary>
    /// <c>x ??= value</c> is <c>if x == null { x = value; }</c>: as in C#, the value is evaluated, and x set, only when x
    /// has no value. x is read and then set, so it must be simple enough to evaluate twice.
    /// </summary>
    private BoundExpression BindNullCoalescingAssignment(AssignmentExpressionSyntax syntax)
    {
        static bool IsSimple(ExpressionSyntax target) => target switch
        {
            NameExpressionSyntax => true,
            MemberAccessExpressionSyntax member => member.Target is NameExpressionSyntax,
            IndexExpressionSyntax index => IsSimple(index.Target) && index.Arguments.All(a => a is NameExpressionSyntax or LiteralExpressionSyntax),
            _ => false,
        };

        var op = syntax.Operator;
        if (!IsSimple(syntax.Target))
        {
            BindExpression(syntax.Value);
            _diagnostics.ReportNullCoalescingAssignmentTarget(syntax.Target.Span);
            return new BoundErrorExpression();
        }
        var current = Trial(() => BindExpression(syntax.Target), out bool failed);
        if (!failed && current.Type != TypeSymbol.Error && !current.Type.IsOption)
        {
            BindExpression(syntax.Value);
            _diagnostics.ReportNullCoalescingAssignmentNotOptional(op.Span, current.Type);
            return new BoundErrorExpression();
        }

        var isNone = new BinaryExpressionSyntax(syntax.Target.Span, syntax.Target, new Token(TokenKind.EqualsEquals, op.Span, "=="),
            new NullLiteralExpressionSyntax(op.Span, new Token(TokenKind.NullKeyword, op.Span, "null")));
        var assignment = syntax with { Operator = new Token(TokenKind.Equals, op.Span, "=") };
        var then = new BlockExpressionSyntax(syntax.Span, [new ExpressionStatementSyntax(syntax.Span, assignment)], null);
        return BindExpression(new IfExpressionSyntax(syntax.Span, isNone, then, null));
    }

    /// <summary>Whether <paramref name="receiver"/> is the new object an initializer is setting up.</summary>
    private bool IsInitializing(BoundExpression? receiver) =>
        receiver is BoundVariableExpression { Variable: var variable } && variable == _initializing;

    // Calls

    /// <summary><c>x |> f(a)</c> is <c>f(x, a)</c>, and <c>x |> f</c> is <c>f(x)</c>: the left side becomes the first argument.</summary>
    private BoundExpression BindPipe(PipeExpressionSyntax syntax, TypeSymbol? expected)
    {
        if (syntax.IsOptional)
            return BindOptionalPipe(syntax);
        var call = syntax.Right is CallExpressionSyntax right
            ? right with { Span = syntax.Span, Arguments = [syntax.Left, .. right.Arguments] }
            : new CallExpressionSyntax(syntax.Span, syntax.Right, [syntax.Left]);
        return BindCall(call, expected);
    }

    private BoundExpression BindCall(CallExpressionSyntax syntax, TypeSymbol? expected)
    {
        var call = BindCallCore(syntax, expected);
        // An object made with no initializer after it (an initializer checks once its members are bound).
        if (!ReferenceEquals(syntax, _initializedCreation))
            CheckRequiredMembers(call, syntax.Span, []);
        return call;
    }

    private BoundExpression BindCallCore(CallExpressionSyntax syntax, TypeSymbol? expected)
    {
        if (BindEventRaise(syntax) is { } raise)
            return raise;
        switch (syntax.Callee)
        {
            case MemberAccessExpressionSyntax member when ResolveContainer(member.Target) is { } container:
                return container switch
                {
                    // Geometry.area(c), System.Text.StringBuilder()
                    NamespaceSymbol @namespace when !member.Member.IsMissing =>
                        BindCallTo(MemberOf(@namespace, member.Member.Text) ?? NotInNamespace(member.Member, @namespace), member.Member, syntax, expected, member.TypeArguments),
                    // Handlers.onTick(now): a class's static field holding a function.
                    TypeSymbol { OriginalDefinition: ClassSymbol } type when member.TypeArguments.IsEmpty && FindStaticField(type, member.Member.Text) is not null =>
                        BindStaticFieldCall(type, member.Member, syntax),
                    // Point.origin(), Shape.Circle(1.0), Math.Sqrt(2.0), Enumerable.Empty<Int>()
                    TypeSymbol type => BindStaticMember(type, member.Member, syntax.Arguments, syntax.Span, expected, member.TypeArguments),
                    ClrTypeGroupSymbol group when NonGenericMember(group) is { } type =>
                        BindStaticMember(type, member.Member, syntax.Arguments, syntax.Span, expected, member.TypeArguments),
                    _ => BindArgumentsForDiagnostics(syntax.Arguments),
                };

            case MemberAccessExpressionSyntax member:
            {
                var receiver = RequireValue(BindExpression(member.Target), member.Target.Span);
                return BindMethodCall(receiver, member.Member, syntax, expected, member.TypeArguments);
            }

            case NameExpressionSyntax name:
                return name.Identifier.IsMissing
                    ? BindArgumentsForDiagnostics(syntax.Arguments)
                    : BindCallTo(_scope.Lookup(name.Identifier.Text), name.Identifier, syntax, expected, name.TypeArguments);

            default:
            {
                // `makeAdder(1)(2)`: calling the function value an expression produces.
                var callee = BindExpression(syntax.Callee);
                if (DelegateSignature(callee.Type) is not null)
                    return BindDelegateInvocation(callee, syntax, "function");
                if (callee.Type != TypeSymbol.Error)
                    _diagnostics.ReportNotCallable(syntax.Callee.Span, "This expression");
                return BindArgumentsForDiagnostics(syntax.Arguments);
            }
        }
    }

    /// <summary>
    /// If <paramref name="syntax"/> names a namespace or type (rather than a value), returns it:
    /// a <see cref="NamespaceSymbol"/>, <see cref="TypeSymbol"/> or <see cref="ClrTypeGroupSymbol"/>, or
    /// <see cref="ErrorSymbol"/> once a bad qualified name has been reported. Null means "bind it as a value".
    /// </summary>
    private Symbol? ResolveContainer(ExpressionSyntax syntax)
    {
        switch (syntax)
        {
            // `Box<Int>.empty()`, `List<Int>[3]`: a type name with type arguments.
            case NameExpressionSyntax { Identifier: { IsMissing: false } name, TypeArguments.IsEmpty: false } generic:
                Record(name, _scope.Lookup(name.Text));
                return _scope.Lookup(name.Text) is (TypeSymbol or ClrTypeGroupSymbol) and var genericType
                    ? Constructed(genericType, name, name.Text, generic.TypeArguments, generic.Span, isQualified: false)
                    : null;

            case NameExpressionSyntax { Identifier: { IsMissing: false } name }:
                RecordContainer(name, _scope.Lookup(name.Text));
                return _scope.Lookup(name.Text) switch
                {
                    (NamespaceSymbol or ClrTypeGroupSymbol or ErrorSymbol) and var symbol => symbol,
                    TypeSymbol type when type != TypeSymbol.Never && type != TypeSymbol.Error => type,
                    AmbiguousSymbol ambiguous => Reported(() => ReportAmbiguous(name, ambiguous)),
                    _ => null,
                };

            case MemberAccessExpressionSyntax { Member: { IsMissing: false } member } access
                when ResolveContainer(access.Target) is NamespaceSymbol @namespace:
                if (access.TypeArguments.IsEmpty)
                    RecordContainer(member, MemberOf(@namespace, member.Text));
                return MemberOf(@namespace, member.Text) switch
                {
                    (TypeSymbol or ClrTypeGroupSymbol) and var symbol when !access.TypeArguments.IsEmpty =>
                        Constructed(symbol, member, $"{@namespace.FullName}.{member.Text}", access.TypeArguments, access.Span, isQualified: true),
                    (NamespaceSymbol or TypeSymbol or ClrTypeGroupSymbol) and var symbol => symbol,
                    null => NotInNamespace(member, @namespace),
                    _ => null,
                };

            case MemberAccessExpressionSyntax access when ResolveContainer(access.Target) is ErrorSymbol:
                return ErrorSymbol.Instance;

            default:
                return null;
        }
    }

    /// <summary>Records a name that resolved to a namespace or type (for a .NET type, the non-generic one of that name).</summary>
    private void RecordContainer(Token name, Symbol? symbol) =>
        Record(name, symbol switch
        {
            NamespaceSymbol or TypeSymbol => symbol,
            ClrTypeGroupSymbol group => NonGenericMember(group),
            _ => null,
        });

    /// <summary>A generic type named in an expression with its type arguments, or <see cref="ErrorSymbol"/> once reported.</summary>
    private Symbol Constructed(Symbol symbol, Token name, string displayName, ImmutableArray<TypeSyntax> arguments, TextSpan span, bool isQualified) =>
        BindNamedType(symbol, name, displayName, arguments, span, isQualified) is var type && type != TypeSymbol.Error
            ? type
            : ErrorSymbol.Instance;

    private static ErrorSymbol Reported(Action report)
    {
        report();
        return ErrorSymbol.Instance;
    }

    private ErrorSymbol NotInNamespace(Token member, NamespaceSymbol @namespace) =>
        Reported(() =>
        {
            if (@namespace != _file.Namespace || !ReportIfPrivateElsewhere(member))
                _diagnostics.ReportNotInNamespace(member.Span, member.Text, @namespace.IsGlobal ? "<global>" : @namespace.FullName);
        });

    /// <summary>Static members of a name shared by several generic arities come from its non-generic type, if any.</summary>
    private TypeSymbol? NonGenericMember(ClrTypeGroupSymbol group) =>
        group.WithArity(0) is { } type ? ClrTypes.FromClr(type, new Dictionary<Type, TypeSymbol>(), _option) : null;

    /// <summary>Calls whatever <paramref name="symbol"/> (named by <paramref name="name"/>) is: a function, a record or .NET type (construction), or a variant.</summary>
    private BoundExpression BindCallTo(
        Symbol? symbol,
        Token name,
        CallExpressionSyntax syntax,
        TypeSymbol? expected,
        ImmutableArray<TypeSyntax> typeArgumentSyntax = default)
    {
        Record(name, symbol);
        var calleeName = name.Text;
        typeArgumentSyntax = typeArgumentSyntax.IsDefault ? [] : typeArgumentSyntax;

        // `List<Int>()`, `Pair<Int, String>(1, "a")`: construct the type with the written type arguments.
        // `Patch<Issue>(title: Some("…"))` too, a record the compiler writes (see PatchTypes).
        if (!typeArgumentSyntax.IsEmpty && (symbol is TypeSymbol or ClrTypeGroupSymbol || (symbol is null && name.Text == PatchTypes.Name)))
        {
            var type = BindNamedType(symbol, name, calleeName, typeArgumentSyntax, syntax.Callee.Span, isQualified: false);
            return type switch
            {
                ConstructedTypeSymbol { Definition: RecordSymbol record } => BindRecordCreation(record, syntax, type),
                ConstructedTypeSymbol { Definition: ClassSymbol @class } => BindClassCreation(@class, syntax, type),
                ClrTypeSymbol clr => BindClrConstruction(clr, syntax.Arguments, syntax.Span, expected),
                _ when type == TypeSymbol.Error => BindArgumentsForDiagnostics(syntax.Arguments),
                _ => BindCallTo(type, name, syntax, expected),
            };
        }

        var explicitArguments = ExplicitTypeArguments(typeArgumentSyntax);
        switch (symbol)
        {
            case not FunctionSymbol and not (null or ErrorSymbol or AmbiguousSymbol) when explicitArguments is not null:
            case FunctionSymbol builtin when explicitArguments is not null && BuiltinFunctions.All.Contains(builtin):
                BindArgumentsForDiagnostics(syntax.Arguments);
                _diagnostics.ReportNotGeneric(syntax.Callee.Span, calleeName);
                return new BoundErrorExpression();

            case FunctionSymbol function when function == BuiltinFunctions.Print || function == BuiltinFunctions.PrintLine:
            {
                // `PrintLine()` alone ends the line, as C#'s `Console.WriteLine()`.
                if (syntax.Arguments.Length == 0 && function == BuiltinFunctions.PrintLine)
                    return new BoundCallExpression(function, [], [], TypeSymbol.Unit);
                if (syntax.Arguments.Length != 1)
                {
                    BindArgumentsForDiagnostics(syntax.Arguments);
                    _diagnostics.ReportWrongArgumentCount(syntax.Span, calleeName, 1, syntax.Arguments.Length);
                    return new BoundErrorExpression();
                }
                var argument = RequireValue(BindExpression(syntax.Arguments[0]), syntax.Arguments[0].Span);
                return new BoundCallExpression(function, [], [argument], TypeSymbol.Unit);
            }

            case FunctionSymbol function when function == BuiltinFunctions.Assert:
                return BindAssert(syntax, calleeName);

            case FunctionSymbol function when function == BuiltinFunctions.AssertEqual:
                return BindAssertEqual(syntax, calleeName);

            // A variable holding a function: `f(1)`.
            case VariableSymbol variable when DelegateSignature(variable.Type) is not null:
                return BindDelegateInvocation(new BoundVariableExpression(variable), syntax, calleeName);

            // Inside a class or trait, its own (or an inherited) method by bare name: `Area()` is `this.Area()`.
            case MethodSymbol { ContainingType: ClassSymbol or TraitSymbol } method:
                return BindBareMethodCall(method, syntax, name, expected);

            case ClassSymbol @class:
                return BindClassCreation(@class, syntax, expected);

            case FunctionSymbol function:
            {
                CheckErrorsWorkedOut(function, syntax.Callee.Span);
                var map = new Dictionary<TypeParameterSymbol, TypeSymbol>();
                if (!ApplyExplicitTypeArguments(explicitArguments, function.TypeParameters, map, syntax.Callee.Span, calleeName))
                    return BindArgumentsForDiagnostics(syntax.Arguments);
                Seed(function.ReturnType, expected, map, function.TypeParameters);
                if (BindNamedArguments(syntax.Span, calleeName, Signature(function.Parameters), function.TypeParameters, map, syntax.Arguments, ParamsOf(function.Parameters)) is not var (arguments, names, byParameter))
                    return new BoundErrorExpression();

                var typeArguments = TypeArgumentsFrom(function.TypeParameters, map, syntax.Span);
                CheckContracts(function.Preconditions, function.Parameters, byParameter, syntax.Span, function.Name, "precondition");
                return new BoundCallExpression(function, typeArguments, arguments, TypeSubstitution.Substitute(function.ReturnType, map)) { ArgumentNames = names };
            }

            case RecordSymbol record:
                return BindRecordCreation(record, syntax, expected);

            case VariantSymbol variant:
                // A built-in variant used bare: `Some(1)`, `Ok(x)`, `Err(e)`.
                return BindVariantCreation(variant.Enum, variant, syntax.Arguments, syntax.Span, expected);

            // StringBuilder(), Random(42), List() (type arguments from the expected type)
            case ClrTypeSymbol clr:
                return BindClrConstruction(clr, syntax.Arguments, syntax.Span, expected);

            // `String('#', 3)`: a builtin type's .NET constructors (C#'s `new string('#', 3)`).
            case TypeSymbol builtin when ClrTypes.BuiltinTypes.TryGetValue(builtin, out var clrType) && clrType.GetConstructors().Length > 0:
                return BindClrInvocation(
                    null, builtin, clrType.GetConstructors(), builtin.Name, syntax.Arguments, [], syntax.Span, new Dictionary<Type, TypeSymbol>());

            case ClrTypeGroupSymbol group:
            {
                var chosen = expected is ClrTypeSymbol wanted && group.Types.Contains(wanted.Definition.Type)
                    ? wanted.Definition
                    : group.WithArity(0) is { } plain ? ClrTypeSymbol.For(plain) : ClrTypeSymbol.For(group.Types[0]);
                return BindClrConstruction(chosen, syntax.Arguments, syntax.Span, expected);
            }

            case AmbiguousSymbol ambiguous:
                BindArgumentsForDiagnostics(syntax.Arguments);
                ReportAmbiguous(name, ambiguous);
                return new BoundErrorExpression();

            case ErrorSymbol:
                return BindArgumentsForDiagnostics(syntax.Arguments);

            case null when InheritedClrMember(name) is { } inherited:
                return BindExpression(syntax with { Callee = inherited with { TypeArguments = syntax.Callee is NameExpressionSyntax n ? n.TypeArguments : [] } }, expected);

            case null:
                BindArgumentsForDiagnostics(syntax.Arguments);
                if (!ReportIfPrivateElsewhere(name))
                    _diagnostics.ReportUndefinedName(name.Span, calleeName);
                return new BoundErrorExpression();

            default:
                BindArgumentsForDiagnostics(syntax.Arguments);
                _diagnostics.ReportNotCallable(name.Span, $"'{calleeName}'");
                return new BoundErrorExpression();
        }
    }

    private BoundExpression BindRecordCreation(RecordSymbol record, CallExpressionSyntax syntax, TypeSymbol? expected)
    {
        var map = new Dictionary<TypeParameterSymbol, TypeSymbol>();
        Seed(record.SelfType, expected, map, record.TypeParameters);
        var fields = record.Fields.Select(f => (f.Name, f.Type, f.Default)).ToList();
        if (BindNamedArguments(syntax.Span, record.Name, fields, record.TypeParameters, map, syntax.Arguments) is not var (arguments, names, byField))
            return new BoundErrorExpression();

        var type = record.Construct(TypeArgumentsFrom(record.TypeParameters, map, syntax.Span));
        CheckContracts(record.Invariants, record.InvariantFields, byField, syntax.Span, record.Name, "invariant");
        return new BoundRecordCreationExpression(record, arguments, type) { ArgumentNames = names };
    }

    /// <summary><c>Shape.Circle(1.0)</c>, <c>Shape.Empty</c>, or a static method call <c>Point.origin()</c>.</summary>
    /// <param name="arguments">Null when there is no argument list, as in <c>Shape.Empty</c>.</param>
    private BoundExpression BindStaticMember(
        TypeSymbol type,
        Token member,
        ImmutableArray<ExpressionSyntax>? arguments,
        TextSpan span,
        TypeSymbol? expected,
        ImmutableArray<TypeSyntax> typeArgumentSyntax = default)
    {
        if (member.IsMissing)
            return BindArgumentsForDiagnostics(arguments);

        var explicitArguments = ExplicitTypeArguments(typeArgumentSyntax.IsDefault ? [] : typeArgumentSyntax);

        // `Shape.Circle(1.0)`; `Option<Int>.None` takes the enum's type arguments from its name.
        if (type.OriginalDefinition is EnumSymbol @enum && @enum.FindVariant(member.Text) is { } variant)
        {
            Record(member, variant);
            if (explicitArguments is not null)
            {
                BindArgumentsForDiagnostics(arguments);
                _diagnostics.ReportNotGeneric(member.Span, variant.QualifiedName);
                return new BoundErrorExpression();
            }
            return BindVariantCreation(@enum, variant, arguments, span, type == @enum ? expected : type);
        }

        // `Account.Max`: a class's constant.
        if (arguments is null && FindConstant(type, member.Text) is { } constant)
        {
            UseClassConstant(constant, member);
            return ConstantValue(constant);
        }
        // `Account.count`: a class's static field.
        if (arguments is null && type.OriginalDefinition is ClassSymbol && BindStaticFieldAccess(type, member) is { } staticField)
            return staticField;
        // `int.Zero`: a static property an extend block declares.
        if (arguments is null && BindPropertyGetter(null, member, type, span) is { } staticProperty)
            return staticProperty;

        var found = FindMethodWithOwner(type, member.Text);
        var method = found?.Method;
        Record(member, method);
        if (method is null)
        {
            // Math.Sqrt(2.0), Math.PI, Int.MaxValue, Enumerable.Empty<Int>()
            if (IsClrBacked(type))
                return BindClrStaticMember(type, member, arguments, span, explicitArguments);

            BindArgumentsForDiagnostics(arguments);
            if (type is EnumSymbol enumType)
                _diagnostics.ReportUnknownVariant(member.Span, enumType, member.Text);
            else
                _diagnostics.ReportUnknownMethod(member.Span, type, member.Text);
            return new BoundErrorExpression();
        }

        CheckAccessible(method, member);
        // `numbers.ConvertAll(Point.Make)`: a static method of a Piper record, enum or class, as a function value.
        if (arguments is null && method is { IsStatic: true, IsHidden: false } && type is NamedTypeDefinition { IsRuntimeType: false, IsGeneric: false } &&
            BindFunctionReference(method, expected, explicitArguments, span) is { } reference)
        {
            return reference;
        }
        if (arguments is null)
        {
            _diagnostics.ReportNotAValue(member.Span, member.Text, "method");
            return new BoundErrorExpression();
        }

        if (!method.IsStatic)
        {
            BindArgumentsForDiagnostics(arguments);
            _diagnostics.ReportInstanceMethodCalledStatically(member.Span, method.Name);
            return new BoundErrorExpression();
        }

        // A static trait method is called on a type that implements it (`Total.zero()`, through a witness if the trait
        // supplies it) or a type parameter bounded by the trait (`T.zero()`), not on the trait itself, which has no body.
        var owner = found!.Value.Owner;
        if (type.IsTrait)
        {
            BindArgumentsForDiagnostics(arguments);
            _diagnostics.ReportStaticTraitMethodCall(member.Span, method.Name, type);
            return new BoundErrorExpression();
        }

        // `Stack.empty()` infers the type's own type arguments as well as the method's; `Stack<Int>.empty()` names them.
        var definition = type.OriginalDefinition as NamedTypeDefinition;
        ImmutableArray<TypeParameterSymbol> inferred = [.. definition?.TypeParameters ?? [], .. method.TypeParameters];
        var map = TypeSubstitution.MapFor(owner);
        if (!ApplyExplicitTypeArguments(explicitArguments, method.TypeParameters, map, member.Span, method.Name))
            return BindArgumentsForDiagnostics(arguments);
        Seed(method.ReturnType, expected, map, inferred);
        if (BindNamedArguments(span, $"{type}.{method.Name}", Signature(method.Parameters), inferred, map, arguments.Value, ParamsOf(method.Parameters)) is not var (boundArguments, names, byParameter))
            return new BoundErrorExpression();

        var receiverType = definition is { IsGeneric: true }
            ? definition.Construct(TypeArgumentsFrom(definition.TypeParameters, map, span))
            : type;
        var typeArguments = TypeArgumentsFrom(method.TypeParameters, map, span);
        CheckContracts(method.Preconditions, method.Parameters, byParameter, span, $"{type}.{method.Name}", "precondition");
        return new BoundMethodCallExpression(
            null, receiverType, method, typeArguments, boundArguments, TypeSubstitution.Substitute(method.ReturnType, map))
        {
            TraitType = owner.IsTrait ? owner : null,
            ArgumentNames = names,
        };
    }

    private BoundExpression BindMethodCall(
        BoundExpression receiver,
        Token member,
        CallExpressionSyntax syntax,
        TypeSymbol? expected,
        ImmutableArray<TypeSyntax> typeArgumentSyntax)
    {
        if (receiver.Type == TypeSymbol.Error || member.IsMissing)
            return BindArgumentsForDiagnostics(syntax.Arguments);

        var explicitArguments = ExplicitTypeArguments(typeArgumentSyntax);
        var found = FindMethodWithOwner(receiver.Type, member.Text);
        var method = found?.Method;
        if (_semantic is not null)
            Record(member, (Symbol?)method ?? FindField(receiver.Type, member.Text));

        // A record field holding a function: `handler.onClick(event)`.
        if (method is null && FindField(receiver.Type, member.Text) is { } delegateField &&
            DelegateSignature(TypeSubstitution.FieldType(delegateField, receiver.Type)) is not null)
        {
            var field = new BoundFieldAccessExpression(receiver, delegateField, TypeSubstitution.FieldType(delegateField, receiver.Type));
            return BindDelegateInvocation(field, syntax, member.Text);
        }

        if (method is null && HasClrMembers(receiver.Type))
            return BindClrInstanceCall(receiver, member, syntax.Arguments, syntax.Span, explicitArguments);

        // A .NET extension method on an interface a record or enum implements: `range.Select(i => i * i)` on an IEnumerable<int>.
        if (method is null && receiver.Type.OriginalDefinition is NamedTypeDefinition { IsRuntimeType: false } &&
            TraitsOf(receiver.Type).OfType<ClrTypeSymbol>().Any() && ImportedExtensionMethods(member.Text) is { Count: > 0 } extensions)
            return BindClrInvocation(null, receiver.Type, extensions, member.Text, syntax.Arguments, [receiver], syntax.Span, new Dictionary<Type, TypeSymbol>(), explicitArguments);

        // `a.CompareTo(b)` on a `T: IComparable<T>`: a method of a .NET interface it is bounded by.
        if (method is null && receiver.Type is TypeParameterSymbol &&
            TraitsOf(receiver.Type).OfType<ClrTypeSymbol>().FirstOrDefault(i => ClrContext(i).Type.GetMethod(member.Text) is not null) is { } bound)
        {
            return BindClrInstanceCall(new BoundConversionExpression(bound, receiver), member, syntax.Arguments, syntax.Span, explicitArguments);
        }

        if (method is not null)
        {
            CheckAccessible(method, member, receiver);
            if (receiver is BoundVariableExpression { Variable.Kind: VariableKind.Base } && method.IsAbstract)
            {
                BindArgumentsForDiagnostics(syntax.Arguments);
                _diagnostics.ReportInvalidClassMember(member.Span, $"'{method.Name}' is abstract in '{method.ContainingType!.Name}', so there's no base version to call.");
                return new BoundErrorExpression();
            }
        }
        else
        {
            BindArgumentsForDiagnostics(syntax.Arguments);
            if (FindField(receiver.Type, member.Text) is not null)
                _diagnostics.ReportNotCallable(member.Span, $"Field '{member.Text}'");
            else
                _diagnostics.ReportUnknownMethod(member.Span, receiver.Type, member.Text);
            return new BoundErrorExpression();
        }

        if (method.IsStatic)
        {
            BindArgumentsForDiagnostics(syntax.Arguments);
            _diagnostics.ReportStaticMethodOnInstance(member.Span, method.Name, receiver.Type);
            return new BoundErrorExpression();
        }

        // The receiver fixes the type's own type arguments (Box<Int> → T = Int), or a trait's (Convert<string> → T = string);
        // infer the method's, unless written.
        var owner = found!.Value.Owner;
        var map = TypeSubstitution.MapFor(owner);
        if (!ApplyExplicitTypeArguments(explicitArguments, method.TypeParameters, map, member.Span, method.Name))
            return BindArgumentsForDiagnostics(syntax.Arguments);
        Seed(method.ReturnType, expected, map, method.TypeParameters);
        if (BindNamedArguments(syntax.Span, method.Name, Signature(method.Parameters), method.TypeParameters, map, syntax.Arguments, ParamsOf(method.Parameters)) is not var (arguments, names, byParameter))
            return new BoundErrorExpression();

        var typeArguments = TypeArgumentsFrom(method.TypeParameters, map, syntax.Span);
        CheckContracts(method.Preconditions, method.Parameters, byParameter, syntax.Span, method.Name, "precondition");
        return new BoundMethodCallExpression(
            receiver, receiver.Type, method, typeArguments, arguments, TypeSubstitution.Substitute(method.ReturnType, map))
        {
            TraitType = owner.IsTrait ? owner : null,
            ArgumentNames = names,
        };
    }

    /// <summary>Methods available on a type: its extend methods, then those of the traits it implements.</summary>
    private MethodSymbol? FindMethod(TypeSymbol type, string name) => FindMethodWithOwner(type, name)?.Method;

    /// <summary>
    /// A method available on <paramref name="type"/>, and the type it comes from as seen through <paramref name="type"/>:
    /// the type itself, or a trait it implements, instantiated for it (<c>Convert&lt;int&gt;</c>), whose type arguments
    /// the method's signature is written in terms of.
    /// </summary>
    private (MethodSymbol Method, TypeSymbol Owner)? FindMethodWithOwner(TypeSymbol type, string name)
    {
        // Accessors and constructors can't be called by name, except a property's getter while reading the property.
        bool Named(MethodSymbol m) => m.Name == name && (!m.IsHidden || (_readingProperty && m.IsAccessor && !m.IsIndexerAccessor));
        if (type.OriginalDefinition is NamedTypeDefinition definition && definition.Methods.FirstOrDefault(Named) is { } own)
            return (own, type);
        // A method a class inherits from a Piper base class.
        if (type.OriginalDefinition is ClassSymbol @class)
        {
            foreach (var @base in SelfAndBaseTypes(type).Skip(1).Where(b => b.OriginalDefinition is ClassSymbol))
            {
                if (((ClassSymbol)@base.OriginalDefinition).Methods.FirstOrDefault(Named) is { } inherited)
                    return (inherited, @base);
            }
        }
        if (_builtinMethods.TryGetValue(type, out var methods) && methods.FirstOrDefault(Named) is { } builtin)
            return (builtin, type);
        foreach (var trait in TraitsOf(type))
        {
            if (trait.TraitDefinition?.Methods.FirstOrDefault(Named) is { } inherited)
                return (inherited, trait);
        }
        return null;
    }

    /// <summary>The type whose trait or extend property <paramref name="target"/> names, if it names one (they can only be read).</summary>
    private TypeSymbol? ReadOnlyPropertyOwner(MemberAccessExpressionSyntax target)
    {
        var type = Trial(() => ResolveContainer(target.Target), out _) as TypeSymbol;
        if (type is null)
        {
            var receiver = Trial(() => BindExpression(target.Target), out bool failed);
            type = failed ? null : receiver.Type;
        }
        if (type is null || type == TypeSymbol.Error || FindField(type, target.Member.Text) is not null)
            return null;
        var outer = _readingProperty;
        _readingProperty = true;
        try
        {
            return FindMethodWithOwner(type, "get_" + target.Member.Text) is { Method.IsAccessor: true } ? type : null;
        }
        finally
        {
            _readingProperty = outer;
        }
    }

    /// <summary>Set while binding a property read as a call to its getter, which method lookup then finds.</summary>
    private bool _readingProperty;

    /// <summary>
    /// <c>pet.Name = "Rex"</c> where <c>Name</c> is a trait's settable property: a call to its setter,
    /// <c>set_Name("Rex")</c>, through the trait's witness where the receiver needs one. <c>pet.Name += "!"</c> reads it
    /// first, so the receiver must be a name, evaluated twice. Null if the target isn't such a property.
    /// </summary>
    private BoundExpression? BindPropertySetter(MemberAccessExpressionSyntax target, AssignmentExpressionSyntax syntax)
    {
        if (Trial(() => ResolveContainer(target.Target), out _) is not null)
            return null;
        var receiver = Trial(() => BindExpression(target.Target), out bool failed);
        if (failed || receiver.Type == TypeSymbol.Error || FindField(receiver.Type, target.Member.Text) is not null)
            return null;

        var name = new Token(TokenKind.Identifier, target.Member.Span, "set_" + target.Member.Text);
        var outer = _readingProperty;
        _readingProperty = true;
        try
        {
            if (FindMethodWithOwner(receiver.Type, name.Text) is not { Method: { IsAccessor: true, IsStatic: false } })
                return null;
            receiver = RequireValue(BindExpression(target.Target), target.Target.Span);

            var value = syntax.Value;
            if (SyntaxFacts.GetCompoundAssignmentOperator(syntax.Operator.Kind) is { } compound)
            {
                if (target.Target is not NameExpressionSyntax)
                {
                    BindExpression(syntax.Value);
                    _diagnostics.ReportCompoundThroughExpression(syntax.Operator.Span, syntax.Operator.Text, target.Member.Text);
                    return new BoundErrorExpression();
                }
                var op = new Token(compound, syntax.Operator.Span, syntax.Operator.Text[..^1]);
                value = new BinaryExpressionSyntax(syntax.Span, target, op, syntax.Value);
            }
            var call = new CallExpressionSyntax(syntax.Span, new MemberAccessExpressionSyntax(target.Span, target.Target, name), [value]);
            return BindMethodCall(receiver, name, call, null, []);
        }
        finally
        {
            _readingProperty = outer;
        }
    }

    /// <summary>
    /// <c>shape.Area</c>, <c>n.IsEven</c>, <c>int.Zero</c>: a property declared in a trait or an `extend` block, which is
    /// its getter, <c>get_Area()</c>, called (through the trait's witness where the receiver needs one). Null if the type
    /// has no such property. A class's own properties are fields to the binder, so they're found before this.
    /// </summary>
    private BoundExpression? BindPropertyGetter(BoundExpression? receiver, Token member, TypeSymbol type, TextSpan span)
    {
        var name = new Token(TokenKind.Identifier, member.Span, "get_" + member.Text);
        var outer = _readingProperty;
        _readingProperty = true;
        try
        {
            if (FindMethodWithOwner(type, name.Text) is not { Method: { IsAccessor: true } getter } || getter.IsStatic != (receiver is null))
                return null;
            Record(member, getter);
            var call = new CallExpressionSyntax(span, new MemberAccessExpressionSyntax(span, new NameExpressionSyntax(member.Span, member), name), []);
            return receiver is null
                ? BindStaticMember(type, name, [], span, null)
                : BindMethodCall(receiver, name, call, null, []);
        }
        finally
        {
            _readingProperty = outer;
        }
    }

    private static FieldSymbol? FindField(TypeSymbol type, string name) => type.OriginalDefinition switch
    {
        RecordSymbol record => record.Fields.FirstOrDefault(f => f.Name == name),
        // A class's own field, or one it inherits from a Piper base class.
        ClassSymbol @class => @class.SelfAndBases().SelectMany(c => c.Fields).FirstOrDefault(f => f.Name == name),
        _ => null,
    };

    /// <summary>Whether members can be found on <paramref name="type"/> through .NET reflection: a .NET or builtin type, or a class with a .NET base.</summary>
    private static bool HasClrMembers(TypeSymbol type) => IsClrBacked(type) || type.OriginalDefinition is ClassSymbol;

    /// <summary>
    /// <c>Option.Some(1)</c> or <c>Option.None</c>. Fieldless variants are written without parentheses,
    /// variants with fields always with them. A generic enum's type arguments come from the fields' values
    /// or, failing that, from the expected type.
    /// </summary>
    private BoundExpression BindVariantCreation(
        EnumSymbol @enum,
        VariantSymbol variant,
        ImmutableArray<ExpressionSyntax>? arguments,
        TextSpan span,
        TypeSymbol? expected)
    {
        if (arguments is null && !variant.Fields.IsEmpty)
        {
            var fields = string.Join(", ", variant.Fields.Select(f => $"{f.Name}: {f.Type}"));
            _diagnostics.ReportVariantRequiresArguments(span, variant.QualifiedName, fields);
            return new BoundErrorExpression();
        }

        if (arguments is not null && variant.Fields.IsEmpty)
        {
            BindArgumentsForDiagnostics(arguments);
            _diagnostics.ReportVariantHasNoFields(span, variant.QualifiedName);
            return new BoundErrorExpression();
        }

        var map = new Dictionary<TypeParameterSymbol, TypeSymbol>();
        Seed(@enum.SelfType, expected, map, @enum.TypeParameters);
        // Named and left out as a record's fields are: `Shape.Rect(height: 3.0, width: 2.0)`.
        var parameters = variant.Fields.Select(f => (f.Name, f.Type, f.Default)).ToList();
        if (BindNamedArguments(span, variant.QualifiedName, parameters, @enum.TypeParameters, map, arguments ?? []) is not var (bound, names, byField))
            return new BoundErrorExpression();

        var type = @enum.Construct(TypeArgumentsFrom(@enum.TypeParameters, map, span));
        CheckContracts(variant.Invariants, variant.InvariantFields, byField, span, variant.QualifiedName, "invariant");
        return AsVariantSet(new BoundVariantCreationExpression(variant, bound, type) { ArgumentNames = names }, @enum, variant, expected);
    }

    /// <summary>
    /// `Assert(condition)`, or `Assert(condition, message)`. Without a message, a failure reports the condition's source
    /// text, as Rust's assert! does: `Assertion failed: total == 10`.
    /// </summary>
    private BoundExpression BindAssert(CallExpressionSyntax syntax, string name)
    {
        if (syntax.Arguments.Length is not (1 or 2))
        {
            BindArgumentsForDiagnostics(syntax.Arguments);
            _diagnostics.ReportWrongArgumentCount(syntax.Span, name, 1, syntax.Arguments.Length);
            return new BoundErrorExpression();
        }
        var conditionSyntax = syntax.Arguments[0];
        var condition = Convert(RequireValue(BindExpression(conditionSyntax, TypeSymbol.Bool), conditionSyntax.Span), TypeSymbol.Bool, conditionSyntax.Span);
        BoundExpression description = syntax.Arguments.Length == 2
            ? Convert(RequireValue(BindExpression(syntax.Arguments[1], TypeSymbol.String), syntax.Arguments[1].Span), TypeSymbol.String, syntax.Arguments[1].Span)
            : new BoundLiteralExpression(_file.Source.ToString(conditionSyntax.Span), TypeSymbol.String);
        return new BoundCallExpression(BuiltinFunctions.Assert, [], [condition, description], TypeSymbol.Unit);
    }

    /// <summary>`AssertEqual(expected, actual)`: both are converted to their common type, which the comparison is made at.</summary>
    private BoundExpression BindAssertEqual(CallExpressionSyntax syntax, string name)
    {
        if (syntax.Arguments.Length != 2)
        {
            BindArgumentsForDiagnostics(syntax.Arguments);
            _diagnostics.ReportWrongArgumentCount(syntax.Span, name, 2, syntax.Arguments.Length);
            return new BoundErrorExpression();
        }
        // The argument with a type of its own is bound first, and gives it to the other: `AssertEqual(Ok(42), Parse(s))`
        // and `AssertEqual(None, Find(id))` as well as `AssertEqual(Find(id), None)`.
        BoundExpression expected, actual;
        if (NeedsContext(syntax.Arguments[0]) && !NeedsContext(syntax.Arguments[1]))
        {
            actual = RequireValue(BindExpression(syntax.Arguments[1]), syntax.Arguments[1].Span);
            expected = RequireValue(BindExpression(syntax.Arguments[0], actual.Type), syntax.Arguments[0].Span);
        }
        else
        {
            expected = RequireValue(BindExpression(syntax.Arguments[0]), syntax.Arguments[0].Span);
            actual = RequireValue(BindExpression(syntax.Arguments[1], expected.Type), syntax.Arguments[1].Span);
        }
        if (expected.Type == TypeSymbol.Error || actual.Type == TypeSymbol.Error)
            return new BoundErrorExpression();
        if (CommonType([expected.Type, actual.Type], null, out _) is not { } type)
        {
            _diagnostics.ReportAssertEqualTypes(syntax.Span, expected.Type, actual.Type);
            return new BoundErrorExpression();
        }
        return new BoundCallExpression(
            BuiltinFunctions.AssertEqual, [type],
            [Convert(expected, type, syntax.Arguments[0].Span), Convert(actual, type, syntax.Arguments[1].Span)],
            TypeSymbol.Unit);
    }

    private BoundErrorExpression BindArgumentsForDiagnostics(ImmutableArray<ExpressionSyntax>? arguments)
    {
        foreach (var argument in arguments ?? [])
        {
            if (argument is not OutArgumentSyntax)
                BindExpression(argument);
        }
        return new BoundErrorExpression();
    }

    /// <summary><c>out</c> outside an argument for a .NET out parameter (Piper functions and function values have none).</summary>
    private BoundErrorExpression ReportMisplacedOut(OutArgumentSyntax syntax)
    {
        _diagnostics.ReportMisplacedOut(syntax.Span);
        return new BoundErrorExpression();
    }

    private BoundErrorExpression ReportMisplacedRef(RefArgumentSyntax syntax)
    {
        BindExpression(syntax.Target);
        _diagnostics.ReportMisplacedRef(syntax.Keyword.Span);
        return new BoundErrorExpression();
    }

    /// <summary>
    /// Binds call arguments, inferring the type parameters in <paramref name="inferred"/> as it goes: an
    /// argument whose parameter type is already known is bound with that as its expected type; otherwise
    /// its type is unified with the parameter type. Arguments are then converted to the parameter types.
    /// </summary>
    /// <summary>
    /// Arguments for a call to a Piper function or method, or a record's construction: positional ones first, then
    /// `name: value` ones in any order, and parameters with defaults may be left out. They're bound in the order they're
    /// written (and stay in that order, with their names, for C# to evaluate). <c>ByParameter</c> gives each parameter
    /// its argument, or its default.
    /// </summary>
    private (ImmutableArray<BoundExpression> Arguments, ImmutableArray<string?> Names, ImmutableArray<BoundExpression> ByParameter)? BindNamedArguments(
        TextSpan span,
        string calleeName,
        IReadOnlyList<(string Name, TypeSymbol Type, ParameterDefault? Default)> parameters,
        IReadOnlyList<TypeParameterSymbol> inferred,
        Dictionary<TypeParameterSymbol, TypeSymbol> map,
        ImmutableArray<ExpressionSyntax> arguments,
        VariableSymbol? @params = null)
    {
        if (@params is not null)
            arguments = PackParams(parameters, @params, map, arguments);
        if (arguments.Length == parameters.Count && !arguments.Any(a => a is NamedArgumentSyntax))
        {
            var positional = BindArguments(span, calleeName, parameters.Select(p => p.Type), inferred, map, arguments);
            return positional is { } all ? (all, [], all) : null;
        }

        var unwrapped = arguments.Select(a => a is NamedArgumentSyntax named ? named.Value : a).ToImmutableArray();
        var indices = new List<int>();
        bool valid = true, sawNamed = false;
        for (int i = 0; i < arguments.Length; i++)
        {
            int index;
            if (arguments[i] is NamedArgumentSyntax named)
            {
                sawNamed = true;
                index = parameters.ToList().FindIndex(p => p.Name == named.Name.Text);
                if (index < 0)
                {
                    _diagnostics.ReportNamedArgument(named.Name.Span, $"'{calleeName}' has no parameter named '{named.Name.Text}'.");
                    valid = false;
                    continue;
                }
            }
            else if (sawNamed)
            {
                _diagnostics.ReportNamedArgument(arguments[i].Span, "Positional arguments must come before named ones.");
                valid = false;
                continue;
            }
            else
            {
                index = i;
                if (index >= parameters.Count)
                {
                    BindArgumentsForDiagnostics(unwrapped);
                    _diagnostics.ReportWrongArgumentCount(span, calleeName, parameters.Count, arguments.Length);
                    return null;
                }
            }
            if (indices.Contains(index))
            {
                _diagnostics.ReportNamedArgument(arguments[i].Span, $"'{parameters[index].Name}' is given more than once.");
                valid = false;
                continue;
            }
            indices.Add(index);
        }
        if (!valid)
        {
            BindArgumentsForDiagnostics(unwrapped);
            return null;
        }
        if (Enumerable.Range(0, parameters.Count).FirstOrDefault(i => !indices.Contains(i) && parameters[i].Default is null, -1) is var missing and >= 0)
        {
            BindArgumentsForDiagnostics(unwrapped);
            // Without names, it's simply too few arguments.
            if (arguments.Any(a => a is NamedArgumentSyntax))
                _diagnostics.ReportNamedArgument(span, $"'{calleeName}' needs an argument for '{parameters[missing].Name}'.");
            else
                _diagnostics.ReportWrongArgumentCount(span, calleeName, parameters.Count(p => p.Default is null), arguments.Length);
            return null;
        }

        var bound = BindArguments(span, calleeName, indices.Select(i => parameters[i].Type), inferred, map, unwrapped);
        if (bound is not { } boundArguments)
            return null;
        var names = arguments.Select(a => a is NamedArgumentSyntax named ? named.Name.Text : null).ToImmutableArray();
        var byParameter = parameters.Select((p, i) => indices.IndexOf(i) is >= 0 and var j ? boundArguments[j] : p.Default!.Value).ToImmutableArray();
        // Those .NET has no default for are given here, by name.
        var given = Enumerable.Range(0, ParameterDefault.NotInDotNet(parameters.Select(p => p.Default))).Where(i => !indices.Contains(i)).ToList();
        if (given.Count > 0)
            (boundArguments, names) = ([.. boundArguments, .. given.Select(i => byParameter[i])], [.. names, .. given.Select(i => parameters[i].Name)]);
        return (boundArguments, names.All(n => n is null) ? [] : names, byParameter);
    }

    /// <summary>The last of <paramref name="parameters"/> if it's <c>params</c>, for <see cref="BindNamedArguments"/>.</summary>
    private static VariableSymbol? ParamsOf(ImmutableArray<VariableSymbol> parameters) =>
        parameters is [.., { IsParams: true } last] ? last : null;

    /// <summary>
    /// A call to a function with a <c>params</c> parameter, <c>Log("{0} of {1}", 1, 2)</c>, with the arguments the
    /// parameter takes gathered into a collection literal and passed by name: <c>Log("…", args: [1, 2])</c>. With as
    /// many arguments as parameters, the last is the array itself if it is one (<c>Log("…", values)</c>), as in C#.
    /// A call that names the parameter, or gives too few arguments for the others, is left alone.
    /// </summary>
    private ImmutableArray<ExpressionSyntax> PackParams(
        IReadOnlyList<(string Name, TypeSymbol Type, ParameterDefault? Default)> parameters,
        VariableSymbol @params,
        Dictionary<TypeParameterSymbol, TypeSymbol> map,
        ImmutableArray<ExpressionSyntax> arguments)
    {
        int fixedCount = parameters.Count - 1;
        var positional = arguments.TakeWhile(a => a is not NamedArgumentSyntax).ToList();
        var named = arguments.Skip(positional.Count).ToList();
        if (named.Any(a => a is NamedArgumentSyntax n && n.Name.Text == @params.Name) || positional.Count < fixedCount && named.Count == 0 &&
            parameters.Take(fixedCount).Skip(positional.Count).Any(p => p.Default is null))
            return arguments;
        if (positional.Count == parameters.Count)
        {
            var arrayType = TypeSubstitution.Substitute(@params.Type, map);
            var last = Trial(() => BindExpression(positional[^1], arrayType), out bool failed);
            // For `params items: T[]`, any array is one, and gives T.
            bool generic = arrayType.TypeArguments is [TypeParameterSymbol];
            if (!failed && (last.Type == arrayType || last.Type == TypeSymbol.Never || generic && last.Type is ClrTypeSymbol { IsArray: true, Rank: 1 }))
                return arguments;
        }

        var elements = positional.Skip(fixedCount).ToImmutableArray();
        var span = elements.IsEmpty
            ? new TextSpan(arguments.LastOrDefault()?.Span.End ?? 0, 0)
            : TextSpan.FromBounds(elements[0].Span.Start, elements[^1].Span.End);
        var name = new Token(TokenKind.Identifier, span, @params.Name) { IsGenerated = true };
        var packed = new NamedArgumentSyntax(span, name, new CollectionExpressionSyntax(span, elements));
        return [.. positional.Take(fixedCount), .. named, packed];
    }

    private static IReadOnlyList<(string Name, TypeSymbol Type, ParameterDefault? Default)> Signature(IEnumerable<VariableSymbol> parameters) =>
        [.. parameters.Select(p => (p.Name, p.Type, p.Default))];

    private ImmutableArray<BoundExpression>? BindArguments(
        TextSpan span,
        string calleeName,
        IEnumerable<TypeSymbol> parameterTypes,
        IReadOnlyList<TypeParameterSymbol> inferred,
        Dictionary<TypeParameterSymbol, TypeSymbol> map,
        ImmutableArray<ExpressionSyntax> arguments)
    {
        var declared = parameterTypes.ToList();
        if (declared.Count != arguments.Length)
        {
            BindArgumentsForDiagnostics(arguments);
            _diagnostics.ReportWrongArgumentCount(span, calleeName, declared.Count, arguments.Length);
            return null;
        }

        // Arguments with a type of their own are bound first, as they fix the type parameters. Then those with none
        // (`None`, `Ok(1)`, `[]`), which take theirs from the others: `Same(None, Some(3))`, `Pick([], [1, 2])`. Lambdas
        // come last: the others usually fix their parameter types (map(xs, x => x * 2) learns T from xs), and the
        // lambda's body then tells us the rest (U).
        var bound = new BoundExpression[declared.Count];
        static int Pass(ExpressionSyntax argument) => argument is LambdaExpressionSyntax ? 2 : NeedsContext(argument) ? 1 : 0;
        foreach (int pass in new[] { 0, 1, 2 })
        {
            for (int i = 0; i < declared.Count; i++)
            {
                if (Pass(arguments[i]) != pass)
                    continue;

                var unresolved = inferred.Where(p => !map.ContainsKey(p)).ToHashSet();
                var parameterType = TypeSubstitution.Substitute(declared[i], map);
                bool known = !TypeSubstitution.Mentions(parameterType, unresolved);

                BoundExpression argument;
                if (!known && arguments[i] is LambdaExpressionSyntax lambda &&
                    DelegateSignature(parameterType) is { } signature &&
                    !signature.Parameters.Any(p => TypeSubstitution.Mentions(p, unresolved)))
                {
                    // Parameter types known, result type not: infer it from the body.
                    argument = BindLambdaWith(lambda, signature.Parameters, returnType: null, delegateType: null);
                }
                else if (!known && arguments[i] is CollectionExpressionSyntax collection &&
                         parameterType is ClrTypeSymbol { IsArray: true, Rank: 1, TypeArguments: [var element] } &&
                         Trial(() => BindExpression(collection), out bool failedAlone) is { Type.TypeArguments: [var given] } && !failedAlone)
                {
                    // `F([1, 2])` or a params call for `xs: T[]`: T comes from the literal's elements, which then make
                    // the array (alone, the literal would be a List).
                    Infer(element, given, map, unresolved);
                    parameterType = TypeSubstitution.Substitute(declared[i], map);
                    known = !TypeSubstitution.Mentions(parameterType, unresolved);
                    argument = BindExpression(arguments[i], known ? parameterType : null);
                }
                else
                {
                    argument = BindExpression(arguments[i], known ? parameterType : null);
                }

                argument = RequireArgument(argument, arguments[i].Span);
                if (!known && argument.Type != TypeSymbol.Never)
                    Infer(declared[i], argument.Type, map, unresolved);
                bound[i] = argument;
            }
        }

        foreach (var parameter in inferred)
        {
            if (!map.ContainsKey(parameter))
            {
                _diagnostics.ReportCannotInferTypeArgument(span, parameter.Name, calleeName);
                map[parameter] = TypeSymbol.Error;
            }
        }

        return [.. bound.Select((argument, i) =>
            Convert(argument, TypeSubstitution.Substitute(declared[i], map), arguments[i].Span))];
    }

    /// <summary>Uses the expected type of a call's result to fix type parameters before looking at the arguments.</summary>
    private void Seed(
        TypeSymbol declaredResult,
        TypeSymbol? expected,
        Dictionary<TypeParameterSymbol, TypeSymbol> map,
        IReadOnlyList<TypeParameterSymbol> inferred)
    {
        if (expected is not null && inferred.Count > 0)
            Infer(declaredResult, expected, map, inferred.ToHashSet());
    }

    /// <summary>Matches <paramref name="declared"/> against <paramref name="actual"/>, binding type parameters it finds.</summary>
    private void Infer(
        TypeSymbol declared,
        TypeSymbol actual,
        Dictionary<TypeParameterSymbol, TypeSymbol> map,
        IReadOnlySet<TypeParameterSymbol> inferred)
    {
        if (!actual.IsValueType || actual == TypeSymbol.Error)
            return;

        switch (declared)
        {
            case TypeParameterSymbol parameter when inferred.Contains(parameter):
                map.TryAdd(parameter, actual);
                break;
            case ConstructedTypeSymbol constructed when actual is ConstructedTypeSymbol other && other.Definition == constructed.Definition:
                for (int i = 0; i < constructed.TypeArguments.Length; i++)
                    Infer(constructed.TypeArguments[i], other.TypeArguments[i], map, inferred);
                break;
            case ConstructedTypeSymbol { IsOption: true } optional:
                // A plain value passed for a T? parameter (implicit Some) still tells us T.
                Infer(optional.TypeArguments[0], actual, map, inferred);
                break;
            case TupleTypeSymbol tuple when actual is TupleTypeSymbol other && other.ElementTypes.Length == tuple.ElementTypes.Length:
                for (int i = 0; i < tuple.ElementTypes.Length; i++)
                    Infer(tuple.ElementTypes[i], other.ElementTypes[i], map, inferred);
                break;
            case ClrTypeSymbol { TypeArguments.IsEmpty: false } clr:
            {
                // List<T> against List<Int>, IEnumerable<T> against Int[].
                var match = SelfAndBaseTypes(actual).OfType<ClrTypeSymbol>().FirstOrDefault(t => t.Definition == clr.Definition);
                if (match is not null)
                {
                    for (int i = 0; i < clr.TypeArguments.Length; i++)
                        Infer(clr.TypeArguments[i], match.TypeArguments[i], map, inferred);
                }
                break;
            }
        }
    }

    private ImmutableArray<TypeSymbol> TypeArgumentsFrom(
        ImmutableArray<TypeParameterSymbol> parameters,
        Dictionary<TypeParameterSymbol, TypeSymbol> map,
        TextSpan span)
    {
        var arguments = parameters.Select(p => map.TryGetValue(p, out var t) ? t : TypeSymbol.Error).ToImmutableArray();
        CheckConstraints(parameters, arguments, span);
        return arguments;
    }

    private BoundExpression BindMemberAccess(MemberAccessExpressionSyntax syntax, TypeSymbol? expected)
    {
        switch (ResolveContainer(syntax.Target))
        {
            case NamespaceSymbol @namespace when !syntax.Member.IsMissing:
            {
                var member = MemberOf(@namespace, syntax.Member.Text) ?? NotInNamespace(syntax.Member, @namespace);
                return BindSymbolAsValue(member, syntax.Member, syntax.Span, expected, syntax.TypeArguments);
            }
            // Only functions and types take type arguments: `p.x<Int>` and `Int.MaxValue<Long>` are errors.
            case var _ when !syntax.TypeArguments.IsEmpty:
                _diagnostics.ReportNotGeneric(syntax.Member.Span, syntax.Member.Text);
                return new BoundErrorExpression();
            case TypeSymbol type:
                return BindStaticMember(type, syntax.Member, arguments: null, syntax.Span, expected);
            case ClrTypeGroupSymbol group when NonGenericMember(group) is { } nonGeneric:
                return BindStaticMember(nonGeneric, syntax.Member, arguments: null, syntax.Span, expected);
            case NamespaceSymbol or ClrTypeGroupSymbol or ErrorSymbol:
                return new BoundErrorExpression();
        }

        var target = RequireValue(BindExpression(syntax.Target), syntax.Target.Span);
        if (target.Type == TypeSymbol.Error || syntax.Member.IsMissing)
            return new BoundErrorExpression();

        if (FindField(target.Type, syntax.Member.Text) is { } field)
        {
            Record(syntax.Member, field);
            CheckFieldAccessible(field, syntax.Member, target);
            return new BoundFieldAccessExpression(target, field, TypeSubstitution.FieldType(field, target.Type));
        }
        if (ReportStaticFieldThroughInstance(target.Type, syntax.Member))
            return new BoundErrorExpression();
        // `shape.Area`: a property a trait or extend block declares.
        if (BindPropertyGetter(target, syntax.Member, target.Type, syntax.Span) is { } property)
            return property;
        if (_semantic is not null)
            Record(syntax.Member, FindMethod(target.Type, syntax.Member.Text));

        // `pair.Item1`, `point.x`.
        if (target.Type is TupleTypeSymbol tuple && tuple.IndexOf(syntax.Member.Text) is >= 0 and var index)
            return new BoundTupleElementExpression(target, index, tuple.ElementTypes[index]);

        // sb.Length, list.Count, "abc".Length
        if (FindMethod(target.Type, syntax.Member.Text) is null && HasClrMembers(target.Type))
            return BindClrInstanceMember(target, syntax.Member);

        if (FindMethod(target.Type, syntax.Member.Text) is not null)
            _diagnostics.ReportNotAValue(syntax.Member.Span, syntax.Member.Text, "method");
        else
            _diagnostics.ReportUnknownMember(syntax.Member.Span, target.Type, syntax.Member.Text);
        return new BoundErrorExpression();
    }

    // Control flow

    private BoundExpression BindIf(IfExpressionSyntax syntax, TypeSymbol? expected)
    {
        // `if ok { Ok(v) } else { Err(e) }`: branches building a Result or Option say its type between them.
        if (expected is null && syntax.Else is { } elseBranch && AnyBuildsVariant([syntax.Then, elseBranch]))
        {
            expected = BranchesType([syntax.Then, elseBranch], (i, body) =>
            {
                var outer = _scope;
                _scope = new Scope(outer);
                try
                {
                    var type = Trial(() =>
                    {
                        // The then-branch sees what the condition binds.
                        if (i == 0)
                            BindCondition(syntax.Condition, allowPatternBindings: true);
                        return BindExpression(body).Type;
                    }, out bool failed);
                    return failed ? null : type;
                }
                finally
                {
                    _scope = outer;
                }
            });
        }

        // Variables bound by `is` in the condition are in scope in the then-block, but not the else.
        var outer = _scope;
        _scope = new Scope(outer);
        var outerOutScope = _outScope;
        _outScope = outer;
        // A guard's unwrapped out variables join the outer scope after the then-block, where the call returned false.
        var afterGuard = new Scope(null);
        var condition = GuardCall(syntax) is { } guard
            ? WithOutsKnownTrue(guard, afterGuard, () => BindCondition(syntax.Condition, allowPatternBindings: true))
            : BindCondition(syntax.Condition, allowPatternBindings: true);
        _outScope = outerOutScope;
        var then = BindBlock(syntax.Then, expected);
        _scope = outer;
        foreach (var variable in afterGuard.Symbols)
        {
            if (!outer.TryDeclare(variable))
                _diagnostics.ReportDuplicateDeclaration(syntax.Condition.Span, variable.Name);
        }
        if (syntax.Else is null)
            return new BoundIfExpression(condition, then, null, TypeSymbol.Unit);

        var @else = BindExpression(syntax.Else, expected);
        var type = CommonType([then.Type, @else.Type], expected, out _);
        if (type is null)
        {
            _diagnostics.ReportIncompatibleBranches(syntax.Question?.Span ?? new TextSpan(syntax.Span.Start, 2), then.Type, @else.Type, syntax.Question is not null);
            type = TypeSymbol.Error;
        }

        if (NeedsBranchConversion(type))
            return new BoundIfExpression(condition, ConvertBlock(then, type), ConvertBranch(@else, type), type);
        return new BoundIfExpression(condition, then, @else, type);
    }

    /// <summary>
    /// The type of an expression whose value comes from one of several branches: Never is ignored and
    /// numeric types widen. If the branches have no common type but all convert to the expected type
    /// (e.g. two records implementing a trait), that is used. Null if there is no common type.
    /// </summary>
    private TypeSymbol? CommonType(IReadOnlyList<TypeSymbol> types, TypeSymbol? expected, out int failedIndex)
    {
        failedIndex = -1;
        var common = TypeSymbol.Never;
        for (int i = 0; i < types.Count; i++)
        {
            var unified = Unify(common, types[i]);
            if (unified is null)
            {
                failedIndex = i;
                break;
            }
            common = unified;
        }

        if (failedIndex < 0)
            return common;

        if (expected is not null && types.All(t => t == TypeSymbol.Never || IsConvertible(t, expected)))
        {
            failedIndex = -1;
            return expected;
        }
        return null;
    }

    private TypeSymbol? Unify(TypeSymbol a, TypeSymbol b)
    {
        if (a == TypeSymbol.Error || b == TypeSymbol.Error)
            return TypeSymbol.Error;
        if (a == TypeSymbol.Never || a == b)
            return b;
        if (b == TypeSymbol.Never)
            return a;
        if (IsConvertible(a, b))
            return b;
        if (IsConvertible(b, a))
            return a;
        return null;
    }

    private static bool NeedsBranchConversion(TypeSymbol type) => type.IsNumeric || type.IsTrait || type is TupleTypeSymbol || type.IsOption;

    /// <param name="allowPatternBindings">
    /// True for if/while conditions and match guards: an <c>is</c> pattern there may bind variables, which
    /// are then in scope for the rest of a <c>&amp;&amp;</c> chain and the body, as with C#'s definite assignment.
    /// </param>
    private BoundExpression BindCondition(ExpressionSyntax syntax, bool allowPatternBindings = false)
    {
        var condition = allowPatternBindings ? BindBindingCondition(syntax) : BindExpression(syntax);
        if (condition.Type == TypeSymbol.Error || condition.Type == TypeSymbol.Bool)
            return condition;
        _diagnostics.ReportConditionNotBool(syntax.Span, condition.Type);
        return new BoundErrorExpression();
    }

    private BoundExpression BindBindingCondition(ExpressionSyntax syntax)
    {
        switch (syntax)
        {
            case IsExpressionSyntax test:
                return BindIs(test, allowBindings: true);

            case ParenthesizedExpressionSyntax parenthesized:
                return BindBindingCondition(parenthesized.Expression);

            case BinaryExpressionSyntax { Operator.Kind: TokenKind.AmpersandAmpersand } and:
            {
                var left = BindCondition(and.Left, allowPatternBindings: true);
                var right = BindCondition(and.Right, allowPatternBindings: true);
                if (left.Type == TypeSymbol.Error || right.Type == TypeSymbol.Error)
                    return new BoundErrorExpression();
                return new BoundBinaryExpression(left, BoundBinaryOperatorKind.LogicalAnd, right, TypeSymbol.Bool);
            }

            // The rest of the chain and the body only run if this call returned true.
            case CallExpressionSyntax call:
                return WithOutsKnownTrue(call, _scope, () => BindExpression(syntax));

            default:
                return BindExpression(syntax);
        }
    }

    private T WithOutsKnownTrue<T>(CallExpressionSyntax call, Scope scope, Func<T> bind)
    {
        var outer = _outsKnownTrue;
        _outsKnownTrue = (call.Arguments, scope);
        try
        {
            return bind();
        }
        finally
        {
            _outsKnownTrue = outer;
        }
    }

    /// <summary><c>if !d.TryGetValue(k, out let v) { return; }</c>: a guard whose call returned true wherever v is in scope.</summary>
    private static CallExpressionSyntax? GuardCall(IfExpressionSyntax syntax)
    {
        if (syntax.Else is not null || !EndsInJump(syntax.Then))
            return null;
        var condition = syntax.Condition;
        while (condition is ParenthesizedExpressionSyntax parenthesized)
            condition = parenthesized.Expression;
        if (condition is not UnaryExpressionSyntax { Operator.Kind: TokenKind.Bang, Operand: var operand })
            return null;
        while (operand is ParenthesizedExpressionSyntax parenthesized)
            operand = parenthesized.Expression;
        return operand as CallExpressionSyntax;
    }

    private static bool EndsInJump(BlockExpressionSyntax block) => block.Trailing switch
    {
        ThrowExpressionSyntax => true,
        null => block.Statements.LastOrDefault() is ReturnStatementSyntax or BreakStatementSyntax or ContinueStatementSyntax or
            ExpressionStatementSyntax { Expression: ThrowExpressionSyntax },
        _ => false,
    };

    // Null safety

    /// <summary><c>value is Pattern</c>. Bindings are declared in the current scope, which the caller has set up.</summary>
    private BoundExpression BindIs(IsExpressionSyntax syntax, bool allowBindings)
    {
        var value = RequireValue(BindExpression(syntax.Expression), syntax.Expression.Span);
        var pattern = BindPattern(syntax.Pattern, value.Type, allowBindings: true);
        if (!allowBindings && pattern.HasBindings)
            _diagnostics.ReportIsBindingOutsideCondition(syntax.Pattern.Span);
        if (value.Type == TypeSymbol.Error)
            return new BoundErrorExpression();
        return new BoundIsPatternExpression(value, pattern);
    }

    /// <summary><c>null</c> is the None of the optional type the context expects.</summary>
    /// <summary>Named arguments work in calls to Piper functions, methods, records and enum variants; anywhere else they're an error.</summary>
    private BoundExpression BindMisplacedNamedArgument(NamedArgumentSyntax syntax, TypeSymbol? expected)
    {
        _diagnostics.ReportNamedArgument(syntax.Name.Span, "Named arguments can only be used in calls to Piper functions and methods, and when making records and enum variants.");
        return BindExpression(syntax.Value, expected);
    }

    private BoundExpression BindNull(NullLiteralExpressionSyntax syntax, TypeSymbol? expected)
    {
        if (expected is { IsOption: true })
            return new BoundVariantCreationExpression(_option.FindVariant("None")!, [], expected);
        if (expected != TypeSymbol.Error)
            _diagnostics.ReportNullWithoutOptionalType(syntax.Span);
        return new BoundErrorExpression();
    }

    /// <summary><c>left ?? right</c>: the left's value if it has one, otherwise <c>right</c> (only evaluated then).</summary>
    private BoundExpression BindNullCoalescing(BinaryExpressionSyntax syntax)
    {
        var left = RequireValue(BindExpression(syntax.Left), syntax.Left.Span);
        if (left.Type == TypeSymbol.Error || !left.Type.IsOption)
        {
            if (left.Type != TypeSymbol.Error)
                _diagnostics.ReportRequiresOptional(syntax.Operator.Span, "??", left.Type);
            BindExpression(syntax.Right);
            return new BoundErrorExpression();
        }

        var valueType = left.Type.TypeArguments[0];
        // `x ?? throw …`: a right side that never completes is fine.
        var right = BindExpression(syntax.Right, valueType);
        if (right.Type == TypeSymbol.Never)
            return new BoundNullCoalescingExpression(left, right, valueType);
        right = RequireValue(right, syntax.Right.Span);

        // `a ?? b ?? c` where b is optional too keeps the result optional.
        if (right.Type == left.Type)
            return new BoundNullCoalescingExpression(left, right, left.Type);

        return new BoundNullCoalescingExpression(left, Convert(right, valueType, syntax.Right.Span), valueType);
    }

    /// <summary>
    /// <c>target?.chain</c>: the chain is bound against the unwrapped target. The result is optional
    /// (flattened if the chain already is), or Unit when the chain is a call made for its effect.
    /// A Result has no conditional access, so on one <c>f()?.name</c> is <c>(f()?).name</c>.
    /// </summary>
    /// <summary>
    /// <c>x ?&gt; f(a)</c>: on an Option, <c>f(v, a)</c> when x is <c>Some(v)</c>, otherwise None, giving an optional
    /// (flattened when f returns one, as <c>?.</c> does). On a Result, <c>f(v, a)</c> when x is <c>Ok(v)</c>, as an
    /// <c>Ok</c> unless f returns a Result itself, with an <c>Err</c> passing through unchanged.
    /// </summary>
    private BoundExpression BindOptionalPipe(PipeExpressionSyntax syntax)
    {
        var target = RequireValue(BindExpression(syntax.Left), syntax.Left.Span);
        var call = syntax with { Left = new ImplicitReceiverSyntax(syntax.Left.Span), IsOptional = false };
        if (target.Type.IsResult)
            return BindResultPipe(target, call);

        bool valid = target.Type.IsOption;
        if (!valid && target.Type != TypeSymbol.Error)
            _diagnostics.ReportRequiresOptional(syntax.Operator.Span, "?>", target.Type);
        var receiver = new VariableSymbol("value", valid ? target.Type.TypeArguments[0] : target.Type, isMutable: false, VariableKind.Temporary);
        _implicitReceivers.Push(new BoundVariableExpression(receiver));
        var whenSome = BindExpression(call);
        _implicitReceivers.Pop();
        if (!valid || whenSome.Type == TypeSymbol.Error)
            return new BoundErrorExpression();
        return new BoundConditionalAccessExpression(target, receiver, whenSome, WhenSomeType(whenSome.Type));
    }

    /// <summary><c>result ?&gt; f</c>: <c>match result { Ok(v) =&gt; Ok(f(v)), Err(e) =&gt; Err(e) }</c>, without the inner Ok when f gives a Result.</summary>
    private BoundExpression BindResultPipe(BoundExpression target, PipeExpressionSyntax call)
    {
        var (okType, errorType) = (target.Type.TypeArguments[0], target.Type.TypeArguments[1]);
        var value = new VariableSymbol("value", okType, isMutable: false, VariableKind.PatternVariable);
        _implicitReceivers.Push(new BoundVariableExpression(value));
        var whenOk = BindExpression(call);
        _implicitReceivers.Pop();
        if (whenOk.Type == TypeSymbol.Error)
            return new BoundErrorExpression();

        var (ok, err) = (_result.FindVariant("Ok")!, _result.FindVariant("Err")!);
        var error = new VariableSymbol("error", errorType, isMutable: false, VariableKind.PatternVariable);
        TypeSymbol type;
        BoundExpression okBody, errBody;
        if (whenOk.Type == TypeSymbol.Unit)
        {
            // `result ?> Print`: run it for an Ok, and do nothing for an Err.
            (type, okBody, errBody) = (TypeSymbol.Unit, whenOk, new BoundBlockExpression([], null, TypeSymbol.Unit));
        }
        else if (whenOk.Type.IsResult)
        {
            type = whenOk.Type;
            if (whenOk.Type.TypeArguments[1] != errorType)
            {
                _diagnostics.ReportCannotConvert(call.Right.Span, whenOk.Type, _result.Construct([whenOk.Type.TypeArguments[0], errorType]));
                return new BoundErrorExpression();
            }
            (okBody, errBody) = (whenOk, new BoundVariantCreationExpression(err, [new BoundVariableExpression(error)], type));
        }
        else
        {
            type = _result.Construct([whenOk.Type, errorType]);
            (okBody, errBody) = (new BoundVariantCreationExpression(ok, [whenOk], type), new BoundVariantCreationExpression(err, [new BoundVariableExpression(error)], type));
        }
        return new BoundMatchExpression(target, [
            new BoundMatchArm(new BoundConstructorPattern(ok, [new BoundBindingPattern(value)], target.Type), null, okBody),
            new BoundMatchArm(new BoundConstructorPattern(err, [new BoundBindingPattern(error)], target.Type), null, errBody),
        ], type);
    }

    /// <summary>The type of <c>x?.member</c> or <c>x ?&gt; f</c>: an optional of what it gives, unless that's already optional (or unit).</summary>
    private TypeSymbol WhenSomeType(TypeSymbol type) => type switch
    {
        { IsValueType: false } => TypeSymbol.Unit,
        { IsOption: true } optional => optional,
        var value => _option.Construct([value]),
    };

    private BoundExpression BindConditionalAccess(ConditionalAccessExpressionSyntax syntax)
    {
        var target = RequireValue(BindExpression(syntax.Target), syntax.Target.Span);
        if (target.Type.IsResult)
        {
            var unwrapped = BindTryOperand(target, TextSpan.FromBounds(syntax.Target.Span.Start, syntax.WhenNotNull.Span.Start + 1));
            _implicitReceivers.Push(unwrapped);
            var chain = BindExpression(syntax.WhenNotNull);
            _implicitReceivers.Pop();
            return unwrapped is BoundErrorExpression ? unwrapped : chain;
        }

        bool valid = target.Type.IsOption;
        if (!valid && target.Type != TypeSymbol.Error)
            _diagnostics.ReportRequiresOptional(syntax.WhenNotNull.Span, "?.", target.Type);

        var receiverType = valid ? target.Type.TypeArguments[0] : target.Type;
        var receiver = new VariableSymbol("value", receiverType, isMutable: false, VariableKind.Temporary);
        _implicitReceivers.Push(new BoundVariableExpression(receiver));
        var whenNotNull = BindExpression(syntax.WhenNotNull);
        _implicitReceivers.Pop();

        if (!valid || whenNotNull.Type == TypeSymbol.Error)
            return new BoundErrorExpression();

        return new BoundConditionalAccessExpression(target, receiver, whenNotNull, WhenSomeType(whenNotNull.Type));
    }

    /// <summary><c>operand?</c>: unwraps, or returns the None/Err to the caller (the function must return the same kind).</summary>
    private BoundExpression BindTry(TryExpressionSyntax syntax)
    {
        var operand = RequireValue(BindExpression(syntax.Operand), syntax.Operand.Span);
        return BindTryOperand(operand, syntax.Span);
    }

    private BoundExpression BindTryOperand(BoundExpression operand, TextSpan span)
    {
        if (operand.Type == TypeSymbol.Error)
            return new BoundErrorExpression();
        // Nor can a tree: `x?`, or `result?.name`, which is the same on a Result.
        if (_inExpressionTree)
        {
            if (_trials == 0)
                _diagnostics.ReportNotInExpressionTree(span, "'?', which returns early");
            return operand.Type.IsOption || operand.Type.IsResult
                ? new BoundTryExpression(operand, operand.Type.TypeArguments[0], _return!.Type)
                : new BoundErrorExpression();
        }
        // `?` returns early, which a finally (or defer) block can't do.
        if (_finallyLoopDepth >= 0)
        {
            _diagnostics.ReportJumpOutOfFinally(span, "?");
            return new BoundErrorExpression();
        }

        var returnType = _return!.Type;
        if (operand.Type.IsOption)
        {
            if (returnType.IsOption)
                return new BoundTryExpression(operand, operand.Type.TypeArguments[0], returnType);
            if (returnType != TypeSymbol.Error)
                _diagnostics.ReportTryOutsideOptionalFunction(span, "Option");
            return new BoundErrorExpression();
        }

        if (operand.Type.IsResult)
        {
            if (!returnType.IsResult)
            {
                if (returnType != TypeSymbol.Error)
                    _diagnostics.ReportTryOutsideOptionalFunction(span, "Result");
                return new BoundErrorExpression();
            }

            var error = operand.Type.TypeArguments[1];
            var returnedError = returnType.TypeArguments[1];
            if (!IsConvertible(error, returnedError))
            {
                _diagnostics.ReportCannotConvert(span, error, returnedError);
                return new BoundErrorExpression();
            }
            return new BoundTryExpression(operand, operand.Type.TypeArguments[0], returnType);
        }

        _diagnostics.ReportTryOperandNotOptional(span, operand.Type);
        return new BoundErrorExpression();
    }

    // Conversions

    /// <summary>
    /// Numeric widening; a value of a type that implements a trait used as that trait; or a plain value
    /// used as an optional one (implicit Some, like C#'s <c>int</c> to <c>int?</c>).
    /// </summary>
    private bool IsConvertible(TypeSymbol from, TypeSymbol to) =>
        Operators.IsImplicitlyConvertible(from, to) ||
        (IsInterfaceType(to) && from.IsValueType && Implements(from, to)) ||
        (to.IsOption && from.IsValueType && IsConvertible(from, to.TypeArguments[0])) ||
        // .NET reference conversions: List<Int> to IEnumerable<Int>, String to IEnumerable<Char>, anything to object.
        (to is ClrTypeSymbol && from.IsValueType && (ClrTypes.ToClr(to) == typeof(object) || SelfAndBaseTypes(from).Contains(to))) ||
        // A class to one of its Piper base classes.
        (from.OriginalDefinition is ClassSymbol && to.OriginalDefinition is ClassSymbol && SelfAndBaseTypes(from).Contains(to)) ||
        // A .NET implicit conversion operator: `let big: BigInteger = 5;`.
        (from.IsValueType && ImplicitClrConversion(from, to) is not null) ||
        (from is TupleTypeSymbol fromTuple && to is TupleTypeSymbol toTuple && IsTupleConvertible(fromTuple, toTuple)) ||
        // List<(Int, Int)> to List<(a: Int, b: Int)>: tuple names don't matter, at any depth.
        (from.IsValueType && TypeSubstitution.WithoutTupleNames(from) == TypeSubstitution.WithoutTupleNames(to)) ||
        (from.IsValueType && IsVariantConversion(from, to)) ||
        IsErrorSetConversion(from, to);

    /// <summary>
    /// .NET variance, as in C#: <c>List&lt;Circle&gt;</c> to <c>IEnumerable&lt;Shape&gt;</c>, <c>Func&lt;Dog&gt;</c> to
    /// <c>Func&lt;Animal&gt;</c>. One of <paramref name="from"/>'s interfaces (or itself) is <paramref name="to"/>'s
    /// variant interface or delegate, with each covariant (`out`) type argument converting to the target's by reference,
    /// each contravariant (`in`) one the other way, and the rest the same. Value types don't vary: an int becomes a
    /// trait only by boxing, so a List&lt;int&gt; isn't an IEnumerable&lt;Shape&gt;.
    /// </summary>
    private bool IsVariantConversion(TypeSymbol from, TypeSymbol to)
    {
        if (to is not ClrTypeSymbol { TypeArguments.Length: > 0, Definition: var definition } target ||
            !(definition.Type.IsInterface || typeof(Delegate).IsAssignableFrom(definition.Type)))
            return false;
        var parameters = definition.Type.GetGenericArguments();
        if (parameters.All(p => (p.GenericParameterAttributes & System.Reflection.GenericParameterAttributes.VarianceMask) == 0))
            return false;

        bool ByReference(TypeSymbol source, TypeSymbol destination) =>
            source == destination ||
            (ClrTypes.IsReferenceType(source) && ClrTypes.IsReferenceType(destination) && source.IsValueType && IsConvertible(source, destination));

        return SelfAndBaseTypes(from).OfType<ClrTypeSymbol>().Where(t => t.Definition == definition && t != to).Any(candidate =>
            candidate.TypeArguments.Zip(target.TypeArguments, parameters).All(t =>
                (t.Third.GenericParameterAttributes & System.Reflection.GenericParameterAttributes.VarianceMask) switch
                {
                    System.Reflection.GenericParameterAttributes.Covariant => ByReference(t.First, t.Second),
                    System.Reflection.GenericParameterAttributes.Contravariant => ByReference(t.Second, t.First),
                    _ => t.First == t.Second,
                }));
    }

    /// <summary>
    /// Whether `x op= y` can store its result in x (of type <paramref name="target"/>), as in C#: when the result converts
    /// implicitly, or when it's numeric and y itself converts implicitly to x's type (or is a shift's count), so `b += 1`
    /// and `b <<= n` work on a Byte.
    /// </summary>
    private bool CompoundResultFits(BinaryOperatorResolution resolution, TypeSymbol target, BoundExpression value) =>
        resolution.ResultType == target || IsConvertible(resolution.ResultType, target) ||
        (target.IsNumeric && resolution.ResultType.IsNumeric &&
         (IsConvertible(value.Type, target) || ConstantFolding.FitsImplicitly(value, target) ||
          resolution.Kind is BoundBinaryOperatorKind.LeftShift or BoundBinaryOperatorKind.RightShift));

    /// <summary>
    /// <c>(T)x</c>, as in C#: any implicit conversion; between numeric types (and Char), truncating or wrapping as C#'s
    /// unchecked casts do, though a constant that doesn't fit is an error; and from a trait, a .NET base type or object
    /// to something more specific, which throws InvalidCastException if the value isn't one.
    /// </summary>
    private BoundExpression BindCast(CastExpressionSyntax syntax)
    {
        var type = BindValueType(syntax.Type, "cast");
        var operand = RequireValue(BindExpression(syntax.Operand, type), syntax.Operand.Span);
        if (type == TypeSymbol.Error || operand.Type == TypeSymbol.Error)
            return new BoundErrorExpression();
        if (operand.Type == type)
            return operand;

        if (Operators.IsArithmetic(operand.Type) && Operators.IsArithmetic(type))
        {
            if (ConstantFolding.Value(operand) is { } constant && ConstantFolding.Cast(constant, type, out _) == ConstantFolding.Failure.Overflow)
                _diagnostics.ReportConstantOverflow(syntax.Span);
            return new BoundCastExpression(type, operand);
        }

        // Implicit conversions are allowed too; an implicit Some needs no cast in C#.
        if (IsConvertible(operand.Type, type))
            return type.IsOption ? Widen(operand, type) : new BoundCastExpression(type, operand);

        if (IsDowncast(operand.Type, type))
            return new BoundCastExpression(type, operand);

        // A .NET enum to or from a number, or to another enum, as in C#: `(int)response.StatusCode`, `(DayOfWeek)3`.
        static bool IsClrEnum(TypeSymbol t) => ClrTypes.ToClr(t) is { IsEnum: true };
        if ((IsClrEnum(operand.Type) && (Operators.IsArithmetic(type) || IsClrEnum(type))) || (Operators.IsArithmetic(operand.Type) && IsClrEnum(type)))
            return new BoundCastExpression(type, operand);

        _diagnostics.ReportCannotCast(syntax.Span, operand.Type, type);
        return new BoundErrorExpression();
    }

    /// <summary>A cast C# allows that may fail at run time: from a trait, object or .NET base type to a more specific type.</summary>
    private bool IsDowncast(TypeSymbol from, TypeSymbol to)
    {
        // From a set of several types to one of its members, or to what some of them are or convert to.
        if (from is ErrorUnionSymbol union)
            return union.Members.Any(m => m == to || IsConvertible(m, to) || IsConvertible(to, m) || IsDowncast(m, to));
        if (from is InferredErrorSymbol { Resolved: ErrorUnionSymbol resolved })
            return IsDowncast(resolved, to);
        // To a Piper class from one of its bases (Piper or .NET), or from a .NET interface it implements.
        if (to.OriginalDefinition is ClassSymbol &&
            (SelfAndBaseTypes(to).Contains(from) || (from is ClrTypeSymbol { Type.IsInterface: true } && Implements(to, from))))
        {
            return true;
        }
        if (from.IsTrait && Implements(to, from))
            return true;
        if (ClrTypes.ToClr(from) is not { } source)
            return false;
        if (source == typeof(object))
            return to.IsValueType;
        return ClrTypes.ToClr(to) is { } target && (source.IsAssignableFrom(target) || (source.IsInterface && !target.IsSealed));
    }

    /// <summary>Converts to <paramref name="type"/> implicitly, or reports an error.</summary>
    private BoundExpression Convert(BoundExpression expression, TypeSymbol type, TextSpan span)
    {
        if (expression.Type == type || expression.Type == TypeSymbol.Error || type == TypeSymbol.Error ||
            expression.Type == TypeSymbol.Never)
            return expression;

        if (IsConvertible(expression.Type, type))
            return Widen(expression, type);

        // `let b: Byte = 7;`: a constant that fits converts implicitly, as in C#.
        if (ConstantFolding.FitsImplicitly(expression, type))
            return new BoundConversionExpression(type, expression);

        _diagnostics.ReportCannotConvert(span, expression.Type, type);
        return new BoundErrorExpression();
    }

    /// <summary>Unit and Never have no value, so they can't be stored, passed or operated on.</summary>
    /// <summary>
    /// An argument must have a value, or never complete: <c>Respond({ throw E() })</c> or <c>f(x ?? throw E())</c>
    /// is fine, as in C#, since the call is never reached without a value.
    /// </summary>
    private BoundExpression RequireArgument(BoundExpression expression, TextSpan span) =>
        expression.Type == TypeSymbol.Never ? expression : RequireValue(expression, span);

    private BoundExpression RequireValue(BoundExpression expression, TextSpan span)
    {
        if (expression.Type.IsValueType)
            return expression;
        _diagnostics.ReportExpressionHasNoValue(span);
        return new BoundErrorExpression();
    }

    private static BoundExpression Widen(BoundExpression expression, TypeSymbol type)
    {
        if (expression.Type == type || expression.Type == TypeSymbol.Never || expression.Type == TypeSymbol.Error)
            return expression;

        // Implicit Some: wrap (after converting to the optional's value type, e.g. Int → Some(Long)).
        if (type.IsOption)
        {
            var some = ((EnumSymbol)type.OriginalDefinition).FindVariant("Some")!;
            return new BoundVariantCreationExpression(some, [Widen(expression, type.TypeArguments[0])], type);
        }

        // A tuple literal converts element by element, so `(1, 2)` can become `(Long, Int?)`.
        if (type is TupleTypeSymbol tuple && expression is BoundTupleExpression literal)
            return new BoundTupleExpression([.. literal.Elements.Select((e, i) => Widen(e, tuple.ElementTypes[i]))], tuple);

        return new BoundConversionExpression(type, expression);
    }

    /// <summary>Pushes a conversion into a block's trailing value so the branches of an if or match agree.</summary>
    private static BoundBlockExpression ConvertBlock(BoundBlockExpression block, TypeSymbol type) =>
        block.Type == type || block.Trailing is null
            ? block
            : new BoundBlockExpression(block.Statements, Widen(block.Trailing, type), type);

    private static BoundExpression ConvertBranch(BoundExpression branch, TypeSymbol type) => branch switch
    {
        BoundBlockExpression block => ConvertBlock(block, type),
        BoundIfExpression { Else: not null } nested when nested.Type != type =>
            new BoundIfExpression(nested.Condition, ConvertBlock(nested.Then, type), ConvertBranch(nested.Else, type), type),
        _ => Widen(branch, type),
    };
}
