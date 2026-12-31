using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Site;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A source failed, is gone, or the collection is not one the site may use: what a region shows as "unavailable" and an item page as 503.</summary>
public sealed class SiteSourceUnavailableException(string message) : Exception(message);

/// <summary>A collection a server offers, with where it comes from.</summary>
public sealed record OfferedCollection(string Id, string Source, string Collection, string Label, string? KeyField, IReadOnlyList<SiteCollectionField> Fields, string? FormId = null);

/// <summary>What <see cref="SiteData"/> needs.</summary>
public sealed class SiteDataOptions
{
    public required ISiteStore Store { get; init; }

    /// <summary>The sources other plugins share (<c>site.sources:&lt;id&gt;</c>), looked up on every use.</summary>
    public Func<IReadOnlyList<ISiteDataSource>> Sources { get; init; } = () => [];

    /// <summary>The data explorer service, when the server has one.</summary>
    public Func<IQdDataExplorerService?> Explorer { get; init; } = () => null;

    /// <summary>The most rows fetched of a collection (1 to 5000).</summary>
    public Func<int> MaxRows { get; init; } = () => 1000;

    /// <summary>How long rows are kept per process; 0: not at all.</summary>
    public Func<int> CacheSeconds { get; init; } = () => 30;

    public TimeProvider Time { get; init; } = TimeProvider.System;
    public ILogger? Logger { get; init; }
}

/// <summary>
/// Dynamic data of the sites (port of the Node plugin's <c>SiteData</c>): what the server offers (built-in data sets and form collections, sources other plugins share),
/// what a site may use (its <c>dataCollections</c> and its own forms), and the rows, kept <c>dataCacheSeconds</c> per process and dropped on <c>site:data-changed</c> and on
/// this plugin's own writes. One fetch per collection at a time (rule 12c), what a site may use is worked out once (12d), a drop during a fetch is not lost (12e), item
/// lookups are kept like rows (12g) and a failing source is logged once a minute (12j).
/// </summary>
public sealed class SiteData
{
    /// <summary>The built-in sources: a collection per data set, and a collection per form of the site that has public fields. External sources cannot use these ids.</summary>
    public const string DatasetsSource = "datasets";
    public const string FormsSource = "forms";

    /// <summary>Columns of a form's collection that are the submission's own.</summary>
    public static readonly string[] ReservedFormColumns = ["id", "createdAt"];

    /// <summary>At most this many item lookups are kept, the oldest out first.</summary>
    public const int MaxItems = 2000;

    private sealed record Entry<T>(long At, T Value);

    private sealed record AllowedEntry(long At, IReadOnlyDictionary<string, OfferedCollection> Value, string Signature);

    private readonly SiteDataOptions _options;
    private readonly object _lock = new();
    private readonly Dictionary<string, Entry<IReadOnlyList<SiteRow>>> _rowCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Entry<IReadOnlyList<SiteCollection>>> _sourceCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<IReadOnlyList<SiteRow>>> _inflight = new(StringComparer.Ordinal);
    // insertion order is the age: a Dictionary does not keep it, a list of keys does
    private readonly Dictionary<string, Entry<SiteRow?>> _itemCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _itemOrder = new();
    private readonly Dictionary<string, AllowedEntry> _allowedCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _generations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _warned = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Task<IReadOnlyList<SiteCollection>>> _sourceInflight = new(StringComparer.Ordinal);
    private int _epoch;
    // bumped by every Invalidate (scoped ones too): a computation that started before a drop does not store its result (allowed maps, source lists)
    private long _drops;

    public SiteData(SiteDataOptions options)
    {
        _options = options;
    }

    private long NowMs => _options.Time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>A key that may reach a source: <c>[A-Za-z0-9._~-]{1,200}</c>, and not made only of dots (<c>.</c> and <c>..</c> are path segments).</summary>
    public static bool IsSiteKey(string? key) => key != null && SiteDataConstants.KeyPattern.IsMatch(key) && !key.All(c => c == '.');

    // ---------------------------------------------------------------- cache

    /// <summary>
    /// Drops what is cached: everything, or only the entries of a source (and collection). A fetch under way is not joined by later requests and does not store its rows.
    /// </summary>
    public void Invalidate(string? source = null, string? collection = null)
    {
        lock (_lock)
        {
            _drops++;
            _allowedCache.Clear();
            if (string.IsNullOrEmpty(source))
            {
                _epoch++;
                _sourceInflight.Clear();
                _rowCache.Clear();
                _sourceCache.Clear();
                _inflight.Clear();
                _itemCache.Clear();
                _itemOrder.Clear();
                return;
            }
            bool Matches(string key) => collection != null && collection != "" ? key == $"{source}/{collection}" : key.StartsWith($"{source}/", StringComparison.Ordinal);
            foreach (var key in _rowCache.Keys.Where(Matches).ToList()) _rowCache.Remove(key);
            foreach (var key in _inflight.Keys.Where(Matches).ToList()) _inflight.Remove(key);
            foreach (var key in _itemCache.Keys.Where(k => Matches(k.Split('\0')[0])).ToList()) RemoveItem(key);
            // a fetch under way is told apart by its generation: it does not store what it fetched before the drop
            var gen = !string.IsNullOrEmpty(collection) ? $"{source}/{collection}" : $"{source}/";
            _generations[gen] = _generations.GetValueOrDefault(gen) + 1;
            _sourceCache.Remove(source);
            _sourceInflight.Remove(source);
        }
    }

    private void RemoveItem(string key)
    {
        if (_itemCache.Remove(key)) _itemOrder.Remove(key);
    }

    /// <summary>The cache version of a key: the epoch and the generations of the collection and of its source. Call under the lock.</summary>
    private string Version(string key)
    {
        var source = key[..(key.IndexOf('/') + 1)];
        return $"{_epoch}:{_generations.GetValueOrDefault(key)}:{_generations.GetValueOrDefault(source)}";
    }

    private string VersionLocked(string key)
    {
        lock (_lock) return Version(key);
    }

    /// <summary>A failure of a source is logged, at most once a minute for each collection; the visitor never sees it.</summary>
    private void WarnOnce(string key, string message)
    {
        var now = NowMs;
        lock (_lock)
        {
            if (_warned.TryGetValue(key, out var last) && now - last < 60_000) return;
            if (_warned.Count > 1000) _warned.Clear();
            _warned[key] = now;
        }
        _options.Logger?.LogWarning("{Message}", message);
    }

    private bool Fresh(long? at)
    {
        var seconds = _options.CacheSeconds();
        return at != null && seconds > 0 && NowMs - at.Value < seconds * 1000L;
    }

    // ---------------------------------------------------------------- what is offered

    private IReadOnlyList<ISiteDataSource> ExternalSources()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { DatasetsSource, FormsSource };
        var result = new List<ISiteDataSource>();
        foreach (var s in _options.Sources())
        {
            if (s == null || s.Id == null || !SiteDataConstants.SourceIdPattern.IsMatch(s.Id) || !seen.Add(s.Id)) continue;
            result.Add(s);
        }
        return result;
    }

    /// <summary>The collections of an external source, each valid one; a source that fails or answers nonsense offers none.</summary>
    private Task<IReadOnlyList<SiteCollection>> ExternalCollectionsAsync(ISiteDataSource source)
    {
        lock (_lock)
        {
            if (_sourceCache.TryGetValue(source.Id, out var cached) && Fresh(cached.At)) return Task.FromResult(cached.Value);
            // one listing per source at a time; a drop removes it, so later requests start a new one and this one stores nothing
            if (_sourceInflight.TryGetValue(source.Id, out var running)) return running;
            var drops = _drops;
            var done = new TaskCompletionSource<IReadOnlyList<SiteCollection>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _sourceInflight[source.Id] = done.Task;
            _ = Task.Run(() => ListCollectionsAsync(source, drops, done));
            return done.Task;
        }
    }

    private async Task ListCollectionsAsync(ISiteDataSource source, long drops, TaskCompletionSource<IReadOnlyList<SiteCollection>> done)
    {
        var list = new List<SiteCollection>();
        try
        {
            var raw = await source.CollectionsAsync(CancellationToken.None);
            foreach (var c in raw ?? [])
                if (c != null && c.Id != null && SiteDataConstants.CollectionIdPattern.IsMatch(c.Id) && c.Fields != null) list.Add(CleanCollection(c));
        }
        catch (Exception ex)
        {
            WarnOnce($"{source.Id}/", $"site: the data source {source.Id} failed to list its collections: {ex.Message}");
        }
        lock (_lock)
        {
            if (drops == _drops) _sourceCache[source.Id] = new Entry<IReadOnlyList<SiteCollection>>(NowMs, list);
            if (_sourceInflight.TryGetValue(source.Id, out var current) && ReferenceEquals(current, done.Task)) _sourceInflight.Remove(source.Id);
        }
        done.TrySetResult(list);
    }

    private static SiteCollection CleanCollection(SiteCollection c)
    {
        var fields = c.Fields.Where(f => f != null && f.Name != null && SiteDataConstants.FieldNamePattern.IsMatch(f.Name)).Take(64)
            .Select(f => new SiteCollectionField(f.Name, f.Label ?? f.Name, f.Type)).ToList();
        var keyField = c.KeyField != null && fields.Any(f => f.Name == c.KeyField) ? c.KeyField : null;
        return new SiteCollection(c.Id, c.Label ?? c.Id, keyField, fields);
    }

    /// <summary>The collection of a data set.</summary>
    public static OfferedCollection DatasetCollection(DatasetRecord d) =>
        new($"{DatasetsSource}/{d.Id}", DatasetsSource, d.Id, d.Name, d.KeyField, d.Fields.Select(f => new SiteCollectionField(f.Name, string.IsNullOrEmpty(f.Label) ? f.Name : f.Label, f.Type)).ToList());

    /// <summary>The wire type of a form field as a collection field type (rule: text, email, tel, select → text; textarea → longtext; url, number, date; checkbox → boolean).</summary>
    private static SiteFieldType FormFieldType(string? type) => type switch
    {
        "url" => SiteFieldType.Url, "number" => SiteFieldType.Number, "date" => SiteFieldType.Date, "textarea" => SiteFieldType.LongText, "checkbox" => SiteFieldType.Boolean,
        _ => SiteFieldType.Text,
    };

    /// <summary>The collection of a form with public fields: those fields, then <c>id</c> (the key) and <c>createdAt</c>; null when the form has none.</summary>
    public static OfferedCollection? FormCollection(FormRecord form)
    {
        // id and createdAt are the submission's own and never public fields of the form (the save refuses them; one stored before the rule is ignored)
        var fields = new List<SiteCollectionField>();
        foreach (var name in form.PublicFields)
        {
            if (ReservedFormColumns.Contains(name)) continue;
            var field = form.Fields.OfType<JsonObject>().FirstOrDefault(f => Text(f["name"]) == name);
            if (field != null) fields.Add(new SiteCollectionField(name, Text(field["label"]) ?? name, FormFieldType(Text(field["type"]))));
        }
        if (fields.Count == 0) return null;
        fields.Add(new SiteCollectionField("id", "Id", SiteFieldType.Text));
        fields.Add(new SiteCollectionField("createdAt", "Created", SiteFieldType.Date));
        var id = form.Id.ToLowerInvariant();
        return new OfferedCollection($"{FormsSource}/{id}", FormsSource, id, form.Name, "id", fields, form.Id);
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>Everything the server offers a site: data sets (when the data explorer is there), external sources, and the forms of the site.</summary>
    public async Task<IReadOnlyList<OfferedCollection>> OfferedAsync(string siteId, CancellationToken ct = default)
    {
        var result = new List<OfferedCollection>();
        if (_options.Explorer() != null)
            foreach (var d in await _options.Store.AllDatasetsAsync(ct)) result.Add(DatasetCollection(d));
        foreach (var source in ExternalSources())
            foreach (var c in await ExternalCollectionsAsync(source))
                result.Add(new OfferedCollection($"{source.Id}/{c.Id}", source.Id, c.Id, string.IsNullOrEmpty(c.Label) ? c.Id : c.Label, c.KeyField, c.Fields));
        foreach (var form in await _options.Store.ListFormsAsync(siteId, ct))
            if (FormCollection(form) is { } c) result.Add(c);
        return result;
    }

    /// <summary>
    /// What a site may use now: its allow-list intersected with what is offered, plus its own form collections. Kept <c>dataCacheSeconds</c> per site (and dropped by every drop
    /// of the data cache and by a change of the site's list, which is part of the key), so a request works it out once, not once per collection.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, OfferedCollection>> AllowedAsync(SiteRecord site, CancellationToken ct = default)
    {
        var signature = $"{(_options.Explorer() != null ? 1 : 0)}|{string.Join(",", site.DataCollections)}";
        long drops;
        lock (_lock)
        {
            if (_allowedCache.TryGetValue(site.Id, out var cached) && cached.Signature == signature && Fresh(cached.At)) return cached.Value;
            drops = _drops;
        }
        var list = new HashSet<string>(site.DataCollections, StringComparer.Ordinal);
        var map = new Dictionary<string, OfferedCollection>(StringComparer.Ordinal);
        foreach (var c in await OfferedAsync(site.Id, ct))
            if (c.Source == FormsSource || list.Contains(c.Id)) map[c.Id] = c;
        lock (_lock)
            if (drops == _drops && _options.CacheSeconds() > 0) _allowedCache[site.Id] = new AllowedEntry(NowMs, map, signature);
        return map;
    }

    /// <summary>The collection as the engine's bundle and validation know it: <c>{ label, keyField, fields: [{ name, label, type }] }</c>.</summary>
    public static JsonObject Info(OfferedCollection c) => new()
    {
        ["label"] = c.Label, ["keyField"] = c.KeyField,
        ["fields"] = new JsonArray(c.Fields.Select(f => (JsonNode?)new JsonObject { ["name"] = f.Name, ["label"] = f.Label, ["type"] = SiteFieldTypes.Name(f.Type) }).ToArray()),
    };

    /// <summary><c>{ "&lt;source&gt;/&lt;collection&gt;": info }</c> of what the site may use, in a stable order (by id, ordinal).</summary>
    public async Task<JsonObject> BundleCollectionsAsync(SiteRecord site, CancellationToken ct = default)
    {
        var result = new JsonObject();
        foreach (var c in (await AllowedAsync(site, ct)).Values.OrderBy(c => c.Id, StringComparer.Ordinal)) result[c.Id] = Info(c);
        return result;
    }

    // ---------------------------------------------------------------- rows

    /// <summary>The rows of an allowed collection, coerced, at most <paramref name="limit"/> (default and cap: <c>dataMaxRows</c>). <paramref name="allowed"/> is what the request already worked out. Throws <see cref="SiteSourceUnavailableException"/>.</summary>
    public async Task<(IReadOnlyList<SiteRow> Rows, OfferedCollection Collection)> RowsAsync(SiteRecord site, string collectionId, int? limit = null,
        IReadOnlyDictionary<string, OfferedCollection>? allowed = null, CancellationToken ct = default)
    {
        allowed ??= await AllowedAsync(site, ct);
        if (!allowed.TryGetValue(collectionId, out var collection)) throw new SiteSourceUnavailableException($"the site may not use {collectionId}");
        var cap = Math.Max(1, _options.MaxRows());
        var rows = await FetchRowsAsync(collection, cap).WaitAsync(ct);
        return (limit == null ? rows : rows.Take(limit.Value).ToList(), collection);
    }

    /// <summary>One fetch per collection at a time: the others wait for it. Rows are stored only when no drop happened while they were fetched.</summary>
    private Task<IReadOnlyList<SiteRow>> FetchRowsAsync(OfferedCollection c, int cap)
    {
        lock (_lock)
        {
            if (_rowCache.TryGetValue(c.Id, out var cached) && Fresh(cached.At)) return Task.FromResult(cached.Value);
            if (_inflight.TryGetValue(c.Id, out var running)) return running;
            var version = Version(c.Id);
            // The fetch is run to the end whoever waits for it: it takes no caller's cancellation. It is registered under the lock (before another request can look) and
            // started outside it, so a source that answers at once never runs under the lock.
            var source = new TaskCompletionSource<IReadOnlyList<SiteRow>>(TaskCreationOptions.RunContinuationsAsynchronously);
            _inflight[c.Id] = source.Task;
            _ = Task.Run(() => RunFetchAsync(c, cap, version, source));
            return source.Task;
        }
    }

    private async Task RunFetchAsync(OfferedCollection c, int cap, string version, TaskCompletionSource<IReadOnlyList<SiteRow>> done)
    {
        try
        {
            IReadOnlyList<SiteRow> rows;
            try
            {
                var raw = await FetchRawAsync(c, cap);
                rows = raw.Take(cap).Select(r => CoerceRow(r, c.Fields)).ToList();
            }
            catch (Exception ex)
            {
                WarnOnce(c.Id, $"site: the collection {c.Id} is unavailable: {ex.Message}");
                throw ex is SiteSourceUnavailableException ? ex : new SiteSourceUnavailableException($"{c.Id}: {ex.Message}");
            }
            lock (_lock)
                if (Version(c.Id) == version) _rowCache[c.Id] = new Entry<IReadOnlyList<SiteRow>>(NowMs, rows);
            done.TrySetResult(rows);
        }
        catch (Exception ex)
        {
            done.TrySetException(ex);
        }
        finally
        {
            lock (_lock)
                if (_inflight.TryGetValue(c.Id, out var current) && ReferenceEquals(current, done.Task)) _inflight.Remove(c.Id);
        }
    }

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> FetchRawAsync(OfferedCollection c, int cap)
    {
        if (c.Source == DatasetsSource) return await DatasetRowsAsync(c, cap);
        if (c.Source == FormsSource)
        {
            // moderation on (the default): approved ones only; off: every one that is not spam or rejected
            var form = await _options.Store.GetFormAsync(c.FormId!);
            var page = form is { Moderation: false }
                ? await _options.Store.ListSubmissionsInAsync(c.FormId!, SiteConstants.PublicUnmoderated, 0, cap)
                : await _options.Store.ListSubmissionsAsync(c.FormId!, "approved", 0, cap);
            return page.Items.Select(s => FormRow(s)).ToList();
        }
        var source = ExternalSources().FirstOrDefault(s => s.Id == c.Source) ?? throw new SiteSourceUnavailableException($"the source {c.Source} is not there");
        return (await source.RowsAsync(c.Collection, cap, CancellationToken.None)).Select(r => (IReadOnlyDictionary<string, object?>)r).ToList();
    }

    private static IReadOnlyDictionary<string, object?> FormRow(SubmissionRecord s)
    {
        var row = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (k, v) in s.Data) row[k] = JsonValueOf(v);
        row["id"] = s.Id;
        row["createdAt"] = s.CreatedAt;
        return row;
    }

    private static object? JsonValueOf(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<double>(out var d) => d,
        _ => null,
    };

    private async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> DatasetRowsAsync(OfferedCollection c, int cap)
    {
        var explorer = _options.Explorer() ?? throw new SiteSourceUnavailableException("the data explorer is not there");
        var dataset = await _options.Store.GetDatasetAsync(c.Collection) ?? throw new SiteSourceUnavailableException("the data set is gone");
        // Trusted code, no caller; the explorer's own limits, masking and allowed objects apply, and it only ever reads
        var result = await explorer.ExecuteAsync(new QdDataExplorerRequest { Source = dataset.Source, Query = dataset.Query, MaxRows = cap, Origin = "site" }, CancellationToken.None);
        if (!result.Success) throw new SiteSourceUnavailableException(result.Error ?? "the query failed");
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        foreach (var r in MapResultRows(result.Columns, result.Rows))
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var f in c.Fields) row[f.Name] = FromSql(r.GetValueOrDefault(f.Name), f.Type);
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>One row by key: the source's <c>get</c>, else the row whose key field matches. Null: no such row. Kept like rows (a miss too).</summary>
    public async Task<SiteRow?> RowAsync(SiteRecord site, string collectionId, string key, IReadOnlyDictionary<string, OfferedCollection>? allowed = null, CancellationToken ct = default)
    {
        allowed ??= await AllowedAsync(site, ct);
        if (!allowed.TryGetValue(collectionId, out var collection)) throw new SiteSourceUnavailableException($"the site may not use {collectionId}");
        if (collection.KeyField == null || !IsSiteKey(key)) return null;
        var cacheKey = $"{collectionId}\0{key}";
        string version;
        lock (_lock)
        {
            if (_itemCache.TryGetValue(cacheKey, out var cached) && Fresh(cached.At)) return cached.Value;
            version = Version(collectionId);
        }
        SiteRow? row;
        try
        {
            row = await LookupAsync(collection, key);
        }
        catch (Exception ex)
        {
            WarnOnce(collectionId, $"site: the collection {collectionId} is unavailable: {ex.Message}");
            throw ex is SiteSourceUnavailableException ? ex : new SiteSourceUnavailableException($"{collectionId}: {ex.Message}");
        }
        lock (_lock)
        {
            if (Version(collectionId) == version && _options.CacheSeconds() > 0)
            {
                if (_itemCache.Count >= MaxItems && _itemOrder.First != null) RemoveItem(_itemOrder.First.Value);
                if (_itemCache.ContainsKey(cacheKey)) RemoveItem(cacheKey);
                _itemCache[cacheKey] = new Entry<SiteRow?>(NowMs, row);
                _itemOrder.AddLast(cacheKey);
            }
        }
        return row;
    }

    private async Task<SiteRow?> LookupAsync(OfferedCollection collection, string key)
    {
        if (collection.Source is not (DatasetsSource or FormsSource) && ExternalSources().FirstOrDefault(s => s.Id == collection.Source) is ISiteDataSourceLookup lookup)
        {
            var raw = await lookup.GetAsync(collection.Collection, key, CancellationToken.None);
            return raw == null ? null : CoerceRow(raw, collection.Fields);
        }
        if (collection.Source == FormsSource)
        {
            var s = await _options.Store.GetSubmissionAsync(key);
            // an item page answers only a submission of its own form that a public list shows (approved; with moderation off, anything but spam and rejected)
            var form = s == null ? null : await _options.Store.GetFormAsync(s.FormId);
            if (s == null || s.FormId != collection.FormId || !(form is { Moderation: false } ? SiteConstants.PublicUnmoderated.Contains(s.Status) : s.Status == "approved")) return null;
            return CoerceRow(FormRow(s), collection.Fields);
        }
        var rows = await FetchRowsAsync(collection, Math.Max(1, _options.MaxRows()));
        return rows.FirstOrDefault(r => KeyText(r.GetValueOrDefault(collection.KeyField!)) == key);
    }

    /// <summary>A value as text, as the key of an item (<c>String(value ?? '')</c>).</summary>
    private static string KeyText(object? value) => value switch
    {
        null => "",
        string s => s,
        bool b => b ? "true" : "false",
        double d => FormatNumber(d),
        IEnumerable<string> list => string.Join(",", list),
        _ => value.ToString() ?? "",
    };

    /// <summary>Runs a statement for the data set test: the columns and the first rows, as <paramref name="caller"/> (the explorer's rate limit and audit apply to the person; none: trusted code). Throws <see cref="SiteSourceUnavailableException"/>.</summary>
    public async Task<(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows)> TestQueryAsync(string source, string query, int take, CancellationToken ct = default, DataExplorerCaller? caller = null)
    {
        var explorer = _options.Explorer() ?? throw new SiteSourceUnavailableException("the data explorer is not there");
        var result = await explorer.ExecuteAsync(new QdDataExplorerRequest { Source = source, Query = query, MaxRows = take, Origin = "site", Caller = caller }, ct);
        if (!result.Success) throw new SiteSourceUnavailableException(result.Error ?? "the query failed");
        var rows = MapResultRows(result.Columns, result.Rows).Take(take).ToList();
        IReadOnlyList<string> columns = result.Columns ?? (rows.Count > 0 ? rows[0].Keys.ToList() : []);
        return (columns, rows.Select(r => (IReadOnlyDictionary<string, object?>)columns.ToDictionary(c => c, c => JsonSafe(r.GetValueOrDefault(c)))).ToList());
    }

    private static object? JsonSafe(object? value) => value switch
    {
        null or DBNull => null,
        DateTime d => IsoOf(d),
        DateTimeOffset o => SiteIds.Iso(o),
        string or bool or double or int or long or short or byte or sbyte or ushort or uint or ulong or float => value,
        decimal m => (double)m,
        _ => System.Text.Json.JsonSerializer.Serialize(value),
    };

    private static List<IReadOnlyDictionary<string, object?>> MapResultRows(IReadOnlyList<string>? columns, IEnumerable<object>? rows)
    {
        var result = new List<IReadOnlyDictionary<string, object?>>();
        foreach (var r in rows ?? [])
        {
            if (r is System.Collections.IDictionary dict)
            {
                var d = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (System.Collections.DictionaryEntry e in dict) d[e.Key.ToString()!] = e.Value;
                result.Add(d);
            }
            else if (r is IReadOnlyDictionary<string, object?> ro) result.Add(ro);
            else if (r is System.Collections.IEnumerable cells and not string)
            {
                var d = new Dictionary<string, object?>(StringComparer.Ordinal);
                var i = 0;
                var names = columns ?? [];
                foreach (var cell in cells)
                {
                    if (i < names.Count) d[names[i]] = cell;
                    i++;
                }
                result.Add(d);
            }
            else result.Add(new Dictionary<string, object?>());
        }
        return result;
    }

    // ---------------------------------------------------------------- coercion

    private static string StripNul(string s) => s.Contains('\0') ? s.Replace("\0", "") : s;

    private static bool IsNumber(object? v) => v is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static double? AsDouble(object? v)
    {
        var d = v switch
        {
            double x => x, float f => f, decimal m => (double)m, byte b => b, sbyte sb => sb, short s => s, ushort us => us, int i => i, uint ui => ui, long l => l, ulong ul => ul, _ => double.NaN,
        };
        return double.IsFinite(d) ? d : null;
    }

    /// <summary>A value of the type, or null when it does not fit (a source may be wrong: the site never trusts it).</summary>
    public static object? CoerceValue(object? value, SiteFieldType type)
    {
        if (value == null || value is DBNull) return null;
        switch (type)
        {
            case SiteFieldType.Number:
                return IsNumber(value) ? AsDouble(value) : null;
            case SiteFieldType.Boolean:
                return value is bool b ? b : null;
            case SiteFieldType.List:
                if (value is string) return null;
                if (value is IEnumerable<string> strings) return strings.Select(StripNul).ToList();
                if (value is IEnumerable<object?> items && items.All(x => x is string)) return items.Select(x => StripNul((string)x!)).ToList();
                return null;
            default:
                return value is string s ? StripNul(s) : null;
        }
    }

    /// <summary>The row with exactly the declared fields, each coerced.</summary>
    public static SiteRow CoerceRow(IReadOnlyDictionary<string, object?>? raw, IReadOnlyList<SiteCollectionField> fields)
    {
        var row = new SiteRow();
        foreach (var f in fields) row[f.Name] = raw != null && raw.TryGetValue(f.Name, out var v) ? CoerceValue(v, f.Type) : null;
        return row;
    }

    private static string IsoOf(DateTime d) => SiteIds.Iso(new DateTimeOffset(d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d));

    /// <summary>A number as JavaScript writes it as text (<c>String(5)</c> is <c>5</c>).</summary>
    public static string FormatNumber(double d) => d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("R", CultureInfo.InvariantCulture);

    private static readonly Regex NumericText = new(@"^-?[0-9]+(\.[0-9]+)?\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static bool IsTextType(SiteFieldType type) => type is SiteFieldType.Text or SiteFieldType.LongText or SiteFieldType.Markdown or SiteFieldType.Url or SiteFieldType.Image or SiteFieldType.Date;

    /// <summary>What SQL drivers hand back (long, DateTime, 0/1, numeric text) as the types a data set's fields name: only for data sets, whose columns an administrator maps.</summary>
    internal static object? FromSql(object? value, SiteFieldType type)
    {
        switch (value)
        {
            case null or DBNull:
                return null;
            case DateTime d:
                return IsoOf(d);
            case DateTimeOffset o:
                return SiteIds.Iso(o);
            case DateOnly d:
                return d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }
        if (type == SiteFieldType.Number && value is string n && NumericText.IsMatch(n.Trim()) && double.TryParse(n.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)) return parsed;
        if (type == SiteFieldType.Boolean && IsNumber(value) && AsDouble(value) is 0 or 1) return AsDouble(value) == 1;
        if (type == SiteFieldType.Boolean && value is string t && (t.Equals("true", StringComparison.OrdinalIgnoreCase) || t.Equals("false", StringComparison.OrdinalIgnoreCase))) return t.Equals("true", StringComparison.OrdinalIgnoreCase);
        if (IsTextType(type) && IsNumber(value) && AsDouble(value) is { } num) return FormatNumber(num);
        if (IsTextType(type) && value is bool flag) return flag ? "true" : "false";
        if (type == SiteFieldType.List && value is string csv) return csv.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        return value;
    }
}
