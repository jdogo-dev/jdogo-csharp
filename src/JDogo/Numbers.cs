using System.Globalization;

namespace JDogo;

internal static class Numbers
{
    // The shortest decimal digits that read back as |x|, and the exponent n with |x| = 0.d1d2... × 10^n.
    // x must be finite and not zero. .NET's "R" format gives the shortest round-trip digits.
    internal static (string Digits, int N) ShortestDigits(double x)
    {
        var s = Math.Abs(x).ToString("R", CultureInfo.InvariantCulture);
        var exp = 0;
        var e = s.IndexOf('E');
        if (e >= 0)
        {
            exp = int.Parse(s.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            s = s[..e];
        }
        var dot = s.IndexOf('.');
        var intLen = dot < 0 ? s.Length : dot;
        var digits = dot < 0 ? s : string.Concat(s.AsSpan(0, dot), s.AsSpan(dot + 1));
        var point = intLen + exp;
        var lead = 0;
        while (lead < digits.Length - 1 && digits[lead] == '0')
        {
            lead++;
        }
        digits = digits[lead..].TrimEnd('0');
        return (digits.Length == 0 ? "0" : digits, point - lead);
    }

    // A finite double as ECMAScript's Number.prototype.toString spells it: a plain decimal when
    // 1e-7 <= |x| < 1e21, otherwise d.ddde+N / d.ddde-N (spec 2.3 rule 1.3).
    internal static string EsNumber(double x)
    {
        if (x == 0)
        {
            return "0";
        }
        var (ds, n) = ShortestDigits(x);
        var k = ds.Length;
        var sign = x < 0 ? "-" : "";
        if (k <= n && n <= 21)
        {
            return sign + ds + new string('0', n - k);
        }
        if (0 < n && n <= 21)
        {
            return sign + ds[..n] + "." + ds[n..];
        }
        if (-6 < n && n <= 0)
        {
            return sign + "0." + new string('0', -n) + ds;
        }
        var exp = n - 1;
        var output = sign + ds[..1];
        if (k > 1)
        {
            output += "." + ds[1..];
        }
        return output + (exp >= 0 ? "e+" : "e-") + Math.Abs(exp).ToString(CultureInfo.InvariantCulture);
    }

    // A double as Java's Double.toString spells it: a plain decimal with at least one fraction digit when
    // 1e-3 <= |x| < 1e7, otherwise d.dddE<exp>. The readable encoder writes floats this way.
    internal static string JavaDouble(double x)
    {
        if (!double.IsFinite(x))
        {
            return "null";
        }
        if (x == 0)
        {
            return double.IsNegative(x) ? "-0.0" : "0.0";
        }
        var (ds, n) = ShortestDigits(x);
        var sign = x < 0 ? "-" : "";
        var a = Math.Abs(x);
        if (a >= 1e-3 && a < 1e7)
        {
            if (n <= 0)
            {
                return sign + "0." + new string('0', -n) + ds;
            }
            if (n >= ds.Length)
            {
                return sign + ds + new string('0', n - ds.Length) + ".0";
            }
            return sign + ds[..n] + "." + ds[n..];
        }
        var frac = ds.Length > 1 ? ds[1..] : "0";
        return sign + ds[..1] + "." + frac + "E" + (n - 1).ToString(CultureInfo.InvariantCulture);
    }

    // A float with no fraction and magnitude below 10^15, which writers spell as an integer (spec 2.3 rule 1.1).
    internal static bool WholeUnder1e15(double x) => x == Math.Truncate(x) && Math.Abs(x) < 1e15;

    // '0.5' as '.5' and '-0.5' as '-.5' (spec 2.1 rule 5.6).
    internal static string DropLeadingZero(string s)
    {
        if (s.StartsWith("0.", StringComparison.Ordinal))
        {
            return s[1..];
        }
        if (s.StartsWith("-0.", StringComparison.Ordinal))
        {
            return "-" + s[2..];
        }
        return s;
    }

    // A float in a compact document: NaN and infinities as null (spec 2.1 rule 5.4), whole numbers below
    // 10^15 as integers with -0 as 0, anything else in ECMAScript spelling without the leading zero.
    internal static string CompactFloat(double x)
    {
        if (!double.IsFinite(x))
        {
            return "null";
        }
        if (WholeUnder1e15(x))
        {
            return ((long)x).ToString(CultureInfo.InvariantCulture);
        }
        return DropLeadingZero(EsNumber(x));
    }

    internal static string Int(long x) => x.ToString(CultureInfo.InvariantCulture);
}
