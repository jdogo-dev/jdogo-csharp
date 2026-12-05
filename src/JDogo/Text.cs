using System.Globalization;
using System.Text;

namespace JDogo;

// Text rules shared by the encoders. .NET strings are UTF-16, as Java and TypeScript strings are, so column
// choices count and classify UTF-16 units directly (spec 2.3 rule 2.5): a character outside the Basic
// Multilingual Plane is two units, neither of them a letter, digit or space.
internal static class Text
{
    // Java's Character.isLetter, isDigit and isWhitespace for one UTF-16 unit. A surrogate unit is none of them.
    internal static bool IsLetter16(char u) => !char.IsSurrogate(u) && char.IsLetter(u);

    internal static bool IsDigit16(char u) => !char.IsSurrogate(u) && CharUnicodeInfo.GetUnicodeCategory(u) == UnicodeCategory.DecimalDigitNumber;

    internal static bool IsWhitespace16(char u)
    {
        switch (u)
        {
            case '\t' or '\n' or '\v' or '\f' or '\r' or '\x1c' or '\x1d' or '\x1e' or '\x1f':
                return true;
            case ' ' or ' ' or ' ': // non-breaking spaces are not whitespace in Java
                return false;
        }
        var cat = CharUnicodeInfo.GetUnicodeCategory(u);
        return cat is UnicodeCategory.SpaceSeparator or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
    }

    internal static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';

    // ------------------------------------------------------------------ quoting

    // Characters that end a bare value (and '(' ')' inside a wrapped object).
    private static bool UnsafeChar(char c, bool inWrap) => c switch
    {
        ',' or '[' or ']' or '{' or '}' or '"' or '\\' or ';' => true,
        '(' or ')' => inWrap,
        _ => c < 0x20,
    };

    // Characters that force a key or header name to be quoted, since the header uses them as markers.
    private static bool UnsafeKeyChar(char c) => c < 0x20 || ",[]{}()\"\\;=:@?+^$".Contains(c);

    // A leading or trailing space or tab, which readers would drop around bare text.
    private static bool EdgeSpace(string s) => s[0] is ' ' or '\t' || s[^1] is ' ' or '\t';

    // Whether a dictionary entry, affix or row key must be quoted. An affix (prefix true) with '+', '$' or '^'
    // is quoted too, since the header reads a prefix up to '$' and a suffix up to '^'.
    internal static bool NeedsQuoteRaw(string s, bool inWrap, bool prefix)
    {
        if (s.Length == 0 || EdgeSpace(s))
        {
            return true;
        }
        foreach (var c in s)
        {
            if (UnsafeChar(c, inWrap) || (prefix && c is '+' or '$' or '^'))
            {
                return true;
            }
        }
        return false;
    }

    // Whether a string value must be quoted so it reads back as the same string.
    internal static bool NeedsQuoteValue(string s, bool inWrap, bool top)
    {
        if (s.Length == 0 || EdgeSpace(s))
        {
            return true;
        }
        // At the top level, text a reader would take for something else (spec 2.3 rule 7.3): a document header, a
        // byte-order mark (every reader drops it) or the typed marker.
        if (top && (s[0] is '@' or '\uFEFF' || s.StartsWith("!JDOGO/", StringComparison.Ordinal)))
        {
            return true;
        }
        foreach (var c in s)
        {
            if (UnsafeChar(c, inWrap))
            {
                return true;
            }
        }
        if (s is "~" or "^" or "true" or "false" or "null")
        {
            return true;
        }
        return LooksNumeric(s);
    }

    // '-'?, ASCII digits, optional '.digits', at least one digit, optional exponent (Java DocEscaper.looksNumeric).
    // '.5' and '007' are numbers.
    internal static bool LooksNumeric(string s)
    {
        int i = 0, n = s.Length;
        if (i < n && s[i] == '-')
        {
            i++;
        }
        var ds = i;
        while (i < n && IsAsciiDigit(s[i]))
        {
            i++;
        }
        int intDigits = i - ds, frac = 0;
        if (i < n && s[i] == '.')
        {
            i++;
            var fs = i;
            while (i < n && IsAsciiDigit(s[i]))
            {
                i++;
            }
            frac = i - fs;
            if (frac == 0)
            {
                return false;
            }
        }
        if (intDigits == 0 && frac == 0)
        {
            return false;
        }
        if (i < n && s[i] is 'e' or 'E')
        {
            i++;
            if (i < n && s[i] is '+' or '-')
            {
                i++;
            }
            var es = i;
            while (i < n && IsAsciiDigit(s[i]))
            {
                i++;
            }
            if (i == es)
            {
                return false;
            }
        }
        return i == n;
    }

    // s as a JSON string literal: '\b' and '\f' by name, other control characters as lowercase '\u00xx',
    // everything else as it is (spec 2.3 rule 1.4).
    internal static string Quote(string s)
    {
        var b = new StringBuilder(s.Length + 2);
        AppendQuoted(b, s);
        return b.ToString();
    }

    internal static void AppendQuoted(StringBuilder b, string s)
    {
        b.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"':
                    b.Append("\\\"");
                    break;
                case '\\':
                    b.Append("\\\\");
                    break;
                case '\n':
                    b.Append("\\n");
                    break;
                case '\r':
                    b.Append("\\r");
                    break;
                case '\t':
                    b.Append("\\t");
                    break;
                case '\b':
                    b.Append("\\b");
                    break;
                case '\f':
                    b.Append("\\f");
                    break;
                default:
                    if (c < 0x20)
                    {
                        b.Append("\\u00").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        b.Append(c);
                    }
                    break;
            }
        }
        b.Append('"');
    }

    internal static string WriteRawString(string s, bool inWrap) => NeedsQuoteRaw(s, inWrap, false) ? Quote(s) : s;

    internal static string WriteString(string s, bool inWrap, bool top) => NeedsQuoteValue(s, inWrap, top) ? Quote(s) : s;

    internal static string WriteAffix(string s) => NeedsQuoteRaw(s, false, true) ? Quote(s) : s;

    internal static string WriteKey(string k)
    {
        if (k.Length == 0 || EdgeSpace(k))
        {
            return Quote(k);
        }
        foreach (var c in k)
        {
            if (UnsafeKeyChar(c))
            {
                return Quote(k);
            }
        }
        return k;
    }

    // ------------------------------------------------------------------ token estimate

    // The Java codec's calibrated token estimate over UTF-16 units: a run of ASCII digits costs 1 per 3, a run
    // of letters 1 per 4 (at least 1), whitespace nothing, any other unit 1; a non-empty value costs at least 1.
    internal static int TokenEstimate(string s)
    {
        if (s.Length == 0)
        {
            return 0;
        }
        int tokens = 0, i = 0, n = s.Length;
        while (i < n)
        {
            var c = s[i];
            if (IsAsciiDigit(c))
            {
                var j = i;
                while (j < n && IsAsciiDigit(s[j]))
                {
                    j++;
                }
                tokens += (j - i + 2) / 3;
                i = j;
            }
            else if (IsLetter16(c))
            {
                var j = i;
                while (j < n && IsLetter16(s[j]))
                {
                    j++;
                }
                tokens += Math.Max(1, (j - i + 2) / 4);
                i = j;
            }
            else
            {
                if (!IsWhitespace16(c))
                {
                    tokens++;
                }
                i++;
            }
        }
        return Math.Max(1, tokens); // as Java: a non-empty value costs at least one token (a lone space too)
    }

    // ------------------------------------------------------------------ affixes

    private static bool IsBoundary(char u) => u is '_' or '-' or ':' or '/' or '.' or '@' or '#';

    // The Java codec's snapPrefix: the common prefix of every value, cut after its last separator, or after a
    // letter that every value follows with a digit ('ORD-' in 'ORD-1', 'v' in 'v12').
    internal static string SnapPrefix(IReadOnlyList<string> strs)
    {
        if (strs.Count == 0)
        {
            return "";
        }
        var lcp = strs[0].Length;
        for (var x = 1; x < strs.Count; x++)
        {
            var s = strs[x];
            int k = 0, m = Math.Min(lcp, s.Length);
            while (k < m && strs[0][k] == s[k])
            {
                k++;
            }
            if (k == 0)
            {
                return "";
            }
            lcp = k;
        }
        var first = strs[0];
        var best = 0;
        for (var i = 0; i < lcp; i++)
        {
            var c = first[i];
            if (IsBoundary(c) || (IsLetter16(c) && AllFollowedByDigit(strs, i + 1)))
            {
                best = i + 1;
            }
        }
        if (best > 0 && char.IsHighSurrogate(first[best - 1]))
        {
            best--; // never split a surrogate pair
        }
        return first[..best];
    }

    private static bool AllFollowedByDigit(IReadOnlyList<string> strs, int at)
    {
        foreach (var s in strs)
        {
            if (s.Length <= at || !IsDigit16(s[at]))
            {
                return false;
            }
        }
        return true;
    }

    // The Java codec's snapSuffix: the longest common suffix after the prefix, cut so that it starts at a
    // separator ('@company.internal', '/END'), never inside a word or number.
    internal static string SnapSuffix(IReadOnlyList<string> strs, int pfxLen)
    {
        if (strs.Count == 0)
        {
            return "";
        }
        var first = strs[0];
        if (first.Length <= pfxLen)
        {
            return "";
        }
        var s0Len = first.Length - pfxLen;
        var common = s0Len;
        for (var x = 1; x < strs.Count; x++)
        {
            var cur = strs[x];
            if (cur.Length <= pfxLen)
            {
                return "";
            }
            var curLen = cur.Length - pfxLen;
            int k = 0, m = Math.Min(common, curLen);
            while (k < m && first[first.Length - 1 - k] == cur[cur.Length - 1 - k])
            {
                k++;
            }
            common = k;
            if (common == 0)
            {
                return "";
            }
        }
        var tailStart = first.Length - common;
        for (var i = tailStart; i < first.Length; i++)
        {
            if (IsBoundary(first[i]))
            {
                return first[i..];
            }
        }
        return "";
    }

    // s without a prefix and suffix; false when they overlap.
    internal static bool StripAffix(string s, string pfx, string sfx, out string mid)
    {
        int start = pfx.Length, end = s.Length - sfx.Length;
        if (start > end)
        {
            mid = "";
            return false;
        }
        mid = s[start..end];
        return true;
    }
}
