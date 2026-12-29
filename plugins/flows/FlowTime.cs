using System.Globalization;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The one place flows write times as text: ISO 8601 UTC with milliseconds (<c>2026-12-24T10:00:00.000Z</c>), which sorts as text.</summary>
public static class FlowTime
{
    public const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    /// <summary>The Unix epoch as <see cref="Iso"/> writes it: the wake time of a cancelled waiting run, which makes it due at once.</summary>
    public const string Epoch = "1970-01-01T00:00:00.000Z";

    public static string Iso(DateTimeOffset time) => time.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>Reads an ISO date and time (a missing offset means UTC) and answers it as <see cref="Iso"/>; null when it is not a date.</summary>
    public static string? Normalize(string text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? Iso(date) : null;
}
