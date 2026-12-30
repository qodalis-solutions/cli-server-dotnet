using System.Globalization;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>Token budgets (spec section 4.1): what a call bills and the UTC day and month a budget counts over.</summary>
public static class AiBudget
{
    /// <summary><c>YYYY-MM-DDTHH:mm:ss.fffZ</c>, what <c>Date.toISOString</c> gives (the stored dates and the usage ranges are compared as text).</summary>
    public static string Iso(DateTimeOffset moment) => moment.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>The UTC calendar day that contains <paramref name="now"/>: its first instant and the first instant of the next day (exclusive).</summary>
    public static (DateTimeOffset From, DateTimeOffset To) UtcDayRange(DateTimeOffset now)
    {
        var n = now.ToUniversalTime();
        var start = new DateTimeOffset(n.Year, n.Month, n.Day, 0, 0, 0, TimeSpan.Zero);
        return (start, start.AddDays(1));
    }

    /// <summary>The UTC calendar month that contains <paramref name="now"/>.</summary>
    public static (DateTimeOffset From, DateTimeOffset To) UtcMonthRange(DateTimeOffset now)
    {
        var n = now.ToUniversalTime();
        var start = new DateTimeOffset(n.Year, n.Month, 1, 0, 0, 0, TimeSpan.Zero);
        return (start, start.AddMonths(1));
    }

    /// <summary>Billable tokens a person used in the UTC day of <paramref name="now"/>.</summary>
    public static Task<long> UsedTodayByAsync(IAiStore store, DateTimeOffset now, string userId)
    {
        var (from, to) = UtcDayRange(now);
        return store.Usage.SumBillableAsync(userId, Iso(from), Iso(to));
    }

    /// <summary>The budget that is used up (the person's day first, then the server's month): its code and what the person is told; null when there is room.</summary>
    public static async Task<(string Code, string Message)?> ProblemAsync(IAiStore store, AiSettings settings, DateTimeOffset now, string userId, long? usedToday = null)
    {
        if (settings.DailyTokensPerUser > 0)
        {
            var used = usedToday ?? await UsedTodayByAsync(store, now, userId);
            if (used >= settings.DailyTokensPerUser) return ("budget_user", AiSentences.BudgetUser);
        }
        if (settings.MonthlyTokens > 0)
        {
            var (from, to) = UtcMonthRange(now);
            if (await store.Usage.SumBillableAsync(null, Iso(from), Iso(to)) >= settings.MonthlyTokens) return ("budget_server", AiSentences.BudgetServer);
        }
        return null;
    }
}
