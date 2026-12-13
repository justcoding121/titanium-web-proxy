using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Titanium.Web.Proxy.Pac.Scripting;

/// <summary>The value kinds the proxy auto-configuration interpreter supports.</summary>
internal enum JsKind
{
    Undefined,
    Null,
    Boolean,
    Number,
    String,
    Array,
    Object,
    Date,
    Function,
}

/// <summary>UTC calendar fields a PAC script sees through <c>new Date()</c>.</summary>
internal sealed class JsDate
{
    public JsDate(DateTimeOffset instant)
    {
        Instant = instant;
    }

    public DateTimeOffset Instant { get; }

    public int FullYear => Instant.Year;

    public int Month => Instant.Month - 1;

    public int Day => Instant.Day;

    public int Weekday => (int)Instant.DayOfWeek;
}

/// <summary>A script-visible function: either a native helper or a script-declared closure.</summary>
internal abstract class JsFunction
{
    public abstract int ParameterCount { get; }

    public abstract string Name { get; }
}

/// <summary>A native (host-implemented) function such as <c>shExpMatch</c>.</summary>
internal sealed class JsNativeFunction : JsFunction
{
    private readonly Func<JsValue[], JsValue> body;

    public JsNativeFunction(string name, int parameterCount, Func<JsValue[], JsValue> body)
    {
        Name = name;
        ParameterCount = parameterCount;
        this.body = body;
    }

    public override int ParameterCount { get; }

    public override string Name { get; }

    public JsValue Invoke(JsValue[] arguments) => body(arguments);
}

/// <summary>
///     A value in the interpreted language. Instances are immutable; arrays and objects carry a
///     mutable payload so property assignment behaves like the language a PAC script is written in.
/// </summary>
internal sealed class JsValue
{
    private JsValue(JsKind kind)
    {
        Kind = kind;
    }

    public JsKind Kind { get; }

    public double Number { get; private init; }

    public string Text { get; private init; } = string.Empty;

    public bool Boolean { get; private init; }

    public List<JsValue>? Items { get; private init; }

    public Dictionary<string, JsValue>? Properties { get; private init; }

    public JsDate? Date { get; private init; }

    public JsFunction? Callable { get; private init; }

    public static JsValue Undefined { get; } = new(JsKind.Undefined);

    public static JsValue Null { get; } = new(JsKind.Null);

    public static JsValue True { get; } = new(JsKind.Boolean) { Boolean = true };

    public static JsValue False { get; } = new(JsKind.Boolean);

    public static JsValue FromNumber(double value) => new(JsKind.Number) { Number = value };

    public static JsValue FromString(string value) => new(JsKind.String) { Text = value };

    public static JsValue FromBoolean(bool value) => value ? True : False;

    public static JsValue NewArray() => new(JsKind.Array) { Items = [] };

    public static JsValue NewArray(List<JsValue> items) => new(JsKind.Array) { Items = items };

    public static JsValue NewObject() => new(JsKind.Object) { Properties = new Dictionary<string, JsValue>(StringComparer.Ordinal) };

    public static JsValue NewDate(JsDate date) => new(JsKind.Date) { Date = date };

    public static JsValue FromFunction(JsFunction function) => new(JsKind.Function) { Callable = function };

    public bool IsPrimitive => Kind is JsKind.Undefined or JsKind.Null or JsKind.Boolean or JsKind.Number
        or JsKind.String;

    /// <summary>Language truthiness: false for undefined, null, 0, NaN, and the empty string.</summary>
    public bool IsTruthy() => Kind switch
    {
        JsKind.Undefined or JsKind.Null => false,
        JsKind.Boolean => Boolean,
        JsKind.Number => Number != 0 && !double.IsNaN(Number),
        JsKind.String => Text.Length > 0,
        _ => true,
    };

    public double ToNumber() => Kind switch
    {
        JsKind.Number => Number,
        JsKind.Boolean => Boolean ? 1 : 0,
        JsKind.String => ParseNumber(Text),
        JsKind.Null => 0,
        JsKind.Date => Date?.Instant.ToUnixTimeMilliseconds() ?? double.NaN,
        _ => double.NaN,
    };

    public string ToText() => Kind switch
    {
        JsKind.Undefined => "undefined",
        JsKind.Null => "null",
        JsKind.Boolean => Boolean ? "true" : "false",
        JsKind.Number => FormatNumber(Number),
        JsKind.String => Text,
        JsKind.Array => JoinArray(Items!),
        JsKind.Date => Date?.Instant.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture) ?? string.Empty,
        JsKind.Function => "function",
        _ => "[object Object]",
    };

    /// <summary>Strict equality (<c>===</c>): kinds must match, and objects compare by identity.</summary>
    public bool StrictEquals(JsValue other)
    {
        if (Kind != other.Kind) return false;
        return Kind switch
        {
            JsKind.Undefined or JsKind.Null => true,
            JsKind.Boolean => Boolean == other.Boolean,
            JsKind.Number => NumbersEqual(Number, other.Number),
            JsKind.String => string.Equals(Text, other.Text, StringComparison.Ordinal),
            _ => ReferenceEquals(this, other),
        };
    }

    /// <summary>
    ///     Numeric equality for <c>===</c> and <c>==</c>: a number equals itself exactly, except that
    ///     <c>NaN</c> equals nothing at all - the one case a plain floating-point equality gets wrong, and
    ///     the reason this is not written as <c>left == right</c>. <see cref="double.CompareTo(double)" />
    ///     is the exact comparison and keeps <c>+0</c> equal to <c>-0</c>, as the language requires.
    /// </summary>
    internal static bool NumbersEqual(double left, double right)
    {
        return !double.IsNaN(left) && !double.IsNaN(right) && left.CompareTo(right) == 0;
    }

    public string TypeName() => Kind switch
    {
        JsKind.Undefined => "undefined",
        JsKind.Null => "object",
        JsKind.Boolean => "boolean",
        JsKind.Number => "number",
        JsKind.String => "string",
        JsKind.Function => "function",
        _ => "object",
    };

    private static double ParseNumber(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return 0;

        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(trimmed.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
        {
            return hex;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : double.NaN;
    }

    private static string FormatNumber(double value)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsInfinity(value)) return value > 0 ? "Infinity" : "-Infinity";

        // An integral value below the 1e21 exponent switches to exponential notation, so it prints
        // without a fractional part. The integrality test is exact on purpose - rounding a fractional
        // value onto an integer would print a different number than the script computed.
        if (value.CompareTo(Math.Floor(value)) == 0 && Math.Abs(value) < 1e21)
            return ((long)value).ToString(CultureInfo.InvariantCulture);

        return value.ToString("R", CultureInfo.InvariantCulture);
    }

    private static string JoinArray(List<JsValue> items)
    {
        if (items.Count == 0) return string.Empty;

        var builder = new StringBuilder();
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0) builder.Append(',');
            var item = items[i];
            if (item.Kind is JsKind.Undefined or JsKind.Null) continue;
            builder.Append(item.ToText());
        }

        return builder.ToString();
    }
}
