using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Messaging.EfCore;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>A scripted provider: each send takes the next outcome (null: success), and every message is recorded.</summary>
public sealed class FakeProvider(string id, params string[] channels) : IQdMessageProvider
{
    public Queue<Exception?> Outcomes { get; } = [];
    public List<OutboundMessage> Sent { get; } = [];
    public string Status { get; set; } = MessageStatuses.Sent;
    public Func<ProviderWebhookRequest, IReadOnlyList<ProviderWebhookEvent>>? Webhook { get; set; }

    public string Id => id;
    public string Type => "fake";
    public IReadOnlyList<string> Channels { get; } = channels.Length == 0 ? [MessageChannels.Email] : channels;
    public bool HasWebhook => Webhook != null;

    /// <summary>Whether the provider takes attachments (<see cref="IQdMessageProvider.SupportsAttachments"/>).</summary>
    public bool Attachments { get; set; }
    public bool SupportsAttachments => Attachments;

    public Task<ProviderSendResult> SendAsync(OutboundMessage message, CancellationToken ct = default)
    {
        Sent.Add(message);
        if (Outcomes.Count > 0 && Outcomes.Dequeue() is { } error) throw error;
        return Task.FromResult(new ProviderSendResult($"{id}-{Sent.Count}", Status));
    }

    public IReadOnlyList<ProviderWebhookEvent> ParseWebhook(ProviderWebhookRequest request) => Webhook!(request);
}

/// <summary>An HTTP handler that records requests and answers from a function (recorded responses; never the network).</summary>
public sealed class RecordingHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, string? Body)> Calls { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Calls) Calls.Add((request, body));
        return respond(request, body);
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json, Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        configure?.Invoke(response);
        return response;
    }
}

/// <summary>
/// The messaging plugin on a test server: a clock the test moves (<c>Tick</c> runs the worker by hand), scripted providers, a recording HTTP
/// handler, the in-memory or an SQLite store, the audit log, and a caller given by the <c>X-Test-User: name;perm,perm</c> header.
/// </summary>
public sealed class MessagingTestHost : IAsyncDisposable
{
    public const string Admin = "/api/v1/qd/messaging";
    public const string Public = "/api/qd/messaging";
    public static readonly DateTimeOffset Start = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);
    public const string All = "messaging:send,messaging:read,messaging:manage,messaging:admin";

    private readonly string? _dbPath;

    private MessagingTestHost(IHost host, ManualTimeProvider time, FakeProvider primary, FakeProvider secondary, string? dbPath)
    {
        Host = host;
        Client = host.GetTestClient();
        Time = time;
        Primary = primary;
        Secondary = secondary;
        _dbPath = dbPath;
    }

    public string? DbPath => _dbPath;
    private bool OwnsDb { get; init; } = true;
    public IHost Host { get; }
    public HttpClient Client { get; }
    public ManualTimeProvider Time { get; }

    /// <summary>The first provider of the email channel (priority 10) and the second (priority 20).</summary>
    public FakeProvider Primary { get; }
    public FakeProvider Secondary { get; }
    public MessagingService Messaging => Host.Services.GetRequiredService<MessagingService>();
    public IMessagingStore Store => Host.Services.GetRequiredService<IMessagingStore>();

    public static async Task<MessagingTestHost> StartAsync(bool sqlite = false, Action<MessagingOptions>? options = null, Action<QdBuilder>? qd = null, bool audit = true, string? sharedDb = null)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(Start);
        var primary = new FakeProvider("primary", MessageChannels.Email, MessageChannels.Push, MessageChannels.Chat);
        var secondary = new FakeProvider("secondary", MessageChannels.Email);
        var dbPath = sqlite ? sharedDb ?? Path.Combine(Path.GetTempPath(), $"qd-messaging-{Guid.NewGuid():N}.db") : null;

        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddControllers().AddJsonOptions(j => j.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull).AddQd(c =>
                {
                    c.Services.AddSingleton<TimeProvider>(time);
                    if (audit) c.AddAudit();
                    qd?.Invoke(c);
                    c.AddMessaging(o =>
                    {
                        o.TickInterval = TimeSpan.Zero;
                        o.Concurrency = 1; // the fake provider numbers its answers in call order: one send at a time keeps them deterministic
                        o.Secret = "test-secret";
                        o.PublicUrl = "https://api.example.com";
                        o.AddProvider(primary, 10);
                        o.AddProvider(secondary, 20);
                        options?.Invoke(o);
                    });
                    if (sqlite) c.AddMessagingEfCore(db => db.UseSqlite($"Data Source={dbPath}"));
                });
            });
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
        return new MessagingTestHost(host, time, primary, secondary, dbPath) { OwnsDb = sharedDb == null };
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
        if (_dbPath != null && OwnsDb)
        {
            SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(_dbPath);
            }
            catch (IOException)
            {
            }
        }
    }

    public Task<int> Tick() => Messaging.TickAsync();

    // ---------------------------------------------------------------- requests

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? user = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (user != null) request.Headers.Add("X-Test-User", user);
        if (body != null) request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        configure?.Invoke(request);
        return Client.SendAsync(request);
    }

    public async Task<(HttpStatusCode Status, JsonElement Body)> JsonAsync(HttpMethod method, string path, object? body = null, string? user = null)
    {
        var response = await SendAsync(method, path, body, user);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 || response.Content.Headers.ContentType?.MediaType != "application/json" ? default : JsonSerializer.Deserialize<JsonElement>(text));
    }

    public Task<(HttpStatusCode Status, JsonElement Body)> GetAsync(string path, string? user = null) => JsonAsync(HttpMethod.Get, path, null, user);
    public Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(string path, object? body = null, string? user = null) => JsonAsync(HttpMethod.Post, path, body ?? new { }, user);
    public Task<(HttpStatusCode Status, JsonElement Body)> PutAsync(string path, object body, string? user = null) => JsonAsync(HttpMethod.Put, path, body, user);

    /// <summary>Sends an email through the API (202) and returns <c>{ id, status }</c>.</summary>
    public async Task<(string Id, string Status)> SendEmailAsync(object? more = null, string to = "ana@example.com")
    {
        var body = new Dictionary<string, object?> { ["channel"] = "email", ["to"] = new[] { to }, ["subject"] = "Hello", ["text"] = "Hi there" };
        if (more != null) foreach (var p in more.GetType().GetProperties()) body[char.ToLowerInvariant(p.Name[0]) + p.Name[1..]] = p.GetValue(more);
        var (status, result) = await PostAsync($"{Admin}/send", body);
        Assert.Equal(HttpStatusCode.Accepted, status);
        return (Str(result, "id"), Str(result, "status"));
    }

    public async Task<JsonElement> MessageAsync(string id, string user = $"admin;{All}")
    {
        var (status, body) = await GetAsync($"{Admin}/messages/{id}", user);
        Assert.Equal(HttpStatusCode.OK, status);
        return body;
    }

    public static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
}
