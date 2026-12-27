using System.Globalization;
using System.Reflection;

namespace Piper.Runtime;

/// <summary>
/// The default of a parameter that .NET can't keep one for, <c>retries: int? = 5</c>, or that comes before such a one (as C#
/// lets no parameter with a default come before one without). Piper gives it in each call; code that makes a value by
/// reflection finds it with <see cref="TryGet"/>.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public sealed class PiperDefaultAttribute(object? value) : Attribute
{
    /// <summary>The value, or an optional's own; null for None. A <c>decimal</c> is a <c>double</c>, as an attribute can't hold one.</summary>
    public object? Value { get; } = value;

    /// <summary>The value a parameter has when it's left out, as its own type: its .NET default, or the one this attribute says.</summary>
    public static bool TryGet(ParameterInfo parameter, out object? value)
    {
        var type = parameter.ParameterType;
        if (parameter.HasDefaultValue)
        {
            // Reflection gives null for `= default` of a struct.
            value = parameter.DefaultValue ?? (type.IsValueType ? Activator.CreateInstance(type) : null);
            return true;
        }
        if (parameter.GetCustomAttribute<PiperDefaultAttribute>() is not { } @default)
        {
            value = null;
            return false;
        }
        bool isOption = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Option<>);
        value = @default.Value;
        if (value is null)
            value = type.IsValueType ? Activator.CreateInstance(type) : null;
        else
        {
            if ((isOption ? type.GetGenericArguments()[0] : type) == typeof(decimal))
                value = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            if (isOption)
                value = type.GetMethod(nameof(Option<int>.Some))!.Invoke(null, [value]);
        }
        return true;
    }
}
