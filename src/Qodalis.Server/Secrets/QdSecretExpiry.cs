using System.Globalization;
using Qodalis.Server.Abstractions.Secrets;

namespace Qodalis.Server.Secrets;

/// <summary>The state of a secret against its dates (spec 1b.3, fixture <c>secretStatus</c>).</summary>
public static class QdSecretExpiry
{
    public const long DayMs = 86_400_000;
    public const int DefaultDueSoonDays = 14;

    /// <summary>Milliseconds since the epoch of an ISO 8601 text; null when it is none.</summary>
    public static long? ParseMs(string? iso) =>
        iso != null && DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.ToUnixTimeMilliseconds() : null;

    /// <summary><c>2026-12-28T12:00:00.000Z</c>.</summary>
    public static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>The status and, with a rotation period, the day rotation is due.</summary>
    public static (string Status, string? RotationDueAt) StatusOf(long nowMs, string rotatedAt, string? expiresAt, int? rotateEveryDays, double dueSoonDays)
    {
        long? due = rotateEveryDays is > 0 && ParseMs(rotatedAt) is { } rotated ? rotated + rotateEveryDays.Value * DayMs : null;
        var expires = ParseMs(expiresAt);
        var window = dueSoonDays * DayMs;
        var status = QdSecretStatuses.Ok;
        if (expires != null && nowMs >= expires) status = QdSecretStatuses.Expired;
        else if (due != null && nowMs >= due) status = QdSecretStatuses.Overdue;
        else if ((expires != null && expires.Value - nowMs <= window) || (due != null && due.Value - nowMs <= window)) status = QdSecretStatuses.DueSoon;
        return (status, due != null ? Iso(due.Value) : null);
    }
}
