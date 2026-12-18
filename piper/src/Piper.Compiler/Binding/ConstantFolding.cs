using System.Globalization;
using System.Reflection;

namespace Piper.Binding;

/// <summary>
/// C# evaluates constant expressions (literals, <c>const</c> fields such as <c>Int.MaxValue</c>, and arithmetic, casts and
/// conversions on them) when it compiles, in a checked context: <c>Int.MaxValue + 1</c>, <c>1 / 0</c> and
/// <c>(Byte)300</c> are compile errors there. The binder uses this to report those itself, rather than emit C# that
/// wouldn't compile, and to allow C#'s constant conversions such as <c>7</c> to a Byte.
/// </summary>
public static class ConstantFolding
{
    public enum Failure
    {
        None,
        Overflow,
        DivideByZero,
    }

    /// <summary>The numeric value of a constant expression, or null if it isn't one (or its own evaluation fails).</summary>
    public static object? Value(BoundExpression expression) => expression switch
    {
        BoundLiteralExpression literal when IsNumber(literal.Value) => literal.Value,
        BoundClrMemberExpression { Receiver: null, Member: FieldInfo { IsLiteral: true } field } =>
            field.GetRawConstantValue() is var value && IsNumber(value) ? value : null,
        BoundConversionExpression conversion when Value(conversion.Expression) is { } value => Cast(value, conversion.Type, out var result) == Failure.None ? result : null,
        BoundCastExpression cast when Value(cast.Operand) is { } value => Cast(value, cast.Type, out var result) == Failure.None ? result : null,
        BoundUnaryExpression { Operator: BoundUnaryOperatorKind.Negate } unary when Value(unary.Operand) is { } operand =>
            Negate(operand, out var result) == Failure.None ? result : null,
        BoundUnaryExpression { Operator: BoundUnaryOperatorKind.BitwiseComplement } unary => Value(unary.Operand) switch
        {
            int i => ~i,
            long l => ~l,
            uint u => ~u,
            ulong u => ~u,
            _ => null,
        },
        BoundBinaryExpression binary when Value(binary.Left) is { } left && Value(binary.Right) is { } right =>
            Binary(binary.Operator, left, right, out var result) == Failure.None ? result : null,
        _ => null,
    };

    /// <summary>
    /// The value of a constant expression of any type: numbers, as <see cref="Value"/>; chars, bools, strings (joined
    /// with `+` or interpolated) and durations; comparisons and logic on them. Null if it isn't constant.
    /// </summary>
    public static object? Constant(BoundExpression expression)
    {
        switch (expression)
        {
            case BoundLiteralExpression literal:
                return literal.Value;
            case BoundClrMemberExpression { Receiver: null, Member: FieldInfo { IsLiteral: true } field }:
                return field.GetRawConstantValue();
            case BoundConversionExpression conversion:
                return Constant(conversion.Expression) is { } converted ? ConvertTo(converted, conversion.Type) : null;
            case BoundCastExpression cast:
                return Constant(cast.Operand) is { } operand ? ConvertTo(operand, cast.Type) : null;
            case BoundUnaryExpression { Operator: BoundUnaryOperatorKind.LogicalNot } not:
                return Constant(not.Operand) is bool b ? !b : null;
            case BoundUnaryExpression { Operator: BoundUnaryOperatorKind.Negate } negate when Constant(negate.Operand) is { } negated:
                if (negated is TimeSpan duration)
                    return duration == TimeSpan.MinValue ? null : -duration;
                return IsNumber(negated) && Negate(negated, out var negative) == Failure.None ? negative : null;
            case BoundInterpolatedStringExpression interpolated:
                return interpolated.Parts.All(p => Constant(p) is string) ? string.Concat(interpolated.Parts.Select(p => (string)Constant(p)!)) : null;
            case BoundBinaryExpression binary:
            {
                if (Constant(binary.Left) is not { } left || Constant(binary.Right) is not { } right)
                    return null;
                switch (left, right)
                {
                    case (string a, string c) when binary.Operator == BoundBinaryOperatorKind.Add:
                        return a + c;
                    case (bool a, bool c):
                        return binary.Operator switch
                        {
                            BoundBinaryOperatorKind.LogicalAnd or BoundBinaryOperatorKind.BitwiseAnd => a && c,
                            BoundBinaryOperatorKind.LogicalOr or BoundBinaryOperatorKind.BitwiseOr => a || c,
                            BoundBinaryOperatorKind.ExclusiveOr or BoundBinaryOperatorKind.NotEquals => a != c,
                            BoundBinaryOperatorKind.Equals => a == c,
                            _ => null,
                        };
                    case (TimeSpan, _) or (_, TimeSpan) when binary.Operator is BoundBinaryOperatorKind.Add or BoundBinaryOperatorKind.Subtract
                        or BoundBinaryOperatorKind.Multiply or BoundBinaryOperatorKind.Divide:
                        return Duration(binary.Operator, left, right);
                }
                return binary.Operator switch
                {
                    BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals or BoundBinaryOperatorKind.Less or BoundBinaryOperatorKind.LessOrEqual
                        or BoundBinaryOperatorKind.Greater or BoundBinaryOperatorKind.GreaterOrEqual => Compare(binary.Operator, left, right),
                    _ when IsNumber(left) && IsNumber(right) => Binary(binary.Operator, left, right, out var result) == Failure.None ? result : null,
                    _ => null,
                };
            }
            default:
                return Value(expression);
        }

        static object? ConvertTo(object value, TypeSymbol type)
        {
            if (ClrTypes.ToClr(type) == value.GetType())
                return value;
            return Cast(value, type, out var result) == Failure.None ? result : null;
        }
    }

    /// <summary>
    /// TimeSpan's operators on constants: <c>Timeout + 500ms</c>, <c>2 * Timeout</c>, <c>Timeout / 2</c> (a duration), and
    /// <c>Timeout / 1s</c> (a double). Null where .NET would throw (overflow, dividing by zero).
    /// </summary>
    private static object? Duration(BoundBinaryOperatorKind kind, object left, object right)
    {
        try
        {
            return (kind, left, right) switch
            {
                (BoundBinaryOperatorKind.Add, TimeSpan a, TimeSpan b) => a + b,
                (BoundBinaryOperatorKind.Subtract, TimeSpan a, TimeSpan b) => a - b,
                (BoundBinaryOperatorKind.Divide, TimeSpan a, TimeSpan b) => b == TimeSpan.Zero ? null : a / b,
                (BoundBinaryOperatorKind.Multiply, TimeSpan a, _) when IsNumber(right) => a * System.Convert.ToDouble(right, CultureInfo.InvariantCulture),
                (BoundBinaryOperatorKind.Multiply, _, TimeSpan b) when IsNumber(left) => System.Convert.ToDouble(left, CultureInfo.InvariantCulture) * b,
                (BoundBinaryOperatorKind.Divide, TimeSpan a, _) when IsNumber(right) => a / System.Convert.ToDouble(right, CultureInfo.InvariantCulture),
                _ => null,
            };
        }
        catch (Exception e) when (e is OverflowException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>C#'s comparison operators on two constants of one type (so NaN equals nothing, itself included).</summary>
    private static object? Compare(BoundBinaryOperatorKind kind, object left, object right)
    {
        if (left.GetType() != right.GetType())
            return null;
        if (left is double.NaN or float.NaN || right is double.NaN or float.NaN)
            return kind == BoundBinaryOperatorKind.NotEquals;
        if (kind is BoundBinaryOperatorKind.Equals or BoundBinaryOperatorKind.NotEquals)
            return Equals(left, right) == (kind == BoundBinaryOperatorKind.Equals);
        // C# has no `<` on strings, so the binder has reported one.
        if (left is string || left is not IComparable comparable)
            return null;
        int order = comparable.CompareTo(right);
        return kind switch
        {
            BoundBinaryOperatorKind.Less => order < 0,
            BoundBinaryOperatorKind.LessOrEqual => order <= 0,
            BoundBinaryOperatorKind.Greater => order > 0,
            _ => order >= 0,
        };
    }

    /// <summary>
    /// The value of a condition built from constants and variables of known value (<paramref name="values"/>): literals,
    /// conversions, arithmetic, comparisons, equality, `!`, `&&` and `||`. Null if any part isn't known.
    /// </summary>
    public static object? Evaluate(BoundExpression expression, IReadOnlyDictionary<VariableSymbol, object> values)
    {
        switch (expression)
        {
            case BoundLiteralExpression literal:
                return literal.Value;
            case BoundVariableExpression variable:
                return values.TryGetValue(variable.Variable, out var value) ? value : null;
            case BoundConversionExpression conversion:
                return Evaluate(conversion.Expression, values) is { } converted && IsNumber(converted) &&
                       Cast(converted, conversion.Type, out var result) == Failure.None ? result : null;
            case BoundUnaryExpression { Operator: BoundUnaryOperatorKind.LogicalNot } not:
                return Evaluate(not.Operand, values) is bool b ? !b : null;
            case BoundUnaryExpression { Operator: BoundUnaryOperatorKind.Negate } negate:
                return Evaluate(negate.Operand, values) is { } operand && Negate(operand, out var negated) == Failure.None ? negated : null;
            case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalAnd } and:
                return Evaluate(and.Left, values) switch
                {
                    false => false,
                    true => Evaluate(and.Right, values) is bool right ? right : null,
                    _ => Evaluate(and.Right, values) is false ? false : null,
                };
            case BoundBinaryExpression { Operator: BoundBinaryOperatorKind.LogicalOr } or:
                return Evaluate(or.Left, values) switch
                {
                    true => true,
                    false => Evaluate(or.Right, values) is bool right ? right : null,
                    _ => Evaluate(or.Right, values) is true ? true : null,
                };
            case BoundBinaryExpression binary:
            {
                if (Evaluate(binary.Left, values) is not { } left || Evaluate(binary.Right, values) is not { } right)
                    return null;
                switch (binary.Operator)
                {
                    case BoundBinaryOperatorKind.Equals:
                        return Equals(left, right);
                    case BoundBinaryOperatorKind.NotEquals:
                        return !Equals(left, right);
                    case BoundBinaryOperatorKind.Less or BoundBinaryOperatorKind.LessOrEqual or BoundBinaryOperatorKind.Greater
                        or BoundBinaryOperatorKind.GreaterOrEqual when left.GetType() == right.GetType() && left is IComparable comparable:
                        int order = comparable.CompareTo(right);
                        return binary.Operator switch
                        {
                            BoundBinaryOperatorKind.Less => order < 0,
                            BoundBinaryOperatorKind.LessOrEqual => order <= 0,
                            BoundBinaryOperatorKind.Greater => order > 0,
                            _ => order >= 0,
                        };
                    default:
                        return IsNumber(left) && IsNumber(right) && Binary(binary.Operator, left, right, out var folded) == Failure.None ? folded : null;
                }
            }
            default:
                return null;
        }
    }

    private static bool IsNumber(object? value) =>
        value is int or long or uint or ulong or double or float or decimal or byte or sbyte or short or ushort;

    /// <summary>
    /// C#'s implicit constant conversion: an Int constant to a smaller or unsigned integer type when its value fits
    /// (<c>let b: Byte = 7;</c>), and a Long constant to ULong when it isn't negative.
    /// </summary>
    public static bool FitsImplicitly(BoundExpression expression, TypeSymbol target)
    {
        if (Value(expression) is not { } value)
            return false;
        bool integralTarget = target == TypeSymbol.SByte || target == TypeSymbol.Byte || target == TypeSymbol.Short ||
                              target == TypeSymbol.UShort || target == TypeSymbol.UInt || target == TypeSymbol.ULong;
        return value switch
        {
            int when integralTarget => Cast(value, target, out _) == Failure.None,
            long l when target == TypeSymbol.ULong => l >= 0,
            _ => false,
        };
    }

    public static Failure Negate(object operand, out object? result)
    {
        try
        {
            result = operand switch
            {
                int i => checked(-i),
                long l => checked(-l),
                double d => -d,
                float f => -f,
                decimal m => -m,
                _ => null,
            };
            return result is null ? Failure.Overflow : Failure.None;
        }
        catch (OverflowException)
        {
            result = null;
            return Failure.Overflow;
        }
    }

    /// <summary>Arithmetic on two constants of the same (promoted) type; comparisons aren't folded.</summary>
    public static Failure Binary(BoundBinaryOperatorKind kind, object left, object right, out object? result)
    {
        result = null;
        if (kind is BoundBinaryOperatorKind.BitwiseAnd or BoundBinaryOperatorKind.BitwiseOr or BoundBinaryOperatorKind.ExclusiveOr
            or BoundBinaryOperatorKind.LeftShift or BoundBinaryOperatorKind.RightShift)
        {
            result = left switch
            {
                int a => Bitwise(kind, a, right),
                long a => Bitwise(kind, a, right),
                uint a => Bitwise(kind, a, right),
                ulong a => Bitwise(kind, a, right),
                _ => null,
            };
            return Failure.None;
        }
        if (kind is not (BoundBinaryOperatorKind.Add or BoundBinaryOperatorKind.Subtract or BoundBinaryOperatorKind.Multiply
            or BoundBinaryOperatorKind.Divide or BoundBinaryOperatorKind.Remainder))
        {
            return Failure.None;
        }

        try
        {
            result = (left, right) switch
            {
                (int a, int b) => Arithmetic(kind, a, b, (x, y) => checked(x + y), (x, y) => checked(x - y), (x, y) => checked(x * y), (x, y) => checked(x / y), (x, y) => checked(x % y)),
                (long a, long b) => Arithmetic(kind, a, b, (x, y) => checked(x + y), (x, y) => checked(x - y), (x, y) => checked(x * y), (x, y) => checked(x / y), (x, y) => checked(x % y)),
                (uint a, uint b) => Arithmetic(kind, a, b, (x, y) => checked(x + y), (x, y) => checked(x - y), (x, y) => checked(x * y), (x, y) => x / y, (x, y) => x % y),
                (ulong a, ulong b) => Arithmetic(kind, a, b, (x, y) => checked(x + y), (x, y) => checked(x - y), (x, y) => checked(x * y), (x, y) => x / y, (x, y) => x % y),
                (double a, double b) => Arithmetic(kind, a, b, (x, y) => x + y, (x, y) => x - y, (x, y) => x * y, (x, y) => x / y, (x, y) => x % y),
                (float a, float b) => Arithmetic(kind, a, b, (x, y) => x + y, (x, y) => x - y, (x, y) => x * y, (x, y) => x / y, (x, y) => x % y),
                (decimal a, decimal b) => Arithmetic(kind, a, b, (x, y) => x + y, (x, y) => x - y, (x, y) => x * y, (x, y) => x / y, (x, y) => x % y),
                _ => null,
            };
            return Failure.None;
        }
        catch (OverflowException)
        {
            return Failure.Overflow;
        }
        catch (DivideByZeroException)
        {
            return Failure.DivideByZero;
        }
    }

    /// <summary><c>&amp;</c>, <c>|</c>, <c>^</c> and the shifts, which never overflow: as in C#, a shift's Int count is masked to the value's size.</summary>
    private static object? Bitwise<T>(BoundBinaryOperatorKind kind, T a, object right) where T : System.Numerics.IBinaryInteger<T> =>
        (kind, right) switch
        {
            (BoundBinaryOperatorKind.LeftShift, int count) => a << count,
            (BoundBinaryOperatorKind.RightShift, int count) => a >> count,
            (BoundBinaryOperatorKind.BitwiseAnd, T b) => a & b,
            (BoundBinaryOperatorKind.BitwiseOr, T b) => a | b,
            (BoundBinaryOperatorKind.ExclusiveOr, T b) => a ^ b,
            _ => null,
        };

    private static object Arithmetic<T>(
        BoundBinaryOperatorKind kind,
        T a,
        T b,
        Func<T, T, T> add,
        Func<T, T, T> subtract,
        Func<T, T, T> multiply,
        Func<T, T, T> divide,
        Func<T, T, T> remainder) where T : notnull =>
        kind switch
        {
            BoundBinaryOperatorKind.Add => add(a, b),
            BoundBinaryOperatorKind.Subtract => subtract(a, b),
            BoundBinaryOperatorKind.Multiply => multiply(a, b),
            BoundBinaryOperatorKind.Divide => divide(a, b),
            _ => remainder(a, b),
        };

    /// <summary>
    /// Converts a constant to a numeric type as a checked C# cast would: integers must fit, and a Float, Double or
    /// Decimal is truncated towards zero first (<c>(Int)2.7</c> is 2, <c>(Byte)300</c> overflows).
    /// </summary>
    public static Failure Cast(object value, TypeSymbol type, out object? result)
    {
        result = null;
        if (ClrTypes.ToClr(type) is not { } target || !IsNumber(value) && value is not char)
            return Failure.None;
        try
        {
            if (target == typeof(double) || target == typeof(float) || target == typeof(decimal))
            {
                result = System.Convert.ChangeType(value, target, CultureInfo.InvariantCulture);
            }
            else
            {
                // To an integer: truncate a fraction first (ChangeType would round), then require the value to fit.
                var whole = value is double or float or decimal ? Math.Truncate(System.Convert.ToDecimal(value, CultureInfo.InvariantCulture)) : value;
                result = System.Convert.ChangeType(whole, target, CultureInfo.InvariantCulture);
            }
            return Failure.None;
        }
        catch (OverflowException)
        {
            return Failure.Overflow;
        }
        catch (InvalidCastException)
        {
            return Failure.None;
        }
    }
}
