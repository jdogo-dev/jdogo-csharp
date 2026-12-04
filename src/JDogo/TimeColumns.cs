using System.Globalization;

namespace JDogo;

// Time columns (spec 2.2, '+t' and '+t3'): canonical UTC timestamps stored as differences in seconds or
// milliseconds. Integer calendar arithmetic (proleptic Gregorian, UTC), identical in every SDK, so a timestamp
// always comes back as the exact same string. System.DateTime is not used: it accepts and normalizes too much.
internal static class TimeColumns
{
    internal const int UnitSeconds = 0; // '+t':  YYYY-MM-DDTHH:MM:SSZ
    internal const int UnitMillis = 3;  // '+t3': YYYY-MM-DDTHH:MM:SS.sssZ

    private static readonly long MinSeconds = DaysFromCivil(1, 1, 1) * 86400;
    private static readonly long MaxSeconds = DaysFromCivil(9999, 12, 31) * 86400 + 86399;
    private static readonly long[] DaysInMonth = { 31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31 };

    private static long FloorDiv(long a, long b)
    {
        var q = a / b;
        if (a % b != 0 && (a < 0) != (b < 0))
        {
            q--;
        }
        return q;
    }

    private static long DaysFromCivil(long y, long m, long d)
    {
        if (m <= 2)
        {
            y--;
        }
        var era = FloorDiv(y, 400);
        var yoe = y - era * 400;
        var mp = m > 2 ? m - 3 : m + 9;
        var doy = (153 * mp + 2) / 5 + d - 1;
        var doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146097 + doe - 719468;
    }

    private static (long Y, long M, long D) CivilFromDays(long z)
    {
        z += 719468;
        var era = FloorDiv(z, 146097);
        var doe = z - era * 146097;
        var yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
        var doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        var mp = (5 * doy + 2) / 153;
        var d = doy - (153 * mp + 2) / 5 + 1;
        var m = mp < 10 ? mp + 3 : mp - 9;
        var y = yoe + era * 400;
        if (m <= 2)
        {
            y++;
        }
        return (y, m, d);
    }

    // Reads a canonical UTC timestamp: seconds since 1970 for 'YYYY-MM-DDTHH:MM:SSZ' (unit 0) or milliseconds
    // for 'YYYY-MM-DDTHH:MM:SS.sssZ' (unit 3). False for anything else, including dates that do not exist,
    // leap seconds and the year 0000.
    internal static bool TryParse(string s, out int unit, out long value)
    {
        unit = 0;
        value = 0;
        string shape;
        switch (s.Length)
        {
            case 20:
                unit = UnitSeconds;
                shape = "dddd-dd-ddTdd:dd:ddZ";
                break;
            case 24:
                unit = UnitMillis;
                shape = "dddd-dd-ddTdd:dd:dd.dddZ";
                break;
            default:
                return false;
        }
        for (var i = 0; i < s.Length; i++)
        {
            if (shape[i] == 'd' ? !Text.IsAsciiDigit(s[i]) : s[i] != shape[i])
            {
                return false;
            }
        }
        long Num(int from, int to)
        {
            long n = 0;
            for (var i = from; i < to; i++)
            {
                n = n * 10 + (s[i] - '0');
            }
            return n;
        }
        long y = Num(0, 4), mo = Num(5, 7), d = Num(8, 10);
        long h = Num(11, 13), mi = Num(14, 16), sec = Num(17, 19);
        if (y < 1 || mo < 1 || mo > 12 || h > 23 || mi > 59 || sec > 59)
        {
            return false;
        }
        var dim = DaysInMonth[mo - 1];
        if (mo == 2 && y % 4 == 0 && (y % 100 != 0 || y % 400 == 0))
        {
            dim = 29;
        }
        if (d < 1 || d > dim)
        {
            return false;
        }
        var seconds = DaysFromCivil(y, mo, d) * 86400 + h * 3600 + mi * 60 + sec;
        value = unit == UnitSeconds ? seconds : seconds * 1000 + Num(20, 23);
        return true;
    }

    // Writes a '+t' (unit 0) or '+t3' (unit 3) value back as its canonical string; null outside the years
    // 0001 to 9999.
    internal static string? Format(int unit, long value)
    {
        long seconds = value, millis = 0;
        if (unit == UnitMillis)
        {
            seconds = FloorDiv(value, 1000);
            millis = value - seconds * 1000;
        }
        if (seconds < MinSeconds || seconds > MaxSeconds)
        {
            return null;
        }
        var days = FloorDiv(seconds, 86400);
        var rem = seconds - days * 86400;
        var (y, m, d) = CivilFromDays(days);
        var inv = CultureInfo.InvariantCulture;
        var output = string.Create(inv, $"{y:D4}-{m:D2}-{d:D2}T{rem / 3600:D2}:{rem / 60 % 60:D2}:{rem % 60:D2}");
        return unit == UnitMillis ? output + string.Create(inv, $".{millis:D3}Z") : output + "Z";
    }

    // The unit when every value is a canonical timestamp of the same precision.
    internal static bool IsTimeColumn(List<object?> vals, out int unit)
    {
        unit = 0;
        for (var i = 0; i < vals.Count; i++)
        {
            if (vals[i] is not string s || !TryParse(s, out var u, out _) || (i > 0 && u != unit))
            {
                return false;
            }
            unit = u;
        }
        return vals.Count > 0;
    }
}
