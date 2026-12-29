using System.Net;
using System.Text;
using System.Text.Json;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>A fact that runs only when its environment variable holds a connection (the data explorer integration tests, as in the Node server).</summary>
public sealed class DxRealFactAttribute : FactAttribute
{
    public DxRealFactAttribute(string environmentVariable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(environmentVariable))) Skip = $"set {environmentVariable} to run this against a real database";
    }
}

/// <summary>One HTTP answer of the data explorer routes.</summary>
public sealed record DxResponse(HttpStatusCode Status, JsonElement Body, HttpResponseMessage Raw, byte[] Bytes)
{
    /// <summary>The first result set of an <c>/execute</c> answer (the first of <c>results</c>, else the answer itself).</summary>
    public JsonElement FirstSet => Body.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array && results.GetArrayLength() > 0 ? results[0] : Body;

    /// <summary>The body of a download as text.</summary>
    public string Text => Encoding.UTF8.GetString(Bytes);

    public int StatusCode => (int)Status;
}

/// <summary>
/// The data explorer against a real database, through the routes (the port of Node's <c>dx-real-helpers.ts</c>): an in-process server
/// on a random port with four sources over the same database: <c>ro</c> (read-only), <c>rw</c> (writable), <c>restricted</c> (read-only,
/// allowed objects and a masked column) and <c>short</c> (writable, a 500 ms timeout).
/// </summary>
public sealed class RealExplorer : IAsyncDisposable
{
    public const string De = "/api/qd/data-explorer";
    private static int _counter;

    private readonly UsersTestHost _host;
    private readonly string _token;

    private RealExplorer(UsersTestHost host, string token)
    {
        _host = host;
        _token = token;
    }

    /// <summary>Options the sources of one test server are built from.</summary>
    public sealed class Setup
    {
        public required Func<IDataExplorerProvider> Make { get; init; }
        public DataExplorerLanguage Language { get; init; } = DataExplorerLanguage.Sql;
        public DataExplorerDialect? Dialect { get; init; }
        public Action<DataExplorerProviderOptions> Restricted { get; init; } = _ => { };
        public Action<DataExplorerProviderOptions>? Common { get; init; }
    }

    public static async Task<RealExplorer> StartAsync(Setup setup)
    {
        void Base(DataExplorerProviderOptions o, string name, Action<DataExplorerProviderOptions>? extra)
        {
            o.Name = name;
            o.Description = $"{name} source";
            o.Language = setup.Language;
            o.Dialect = setup.Dialect;
            o.DefaultOutputFormat = DataExplorerOutputFormat.Json;
            o.Timeout = 20000;
            o.MaxRows = 1000;
            setup.Common?.Invoke(o);
            extra?.Invoke(o);
        }
        var host = await UsersTestHost.StartAsync(kestrel: true, configureQd: qd =>
        {
            qd.AddDataExplorerProvider(setup.Make(), o => Base(o, "ro", null));
            qd.AddDataExplorerProvider(setup.Make(), o => Base(o, "rw", x => x.ReadOnly = false));
            qd.AddDataExplorerProvider(setup.Make(), o => Base(o, "restricted", setup.Restricted));
            qd.AddDataExplorerProvider(setup.Make(), o => Base(o, "short", x => { x.ReadOnly = false; x.Timeout = 500; }));
        });
        return new RealExplorer(host, await host.RootTokenAsync());
    }

    /// <summary>A server with the given sources only (for a test that needs a source of its own, such as a restricted database account).</summary>
    public static async Task<RealExplorer> StartWithAsync(DataExplorerLanguage language, DataExplorerDialect? dialect, params (IDataExplorerProvider Provider, string Name, Action<DataExplorerProviderOptions>? Configure)[] sources)
    {
        var host = await UsersTestHost.StartAsync(kestrel: true, configureQd: qd =>
        {
            foreach (var (provider, name, configure) in sources)
            {
                qd.AddDataExplorerProvider(provider, o =>
                {
                    o.Name = name;
                    o.Description = $"{name} source";
                    o.Language = language;
                    o.Dialect = dialect;
                    o.DefaultOutputFormat = DataExplorerOutputFormat.Json;
                    o.Timeout = 20000;
                    o.MaxRows = 1000;
                    configure?.Invoke(o);
                });
            }
        });
        return new RealExplorer(host, await host.RootTokenAsync());
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<DxResponse> SendAsync(HttpMethod method, string url, object? body)
    {
        var request = new HttpRequestMessage(method, De + url);
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
        if (body != null) request.Content = new StringContent(body as string ?? JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json");
        var response = await _host.Client.SendAsync(request);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        JsonElement json = default;
        if (bytes.Length > 0 && (response.Content.Headers.ContentType?.MediaType ?? "").Contains("json"))
        {
            try { json = JsonSerializer.Deserialize<JsonElement>(bytes); } catch (JsonException) { }
        }
        return new DxResponse(response.StatusCode, json, response, bytes);
    }

    public Task<DxResponse> Get(string url) => SendAsync(HttpMethod.Get, url, null);

    public Task<DxResponse> Post(string url, object body) => SendAsync(HttpMethod.Post, url, body);

    /// <summary>A download (<c>POST /export</c>): the body is kept as bytes.</summary>
    public Task<DxResponse> Download(object body) => SendAsync(HttpMethod.Post, "/export", body);

    /// <summary><c>POST /execute</c>.</summary>
    /// <remarks>
    /// A write is asked about first (the server always asks) and runs with the token of that answer, as a person who agrees does. A
    /// test that wants the question itself passes <paramref name="confirmWrites"/> <c>true</c> and no <paramref name="confirmed"/>: it
    /// gets the first answer. The flags <c>confirmed</c> and <c>confirmWrites</c> are not sent: the server ignores them.
    /// </remarks>
    public async Task<DxResponse> Run(string source, string query, object? parameters = null, string? requestId = null, bool? confirmWrites = null, bool? confirmed = null, object? statement = null)
    {
        var body = new Dictionary<string, object?> { ["source"] = source, ["query"] = query };
        if (parameters != null) body["parameters"] = parameters;
        if (requestId != null) body["requestId"] = requestId;
        if (statement != null) body["statement"] = statement;
        var agree = confirmed == true || (confirmed == null && confirmWrites != true);
        if (agree)
        {
            var preview = await Post("/execute", body);
            // A read, or a source that does not ask, has answered already
            if (preview.Body.ValueKind == JsonValueKind.Object && preview.Body.TryGetProperty("errorCode", out var code) && code.GetString() == "confirmation_required"
                && preview.Body.GetProperty("confirmation").TryGetProperty("token", out var token))
            {
                body["confirmationToken"] = token.GetString();
            }
            else
            {
                return preview;
            }
        }
        return await Post("/execute", body);
    }

    /// <summary>A fresh request id.</summary>
    public static string Rid(string prefix = "it") => $"{prefix}-{Environment.ProcessId}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Interlocked.Increment(ref _counter)}";

    /// <summary>Turns <c>scheme://user:password@host:port/database</c> into the parts a driver's connection string needs.</summary>
    public static (string Host, int Port, string User, string Password, string Database) ParseUrl(string url)
    {
        var uri = new Uri(url);
        var user = uri.UserInfo.Split(':', 2);
        return (uri.Host, uri.Port, Uri.UnescapeDataString(user[0]), user.Length > 1 ? Uri.UnescapeDataString(user[1]) : string.Empty, uri.AbsolutePath.Trim('/'));
    }

    /// <summary>The environment variable's value, or <c>null</c>.</summary>
    public static string? Env(string name) => Environment.GetEnvironmentVariable(name);

    /// <summary>Polls <paramref name="condition"/> every 100 ms, up to <paramref name="attempts"/> times.</summary>
    public static async Task<bool> UntilAsync(Func<Task<bool>> condition, int attempts = 40)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (await condition()) return true;
            await Task.Delay(100);
        }
        return await condition();
    }

    /// <summary>The names of the items of a JSON array.</summary>
    public static List<string?> NamesOf(JsonElement items) => items.EnumerateArray().Select(i => i.GetProperty("name").GetString()).ToList();
}
