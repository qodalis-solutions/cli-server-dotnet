using Qodalis.Server.Connections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.DataSources;
using Qodalis.Server.Extensions;
using Qodalis.Server.Secrets;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.DataSources;

/// <summary>What the fake source type's providers recorded (the Node <c>Calls</c>).</summary>
internal sealed class SourceCalls
{
    public List<string> Created { get; } = [];
    public List<string> Disposed { get; } = [];
    public int Started;
    public int Schemas;
}

/// <summary>A provider that records its creation and disposal; a query with <c>hang</c> waits until it is cancelled.</summary>
internal sealed class FakeSourceProvider(SourceCalls calls, string source) : IDataExplorerProvider, IAsyncDisposable
{
    public async Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref calls.Started);
        if (context.Query.Contains("hang")) await Task.Delay(Timeout.Infinite, cancellationToken);
        return new DataExplorerResult { Success = true, Source = context.Options.Name, Columns = ["n"], Rows = [new object?[] { 1 }!], RowCount = 1 };
    }

    public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref calls.Schemas);
        return Task.FromResult<DataExplorerSchemaResult?>(new DataExplorerSchemaResult { Source = source });
    }

    public ValueTask DisposeAsync()
    {
        lock (calls.Disposed) calls.Disposed.Add(source);
        return ValueTask.CompletedTask;
    }
}

/// <summary>A protected server (the users plugin) with a temporary data folder, a fake source type and accounts with different data permissions (the Node <c>rig()</c>).</summary>
internal sealed class DataSourcesHost : IAsyncDisposable
{
    public const string Password = "p@ss:w/rd?#%-secret";
    public const string DE = "/api/qd/data-explorer";

    public SecretsTempDir Dir { get; private set; } = null!;
    public UsersTestHost Host { get; private set; } = null!;
    public QdBuilder Builder { get; private set; } = null!;
    public SourceCalls Calls { get; } = new();
    public string Root { get; private set; } = "";
    public string Querier { get; private set; } = "";
    public string Admin { get; private set; } = "";
    public string OnlyAdmin { get; private set; } = "";
    public string Conn { get; private set; } = "";
    public List<string> Bodies { get; } = [];

    public QdConnections Connections => Builder.Connections!;
    public DataExplorerSourceManager Manager => Builder.PluginServices.Get<DataExplorerSourceManager>(DataExplorerSourceConstants.ServiceId)!;
    public DataExplorerRegistry Registry => Host.Service<DataExplorerRegistry>();

    public static DataExplorerSourceType Fake(SourceCalls calls, string type = "fake", string title = "Fake", Func<IDataExplorerProvider, Task<string?>>? check = null, string[]? connectionTypes = null,
        Func<QdResolvedConnection, DataExplorerSourceRecord, IDataExplorerProvider>? create = null) => new()
    {
        Type = type,
        Title = title,
        ConnectionTypes = connectionTypes ?? ["sqlite"],
        Language = DataExplorerLanguage.Sql,
        DefaultOutputFormat = DataExplorerOutputFormat.Table,
        Check = check,
        Create = create ?? ((connection, source) =>
        {
            lock (calls.Created) calls.Created.Add($"{source.Name}@{connection.Text("file")}");
            return new FakeSourceProvider(calls, source.Name);
        }),
    };

    /// <param name="types">The source types to register (default: one fake type).</param>
    /// <param name="stored">Records written to the sources file before the start.</param>
    /// <param name="dir">The data folder of an earlier start.</param>
    public static async Task<DataSourcesHost> StartAsync(Func<SourceCalls, DataExplorerSourceType[]>? types = null, bool codeSource = false, IEnumerable<JsonObject>? stored = null,
        SecretsTempDir? dir = null, Action<QdBuilder, SourceCalls>? configure = null, bool noTypes = false)
    {
        var h = new DataSourcesHost { Dir = dir ?? new SecretsTempDir() };
        if (stored != null)
        {
            Directory.CreateDirectory(Path.Combine(h.Dir.Path, "data-explorer"));
            File.WriteAllText(Path.Combine(h.Dir.Path, "data-explorer", "sources.json"), new JsonObject { ["items"] = new JsonArray(stored.Select(s => (JsonNode)s.DeepClone()).ToArray()) }.ToJsonString());
        }
        h.Host = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            h.Builder = qd;
            qd.ConfigureServerPlugins(o => o.DataDir = h.Dir.Path);
            if (!noTypes)
                foreach (var t in (types ?? (c => [Fake(c)]))(h.Calls)) qd.AddDataExplorerSourceType(t);
            if (codeSource)
                qd.AddDataExplorerProvider(new FakeSourceProvider(h.Calls, "codesrc"), o => { o.Name = "codesrc"; o.Description = "In code"; });
            configure?.Invoke(qd, h.Calls);
        });
        h.Root = await h.Host.RootTokenAsync();
        h.Querier = await h.Host.UserWithPermissionsAsync(h.Root, "querier", "data:query", "commands:execute");
        h.Admin = await h.Host.UserWithPermissionsAsync(h.Root, "admin", "data:query", "data:admin", "commands:execute");
        h.OnlyAdmin = await h.Host.UserWithPermissionsAsync(h.Root, "onlyadmin", "data:admin", "commands:execute");
        h.Conn = await h.Host.UserWithPermissionsAsync(h.Root, "conn", "connections:read", "config:read");
        return h;
    }

    private bool _stopped;

    private DataSourcesHost() { }

    /// <summary>Stops the services and, unless the folder is kept for another start, removes it.</summary>
    public async Task StopAsync(bool keepDir = false)
    {
        if (_stopped) return;
        _stopped = true;
        Manager?.Stop();
        Builder.Connections?.Stop();
        Host.Service<QdSecrets>().Stop();
        await Host.DisposeAsync();
        SqliteConnection.ClearAllPools();
        if (!keepDir) Dir.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>A SQLite connection of that name on a file of the data folder.</summary>
    public Task<QdConnectionRecord> Db(string name, string? file = null) =>
        Connections.CreateAsync(new QdConnectionInput { Name = name, Type = "sqlite", Settings = new JsonObject { ["file"] = Path.Combine(Dir.Path, file ?? $"{name}.db") } });

    /// <summary>A stored record as the file holds it.</summary>
    public static JsonObject Record(string name, string connection, string type = "fake", int maxRows = 1000) => new()
    {
        ["name"] = name, ["type"] = type, ["connection"] = connection, ["readOnly"] = true, ["timeoutMs"] = 30000, ["maxRows"] = maxRows,
        ["origin"] = "stored", ["version"] = 1, ["createdAt"] = "2026-12-28T10:00:00.000Z", ["updatedAt"] = "2026-12-28T10:00:00.000Z",
    };

    /// <summary>Runs a query through the executor (as the route does).</summary>
    public Task<DataExplorerResult> Run(string source, string query = "select 1") =>
        Host.Service<IDataExplorerExecutorService>().ExecuteAsync(new DataExplorerExecuteRequest { Source = source, Query = query }, null);

    private async Task<HttpResponseMessage> Seen(Task<HttpResponseMessage> call)
    {
        var res = await call;
        Bodies.Add(await res.Content.ReadAsStringAsync());
        return res;
    }

    public Task<HttpResponseMessage> Get(string path, string? token) => Seen(Host.GetAsync($"{DE}{path}", token));
    public Task<HttpResponseMessage> Post(string path, string? token, object? body = null) => Seen(Host.PostAsync($"{DE}{path}", token, body));
    public Task<HttpResponseMessage> Put(string path, string? token, object body) => Seen(Host.PutAsync($"{DE}{path}", token, body));
    public Task<HttpResponseMessage> Delete(string path, string? token) => Seen(Host.DeleteAsync($"{DE}{path}", token));

    public static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    public static async Task<DataExplorerSourceException> ErrorOf(Func<Task> call)
    {
        try { await call(); }
        catch (DataExplorerSourceException e) { return e; }
        throw new Xunit.Sdk.XunitException("expected a DataExplorerSourceException");
    }

    /// <summary>Waits until the condition holds (a source reopens on a connection change in the background).</summary>
    public static async Task<bool> Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        return condition();
    }
}
