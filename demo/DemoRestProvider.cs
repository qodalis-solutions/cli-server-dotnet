using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Reports;

namespace Qodalis.Server.Demo;

// The "writing your own provider" sample of the reports docs (Data providers page), as the demo registers it

public sealed record RestSource(
    string Title, string Url, string Rows, (string Name, string Type)[] Fields,
    Dictionary<string, string> Query, List<ReportParameter>? Params = null);

public sealed class RestJsonProvider(IHttpClientFactory http, IReadOnlyDictionary<string, RestSource> sources) : IReportDataProvider
{
    public string Id => "rest";
    public string Title => "REST / JSON";

    public Task<IReadOnlyList<ReportSourceInfo>> SourcesAsync(ReportsCaller? caller, CancellationToken cancellationToken)
    {
        IReadOnlyList<ReportSourceInfo> list = caller is not null && !caller.Can("reports:admin")
            ? []
            : sources.Select(x => new ReportSourceInfo
            {
                Id = x.Key,
                Title = x.Value.Title,
                Description = x.Value.Url,
                Language = "text",
                Capabilities = new ReportSourceCapabilities { Schema = true, Parameters = true, Params = x.Value.Params },
            }).ToList();
        return Task.FromResult(list);
    }

    public bool CanUse(ReportsCaller caller, string source) => caller.Can("reports:admin");

    public Task<SourceSchema?> SchemaAsync(string source, ReportsCaller? caller, CancellationToken cancellationToken)
    {
        var s = Require(source);
        var table = new SourceTable { Name = source, Columns = s.Fields.Select(f => new SourceColumn { Name = f.Name, Type = f.Type }).ToList() };
        return Task.FromResult<SourceSchema?>(new SourceSchema { Tables = [table] });
    }

    public void Validate(ReportDataset dataset, ReportsCaller? caller)
    {
        Require(dataset.Source.Source);
        if (dataset.Source.Options?["rows"] is { } rows && rows.GetValueKind() != JsonValueKind.String)
            throw ReportException.Of("invalid_definition", "options.rows must be a dot path such as \"data.items\"", ("path", $"datasets.{dataset.Id}.source.options.rows"));
    }

    public async Task<ExecutedDataset> ExecuteAsync(ReportDataRequest request)
    {
        var s = Require(request.Source);
        var query = string.Join("&", s.Query
            .Where(q => request.Parameters.GetValueOrDefault(q.Value) is not null)
            .Select(q => $"{Uri.EscapeDataString(q.Key)}={Uri.EscapeDataString(Convert.ToString(request.Parameters[q.Value], System.Globalization.CultureInfo.InvariantCulture)!)}"));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(request.Signal);
        cts.CancelAfter(request.TimeoutMs);
        var root = await http.CreateClient("reports-rest").GetFromJsonAsync<JsonNode>($"{s.Url}?{query}", cts.Token);

        var path = request.Options?["rows"]?.GetValue<string>() ?? s.Rows;
        var node = root;
        foreach (var key in path.Split('.', StringSplitOptions.RemoveEmptyEntries)) node = node?[key];
        if (node is not JsonArray items) throw ReportException.Of("dataset_failed", $"{s.Title}: no array at \"{path}\"");

        return new ExecutedDataset
        {
            Columns = s.Fields.Select(f => new ReportColumn { Key = f.Name, Type = f.Type }).ToList(),
            Rows = items.Take(request.MaxRows).Select(i => s.Fields.Select(f => Plain(i?[f.Name])).ToArray()).ToList(),
            Truncated = items.Count > request.MaxRows,
        };
    }

    private RestSource Require(string source) =>
        sources.TryGetValue(source, out var s) ? s : throw ReportException.Of("unknown_source", $"unknown rest source \"{source}\"");

    private static object? Plain(JsonNode? n) => n is JsonValue v
        ? v.GetValue<JsonElement>() switch
        {
            { ValueKind: JsonValueKind.Number } e => e.TryGetInt64(out var l) ? l : e.GetDouble(),
            { ValueKind: JsonValueKind.True } => true,
            { ValueKind: JsonValueKind.False } => false,
            { ValueKind: JsonValueKind.Null } => null,
            var e => e.GetString(),
        }
        : null;
}
