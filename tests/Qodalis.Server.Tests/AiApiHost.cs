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
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Testing;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Tests;

/// <summary>How the server of an API test is protected: by the users plugin, by the users plugin that protects nothing, or not at all.</summary>
internal enum AiServerMode
{
    Protected,
    Unprotected,
    Open,
}

internal sealed class AiHostOptions
{
    public AiServerMode Mode { get; init; } = AiServerMode.Protected;
    public IEnumerable<AiScriptStep>? Script { get; init; }
    public JsonObject? Settings { get; init; }
    public IEnumerable<AiModelInfo>? Models { get; init; }
    public bool AllowAnonymousAdmin { get; init; } = true;
    public bool Kestrel { get; init; }
    public int CommentMs { get; init; } = 5000;
    public int PollMs { get; init; } = 20;
    public int? ShutdownGraceMs { get; init; }
    public int? ForceMs { get; init; }
    public Func<DateTimeOffset>? Now { get; init; }
    public bool NoProvider { get; init; }

    /// <summary>Leaves the tool service (<c>IQdTools</c>) out; Open mode only.</summary>
    public bool NoTools { get; init; }
}

/// <summary>One call a fake tool received on an API test server.</summary>
internal sealed record AiApiToolCall(string Tool, bool HasCaller, QdToolOrigin? Origin);

/// <summary>A response of the API: the status, the text and its JSON.</summary>
internal sealed record AiRes(HttpStatusCode Status, string Text)
{
    public int Code => (int)Status;
    public JsonNode? Json => string.IsNullOrEmpty(Text) ? null : JsonNode.Parse(Text);
    public JsonObject Body => (JsonObject)Json!;
    public string Error => Body["error"]!.GetValue<string>();
}

/// <summary>An open event stream: the events and the comments it carries, in order.</summary>
internal sealed class AiSse(HttpResponseMessage response, StreamReader reader) : IAsyncDisposable
{
    public sealed record Item(string? Event, string? Id, JsonNode? Data, string? Comment);

    public HttpStatusCode Status => response.StatusCode;
    public string? ContentType => response.Content.Headers.ContentType?.ToString();

    /// <summary>The next block (an event or a comment); null at the end of the stream or when nothing came in <paramref name="timeoutMs"/>.</summary>
    public async Task<Item?> NextAsync(int timeoutMs = 5000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        string? ev = null, id = null, data = null, comment = null;
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(cts.Token);
                if (line is null) return null;
                if (line.Length == 0)
                {
                    if (ev is null && comment is null) continue;
                    return new Item(ev, id, data is null ? null : JsonNode.Parse(data), comment);
                }
                if (line.StartsWith(':')) comment = line[1..].Trim();
                else if (line.StartsWith("event: ", StringComparison.Ordinal)) ev = line[7..];
                else if (line.StartsWith("id: ", StringComparison.Ordinal)) id = line[4..];
                else if (line.StartsWith("data: ", StringComparison.Ordinal)) data = line[6..];
            }
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>The next event, comments skipped.</summary>
    public async Task<Item?> EventAsync(int timeoutMs = 5000)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < until)
        {
            var item = await NextAsync((int)Math.Max(1, until - Environment.TickCount64));
            if (item is null || item.Event is not null) return item;
        }
        return null;
    }

    public ValueTask DisposeAsync()
    {
        reader.Dispose();
        response.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>The API of the assistant on a test server: the three modes of protection, five accounts, the scripted provider and fake tools.</summary>
internal sealed class AiApiHost : IAsyncDisposable
{
    public const string Api = "/api/v1/qd/ai";
    public const string SecretValue = "sk-test-0123456789-secret";
    public const string Audited = "t_audited";

    private readonly List<IDisposable> _owned = [];
    private readonly Dictionary<string, string> _tokens = [];
    private readonly Dictionary<string, string> _ids = [];
    private UsersTestHost? _users;
    private IHost? _open;

    public IHost Host { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;
    public AiService Service => Host.Services.GetRequiredService<AiService>();
    public IAiStore Store => Service.Store;
    public AiScriptedProvider Provider { get; private set; } = null!;
    public ConcurrentQueue<AiApiToolCall> Calls { get; } = [];
    public TaskCompletionSource SlowStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public AiServerMode Mode { get; private init; }
    public IAuditStore Audit => Host.Services.GetRequiredService<IAuditStore>();

    public static JsonObject Caps(Action<JsonObject>? change = null)
    {
        var caps = new JsonObject
        {
            ["tools"] = true, ["parallelTools"] = true, ["streaming"] = true, ["images"] = false, ["files"] = false, ["reasoning"] = false, ["structuredOutput"] = false, ["promptCaching"] = false,
            ["contextWindow"] = 100000, ["maxOutput"] = 4000,
        };
        change?.Invoke(caps);
        return caps;
    }

    public static JsonArray ManualModels(JsonObject caps) => new(new JsonObject { ["id"] = "test-model", ["capabilities"] = caps, ["listed"] = "manual" });

    private static JsonObject Props(params (string Name, string Type)[] p) => new(p.Select(x => KeyValuePair.Create(x.Name, (JsonNode?)McpSchema.Property(x.Type))));

    private static string Q(JsonObject a, string key) => a[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private McpToolDefinition Def(string name, JsonObject properties, string[] required, Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> call, McpToolAnnotations? annotations = null,
        Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolPreview>>? preview = null) => new()
    {
        Name = name, Description = $"tool {name}", InputSchema = McpSchema.Object(properties, required), Annotations = annotations, PreviewAsync = preview,
        CallAsync = async (args, context, ct) =>
        {
            Calls.Enqueue(new AiApiToolCall(name, context.Principal is not null, QdToolOriginScope.Current));
            return await call(args, context, ct);
        },
    };

    private List<McpToolDefinition> Tools()
    {
        var read = new McpToolAnnotations { ReadOnlyHint = true };
        return
        [
            Def("t_read", Props(("q", "string")), [], (a, _, _) => Task.FromResult(McpToolResult.Ok($"read:{Q(a, "q")}")), read),
            Def("t_change", Props(("v", "string")), ["v"], (a, _, _) => Task.FromResult(McpToolResult.Ok($"changed:{Q(a, "v")}")),
                preview: (a, _, _) => Task.FromResult(new QdToolPreview([new TextOutput { Value = $"Will set {Q(a, "v")}" }]))),
            Def("t_delete", Props(("id", "string")), ["id"], (a, _, _) => Task.FromResult(McpToolResult.Ok($"deleted:{Q(a, "id")}")), new McpToolAnnotations { DestructiveHint = true }),
            Def("t_secret", Props(), [], (_, _, _) => Task.FromResult(McpToolResult.Ok($"the key is {SecretValue}")), read),
            Def("t_slow", Props(), [], async (_, _, ct) =>
            {
                SlowStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                return McpToolResult.Ok("never");
            }, read),
            Def(Audited, Props(("v", "string")), ["v"], async (a, ctx, _) =>
            {
                // a tool that writes its own audit entry: while the assistant runs it, the entry says so
                await ctx.Services.GetRequiredService<IAuditStore>().LogAsync(new AuditEntry { Event = Audited, Username = "tool", Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
                return McpToolResult.Ok($"audited:{Q(a, "v")}");
            }),
        ];
    }

    public static async Task<AiApiHost> StartAsync(AiHostOptions? options = null)
    {
        options ??= new AiHostOptions();
        var h = new AiApiHost { Mode = options.Mode };
        h.Provider = new AiScriptedProvider(options.Script);
        var settings = new JsonObject
        {
            ["connection"] = "main", ["model"] = "test-model", ["tools"] = new JsonArray("t_*", "config_*", "server_info"),
        };
        if (options.Models is { } models) settings["models"] = new JsonArray([.. models.Select(m => (JsonNode?)AiJson.ToObject(m))]);
        foreach (var (key, value) in options.Settings ?? []) settings[key] = value?.DeepClone();
        void ConfigureQd(QdBuilder qd)
        {
            if (options.Mode == AiServerMode.Open && options.AllowAnonymousAdmin) qd.AllowAnonymousAdmin();
            if (options.Mode == AiServerMode.Unprotected && options.AllowAnonymousAdmin) qd.AllowAnonymousAdmin();
            qd.AddAudit();
            qd.AddConnection("main", "ai-test", "ai");
            qd.AddAi(o =>
            {
                o.Stream.CommentMs = options.CommentMs;
                o.Stream.PollMs = options.PollMs;
                o.ShutdownGraceMs = options.ShutdownGraceMs;
                o.ForceMs = options.ForceMs;
                o.Now = options.Now;
                o.RetryDelayMs = (_, _) => 0;
            }, settings);
            qd.Services.AddMcpToolProvider(new FakeToolProvider("fake", [.. h.Tools()]));
        }
        if (options.Mode == AiServerMode.Open)
        {
            h._open = await new HostBuilder().ConfigureWebHost(web =>
            {
                if (options.Kestrel) web.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
                else web.UseTestServer();
                web.ConfigureServices(s =>
                {
                    s.AddControllers().AddQd(ConfigureQd);
                    if (options.NoTools) Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.RemoveAll<Qodalis.Server.Tools.IQdTools>(s);
                });
                web.Configure(app =>
                {
                    app.UseWebSockets();
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapControllers());
                    app.UseQd();
                });
            }).StartAsyncOrDispose();
            h.Host = h._open;
            h.Client = options.Kestrel ? KestrelClient(h.Host) : h.Host.GetTestClient();
        }
        else
        {
            h._users = await UsersTestHost.StartAsync(o => o.ProtectServer = options.Mode == AiServerMode.Protected, configureQd: ConfigureQd, kestrel: options.Kestrel);
            h.Host = h._users.Host;
            h.Client = h._users.Client;
            var root = await h._users.RootTokenAsync();
            await h.AddUserAsync(root, "ann", "ai:use");
            await h.AddUserAsync(root, "dan", "ai:use");
            await h.AddUserAsync(root, "bob", "ai:use", "ai:admin", "ai:audit");
            await h.AddUserAsync(root, "eve", "ai:use", "ai:audit");
            await h.AddUserAsync(root, "cleo", "commands:execute");
            h._tokens["root"] = root;
        }
        if (!options.NoProvider) h.Service.RegisterProvider(h.Provider);
        return h;
    }

    private static HttpClient KestrelClient(IHost host)
    {
        var address = host.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.First();
        return new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(60) };
    }

    private async Task AddUserAsync(string root, string name, params string[] permissions)
    {
        await _users!.CreateGroupAsync(root, $"{name}-group", permissions);
        var user = await _users.CreateUserAsync(root, name, "pass1234", [$"{name}-group"]);
        _ids[name] = user.GetProperty("id").GetString()!;
        _tokens[name] = (await _users.LoginAsync(name, "pass1234")).Token;
    }

    /// <summary>The id of an account (the anonymous administrator's on a server without accounts).</summary>
    public string IdOf(string user) => _ids.GetValueOrDefault(user, "anonymous");

    public HttpRequestMessage Request(HttpMethod method, string user, string path, object? body = null)
    {
        var request = new HttpRequestMessage(method, path.StartsWith("/api/", StringComparison.Ordinal) ? path : Api + path);
        if (_tokens.TryGetValue(user, out var token)) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) request.Content = new StringContent(body as string ?? (body as JsonNode)?.ToJsonString() ?? System.Text.Json.JsonSerializer.Serialize(body, System.Text.Json.JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        return request;
    }

    public async Task<AiRes> SendAsync(HttpMethod method, string user, string path, object? body = null)
    {
        using var response = await Client.SendAsync(Request(method, user, path, body));
        return new AiRes(response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    public Task<AiRes> GetAsync(string user, string path) => SendAsync(HttpMethod.Get, user, path);
    public Task<AiRes> PostAsync(string user, string path, object? body = null) => SendAsync(HttpMethod.Post, user, path, body ?? new JsonObject());
    public Task<AiRes> PatchAsync(string user, string path, object body) => SendAsync(HttpMethod.Patch, user, path, body);
    public Task<AiRes> DeleteAsync(string user, string path) => SendAsync(HttpMethod.Delete, user, path);

    public async Task<AiSse> OpenStreamAsync(string user, string id, string query = "", params (string Name, string Value)[] headers)
    {
        var request = Request(HttpMethod.Get, user, $"/conversations/{id}/events{query}");
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        return new AiSse(response, new StreamReader(await response.Content.ReadAsStreamAsync()));
    }

    /// <summary>A conversation of the account, made over the API; <paramref name="title"/> set keeps the turn from asking the model for one.</summary>
    public async Task<string> ConversationAsync(string user, string? title = "Titled")
    {
        var made = await PostAsync(user, "/conversations", title is null ? new JsonObject() : new JsonObject { ["title"] = title });
        Assert.Equal(201, made.Code);
        return made.Body["id"]!.GetValue<string>();
    }

    /// <summary>Sends a message and waits until the turn is over.</summary>
    public async Task<AiRes> SayAsync(string user, string id, string text, JsonObject? extra = null, bool settle = true)
    {
        var body = new JsonObject { ["text"] = text };
        foreach (var (k, v) in extra ?? []) body[k] = v?.DeepClone();
        var res = await PostAsync(user, $"/conversations/{id}/messages", body);
        if (settle && res.Code == 202) await SettledAsync(id);
        return res;
    }

    public async Task SettledAsync(string id)
    {
        await Service.Runner!.IdleAsync(id).WaitAsync(TimeSpan.FromSeconds(30));
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        if (_users is not null) await _users.DisposeAsync();
        else if (_open is not null)
        {
            await _open.StopAsync();
            _open.Dispose();
        }
        foreach (var o in _owned) o.Dispose();
    }
}
