using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Audit.Extensions;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Site.EfCore;
using Qodalis.Server.Security;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The stores the site tests run on (as the Node tests' <c>STORES</c>): memory and SQLite through EF Core.</summary>
public enum SiteStoreKind
{
    Memory,
    Sqlite,
    /// <summary>A real PostgreSQL, MySQL or SQL Server: only through <see cref="SiteTestHost.RealStores"/>, set by the real-database test project.</summary>
    Postgres,
    MySql,
    SqlServer,
}

/// <summary>Makes a throwaway database of a real engine for a test host (set by <c>Qodalis.Server.Tests.RealDatabases</c>; the main test project has no provider).</summary>
public interface ISiteRealStores
{
    /// <summary>Whether the engine is configured (its connection variable is set).</summary>
    bool Available(SiteStoreKind kind);

    /// <summary>A new, empty database: how to point the site store at it and how to drop it.</summary>
    Task<(Action<DbContextOptionsBuilder> Use, Func<Task> Drop)> NewAsync(SiteStoreKind kind);
}

/// <summary>Records the notifications the site plugin raises.</summary>
public sealed class RecordingNotifications : IQdNotifications
{
    public ConcurrentQueue<QdNotificationInput> Inputs { get; } = new();

    public QdNotification Notify(QdNotificationInput input)
    {
        Inputs.Enqueue(input);
        return new QdNotification { Id = input.Key, Key = input.Key, Kind = input.Kind, Severity = input.Severity, Title = input.Title, Message = input.Message, CreatedAt = "", UpdatedAt = "" };
    }

    public bool Resolve(string key) => true;
    public int ResolveMissing(string prefix, IEnumerable<string> keep) => 0;
    public QdNotification? Get(string key) => null;
}

/// <summary>
/// An <see cref="ISiteStore"/> that passes every call to the real store, counts it and may run a hook first (the .NET counterpart of the Node
/// tests' <c>store.commitPublish = ...</c> and <c>vi.spyOn(store, 'routingTable')</c>). Method names are the interface's (<c>CommitPublishAsync</c>).
/// </summary>
public class SiteStoreSpy : DispatchProxy
{
    private ISiteStore _inner = null!;

    public ConcurrentDictionary<string, int> Calls { get; } = new();

    /// <summary>A hook that runs (and is awaited) before the call of that method, once when <c>Once</c>.</summary>
    public ConcurrentDictionary<string, Func<object?[], Task>> Before { get; } = new();

    public static (ISiteStore Store, SiteStoreSpy Spy) Wrap(ISiteStore inner)
    {
        var proxy = Create<ISiteStore, SiteStoreSpy>();
        var spy = (SiteStoreSpy)(object)proxy;
        spy._inner = inner;
        return (proxy, spy);
    }

    public int CallsOf(string method) => Calls.GetValueOrDefault(method);

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var name = method!.Name;
        Calls.AddOrUpdate(name, 1, (_, n) => n + 1);
        Func<Task>? before = null;
        if (Before.TryGetValue(name, out var hook)) before = () => hook(args ?? []);
        object? Call()
        {
            try { return method.Invoke(_inner, args); }
            catch (TargetInvocationException ex) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException!).Throw(); throw; }
        }
        if (before == null) return Call();
        if (method.ReturnType == typeof(Task)) return Chain(before, () => (Task)Call()!);
        var result = method.ReturnType.GetGenericArguments()[0];
        return typeof(SiteStoreSpy).GetMethod(nameof(ChainOf), BindingFlags.NonPublic | BindingFlags.Static)!.MakeGenericMethod(result).Invoke(null, [before, new Func<object?>(Call)]);
    }

    private static async Task Chain(Func<Task> before, Func<Task> call)
    {
        await before();
        await call();
    }

    private static async Task<T> ChainOf<T>(Func<Task> before, Func<object?> call)
    {
        await before();
        return await (Task<T>)call()!;
    }
}

/// <summary>Sends the tests' requests for <c>http://localhost/...</c> to the real listener, keeping the path as written and the <c>Host</c> header as the test sets it; no redirect is followed.</summary>
internal sealed class KestrelAddress(Uri target) : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false })
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { IsAbsoluteUri: true } uri)
        {
            request.Headers.Host ??= uri.Authority;
            request.RequestUri = new UriBuilder(uri) { Host = target.Host, Port = target.Port }.Uri;
        }
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>The site plugin on a test server: the admin API, the public routes and the served site, over HTTP, on the in-memory or the SQLite store.</summary>
public sealed class SiteTestHost : IAsyncDisposable
{
    public const string Admin = "/api/v1/qd/site";
    public const string Public = "/api/qd/site/public";

    /// <summary>A 1x1 transparent PNG.</summary>
    public static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==");

    public const string Csp = SiteServing.Csp;

    /// <summary>The hook of the real-database test project; null in the main test project.</summary>
    public static ISiteRealStores? RealStores { get; set; }

    public static bool IsReal(SiteStoreKind kind) => kind is SiteStoreKind.Postgres or SiteStoreKind.MySql or SiteStoreKind.SqlServer;

    private readonly List<string> _cleanup;
    private Func<Task>? _dropDatabase;

    private SiteTestHost(IHost host, ManualTimeProvider time, RecordingNotifications notes, SiteStoreSpy? spy, List<string> cleanup)
    {
        Host = host;
        // a real Kestrel listener has an address; the test server answers in memory
        Client = host.Services.GetService<Microsoft.AspNetCore.Hosting.Server.IServer>()?.Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()?.Addresses.FirstOrDefault() is { } address
            ? new HttpClient(new KestrelAddress(new Uri(address))) { BaseAddress = new Uri("http://localhost"), Timeout = TimeSpan.FromMinutes(2) }
            : host.GetTestClient();
        Time = time;
        Notes = notes;
        Spy = spy;
        _cleanup = cleanup;
    }

    public IHost Host { get; }
    public HttpClient Client { get; }
    public ManualTimeProvider Time { get; }
    public RecordingNotifications Notes { get; }
    public SiteStoreSpy? Spy { get; }
    /// <summary>The SQLite file of the site store (null on the in-memory store): a test may write into it as an older release would have left it.</summary>
    public string? DbFile { get; private init; }
    /// <summary>The service; the owners the block pack tests register as are named as the host's own (the loader is wired and none of them is a plugin it loaded).</summary>
    public SiteService Service
    {
        get
        {
            return Host.Services.GetRequiredService<SiteService>();
        }
    }
    /// <summary>The file service of the server (the one the routes use): files are put in and read back through it.</summary>
    public Qodalis.Server.FileSystem.FileService Files => Host.Services.GetRequiredService<Qodalis.Server.FileSystem.FileService>();

    /// <summary>Writes straight into the storage, as someone editing the disk or the bucket would: the usage hooks of the API do not run.</summary>
    public async Task PutFileAsync(string path, byte[] bytes)
    {
        await Task.Delay(4); // the etag of a storage may be size + modified time
        var parent = path[..path.LastIndexOf('/')];
        if (parent.Length > 0) await Files.Provider.MkdirAsync(parent, true);
        await Files.Provider.UploadFileAsync(path, bytes);
    }

    public Task DropFileAsync(string path) => Files.Provider.RemoveAsync(path);
    public IAuditStore Audit => Host.Services.GetRequiredService<IAuditStore>();

    /// <summary>The audit events recorded so far, newest first.</summary>
    public async Task<List<string>> AuditEventsAsync() => (await Audit.GetEntriesAsync(new AuditQueryOptions { Limit = 1000 })).Select(e => e.Event).ToList();

    public static async Task<SiteTestHost> StartAsync(
        Action<SiteOptions>? options = null,
        Action<QdBuilder>? qd = null,
        SiteStoreKind store = SiteStoreKind.Memory,
        bool spyOnStore = false,
        Action<IApplicationBuilder>? beforeRouting = null,
        Action<IApplicationBuilder>? afterRouting = null,
        string? persistDir = null,
        bool kestrel = false,
        bool files = true,
        Qodalis.Server.Plugin.FileSystem.IFileStorageProvider? storage = null,
        Action<Qodalis.Server.Plugin.FileSystem.FileSystemOptions>? fileSystem = null,
        Action<SiteStoreSpy>? spySetup = null,
        Action<QdBuilder>? afterSite = null)
    {
        var time = new ManualTimeProvider();
        var notes = new RecordingNotifications();
        var cleanup = new List<string>();
        var spyHolder = new SiteStoreSpy?[1];
        Action<DbContextOptionsBuilder>? useReal = null;
        Func<Task>? dropReal = null;
        if (IsReal(store))
        {
            if (RealStores == null || !RealStores.Available(store)) throw new InvalidOperationException($"No real database for {store}: run it from Qodalis.Server.Tests.RealDatabases with its variable set");
            (useReal, dropReal) = await RealStores.NewAsync(store);
        }
        // persistDir: the database and the uploads live in a folder of the test, which keeps them (a restart finds them)
        var dbFile = persistDir != null ? Path.Combine(persistDir, "site.db") : Path.Combine(Path.GetTempPath(), $"qd-site-test-{Guid.NewGuid():N}.db");
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            if (kestrel) web.UseKestrel().UseUrls("http://127.0.0.1:0");
            else web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(time);
                services.AddControllers().AddQd(c =>
                {
                    c.ConfigureNotifications(n => n.Persist = false);
                    c.AddAudit();
                    foreach (var h in new[] { "demo.example.com", "a.example.com", "b.example.com", "c.example.com" }) c.ServerOptions.AllowedHosts.Add(h);
                    // the media of a site are files of Files: the filesystem plugin (in memory unless a storage is given) is always there, except where a test leaves it out
                    if (files) c.AddFileSystem(o =>
                    {
                        if (storage != null) o.Provider = storage;
                        fileSystem?.Invoke(o);
                    });
                    qd?.Invoke(c);
                    if (useReal != null) c.AddSiteEfCore(useReal);
                    else if (store == SiteStoreKind.Sqlite)
                    {
                        if (persistDir == null) cleanup.Add(dbFile);
                        c.AddSiteEfCore(o => o.UseSqlite($"Data Source={dbFile}"));
                    }
                    c.AddSite(o =>
                    {
                        // the ten embedded themes are installed at every start of a real server; a test installs the ones it needs
                        o.BundledThemes = [];
                        options?.Invoke(o);
                    });
                    afterSite?.Invoke(c);
                    if (spyOnStore)
                    {
                        var descriptor = c.Services.Last(d => d.ServiceType == typeof(ISiteStore));
                        c.Services.Remove(descriptor);
                        c.Services.AddSingleton<ISiteStore>(sp =>
                        {
                            ISiteStore inner = descriptor.ImplementationInstance as ISiteStore
                                ?? (descriptor.ImplementationFactory != null ? (ISiteStore)descriptor.ImplementationFactory(sp) : (ISiteStore)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!));
                            var wrapped = SiteStoreSpy.Wrap(inner);
                            spySetup?.Invoke(wrapped.Spy);
                            spyHolder[0] = wrapped.Spy;
                            return wrapped.Store;
                        });
                    }
                });
                services.RemoveAll<IQdNotifications>();
                services.AddSingleton<IQdNotifications>(notes);
            });
            web.Configure(app =>
            {
                app.UseWebSockets();
                // the test server has no remote address: a real client has one (the form rate limit counts by it)
                app.Use((context, next) =>
                {
                    context.Connection.RemoteIpAddress ??= context.Request.Headers.TryGetValue("X-Test-Ip", out var ip) && System.Net.IPAddress.TryParse(ip, out var parsed) ? parsed : System.Net.IPAddress.Loopback;
                    return next();
                });
                beforeRouting?.Invoke(app);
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
                afterRouting?.Invoke(app);
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        // the spy exists once the service was built
        // the owners the block pack tests register as are named as the host's own once, here: a test reads Service from many tasks at once and the set is not a concurrent collection
        var siteService = host.Services.GetRequiredService<SiteService>();
        foreach (var owner in new[] { "shop", "shopa", "shopb", "shopc", "harbor", "lumen", "other", "weather", "shop-a", "shop-extra", "someone-else" }) siteService.Blocks.HostOwners.Add(owner);
        return new SiteTestHost(host, time, notes, spyHolder[0], cleanup) { DbFile = store == SiteStoreKind.Sqlite ? dbFile : null, _dropDatabase = dropReal };
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
        SqliteConnection.ClearAllPools();
        if (_dropDatabase != null) await _dropDatabase();
        foreach (var path in _cleanup)
        {
            try
            {
                if (Directory.Exists(path)) Directory.Delete(path, true);
                else if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException)
            {
                // a temp file
            }
        }
    }

    public async Task<(HttpStatusCode Status, JsonNode? Body)> JsonAsync(HttpMethod method, string path, object? body = null, string? user = null)
    {
        var request = new HttpRequestMessage(method, path);
        SiteApi.Identify(request, user);
        if (body != null) request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        var response = await Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 || response.Content.Headers.ContentType?.MediaType != "application/json" ? null : JsonNode.Parse(text));
    }

    public Task<(HttpStatusCode Status, JsonNode? Body)> GetAsync(string path, string? user = null) => JsonAsync(HttpMethod.Get, path, null, user);
    public Task<(HttpStatusCode Status, JsonNode? Body)> PostAsync(string path, object? body = null, string? user = null) => JsonAsync(HttpMethod.Post, path, body ?? new { }, user);

    /// <summary>A GET of an absolute URI (so a path such as <c>//evil.com/</c> is not read as a host) with an optional Host header.</summary>
    public Task<HttpResponseMessage> RawGetAsync(string pathAndQuery, string? host = null, HttpMethod? method = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, new Uri("http://localhost" + pathAndQuery));
        if (host != null) request.Headers.Host = host;
        configure?.Invoke(request);
        return Client.SendAsync(request);
    }

    public async Task<JsonNode> CreateSiteAsync(string name, string prefix, string[]? hosts = null)
    {
        var (status, site) = await PostAsync($"{Admin}/sites", new { name, pathPrefix = prefix, hosts = hosts ?? [] });
        Assert.Equal(HttpStatusCode.Created, status);
        return site!;
    }

    public async Task<JsonNode> CreatePageAsync(string siteId, string title, string? slug = null)
    {
        var (status, page) = await PostAsync($"{Admin}/sites/{siteId}/pages", new { title, slug });
        Assert.Equal(HttpStatusCode.Created, status);
        return page!;
    }

    /// <summary>Publishes pages the way a client does: the bundle, a hand-made build of it, then <c>POST /versions</c> (201).</summary>
    public async Task<JsonNode> PublishAsync(string siteId, IEnumerable<string> pageIds, Func<string, string>? html = null, IEnumerable<object>? extraFiles = null)
    {
        var ids = pageIds.ToArray();
        var (bundleStatus, made) = await PostAsync($"{Admin}/sites/{siteId}/bundle", new { publish = ids });
        Assert.Equal(HttpStatusCode.OK, bundleStatus);
        var files = new List<object>();
        var routes = new List<object>();
        foreach (var page in made!["bundle"]!["pages"]!.AsArray())
        {
            var path = page!["path"]!.GetValue<string>();
            files.Add(new { path, contentType = "text/html", content = (html ?? (p => $"<!doctype html><html><head><title>{p}</title></head><body><h1>{p}</h1></body></html>"))(path) });
            routes.Add(new { pageId = page["id"]!.GetValue<string>(), path });
        }
        files.Add(new { path = "/404", contentType = "text/html", content = "<!doctype html><html><body>Page not found</body></html>", status = 404 });
        files.Add(new { path = "/assets/site.css", contentType = "text/css", content = "body{margin:0}" });
        if (extraFiles != null) files.AddRange(extraFiles);
        var (status, version) = await PostAsync($"{Admin}/sites/{siteId}/versions", new { stamp = made["stamp"]!.GetValue<string>(), publish = ids, files, routes });
        Assert.Equal(HttpStatusCode.Created, status);
        return version!;
    }
}

/// <summary>An answer of the site API: the status, the JSON body (when there is one), the text and the response itself for its headers.</summary>
public sealed class Res
{
    public Res(HttpResponseMessage response, byte[] bytes)
    {
        Response = response;
        Bytes = bytes;
        Text = Encoding.UTF8.GetString(bytes);
        if (bytes.Length > 0 && response.Content.Headers.ContentType?.MediaType == "application/json")
        {
            try { Body = JsonNode.Parse(Text); }
            catch (JsonException) { /* not JSON */ }
        }
    }

    public HttpResponseMessage Response { get; }
    public byte[] Bytes { get; }
    public string Text { get; }
    public JsonNode? Body { get; }
    public int Status => (int)Response.StatusCode;
    public string? Code => Body?["code"]?.GetValue<string>();
    public string? Field => Body?["field"]?.GetValue<string>();
    public JsonNode this[string key] => Body![key]!;
    public JsonArray Items => Body!["items"]!.AsArray();
    public string Id => Body!["id"]!.GetValue<string>();

    /// <summary>The first value of a response or content header, null when there is none.</summary>
    public string? Header(string name) =>
        Response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values)
        : Response.Content.Headers.TryGetValues(name, out var content) ? string.Join(", ", content)
        : null;

    public string? Location => Response.Headers.Location?.OriginalString;

    /// <summary>The status, code and field in one value, for one assertion that shows all three on failure.</summary>
    public (int, string?, string?) Error => (Status, Code, Field);

    /// <summary>The expected value of <see cref="Error"/>.</summary>
    public static (int, string?, string?) Err(int status, string? code, string? field = null) => (status, code, field);
}

/// <summary>The helpers of the site tests (the Node tests' <c>api(h)</c>, <c>publish</c>, <c>upload</c>, <c>doc</c>), on a <see cref="SiteTestHost"/>.</summary>
public sealed class SiteApi
{
    public SiteApi(SiteTestHost host) => Host = host;

    public SiteTestHost Host { get; }

    public static string Id(JsonNode node, string name = "id") => node[name]!.GetValue<string>();

    // ---------------------------------------------------------------- requests

    public async Task<Res> SendAsync(HttpMethod method, string url, object? body = null, string? user = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(method, new Uri("http://localhost" + url));
        Identify(request, user);
        if (body != null) request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        configure?.Invoke(request);
        var response = await Host.Client.SendAsync(request);
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    public Task<Res> Get(string path, string? user = null) => SendAsync(HttpMethod.Get, SiteTestHost.Admin + path, null, user);
    public Task<Res> Post(string path, object? body = null, string? user = null) => SendAsync(HttpMethod.Post, SiteTestHost.Admin + path, body ?? "{}", user);
    public Task<Res> Put(string path, object body, string? user = null) => SendAsync(HttpMethod.Put, SiteTestHost.Admin + path, body, user);
    public Task<Res> Patch(string path, object body, string? user = null) => SendAsync(HttpMethod.Patch, SiteTestHost.Admin + path, body, user);
    public Task<Res> Delete(string path, string? user = null) => SendAsync(HttpMethod.Delete, SiteTestHost.Admin + path, null, user);

    /// <summary>A GET of any path (a served page, an upload), optionally on a host and with more headers.</summary>
    public async Task<Res> Fetch(string pathAndQuery, string? host = null, HttpMethod? method = null, Action<HttpRequestMessage>? configure = null)
    {
        var response = await Host.RawGetAsync(pathAndQuery, host, method, configure);
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>A visitor's form post (<c>application/x-www-form-urlencoded</c>); <paramref name="accept"/> <c>application/json</c> asks for the JSON answer.</summary>
    public async Task<Res> PostForm(string formId, Dictionary<string, string> fields, string? accept = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{SiteTestHost.Public}/forms/{formId}") { Content = new FormUrlEncodedContent(fields) };
        if (accept != null) request.Headers.TryAddWithoutValidation("Accept", accept);
        var response = await Host.Client.SendAsync(request);
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>Any request with a content (a multipart body without a file, say), as the signed-out caller.</summary>
    public async Task<Res> SendRaw(HttpMethod method, string url, HttpContent content)
    {
        var response = await Host.Client.SendAsync(new HttpRequestMessage(method, url) { Content = content });
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>A visitor's form post with one more request header (a forwarded address).</summary>
    public async Task<Res> PostFormWithHeader(string formId, Dictionary<string, string> fields, string header, string value)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{SiteTestHost.Public}/forms/{formId}") { Content = new FormUrlEncodedContent(fields) };
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        request.Headers.TryAddWithoutValidation(header, value);
        var response = await Host.Client.SendAsync(request);
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>A visitor's post of a JSON object, answered as JSON.</summary>
    public async Task<Res> PostJsonBody(string formId, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{SiteTestHost.Public}/forms/{formId}") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        var response = await Host.Client.SendAsync(request);
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    public Task<Res> PostFormJson(string formId, Dictionary<string, string> fields) => PostForm(formId, fields, "application/json");

    /// <summary>A multipart upload of <paramref name="bytes"/> (field <c>file</c>) with the other fields (default: an alt text).</summary>
    public async Task<Res> Upload(string siteId, byte[] bytes, string fileName = "pic.png", Dictionary<string, string>? fields = null, string? user = null, string contentType = "application/octet-stream")
    {
        var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(file, "file", fileName);
        foreach (var (key, value) in fields ?? new Dictionary<string, string> { ["alt"] = "A picture" }) content.Add(new StringContent(value), key);
        var request = new HttpRequestMessage(HttpMethod.Post, $"{SiteTestHost.Admin}/sites/{siteId}/media") { Content = content };
        Identify(request, user);
        var response = await Host.Client.SendAsync(request);
        return new Res(response, await response.Content.ReadAsByteArrayAsync());
    }

    /// <summary>A caller: <c>Bearer token</c> signs in with a users-plugin token, anything else is the <c>X-Test-User</c> header (<c>name;permission,permission</c>).</summary>
    internal static void Identify(HttpRequestMessage request, string? user)
    {
        if (user == null) return;
        if (user.StartsWith("Bearer ", StringComparison.Ordinal)) request.Headers.TryAddWithoutValidation("Authorization", user);
        else request.Headers.Add("X-Test-User", user);
    }

    // ---------------------------------------------------------------- objects

    /// <summary>Creates a site (201): a name <c>Demo</c> at <c>/demo</c> unless the body says otherwise.</summary>
    public async Task<JsonNode> Site(string? json = null)
    {
        var body = JsonNode.Parse(json ?? "{}")!.AsObject();
        if (!body.ContainsKey("name")) body["name"] = "Demo";
        if (!body.ContainsKey("pathPrefix")) body["pathPrefix"] = "/demo";
        var res = await Post("/sites", body);
        if (res.Status != 201) throw new InvalidOperationException($"create site: {res.Status} {res.Text}");
        return res.Body!;
    }

    /// <summary>Creates a page (201): a title <c>Page</c> unless the body says otherwise.</summary>
    public async Task<JsonNode> Page(string siteId, string? json = null)
    {
        var body = JsonNode.Parse(json ?? "{}")!.AsObject();
        if (!body.ContainsKey("title")) body["title"] = "Page";
        var res = await Post($"/sites/{siteId}/pages", body);
        if (res.Status != 201) throw new InvalidOperationException($"create page: {res.Status} {res.Text}");
        return res.Body!;
    }

    /// <summary>A page document with rich text blocks (<c>id</c>, <c>body</c>), as JSON text.</summary>
    public static string Doc(params (string Id, string Body)[] blocks) =>
        new JsonObject
        {
            ["version"] = 1,
            ["blocks"] = new JsonArray(blocks.Select(b => (JsonNode)new JsonObject { ["id"] = b.Id, ["type"] = "richText", ["settings"] = new JsonObject { ["body"] = b.Body } }).ToArray()),
        }.ToJsonString();

    public static string ImageBlock(string id, string mediaId) => new JsonObject { ["id"] = id, ["type"] = "image", ["settings"] = new JsonObject { ["image"] = mediaId } }.ToJsonString();
    public static string FormBlock(string id, string formId) => new JsonObject { ["id"] = id, ["type"] = "form", ["settings"] = new JsonObject { ["form"] = formId } }.ToJsonString();

    /// <summary>A document made of blocks given as JSON text.</summary>
    public static string DocOf(params string[] blocks) => $$"""{ "version": 1, "blocks": [{{string.Join(",", blocks)}}] }""";

    public static string Json(params string[] list) => "[" + string.Join(",", list.Select(s => JsonSerializer.Serialize(s))) + "]";

    public async Task<JsonNode> Form(string siteId, string? extra = null, string name = "F")
    {
        var res = await Post($"/sites/{siteId}/forms", JsonNode.Parse($$"""{ "name": "{{name}}", "fields": [{ "name": "a", "label": "A", "type": "text" }] }""")!.AsObject().MergeWith(extra));
        if (res.Status != 201) throw new InvalidOperationException($"create form: {res.Status} {res.Text}");
        return res.Body!;
    }

    // ---------------------------------------------------------------- publishing

    private static string HtmlEncode(string text) => System.Net.WebUtility.HtmlEncode(text);

    private static string Rendered(JsonNode? blocks)
    {
        var text = new StringBuilder();
        void Visit(JsonNode? list)
        {
            if (list is not JsonArray array) return;
            foreach (var block in array)
            {
                if (block?["settings"]?["body"] is JsonValue body && body.TryGetValue<string>(out var s)) text.Append("<p>").Append(HtmlEncode(s)).Append("</p>");
                Visit(block?["children"]);
            }
        }
        Visit(blocks);
        return text.ToString();
    }

    /// <summary>
    /// The files of a build of <paramref name="bundle"/> as a client would send them, hand-made (this server never renders): one HTML file per page (its rich text
    /// bodies as paragraphs, the stylesheet linked), <c>/404</c> with status 404 titled <c>Page not found · site title</c>, the stylesheet, <c>robots.txt</c> and <c>sitemap.xml</c>.
    /// </summary>
    public static (JsonArray Files, JsonArray Routes) Build(JsonNode bundle)
    {
        var site = bundle["site"]!;
        var basePath = site["basePath"]?.GetValue<string>() ?? "";
        var title = site["title"]?.GetValue<string>() ?? "";
        var css = $"{basePath}/assets/site.css";
        string Page(string pageTitle, string body) => $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><title>{HtmlEncode(pageTitle)}</title><link rel=\"stylesheet\" href=\"{css}\"></head><body>{body}</body></html>";
        var files = new JsonArray();
        var routes = new JsonArray();
        foreach (var page in bundle["pages"]!.AsArray())
        {
            var path = page!["path"]!.GetValue<string>();
            var pageTitle = path == "/" ? title : $"{page["title"]!.GetValue<string>()} · {title}";
            files.Add(new JsonObject { ["path"] = path, ["contentType"] = "text/html", ["content"] = Page(pageTitle, $"<h1>{HtmlEncode(page["title"]!.GetValue<string>())}</h1>{Rendered(page["document"]?["blocks"])}") });
            routes.Add(new JsonObject { ["pageId"] = page["id"]!.GetValue<string>(), ["path"] = path });
        }
        files.Add(new JsonObject { ["path"] = "/404", ["contentType"] = "text/html", ["status"] = 404, ["content"] = Page($"Page not found · {title}", "<h1>Page not found</h1>") });
        files.Add(new JsonObject { ["path"] = "/assets/site.css", ["contentType"] = "text/css", ["content"] = "body{margin:0}" });
        var indexable = site["indexable"]?.GetValue<bool>() ?? true;
        files.Add(new JsonObject { ["path"] = "/robots.txt", ["contentType"] = "text/plain", ["content"] = indexable ? "User-agent: *\nAllow: /\n" : "User-agent: *\nDisallow: /\n" });
        files.Add(new JsonObject { ["path"] = "/sitemap.xml", ["contentType"] = "application/xml", ["content"] = "<?xml version=\"1.0\"?><urlset/>" });
        return (files, routes);
    }

    /// <summary>The bundle of a publish: <c>{ bundle, stamp }</c> (200).</summary>
    public async Task<JsonNode> BundleOf(string siteId, string[]? publish = null, string[]? unpublish = null, string? user = null)
    {
        var res = await Post($"/sites/{siteId}/bundle", new { publish = publish ?? [], unpublish = unpublish ?? [] }, user);
        if (res.Status != 200) throw new InvalidOperationException($"bundle: {res.Status} {res.Text}");
        return res.Body!;
    }

    /// <summary>The answer of <c>POST /versions</c> for a hand-made build (the client path of publishing).</summary>
    public async Task<Res> TryPublish(string siteId, string[]? publish = null, string[]? unpublish = null, string? note = null, Action<JsonArray, JsonArray>? change = null, string? user = null)
    {
        var made = await BundleOf(siteId, publish, unpublish, user);
        var (files, routes) = Build(made["bundle"]!);
        change?.Invoke(files, routes);
        var body = new JsonObject
        {
            ["stamp"] = made["stamp"]!.GetValue<string>(),
            ["publish"] = new JsonArray((publish ?? []).Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
            ["unpublish"] = new JsonArray((unpublish ?? []).Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
            ["files"] = files,
            ["routes"] = routes,
        };
        if (note != null) body["note"] = note;
        return await Post($"/sites/{siteId}/versions", body, user);
    }

    /// <summary>Publishes: the Node tests' <c>publish(a, siteId, pages, unpublish)</c>, by the bundle and a hand-made build (201).</summary>
    public async Task<JsonNode> Publish(string siteId, string[]? publish = null, string[]? unpublish = null, string? note = null, string? user = null)
    {
        var res = await TryPublish(siteId, publish, unpublish, note, null, user);
        if (res.Status != 201) throw new InvalidOperationException($"publish: {res.Status} {res.Text}");
        return res.Body!;
    }

    public static string[] Ids(params JsonNode?[] nodes) => nodes.Select(n => n!.GetValue<string>()).ToArray();
}

/// <summary>JSON helpers of the site tests.</summary>
public static class SiteJson
{
    /// <summary>Asserts that <paramref name="actual"/> holds what <paramref name="expectedJson"/> says (see <see cref="Holds"/>), showing both on failure.</summary>
    public static void AssertHolds(this JsonNode? actual, string expectedJson) => Assert.True(actual.Holds(expectedJson), $"expected to hold {expectedJson}\nactual {actual?.ToJsonString()}");

    /// <summary>Adds the keys of <paramref name="json"/> (an object as text) to <paramref name="target"/>, replacing the ones it has.</summary>
    public static JsonObject MergeWith(this JsonObject target, string? json)
    {
        if (json == null) return target;
        var extra = JsonNode.Parse(json)!.AsObject();
        foreach (var key in extra.Select(p => p.Key).ToList())
        {
            var value = extra[key];
            extra.Remove(key);
            target[key] = value;
        }
        return target;
    }

    public static string[] SortedKeys(this JsonNode node) => node.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal).ToArray();

    public static string[] Strings(this JsonNode? node) => node!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

    public static bool Same(this JsonNode? actual, string expectedJson) => JsonNode.DeepEquals(actual, JsonNode.Parse(expectedJson));

    /// <summary>Whether <paramref name="actual"/> holds everything <paramref name="expectedJson"/> says (the Node tests' <c>toMatchObject</c>): objects by the expected keys, arrays element by element, the rest equal.</summary>
    public static bool Holds(this JsonNode? actual, string expectedJson) => Holds(actual, JsonNode.Parse(expectedJson));

    private static bool Holds(JsonNode? actual, JsonNode? expected)
    {
        switch (expected)
        {
            case JsonObject o:
                return actual is JsonObject a && o.All(p => a.ContainsKey(p.Key) && Holds(a[p.Key], p.Value));
            case JsonArray e:
                return actual is JsonArray b && b.Count == e.Count && e.Select((x, i) => Holds(b[i], x)).All(x => x);
            default:
                return JsonNode.DeepEquals(actual, expected);
        }
    }
}

/// <summary>The base of the store-parameterized site tests: a host per test on <paramref name="kind"/>, disposed after it.</summary>
public abstract class SiteTestBase(SiteStoreKind kind) : IAsyncLifetime
{
    protected SiteTestHost H { get; private set; } = null!;
    protected SiteApi A { get; private set; } = null!;
    protected SiteStoreKind Kind => kind;

    protected async Task<SiteApi> Start(Action<SiteOptions>? options = null, Action<QdBuilder>? qd = null, bool spy = false, Action<IApplicationBuilder>? beforeRouting = null, Action<IApplicationBuilder>? afterRouting = null, string? persistDir = null, bool kestrel = false, bool files = true, Qodalis.Server.Plugin.FileSystem.IFileStorageProvider? storage = null, Action<SiteStoreSpy>? spySetup = null, Action<QdBuilder>? afterSite = null)
    {
        if (RealEngine) Skip.If(SiteTestHost.RealStores?.Available(kind) != true, $"the connection variable of {kind} is not set");
        H = await SiteTestHost.StartAsync(options, qd, kind, spy, beforeRouting, afterRouting, persistDir, kestrel, files, storage, spySetup: spySetup, afterSite: afterSite);
        return A = new SiteApi(H);
    }

    /// <summary>Whether the host runs on a real PostgreSQL, MySQL or SQL Server.</summary>
    protected bool RealEngine => SiteTestHost.IsReal(kind);

    public Task InitializeAsync() => Task.CompletedTask;

    public virtual async Task DisposeAsync()
    {
        if (H != null) await H.DisposeAsync();
    }
}
