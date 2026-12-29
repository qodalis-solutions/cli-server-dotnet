using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Actions;

namespace Qodalis.Server.Tests;

/// <summary>The shared HTTP action against a local server (loopback allowed only through <c>AllowPrivate</c>), and its refusals.</summary>
public sealed class ActionsHttpTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private string _base = null!;
    private (string Method, string Path, Dictionary<string, string> Headers, string Body)? _seen;

    private static readonly HttpActionDeps Local = new() { AllowPrivate = true };

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.Run(async ctx =>
        {
            using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
            _seen = (ctx.Request.Method, ctx.Request.Path + ctx.Request.QueryString,
                ctx.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase), await reader.ReadToEndAsync());
            switch (ctx.Request.Path.Value)
            {
                case "/json":
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.Headers["X-Custom-Header"] = "Yes";
                    await ctx.Response.WriteAsync("""{"a":1}""");
                    break;
                case "/text":
                    ctx.Response.ContentType = "text/plain";
                    await ctx.Response.WriteAsync("plain words");
                    break;
                case "/badjson":
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("{not json");
                    break;
                case "/redirect":
                    ctx.Response.StatusCode = 302;
                    ctx.Response.Headers.Location = "/json";
                    break;
                case "/big":
                    ctx.Response.ContentType = "text/plain";
                    await ctx.Response.WriteAsync(new string('x', 300 * 1024));
                    break;
                case "/exact":
                    ctx.Response.ContentType = "text/plain";
                    await ctx.Response.WriteAsync(new string('y', 256 * 1024));
                    break;
                case "/missing":
                    ctx.Response.StatusCode = 404;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync("""{"error":"nope"}""");
                    break;
                case "/hang":
                    await Task.Delay(Timeout.Infinite, ctx.RequestAborted);
                    break;
                default:
                    await ctx.Response.WriteAsync("ok");
                    break;
            }
        });
        await _app.StartAsync();
        _base = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static async Task<QdActionException> Fails(Task task) =>
        await Assert.ThrowsAsync<QdActionException>(() => task);

    [Fact]
    public async Task Get_IsTheDefaultMethod_AndAnEmptyBodyIsNotSent()
    {
        var res = await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/plain" });
        Assert.Equal(200, res.Status);
        Assert.Equal(("GET", "/plain", ""), (_seen!.Value.Method, _seen.Value.Path, _seen.Value.Body));
    }

    [Fact]
    public async Task ANullBody_SendsNoBodyAndNoContentType()
    {
        await HttpAction.RunAsync(Local, new HttpActionInput { Method = "POST", Url = $"{_base}/x", Body = null });
        Assert.Equal(("POST", ""), (_seen!.Value.Method, _seen.Value.Body));
        Assert.False(_seen.Value.Headers.ContainsKey("Content-Type"));
        await HttpAction.RunAsync(Local, new HttpActionInput { Method = "POST", Url = $"{_base}/x", Body = JsonValue.Create(0) });
        Assert.Equal("0", _seen.Value.Body);
    }

    [Fact]
    public async Task AStringBody_IsSentAsIs()
    {
        await HttpAction.RunAsync(Local, new HttpActionInput
        {
            Method = "post", Url = $"{_base}/x", Body = JsonValue.Create("a=1&b=2"),
            Headers = new Dictionary<string, string> { ["Content-Type"] = "application/x-www-form-urlencoded" },
        });
        Assert.Equal(("POST", "a=1&b=2"), (_seen!.Value.Method, _seen.Value.Body));
        Assert.Equal("application/x-www-form-urlencoded", _seen.Value.Headers["Content-Type"]);
    }

    [Fact]
    public async Task AnObjectBody_IsSentAsJsonWithAContentType()
    {
        await HttpAction.RunAsync(Local, new HttpActionInput { Method = "POST", Url = $"{_base}/x", Body = new JsonObject { ["a"] = new JsonArray(1, 2) } });
        Assert.Equal("""{"a":[1,2]}""", _seen!.Value.Body);
        Assert.Equal("application/json", _seen.Value.Headers["Content-Type"]);
    }

    [Fact]
    public async Task AHeader_OverridesTheContentType()
    {
        await HttpAction.RunAsync(Local, new HttpActionInput
        {
            Method = "POST", Url = $"{_base}/x", Body = new JsonObject { ["a"] = 1 },
            Headers = new Dictionary<string, string> { ["content-type"] = "application/vnd.api+json" },
        });
        Assert.Equal("application/vnd.api+json", _seen!.Value.Headers["Content-Type"]);
        Assert.Equal("""{"a":1}""", _seen.Value.Body);
    }

    [Fact]
    public async Task SendsTheIdempotencyKeyAsIdempotencyKey()
    {
        await HttpAction.RunAsync(Local, new HttpActionInput { Method = "POST", Url = $"{_base}/x", IdempotencyKey = "run1:node:0" });
        Assert.Equal("run1:node:0", _seen!.Value.Headers["Idempotency-Key"]);
    }

    [Fact]
    public async Task ParsesAJsonAnswer_AndGivesLowerCaseHeaderNames()
    {
        var res = await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/json" });
        Assert.Equal(1, res.Body!["a"]!.GetValue<int>());
        Assert.Equal("Yes", res.Headers["x-custom-header"]);
        Assert.Equal("application/json", res.Headers["content-type"]);
        Assert.All(res.Headers.Keys, k => Assert.Equal(k.ToLowerInvariant(), k));
        Assert.False(res.Truncated);
    }

    [Fact]
    public async Task KeepsANonJsonAnswerAsText_AndAJsonAnswerThatDoesNotParse()
    {
        Assert.Equal("plain words", (await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/text" })).Body!.GetValue<string>());
        Assert.Equal("{not json", (await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/badjson" })).Body!.GetValue<string>());
    }

    [Fact]
    public async Task DoesNotFollowARedirect_The3xxIsTheAnswer_AsAnHttpStatusErrorCarryingIt()
    {
        var err = await Fails(HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/redirect" }));
        Assert.Equal(("http_status", "HTTP 302"), (err.Code, err.Message));
        var output = Assert.IsType<HttpActionResult>(err.Output);
        Assert.Equal((302, "/json"), (output.Status, output.Headers["location"]));
        var ok = await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/redirect", ExpectStatus = ["3xx"] });
        Assert.Equal(302, ok.Status);
    }

    [Fact]
    public async Task ExpectStatus_TakesClassesNumbersAndStrings()
    {
        Assert.Equal(200, (await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/json", ExpectStatus = ["2xx"] })).Status);
        Assert.Equal(200, (await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/json", ExpectStatus = [200] })).Status);
        Assert.Equal(200, (await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/json", ExpectStatus = [JsonValue.Create(200)!] })).Status);
        Assert.Equal(404, (await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/missing", ExpectStatus = ["200", "404"] })).Status);
        var err = await Fails(HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/missing" }));
        Assert.Equal(("http_status", "HTTP 404"), (err.Code, err.Message));
        var output = Assert.IsType<HttpActionResult>(err.Output);
        Assert.Equal((404, "nope"), (output.Status, output.Body!["error"]!.GetValue<string>()));
        await Fails(HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/json", ExpectStatus = [201] }));
    }

    [Fact]
    public async Task TruncatesAnAnswerOver256KB_WithTruncatedTrue_AndNotOneOfExactly256KB()
    {
        var big = await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/big" });
        Assert.True(big.Truncated);
        Assert.Equal(256 * 1024, big.Body!.GetValue<string>().Length);
        var exact = await HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/exact" });
        Assert.False(exact.Truncated);
        Assert.Equal(256 * 1024, exact.Body!.GetValue<string>().Length);
    }

    [Fact]
    public async Task AConnectionThatIsRefused_IsHttpError()
    {
        var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Assert.Equal("http_error", (await Fails(HttpAction.RunAsync(Local, new HttpActionInput { Url = $"http://127.0.0.1:{port}/" }))).Code);
    }

    [Fact]
    public async Task ARequestThatTakesLongerThanTimeoutMs_IsHttpError()
    {
        var err = await Fails(HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/hang", TimeoutMs = 100 }));
        Assert.Equal(("http_error", "the request timed out"), (err.Code, err.Message));
    }

    [Fact]
    public async Task ACancelledToken_IsHttpError()
    {
        using var cts = new CancellationTokenSource(100);
        var err = await Fails(HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/hang" }, cts.Token));
        Assert.Equal(("http_error", "the request was cancelled"), (err.Code, err.Message));
    }

    [Theory]
    [InlineData("http://127.0.0.1:1/")]
    [InlineData("http://localhost:1/")]
    [InlineData("http://10.0.0.5/")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://[::1]/")]
    [InlineData("http://192.168.1.1/")]
    public async Task HttpAction_RefusesAPrivateAddress(string url) =>
        Assert.Equal("http_blocked", (await Fails(HttpAction.RunAsync(new HttpActionDeps(), new HttpActionInput { Url = url }))).Code);

    [Fact]
    public async Task HttpAction_RefusesAHostOutsideAllowedHosts()
    {
        var err = await Fails(HttpAction.RunAsync(Local, new HttpActionInput { Url = $"{_base}/json", AllowedHosts = ["api.example.com"] }));
        Assert.Equal("http_blocked", err.Code);
    }

    [Theory]
    [InlineData("ftp://example.com/x")]
    [InlineData("file:///etc/passwd")]
    [InlineData("gopher://example.com")]
    [InlineData("not a url")]
    public async Task RefusesASchemeThatIsNotHttpOrHttps_AndAUrlThatIsNotValid(string url) =>
        Assert.Equal("http_blocked", (await Fails(HttpAction.RunAsync(new HttpActionDeps(), new HttpActionInput { Url = url }))).Code);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("fine") });
        }
    }

    [Fact]
    public async Task AllowedHosts_ExactHost_AndStarExampleComMatchesSubExampleComButNotExampleCom()
    {
        Assert.True(HttpAction.HostAllowed("API.example.com", ["api.example.com"]));
        Assert.True(HttpAction.HostAllowed("sub.example.com", ["*.example.com"]));
        Assert.True(HttpAction.HostAllowed("a.b.example.com", ["*.example.com"]));
        Assert.False(HttpAction.HostAllowed("example.com", ["*.example.com"]));
        Assert.False(HttpAction.HostAllowed("notexample.com", ["*.example.com"]));
        Assert.False(HttpAction.HostAllowed("example.com.evil.io", ["*.example.com"]));
        var handler = new RecordingHandler();
        var deps = new HttpActionDeps { Handler = handler };
        var allow = new[] { "*.example.com" };
        await HttpAction.RunAsync(deps, new HttpActionInput { Url = "https://sub.example.com/x", AllowedHosts = allow });
        var err = await Fails(HttpAction.RunAsync(deps, new HttpActionInput { Url = "https://example.com/x", AllowedHosts = allow }));
        Assert.Equal("http_blocked", err.Code);
        Assert.Equal(["https://sub.example.com/x"], handler.Calls);
    }
}
