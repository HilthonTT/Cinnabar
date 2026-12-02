using System.Globalization;

namespace Cinnabar.Storage;

/// <summary>Parses and formats floating-point numbers the way Redis does for scores and floats.</summary>
public static class DoubleText
{
    private const NumberStyles Styles =
        NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent;

    /// <summary>
    /// Parses a finite or infinite number. <c>inf</c>, <c>+inf</c> and <c>-inf</c> are accepted
    /// in any case; NaN and surrounding whitespace are rejected.
    /// </summary>
    public static bool TryParse(string text, out double value)
    {
        string trimmed = text.StartsWith('+') ? text[1..] : text;
        if (trimmed.Equals("inf", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("infinity", StringComparison.OrdinalIgnoreCase))
        {
            value = text.StartsWith('-') ? double.NegativeInfinity : double.PositiveInfinity;
            return true;
        }

        if (text.Equals("-inf", StringComparison.OrdinalIgnoreCase) ||
            text.Equals("-infinity", StringComparison.OrdinalIgnoreCase))
        {
            value = double.NegativeInfinity;
            return true;
        }

        if (!double.TryParse(text, Styles, CultureInfo.InvariantCulture, out value) || double.IsNaN(value))
        {
            return false;
        }

        // .NET turns overflow into infinity and underflow into zero; Redis treats both as
        // out of range (inf is only accepted when spelled out, handled above).
        return !double.IsInfinity(value) && (value != 0 || !HasNonZeroMantissa(text));
    }

    private static bool HasNonZeroMantissa(string text)
    {
        foreach (char c in text)
        {
            if (c is 'e' or 'E')
            {
                break;
            }

            if (c is >= '1' and <= '9')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Adds <paramref name="delta"/> to <paramref name="current"/> and formats the sum the way
    /// Redis's <c>INCRBYFLOAT</c> and <c>HINCRBYFLOAT</c> do: in fixed notation (never with an
    /// exponent), with at most 17 decimals and no trailing zeros. Redis adds in
    /// <c>long double</c>, which hides binary rounding noise (<c>0.1 + 0.2</c> gives <c>0.3</c>);
    /// adding the operands' shortest decimal forms as <see cref="decimal"/> does the same.
    /// </summary>
    /// <param name="current">The stored value.</param>
    /// <param name="delta">The increment.</param>
    /// <param name="sum">The sum as a double, for range checks; the caller rejects a non-finite sum.</param>
    public static string FormatSum(double current, double delta, double sum)
    {
        if (TryToDecimal(current, out decimal a) && TryToDecimal(delta, out decimal b))
        {
            try
            {
                decimal exact = decimal.Round(a + b, 17, MidpointRounding.AwayFromZero);
                return TrimFraction(exact.ToString(CultureInfo.InvariantCulture));
            }
            catch (OverflowException)
            {
                // Fall through to the double sum.
            }
        }

        return TrimFraction(sum.ToString("F17", CultureInfo.InvariantCulture));
    }

    private static bool TryToDecimal(double value, out decimal result) =>
        decimal.TryParse(
            value.ToString("R", CultureInfo.InvariantCulture),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out result);

    private static string TrimFraction(string text)
    {
        if (text.Contains('.'))
        {
            text = text.TrimEnd('0').TrimEnd('.');
        }

        return text is "-0" ? "0" : text;
    }

    /// <summary>
    /// Formats with the shortest text that round-trips: <c>1</c>, <c>1.5</c>, <c>1e+20</c>,
    /// <c>inf</c>, <c>-inf</c>.
    /// </summary>
    public static string Format(double value) => value switch
    {
        double.PositiveInfinity => "inf",
        double.NegativeInfinity => "-inf",
        _ => value.ToString("R", CultureInfo.InvariantCulture).Replace('E', 'e'),
    };
}
