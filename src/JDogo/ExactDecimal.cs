using System.Globalization;
using System.Numerics;

namespace JDogo;

// A decimal of any size: Mantissa × 10^Exponent. Compute adds numbers as the decimals they are written as, so
// 0.1 + 0.2 is 0.3 and whole totals past 2^53 (or past the double range) stay exact. C# decimal holds only 28-29
// digits, too few for 1e308 + 1e308.
internal readonly struct ExactDecimal
{
    internal readonly BigInteger Mantissa;
    internal readonly int Exponent;

    internal ExactDecimal(BigInteger mantissa, int exponent)
    {
        // normalized: no trailing zeros in the mantissa, and zero is 0 × 10^0
        if (mantissa.IsZero)
        {
            Mantissa = BigInteger.Zero;
            Exponent = 0;
            return;
        }
        while (mantissa % 10 == 0)
        {
            mantissa /= 10;
            exponent++;
        }
        Mantissa = mantissa;
        Exponent = exponent;
    }

    internal static readonly ExactDecimal Zero = new(BigInteger.Zero, 0);

    internal bool IsWhole => Exponent >= 0;

    // A number as the decimal it prints as: the double 0.1 is 0.1, and 1e308 is 10^308 (not the binary value).
    // The number must be finite.
    internal static ExactDecimal Of(object n) => n switch
    {
        long l => new ExactDecimal(l, 0),
        int i => new ExactDecimal(i, 0),
        short s => new ExactDecimal(s, 0),
        sbyte s => new ExactDecimal(s, 0),
        byte b => new ExactDecimal(b, 0),
        ushort u => new ExactDecimal(u, 0),
        uint u => new ExactDecimal(u, 0),
        ulong u => new ExactDecimal(u, 0),
        BigInteger b => new ExactDecimal(b, 0),
        double d => Parse(d.ToString("R", CultureInfo.InvariantCulture)),
        float f => Parse(f.ToString("R", CultureInfo.InvariantCulture)),
        decimal m => Parse(m.ToString(CultureInfo.InvariantCulture)),
        _ => throw new ArgumentException("not a number", nameof(n)),
    };

    // Reads -?digits[.digits][E[+-]digits]; throws FormatException otherwise.
    internal static ExactDecimal Parse(string s)
    {
        var i = 0;
        var neg = false;
        if (i < s.Length && (s[i] == '-' || s[i] == '+'))
        {
            neg = s[i] == '-';
            i++;
        }
        var digits = new System.Text.StringBuilder();
        var exp = 0;
        var any = false;
        for (; i < s.Length && s[i] >= '0' && s[i] <= '9'; i++)
        {
            digits.Append(s[i]);
            any = true;
        }
        if (i < s.Length && s[i] == '.')
        {
            i++;
            for (; i < s.Length && s[i] >= '0' && s[i] <= '9'; i++)
            {
                digits.Append(s[i]);
                exp--;
                any = true;
            }
        }
        if (!any)
        {
            throw new FormatException($"not a decimal: {s}");
        }
        if (i < s.Length && (s[i] == 'E' || s[i] == 'e'))
        {
            exp += int.Parse(s.AsSpan(i + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            i = s.Length;
        }
        if (i != s.Length)
        {
            throw new FormatException($"not a decimal: {s}");
        }
        var m = BigInteger.Parse(digits.ToString(), NumberStyles.None, CultureInfo.InvariantCulture);
        return new ExactDecimal(neg ? -m : m, exp);
    }

    internal ExactDecimal Add(ExactDecimal o)
    {
        if (Exponent == o.Exponent)
        {
            return new ExactDecimal(Mantissa + o.Mantissa, Exponent);
        }
        if (Exponent < o.Exponent)
        {
            return new ExactDecimal(Mantissa + o.Mantissa * BigInteger.Pow(10, o.Exponent - Exponent), Exponent);
        }
        return new ExactDecimal(Mantissa * BigInteger.Pow(10, Exponent - o.Exponent) + o.Mantissa, o.Exponent);
    }

    internal bool Same(ExactDecimal o) => Mantissa == o.Mantissa && Exponent == o.Exponent;

    // The nearest double (correctly rounded); ±Infinity past the double range.
    internal double ToDouble() => double.Parse(
        Mantissa.ToString(CultureInfo.InvariantCulture) + "E" + Exponent.ToString(CultureInfo.InvariantCulture),
        NumberStyles.Float, CultureInfo.InvariantCulture);

    // Whether a double holds this value exactly.
    internal bool FitsDouble(out double d)
    {
        d = ToDouble();
        return double.IsFinite(d) && Of(d).Same(this);
    }

    internal BigInteger ToBigInteger() =>
        Exponent >= 0 ? Mantissa * BigInteger.Pow(10, Exponent) : BigInteger.Divide(Mantissa, BigInteger.Pow(10, -Exponent));

    // This value divided by n, rounded once to the nearest double (60 significant digits, then double rounding).
    internal double DivideToDouble(long n)
    {
        if (Mantissa.IsZero)
        {
            return 0.0;
        }
        var num = BigInteger.Abs(Mantissa);
        var den = new BigInteger(n);
        var scale = Exponent;
        // num / den × 10^scale: widen num until the quotient has at least 60 digits
        var extra = Math.Max(0, 60 - (int)Math.Floor(BigInteger.Log10(num) - BigInteger.Log10(den)));
        num *= BigInteger.Pow(10, extra);
        scale -= extra;
        var q = BigInteger.Divide(num, den);
        var text = (Mantissa.Sign < 0 ? "-" : "") + q.ToString(CultureInfo.InvariantCulture) + "E" + scale.ToString(CultureInfo.InvariantCulture);
        return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    // Plain digits without exponent or trailing zeros: 2E+2 is "200", 0.30 is "0.3".
    internal string ToPlain()
    {
        if (Mantissa.IsZero)
        {
            return "0";
        }
        var digits = BigInteger.Abs(Mantissa).ToString(CultureInfo.InvariantCulture);
        var sign = Mantissa.Sign < 0 ? "-" : "";
        if (Exponent >= 0)
        {
            return sign + digits + new string('0', Exponent);
        }
        var point = digits.Length + Exponent;
        return point > 0
            ? sign + digits[..point] + "." + digits[point..]
            : sign + "0." + new string('0', -point) + digits;
    }
}
