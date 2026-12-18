using System.Globalization;

using Poly.DomainModeling.Analysis;

namespace Poly.DomainModeling.Ontology;

/// <summary>
/// The neutral numeric spelling analysis, lowering and export share: plain digits, invariant culture,
/// never an exponent. The DSL front end's <c>DslNumberText</c> delegates its format and predicate here.
/// </summary>
public static class NumberText {
    private static readonly string DecimalMaxDigits = ExactNumber.MaxMantissa.ToString(CultureInfo.InvariantCulture);

    /// <summary>True when <see cref="Format"/> accepts the value's type.</summary>
    public static bool IsNumber(object? value) => value is
        sbyte or byte or short or ushort or int or uint or long or ulong or decimal or double or float;

    /// <summary>
    /// Plain-digit text for a numeric value: never an exponent. Fails closed on NaN, the infinities
    /// and a magnitude beyond <see cref="decimal.MaxValue"/>.
    /// </summary>
    public static string Format(object? value) => value switch {
        null => throw new ArgumentNullException(nameof(value)),
        sbyte or byte or short or ushort or int or uint or long or ulong or decimal =>
            ((IFormattable)value).ToString(null, CultureInfo.InvariantCulture),
        double d => ExpandExponent(d.ToString("R", CultureInfo.InvariantCulture)),
        float f => ExpandExponent(f.ToString("R", CultureInfo.InvariantCulture)),
        _ => throw new ArgumentException(
            $"Cannot print a value of type '{value.GetType().Name}' as a DSL number.", nameof(value)),
    };

    private static string ExpandExponent(string shortest) {
        if (shortest is "NaN" or "Infinity" or "-Infinity")
            throw new InvalidOperationException($"Cannot print '{shortest}' as a DSL number: the DSL has no NaN or infinity.");

        var negative = shortest[0] == '-';
        var body = negative ? shortest[1..] : shortest;
        var e = body.IndexOfAny(['E', 'e']);
        var exponent = e < 0 ? 0 : int.Parse(body[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? body : body[..e];
        var dot = mantissa.IndexOf('.');
        var integral = dot < 0 ? mantissa : mantissa[..dot];
        var digits = dot < 0 ? mantissa : integral + mantissa[(dot + 1)..];
        var pointAt = integral.Length + exponent;

        var leading = digits.Length - digits.TrimStart('0').Length;
        digits = digits[leading..];
        pointAt -= leading;
        digits = digits.TrimEnd('0');
        if (digits.Length == 0)
            return "0";

        string plain;
        if (pointAt <= 0) {
            plain = "0." + new string('0', -pointAt) + digits;
        }
        else if (pointAt >= digits.Length) {
            var whole = digits + new string('0', pointAt - digits.Length);
            if (whole.Length > DecimalMaxDigits.Length
                || (whole.Length == DecimalMaxDigits.Length && string.CompareOrdinal(whole, DecimalMaxDigits) > 0))
                throw new InvalidOperationException($"Cannot print '{shortest}' as a DSL number: it is beyond the largest number the DSL reader holds ({DecimalMaxDigits}).");
            plain = whole;
        }
        else {
            plain = digits[..pointAt] + "." + digits[pointAt..];
        }

        return negative ? "-" + plain : plain;
    }
}
