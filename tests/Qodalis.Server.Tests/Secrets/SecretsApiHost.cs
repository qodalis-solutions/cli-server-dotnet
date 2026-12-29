using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Extensions;
using Qodalis.Server.Secrets;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>A protected server (the users plugin) with a temporary data folder and accounts that hold different secrets permissions.</summary>
internal sealed class SecretsApiHost : IAsyncDisposable
{
    /// <summary>The audit store of the server: the in-memory one, that can be told to fail.</summary>
    public sealed class SwitchableAuditStore : IAuditStore
    {
        private readonly Qodalis.Server.Plugin.Audit.InMemoryAuditStore _inner = new();

        public volatile bool Fail;

        public Task LogAsync(AuditEntry entry) => Fail ? throw new InvalidOperationException("audit store down") : _inner.LogAsync(entry);

        /// <summary>The queries the store was asked (what a reader of the log filtered and paged by).</summary>
        public List<AuditQueryOptions> Queries { get; } = [];

        public Task<List<AuditEntry>> GetEntriesAsync(AuditQueryOptions? options = null)
        {
            if (options != null) lock (Queries) Queries.Add(options);
            return _inner.GetEntriesAsync(options);
        }

        public Task ClearAsync() => _inner.ClearAsync();
    }

    public SwitchableAuditStore Audit { get; } = new();

    public const string V1 = "/api/v1/qd";

    public SecretsTempDir Dir { get; }
    public UsersTestHost Host { get; private set; } = null!;
    public string Root { get; private set; } = "";
    public string Reader { get; private set; } = "";
    public string Writer { get; private set; } = "";
    public string Revealer { get; private set; } = "";
    public string Nobody { get; private set; } = "";
    public string Admin { get; private set; } = "";

    public QdSecrets Vault => Host.Service<QdSecrets>();

    public static async Task<SecretsApiHost> StartAsync(Action<QdBuilder>? configure = null, SecretsTempDir? dir = null, bool accounts = true)
    {
        var h = new SecretsApiHost(dir ?? new SecretsTempDir());
        h.Host = await UsersTestHost.StartAsync(configure: o => o.SetAuditStore(_ => h.Audit), configureQd: qd =>
        {
            qd.ConfigureServerPlugins(o => o.DataDir = h.Dir.Path);
            configure?.Invoke(qd);
        });
        h.Root = await h.Host.RootTokenAsync();
        if (!accounts) return h;
        h.Reader = await h.Host.UserWithPermissionsAsync(h.Root, "reader", "secrets:read", "commands:execute");
        h.Writer = await h.Host.UserWithPermissionsAsync(h.Root, "writer", "secrets:read", "secrets:write", "commands:execute");
        h.Revealer = await h.Host.UserWithPermissionsAsync(h.Root, "revealer", "secrets:read", "secrets:write", "secrets:reveal", "commands:execute");
        h.Admin = await h.Host.UserWithPermissionsAsync(h.Root, "secretsadmin", "secrets:read", "secrets:write", "secrets:reveal", "secrets:admin", "commands:execute");
        h.Nobody = await h.Host.UserWithPermissionsAsync(h.Root, "nobody", "commands:execute", "admin:access");
        return h;
    }

    private SecretsApiHost(SecretsTempDir dir) => Dir = dir;

    public async ValueTask DisposeAsync()
    {
        Host.Service<QdSecrets>().Stop();
        await Host.DisposeAsync();
        Dir.Dispose();
    }

    /// <summary>The audit entries of the secrets, oldest first (written without waiting, so they are polled for). The store answers newest first and keeps insertion order for entries of one millisecond, so the answer is reversed, never re-sorted by timestamp and the random id.</summary>
    public async Task<List<AuditEntry>> AuditAsync(int expected)
    {
        for (var i = 0; i < 100; i++)
        {
            var entries = (await Host.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Limit = 500 }))
                .Where(e => e.Event.StartsWith("secrets.", StringComparison.Ordinal)).Reverse().ToList();
            if (entries.Count >= expected) return entries;
            await Task.Delay(20);
        }
        return (await Host.Service<IAuditStore>().GetEntriesAsync(new AuditQueryOptions { Limit = 500 })).Where(e => e.Event.StartsWith("secrets.", StringComparison.Ordinal)).Reverse().ToList();
    }

    public Task<HttpResponseMessage> Put(string name, object body, string? token = null) => Host.PutAsync($"secrets/{name}", token ?? Writer, body);
    public Task<HttpResponseMessage> Get(string path, string? token = null) => Host.GetAsync($"secrets{path}", token ?? Writer);
    public Task<HttpResponseMessage> Delete(string name, string query = "", string? token = null) => Host.DeleteAsync($"secrets/{name}{query}", token ?? Writer);
    public Task<HttpResponseMessage> Post(string path, object? body = null, string? token = null) => Host.PostAsync($"secrets{path}", token ?? Writer, body);
}
