using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Reports;

namespace Qodalis.Server.Plugin.Audit;

/// <summary>The report the audit plugin ships ("Actions per user and day"); the reports plugin adds it when it is mounted.</summary>
internal sealed class AuditReports(IAuditStore store) : IQdReportContributor
{
    private const int MaxEntries = 100_000;

    public void AddReports(IQdReportsRegistrar reports)
    {
        reports.AddDataSource("audit.actions-per-user", async (p, ct) =>
        {
            var options = new AuditQueryOptions { Limit = MaxEntries };
            if (p.GetValueOrDefault("range") is Dictionary<string, object?> d)
            {
                options.From = DateTimeOffset.Parse((string)d["from"]!, null, System.Globalization.DateTimeStyles.AssumeUniversal);
                options.To = DateTimeOffset.Parse((string)d["to"]!, null, System.Globalization.DateTimeStyles.AssumeUniversal);
            }
            var entries = await store.GetEntriesAsync(options);
            var rows = entries.GroupBy(e => (Day: DateTimeOffset.FromUnixTimeMilliseconds(e.Timestamp).UtcDateTime.ToString("yyyy-MM-dd"), User: e.Actor ?? e.Username ?? ""))
                .OrderBy(g => g.Key.Day, StringComparer.Ordinal).ThenBy(g => g.Key.User, StringComparer.Ordinal)
                .Select(g => new object?[] { g.Key.Day, g.Key.User, g.Count() }).ToList();
            return new QdReportRows(["day", "user", "actions"], rows);
        });
        reports.AddReport(JsonNode.Parse("""
        {
          "id": "audit.actions-per-user", "title": "Actions per user and day", "description": "What each user did, per day, from the audit log", "category": "Audit", "icon": "📋", "requiredPermission": "audit:read",
          "parameters": [{ "key": "range", "label": "Range", "type": "dateRange", "default": "last-30-days" }],
          "datasets": [{ "id": "actions", "source": { "provider": "code", "source": "audit.actions-per-user" },
            "columns": [{ "key": "day", "type": "date", "label": "Day" }, { "key": "user", "type": "string", "label": "User" }, { "key": "actions", "type": "integer", "label": "Actions" }] }],
          "blocks": [
            { "id": "total", "type": "stat", "dataset": "actions", "value": "actions", "aggregate": "sum", "label": "Actions", "width": 4 },
            { "id": "by-day", "type": "chart", "dataset": "actions", "title": "Actions per day", "chart": { "kind": "bar", "x": "day", "bucket": "day", "stacked": true, "splitBy": "user", "series": [{ "column": "actions", "aggregate": "sum", "label": "Actions" }] } },
            { "id": "table", "type": "table", "dataset": "actions", "sort": { "column": "day", "desc": true } }
          ]
        }
        """)!.AsObject());
    }
}
