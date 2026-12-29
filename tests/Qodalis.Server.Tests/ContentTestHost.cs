using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Plugin.Content.EfCore;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;
using Microsoft.Data.Sqlite;

namespace Qodalis.Server.Tests;

/// <summary>A feed server that never touches the network: URL → recorded answer.</summary>
public sealed class FakeFeedHandler : HttpMessageHandler
{
    public sealed record Answer(HttpStatusCode Status, string Body, string ContentType = "application/xml", string? Location = null);

    // The content plugin's background loop can fetch while the test reads and sets up answers
    public System.Collections.Concurrent.ConcurrentDictionary<string, Answer> Answers { get; } = [];
    private readonly List<HttpRequestMessage> _requests = [];

    /// <summary>A snapshot of the requests made so far.</summary>
    public IReadOnlyList<HttpRequestMessage> Requests
    {
        get { lock (_requests) return _requests.ToArray(); }
    }

    public void ClearRequests() { lock (_requests) _requests.Clear(); }

    public static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "content-fixtures", name));

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_requests) _requests.Add(request);
        var url = request.RequestUri!.ToString();
        if (!Answers.TryGetValue(url, out var answer)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        var response = new HttpResponseMessage(answer.Status) { Content = new StringContent(answer.Body, Encoding.UTF8, answer.ContentType) };
        if (answer.Location != null) response.Headers.Location = new Uri(answer.Location);
        return Task.FromResult(response);
    }
}

/// <summary>
/// The content plugin on a test server: a clock the test moves, a feed handler with recorded feeds, the in-memory or an SQLite
/// store, the audit log, and a caller given by the <c>X-Test-User: name;perm,perm</c> header (no header: an unprotected server).
/// </summary>
public sealed class ContentTestHost : IAsyncDisposable
{
    public const string Admin = "/api/v1/qd/content";
    public const string Public = "/api/qd/content/public";
    public const string RssUrl = "https://bank.example.com/news/rss.xml";
    public const string AtomUrl = "https://blog.example.org/atom.xml";

    public static readonly DateTimeOffset Start = new(2026, 12, 14, 10, 0, 0, TimeSpan.Zero);

    private readonly string? _dbPath;

    private ContentTestHost(IHost host, ManualTimeProvider time, FakeFeedHandler feeds, string? dbPath)
    {
        Host = host;
        Client = host.GetTestClient();
        Time = time;
        Feeds = feeds;
        _dbPath = dbPath;
    }

    public IHost Host { get; }
    public HttpClient Client { get; }
    public ManualTimeProvider Time { get; }
    public FakeFeedHandler Feeds { get; }
    public ContentService Content => Host.Services.GetRequiredService<ContentService>();
    public IContentStore Store => Host.Services.GetRequiredService<IContentStore>();

    public static async Task<ContentTestHost> StartAsync(bool sqlite = false, Action<ContentOptions>? options = null, Action<QdBuilder>? qd = null,
        bool jobs = false, bool audit = true)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(Start);
        var feeds = new FakeFeedHandler();
        feeds.Answers[RssUrl] = new(HttpStatusCode.OK, FakeFeedHandler.Fixture("rates.rss.xml"), "application/rss+xml");
        feeds.Answers[AtomUrl] = new(HttpStatusCode.OK, FakeFeedHandler.Fixture("blog.atom.xml"), "application/atom+xml");
        var dbPath = sqlite ? Path.Combine(Path.GetTempPath(), $"qd-content-{Guid.NewGuid():N}.db") : null;

        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddControllers().AddJsonOptions(j => j.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull).AddQd(c =>
                {
                    c.Services.AddSingleton<TimeProvider>(time);
                    // the notifications file would otherwise live in the test output folder and fill up across runs (500 items, all with the fake clock's time)
                    c.ConfigureNotifications(n => n.Persist = false);
                    if (audit) c.AddAudit();
                    if (jobs) c.ConfigureJobs(_ => { });
                    qd?.Invoke(c);
                    c.AddContent(o =>
                    {
                        o.FeedHandler = () => feeds;
                        // names resolve to a public address; an IP literal or a redirect to a private one is refused by the real check
                        o.HostResolver = (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse("93.184.216.34") });
                        o.PublicBaseUrl("https://example.com/blog");
                        options?.Invoke(o);
                    });
                    if (sqlite) c.AddContentEfCore(db => db.UseSqlite($"Data Source={dbPath}"));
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
        return new ContentTestHost(host, time, feeds, dbPath);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
        if (_dbPath != null)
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

    // ---------------------------------------------------------------- requests

    public static string All => "content:read,content:write,content:publish,content:sources,comments:moderate,content:admin";

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, string? user = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (user != null) request.Headers.Add("X-Test-User", user);
        if (body != null)
            request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        configure?.Invoke(request);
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

    /// <summary>Creates an article through the admin API (201) and returns it.</summary>
    public async Task<JsonElement> CreateAsync(object body, string? user = null)
    {
        var (status, article) = await PostAsync($"{Admin}/articles", body, user);
        Assert.Equal(HttpStatusCode.Created, status);
        return article;
    }

    /// <summary>Creates a published article (the clock's now is its publication time).</summary>
    public Task<JsonElement> PublishedAsync(string title, object? more = null)
    {
        var body = new Dictionary<string, object?> { ["title"] = title, ["status"] = "published" };
        if (more != null) foreach (var p in more.GetType().GetProperties()) body[p.Name] = p.GetValue(more);
        return CreateAsync(body);
    }

    public static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;
}
