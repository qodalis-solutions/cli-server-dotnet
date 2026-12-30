using System.Text;
using System.Text.Json.Serialization;

namespace Qodalis.Server.Abstractions.Events;

/// <summary>The kinds of what reacts to events (contract 26.1): a flow, runs waiting for an event, a job, code of the core or a plugin, or events sockets.</summary>
public static class QdEventSubscriberKinds
{
    public const string Flow = "flow", FlowWait = "flow-wait", Job = "job", Handler = "handler", Socket = "socket";

    /// <summary>The order of the kinds in the list.</summary>
    public static readonly IReadOnlyList<string> All = [Flow, FlowWait, Job, Handler, Socket];
}

/// <summary>One subscriber as <c>GET /api/v1/qd/events/subscribers</c> lists it (absent fields are left out of the JSON).</summary>
public sealed record QdEventSubscriber
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = QdEventSubscriberKinds.Handler;

    /// <summary>An event type or a pattern (<c>user:*</c>, <c>*</c>), as the subscriber gave it.</summary>
    [JsonPropertyName("pattern")] public string Pattern { get; init; } = "";

    /// <summary>The plugin that owns the subscriber (<c>core</c>, a plugin id): set by the server, never by the plugin.</summary>
    [JsonPropertyName("source")] public string Source { get; init; } = "";

    /// <summary>The flow or job.</summary>
    [JsonPropertyName("id"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Id { get; init; }

    [JsonPropertyName("title"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Title { get; init; }

    /// <summary>A Console path that opens it (<c>/flows/&lt;id&gt;</c>, <c>/jobs/&lt;id&gt;</c>).</summary>
    [JsonPropertyName("link"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Link { get; init; }

    /// <summary>The consumer group of a <c>handler</c> that has one.</summary>
    [JsonPropertyName("group"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Group { get; init; }

    /// <summary><c>flow-wait</c>: the waiting runs; <c>socket</c>: the connections that hold this pattern; otherwise how many subscriptions share the key.</summary>
    [JsonPropertyName("count"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Count { get; init; }

    /// <summary>Plumbing of the server (the cache, the sign-in cache, custom types, ...), not a reaction a person set up; only ever true.</summary>
    [JsonPropertyName("system"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? System { get; init; }

    /// <summary>A stable, URL-safe id of the subscriber; absent on a flow or job the caller may not read.</summary>
    [JsonPropertyName("key"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Key { get; init; }

    /// <summary>The permission that lets a caller see <see cref="Id"/>, <see cref="Title"/> and <see cref="Link"/>: kept on the entry until the query redacts it, never on the wire.</summary>
    [JsonIgnore] public string? ReadPermission { get; init; }
}

/// <summary>What a plugin's provider returns: a subscriber without its source (the server stamps it).</summary>
public sealed record QdEventSubscriberDraft(
    string Kind,
    string Pattern,
    string? Id = null,
    string? Title = null,
    string? Link = null,
    string? Group = null,
    int? Count = null,
    bool System = false,
    string? ReadPermission = null);

/// <summary>
/// A plugin's handle on the subscribers registry: the source is the plugin's, set by the server. <c>Register(group, provider)</c>: the provider is asked on
/// every request and never cached longer than it. One that names a <c>group</c> replaces that group's <c>handler</c> entry. Dispose the result to remove it.
/// </summary>
public interface IQdEventSubscribersRegistrar
{
    IDisposable Register(string? group, Func<CancellationToken, Task<IReadOnlyList<QdEventSubscriberDraft>>> provider);

    /// <summary>
    /// Reports what one flow or job did with an event (contract 27.1): <see cref="QdEventSubscriberOutcome.Started"/> (an event started it),
    /// <see cref="QdEventSubscriberOutcome.Resumed"/> (an event resumed a run that waited), <see cref="QdEventSubscriberOutcome.Failed"/> (it could not start or resume).
    /// The server counts it under the key of that flow (<c>flow~&lt;id&gt;</c>) or job (<c>job~&lt;id&gt;</c>), stamped with the plugin's source; the kind comes from
    /// <paramref name="kind"/> (<c>flow</c> or <c>job</c>), else from the source (<c>flows</c> or <c>jobs</c> as its last part). Cheap (an integer increment): call it without
    /// checking whether the numbers are on.
    /// </summary>
    void Count(string id, QdEventSubscriberOutcome outcome, string? kind = null)
    {
    }
}

/// <summary>What a flow or job reports through <see cref="IQdEventSubscribersRegistrar.Count"/>.</summary>
public enum QdEventSubscriberOutcome
{
    /// <summary>An event started a run or the job.</summary>
    Started,

    /// <summary>An event resumed a run of the flow that waited for it.</summary>
    Resumed,

    /// <summary>The event could not start or resume it.</summary>
    Failed,
}

/// <summary>The subscribers registry of the server (<c>events.subscribers</c>, also in the container): a plugin takes <c>ForSource(its id)</c>.</summary>
public interface IQdEventSubscribers
{
    IQdEventSubscribersRegistrar ForSource(string source);
}

/// <summary>The parameters of <c>GET /events/subscribers</c>.</summary>
public sealed record QdEventSubscribersQuery(int Page, int Size, string? Type = null, string? Kind = null, string? Q = null);

/// <summary>The rules shared by the route, the command and the vectors (contract 26.1 and 26.2).</summary>
public static class QdEventSubscribers
{
    /// <summary>The name of the registry in the plugin services (<c>QdBuilder.PluginServices</c>).</summary>
    public const string Service = "events.subscribers";

    /// <summary>The most <c>flow-wait</c> entries one answer holds.</summary>
    public const int MaxWaitEntries = 200;

    /// <summary>
    /// The short sources the server's own code stamps besides <c>core</c>: the cache (a part of the core), and the plugins that stamp their id (flows, jobs, identity, cache-redis) which are also in
    /// <see cref="OfficialPluginIds"/>.
    /// </summary>
    public static readonly IReadOnlySet<string> OfficialSources = new HashSet<string>(StringComparer.Ordinal) { "core", "cache" };

    /// <summary>
    /// The ids of the official plugins (section 32): the one list that decides whose <c>system: true</c> is honoured, besides the core. It is the shared list of the three servers
    /// (<c>2026-12-26-review5-vectors.json</c>) with the ids of the plugins of this repository; never a name prefix, a scope or an assembly-name pattern.
    /// </summary>
    public static readonly IReadOnlySet<string> OfficialPluginIds = new HashSet<string>(StringComparer.Ordinal)
    {
        "admin", "ai", "ai-anthropic", "ai-ollama", "ai-openai", "audit", "audit-efcore", "aws", "cache-redis", "config-efcore", "config-redis", "content", "content-efcore",
        "data-explorer-efcore", "data-explorer-elasticsearch", "data-explorer-mongo", "data-explorer-mssql", "data-explorer-mysql", "data-explorer-postgres", "data-explorer-redis", "data-explorer-sql",
        "database-mssql", "database-postgres", "databases", "databases-efcore", "docker", "docs", "events-efcore", "events-rabbitmq",
        "filesystem", "filesystem-efcore", "filesystem-json", "filesystem-s3", "filesystem-sqlite", "flows", "flows-efcore", "identity", "identity-github", "jobs", "jobs-efcore", "logs-seq",
        "messaging", "messaging-efcore", "messaging-fcm", "messaging-resend", "messaging-smtp", "messaging-telegram", "portal", "public-api", "public-api-efcore",
        "reports", "reports-efcore", "reports-pdf", "reports-xlsx", "secrets-aws", "secrets-azure", "secrets-hashicorp", "site", "site-efcore", "tasks", "tasks-efcore", "users", "users-efcore", "weather",
    };

    /// <summary>
    /// The assembly names the official plugins stamp as the source of what they declare (an assembly's name is not its plugin's id), by plugin id. Only the plugins of
    /// <see cref="OfficialPluginIds"/> are here.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> OfficialAssemblies = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["admin"] = "Qodalis.Server.Plugin.Admin", ["ai"] = "Qodalis.Server.Plugin.Ai", ["ai-anthropic"] = "Qodalis.Server.Plugin.Ai.Anthropic", ["ai-ollama"] = "Qodalis.Server.Plugin.Ai.Ollama",
        ["ai-openai"] = "Qodalis.Server.Plugin.Ai.OpenAi", ["audit"] = "Qodalis.Server.Plugin.Audit", ["audit-efcore"] = "Qodalis.Server.Plugin.Audit.EfCore", ["aws"] = "Qodalis.Server.Plugin.Aws",
        ["cache-redis"] = "Qodalis.Server.Plugin.Cache.Redis", ["config-efcore"] = "Qodalis.Server.Plugin.Config.EfCore", ["config-redis"] = "Qodalis.Server.Plugin.Config.Redis",
        ["content"] = "Qodalis.Server.Plugin.Content", ["content-efcore"] = "Qodalis.Server.Plugin.Content.EfCore",
        ["data-explorer-efcore"] = "Qodalis.Server.Plugin.DataExplorer.EfCore", ["data-explorer-elasticsearch"] = "Qodalis.Server.Plugin.DataExplorer.Elasticsearch", ["data-explorer-mongo"] = "Qodalis.Server.Plugin.DataExplorer.Mongo",
        ["data-explorer-mssql"] = "Qodalis.Server.Plugin.DataExplorer.Mssql", ["data-explorer-mysql"] = "Qodalis.Server.Plugin.DataExplorer.Mysql",
        ["data-explorer-postgres"] = "Qodalis.Server.Plugin.DataExplorer.Postgres", ["data-explorer-redis"] = "Qodalis.Server.Plugin.DataExplorer.Redis", ["data-explorer-sql"] = "Qodalis.Server.Plugin.DataExplorer.Sql",
        ["database-mssql"] = "Qodalis.Server.Plugin.Database.SqlServer", ["database-postgres"] = "Qodalis.Server.Plugin.Database.Postgres",
        ["databases"] = "Qodalis.Server.Plugin.Databases", ["databases-efcore"] = "Qodalis.Server.Plugin.Databases.EfCore", ["docker"] = "Qodalis.Server.Plugin.Docker", ["docs"] = "Qodalis.Server.Plugin.Docs",
        ["events-efcore"] = "Qodalis.Server.Plugin.Events.EfCore", ["events-rabbitmq"] = "Qodalis.Server.Plugin.Events.RabbitMq",
        ["filesystem"] = "Qodalis.Server.Plugin.FileSystem", ["filesystem-efcore"] = "Qodalis.Server.Plugin.FileSystem.EfCore", ["filesystem-json"] = "Qodalis.Server.Plugin.FileSystem.Json",
        ["filesystem-s3"] = "Qodalis.Server.Plugin.FileSystem.S3", ["filesystem-sqlite"] = "Qodalis.Server.Plugin.FileSystem.Sqlite",
        ["flows"] = "Qodalis.Server.Plugin.Flows", ["flows-efcore"] = "Qodalis.Server.Plugin.Flows.EfCore", ["identity"] = "Qodalis.Server.Plugin.Identity", ["identity-github"] = "Qodalis.Server.Plugin.Identity.GitHub",
        ["jobs"] = "Qodalis.Server.Plugin.Jobs", ["jobs-efcore"] = "Qodalis.Server.Plugin.Jobs.EfCore", ["logs-seq"] = "Qodalis.Server.Plugin.Logs.Seq",
        ["messaging"] = "Qodalis.Server.Plugin.Messaging", ["messaging-efcore"] = "Qodalis.Server.Plugin.Messaging.EfCore", ["messaging-fcm"] = "Qodalis.Server.Plugin.Messaging.Fcm",
        ["messaging-resend"] = "Qodalis.Server.Plugin.Messaging.Resend", ["messaging-smtp"] = "Qodalis.Server.Plugin.Messaging.Smtp", ["messaging-telegram"] = "Qodalis.Server.Plugin.Messaging.Telegram",
        ["portal"] = "Qodalis.Server.Plugin.Portal", ["public-api"] = "Qodalis.Server.Plugin.PublicApi", ["public-api-efcore"] = "Qodalis.Server.Plugin.PublicApi.EfCore",
        ["reports"] = "Qodalis.Server.Plugin.Reports", ["reports-efcore"] = "Qodalis.Server.Plugin.Reports.EfCore", ["reports-pdf"] = "Qodalis.Server.Plugin.Reports.Pdf", ["reports-xlsx"] = "Qodalis.Server.Plugin.Reports.Xlsx",
        ["secrets-aws"] = "Qodalis.Server.Plugin.Secrets.Aws",
        ["secrets-azure"] = "Qodalis.Server.Plugin.Secrets.Azure",
        ["secrets-hashicorp"] = "Qodalis.Server.Plugin.Secrets.HashiCorp",
        ["site"] = "Qodalis.Server.Plugin.Site", ["site-efcore"] = "Qodalis.Server.Plugin.Site.EfCore",
        ["tasks"] = "Qodalis.Server.Plugin.Tasks", ["tasks-efcore"] = "Qodalis.Server.Plugin.Tasks.EfCore",
        ["users"] = "Qodalis.Server.Plugin.Users", ["users-efcore"] = "Qodalis.Server.Plugin.Users.EfCore", ["weather"] = "Qodalis.Server.Plugin.Weather",
    };

    private static readonly IReadOnlySet<string> OfficialAssemblyNames = new HashSet<string>(OfficialAssemblies.Values, StringComparer.Ordinal) { "Qodalis.Server" };

    /// <summary>
    /// Whether a <c>system</c> claim of <paramref name="source"/> is honoured: the core (and the assembly of the core), and the official plugins, by their id or the assembly name they
    /// stamp, from the fixed list <see cref="OfficialPluginIds"/>. Anything else, a name that merely starts like an official one included, is dropped; its title is kept.
    /// </summary>
    public static bool MaySetSystem(string source) =>
        OfficialSources.Contains(source) || OfficialPluginIds.Contains(source) || OfficialAssemblyNames.Contains(source);

    private static string Part(string text)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(text))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>The stable key (percent-encoded parts joined by <c>~</c>): a handler is its group, else <c>source~pattern</c>; <c>flow~id</c>; <c>flow-wait~flowId~type</c>; <c>job~id</c>; <c>socket~pattern</c>. Null for a flow or job without an id.</summary>
    public static string? KeyOf(QdEventSubscriber s) => s.Kind switch
    {
        QdEventSubscriberKinds.Flow or QdEventSubscriberKinds.Job => s.Id == null ? null : $"{s.Kind}~{Part(s.Id)}",
        QdEventSubscriberKinds.FlowWait => s.Id == null ? null : $"flow-wait~{Part(s.Id)}~{Part(s.Pattern)}",
        QdEventSubscriberKinds.Socket => $"socket~{Part(s.Pattern)}",
        _ => !string.IsNullOrEmpty(s.Group) ? Part(s.Group) : $"{Part(s.Source)}~{Part(s.Pattern)}",
    };

    /// <summary>
    /// The list over entries already collected: an entry whose flow or job the caller may not read loses id, title, link and key first (so nothing hidden
    /// can be searched or ordered by); handlers with the same key are listed once, <c>count</c> being how many share it (the
    /// first title is kept); then <c>type</c> (the bus's matching rule), <c>kind</c> and <c>q</c> (pattern, title, id, source, group) filter; the order is
    /// kind, pattern, title; then the page.
    /// </summary>
    public static (IReadOnlyList<QdEventSubscriber> Items, int Total) Query(IEnumerable<QdEventSubscriber> entries, QdEventSubscribersQuery query, Func<string, bool> can)
    {
        var needle = query.Q?.Trim().ToLowerInvariant() ?? "";
        var visible = new List<QdEventSubscriber>();
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            QdEventSubscriber shown;
            if (entry.ReadPermission == null || can(entry.ReadPermission))
            {
                shown = entry with { ReadPermission = null };
                shown = shown with { Key = KeyOf(shown) };
            }
            else
            {
                shown = entry with { ReadPermission = null, Id = null, Title = null, Link = null, Key = null };
            }
            // Only handlers are merged (a socket or flow-wait entry keeps its own count)
            if (shown.Kind == QdEventSubscriberKinds.Handler && shown.Key != null && byKey.TryGetValue(shown.Key, out var at))
            {
                var first = visible[at];
                visible[at] = first with { Count = (first.Count ?? 1) + (shown.Count ?? 1) };
                continue;
            }
            if (shown.Kind == QdEventSubscriberKinds.Handler && shown.Key != null) byKey[shown.Key] = visible.Count;
            visible.Add(shown);
        }
        var filtered = visible
            .Where(s => string.IsNullOrEmpty(query.Type) || QdEventPattern.Matches(query.Type, s.Pattern))
            .Where(s => string.IsNullOrEmpty(query.Kind) || s.Kind == query.Kind)
            .Where(s => needle.Length == 0 || new[] { s.Pattern, s.Title, s.Id, s.Source, s.Group }.Any(v => v != null && v.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)))
            .OrderBy(s => KindRank(s.Kind))
            .ThenBy(s => s.Pattern, StringComparer.Ordinal)
            .ThenBy(s => s.Title ?? "", StringComparer.Ordinal)
            .ToList();
        return ([.. filtered.Skip((query.Page - 1) * query.Size).Take(query.Size)], filtered.Count);
    }

    private static int KindRank(string kind) => QdEventSubscriberKinds.All.ToList().IndexOf(kind);
}
