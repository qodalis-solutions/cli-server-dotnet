using System.Globalization;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>Calendar arithmetic in an IANA time zone: local parts of an instant, the instant of a local time, the start of a local day, week (Monday), month, quarter and year. Instants are Unix milliseconds. Shared by parameter presets and chart bucketing.</summary>
public static partial class ReportsTime
{
    public readonly record struct LocalParts(long Year, int Month, int Day, int Hour, int Minute, int Second, int Weekday);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TimeZoneInfo?> Zones = new();

    private static TimeZoneInfo? Find(string timeZone) => Zones.GetOrAdd(timeZone, id =>
    {
        if (id == "UTC") return TimeZoneInfo.Utc;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    });

    /// <summary>True when <paramref name="timeZone"/> is a time zone the runtime knows.</summary>
    public static bool IsValidTimeZone(string? timeZone) => !string.IsNullOrWhiteSpace(timeZone) && Find(timeZone) != null;

    private static TimeZoneInfo Zone(string timeZone) => Find(timeZone) ?? throw new ArgumentException($"unknown time zone \"{timeZone}\"");

    // --- proleptic Gregorian days, with the month and day normalised like Date.UTC ---

    private static long FloorDiv(long a, long b) => (long)Math.Floor((double)a / b);

    /// <summary>Days since 1970-01-01 of year-month-day (month 1-12 may overflow, day may be any whole number).</summary>
    public static long DaysFromCivil(long y, long m, long d)
    {
        y += FloorDiv(m - 1, 12);
        m = ((m - 1) % 12 + 12) % 12 + 1;
        var yy = m <= 2 ? y - 1 : y;
        var era = FloorDiv(yy, 400);
        var yoe = yy - era * 400;
        var doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5; // day of year from March, 0-based, of day 1
        var doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
        return era * 146097 + doe - 719468 + (d - 1);
    }

    /// <summary><c>Date.UTC(year, month - 1, day, hour, minute, second)</c> in milliseconds.</summary>
    public static long Utc(long year, long month, long day, long hour = 0, long minute = 0, long second = 0, long millis = 0) =>
        ((DaysFromCivil(year, month, day) * 24 + hour) * 60 + minute) * 60_000 + second * 1000 + millis;

    private static (long Year, int Month, int Day) CivilFromDays(long z)
    {
        z += 719468;
        var era = FloorDiv(z, 146097);
        var doe = z - era * 146097;
        var yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
        var y = yoe + era * 400;
        var doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
        var mp = (5 * doy + 2) / 153;
        var d = (int)(doy - (153 * mp + 2) / 5 + 1);
        var m = (int)(mp < 10 ? mp + 3 : mp - 9);
        return (m <= 2 ? y + 1 : y, m, d);
    }

    private static long OffsetMs(long ms, TimeZoneInfo tz) => tz == TimeZoneInfo.Utc ? 0 : (long)tz.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(ms)).TotalMilliseconds;

    /// <summary>Local calendar parts of the instant <paramref name="ms"/> in <paramref name="timeZone"/>.</summary>
    public static LocalParts Parts(long ms, string timeZone)
    {
        var local = ms + OffsetMs(ms, Zone(timeZone));
        var days = FloorDiv(local, 86_400_000);
        var rest = local - days * 86_400_000;
        var (y, m, d) = CivilFromDays(days);
        var weekday = (int)(((days + 3) % 7 + 7) % 7); // 1970-01-01 was a Thursday (3 with Monday = 0)
        return new LocalParts(y, m, d, (int)(rest / 3_600_000), (int)(rest / 60_000 % 60), (int)(rest / 1000 % 60), weekday);
    }

    /// <summary>The instant of the local time (month 1-12; day/hour may overflow and are normalised like <c>Date.UTC</c>).</summary>
    public static long ZonedTimeToInstant(long year, long month, long day, long hour, long minute, long second, string timeZone)
    {
        var guess = Utc(year, month, day, hour, minute, second);
        if (timeZone == "UTC") return guess;
        var tz = Zone(timeZone);
        var result = guess - OffsetMs(guess, tz);
        var again = OffsetMs(result, tz);
        if (guess - again != result) result = guess - again;
        return result;
    }

    /// <summary>Start (00:00 local) of the local date <c>year-month-day</c>, where day may overflow.</summary>
    public static long StartOfLocalDay(long year, long month, long day, string timeZone)
    {
        var (y, m, d) = CivilFromDays(DaysFromCivil(year, month, day));
        return ZonedTimeToInstant(y, m, d, 0, 0, 0, timeZone);
    }

    /// <summary>The start instant of the bucket that holds <paramref name="ms"/>, in <paramref name="timeZone"/> (weeks start on Monday, quarters on Jan/Apr/Jul/Oct).</summary>
    public static long BucketStart(long ms, string bucket, string timeZone)
    {
        var p = Parts(ms, timeZone);
        return bucket switch
        {
            "hour" => ZonedTimeToInstant(p.Year, p.Month, p.Day, p.Hour, 0, 0, timeZone),
            "day" => StartOfLocalDay(p.Year, p.Month, p.Day, timeZone),
            "week" => StartOfLocalDay(p.Year, p.Month, p.Day - p.Weekday, timeZone),
            "month" => StartOfLocalDay(p.Year, p.Month, 1, timeZone),
            "quarter" => StartOfLocalDay(p.Year, p.Month - ((p.Month - 1) % 3), 1, timeZone),
            _ => StartOfLocalDay(p.Year, 1, 1, timeZone),
        };
    }

    /// <summary>The start of the bucket after the one that starts at <paramref name="start"/>.</summary>
    public static long NextBucket(long start, string bucket, string timeZone)
    {
        if (bucket == "hour") return BucketStart(start + 3_600_000 + 1000, "hour", timeZone);
        var p = Parts(start, timeZone);
        return bucket switch
        {
            "day" => StartOfLocalDay(p.Year, p.Month, p.Day + 1, timeZone),
            "week" => StartOfLocalDay(p.Year, p.Month, p.Day + 7, timeZone),
            "month" => StartOfLocalDay(p.Year, p.Month + 1, 1, timeZone),
            "quarter" => StartOfLocalDay(p.Year, p.Month + 3, 1, timeZone),
            _ => StartOfLocalDay(p.Year + 1, 1, 1, timeZone),
        };
    }

    [GeneratedRegex(@"^(\d{4})-(\d{2})-(\d{2})\z", RegexOptions.CultureInvariant)]
    private static partial Regex DateOnlyPattern();

    [GeneratedRegex(@"^(\d{4})-(\d{2})-(\d{2})[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.(\d{1,9}))?)?\s*(Z|[+-]\d{2}:?\d{2})?\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex DateTimePattern();

    private static bool ValidCalendar(long y, long m, long d)
    {
        if (m < 1 || m > 12 || d < 1) return false;
        var (yy, mm, dd) = CivilFromDays(DaysFromCivil(y, m, d));
        return yy == y && mm == m && dd == d;
    }

    /// <summary>True for <c>YYYY-MM-DD</c> that is a real calendar date.</summary>
    public static bool IsDateOnly(string value)
    {
        var m = DateOnlyPattern().Match(value);
        return m.Success && ValidCalendar(long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Parses an ISO date or datetime to an instant (ms). A date alone is the start of that day in <paramref name="timeZone"/>; a datetime
    /// with an offset or <c>Z</c> is exact; a datetime without one is taken as UTC (what databases hold), or in the zone when <paramref name="naiveInZone"/>. Null when it is not a date.
    /// </summary>
    public static long? ParseInstant(object? value, string timeZone, bool naiveInZone = false)
    {
        switch (value)
        {
            case DateTimeOffset dto: return dto.ToUnixTimeMilliseconds();
            case DateTime dt: return new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime()).ToUnixTimeMilliseconds();
            case not string: return null;
        }
        var text = ((string)value).Trim();
        var d = DateOnlyPattern().Match(text);
        if (d.Success)
        {
            long y = long.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture), mo = long.Parse(d.Groups[2].Value, CultureInfo.InvariantCulture), da = long.Parse(d.Groups[3].Value, CultureInfo.InvariantCulture);
            return ValidCalendar(y, mo, da) ? StartOfLocalDay(y, mo, da, timeZone) : null;
        }
        var m = DateTimePattern().Match(text);
        if (!m.Success) return null;
        long Y = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), Mo = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), Da = long.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        long h = long.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture), mi = long.Parse(m.Groups[5].Value, CultureInfo.InvariantCulture);
        long s = m.Groups[6].Success ? long.Parse(m.Groups[6].Value, CultureInfo.InvariantCulture) : 0;
        if (!ValidCalendar(Y, Mo, Da) || h > 23 || mi > 59 || s > 59) return null;
        var millis = m.Groups[7].Success ? (long)Math.Floor(double.Parse("0." + m.Groups[7].Value, CultureInfo.InvariantCulture) * 1000) : 0;
        if (m.Groups[8].Success)
        {
            var zone = m.Groups[8].Value;
            if (zone.Equals("Z", StringComparison.OrdinalIgnoreCase)) return Utc(Y, Mo, Da, h, mi, s, millis);
            var sign = zone[0] == '-' ? -1 : 1;
            var digits = zone[1..].Replace(":", "");
            var offset = sign * (long.Parse(digits[..2], CultureInfo.InvariantCulture) * 60 + long.Parse(digits[2..4], CultureInfo.InvariantCulture)) * 60_000;
            return Utc(Y, Mo, Da, h, mi, s, millis) - offset;
        }
        if (naiveInZone) return ZonedTimeToInstant(Y, Mo, Da, h, mi, s, timeZone) + millis;
        return Utc(Y, Mo, Da, h, mi, s, millis);
    }

    /// <summary><c>yyyy-MM-dd-HHmm</c> of an instant in a zone (used in export file names).</summary>
    public static string FileStamp(long ms, string timeZone)
    {
        var p = Parts(ms, timeZone);
        return $"{Js.Pad(p.Year, 4)}-{Js.Pad(p.Month)}-{Js.Pad(p.Day)}-{Js.Pad(p.Hour)}{Js.Pad(p.Minute)}";
    }

    public static readonly string[] DateRangePresets =
    [
        "today", "yesterday", "last-7-days", "last-30-days", "last-90-days", "this-week", "last-week",
        "this-month", "last-month", "this-quarter", "this-year", "last-year",
    ];

    /// <summary>The range of a preset at <paramref name="now"/> in <paramref name="timeZone"/>: <c>from</c> inclusive, <c>to</c> exclusive, ISO instants.</summary>
    public static ReportRange ResolvePreset(string preset, long now, string timeZone)
    {
        var p = Parts(now, timeZone);
        long Day(long offset) => StartOfLocalDay(p.Year, p.Month, p.Day + offset, timeZone);
        long Monday(long weeks) => StartOfLocalDay(p.Year, p.Month, p.Day - p.Weekday + 7 * weeks, timeZone);
        long MonthStart(long months) => StartOfLocalDay(p.Year, p.Month + months, 1, timeZone);
        var quarterMonth = p.Month - ((p.Month - 1) % 3);
        (long, long) range = preset switch
        {
            "today" => (Day(0), Day(1)),
            "yesterday" => (Day(-1), Day(0)),
            "last-7-days" => (Day(-6), Day(1)),
            "last-30-days" => (Day(-29), Day(1)),
            "last-90-days" => (Day(-89), Day(1)),
            "this-week" => (Monday(0), Monday(1)),
            "last-week" => (Monday(-1), Monday(0)),
            "this-month" => (MonthStart(0), MonthStart(1)),
            "last-month" => (MonthStart(-1), MonthStart(0)),
            "this-quarter" => (StartOfLocalDay(p.Year, quarterMonth, 1, timeZone), StartOfLocalDay(p.Year, quarterMonth + 3, 1, timeZone)),
            "this-year" => (StartOfLocalDay(p.Year, 1, 1, timeZone), StartOfLocalDay(p.Year + 1, 1, 1, timeZone)),
            "last-year" => (StartOfLocalDay(p.Year - 1, 1, 1, timeZone), StartOfLocalDay(p.Year, 1, 1, timeZone)),
            _ => throw new ArgumentException($"unknown preset \"{preset}\""),
        };
        return new ReportRange(Js.IsoDate(range.Item1), Js.IsoDate(range.Item2));
    }
}
