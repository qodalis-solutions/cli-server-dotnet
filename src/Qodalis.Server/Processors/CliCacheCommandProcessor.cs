using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Cache;
using Qodalis.Server.Security;

namespace Qodalis.Server.Processors;

/// <summary>
/// <c>cache</c>: <c>cache stats [--namespace]</c> and <c>cache keys [--namespace] [--q] [--page] [--size]</c> need <c>cache:read</c>; <c>cache get &lt;key&gt;</c> and
/// <c>cache clear (--key | --tag | --namespace | --all) [--yes]</c> need <c>cache:manage</c> (contract section 14). Registered by the server.
/// </summary>
public sealed class CliCacheCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    private readonly Func<QdCacheApi?> _api;
    private readonly Func<QdPrincipal?> _caller;

    public CliCacheCommandProcessor(Func<QdCacheApi?> api, Func<QdPrincipal?>? caller = null)
    {
        _api = api;
        _caller = caller ?? (() => null);
        Processors =
        [
            new Sub("stats", "The cache's backend, size and counters per namespace", [QdRoutePolicy.CacheRead], [P("namespace", "Only this namespace"), P("store", "main (default), memory (this copy's level in two-level mode) or local"), P("json", "Print the result as JSON", CommandParameterType.Boolean)], Stats),
            new Sub("keys", "The keys of a namespace (cache keys [--namespace <n>] [--q <text>])", [QdRoutePolicy.CacheRead],
                [P("namespace", "Only this namespace"), P("store", "main (default), memory or local"), P("q", "Text in the key"), P("page", "Page, from 1", CommandParameterType.Number), P("size", "Rows per page (1 to 100)", CommandParameterType.Number), P("json", "Print the result as JSON", CommandParameterType.Boolean)], Keys),
            new Sub("get", "One entry with its value (cache get <key>)", [QdRoutePolicy.CacheManage], [P("key", "The key"), P("store", "main (default), memory or local")], Get),
            new Sub("clear", "Deletes entries (cache clear --key <k> | --tag <t> | --namespace <n> | --all)", [QdRoutePolicy.CacheManage],
                [P("store", "main (default), memory or local: memory and local clear this copy only"), P("key", "One key"), P("tag", "Every entry of a tag"), P("namespace", "A whole namespace"), P("all", "Everything", CommandParameterType.Boolean), P("registered", "Empty a cache a plugin keeps in its own process (see `cache stats`), on this copy only"), P("yes", "Do not ask to confirm", CommandParameterType.Boolean)], Clear),
        ];
    }

    private static CliCommandParameterDescriptor P(string name, string description, CommandParameterType type = CommandParameterType.String) => new() { Name = name, Description = description, Type = type };

    public override string Command { get; set; } = "cache";
    public override string Description { get; set; } = "The server's cache: statistics, keys, entries and clearing";
    public override string? Module { get; set; } = "cache";
    public override string? Icon { get; set; } = "🗃️";
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>Without a sub-command: the statistics (the root has no permission of its own, so it is checked here).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        if (_caller() is { } principal && !principal.Can(QdRoutePolicy.CacheRead))
        {
            output.Error($"Error: forbidden: missing permission {QdRoutePolicy.CacheRead}");
            return Task.FromResult(1);
        }
        return Stats(command, output, cancellationToken);
    }

    private QdCacheApi Api() => _api() ?? throw new InvalidOperationException("the cache is not available");

    private static string? Arg(CliProcessCommand c, string name) => CliEventsCommandProcessor.Arg(c, name);

    private static string? Text(CliProcessCommand c, string name) => Arg(c, name) is { Length: > 0 } v && v != "true" ? v : null;

    private static bool Flag(CliProcessCommand c, string name) => CliEventsCommandProcessor.Flag(c, name);

    private static int Int(CliProcessCommand c, string name, int fallback, int min, int max) =>
        int.TryParse(Arg(c, name), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= min && n <= max ? n : fallback;

    private static string Kb(long bytes) => bytes < 1024 ? $"{bytes} B" : bytes < 1024 * 1024 ? $"{bytes / 1024.0:F1} KB" : $"{bytes / 1024.0 / 1024.0:F1} MB";

    private async Task<int> Stats(CliProcessCommand c, ICliOutput o, CancellationToken ct)
    {
        var store = Text(c, "store");
        QdCacheStats stats;
        try
        {
            stats = await Api().StatsAsync(store);
        }
        catch (QdCacheApiException e) { o.Error($"Error: {e.Message}"); return 1; }
        var only = Arg(c, "namespace") is { Length: > 0 } n && n != "true" ? n : null;
        var rows = stats.Namespaces.Where(x => only == null || x.Name == only).ToList();
        if (Flag(c, "json")) { o.Json(new { stats.Backend, stats.Shared, stats.Lists, stats.Entries, stats.Bytes, stats.MaxEntries, stats.MaxBytes, stats.DefaultTtl, namespaces = rows, stores = stats.Stores }); return 0; }
        o.Text($"Store {store ?? "main"}: {stats.Backend} ({(stats.Shared ? "shared" : "this copy only")}), {stats.Entries} entries, {Kb(stats.Bytes)}, default ttl {stats.DefaultTtl} s");
        var registered = stats.Stores.Where(x => x.Kind == "registered").ToList();
        if (stats.Stores.Count - registered.Count > 1) o.Text("Stores: " + string.Join(", ", stats.Stores.Where(x => x.Kind != "registered").Select(x => $"{x.Id} ({x.Kind}, {x.Entries} entries)")));
        if (rows.Count == 0) o.Info("No namespaces.");
        else
            o.Table(rows.Select(x => new object?[] { x.Name, x.Entries, Kb(x.Bytes), x.Hits, x.Misses, x.Hits + x.Misses == 0 ? "" : $"{100.0 * x.Hits / (x.Hits + x.Misses):F0}%", x.Evictions }),
                [Col.Code("Namespace"), Col.Text("Entries"), Col.Text("Size"), Col.Text("Hits"), Col.Text("Misses"), Col.Text("Hit rate"), Col.Text("Evictions")]);
        if (only == null && store == null && registered.Count > 0)
        {
            o.Info("Kept in this process (registered by plugins, this copy only):");
            o.Table(registered.Select(x => new object?[] { x.Id, x.Title, x.Entries, Kb(x.Bytes), x.Hits + x.Misses == 0 ? "" : $"{100.0 * x.Hits / (x.Hits + x.Misses):F0}%", x.CanClear == true ? "yes" : "" }),
                [Col.Code("Name"), Col.Text("What"), Col.Text("Entries"), Col.Text("Size"), Col.Text("Hit rate"), Col.Text("Clearable")]);
        }
        return 0;
    }

    private async Task<int> Keys(CliProcessCommand c, ICliOutput o, CancellationToken ct)
    {
        var (page, size) = (Int(c, "page", 1, 1, 1_000_000), Int(c, "size", 20, 1, 100));
        var ns = Arg(c, "namespace") is { Length: > 0 } n && n != "true" ? n : null;
        var q = Arg(c, "q") is { Length: > 0 } t && t != "true" ? t : null;
        (IReadOnlyList<Qodalis.Server.Abstractions.Cache.QdCacheKeyInfo> items, int total) found;
        try
        {
            found = await Api().KeysAsync(Text(c, "store"), ns, q, page, size);
        }
        catch (QdCacheApiException e) { o.Error($"Error: {e.Message}"); return 1; }
        var (items, total) = found;
        if (Flag(c, "json")) { o.Json(new { items, total }); return 0; }
        if (items.Count == 0) { o.Info("No keys."); return 0; }
        o.Table(items.Select(k => new object?[] { k.Key, k.Bytes, k.ExpiresAt, string.Join(", ", k.Tags) }), [Col.Code("Key"), Col.Text("Bytes"), Col.Text("Expires"), Col.Text("Tags")],
            new CliTableOptions { Page = new QdPageRequest((page - 1) * size, size), Total = total });
        return 0;
    }

    private async Task<int> Get(CliProcessCommand c, ICliOutput o, CancellationToken ct)
    {
        var key = Arg(c, "key") is { Length: > 0 } k && k != "true" ? k : c.Value;
        try
        {
            var entry = await Api().EntryAsync(Text(c, "store"), key);
            var tags = entry.Tags.Count > 0 ? ", tags " + string.Join(", ", entry.Tags) : "";
            if (entry.Private == true)
            {
                // As the Node server's command: one line, the value never shown
                o.Text($"{entry.Key}: private, {entry.Bytes} bytes, expires {entry.ExpiresAt}{tags}; its value is never shown");
                return 0;
            }
            o.Text($"{entry.Key}  {entry.Bytes} bytes, expires {entry.ExpiresAt}{tags}");
            o.Text(entry.Value + (entry.Truncated == true ? " ..." : ""));
            return 0;
        }
        catch (QdCacheApiException e) { o.Error($"Error: {e.Message}"); return 1; }
    }

    private async Task<int> Clear(CliProcessCommand c, ICliOutput o, CancellationToken ct)
    {
        string? Text(string name) => Arg(c, name) is { Length: > 0 } v && v != "true" ? v : null;
        var all = Flag(c, "all");
        try
        {
            if (Text("registered") is { } registered)
            {
                // It deletes entries: confirmed with --yes, as on the Node server
                if (!Flag(c, "yes")) { o.Error("Error: this deletes cache entries: add --yes to confirm"); return 1; }
                var cleared = await Api().ClearAsync(null, Text("key"), Text("tag"), Text("namespace"), all, _caller(), registered);
                o.Success($"Cleared {registered}: {cleared} {(cleared == 1 ? "entry" : "entries")} on this copy.");
                return 0;
            }
            var deleted = await Api().ClearAsync(Text("store"), Text("key"), Text("tag"), Text("namespace"), all, _caller());
            o.Success($"Deleted {deleted} {(deleted == 1 ? "entry" : "entries")}.");
            return 0;
        }
        catch (QdCacheApiException e) { o.Error($"Error: {e.Message}"); return 1; }
    }

    private sealed class Sub(string name, string description, string[] permissions, IEnumerable<ICliCommandParameterDescriptor> parameters, Func<CliProcessCommand, ICliOutput, CancellationToken, Task<int>> run)
        : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = name;
        public override string Description { get; set; } = description;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = permissions;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = parameters;
        // The cache command reads; deleting entries is its one sub-command that cannot be undone
        public override bool? Destructive { get; set; } = name == "clear" ? true : null;
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => run(command, output, cancellationToken);
    }
}
