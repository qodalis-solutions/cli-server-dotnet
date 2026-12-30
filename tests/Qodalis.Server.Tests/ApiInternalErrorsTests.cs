using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Tests;

/// <summary>
/// An unexpected error under <c>/api</c> answers JSON with no detail (a throw before and after an await alike); the detail goes to the log once; pages outside <c>/api</c> keep the server's 500 page.
/// An unknown path under <c>/api</c> answers 404 JSON <c>not_found</c> for every method, never the HTML page.
/// </summary>
public sealed class ApiInternalErrorsTests : IAsyncLifetime
{
    private const string Secret = "database password is hunter2";
    private readonly List<IHost> _hosts = [];
    private readonly LogCapture _logs = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var h in _hosts) { await h.StopAsync(); h.Dispose(); }
    }

    private async Task<HttpClient> StartAsync()
    {
        var builder = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureLogging(l => l.AddProvider(_logs));
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.AllowAnonymousAdmin();
                TestMarker.Declare(qd);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e =>
                {
                    e.MapControllers();
                    e.MapGet("/api/test/sync", (HttpContext _) => { throw new InvalidOperationException(Secret); });
                    e.MapGet("/api/test/async", async () => { await Task.Yield(); throw new InvalidOperationException(Secret); });
                    e.MapGet("/api/test/bad-request", (HttpContext _) => { throw new BadHttpRequestException("nope", 400); });
                    e.MapGet("/boom", async () => { await Task.Yield(); throw new InvalidOperationException(Secret); });
                });
            });
        });
        var host = await builder.StartAsyncOrDispose();
        _hosts.Add(host);
        return host.GetTestClient();
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string accept)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        return request;
    }

    [Theory]
    [InlineData("/api/test/sync")]
    [InlineData("/api/test/async")]
    public async Task AnUnexpectedError_AnswersJsonWithNoMessageAndNoStack_AndTheDetailIsLoggedOnce(string path)
    {
        var client = await StartAsync();
        var res = await client.SendAsync(Request(HttpMethod.Get, path, "text/html,application/json"));
        var text = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
        Assert.Contains("application/json", res.Content.Headers.ContentType!.ToString());
        Assert.Equal("""{"error":"Internal server error","code":"internal"}""", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain(" at ", text);
        var lines = _logs.Lines.Where(l => l.Contains(Secret, StringComparison.Ordinal)).ToList();
        var line = Assert.Single(lines);
        Assert.Contains("request failed", line);
        Assert.Contains("InvalidOperationException: " + Secret, line);
    }

    [Fact]
    public async Task AnErrorThatCarriesA4xxStatus_IsNotTakenOver_TheHostAnswersItWithItsOwnStatus()
    {
        // Kestrel answers a BadHttpRequestException with its status; the test server hands it to the caller. Either way the server's 500 answer is not used
        var client = await StartAsync();
        var thrown = await Assert.ThrowsAsync<BadHttpRequestException>(() => client.GetAsync("/api/test/bad-request"));
        Assert.Equal(400, thrown.StatusCode);
        Assert.Empty(_logs.Lines.Where(l => l.Contains("request failed", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AFailureOutsideApi_ForABrowser_GetsTheServers500Page_NeverTheDetail()
    {
        var client = await StartAsync();
        var res = await client.SendAsync(Request(HttpMethod.Get, "/boom", "text/html,application/xhtml+xml"));
        var text = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.InternalServerError, res.StatusCode);
        Assert.Contains("Something went wrong", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.Single(_logs.Lines.Where(l => l.Contains(Secret, StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task AnUnknownPathUnderApi_Answers404Json_NotTheHtmlPage(string method)
    {
        var client = await StartAsync();
        var res = await client.SendAsync(Request(new HttpMethod(method), "/api/v1/qd/nope", "text/html"));
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("json", res.Content.Headers.ContentType!.ToString());
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(("Not found", "not_found"), (body.GetProperty("error").GetString(), body.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task AnUnknownPathUnderWs_Answers404Json_AndAPathOutsideApiKeepsTheHtmlPage()
    {
        var client = await StartAsync();
        var ws = await client.SendAsync(Request(HttpMethod.Get, "/ws/nope", "text/html"));
        Assert.Equal(HttpStatusCode.NotFound, ws.StatusCode);
        Assert.Equal("""{"error":"Not found","code":"not_found"}""", await ws.Content.ReadAsStringAsync());
        var page = await client.SendAsync(Request(HttpMethod.Get, "/nope", "text/html"));
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
        Assert.Contains("html", page.Content.Headers.ContentType!.ToString());
    }

    private sealed class LogCapture : ILoggerProvider
    {
        private readonly List<string> _lines = [];
        public IReadOnlyList<string> Lines { get { lock (_lines) return [.. _lines]; } }
        public ILogger CreateLogger(string categoryName) => new Capture(this);
        public void Dispose() { }

        private sealed class Capture(LogCapture owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var line = formatter(state, exception) + (exception == null ? "" : " " + exception);
                lock (owner._lines) owner._lines.Add(line);
            }
        }
    }
}
