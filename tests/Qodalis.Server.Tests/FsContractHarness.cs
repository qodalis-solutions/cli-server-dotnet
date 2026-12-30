using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Extensions;
using Qodalis.Server.FileSystem;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugin.FileSystem.EfCore;
using Qodalis.Server.Plugin.FileSystem.Json;
using Qodalis.Server.Plugin.FileSystem.Sqlite;

namespace Qodalis.Server.Tests;

/// <summary>An audit store that only keeps what it was given.</summary>
internal sealed class FsAuditStore : IAuditStore
{
    public List<AuditEntry> Entries { get; } = [];

    public Task LogAsync(AuditEntry entry)
    {
        lock (Entries) Entries.Add(entry);
        return Task.CompletedTask;
    }

    public Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null) => Task.FromResult(Entries.ToList());

    public Task ClearAsync()
    {
        Entries.Clear();
        return Task.CompletedTask;
    }
}

/// <summary>A usage provider whose answer the test sets.</summary>
internal sealed class FakeUsageProvider(string plugin) : IFileUsageProvider
{
    public Dictionary<string, List<FileUsage>> Used { get; } = [];
    public List<(string From, string To)> Moved { get; } = [];
    public List<string> Removed { get; } = [];
    public List<string> Changed { get; } = [];
    public bool Throws { get; set; }
    public bool ThrowOnMoved { get; set; }
    /// <summary>When set, answers <c>UsagesUnderAsync</c> (a prefix query) instead of letting the API walk the folder.</summary>
    public Func<string, IReadOnlyDictionary<string, IReadOnlyList<FileUsage>>>? Under { get; set; }
    public List<IReadOnlyList<string>> UsagesCalls { get; } = [];
    public string Plugin => plugin;

    public Task<IReadOnlyDictionary<string, IReadOnlyList<FileUsage>>?> UsagesUnderAsync(string folder, CancellationToken ct = default) =>
        Task.FromResult(Under == null ? null : Under(folder))!;

    public Task<IReadOnlyDictionary<string, IReadOnlyList<FileUsage>>> UsagesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        UsagesCalls.Add(paths);
        if (Throws) throw new InvalidOperationException("provider down");
        return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<FileUsage>>>(
            paths.Where(Used.ContainsKey).ToDictionary(p => p, p => (IReadOnlyList<FileUsage>)Used[p]));
    }

    public Task OnMovedAsync(string from, string to, CancellationToken ct = default)
    {
        if (ThrowOnMoved) throw new InvalidOperationException("hook failed");
        Moved.Add((from, to));
        return Task.CompletedTask;
    }

    public Task OnRemovedAsync(string path, CancellationToken ct = default)
    {
        Removed.Add(path);
        return Task.CompletedTask;
    }

    public Task OnChangedAsync(string path, CancellationToken ct = default)
    {
        Changed.Add(path);
        return Task.CompletedTask;
    }
}

/// <summary>The storages the contract cases run on, an in-process server around the filesystem API and request helpers.</summary>
internal sealed class FsHarness : IAsyncDisposable
{
    /// <summary>Storages that run without an external service.</summary>
    public static readonly string[] WritableKinds = ["in-memory", "os", "json", "sqlite", "efcore"];

    public static IEnumerable<object[]> Kinds() => WritableKinds.Select(k => new object[] { k });

    private readonly List<Action> _cleanups = [];
    private McpPlainHost _host = null!;

    public string Kind { get; private set; } = "";
    public IFileStorageProvider Provider { get; private set; } = null!;
    public string Base { get; private set; } = "";
    public HttpClient Client => _host.Client;
    public FsAuditStore Audit { get; } = new();
    public IServiceProvider Services => _host.Host.Services;
    public FileUsageRegistry Usage => Services.GetRequiredService<FileUsageRegistry>();

    public static async Task<FsHarness> StartAsync(string kind, Action<FileSystemOptions>? limits = null, bool readOnly = false, Func<IFileStorageProvider, IFileStorageProvider>? wrap = null)
    {
        var h = new FsHarness { Kind = kind };
        var tmp = Path.Combine(Path.GetTempPath(), $"qd-fs-contract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        h._cleanups.Add(() => { try { Directory.Delete(tmp, true); } catch (IOException) { } });
        IFileStorageProvider provider;
        switch (kind)
        {
            case "os":
                var root = Path.Combine(tmp, "root");
                Directory.CreateDirectory(root);
                provider = new OsFileStorageProvider(new OsProviderOptions { AllowedPaths = [root] });
                h.Base = Directory.ResolveLinkTarget(root, true)?.FullName ?? new DirectoryInfo(root).FullName;
                break;
            case "json":
                provider = new JsonFileStorageProvider(new JsonFileStorageProviderOptions { FilePath = Path.Combine(tmp, "fs.json") });
                break;
            case "sqlite":
                provider = new SqliteFileStorageProvider(new SqliteProviderOptions { DbPath = $"file:memdb_{Guid.NewGuid():N}?mode=memory&cache=shared" });
                break;
            case "efcore":
                var connection = new SqliteConnection("Data Source=:memory:");
                connection.Open();
                var db = new FileStorageDbContext(new DbContextOptionsBuilder<FileStorageDbContext>().UseSqlite(connection).Options);
                db.Database.EnsureCreated();
                provider = new EfCoreFileStorageProvider(db);
                h._cleanups.Add(() => connection.Dispose());
                break;
            default:
                provider = new InMemoryFileStorageProvider();
                break;
        }
        h.Provider = provider;
        var served = wrap?.Invoke(provider) ?? provider;
        h._host = await McpPlainHost.StartAsync(
            qd => qd.AddFileSystem(o =>
            {
                o.Provider = readOnly ? new ReadOnlyFileStorageProvider(served) : served;
                limits?.Invoke(o);
            }),
            services => services.AddSingleton<IAuditStore>(h.Audit));
        return h;
    }

    /// <summary>The path of <paramref name="rel"/> inside the storage's working folder.</summary>
    public string P(string rel = "") => rel == "" ? (Base == "" ? "/" : Base) : $"{Base}/{rel}";

    public async Task PutAsync(string rel, string content) => await PutAsync(rel, Encoding.UTF8.GetBytes(content));

    public async Task PutAsync(string rel, byte[] content)
    {
        var path = P(rel);
        var parent = path[..path.LastIndexOf('/')];
        if (parent.Length > 0 && !await Provider.ExistsAsync(parent)) await Provider.MkdirAsync(parent, true);
        await Provider.UploadFileAsync(path, content);
    }

    public async Task MkdirAsync(string rel) => await Provider.MkdirAsync(P(rel), true);

    public Task<FsResponse> GetAsync(string url, params (string, string)[] headers) => SendAsync(HttpMethod.Get, url, null, headers);

    public Task<FsResponse> PostAsync(string url, object body, params (string, string)[] headers) => SendAsync(HttpMethod.Post, url, body, headers);

    public Task<FsResponse> DeleteAsync(string url) => SendAsync(HttpMethod.Delete, url, null);

    public async Task<FsResponse> SendAsync(HttpMethod method, string url, object? body, params (string, string)[] headers)
    {
        using var request = new HttpRequestMessage(method, url);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return await FsResponse.OfAsync(await Client.SendAsync(request));
    }

    public async Task<FsResponse> WriteRawAsync(string rel, byte[] bytes, params (string, string)[] headers)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/qd/fs/write?path={Uri.EscapeDataString(P(rel))}") { Content = new ByteArrayContent(bytes) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return await FsResponse.OfAsync(await Client.SendAsync(request));
    }

    public async Task<FsResponse> WriteJsonAsync(string rel, string content, params (string, string)[] headers) =>
        await SendAsync(HttpMethod.Put, $"/api/qd/fs/write?path={Uri.EscapeDataString(P(rel))}", new { content }, headers);

    /// <summary>A multipart upload: fields (name, value) in order, then files (field "file").</summary>
    public async Task<FsResponse> UploadAsync(IEnumerable<(string Name, string Value)> fields, IEnumerable<(string FileName, byte[] Content)> files)
    {
        using var content = new MultipartFormDataContent();
        foreach (var (name, value) in fields) content.Add(new StringContent(value), name);
        foreach (var (fileName, bytes) in files) content.Add(new ByteArrayContent(bytes), "file", fileName);
        return await FsResponse.OfAsync(await Client.PostAsync("/api/qd/fs/upload", content));
    }

    public static string Q(string value) => Uri.EscapeDataString(value);

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        foreach (var cleanup in _cleanups) cleanup();
        if (Provider is IDisposable disposable) disposable.Dispose();
    }
}

/// <summary>A response with its body read once.</summary>
internal sealed class FsResponse
{
    public HttpStatusCode Status { get; init; }
    public int Code => (int)Status;
    public HttpResponseMessage Message { get; init; } = null!;
    public byte[] Bytes { get; init; } = [];
    public string Text => Encoding.UTF8.GetString(Bytes);

    public JsonElement Json => Bytes.Length == 0 ? default : JsonDocument.Parse(Bytes).RootElement;

    public string? Header(string name) => Message.Headers.TryGetValues(name, out var v) || Message.Content.Headers.TryGetValues(name, out v) ? string.Join(",", v) : null;

    public string? ErrorCode => Json.ValueKind == JsonValueKind.Object && Json.TryGetProperty("code", out var c) ? c.GetString() : null;

    public static async Task<FsResponse> OfAsync(HttpResponseMessage message) =>
        new() { Status = message.StatusCode, Message = message, Bytes = await message.Content.ReadAsByteArrayAsync() };
}
