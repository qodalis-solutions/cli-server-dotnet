using System.Globalization;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>A calendar day of a time zone (month 1-12, weekday 0 = Sunday).</summary>
public readonly record struct LocalDay(int Year, int Month, int Day, int Weekday);

/// <summary>The result of reading a due text: a value (a day or an ISO text, null to clear it) or a message.</summary>
public readonly record struct DueText(bool Ok, string? Value, string? Message)
{
    public static DueText Of(string? value) => new(true, value, null);

    public static DueText Fail(string message) => new(false, null, message);
}

/// <summary>The boundaries of the due filters at a moment, as stored days (<c>YYYY-MM-DDT00:00:00.000Z</c>) of the tasks time zone.</summary>
public sealed record DayBounds(string Today, string StartOfToday, string EndOfToday, string EndOfWeek, string DueBefore);

/// <summary>The days the daily reminders look at, in the tasks time zone, as stored days.</summary>
public sealed record ReminderWindows(string Today, string OverdueFrom, string StartOfToday, string StartOfTomorrow, string StartOfDayAfter);

/// <summary>
/// Dates as a person types them (the <c>todo</c> commands, the MCP tools) and the calendar days of the tasks time zone (the due filters, My work and the
/// daily reminders). A due date is a calendar day (spec section 17): stored as <c>YYYY-MM-DDT00:00:00.000Z</c>, which names the day and is not an instant,
/// and compared with "today in the tasks time zone". Everything takes the clock and the time zone as arguments.
/// </summary>
public static class TasksWhen
{
    /// <summary>How many days ahead My work's <c>due</c> kind looks (today plus this many).</summary>
    public const int SoonDays = 3;

    /// <summary>How many days back a task stays "overdue" for the reminders.</summary>
    public const int OverdueDays = 7;

    /// <summary>A time zone with the name it is answered by; the object is kept, since the name may be <c>Local</c>, which the platform does not resolve.</summary>
    public sealed record ServerZone(string Name, TimeZoneInfo Zone);

    private static readonly Lazy<ServerZone> Server = new(() => DetectServerZone(Environment.GetEnvironmentVariable, ReadLocaltimeLink));

    /// <summary>The server's own time zone name (what <c>TZ</c> or the machine says), found once.</summary>
    public static string ServerTimeZone => Server.Value.Name;

    /// <summary>The target of the <c>/etc/localtime</c> link as the file system gives it (null: not a link, or no such file).</summary>
    private static string? ReadLocaltimeLink()
    {
        try
        {
            return new FileInfo("/etc/localtime").LinkTarget;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// The server's zone: <c>TZ</c> when it names a zone the system knows, else the part after <c>zoneinfo/</c> of the <c>/etc/localtime</c> link when the system knows it,
    /// else <see cref="TimeZoneInfo.Local"/> (on Windows under its IANA id when there is one). The environment and the link reader are arguments for the tests.
    /// </summary>
    internal static ServerZone DetectServerZone(Func<string, string?> env, Func<string?> readLink)
    {
        var tz = env("TZ")?.Trim().TrimStart(':');
        if (!string.IsNullOrEmpty(tz) && FindSystem(tz) is { } fromEnv) return new ServerZone(tz, fromEnv);

        var link = readLink();
        if (link != null)
        {
            var at = link.IndexOf("zoneinfo/", StringComparison.Ordinal);
            if (at >= 0)
            {
                var name = link[(at + "zoneinfo/".Length)..];
                if (name.Length > 0 && FindSystem(name) is { } fromLink) return new ServerZone(name, fromLink);
            }
        }

        try
        {
            var local = TimeZoneInfo.Local;
            var id = local.Id;
            if (OperatingSystem.IsWindows() && TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && !string.IsNullOrEmpty(iana)) id = iana;
            return new ServerZone(string.IsNullOrWhiteSpace(id) ? "UTC" : id, local);
        }
        catch (Exception)
        {
            return new ServerZone("UTC", TimeZoneInfo.Utc);
        }
    }

    private static TimeZoneInfo? FindSystem(string name)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(name);
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>An IANA time zone name the platform knows.</summary>
    public static bool IsTimeZone(string? name) => Find(name) != null;

    /// <summary>The zone name a job is registered with: an IANA name the platform resolves, or none (the server's own zone, which may have no name on a machine whose clock is a copy of a zone file).</summary>
    public static string? JobZone(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(name.Trim());
            return name.Trim();
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return null;
        }
    }

    private static TimeZoneInfo? Find(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        // The server's own zone is the object the platform gave (its id may be "Local", which FindSystemTimeZoneById does not know)
        if (name.Trim() == Server.Value.Name) return Server.Value.Zone;
        if (name.Trim() == TimeZoneInfo.Local.Id) return TimeZoneInfo.Local;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(name.Trim());
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>The calendar day of an instant in a time zone (an unknown zone reads as UTC).</summary>
    public static LocalDay LocalDayOf(DateTimeOffset now, string? timeZone = null)
    {
        var zone = Find(timeZone ?? ServerTimeZone) ?? TimeZoneInfo.Utc;
        var wall = TimeZoneInfo.ConvertTimeFromUtc(now.UtcDateTime, zone);
        return new LocalDay(wall.Year, wall.Month, wall.Day, (int)wall.DayOfWeek);
    }

    /// <summary>The day <paramref name="n"/> days from a calendar day (negative: before).</summary>
    public static LocalDay AddDays(LocalDay day, int n)
    {
        var d = new DateTime(day.Year, day.Month, day.Day, 0, 0, 0, DateTimeKind.Utc).AddDays(n);
        return new LocalDay(d.Year, d.Month, d.Day, (int)d.DayOfWeek);
    }

    public static string IsoDay(LocalDay day) => string.Create(CultureInfo.InvariantCulture, $"{day.Year:D4}-{day.Month:D2}-{day.Day:D2}");

    /// <summary>The day a due date names, as stored and answered: <c>YYYY-MM-DDT00:00:00.000Z</c>.</summary>
    public static string DayMarker(LocalDay day) => $"{IsoDay(day)}T00:00:00.000Z";

    /// <summary>The day of a stored due text as a marker.</summary>
    public static string DayMarker(string day) => $"{day[..10]}T00:00:00.000Z";

    private static readonly Dictionary<string, int> Weekdays = new(StringComparer.Ordinal)
    {
        ["sun"] = 0, ["sunday"] = 0, ["mon"] = 1, ["monday"] = 1, ["tue"] = 2, ["tues"] = 2, ["tuesday"] = 2, ["wed"] = 3, ["wednesday"] = 3,
        ["thu"] = 4, ["thur"] = 4, ["thurs"] = 4, ["thursday"] = 4, ["fri"] = 5, ["friday"] = 5, ["sat"] = 6, ["saturday"] = 6,
    };

    private static readonly Regex OffsetPattern = new(@"\A([+-])([0-9]{1,4})([dw])\z", RegexOptions.CultureInvariant);
    private static readonly Regex YearStart = new(@"\A[0-9]{4}-", RegexOptions.CultureInvariant);

    /// <summary>
    /// A due date as typed: an ISO date or time, <c>today</c>, <c>tomorrow</c>, <c>yesterday</c>, a day of the week (the next one after today, so on a Friday
    /// it is in 7 days), or an offset (<c>+3d</c>, <c>-2d</c>, <c>+2w</c>). <c>none</c>, <c>clear</c> and <c>-</c> mean no date, only where
    /// <paramref name="allowClear"/> says so. A word is answered as <c>YYYY-MM-DD</c>, counted from the day of <paramref name="timeZone"/> at
    /// <paramref name="now"/>; an ISO text is passed on as typed.
    /// </summary>
    public static DueText ParseDueText(string? text, DateTimeOffset now, string? timeZone = null, bool allowClear = false)
    {
        var raw = (text ?? "").Trim();
        var word = raw.ToLowerInvariant();
        if (raw.Length == 0) return DueText.Fail("a date is empty");
        if (word is "none" or "clear" or "-") return allowClear ? DueText.Of(null) : DueText.Fail($"{raw} is not a date");
        var today = LocalDayOf(now, timeZone);
        if (word == "today") return DueText.Of(IsoDay(today));
        if (word == "tomorrow") return DueText.Of(IsoDay(AddDays(today, 1)));
        if (word == "yesterday") return DueText.Of(IsoDay(AddDays(today, -1)));
        if (Weekdays.TryGetValue(word, out var weekday))
        {
            var ahead = ((weekday - today.Weekday + 7) % 7);
            if (ahead == 0) ahead = 7;
            return DueText.Of(IsoDay(AddDays(today, ahead)));
        }
        var offset = OffsetPattern.Match(word);
        if (offset.Success)
        {
            var n = int.Parse(offset.Groups[2].Value, CultureInfo.InvariantCulture) * (offset.Groups[3].Value == "w" ? 7 : 1) * (offset.Groups[1].Value == "-" ? -1 : 1);
            return DueText.Of(IsoDay(AddDays(today, n)));
        }
        if (YearStart.IsMatch(raw)) return TasksRules.ParseDueDay(raw) == null ? DueText.Fail($"{raw} is not a real date") : DueText.Of(raw);
        return DueText.Fail($"{raw} is not a date: use 2026-12-30, today, tomorrow, a weekday (fri) or +3d");
    }

    /// <summary>The boundaries of the due filters at a moment, as stored days of the tasks time zone.</summary>
    public static DayBounds BoundsOf(DateTimeOffset now, string? timeZone = null)
    {
        var today = LocalDayOf(now, timeZone);
        return new DayBounds(IsoDay(today), DayMarker(today), DayMarker(AddDays(today, 1)), DayMarker(AddDays(today, 7)), DayMarker(AddDays(today, SoonDays + 1)));
    }

    public static ReminderWindows ReminderWindowsOf(DateTimeOffset now, string? timeZone = null)
    {
        var today = LocalDayOf(now, timeZone);
        return new ReminderWindows(IsoDay(today), DayMarker(AddDays(today, -OverdueDays)), DayMarker(today), DayMarker(AddDays(today, 1)), DayMarker(AddDays(today, 2)));
    }

    /// <summary>Which reminder a due day earns at <c>today</c>: <c>due</c> (its day is tomorrow), <c>overdue</c> (before today, at most 7 days back), or none.</summary>
    public static string? ReminderKind(string dueAt, ReminderWindows windows)
    {
        if (dueAt.Length < 10 || !Regex.IsMatch(dueAt[..10], @"\A[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.CultureInvariant)) return null;
        var day = DayMarker(dueAt);
        if (string.CompareOrdinal(day, windows.StartOfTomorrow) >= 0 && string.CompareOrdinal(day, windows.StartOfDayAfter) < 0) return "due";
        if (string.CompareOrdinal(day, windows.OverdueFrom) >= 0 && string.CompareOrdinal(day, windows.StartOfToday) < 0) return "overdue";
        return null;
    }
}
