using System.Text;
using System.Text.Json.Serialization;

namespace Qodalis.Cli.Abstractions.Events;

/// <summary>The kinds of what reacts to events (contract 26.1): a flow, runs waiting for an event, a job, code of the core or a plugin, or events sockets.</summary>
public static class CliEventSubscriberKinds
{
    public const string Flow = "flow", FlowWait = "flow-wait", Job = "job", Handler = "handler", Socket = "socket";

    /// <summary>The order of the kinds in the list.</summary>
    public static readonly IReadOnlyList<string> All = [Flow, FlowWait, Job, Handler, Socket];
}

/// <summary>One subscriber as <c>GET /api/v1/qcli/events/subscribers</c> lists it (absent fields are left out of the JSON).</summary>
public sealed record CliEventSubscriber
{
    [JsonPropertyName("kind")] public string Kind { get; init; } = CliEventSubscriberKinds.Handler;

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
public sealed record CliEventSubscriberDraft(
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
public interface ICliEventSubscribersRegistrar
{
    IDisposable Register(string? group, Func<CancellationToken, Task<IReadOnlyList<CliEventSubscriberDraft>>> provider);

    /// <summary>
    /// Reports what one flow or job did with an event (contract 27.1): <see cref="CliEventSubscriberOutcome.Started"/> (an event started it),
    /// <see cref="CliEventSubscriberOutcome.Resumed"/> (an event resumed a run that waited), <see cref="CliEventSubscriberOutcome.Failed"/> (it could not start or resume).
    /// The server counts it under the key of that flow (<c>flow~&lt;id&gt;</c>) or job (<c>job~&lt;id&gt;</c>), stamped with the plugin's source; the kind comes from
    /// <paramref name="kind"/> (<c>flow</c> or <c>job</c>), else from the source (<c>flows</c> or <c>jobs</c> as its last part). Cheap (an integer increment): call it without
    /// checking whether the numbers are on.
    /// </summary>
    void Count(string id, CliEventSubscriberOutcome outcome, string? kind = null)
    {
    }
}

/// <summary>What a flow or job reports through <see cref="ICliEventSubscribersRegistrar.Count"/>.</summary>
public enum CliEventSubscriberOutcome
{
    /// <summary>An event started a run or the job.</summary>
    Started,

    /// <summary>An event resumed a run of the flow that waited for it.</summary>
    Resumed,

    /// <summary>The event could not start or resume it.</summary>
    Failed,
}

/// <summary>The subscribers registry of the server (<c>events.subscribers</c>, also in the container): a plugin takes <c>ForSource(its id)</c>.</summary>
public interface ICliEventSubscribers
{
    ICliEventSubscribersRegistrar ForSource(string source);
}

/// <summary>The parameters of <c>GET /events/subscribers</c>.</summary>
public sealed record CliEventSubscribersQuery(int Page, int Size, string? Type = null, string? Kind = null, string? Q = null);

/// <summary>The rules shared by the route, the command and the vectors (contract 26.1 and 26.2).</summary>
public static class CliEventSubscribers
{
    /// <summary>The name of the registry in the plugin services (<c>CliBuilder.PluginServices</c>).</summary>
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
        "admin", "audit", "audit-efcore", "aws", "cache-redis", "config-efcore", "config-redis", "content", "content-efcore",
        "data-explorer-efcore", "data-explorer-elasticsearch", "data-explorer-mongo", "data-explorer-mssql", "data-explorer-mysql", "data-explorer-postgres", "data-explorer-redis", "data-explorer-sql",
        "database-mssql", "database-postgres", "databases", "databases-efcore", "docker", "docs", "events-efcore", "events-rabbitmq",
        "filesystem", "filesystem-efcore", "filesystem-json", "filesystem-s3", "filesystem-sqlite", "flows", "flows-efcore", "identity", "identity-github", "jobs", "jobs-efcore", "logs-seq",
        "messaging", "messaging-efcore", "messaging-fcm", "messaging-resend", "messaging-smtp", "messaging-telegram", "portal", "public-api", "public-api-efcore",
        "reports", "reports-efcore", "reports-pdf", "reports-xlsx", "secrets-aws", "secrets-azure", "secrets-hashicorp", "tasks", "tasks-efcore", "users", "users-efcore", "weather",
    };

    /// <summary>
    /// The assembly names the official plugins stamp as the source of what they declare (an assembly's name is not its plugin's id), by plugin id. Only the plugins of
    /// <see cref="OfficialPluginIds"/> are here.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> OfficialAssemblies = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["admin"] = "Qodalis.Cli.Plugin.Admin", ["audit"] = "Qodalis.Cli.Plugin.Audit", ["audit-efcore"] = "Qodalis.Cli.Plugin.Audit.EfCore", ["aws"] = "Qodalis.Cli.Plugin.Aws",
        ["cache-redis"] = "Qodalis.Cli.Plugin.Cache.Redis", ["config-efcore"] = "Qodalis.Cli.Plugin.Config.EfCore", ["config-redis"] = "Qodalis.Cli.Plugin.Config.Redis",
        ["content"] = "Qodalis.Cli.Plugin.Content", ["content-efcore"] = "Qodalis.Cli.Plugin.Content.EfCore",
        ["data-explorer-efcore"] = "Qodalis.Cli.Plugin.DataExplorer.EfCore", ["data-explorer-elasticsearch"] = "Qodalis.Cli.Plugin.DataExplorer.Elasticsearch", ["data-explorer-mongo"] = "Qodalis.Cli.Plugin.DataExplorer.Mongo",
        ["data-explorer-mssql"] = "Qodalis.Cli.Plugin.DataExplorer.Mssql", ["data-explorer-mysql"] = "Qodalis.Cli.Plugin.DataExplorer.Mysql",
        ["data-explorer-postgres"] = "Qodalis.Cli.Plugin.DataExplorer.Postgres", ["data-explorer-redis"] = "Qodalis.Cli.Plugin.DataExplorer.Redis", ["data-explorer-sql"] = "Qodalis.Cli.Plugin.DataExplorer.Sql",
        ["database-mssql"] = "Qodalis.Cli.Plugin.Database.SqlServer", ["database-postgres"] = "Qodalis.Cli.Plugin.Database.Postgres",
        ["databases"] = "Qodalis.Cli.Plugin.Databases", ["databases-efcore"] = "Qodalis.Cli.Plugin.Databases.EfCore", ["docker"] = "Qodalis.Cli.Plugin.Docker", ["docs"] = "Qodalis.Cli.Plugin.Docs",
        ["events-efcore"] = "Qodalis.Cli.Plugin.Events.EfCore", ["events-rabbitmq"] = "Qodalis.Cli.Plugin.Events.RabbitMq",
        ["filesystem"] = "Qodalis.Cli.Plugin.FileSystem", ["filesystem-efcore"] = "Qodalis.Cli.Plugin.FileSystem.EfCore", ["filesystem-json"] = "Qodalis.Cli.Plugin.FileSystem.Json",
        ["filesystem-s3"] = "Qodalis.Cli.Plugin.FileSystem.S3", ["filesystem-sqlite"] = "Qodalis.Cli.Plugin.FileSystem.Sqlite",
        ["flows"] = "Qodalis.Cli.Plugin.Flows", ["flows-efcore"] = "Qodalis.Cli.Plugin.Flows.EfCore", ["identity"] = "Qodalis.Cli.Plugin.Identity", ["identity-github"] = "Qodalis.Cli.Plugin.Identity.GitHub",
        ["jobs"] = "Qodalis.Cli.Plugin.Jobs", ["jobs-efcore"] = "Qodalis.Cli.Plugin.Jobs.EfCore", ["logs-seq"] = "Qodalis.Cli.Plugin.Logs.Seq",
        ["messaging"] = "Qodalis.Cli.Plugin.Messaging", ["messaging-efcore"] = "Qodalis.Cli.Plugin.Messaging.EfCore", ["messaging-fcm"] = "Qodalis.Cli.Plugin.Messaging.Fcm",
        ["messaging-resend"] = "Qodalis.Cli.Plugin.Messaging.Resend", ["messaging-smtp"] = "Qodalis.Cli.Plugin.Messaging.Smtp", ["messaging-telegram"] = "Qodalis.Cli.Plugin.Messaging.Telegram",
        ["portal"] = "Qodalis.Cli.Plugin.Portal", ["public-api"] = "Qodalis.Cli.Plugin.PublicApi", ["public-api-efcore"] = "Qodalis.Cli.Plugin.PublicApi.EfCore",
        ["reports"] = "Qodalis.Cli.Plugin.Reports", ["reports-efcore"] = "Qodalis.Cli.Plugin.Reports.EfCore", ["reports-pdf"] = "Qodalis.Cli.Plugin.Reports.Pdf", ["reports-xlsx"] = "Qodalis.Cli.Plugin.Reports.Xlsx",
        ["secrets-aws"] = "Qodalis.Cli.Plugin.Secrets.Aws",
        ["secrets-azure"] = "Qodalis.Cli.Plugin.Secrets.Azure",
        ["secrets-hashicorp"] = "Qodalis.Cli.Plugin.Secrets.HashiCorp",
        ["tasks"] = "Qodalis.Cli.Plugin.Tasks", ["tasks-efcore"] = "Qodalis.Cli.Plugin.Tasks.EfCore",
        ["users"] = "Qodalis.Cli.Plugin.Users", ["users-efcore"] = "Qodalis.Cli.Plugin.Users.EfCore", ["weather"] = "Qodalis.Cli.Plugin.Weather",
    };

    private static readonly IReadOnlySet<string> OfficialAssemblyNames = new HashSet<string>(OfficialAssemblies.Values, StringComparer.Ordinal) { "Qodalis.Cli" };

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
    public static string? KeyOf(CliEventSubscriber s) => s.Kind switch
    {
        CliEventSubscriberKinds.Flow or CliEventSubscriberKinds.Job => s.Id == null ? null : $"{s.Kind}~{Part(s.Id)}",
        CliEventSubscriberKinds.FlowWait => s.Id == null ? null : $"flow-wait~{Part(s.Id)}~{Part(s.Pattern)}",
        CliEventSubscriberKinds.Socket => $"socket~{Part(s.Pattern)}",
        _ => !string.IsNullOrEmpty(s.Group) ? Part(s.Group) : $"{Part(s.Source)}~{Part(s.Pattern)}",
    };

    /// <summary>
    /// The list over entries already collected: an entry whose flow or job the caller may not read loses id, title, link and key first (so nothing hidden
    /// can be searched or ordered by); handlers with the same key are listed once, <c>count</c> being how many share it (the
    /// first title is kept); then <c>type</c> (the bus's matching rule), <c>kind</c> and <c>q</c> (pattern, title, id, source, group) filter; the order is
    /// kind, pattern, title; then the page.
    /// </summary>
    public static (IReadOnlyList<CliEventSubscriber> Items, int Total) Query(IEnumerable<CliEventSubscriber> entries, CliEventSubscribersQuery query, Func<string, bool> can)
    {
        var needle = query.Q?.Trim().ToLowerInvariant() ?? "";
        var visible = new List<CliEventSubscriber>();
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            CliEventSubscriber shown;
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
            if (shown.Kind == CliEventSubscriberKinds.Handler && shown.Key != null && byKey.TryGetValue(shown.Key, out var at))
            {
                var first = visible[at];
                visible[at] = first with { Count = (first.Count ?? 1) + (shown.Count ?? 1) };
                continue;
            }
            if (shown.Kind == CliEventSubscriberKinds.Handler && shown.Key != null) byKey[shown.Key] = visible.Count;
            visible.Add(shown);
        }
        var filtered = visible
            .Where(s => string.IsNullOrEmpty(query.Type) || CliEventPattern.Matches(query.Type, s.Pattern))
            .Where(s => string.IsNullOrEmpty(query.Kind) || s.Kind == query.Kind)
            .Where(s => needle.Length == 0 || new[] { s.Pattern, s.Title, s.Id, s.Source, s.Group }.Any(v => v != null && v.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)))
            .OrderBy(s => KindRank(s.Kind))
            .ThenBy(s => s.Pattern, StringComparer.Ordinal)
            .ThenBy(s => s.Title ?? "", StringComparer.Ordinal)
            .ToList();
        return ([.. filtered.Skip((query.Page - 1) * query.Size).Take(query.Size)], filtered.Count);
    }

    private static int KindRank(string kind) => CliEventSubscriberKinds.All.ToList().IndexOf(kind);
}
