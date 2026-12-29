using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Reports;
using Qodalis.Server.Plugin.Users.Stores;

namespace Qodalis.Server.Plugin.Users;

/// <summary>The report the users plugin ships ("Sign-ups per week"); the reports plugin adds it when it is mounted.</summary>
internal sealed class UsersReports(IUserStore users) : IQdReportContributor
{
    public void AddReports(IQdReportsRegistrar reports)
    {
        reports.AddDataSource("users.signups", async (p, ct) =>
        {
            long from = long.MinValue, to = long.MaxValue;
            if (p.GetValueOrDefault("range") is Dictionary<string, object?> d)
            {
                from = DateTimeOffset.Parse((string)d["from"]!, null, System.Globalization.DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds();
                to = DateTimeOffset.Parse((string)d["to"]!, null, System.Globalization.DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds();
            }
            var rows = (await users.GetUsersAsync()).Where(u => u.CreatedAt >= from && u.CreatedAt < to)
                .GroupBy(u => DateTimeOffset.FromUnixTimeMilliseconds(u.CreatedAt).UtcDateTime.ToString("yyyy-MM-dd")).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new object?[] { g.Key, g.Count() }).ToList();
            return new QdReportRows(["day", "signups"], rows);
        });
        reports.AddReport(JsonNode.Parse("""
        {
          "id": "users.signups-per-week", "title": "Sign-ups per week", "description": "New users per week (weeks start on Monday)", "category": "Users", "icon": "👥", "requiredPermission": "users:read",
          "parameters": [{ "key": "range", "label": "Range", "type": "dateRange", "default": "last-90-days" }],
          "datasets": [{ "id": "signups", "source": { "provider": "code", "source": "users.signups" },
            "columns": [{ "key": "day", "type": "date", "label": "Day" }, { "key": "signups", "type": "integer", "label": "Sign-ups" }] }],
          "blocks": [
            { "id": "total", "type": "stat", "dataset": "signups", "value": "signups", "aggregate": "sum", "label": "Sign-ups", "width": 4, "compare": "previous-period" },
            { "id": "by-week", "type": "chart", "dataset": "signups", "title": "Sign-ups per week", "chart": { "kind": "bar", "x": "day", "bucket": "week", "series": [{ "column": "signups", "aggregate": "sum", "label": "Sign-ups" }] } }
          ]
        }
        """)!.AsObject());
    }
}
