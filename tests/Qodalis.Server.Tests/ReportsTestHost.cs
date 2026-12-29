using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The reports plugin on the messaging test server (a clock the test moves, a recording email provider, the jobs plugin on request,
/// a caller given by <c>X-Test-User: name;perm,perm</c>, no header: an unprotected server).
/// </summary>
public sealed class ReportsTestHost : IAsyncDisposable
{
    public const string Api = "/api/v1/qd/reports";
    public const string All = "reports:read,reports:run,reports:write,reports:schedule,reports:admin";
    public static readonly string Admin = $"admin;{All}";

    public const string SalesJson = """
    {"id":"sales","title":"Sales","category":"Sales","parameters":[{"key":"range","label":"Range","type":"dateRange","default":"last-7-days"}],
     "datasets":[{"id":"d","source":{"provider":"code","source":"app.stats"},"columns":[{"key":"day","type":"date","label":"Day"},{"key":"n","type":"integer","label":"Orders"}]}],
     "blocks":[{"id":"total","type":"stat","dataset":"d","value":"n","aggregate":"sum","label":"Orders"},{"id":"t","type":"table","dataset":"d"}]}
    """;

    private ReportsTestHost(MessagingTestHost host, string filesDir)
    {
        Inner = host;
        FilesDir = filesDir;
    }

    public MessagingTestHost Inner { get; }
    public string FilesDir { get; }
    public HttpClient Client => Inner.Client;
    public ManualTimeProvider Time => Inner.Time;
    public ReportsService Service => Inner.Host.Services.GetRequiredService<ReportsService>();
    public IReportsStore Store => Inner.Host.Services.GetRequiredService<IReportsStore>();
    public FakeProvider Email => Inner.Primary;

    public static ReportDefinition Def(string json) => JsonSerializer.Deserialize<ReportDefinition>(json, ReportsJson.Options)!;

    public static ExecutedDataset Stats(params (string Day, int N)[] rows) =>
        ExecutedDataset.Of(["day", "n"], rows.Select(r => new object?[] { r.Day, r.N }).ToArray());

    public static async Task<ReportsTestHost> StartAsync(Action<ReportsOptions>? options = null, bool jobs = true, Action<QdBuilder>? qd = null, bool attachments = false, bool sales = true)
    {
        var filesDir = Path.Combine(Path.GetTempPath(), $"qd-reports-{Guid.NewGuid():N}");
        var inner = await MessagingTestHost.StartAsync(false, null, c =>
        {
            if (jobs) c.ConfigureJobs(_ => { });
            c.AddReports(o =>
            {
                o.FilesDir = filesDir;
                o.LinkSecret = "test-secret";
                o.AddDataSource("app.stats", (p, ctx) => Task.FromResult(Stats(("2026-12-10", 3), ("2026-12-11", 4), ("2026-12-12", 5))));
                if (sales) o.AddReport(Def(SalesJson));
                options?.Invoke(o);
            });
            qd?.Invoke(c);
        });
        inner.Primary.Attachments = attachments;
        return new ReportsTestHost(inner, filesDir);
    }

    public async ValueTask DisposeAsync()
    {
        await Inner.DisposeAsync();
        try
        {
            if (Directory.Exists(FilesDir)) Directory.Delete(FilesDir, true);
        }
        catch (IOException)
        {
        }
    }

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? user = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (user != null) request.Headers.Add("X-Test-User", user);
        if (body != null) request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        return Client.SendAsync(request);
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> JsonAsync(HttpMethod method, string path, object? body = null, string? user = null)
    {
        var response = await SendAsync(method, path, body, user);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    public Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(string path, string? user = null) => JsonAsync(HttpMethod.Get, path, null, user);
    public Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, object? body = null, string? user = null) => JsonAsync(HttpMethod.Post, path, body ?? new { }, user);
    public Task<(HttpStatusCode Status, JsonElement Body)> PutAsync(string path, object body, string? user = null) => JsonAsync(HttpMethod.Put, path, body, user);
    public Task<(HttpStatusCode Status, JsonElement Body)> DeleteAsync(string path, string? user = null) => JsonAsync(HttpMethod.Delete, path, null, user);

    public static string Code(JsonElement e) => e.GetProperty("code").GetString()!;
}
