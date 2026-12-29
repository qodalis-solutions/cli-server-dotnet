using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Jobs.Definitions;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>An answer of the jobs definitions API.</summary>
internal sealed record JobsReply(HttpStatusCode Status, JsonNode? Body, HttpResponseHeaders Headers)
{
    public int Code => (int)Status;

    public JsonNode? this[string name] => Body?[name];
}

/// <summary>The options of a <see cref="JobsHost"/>.</summary>
internal sealed class JobsHostOptions
{
    public bool Flows { get; init; }
    public Action<QdFlowsBuilder>? FlowsConfigure { get; init; }
    public string? DataDir { get; init; }

    /// <summary>The answer of the fake HTTP client (default 200); null with <see cref="RealHttp"/>.</summary>
    public int HttpStatus { get; init; } = 200;

    public bool RealHttp { get; init; }
    public IReadOnlyList<string>? AllowedHosts { get; init; }
    public Action<QdBuilder>? Configure { get; init; }
    public Action<QdJobsOptions>? Jobs { get; init; }
}

/// <summary>
/// A test server with command processors (<c>echo</c>, <c>who</c>, <c>boom</c>, <c>slow</c>, <c>secret</c>), the jobs plugin and optionally the flows plugin, with a fake HTTP client. The
/// caller is given by the <c>X-Test-User: name;perm,perm</c> header (none: no sign-in, so the system). Port of Node's <c>jobs-test-helpers.ts</c>.
/// </summary>
internal sealed class JobsHost : IAsyncDisposable
{
    public const string Api = "/api/v1/qd/jobs/definitions";

    public static readonly string[] Editor = ["jobs:read", "jobs:manage", "jobs:edit", "commands:execute", "http:request"];

    public ConcurrentQueue<string> Ran { get; } = new();
    public ConcurrentQueue<string?> Callers { get; } = new();
    public IHost Host { get; }
    public HttpClient Client { get; }

    private JobsHost(IHost host)
    {
        Host = host;
        Client = host.GetTestClient();
    }

    public T Service<T>() where T : notnull => Host.Services.GetRequiredService<T>();
    public JobDefinitionsService Jobs => Service<JobDefinitionsService>();
    public QdJobScheduler Scheduler => Service<QdJobScheduler>();
    public JobFileSources Sources => Service<JobFileSources>();

    private sealed class FakeHttp(int status, ConcurrentQueue<HttpRequestMessage> seen) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // keep what was sent: the request is disposed after the call
            var copy = new HttpRequestMessage(request.Method, request.RequestUri);
            foreach (var h in request.Headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
            if (request.Content != null) copy.Content = new StringContent(await request.Content.ReadAsStringAsync(cancellationToken));
            seen.Enqueue(copy);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("ok", Encoding.UTF8, "text/plain") };
        }
    }

    public static async Task<JobsHost> StartAsync(JobsHostOptions? options = null)
    {
        options ??= new JobsHostOptions();
        JobsHost? self = null;
        var requests = new ConcurrentQueue<HttpRequestMessage>();
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services => services.AddControllers().AddQd(c =>
            {
                c.AllowAnonymousAdmin();
                c.AddProcessor(new PluginTestProcessor("echo", (cmd, _) => { self!.Ran.Enqueue($"echo {cmd.Value}"); self.Callers.Enqueue(QdCallerScope.Current?.UserId); return Task.FromResult(cmd.Value ?? ""); }) { AcceptsRawInput = true });
                c.AddProcessor(new PluginTestProcessor("who", (_, _) => { self!.Ran.Enqueue("who"); self.Callers.Enqueue(QdCallerScope.Current?.UserId); return Task.FromResult(QdCallerScope.Current?.UserId ?? "nobody"); }));
                c.AddProcessor(new PluginTestProcessor("boom", (_, _) => { self!.Ran.Enqueue("boom"); throw new InvalidOperationException("it broke"); }));
                c.AddProcessor(new PluginTestProcessor("slow", async (_, ct) => { self!.Ran.Enqueue("slow"); await Task.Delay(400, ct); return "slow ok"; }));
                c.AddProcessor(new PluginTestProcessor("secret", (_, _) => { self!.Ran.Enqueue("secret"); return Task.FromResult("the secret"); }) { RequiredPermissions = ["secret:read"] });
                // In memory: the notifications file of the default data directory is shared by every host (and survives a failed run)
                c.ConfigureNotifications(o => o.Persist = false);
                options.Configure?.Invoke(c);
                if (options.Flows) c.AddFlows(f => { f.WorkerIntervalMs = 20; options.FlowsConfigure?.Invoke(f); });
                c.ConfigureJobs(o =>
                {
                    o.DataDir = options.DataDir;
                    o.SourceDebounce = TimeSpan.FromMilliseconds(40);
                    if (options.AllowedHosts != null) o.HttpAllowedHosts = () => options.AllowedHosts;
                    if (!options.RealHttp) o.HttpAction = new HttpActionDeps { Handler = new FakeHttp(options.HttpStatus, requests) };
                    options.Jobs?.Invoke(o);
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
        self = new JobsHost(host);
        self._requests = requests;
        return self;
    }

    private ConcurrentQueue<HttpRequestMessage> _requests = new();

    /// <summary>What the fake HTTP client received.</summary>
    public IReadOnlyList<HttpRequestMessage> Sent => [.. _requests];

    /// <summary>A header value for a signed-in test caller.</summary>
    public static string User(string name, params string[] permissions) => $"{name};{string.Join(',', permissions)}";

    public async Task<JobsReply> SendAsync(HttpMethod method, string path, string? who = null, string? body = null, string? ifNoneMatch = null, string? prefix = null, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(method, $"{prefix ?? Api}{path}");
        if (who != null) request.Headers.Add("X-Test-User", who);
        if (ifNoneMatch != null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, contentType);
        var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        JsonNode? json = null;
        if (text.Length > 0 && response.Content.Headers.ContentType?.MediaType == "application/json") json = JsonNode.Parse(text);
        return new JobsReply(response.StatusCode, json, response.Headers);
    }

    public Task<JobsReply> Get(string path, string? who = null, string? prefix = null) => SendAsync(HttpMethod.Get, path, who, prefix: prefix);
    public Task<JobsReply> Post(string path, object? body = null, string? who = null, string? prefix = null) => SendAsync(HttpMethod.Post, path, who, body == null ? null : body as string ?? System.Text.Json.JsonSerializer.Serialize(body), prefix: prefix);
    public Task<JobsReply> Put(string path, object body, string? who = null) => SendAsync(HttpMethod.Put, path, who, body as string ?? System.Text.Json.JsonSerializer.Serialize(body));
    public Task<JobsReply> Delete(string path, string? who = null) => SendAsync(HttpMethod.Delete, path, who);

    /// <summary>The finished runs of a job (waits until there are <paramref name="count"/>), newest first.</summary>
    public async Task<List<JobExecution>> FinishedAsync(string name, int count = 1)
    {
        var storage = Service<IQdJobStorageProvider>();
        var end = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < end)
        {
            var (items, _) = await storage.GetExecutionsAsync($"def:{name}", 50);
            var done = items.Where(e => e.Status != JobExecutionStatus.Running).ToList();
            if (done.Count >= count) return done;
            await Task.Delay(15);
        }
        throw new TimeoutException($"the runs of {name} did not finish");
    }

    /// <summary>Waits until the job released its run slot. A run is saved as finished a moment before its slot is free, and an event or trigger in between is skipped (the Skip policy), so wait for the slot before the next one.</summary>
    public Task IdleAsync(string name) => Scheduler.WhenIdleAsync($"def:{name}").WaitAsync(TimeSpan.FromSeconds(30));

    public async Task<int> RunCountAsync(string name) => (await Service<IQdJobStorageProvider>().GetExecutionsAsync($"def:{name}", 50)).Total;

    public static async Task<T> WaitAsync<T>(Func<T?> read, int ms = 30000) where T : class
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (true)
        {
            if (read() is { } value) return value;
            if (DateTime.UtcNow > end) throw new TimeoutException("timed out waiting");
            await Task.Delay(15);
        }
    }

    public static async Task WaitAsync(Func<bool> condition, int ms = 30000)
    {
        var end = DateTime.UtcNow.AddMilliseconds(ms);
        while (!condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("timed out waiting");
            await Task.Delay(15);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
    }
}
