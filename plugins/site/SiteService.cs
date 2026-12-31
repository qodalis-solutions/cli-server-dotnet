using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The rules of the site plugin: sites, pages, menus, forms, uploads, publishing, redirects and visitor form posts. The port of the Node plugin's
/// <c>service.ts</c>: the same checks, codes, messages and answer shapes (every answer is a <see cref="JsonNode"/> with the keys of the Node answer;
/// errors are <see cref="SiteException"/>). The .NET server never renders a site: <see cref="PublishAsync"/> answers 409 <c>render_on_client</c>
/// and a build comes in through <see cref="CreateVersionAsync"/>.
/// </summary>
public sealed partial class SiteService
{
    private static readonly TimeSpan RoutingTtl = TimeSpan.FromSeconds(5);
    private static readonly string[] AdminFields = ["pathPrefix", "hosts", "baseUrl", "indexable", "dataCollections", "mediaFolder", "isolateHost"];
    private static readonly string[] DesignFields = ["name", "language", "title", "description", "logoMediaId", "faviconMediaId", "headerMenuId", "footerMenuId", "footerText", "theme", "header", "footer"];
    /// <summary>FROZEN (never rename): the prefix of the hash that identifies a visitor's address in stored submissions; a changed byte makes every stored hash unmatched.</summary>
    private const string IpHashPrefix = "qd-site:";
    private const int MaxActorLength = 200;
    private static readonly Regex PrefixPattern = new(@"^(/[a-z0-9][a-z0-9-]{0,62}){1,3}\z", RegexOptions.Compiled, SiteRegex.Timeout);
    private static readonly Regex HostPattern = new(@"^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)*\z", RegexOptions.Compiled, SiteRegex.Timeout);
    private static readonly Regex IdPattern = new(@"^[A-Za-z0-9_-]{1,64}\z", RegexOptions.Compiled, SiteRegex.Timeout);
    /// <summary>A collection of a site's allow-list: <c>&lt;source&gt;/&lt;collection&gt;</c>.</summary>
    private static readonly Regex CollectionPattern = new(@"^[a-z][a-z0-9-]{0,31}/[a-z0-9][a-z0-9-]{0,63}\z", RegexOptions.Compiled, SiteRegex.Timeout);

    private readonly SiteServiceOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger? _logger;
    private readonly object _routingLock = new();
    private (DateTimeOffset At, IReadOnlyList<RoutingEntry> Table, IReadOnlyList<RoutingEntry> Live)? _routing;
    private readonly Dictionary<string, KeyLock> _locks = new();

    /// <summary>How many per-key locks are alive (held or waited for): an entry is dropped when its last holder is done.</summary>
    internal int LiveLockCount { get { lock (_locks) return _locks.Count; } }

    public SiteService(SiteServiceOptions options)
    {
        _options = options;
        _time = options.TimeProvider ?? TimeProvider.System;
        _logger = options.Logger;
        // The ids of the bundled themes are taken before anything can register (they are in the names of the packaged files, `<id>-<version>.zip`): a pack cannot take one while the themes are still being installed
        foreach (var pack in options.BundledThemes ?? SiteBundledThemes.EmbeddedNames())
            if (BundledFileName.Match(pack.Name) is { Success: true } m) { _bundledIds.Add(m.Groups[1].Value); _knownThemeIds.Add(m.Groups[1].Value); }
        Blocks = options.Blocks ?? new SiteBlockPacks();
        Blocks.Now = () => _time.GetUtcNow();
        Blocks.Warn = m => _logger?.LogWarning("{Message}", m);
        Blocks.HasTheme = id => { lock (_knownThemeIds) return _knownThemeIds.Contains(id); };
        if (options.CapabilitiesOf != null) Blocks.CapabilitiesOf = options.CapabilitiesOf;
        if (options.DisabledBlockPacks != null) { Blocks.Disabled = options.DisabledBlockPacks; Blocks.SaveDisabled = options.SaveDisabledBlockPacks; }
        Blocks.OriginAllowed = async origin =>
        {
            try
            {
                // the whole origin, as a browser writes it (scheme, lower-case host, a port only when it is not the default): a site's own host names on http or https, and its base address
                return (await RoutingTableAsync()).Any(e => e.Hosts.Any(h => origin == $"https://{h}" || origin == $"http://{h}") || (e.BaseUrl.Length > 0 && origin == SiteService.OriginOf(e.BaseUrl)));
            }
            catch (Exception)
            {
                return false;
            }
        };
        Data = new SiteData(new SiteDataOptions
        {
            Store = options.Store, Sources = options.Sources ?? (() => []), Explorer = options.Explorer ?? (() => null), MaxRows = () => DataMaxRows, CacheSeconds = () => DataCacheSeconds,
            Time = _time, Logger = _logger,
        });
    }

    /// <summary>The block packs other plugins added to the builder (<c>site.blocks</c>).</summary>
    internal SiteBlockPacks Blocks { get; }

    /// <summary>Rows of the collections sites use: what is offered, allowed, fetched and cached.</summary>
    public SiteData Data { get; }

    /// <summary>Setting <c>dataMaxRows</c>, 1 to 5000.</summary>
    public int DataMaxRows => Math.Min(SiteLimits.MaxDataMaxRows, Math.Max(1, _options.DataMaxRows));

    /// <summary>Setting <c>dataCacheSeconds</c> (0: no cache).</summary>
    public int DataCacheSeconds => Math.Max(0, _options.DataCacheSeconds);

    /// <summary>Own writes that change rows: drops this process's cache and tells the other copies (<c>site:data-changed</c>).</summary>
    private async Task DataChangedAsync(string source, string? collection = null)
    {
        Data.Invalidate(source, collection);
        try
        {
            if (_options.PublishEvent != null)
            {
                var data = new JsonObject { ["source"] = source };
                if (collection != null) data["collection"] = collection;
                await _options.PublishEvent(Qodalis.Server.Abstractions.Site.SiteDataConstants.DataChangedEvent, data);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("site: publishing the event failed: {Message}", ex.Message);
        }
    }

    public ISiteStore Store => _options.Store;
    public SiteServiceOptions Options => _options;
    /// <summary>Always <c>client</c> here: the .NET server does not render sites.</summary>
    public string Render => "client";
    public long MaxUploadBytes => (long)Math.Round(_options.MaxUploadMb * 1024 * 1024, MidpointRounding.AwayFromZero);
    public int CacheSeconds => _options.CacheSeconds;

    private DateTimeOffset Now => _time.GetUtcNow();
    private string Iso() => SiteIds.Iso(Now);
    private static string NewId() => SiteIds.NewId();
    private static string? ActorName(SiteCaller caller) => string.IsNullOrEmpty(caller.Name) ? null : caller.Name.Length > MaxActorLength ? caller.Name[..MaxActorLength] : caller.Name;

    // ---------------------------------------------------------------- plumbing

    private sealed class KeyLock
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    /// <summary>The keys the current flow of calls holds (a lock is taken once per flow: asking again for a key the flow holds goes on, as the unit of a staged change takes its locks first and its steps ask again).</summary>
    private readonly AsyncLocal<ImmutableHashSet<string>?> _held = new();

    /// <summary>One at a time per key (publishing and address changes of a site, a form's rate limit), in this process. Re-entrant for the flow that holds the key.</summary>
    internal async Task<T> LockedAsync<T>(string key, Func<Task<T>> fn)
    {
        var held = _held.Value ?? ImmutableHashSet<string>.Empty;
        if (held.Contains(key)) return await fn();
        KeyLock entry;
        lock (_locks)
        {
            if (!_locks.TryGetValue(key, out entry!)) _locks[key] = entry = new KeyLock();
            entry.Users++;
        }
        await entry.Semaphore.WaitAsync();
        _held.Value = held.Add(key);
        try
        {
            return await fn();
        }
        finally
        {
            _held.Value = held;
            entry.Semaphore.Release();
            lock (_locks)
                if (--entry.Users == 0) _locks.Remove(key);
        }
    }

    /// <summary>Forgets the routing table (every write, and the event of another copy).</summary>
    public void InvalidateRouting()
    {
        lock (_routingLock)
        {
            _routing = null;
            _routingGeneration++;
            // a write went through: the store is there, no need to wait before reading again
            _routingRetryAt = default;
        }
    }

    /// <summary>The sites that have an active version, at most 5 seconds old.</summary>
    public async Task<IReadOnlyList<RoutingEntry>> RoutingTableAsync(CancellationToken ct = default) => (await RoutingTablesAsync(ct)).Live;

    /// <summary>Every site, the live ones and the isolated ones without a live version, at most 5 seconds old: the one snapshot the gate in front of the pipeline decides a request from (it reads the table once).</summary>
    internal async Task<IReadOnlyList<RoutingEntry>> FullRoutingTableAsync(CancellationToken ct = default) => (await RoutingTablesAsync(ct)).Table;

    /// <summary>The sites on a site-only host (<c>isolateHost</c>, with at least one host) of a snapshot.</summary>
    internal static IReadOnlyList<RoutingEntry> IsolatedSitesOf(IReadOnlyList<RoutingEntry> table) => table.Where(e => e.IsolateHost && e.Hosts.Count > 0).ToList();

    /// <summary>Every site of a snapshot that lists the host (the live ones and the isolated ones without a live version), for the gate of a site-only host.</summary>
    internal static IReadOnlyList<RoutingEntry> SitesOfHost(IReadOnlyList<RoutingEntry> table, string host) => table.Where(e => e.Hosts.Contains(host)).ToList();

    private static readonly TimeSpan RoutingRetry = TimeSpan.FromSeconds(5);

    private (IReadOnlyList<RoutingEntry> Table, IReadOnlyList<RoutingEntry> Live)? _routingGood;
    private Task<(IReadOnlyList<RoutingEntry> Table, IReadOnlyList<RoutingEntry> Live)>? _routingLoad;
    private DateTimeOffset _routingRetryAt;
    private int _routingGeneration;
    private bool _routingFailing;

    /// <summary>
    /// The routing table (at most 5 seconds old), read by one request at a time. The gate in front of the pipeline asks for it on every request, so a store that is down must not take the server down: the last good table
    /// is kept (a host known to be isolated stays isolated, any other request is served as before), the store is asked again no faster than every few seconds, the failure is one log line per window and the failing
    /// <c>site</c> entry of the health list, and when no table was ever read the answer is an empty one (everything passes).
    /// </summary>
    private async Task<(IReadOnlyList<RoutingEntry> Table, IReadOnlyList<RoutingEntry> Live)> RoutingTablesAsync(CancellationToken ct)
    {
        Task<(IReadOnlyList<RoutingEntry> Table, IReadOnlyList<RoutingEntry> Live)> load;
        TaskCompletionSource<(IReadOnlyList<RoutingEntry> Table, IReadOnlyList<RoutingEntry> Live)>? mine = null;
        int generation;
        lock (_routingLock)
        {
            if (_routing is { } cached && Now - cached.At < RoutingTtl) return (cached.Table, cached.Live);
            if (_routingLoad == null)
            {
                if (Now < _routingRetryAt) return _routingGood ?? ([], []);
                mine = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _routingLoad = mine.Task;
            }
            load = _routingLoad;
            generation = _routingGeneration;
        }
        // the request that found no read under way makes it (outside the lock); the others wait for its answer
        if (mine != null) mine.SetResult(await LoadRoutingAsync(generation));
        return await load.WaitAsync(ct);
    }

    private async Task<(IReadOnlyList<RoutingEntry> Table, IReadOnlyList<RoutingEntry> Live)> LoadRoutingAsync(int generation)
    {
        try
        {
            // the read belongs to every request waiting for it: one of them going away does not cancel it
            var table = await Store.RoutingTableAsync(CancellationToken.None);
            // a site that is isolated but has no live version is in the table for its hosts only; it serves nothing
            var live = table.Where(e => e.ActiveVersionId != "").ToList();
            bool recovered;
            lock (_routingLock)
            {
                if (generation == _routingGeneration) _routing = (Now, table, live);
                _routingGood = (table, live);
                _routingRetryAt = default;
                _routingLoad = null;
                recovered = _routingFailing;
                _routingFailing = false;
            }
            if (recovered) ReportRoutingHealth(null);
            return (table, live);
        }
        catch (Exception ex)
        {
            (IReadOnlyList<RoutingEntry> Table, IReadOnlyList<RoutingEntry> Live) good;
            lock (_routingLock)
            {
                _routingRetryAt = Now + RoutingRetry;
                _routingLoad = null;
                _routingFailing = true;
                good = _routingGood ?? ([], []);
            }
            _logger?.LogWarning("site: the routing table could not be read ({Message}); the last one is kept", ex.Message);
            ReportRoutingHealth(ex.Message);
            return good;
        }
    }

    /// <summary>The <c>site</c> entry of the health list: failing while the routing table cannot be read, ok again when it can (only after this failure: the entry also holds a bundled theme's failure).</summary>
    private void ReportRoutingHealth(string? error)
    {
        try
        {
            var health = _options.Health?.Invoke();
            health?.Register("site", "Site builder", "Sites, pages and themes");
            if (error == null) health?.ReportOk("site");
            else health?.ReportFailure("site", $"the site store cannot be read: {error}");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("site: the health list could not be told: {Message}", ex.Message);
        }
    }

    private sealed class Stage
    {
        public readonly List<Func<Task>> Audits = [];
        /// <summary>Rows to take back (only where the store is not transactional).</summary>
        public readonly List<Func<Task>> Undo = [];
        /// <summary>Files to remove: always, a transaction does not hold them.</summary>
        public readonly List<Func<Task>> UndoFiles = [];
    }

    private readonly AsyncLocal<Stage?> _stage = new();

    /// <summary>
    /// Runs a change that writes several things as one. On a database store everything it writes is one transaction (<see cref="ISiteStore.InTransactionAsync"/>): committed together or not at all, and what
    /// it audits waits until the commit. The files it wrote (media) are removed when it fails, also when the commit fails. On the memory store, which has no transaction, what it made (parts, forms, media rows, pages)
    /// is taken back in reverse order; a step that cannot be taken back is logged, never swallowed. Nested calls join the outer one. Nothing is audited for a change that did not happen.
    /// </summary>
    private async Task<T> StagedAsync<T>(Func<Task<T>> fn)
    {
        if (_stage.Value != null) return await fn();
        var stage = new Stage();
        T result = default!;
        _stage.Value = stage;
        try
        {
            await Store.InTransactionAsync(async () => result = await fn());
        }
        catch
        {
            _stage.Value = null;
            if (!Store.IsTransactional) await RunUndoAsync(stage.Undo);
            await RunUndoAsync(stage.UndoFiles);
            throw;
        }
        _stage.Value = null;
        foreach (var audit in stage.Audits) await audit();
        return result;
    }

    private async Task RunUndoAsync(List<Func<Task>> steps)
    {
        for (var i = steps.Count - 1; i >= 0; i--)
        {
            try { await steps[i](); }
            catch (Exception ex) { _logger?.LogWarning("site: taking back a change failed: {Error}", Qodalis.Server.Secrets.QdLogSafe.Failure(ex)); }
        }
    }

    /// <summary>What to do to take back a row written by the staged change when it fails (only on a store without transactions; nothing outside a staged change).</summary>
    private void OnUndo(Func<Task> undo) => _stage.Value?.Undo.Add(undo);

    /// <summary>What to do to remove a file the staged change wrote when it fails (always: a transaction does not hold files).</summary>
    private void OnUndoFile(Func<Task> undo) => _stage.Value?.UndoFiles.Add(undo);

    /// <summary>Runs <paramref name="work"/> (an event) after the staged change committed, with its audits; outside a staged change at once, not awaited (a subscriber cannot hold the site's lock).</summary>
    private void AfterCommit(Func<Task> work)
    {
        if (_stage.Value is { } stage) stage.Audits.Add(work);
        else _ = work();
    }

    private Task AuditAsync(string evt, SiteCaller caller, string target, string details, Dictionary<string, object?>? properties = null)
    {
        if (_stage.Value is { } stage)
        {
            stage.Audits.Add(() => AuditNowAsync(evt, caller, target, details, properties));
            return Task.CompletedTask;
        }
        return AuditNowAsync(evt, caller, target, details, properties);
    }

    private async Task AuditNowAsync(string evt, SiteCaller caller, string target, string details, Dictionary<string, object?>? properties = null)
    {
        InvalidateRouting();
        properties ??= new();
        if (_options.Changed != null)
        {
            try { await _options.Changed(evt, properties); }
            catch (Exception ex) { _logger?.LogWarning("site: change hook failed: {Message}", ex.Message); }
        }
        if (_options.Audit == null) return;
        try
        {
            var username = caller.Name ?? "system";
            await _options.Audit(new AuditEntry
            {
                Timestamp = Now.ToUnixTimeMilliseconds(), Event = evt, Username = username, UserId = caller.UserId, Actor = username, ActorId = caller.UserId,
                Target = target, Details = details, Properties = properties,
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("site: audit failed: {Message}", ex.Message);
        }
    }

    /// <summary>Throws 403 when the caller lacks the permission.</summary>
    public void Require(SiteCaller caller, string permission)
    {
        if (!caller.Can(permission)) throw new SiteException($"forbidden: missing permission {permission}", 403);
    }

    /// <summary>The controller checks <c>site:publish</c> before it reads a build upload (up to 20 MB).</summary>
    public void RequirePublish(SiteCaller caller) => Require(caller, SitePermissions.Publish);

    private static void RequireField(SiteCaller caller, string permission, string field)
    {
        if (!caller.Can(permission)) throw new SiteException($"forbidden: changing {field} needs permission {permission}", 403, field);
    }

    private static JsonObject Body(JsonNode? body) => body as JsonObject ?? throw new SiteException("the body must be a JSON object");

    private static bool ValidId(string id) => IdPattern.IsMatch(id);

    /// <summary>
    /// The message of an unknown site (or form): <c>&lt;what&gt; not found: &lt;given&gt;; &lt;label&gt;: name (id), …</c> for a caller who may read them (sorted by name, ordinal, ties by id; at most 10, then <c>, …</c>;
    /// an entry without a name is its id alone), <c>…; there are no &lt;label&gt;</c> when there is none, and only <c>&lt;what&gt; not found: &lt;given&gt;</c> when <paramref name="items"/> is null
    /// (the caller may not read them: nothing is said about what exists).
    /// </summary>
    public static string NotFoundWithList(string what, string given, string label, IReadOnlyCollection<(string Id, string Name)>? items)
    {
        if (items is null) return $"{what} not found: {given}";
        if (items.Count == 0) return $"{what} not found: {given}; there are no {label}";
        var shown = string.Join(", ", items.OrderBy(i => i.Name, StringComparer.Ordinal).ThenBy(i => i.Id, StringComparer.Ordinal).Take(10).Select(i => i.Name.Length > 0 ? $"{i.Name} ({i.Id})" : i.Id));
        return $"{what} not found: {given}; {label}: {shown}{(items.Count > 10 ? ", …" : "")}";
    }

    /// <summary>The error text of an unknown site for an MCP tool or a command (never for a visitor): names the sites the caller may read, nothing about them without <c>site:read</c>.</summary>
    public async Task<string> SiteNotFoundMessageAsync(string given, SiteCaller caller)
    {
        IReadOnlyCollection<(string Id, string Name)>? sites = caller.Can("site:read") ? [.. (await Store.ListSitesAsync()).Select(s => (s.Id, s.Name))] : null;
        return NotFoundWithList("site", given, "sites", sites);
    }

    private async Task<SiteRecord> RequireSiteAsync(string id)
    {
        var site = ValidId(id) ? await Store.GetSiteAsync(id) : null;
        return site ?? throw new SiteException("site not found", 404);
    }

    private async Task<(PageRecord Page, SiteRecord Site)> RequirePageAsync(string id)
    {
        var page = ValidId(id) ? await Store.GetPageAsync(id) : null;
        if (page == null) throw new SiteException("page not found", 404);
        return (page, await RequireSiteAsync(page.SiteId));
    }

    private static JsonObject Paged<T>(IReadOnlyList<T> all, IReadOnlyDictionary<string, string?>? query, Func<T, JsonNode?> map)
    {
        var (_, size, skip) = SiteValidation.PageParams(query);
        return new JsonObject { ["items"] = Arr(all.Skip(skip).Take(size).Select(map)), ["total"] = all.Count };
    }

    private static JsonArray Arr(IEnumerable<JsonNode?> items) => new(items.ToArray());
    private static JsonArray Arr(IEnumerable<string> items) => new(items.Select(i => (JsonNode?)i).ToArray());
    private static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

    // ---------------------------------------------------------------- info

    private static readonly Lazy<JsonNode> CatalogJson = new(() =>
    {
        using var stream = typeof(SiteService).Assembly.GetManifestResourceStream("site.catalog.json") ?? throw new InvalidOperationException("The embedded site catalogue is missing.");
        using var reader = new StreamReader(stream);
        return SiteDocuments.Parse(reader.ReadToEnd())!;
    });

    /// <summary><c>GET /info</c>.</summary>
    public JsonObject Info() => new()
    {
        ["engine"] = 1, ["engineVersion"] = SiteCatalog.EngineVersion(), ["render"] = Render, ["maxUploadBytes"] = MaxUploadBytes,
        ["mediaTypes"] = Arr(SiteMediaType.All),
    };

    /// <summary><c>GET /catalog</c>: the engine's block catalogue.</summary>
    public JsonNode Catalog() => CatalogJson.Value.DeepClone();

    /// <summary>The catalogue as the engine wrote it (not a copy): the block definitions, the script presets and <c>engineScripts</c>.</summary>
    internal static JsonNode CatalogNode() => CatalogJson.Value;

    /// <summary>Counts for the overview and the sidebar badge.</summary>
    public async Task<JsonObject> StatsAsync(CancellationToken ct = default)
    {
        var sites = await Store.CountSitesAsync(ct);
        var pages = await Store.CountPagesAsync(null, ct);
        var news = await Store.NewSubmissionCountAsync(ct);
        return new JsonObject { ["sites"] = sites, ["pages"] = pages, ["newSubmissions"] = news };
    }

    // ---------------------------------------------------------------- sites

    /// <summary>
    /// Whether the live pages are out of date: something that feeds them changed after the bundle of the live version was made, and they were not built again for it (the site's <c>SourceRevision</c> is higher than the
    /// live version's; after a rollback the older version's value counts). False without a live version. <paramref name="reread"/> reads the site's counter again (a save made a moment ago).
    /// </summary>
    private async Task<bool> RebuildNeededAsync(SiteRecord s, bool reread)
    {
        if (s.ActiveVersionId == null) return false;
        var live = await Store.GetVersionAsync(s.ActiveVersionId);
        var fresh = reread ? (await Store.GetSiteAsync(s.Id))?.SourceRevision ?? s.SourceRevision : s.SourceRevision;
        return live != null && fresh > (live.SourceRevision ?? 0);
    }

    private async Task<JsonObject> SiteJsonAsync(SiteRecord s, bool reread = true) => new()
    {
        ["rebuildNeeded"] = await RebuildNeededAsync(s, reread),
        ["id"] = s.Id, ["name"] = s.Name, ["pathPrefix"] = s.PathPrefix, ["hosts"] = Arr(s.Hosts), ["baseUrl"] = s.BaseUrl, ["language"] = s.Language, ["title"] = s.Title,
        ["description"] = s.Description, ["logoMediaId"] = s.LogoMediaId, ["faviconMediaId"] = s.FaviconMediaId, ["headerMenuId"] = s.HeaderMenuId, ["footerMenuId"] = s.FooterMenuId,
        ["footerText"] = s.FooterText, ["mediaFolder"] = s.MediaFolder, ["indexable"] = s.Indexable, ["theme"] = Clone(s.Theme), ["homePageId"] = s.HomePageId, ["header"] = s.Header, ["footer"] = s.Footer, ["dataCollections"] = Arr(s.DataCollections), ["activeVersionId"] = s.ActiveVersionId,
        ["isolateHost"] = s.IsolateHost, ["sharesConsoleAddress"] = SharesConsoleAddress(s), ["scriptsShareConsole"] = await ScriptsShareConsoleAsync(s),
        ["revision"] = s.Revision, ["createdAt"] = s.CreatedAt, ["updatedAt"] = s.UpdatedAt,
        ["themeId"] = s.ThemeId ?? BaseThemeId, ["themeVersion"] = s.ThemeVersion, ["themeScheme"] = s.ThemeScheme, ["scripts"] = s.Scripts.DeepClone(), ["consent"] = s.Consent.DeepClone(),
        ["maintenance"] = s.Maintenance == null ? null : new JsonObject { ["message"] = s.Maintenance.Message }, ["pageCount"] = await Store.CountPagesAsync(s.Id),
        ["url"] = s.BaseUrl != "" ? s.BaseUrl : s.PathPrefix != "" ? s.PathPrefix : "/",
    };

    public async Task<JsonObject> ListSitesAsync(IReadOnlyDictionary<string, string?>? query)
    {
        var (_, size, skip) = SiteValidation.PageParams(query);
        var q = SiteValidation.QueryString(query, "q") is { } text ? Qodalis.Server.Plugin.FileSystem.JsText.Lower(SiteValidation.JsTrim(text)) : "";
        var every = await Store.ListSitesAsync();
        // `q` is a part of the name, the path prefix or any host name (an empty `q` is no filter)
        var all = q == "" ? every : every.Where(s => new[] { s.Name, s.PathPrefix }.Concat(s.Hosts).Any(t => Qodalis.Server.Plugin.FileSystem.JsText.Lower(t).Contains(q, StringComparison.Ordinal))).ToList();
        var items = new List<JsonNode?>();
        foreach (var s in all.Skip(skip).Take(size)) items.Add(await SiteJsonAsync(s, false));
        return new JsonObject { ["items"] = Arr(items), ["total"] = all.Count };
    }

    /// <summary>One site, with the read-only <c>mediaFolderResolved</c>: the folder uploads go to right now (null without the Files service or a writable root).</summary>
    public async Task<JsonObject> GetSiteAsync(string id)
    {
        var site = await RequireSiteAsync(id);
        var json = await SiteJsonAsync(site);
        json["mediaFolderResolved"] = await MediaFolderResolvedAsync(site);
        json["themeScripts"] = await ThemeScriptStateAsync(site);
        json["packWarnings"] = await PackOriginWarningsAsync(site);
        return json;
    }

    private static string? ReadPrefix(JsonObject body)
    {
        var value = SiteValidation.Text(body, "pathPrefix", 200);
        if (value == null) return null;
        if (value == "") return "";
        if (!PrefixPattern.IsMatch(value)) throw new SiteException("pathPrefix must be empty or 1 to 3 segments like /blog (lowercase letters, digits and hyphens)", 400, "pathPrefix");
        var first = value.Split('/')[1];
        if (SiteConstants.ReservedPrefixSegments.Contains(first)) throw new SiteException($"pathPrefix cannot start with /{first}", 400, "pathPrefix", "reserved_prefix");
        return value;
    }

    private static List<string>? ReadHosts(JsonObject body)
    {
        if (!body.ContainsKey("hosts")) return null;
        var value = body["hosts"];
        if (value == null) return [];
        if (value is not JsonArray list) throw new SiteException("hosts must be a list of host names", 400, "hosts");
        var result = new List<string>();
        foreach (var node in list)
        {
            var item = SiteValidation.AsString(node) ?? throw new SiteException("hosts must be a list of host names", 400, "hosts");
            var host = SiteValidation.JsTrim(item).ToLowerInvariant();
            if (host == "" || host.Length > 253 || !HostPattern.IsMatch(host)) throw new SiteException($"\"{item}\" is not a host name (lowercase, without port)", 400, "hosts");
            if (!result.Contains(host)) result.Add(host);
        }
        if (result.Count > SiteLimits.MaxHosts) throw new SiteException($"at most {SiteLimits.MaxHosts} hosts", 400, "hosts");
        return result;
    }

    private static string? ReadBaseUrl(JsonObject body)
    {
        var value = SiteValidation.Text(body, "baseUrl", 500);
        if (string.IsNullOrEmpty(value)) return body.ContainsKey("baseUrl") ? "" : null;
        if (!SiteValidation.IsAbsoluteHttpUrl(value) || value.EndsWith('/')) throw new SiteException("baseUrl must be an absolute http or https URL without a trailing slash", 400, "baseUrl");
        return value;
    }

    /// <summary>The site that has the same address, if any: equal prefixes and either no hosts or a shared host.</summary>
    private async Task<SiteRecord?> FindClashAsync(string? id, string pathPrefix, IReadOnlyList<string> hosts)
    {
        foreach (var other in await Store.ListSitesAsync())
        {
            if (other.Id == id || other.PathPrefix != pathPrefix) continue;
            if (other.Hosts.Count == 0 || hosts.Count == 0 || other.Hosts.Any(hosts.Contains)) return other;
        }
        return null;
    }

    /// <summary>Two sites conflict when their prefixes are equal and either has no hosts or they share a host.</summary>
    private async Task CheckAddressAsync(string? id, string pathPrefix, IReadOnlyList<string> hosts)
    {
        if (await FindClashAsync(id, pathPrefix, hosts) != null)
            throw new SiteException("another site already has this address (path prefix and hosts)", 409, "pathPrefix", "address_taken");
    }

    /// <summary>
    /// <c>POST /sites/address-check</c>: checks an address without saving it, with the rules of the save path (the same readers, the same clash test). Answers
    /// <c>{ ok, addresses, errors, notes }</c>: every resulting address with its state (<c>served</c>, <c>host_not_allowed</c> when the server answers only the hosts it lists,
    /// <c>taken</c> by another site), the problems as <c>{ field, code, message }</c> and the notes (<c>console_root_redirect</c>).
    /// </summary>
    public async Task<JsonObject> CheckSiteAddressAsync(JsonNode? bodyNode, string origin)
    {
        if (bodyNode is not JsonObject body) throw new SiteException("the body must be a JSON object");
        var siteId = body["siteId"] is JsonValue sv && sv.TryGetValue<string>(out var sid) && sid != "" ? sid : null;
        if (siteId != null) await RequireSiteAsync(siteId);
        var errors = new JsonArray();
        var pathPrefix = "";
        List<string> hosts = [];
        void Attempt(Action read)
        {
            try
            {
                read();
            }
            catch (SiteException ex)
            {
                errors.Add(new JsonObject { ["field"] = ex.Field ?? "pathPrefix", ["code"] = ex.Code, ["message"] = ex.Message });
            }
        }
        Attempt(() => pathPrefix = ReadPrefix(body) ?? "");
        Attempt(() => hosts = ReadHosts(body) ?? []);
        var addresses = new JsonArray();
        if (errors.Count == 0)
        {
            var clash = await FindClashAsync(siteId, pathPrefix, hosts);
            if (clash != null) errors.Add(new JsonObject { ["field"] = "pathPrefix", ["code"] = "address_taken", ["message"] = $"the site \"{clash.Name}\" already has this address (path prefix and hosts)" });
            var policy = Options.Hosts?.Invoke();
            var originHost = origin.Contains("://", StringComparison.Ordinal) ? origin[(origin.IndexOf("://", StringComparison.Ordinal) + 3)..] : origin;
            foreach (var host in hosts.Count > 0 ? hosts : [originHost])
            {
                var takenBy = clash != null && (clash.Hosts.Count == 0 || hosts.Count == 0 || clash.Hosts.Contains(host)) ? clash : null;
                var state = takenBy != null ? "taken" : hosts.Count > 0 && policy is { Enforcing: true } && !policy.Knows(host) ? "host_not_allowed" : "served";
                var entry = new JsonObject { ["url"] = $"{(hosts.Count > 0 ? $"https://{host}" : origin)}{(pathPrefix == "" ? "/" : pathPrefix)}", ["host"] = host, ["state"] = state };
                if (takenBy != null) entry["takenBy"] = new JsonObject { ["id"] = takenBy.Id, ["name"] = takenBy.Name };
                addresses.Add(entry);
            }
        }
        // Notes: not problems, things the person should know about the address
        var notes = new JsonArray();
        if (errors.Count == 0 && pathPrefix == "" && Options.Root?.Invoke()?.ConsoleRedirect?.Invoke() == true) notes.Add("console_root_redirect");
        return new JsonObject { ["ok"] = errors.Count == 0, ["addresses"] = addresses, ["errors"] = errors, ["notes"] = notes };
    }

    /// <summary>The theme of a request, validated with the engine; a custom font must be a <c>font/woff2</c> upload of the site (<c>unknown_media</c> otherwise).</summary>
    private async Task<JsonObject?> ReadThemeAsync(JsonObject body, string? siteId = null)
    {
        var theme = body["theme"];
        if (theme == null) return null;
        var fonts = siteId == null ? [] : (await UsableMediaAsync(siteId)).Values.Where(m => m.ContentType == "font/woff2").Select(m => m.Id).ToList();
        var errors = SiteTheme.Validate(theme, fonts);
        if (errors.Count > 0) throw new SiteException("the theme is not valid", 400, "theme", "invalid_theme", new Dictionary<string, JsonNode?> { ["errors"] = SiteTheme.ErrorsJson(errors) });
        return (JsonObject)theme;
    }

    /// <summary><c>dataCollections</c>: a list of <c>&lt;source&gt;/&lt;collection&gt;</c> (at most 100, no repeats); what the sources offer is not checked here, a source may load later.</summary>
    private static List<string>? ReadDataCollections(JsonObject body)
    {
        if (!body.ContainsKey("dataCollections")) return null;
        var message = $"dataCollections must be a list of at most {SiteLimits.MaxDataCollections} collections like content/articles";
        if (body["dataCollections"] is not JsonArray list || list.Count > SiteLimits.MaxDataCollections) throw new SiteException(message, 400, "dataCollections");
        var result = new List<string>();
        foreach (var node in list)
        {
            if (SiteValidation.AsString(node) is not { } id || !CollectionPattern.IsMatch(id)) throw new SiteException(message, 400, "dataCollections");
            if (!result.Contains(id)) result.Add(id);
        }
        return result;
    }

    public async Task<JsonObject> CreateSiteAsync(JsonNode? bodyNode, SiteCaller caller, IReadOnlyList<string>? requestHosts = null)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Admin);
        var name = SiteValidation.Text(body, "name", 200, required: true)!;
        var pathPrefix = ReadPrefix(body) ?? "";
        var hosts = ReadHosts(body) ?? [];
        var baseUrl = ReadBaseUrl(body) ?? "";
        var language = SiteValidation.Language(SiteValidation.Text(body, "language", 35)) ?? "en";
        var titleText = SiteValidation.Text(body, "title", 200);
        var title = string.IsNullOrEmpty(titleText) ? name : titleText;
        var description = SiteValidation.Text(body, "description", 500) ?? "";
        var indexable = SiteValidation.Boolean(body, "indexable") ?? true;
        var isolateHost = SiteValidation.Boolean(body, "isolateHost") ?? false;
        CheckIsolation(isolateHost, hosts, requestHosts, true);
        var fromTheme = await ReadNewSiteThemeAsync(body);
        var theme = await ReadThemeAsync(body) is { } t ? (JsonObject)t.DeepClone()
            : fromTheme != null ? SiteThemeApply.KeepSiteOwn(SiteThemeApply.TokensOf(fromTheme.Manifest, fromTheme.Scheme), SiteTheme.DefaultTheme(), new HashSet<string>()).Tokens
            : SiteTheme.DefaultTheme();
        var now = Iso();
        var ofTheme = fromTheme != null && fromTheme.ThemeId != BaseThemeId;
        // One unit: the site, its home page, and what a theme adds (pages, parts, form, pictures) are written together; locks first (the theme, the addresses), the transaction opens inside them
        var (site, withTheme, warnings) = await StagedAsync(() => WithThemeLockAsync(fromTheme?.ThemeId, () => LockedAsync("addresses", async () =>
        {
            if (ofTheme && await ManifestOfAsync(fromTheme!.ThemeId) == null) throw new SiteException($"the theme \"{fromTheme.ThemeId}\" is not installed", 400, "themeId", "unknown_theme");
            await CheckAddressAsync(null, pathPrefix, hosts);
            var homeId = NewId();
            var siteId = NewId();
            var home = new PageRecord
            {
                Id = homeId, SiteId = siteId, ParentId = "", Slug = "", Title = name, Position = 0, Layout = "default",
                Document = (JsonObject)SiteTheme.Templates.First(x => x.Id == "blank").Document.DeepClone(),
                Status = "draft", Revision = 1, CreatedAt = now, UpdatedAt = now, CreatedBy = ActorName(caller), UpdatedBy = ActorName(caller),
            };
            var record = new SiteRecord
            {
                Id = siteId, Name = name, PathPrefix = pathPrefix, Hosts = hosts, BaseUrl = baseUrl, Language = language, Title = title, Description = description,
                Indexable = indexable, IsolateHost = isolateHost, Theme = theme, HomePageId = homeId, Revision = 1, CreatedAt = now, UpdatedAt = now,
                ThemeId = ofTheme ? fromTheme!.ThemeId : null, ThemeVersion = ofTheme ? ThemeString(fromTheme!.Manifest, "version") : null, ThemeScheme = fromTheme?.Scheme,
            };
            await Store.SaveSiteAsync(record, true);
            OnUndo(() => Store.DeleteSiteAsync(siteId));
            await Store.SavePageAsync(home, true, new RevisionRecord(homeId, 1, home.Snapshot(), now, ActorName(caller)), SiteLimits.MaxRevisions);
            var made = record;
            var madeWarnings = new List<ThemeWarning>();
            if (fromTheme != null) (made, madeWarnings) = await StartFromThemeAsync(record, fromTheme, caller);
            await AuditAsync("site.site.create", caller, $"site:{record.Id}", $"Site \"{name}\" created{(fromTheme != null ? $" from theme {fromTheme.ThemeId}" : "")}",
                fromTheme != null ? new() { ["siteId"] = record.Id, ["themeId"] = fromTheme.ThemeId, ["pages"] = fromTheme.Pages.Count } : new() { ["siteId"] = record.Id });
            return (record, made, madeWarnings);
        })));
        if (fromTheme == null) return await SiteJsonAsync(site);
        await ThemeAppliedAsync(withTheme, "create", caller);
        var created = await SiteJsonAsync(withTheme);
        created["warnings"] = ThemeWarning.ToJson(warnings);
        return created;
    }

    /// <summary>
    /// A site on a site-only host needs a host (400, field <c>isolateHost</c>), and the request that makes it so, or adds its own host to one that is, is refused (409 <c>would_lock_out</c>): nobody takes the Console away from under
    /// themselves. <paramref name="requestHosts"/> are the hosts the request counts as made to, the set the gate isolates on (plain lower-case names, no port); null (a terminal command, a flow): no request, nothing to lock out of.
    /// </summary>
    private static void CheckIsolation(bool isolate, IReadOnlyList<string> hosts, IReadOnlyList<string>? requestHosts, bool changes)
    {
        if (!isolate) return;
        if (hosts.Count == 0) throw new SiteException("isolateHost needs at least one host: the Console is kept off the hosts of the site", 400, "isolateHost", "hosts_required");
        if (changes && requestHosts?.FirstOrDefault(hosts.Contains) is { } requestHost)
            throw new SiteException($"this request is made to {requestHost}, a host of the site: the Console would be gone from under you; use another address, or turn it on with the server command", 409, "isolateHost", "would_lock_out");
    }

    /// <summary>Whether the site can be reached on an address that also serves the Console: it has no hosts, or <c>isolateHost</c> is off.</summary>
    internal static bool SharesConsoleAddress(SiteRecord site) => site.Hosts.Count == 0 || !site.IsolateHost;

    /// <summary>
    /// Whether a script runs without the sandbox on the pages the site serves now, on an address it shares with the Console (an owner script, a trusted or bundled theme's script, a pack's script), from the policies
    /// the pages get when they are served. False without a live version.
    /// </summary>
    internal async Task<bool> ScriptsShareConsoleAsync(SiteRecord site)
    {
        if (!SharesConsoleAddress(site) || site.ActiveVersionId == null) return false;
        var entry = new RoutingEntry(site.Id, site.PathPrefix, site.Hosts, site.ActiveVersionId, null, site.BaseUrl, site.IsolateHost);
        foreach (var file in await Store.ListVersionFilesAsync(site.ActiveVersionId))
            if (file.ContentType.StartsWith("text/html", StringComparison.Ordinal) && file.Encoding != "base64" && file.Content.Contains("<script", StringComparison.Ordinal)
                && (await PageScriptsAsync(entry, site.ActiveVersionId, file.Content)).RunsUnsandboxed) return true;
        return false;
    }

    /// <summary>The stored value of a design or admin field as JSON, to tell whether a request value changes it.</summary>
    private static JsonNode? SiteFieldJson(SiteRecord s, string key) => key switch
    {
        "pathPrefix" => s.PathPrefix, "hosts" => Arr(s.Hosts), "baseUrl" => s.BaseUrl, "indexable" => s.Indexable, "isolateHost" => s.IsolateHost, "dataCollections" => Arr(s.DataCollections),
        "name" => s.Name, "language" => s.Language, "title" => s.Title, "description" => s.Description, "logoMediaId" => s.LogoMediaId, "faviconMediaId" => s.FaviconMediaId,
        "headerMenuId" => s.HeaderMenuId, "footerMenuId" => s.FooterMenuId, "footerText" => s.FooterText, "mediaFolder" => s.MediaFolder, "theme" => s.Theme.DeepClone(), "header" => s.Header, "footer" => s.Footer,
        _ => null,
    };

    /// <summary>What a change of the address bakes into a live site's files: only the server that renders rebuilds; this one answers <c>rebuildNeeded</c> and keeps serving the old version.</summary>
    public async Task<JsonObject> UpdateSiteAsync(string id, JsonNode? bodyNode, SiteCaller caller, IReadOnlyList<string>? requestHosts = null)
    {
        var body = Body(bodyNode);
        var first = await RequireSiteAsync(id);
        // The permission of every field the request changes comes first, before anything is parsed or looked up (403 before 400)
        string[] nullable = ["header", "footer", "logoMediaId", "faviconMediaId", "headerMenuId", "footerMenuId"];
        foreach (var key in AdminFields.Concat(DesignFields))
        {
            if (!body.ContainsKey(key)) continue;
            var raw = body[key];
            if (raw == null && !nullable.Contains(key)) continue;
            if (SiteValidation.AsString(raw) == "" && nullable.Contains(key)) raw = null;
            if (SiteBundles.CanonicalJson(raw) == SiteBundles.CanonicalJson(SiteFieldJson(first, key))) continue;
            RequireField(caller, AdminFields.Contains(key) ? SitePermissions.Admin : SitePermissions.Design, key);
        }
        // The owner's own scripts run in every visitor's browser: changing them (or the consent banner texts) needs site:scripts, whatever else the request holds (403 before the body is read further)
        if (body.ContainsKey("scripts") && SiteBundles.CanonicalJson(body["scripts"]) != SiteBundles.CanonicalJson(first.Scripts)) RequireField(caller, SitePermissions.Scripts, "scripts");
        if (body.ContainsKey("consent") && SiteBundles.CanonicalJson(body["consent"]) != SiteBundles.CanonicalJson(first.Consent)) RequireField(caller, SitePermissions.Scripts, "consent");
        var (site, next, touched, rebuildNeeded) = await LockSiteAsync(id, async () =>
        {
            var site = await RequireSiteAsync(id);
            var touched = new List<string>();
            void Touch(string key) { if (!touched.Contains(key)) touched.Add(key); }
            var next = site with { Hosts = site.Hosts.ToList(), Theme = (JsonObject)site.Theme.DeepClone() };

            var name = SiteValidation.Text(body, "name", 200, required: body.ContainsKey("name"));
            if (name != null) { if (name != site.Name) Touch("name"); next = next with { Name = name }; }
            var prefix = ReadPrefix(body);
            if (prefix != null) { if (prefix != site.PathPrefix) Touch("pathPrefix"); next = next with { PathPrefix = prefix }; }
            var hosts = ReadHosts(body);
            if (hosts != null) { if (!hosts.SequenceEqual(site.Hosts)) Touch("hosts"); next = next with { Hosts = hosts }; }
            var baseUrl = ReadBaseUrl(body);
            if (baseUrl != null) { if (baseUrl != site.BaseUrl) Touch("baseUrl"); next = next with { BaseUrl = baseUrl }; }
            var language = SiteValidation.Language(SiteValidation.Text(body, "language", 35));
            if (language != null) { if (language != site.Language) Touch("language"); next = next with { Language = language }; }
            var title = SiteValidation.Text(body, "title", 200, required: body.ContainsKey("title"));
            if (title != null) { if (title != site.Title) Touch("title"); next = next with { Title = title }; }
            var description = SiteValidation.Text(body, "description", 500);
            if (description != null) { if (description != site.Description) Touch("description"); next = next with { Description = description }; }
            var footerText = SiteValidation.Text(body, "footerText", 2000, keepWhitespace: true);
            if (footerText != null) { if (footerText != site.FooterText) Touch("footerText"); next = next with { FooterText = footerText }; }
            var indexable = SiteValidation.Boolean(body, "indexable");
            if (indexable != null) { if (indexable != site.Indexable) Touch("indexable"); next = next with { Indexable = indexable.Value }; }
            var isolateHost = SiteValidation.Boolean(body, "isolateHost");
            if (isolateHost != null) { if (isolateHost != site.IsolateHost) Touch("isolateHost"); next = next with { IsolateHost = isolateHost.Value }; }
            CheckIsolation(next.IsolateHost, next.Hosts, requestHosts, touched.Contains("isolateHost") || touched.Contains("hosts"));
            var theme = await ReadThemeAsync(body, site.Id);
            if (theme != null)
            {
                if (SiteBundles.CanonicalJson(theme) != SiteBundles.CanonicalJson(site.Theme)) Touch("theme");
                next = next with { Theme = (JsonObject)theme.DeepClone() };
            }
            var headerChoice = ReadSiteChrome(body, "header", out var headerGiven);
            if (headerGiven) { if (headerChoice != site.Header) Touch("header"); next = next with { Header = headerChoice }; }
            var footerChoice = ReadSiteChrome(body, "footer", out var footerGiven);
            if (footerGiven) { if (footerChoice != site.Footer) Touch("footer"); next = next with { Footer = footerChoice }; }
            var dataCollections = ReadDataCollections(body);
            if (dataCollections != null)
            {
                if (!dataCollections.SequenceEqual(site.DataCollections)) Touch("dataCollections");
                next = next with { DataCollections = dataCollections };
            }
            var mediaFolder = ReadMediaFolder(body);
            if (mediaFolder != null) { if (mediaFolder != site.MediaFolder) Touch("mediaFolder"); next = next with { MediaFolder = mediaFolder }; }
            var scripts = await ReadScriptsAsync(body, site.Id);
            if (scripts != null) { if (SiteBundles.CanonicalJson(scripts) != SiteBundles.CanonicalJson(site.Scripts)) Touch("scripts"); next = next with { Scripts = scripts }; }
            var consent = ReadConsent(body);
            if (consent != null) { if (SiteBundles.CanonicalJson(consent) != SiteBundles.CanonicalJson(site.Consent)) Touch("consent"); next = next with { Consent = consent }; }
            foreach (var key in new[] { "logoMediaId", "faviconMediaId", "headerMenuId", "footerMenuId" })
            {
                if (!body.ContainsKey(key)) continue;
                var raw = body[key];
                if (raw != null && SiteValidation.AsString(raw) == null) throw new SiteException($"{key} must be an id or null", 400, key);
                var value = SiteValidation.AsString(raw);
                if (value == "") value = null;
                var current = key switch { "logoMediaId" => site.LogoMediaId, "faviconMediaId" => site.FaviconMediaId, "headerMenuId" => site.HeaderMenuId, _ => site.FooterMenuId };
                if (value != current) Touch(key);
                next = key switch
                {
                    "logoMediaId" => next with { LogoMediaId = value },
                    "faviconMediaId" => next with { FaviconMediaId = value },
                    "headerMenuId" => next with { HeaderMenuId = value },
                    _ => next with { FooterMenuId = value },
                };
            }
            // The permission again for what the parsed values changed (a value that parses to something else than it looked like)
            foreach (var key in touched)
            {
                if (AdminFields.Contains(key)) RequireField(caller, SitePermissions.Admin, key);
                else if (DesignFields.Contains(key)) RequireField(caller, SitePermissions.Design, key);
                else if (key is "scripts" or "consent") RequireField(caller, SitePermissions.Scripts, key);
            }
            if (touched.Contains("logoMediaId") || touched.Contains("faviconMediaId"))
            {
                var media = await UsableMediaAsync(site.Id);
                foreach (var (key, mediaId) in new[] { ("logoMediaId", next.LogoMediaId), ("faviconMediaId", next.FaviconMediaId) })
                    if (!string.IsNullOrEmpty(mediaId) && !(media.TryGetValue(mediaId, out var m) && m.ContentType.StartsWith("image/", StringComparison.Ordinal)))
                        throw new SiteException($"{key} must be an image of this site", 400, key, "unknown_media");
            }
            foreach (var (key, choice) in new[] { ("header", next.Header), ("footer", next.Footer) })
            {
                if (!touched.Contains(key) || choice == null) continue;
                var errors = SiteParts.ValidateChrome(new JsonObject { [key] = choice }, await PartsMapAsync(site.Id), site: true);
                if (errors.Count > 0) throw new SiteException(errors[0].Message, 400, key, errors[0].Code);
            }
            foreach (var (key, menuId) in new[] { ("headerMenuId", next.HeaderMenuId), ("footerMenuId", next.FooterMenuId) })
                if (touched.Contains(key) && !string.IsNullOrEmpty(menuId) && (await Store.GetMenuAsync(menuId))?.SiteId != site.Id)
                    throw new SiteException($"{key} must be a menu of this site", 400, key, "unknown_menu");
            // The revision is checked before the palette: a stale request is a conflict first
            var expected = body.ContainsKey("revision") ? SiteValidation.Integer(body, "revision", 1, 2_000_000_000) : null;
            if (expected != null && expected != site.Revision) throw new SiteException("the site was changed by someone else", 409, "revision", "conflict");
            if (touched.Contains("theme")) await CheckPaletteRemovalAsync(site, next.Theme);
            if (touched.Count == 0) return (site, site, touched, false);
            next = next with { Revision = site.Revision + 1, UpdatedAt = Iso() };
            var saved = next;
            // What the build bakes into its files (the prefix of every link, the canonical and sitemap addresses): this server does not render, so a live site
            // keeps serving its old version and the client builds again (rebuildNeeded)
            var rebuild = (touched.Contains("pathPrefix") || touched.Contains("baseUrl")) && site.ActiveVersionId != null;
            await LockedAsync("addresses", async () =>
            {
                if (touched.Contains("pathPrefix") || touched.Contains("hosts")) await CheckAddressAsync(site.Id, saved.PathPrefix, saved.Hosts);
                try
                {
                    await Store.SaveSiteAsync(saved, false, site.Revision);
                }
                catch (SiteRevisionConflictException)
                {
                    throw new SiteException("the site was changed by someone else", 409, "revision", "conflict");
                }
                return 0;
            });
            return (site, next, touched, rebuild);
        });
        if (touched.Count == 0) return await SiteJsonAsync(site);
        await AuditAsync("site.site.update", caller, $"site:{site.Id}", $"Site \"{next.Name}\" changed: {string.Join(", ", touched)}", new() { ["siteId"] = site.Id, ["fields"] = touched.ToList() });
        if (touched.Contains("isolateHost"))
            await AuditAsync("site.isolate-host", caller, $"site:{site.Id}", $"The hosts of \"{next.Name}\" {(next.IsolateHost ? "now answer only the site (the Console is kept off them)" : "serve the Console again")}", new() { ["siteId"] = site.Id, ["isolateHost"] = next.IsolateHost, ["hosts"] = Arr(next.Hosts.Select(h => (JsonNode?)h)) });
        if (touched.Contains("scripts"))
            // the entries' names and kinds and a hash of what they run, never the code
            await AuditAsync("site.scripts.change", caller, $"site:{site.Id}", $"Scripts of \"{next.Name}\" changed ({next.Scripts.Count})", new() { ["siteId"] = site.Id, ["scripts"] = Arr(next.Scripts.OfType<JsonObject>().Select(s => (JsonNode?)SiteScripts.Summary(s))) });
        if (touched.Contains("theme")) await EmitThemeAppliedAsync(next, "tokens");
        // This server does not render, so a live site is never rebuilt here (rebuilt is false; rebuildNeeded tells the client)
        if (touched.Contains("pathPrefix") || touched.Contains("hosts"))
            await EmitAsync(SiteConstants.AddressChangedEvent, next, new JsonObject
            {
                ["pathPrefix"] = next.PathPrefix, ["hosts"] = new JsonArray([.. next.Hosts.Select(h => (JsonNode?)h)]), ["previousPathPrefix"] = site.PathPrefix,
                ["previousHosts"] = new JsonArray([.. site.Hosts.Select(h => (JsonNode?)h)]), ["rebuilt"] = false,
            });
        var json = await SiteJsonAsync(next);
        json["rebuilt"] = false;
        if (rebuildNeeded) json["rebuildNeeded"] = true;
        return json;
    }

    /// <summary>Deletes a site; answers how many flows scoped to it were disabled (0 without the flows plugin).</summary>
    public async Task<int> DeleteSiteAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Admin);
        var site = await RequireSiteAsync(id);
        // the links go with the site; the files of Files stay where they are
        await Store.DeleteSiteAsync(id);
        var disabledFlows = 0;
        try
        {
            if (_options.FlowScopes?.Invoke() is { } scopes) disabledFlows = await scopes.DisableScopeAsync("site", id, caller.Name ?? "system");
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("site: disabling the flows of the deleted site failed: {Message}", ex.Message);
        }
        await AuditAsync("site.site.delete", caller, $"site:{id}", $"Site \"{site.Name}\" deleted{(disabledFlows > 0 ? $"; {disabledFlows} flow(s) disabled" : "")}", new() { ["siteId"] = id, ["disabledFlows"] = disabledFlows });
        return disabledFlows;
    }
}
