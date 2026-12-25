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
    /// The short sources the server's own code stamps besides <c>core</c> (the cache, and the flows, jobs and identity plugins, which use their id). The other plugins of
    /// this repository stamp their assembly name, which starts with <see cref="OfficialPrefix"/>.
    /// </summary>
    public static readonly IReadOnlySet<string> OfficialSources = new HashSet<string>(StringComparer.Ordinal) { "core", "cache", "cache-redis", "flows", "jobs", "identity" };

    /// <summary>The assembly-name prefix of the official packages (the .NET equivalent of Node's <c>@qodalis/</c> scope).</summary>
    public const string OfficialPrefix = "Qodalis.Cli";

    /// <summary>
    /// Whether a <c>system</c> claim of <paramref name="source"/> is honoured: the core, its short ids and the official packages (<c>Qodalis.Cli</c> and <c>Qodalis.Cli.*</c>,
    /// the assembly names the official plugins stamp). Any other plugin's claim is dropped, its title kept.
    /// </summary>
    public static bool MaySetSystem(string source) =>
        OfficialSources.Contains(source) || source == OfficialPrefix || source.StartsWith(OfficialPrefix + ".", StringComparison.Ordinal);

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
