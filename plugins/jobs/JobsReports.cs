using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Reports;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>The reports the jobs plugin ships ("Runs by outcome per day", "Failed runs by job"); the reports plugin adds them when it is mounted.</summary>
internal sealed class JobsReports(IServiceProvider services) : IQdReportContributor
{
    private const int MaxRuns = 100_000;
    private const int Page = 1000;

    private async Task<List<JobExecution>> ExecutionsAsync(IReadOnlyDictionary<string, object?> parameters, string[]? statuses, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var manager = scope.ServiceProvider.GetRequiredService<IQdJobManager>();
        DateTime? since = null, until = null;
        if (parameters.GetValueOrDefault("range") is Dictionary<string, object?> d)
        {
            since = DateTime.Parse((string)d["from"]!, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
            until = DateTime.Parse((string)d["to"]!, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        }
        var all = new List<JobExecution>();
        for (var offset = 0; offset < MaxRuns; offset += Page)
        {
            var (items, total) = await manager.QueryExecutionsAsync(new JobExecutionQuery { Since = since, Until = until, Statuses = statuses, Limit = Page, Offset = offset }, ct);
            all.AddRange(items);
            if (items.Count < Page || offset + Page >= total) break;
        }
        return all;
    }

    public void AddReports(IQdReportsRegistrar reports)
    {
        reports.AddDataSource("jobs.runs-by-outcome", async (p, ct) =>
        {
            var counts = (await ExecutionsAsync(p, null, ct)).GroupBy(e => (Day: e.StartedAt.ToUniversalTime().ToString("yyyy-MM-dd"), Outcome: e.Status.ToWire()))
                .OrderBy(g => g.Key.Day, StringComparer.Ordinal).ThenBy(g => g.Key.Outcome, StringComparer.Ordinal);
            return new QdReportRows(["day", "outcome", "runs"], counts.Select(g => new object?[] { g.Key.Day, g.Key.Outcome, g.Count() }).ToList());
        });
        reports.AddDataSource("jobs.failed-by-job", async (p, ct) =>
        {
            var byJob = (await ExecutionsAsync(p, ["failed", "timed_out"], ct)).GroupBy(e => e.JobId)
                .Select(g => (Id: g.Key, Name: g.First().JobName, Failures: g.Count(), Last: g.Max(e => e.StartedAt).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ")))
                .OrderByDescending(j => j.Failures).ThenBy(j => j.Id, StringComparer.Ordinal);
            return new QdReportRows(["jobId", "job", "failures", "lastFailure"], byJob.Select(j => new object?[] { j.Id, j.Name, j.Failures, j.Last }).ToList());
        });
        var range = """{ "key": "range", "label": "Range", "type": "dateRange", "default": "last-30-days" }""";
        reports.AddReport(JsonNode.Parse($$"""
        {
          "id": "jobs.runs-by-outcome", "title": "Runs by outcome per day", "description": "How many job runs ended each way, per day", "category": "Jobs", "icon": "⏱️", "requiredPermission": "jobs:read",
          "parameters": [{{range}}],
          "datasets": [{ "id": "runs", "source": { "provider": "code", "source": "jobs.runs-by-outcome" },
            "columns": [{ "key": "day", "type": "date", "label": "Day" }, { "key": "outcome", "type": "string", "label": "Outcome", "format": "badge" }, { "key": "runs", "type": "integer", "label": "Runs" }] }],
          "blocks": [
            { "id": "total", "type": "stat", "dataset": "runs", "value": "runs", "aggregate": "sum", "label": "Runs", "width": 4 },
            { "id": "by-day", "type": "chart", "dataset": "runs", "title": "Runs per day", "width": 12, "chart": { "kind": "bar", "x": "day", "bucket": "day", "stacked": true, "splitBy": "outcome", "series": [{ "column": "runs", "aggregate": "sum", "label": "Runs" }] } },
            { "id": "table", "type": "table", "dataset": "runs", "sort": { "column": "day", "desc": true } }
          ]
        }
        """)!.AsObject());
        reports.AddReport(JsonNode.Parse($$"""
        {
          "id": "jobs.failed-by-job", "title": "Failed runs by job", "description": "The jobs whose runs failed or timed out", "category": "Jobs", "icon": "⏱️", "requiredPermission": "jobs:read",
          "parameters": [{{range}}],
          "datasets": [{ "id": "failures", "source": { "provider": "code", "source": "jobs.failed-by-job" },
            "columns": [{ "key": "jobId", "type": "string", "label": "Job id" }, { "key": "job", "type": "string", "label": "Job" }, { "key": "failures", "type": "integer", "label": "Failed runs" }, { "key": "lastFailure", "type": "datetime", "label": "Last failure" }] }],
          "blocks": [
            { "id": "total", "type": "stat", "dataset": "failures", "value": "failures", "aggregate": "sum", "label": "Failed runs", "width": 4 },
            { "id": "by-job", "type": "chart", "dataset": "failures", "title": "Failures per job", "chart": { "kind": "bar", "x": "job", "horizontal": true, "limit": 10, "series": [{ "column": "failures", "aggregate": "sum", "label": "Failed runs" }] } },
            { "id": "table", "type": "table", "dataset": "failures", "columns": ["job", "failures", "lastFailure"] }
          ]
        }
        """)!.AsObject());
    }
}
