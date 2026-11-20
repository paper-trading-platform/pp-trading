namespace Ledger.Api.Domain.Money;

/// <summary>
/// Text form of a scaled integer: an optional minus sign, ASCII digits, and (for a scale above zero) exactly
/// `scale` fraction digits when written. Written and parsed by hand, with no floating-point or culture-dependent type.
/// </summary>
internal static class ScaledText
{
    public static string Format(long units, int scale)
    {
        var negative = units < 0;
        // Work on the magnitude as ulong so that long.MinValue does not overflow.
        var magnitude = negative ? (ulong)(-(units + 1)) + 1UL : (ulong)units;
        var digits = magnitude.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (digits.Length <= scale)
        {
            digits = new string('0', scale - digits.Length + 1) + digits;
        }
        var whole = digits[..^scale];
        var text = scale == 0 ? whole : whole + "." + digits[^scale..];
        return negative ? "-" + text : text;
    }

    /// <summary>
    /// Parses to units. Rejects extra decimals (never rounds), spaces, '+', exponents, separators and
    /// non-ASCII digits with <see cref="FormatException"/>; a value that does not fit a long gives
    /// <see cref="OverflowException"/>.
    /// </summary>
    public static long Parse(string text, int scale, bool allowNegative)
    {
        ArgumentNullException.ThrowIfNull(text);
        var i = 0;
        var negative = false;
        if (text.Length > 0 && text[0] == '-')
        {
            if (!allowNegative)
            {
                throw new FormatException("a negative value is not allowed here");
            }
            negative = true;
            i = 1;
        }
        var wholeStart = i;
        while (i < text.Length && IsDigit(text[i])) i++;
        var wholeDigits = i - wholeStart;
        if (wholeDigits == 0)
        {
            throw new FormatException("a number needs digits before the point");
        }
        var fraction = "";
        if (i < text.Length && text[i] == '.')
        {
            if (scale == 0)
            {
                throw new FormatException("no fraction digits are allowed here");
            }
            i++;
            var fracStart = i;
            while (i < text.Length && IsDigit(text[i])) i++;
            fraction = text[fracStart..i];
            if (fraction.Length == 0)
            {
                throw new FormatException("the point needs digits after it");
            }
            if (fraction.Length > scale)
            {
                throw new FormatException($"at most {scale} fraction digits are allowed");
            }
        }
        if (i != text.Length)
        {
            throw new FormatException("unexpected character in number");
        }

        // Accumulate as a negative number so that long.MinValue parses, and use checked arithmetic.
        long units = 0;
        checked
        {
            for (var k = wholeStart; k < wholeStart + wholeDigits; k++)
            {
                units = units * 10 - (text[k] - '0');
            }
            for (var k = 0; k < scale; k++)
            {
                units = units * 10 - (k < fraction.Length ? fraction[k] - '0' : 0);
            }
            return negative ? units : -units;
        }
    }

    private static bool IsDigit(char c) => c is >= '0' and <= '9';
}
