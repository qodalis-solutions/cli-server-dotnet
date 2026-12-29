using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>An answer of the flows API: the status, the JSON body (null when there is none) and the headers.</summary>
internal sealed record FlowsReply(HttpStatusCode Status, JsonNode? Body, HttpResponseHeaders Headers)
{
    public int Code => (int)Status;

    public JsonNode? this[string name] => Body?[name];
}

/// <summary>
/// The flows plugin on a test server (<c>qd.AddFlows</c>) with the real clock and a quick worker; the caller is given by the
/// <c>X-Test-User: name;perm,perm</c> header (none: no sign-in, so the system).
/// </summary>
internal sealed class FlowsApiHost : IAsyncDisposable
{
    public const string Api = "/api/v1/qd/flows";
    public static readonly string[] All = ["flows:read", "flows:edit", "flows:publish", "flows:run", "flows:tasks", "flows:admin"];

    public static readonly string Hello = """
        {"schema":1,"nodes":[
          {"id":"trigger","type":"trigger.manual","config":{}},
          {"id":"set","type":"control.set","config":{"values":{"text":"Hello, {{ coalesce(trigger.input.name, 'world') }}!"}}},
          {"id":"done","type":"control.end","config":{"output":{"greeting":"{{ vars.text }}"}}}],
         "edges":[{"id":"e1","from":"trigger","to":"set","port":"out"},{"id":"e2","from":"set","to":"done","port":"out"}]}
        """;

    public static readonly string Failing = """
        {"schema":1,"nodes":[{"id":"trigger","type":"trigger.manual","config":{}},{"id":"bad","type":"control.fail","config":{"message":"no"}}],
         "edges":[{"id":"e1","from":"trigger","to":"bad","port":"out"}]}
        """;

    private FlowsApiHost(IHost host)
    {
        Host = host;
        Client = host.GetTestClient();
    }

    public IHost Host { get; }
    public HttpClient Client { get; }
    public T Service<T>() where T : notnull => Host.Services.GetRequiredService<T>();

    public static async Task<FlowsApiHost> StartAsync(Action<QdFlowsBuilder>? flows = null, Action<QdBuilder>? qd = null)
    {
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services => services.AddControllers().AddQd(c =>
            {
                qd?.Invoke(c);
                c.AddFlows(f =>
                {
                    f.WorkerIntervalMs = 20;
                    flows?.Invoke(f);
                });
            }));
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.Use(async (context, next) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-User", out var user) && user.ToString() is { Length: > 0 } text)
                    {
                        var parts = text.Split(';');
                        var permissions = parts.Length > 1 ? parts[1].Split(',', StringSplitOptions.RemoveEmptyEntries) : [];
                        context.SetQdPrincipal(new QdPrincipal(parts[0], parts[0], permissions));
                    }
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        return new FlowsApiHost(host);
    }

    /// <summary>A header value for a signed-in test caller.</summary>
    public static string User(string name, params string[] permissions) => $"{name};{string.Join(',', permissions)}";

    public async Task<FlowsReply> SendAsync(HttpMethod method, string path, string? who = null, string? body = null, string? ifNoneMatch = null, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(method, $"{Api}{path}");
        if (who != null) request.Headers.Add("X-Test-User", who);
        if (ifNoneMatch != null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, contentType);
        var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? json = null;
        if (text.Length > 0 && response.Content.Headers.ContentType?.MediaType == "application/json") json = JsonNode.Parse(text);
        return new FlowsReply(response.StatusCode, json, response.Headers);
    }

    public Task<FlowsReply> Get(string path, string? who = null) => SendAsync(HttpMethod.Get, path, who);
    public Task<FlowsReply> Post(string path, string? body = null, string? who = null) => SendAsync(HttpMethod.Post, path, who, body);
    public Task<FlowsReply> Put(string path, string body, string? who = null) => SendAsync(HttpMethod.Put, path, who, body);
    public Task<FlowsReply> Delete(string path, string? who = null) => SendAsync(HttpMethod.Delete, path, who);

    /// <summary>Creates a flow (and publishes it); answers its id.</summary>
    public async Task<string> MakeAsync(string name, string? definition = null, bool publish = false)
    {
        var made = await Post("", $$"""{"name":"{{name}}","definition":{{definition ?? Hello}}}""");
        Assert.Equal(201, made.Code);
        var id = made["id"]!.GetValue<string>();
        if (publish) Assert.Equal(200, (await Post($"/{id}/publish")).Code);
        return id;
    }

    /// <summary>Waits until a run is finished and answers it.</summary>
    public async Task<JsonNode> FinishedAsync(string runId, string? who = null)
    {
        for (var i = 0; i < 200; i++)
        {
            var run = (await Get($"/runs/{runId}", who)).Body!;
            if (run["status"]!.GetValue<string>() is "completed" or "failed" or "cancelled" or "timed_out") return run;
            await Task.Delay(25);
        }
        throw new TimeoutException("the run did not finish");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
    }
}
