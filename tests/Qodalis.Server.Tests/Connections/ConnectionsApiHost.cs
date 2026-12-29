using System.Text.Json;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Connections;
using Qodalis.Server.Extensions;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests.Connections;

/// <summary>A protected server (the users plugin) with a temporary data folder and accounts that hold different connections permissions (the Node <c>rig()</c> of the API tests).</summary>
internal sealed class ConnectionsApiHost : IAsyncDisposable
{
    public const string Password = "p@ss:w/rd?#%-secret";

    public SecretsApiHost.SwitchableAuditStore Audit { get; } = new();
    public SecretsTempDir Dir { get; init; } = null!;
    public UsersTestHost Host { get; private set; } = null!;
    public QdBuilder Builder { get; private set; } = null!;
    public string Root { get; private set; } = "";
    public string Reader { get; private set; } = "";
    public string Writer { get; private set; } = "";
    public string Cfg { get; private set; } = "";
    public string DataAdmin { get; private set; } = "";
    public string Nobody { get; private set; } = "";

    /// <summary>Every response body seen, to check none carries a password.</summary>
    public List<string> Bodies { get; } = [];

    public QdConnections Connections => Builder.Connections!;
    public QdSecrets Secrets => Host.Service<QdSecrets>();

    public static async Task<ConnectionsApiHost> StartAsync(Action<QdBuilder>? configure = null)
    {
        var h = new ConnectionsApiHost { Dir = new SecretsTempDir() };
        h.Host = await UsersTestHost.StartAsync(configure: o => o.SetAuditStore(_ => h.Audit), configureQd: qd =>
        {
            h.Builder = qd;
            qd.ConfigureServerPlugins(o => o.DataDir = h.Dir.Path);
            configure?.Invoke(qd);
        });
        h.Root = await h.Host.RootTokenAsync();
        h.Reader = await h.Host.UserWithPermissionsAsync(h.Root, "reader", "connections:read", "commands:execute");
        h.Writer = await h.Host.UserWithPermissionsAsync(h.Root, "writer", "connections:read", "connections:write", "commands:execute");
        h.Cfg = await h.Host.UserWithPermissionsAsync(h.Root, "cfg", "config:read");
        h.DataAdmin = await h.Host.UserWithPermissionsAsync(h.Root, "dataadmin", "data:admin");
        h.Nobody = await h.Host.UserWithPermissionsAsync(h.Root, "nobody", "commands:execute", "admin:access");
        return h;
    }

    private ConnectionsApiHost() { }

    public async ValueTask DisposeAsync()
    {
        Builder.Connections?.Stop();
        Host.Service<QdSecrets>().Stop();
        await Host.DisposeAsync();
        Dir.Dispose();
    }

    private async Task<HttpResponseMessage> Seen(Task<HttpResponseMessage> call)
    {
        var res = await call;
        Bodies.Add(await res.Content.ReadAsStringAsync());
        return res;
    }

    public Task<HttpResponseMessage> Get(string path, string? token) => Seen(Host.GetAsync($"connections{path}", token));
    public Task<HttpResponseMessage> Post(string path, string? token, object? body = null) => Seen(Host.PostAsync($"connections{path}", token, body));
    public Task<HttpResponseMessage> Put(string path, string? token, object? body = null) => Seen(Host.PutAsync($"connections{path}", token, body ?? new { }));
    public Task<HttpResponseMessage> Delete(string path, string? token) => Seen(Host.DeleteAsync($"connections{path}", token));

    public static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    public static object Pg(object? extra = null) => new { host = "db.example.com", database = "app", username = "app", password = Password };

    /// <summary>The audit entries of the connections (written without waiting, so they are polled for).</summary>
    public async Task<List<AuditEntry>> AuditAsync(int expected)
    {
        List<AuditEntry> Read() => Host.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Limit = 500 }).GetAwaiter().GetResult()
            .Where(e => e.Event.StartsWith("connections.", StringComparison.Ordinal)).OrderBy(e => e.Timestamp).ThenBy(e => e.Id).ToList();
        for (var i = 0; i < 100; i++)
        {
            var entries = Read();
            if (entries.Count >= expected) return entries;
            await Task.Delay(20);
        }
        return Read();
    }
}
