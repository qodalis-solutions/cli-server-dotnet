using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Reports;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// The reports service: code and UI report definitions, data providers, runs (stored per contract section 6), exports and signed
/// links (section 8), schedules and their delivery (section 10), favorites, and the <see cref="IQdReports"/> face other plugins use.
/// The admin API, the terminal commands, the MCP tools and the schedule jobs all call it, so they share the permissions and the audit.
/// </summary>
public sealed partial class ReportsService : IQdReports, IQdReportsRegistrar
{
    public static readonly string[] BuiltinFormats = ["csv", "json", "html", "svg"];

    private readonly ReportsOptions _options;
    private readonly IServiceProvider _services;
    private readonly TimeProvider _time;
    private readonly ILogger<ReportsService>? _logger;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ReportDefinition> _codeReports = new();
    private readonly Dictionary<string, IReportDataProvider> _providers = [];
    private readonly Dictionary<string, IReportExporter> _exporters = [];
    private readonly CodeReportProvider _code = new();
    private readonly HashSet<string> _warned = [];
    private IQdReportDelivery? _delivery;

    internal static readonly Regex SafeId = SafeIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9._-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeIdPattern();

    public ReportsService(ReportsOptions options, IReportsStore store, IServiceProvider services, TimeProvider time, ILogger<ReportsService>? logger = null)
    {
        _options = options;
        Store = store;
        _services = services;
        _time = time;
        _logger = logger;
        WorkerId = options.WorkerId ?? Guid.NewGuid().ToString();
        _delivery = options.DeliveryInstance ?? (options.DeliveryType != null ? (IQdReportDelivery?)Microsoft.Extensions.DependencyInjection.ActivatorUtilities.CreateInstance(services, options.DeliveryType) : null);
        AddDataProvider(new DataExplorerReportProvider(() => _services.GetService(typeof(IQdDataExplorerService)) as IQdDataExplorerService));
        AddDataProvider(_code);
        foreach (var e in new IReportExporter[] { new CsvReportExporter(), new JsonReportExporter(), new HtmlReportExporter(), new SvgReportExporter() }) _exporters[e.Format] = e;
        foreach (var p in services.GetServices<IReportDataProvider>()) AddDataProvider(p);
        foreach (var e in services.GetServices<IReportExporter>()) AddExporter(e);
        foreach (var p in options.Providers) AddDataProvider(p);
        foreach (var e in options.Exporters) AddExporter(e);
        foreach (var (id, handler, info) in options.DataSources) AddDataSource(id, handler, info);
        foreach (var d in options.Reports) Add(d);
    }

    public IReportsStore Store { get; }
    public ReportsOptions Options => _options;
    public bool HasDelivery => _delivery != null;

    private IServiceProvider Services => _services;

    internal ReportsSettings Settings => _options.LiveSettings?.Invoke() ?? new ReportsSettings { MaxRows = _options.MaxRows, TimeoutSeconds = _options.TimeoutSeconds, RunRetentionDays = _options.RunRetentionDays };

    internal DateTimeOffset Now => _time.GetUtcNow();

    private static string Iso(DateTimeOffset d) => Js.IsoDate(d.ToUnixTimeMilliseconds());

    private void Warn(string message, Exception? ex = null) =>
        _logger?.LogWarning("reports: {Message}{Detail}", message, ex == null ? "" : $": {ex.Message}");

    private void WarnOnce(string key, string message)
    {
        if (_warned.Add(key)) Warn(message);
    }

    // ------------------------------------------------------------ IQdReports

    public void Add(ReportDefinition definition)
    {
        var copy = JsonSerializer.Deserialize<ReportDefinition>(JsonSerializer.Serialize(definition, ReportsJson.Options), ReportsJson.Options)!;
        copy.Origin = "code";
        if (copy.Version < 1) copy.Version = 1;
        var def = ReportsValidation.Validate(copy);
        def.Origin = "code";
        def.OriginSource = _addOrigin;
        def.OriginTitle = _addOrigin;
        def.OriginDetail = null;
        _owners[def.Id] = _addOrigin;
        _codeReports[def.Id] = def;
    }

    public void AddDataSource(string id, ReportDataSourceHandler handler, ReportSourceInfo? info = null) => _code.Add(id, handler, info);

    public void AddDataProvider(IReportDataProvider provider)
    {
        if (!ReportsModel.IdPattern().IsMatch(provider.Id)) throw new ArgumentException($"\"{provider.Id}\" is not a valid provider id (^[a-z0-9][a-z0-9._-]{{0,63}}$)");
        if (_providers.ContainsKey(provider.Id) && !ReferenceEquals(_providers[provider.Id], provider) && provider.Id is not (DataExplorerReportProvider.ProviderId or CodeReportProvider.ProviderId))
            Warn($"the data provider \"{provider.Id}\" was registered twice: the later replaces the earlier");
        _providers[provider.Id] = provider;
    }

    public void AddExporter(IReportExporter exporter)
    {
        if (string.IsNullOrEmpty(exporter.Format)) throw new ArgumentException("an exporter needs a format");
        _exporters[exporter.Format] = exporter;
    }

    public async Task<ReportRun> RunAsync(string id, IReadOnlyDictionary<string, object?> parameters, string? user = null, CancellationToken cancellationToken = default)
    {
        var def = await RequireDefinitionAsync(id, cancellationToken);
        return await ExecuteAsync(def, parameters, "UTC", ReportsCaller.System(user), new ExecuteOptions("api", true, false), cancellationToken);
    }

    // IQdReportsRegistrar (shipped reports of other plugins)
    void IQdReportsRegistrar.AddReport(JsonObject definition) => Add(JsonSerializer.Deserialize<ReportDefinition>(definition.ToJsonString(), ReportsJson.Options)!);

    void IQdReportsRegistrar.AddDataSource(string id, QdReportHandler handler) =>
        _code.Add(id, async (parameters, context) =>
        {
            // a dateRange arrives as { from, to } ISO text
            var plain = parameters.ToDictionary(p => p.Key, p => p.Value is ReportRange r ? new Dictionary<string, object?> { ["from"] = r.From, ["to"] = r.To } : p.Value);
            var rows = await handler(plain, context.Signal);
            return new ExecutedDataset { Columns = rows.Columns.Select(c => new ReportColumn { Key = c, Type = "" }).ToList(), Rows = rows.Rows };
        });

    public void UseDelivery(IQdReportDelivery? delivery) => _delivery = delivery;

    public IReadOnlyList<IReportExporter> Exporters => _exporters.Values.ToList();

    public IReadOnlyList<IReportDataProvider> Providers => _providers.Values.ToList();

    /// <summary>Each plugin that ships reports through DI adds them (once, at start).</summary>
    internal void AddContributedReports()
    {
        _addOrigin = "plugins";
        try
        {
            foreach (var contributor in _services.GetServices<IQdReportContributor>())
            {
                try
                {
                    contributor.AddReports(this);
                }
                catch (Exception ex)
                {
                    Warn($"the reports of {contributor.GetType().Name} were not added", ex);
                }
            }
        }
        finally
        {
            _addOrigin = "code";
        }
    }

    // ------------------------------------------------------------ audit and access

    private async Task AuditAsync(string evt, ReportsCaller caller, string target, string details, Dictionary<string, object?>? properties = null)
    {
        var store = _services.GetService(typeof(IAuditStore)) as IAuditStore;
        if (store == null) return;
        try
        {
            var username = caller.Name ?? "system";
            await store.LogAsync(new AuditEntry
            {
                Id = Guid.NewGuid().ToString("N"), Timestamp = Now.ToUnixTimeMilliseconds(), Event = evt, Username = username, Actor = username, UserId = caller.UserId,
                Target = target, Details = details, Properties = properties,
            });
        }
        catch (Exception ex)
        {
            Warn("audit failed", ex);
        }
    }

    private static void Require(ReportsCaller caller, string permission)
    {
        if (!caller.Can(permission)) throw new ReportException(403, "forbidden", $"forbidden: missing permission {permission}");
    }

    private static void RequireAccess(ReportDefinition def, ReportsCaller caller, string permission)
    {
        Require(caller, permission);
        if (!string.IsNullOrEmpty(def.RequiredPermission) && !caller.Can(def.RequiredPermission)) throw new ReportException(403, "forbidden", $"forbidden: missing permission {def.RequiredPermission}");
    }

    // ------------------------------------------------------------ providers

    private IReportDataProvider ProviderOf(string id) =>
        _providers.TryGetValue(id, out var p) ? p : throw new ReportException(400, "unknown_source", $"unknown data provider \"{id}\"{ValidList("providers", [.. _providers.Keys])}", new Dictionary<string, object?> { ["provider"] = id });

    /// <summary>The valid values after an error, <c>; providers: a, b, c</c> (at most 20, then <c>…</c>); nothing when there are none.</summary>
    public static string ValidList(string what, IReadOnlyCollection<string> values) =>
        values.Count == 0 ? "" : $"; {what}: {string.Join(", ", values.Order(StringComparer.Ordinal).Take(20))}{(values.Count > 20 ? ", …" : "")}";

    /// <summary>The error of a source the provider does not have: it names the sources the caller may use.</summary>
    private static async Task<ReportException> UnknownSourceAsync(IReportDataProvider provider, string source, ReportsCaller caller, int status, CancellationToken ct)
    {
        var usable = (await provider.SourcesAsync(null, ct)).Where(s => provider.CanUse(caller, s.Id)).Select(s => s.Id).ToList();
        return new ReportException(status, "unknown_source", $"unknown source \"{source}\" of the provider \"{provider.Id}\"{ValidList("sources", usable)}", new Dictionary<string, object?> { ["provider"] = provider.Id, ["source"] = source });
    }

    /// <summary>Writing a UI report (save, preview, compile) needs the right to use its sources: source rights first, then that the source exists and offers query or builder.</summary>
    private async Task AssertCanUseSourcesAsync(ReportDefinition def, ReportsCaller caller, CancellationToken ct)
    {
        foreach (var ds in def.Datasets)
        {
            var src = ds.Source;
            var provider = ProviderOf(src.Provider);
            if (!provider.CanUse(caller, src.Source))
            {
                throw src.Provider == CodeReportProvider.ProviderId
                    ? ReportException.Of("source_forbidden", $"handler data sources need {ReportsPermissions.Admin}", ("dataset", ds.Id))
                    : ReportException.Of("source_forbidden", $"you may not query the source \"{src.Source}\"", ("source", src.Source));
            }
            var info = (await provider.SourcesAsync(null, ct)).FirstOrDefault(s => s.Id == src.Source) ?? throw await UnknownSourceAsync(provider, src.Source, caller, 400, ct);
            CheckKind(ds, info);
            provider.Validate(ds, caller);
        }
    }

    private static void CheckKind(ReportDataset ds, ReportSourceInfo info)
    {
        if (ds.Source.Model != null && !info.Capabilities.Builder)
            throw ReportException.Of("builder_unsupported", $"the source \"{info.Id}\" has no visual builder", ("dataset", ds.Id));
        if (ds.Source.Query != null && !info.Capabilities.Query)
            throw ReportException.Of("query_unsupported", $"the source \"{info.Id}\" takes no free query", ("dataset", ds.Id));
    }

    public async Task<IReadOnlyList<object>> ProvidersAsync(ReportsCaller caller)
    {
        Require(caller, ReportsPermissions.Write);
        return _providers.Values.Select(p => (object)new { id = p.Id, title = p.Title }).ToList();
    }

    /// <summary>The sources of every provider (or one) the caller may use: <c>{ provider, ...info }</c>.</summary>
    public async Task<IReadOnlyList<ReportSourceListItem>> SourcesAsync(string? provider, ReportsCaller caller, CancellationToken ct)
    {
        Require(caller, ReportsPermissions.Write);
        var list = new List<ReportSourceListItem>();
        foreach (var p in _providers.Values.Where(p => provider == null || p.Id == provider))
        {
            try
            {
                foreach (var info in await p.SourcesAsync(caller, ct)) list.Add(ReportSourceListItem.Of(p.Id, info));
            }
            catch (Exception ex)
            {
                Warn($"the sources of the provider \"{p.Id}\" were not listed", ex);
            }
        }
        return list;
    }

    public async Task<SourceSchema> SourceSchemaAsync(string provider, string source, ReportsCaller caller, CancellationToken ct)
    {
        Require(caller, ReportsPermissions.Write);
        var p = ProviderOf(provider);
        if (!p.CanUse(caller, source)) throw ReportException.Of("source_forbidden", $"you may not query the source \"{source}\"", ("source", source));
        if ((await p.SourcesAsync(null, ct)).All(s => s.Id != source)) throw await UnknownSourceAsync(p, source, caller, 404, ct);
        return await p.SchemaAsync(source, caller, ct) ?? throw ReportException.Of("schema_unsupported", $"the source \"{source}\" has no schema");
    }

    public async Task<CompiledReportQuery> CompileAsync(JsonNode? body, ReportsCaller caller, CancellationToken ct)
    {
        Require(caller, ReportsPermissions.Write);
        var provider = (string?)body?["provider"] ?? DataExplorerReportProvider.ProviderId;
        var source = (string?)body?["source"] ?? "";
        var p = ProviderOf(provider);
        if (!p.CanUse(caller, source)) throw ReportException.Of("source_forbidden", $"you may not query the source \"{source}\"", ("source", source));
        var info = (await p.SourcesAsync(null, ct)).FirstOrDefault(s => s.Id == source) ?? throw await UnknownSourceAsync(p, source, caller, 404, ct);
        if (!info.Capabilities.Builder) throw ReportException.Of("builder_unsupported", $"the source \"{source}\" has no visual builder");
        ReportQueryModel? model;
        try
        {
            model = body?["model"].Deserialize<ReportQueryModel>(ReportsJson.Options);
        }
        catch (JsonException e)
        {
            throw ReportException.Of("invalid_definition", $"the model is malformed: {e.Message}", ("path", "model"));
        }
        if (model == null) throw ReportException.Of("invalid_definition", "the model is required", ("path", "model"));
        return await p.CompileAsync(source, model, new Dictionary<string, object?>(), true, Settings.MaxRows, ct)
            ?? throw ReportException.Of("builder_unsupported", $"the source \"{source}\" has no visual builder");
    }

    // ------------------------------------------------------------ definitions

    public async Task<ReportDefinition?> FindDefinitionAsync(string id, CancellationToken ct = default) =>
        _codeReports.TryGetValue(id, out var d) ? d : await Store.GetDefinitionAsync(id, ct);

    private async Task<ReportDefinition> RequireDefinitionAsync(string id, CancellationToken ct) =>
        await FindDefinitionAsync(id, ct) ?? throw ReportException.Of("not_found", $"the report \"{id}\" does not exist");

    private async Task<List<ReportDefinition>> AllDefinitionsAsync(CancellationToken ct)
    {
        var ui = await Store.ListDefinitionsAsync(ct);
        return [.. _codeReports.Values, .. ui.Where(d => !_codeReports.ContainsKey(d.Id))];
    }

    private static string? FavoriteKey(ReportsCaller caller) => caller.UserId ?? caller.Name ?? (caller.SignedIn ? null : "_");

    public async Task<(List<ReportListItem> Items, int Total)> ListReportsAsync(string? q, string? category, string? origin, bool favorite, int? page, int? size, ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Read);
        var key = FavoriteKey(caller);
        var favorites = key == null ? [] : (await Store.ListFavoritesAsync(key, ct)).ToHashSet();
        var text = q?.Trim().ToLowerInvariant();
        var all = (await AllDefinitionsAsync(ct))
            .Where(d => string.IsNullOrEmpty(d.RequiredPermission) || caller.Can(d.RequiredPermission))
            .Where(d => (string.IsNullOrEmpty(text) || $"{d.Id} {d.Title} {d.Description ?? ""} {d.Category ?? ""}".ToLowerInvariant().Contains(text))
                        && (string.IsNullOrEmpty(category) || d.Category == category) && (string.IsNullOrEmpty(origin) || d.Origin == origin || d.OriginSource == origin) && (!favorite || favorites.Contains(d.Id)))
            .OrderBy(d => d.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(d => d.Id, StringComparer.Ordinal).ToList();
        var sz = Math.Min(100, Math.Max(1, size ?? 25));
        var pg = Math.Max(1, page ?? 1);
        return (all.Skip((pg - 1) * sz).Take(sz).Select(d => new ReportListItem
        {
            Id = d.Id, Title = d.Title, Description = NullIfEmpty(d.Description), Category = NullIfEmpty(d.Category), Icon = NullIfEmpty(d.Icon), Origin = d.Origin, OriginSource = d.OriginSource, OriginTitle = d.OriginTitle, OriginDetail = d.OriginDetail, Version = d.Version,
            RequiredPermission = NullIfEmpty(d.RequiredPermission), UpdatedAt = d.UpdatedAt, Favorite = favorites.Contains(d.Id), Parameters = d.Parameters.Count, Datasets = d.Datasets.Count, Blocks = d.Blocks.Count,
        }).ToList(), all.Count);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    public async Task<List<string>> CategoriesAsync(ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Read);
        return (await AllDefinitionsAsync(ct)).Where(d => string.IsNullOrEmpty(d.RequiredPermission) || caller.Can(d.RequiredPermission)).Select(d => d.Category).Where(c => !string.IsNullOrEmpty(c)).Select(c => c!).Distinct().Order(StringComparer.Ordinal).ToList();
    }

    public async Task<ReportDefinition> GetReportAsync(string id, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(id, ct);
        RequireAccess(def, caller, ReportsPermissions.Read);
        return def;
    }

    private ReportDefinition Stamp(ReportDefinition def, ReportsCaller caller, int version, string? createdAt = null, ReportDefinition? keepOriginOf = null)
    {
        var now = Iso(Now);
        def.Origin = "ui";
        // a Console report has no source, but a seeded one keeps its (information only): the client's own values are never trusted
        if (keepOriginOf != null)
        {
            def.OriginSource = keepOriginOf.OriginSource;
            def.OriginTitle = keepOriginOf.OriginTitle;
            def.OriginDetail = keepOriginOf.OriginDetail;
        }
        else
        {
            def.OriginSource = null;
            def.OriginTitle = null;
            def.OriginDetail = null;
        }
        def.Version = version;
        def.CreatedAt = createdAt ?? now;
        def.UpdatedAt = now;
        def.UpdatedBy = caller.Name;
        return def;
    }

    /// <summary>What <see cref="CreateReportAsync"/> checks before it writes: the permission, the definition, the sources the caller may use and a free id. Writes nothing.</summary>
    public async Task<ReportDefinition> CheckCreateAsync(JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Write);
        var def = ReportsValidation.Validate(body);
        await AssertCanUseSourcesAsync(def, caller, ct);
        if (await FindDefinitionAsync(def.Id, ct) != null) throw ReportException.Of("id_taken", $"the id \"{def.Id}\" is taken");
        return def;
    }

    public async Task<ReportDefinition> CreateReportAsync(JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await CheckCreateAsync(body, caller, ct);
        var saved = Stamp(def, caller, 1);
        if (!await Store.SaveDefinitionAsync(saved, null, ct)) throw ReportException.Of("id_taken", $"the id \"{def.Id}\" is taken");
        await AuditAsync("reports.report.create", caller, $"reports:report/{def.Id}", $"Report created: {def.Title}", new() { ["id"] = def.Id });
        return saved;
    }

    /// <summary>
    /// What <see cref="UpdateReportAsync"/> checks before it writes (a code report, a missing one, the definition, a stale version, the sources): the definition
    /// and the saved one. Writes nothing.
    /// </summary>
    public async Task<(ReportDefinition Definition, ReportDefinition Current)> CheckUpdateAsync(string id, JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Write);
        if (_codeReports.ContainsKey(id)) throw ReportException.Of("code_report", $"\"{id}\" comes from code and cannot be changed here");
        var current = await Store.GetDefinitionAsync(id, ct) ?? throw ReportException.Of("not_found", $"the report \"{id}\" does not exist");
        var obj = body as JsonObject ?? throw ReportException.Of("invalid_definition", "the definition must be an object", ("path", ""));
        var copy = (JsonObject)JsonNode.Parse(obj.ToJsonString())!;
        copy["id"] = id;
        var def = ReportsValidation.Validate(copy);
        var given = copy["version"];
        if (given is not JsonValue v || !v.TryGetValue<double>(out var version) || (int)version != current.Version)
            throw ReportException.Of("stale_version", "the report was changed by someone else; reload it and apply your change again", ("version", current.Version));
        await AssertCanUseSourcesAsync(def, caller, ct);
        return (def, current);
    }

    public async Task<ReportDefinition> UpdateReportAsync(string id, JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        var (def, current) = await CheckUpdateAsync(id, body, caller, ct);
        var saved = Stamp(def, caller, current.Version + 1, current.CreatedAt, current);
        if (!await Store.SaveDefinitionAsync(saved, current.Version, ct)) throw ReportException.Of("stale_version", "the report was changed by someone else; reload it and apply your change again");
        await AuditAsync("reports.report.update", caller, $"reports:report/{id}", $"Report updated: {def.Title}", new() { ["id"] = id, ["version"] = saved.Version });
        return saved;
    }

    public async Task DeleteReportAsync(string id, ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Write);
        if (_codeReports.ContainsKey(id)) throw ReportException.Of("code_report", $"\"{id}\" comes from code and cannot be deleted");
        var def = await Store.GetDefinitionAsync(id, ct) ?? throw ReportException.Of("not_found", $"the report \"{id}\" does not exist");
        foreach (var s in await Store.ListSchedulesAsync(id, ct))
        {
            UnregisterJob(s.Id);
            await Store.DeleteScheduleAsync(s.Id, ct);
        }
        RemoveRunFiles(await Store.DeleteRunsAsync(null, id, ct));
        await Store.DeleteFavoritesAsync(id, ct);
        await Store.DeleteDefinitionAsync(id, ct);
        await AuditAsync("reports.report.delete", caller, $"reports:report/{id}", $"Report deleted: {def.Title}", new() { ["id"] = id });
        await PublishChangedAsync();
    }

    public async Task<ReportDefinition> DuplicateReportAsync(string id, JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Write);
        var source = await RequireDefinitionAsync(id, ct);
        var newId = (string?)body?["id"];
        if (string.IsNullOrEmpty(newId))
        {
            newId = $"{id}-copy"[..Math.Min(64, $"{id}-copy".Length)];
            for (var n = 2; await FindDefinitionAsync(newId, ct) != null; n++) newId = $"{id[..Math.Min(58, id.Length)]}-copy{n}";
        }
        var node = JsonSerializer.SerializeToNode(source, ReportsJson.Options)!.AsObject();
        node["id"] = newId;
        node["title"] = (string?)body?["title"] ?? $"{source.Title} (copy)";
        node["origin"] = "ui";
        node["version"] = 1;
        var def = ReportsValidation.Validate(node);
        await AssertCanUseSourcesAsync(def, caller, ct);
        if (await FindDefinitionAsync(def.Id, ct) != null) throw ReportException.Of("id_taken", $"the id \"{def.Id}\" is taken");
        var saved = Stamp(def, caller, 1);
        await Store.SaveDefinitionAsync(saved, null, ct);
        await AuditAsync("reports.report.duplicate", caller, $"reports:report/{def.Id}", $"Report duplicated from {id}", new() { ["id"] = def.Id, ["from"] = id });
        return saved;
    }

    public async Task<ReportDefinition> ImportReportAsync(JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Write);
        var def = ReportsValidation.Validate(body?["definition"]);
        if (_codeReports.ContainsKey(def.Id)) throw ReportException.Of("code_report", $"\"{def.Id}\" comes from code and cannot be replaced");
        await AssertCanUseSourcesAsync(def, caller, ct);
        var current = await Store.GetDefinitionAsync(def.Id, ct);
        var overwrite = body?["overwrite"] is JsonValue ov && ov.TryGetValue<bool>(out var b) && b;
        if (current != null && !overwrite) throw ReportException.Of("id_taken", $"the id \"{def.Id}\" is taken");
        var saved = Stamp(def, caller, current != null ? current.Version + 1 : 1, current?.CreatedAt, current);
        if (!await Store.SaveDefinitionAsync(saved, current?.Version, ct)) throw ReportException.Of("id_taken", $"the id \"{def.Id}\" is taken");
        await AuditAsync("reports.report.import", caller, $"reports:report/{def.Id}", $"Report imported: {def.Title}", new() { ["id"] = def.Id, ["overwrite"] = current != null });
        return saved;
    }

    /// <summary>The definition as exported: without the origin fields of its source (an export is what <c>reports import</c> takes).</summary>
    public async Task<ReportDefinition> DefinitionJsonAsync(string id, ReportsCaller caller, CancellationToken ct = default)
    {
        var copy = JsonSerializer.Deserialize<ReportDefinition>(JsonSerializer.Serialize(await GetReportAsync(id, caller, ct), ReportsJson.Options), ReportsJson.Options)!;
        copy.OriginSource = null;
        copy.OriginTitle = null;
        copy.OriginDetail = null;
        return copy;
    }

    public async Task<ReportRun> PreviewAsync(JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        Require(caller, ReportsPermissions.Write);
        var def = ReportsValidation.Validate(body?["definition"]);
        await AssertCanUseSourcesAsync(def, caller, ct);
        var maxRows = Math.Min(200, Math.Max(1, body?["maxRows"] is JsonValue v && v.TryGetValue<double>(out var d) ? (int)Math.Floor(d) : 200));
        var tz = (string?)body?["timeZone"] ?? "UTC";
        return await ExecuteAsync(def, ParamsOf(body?["params"]), tz, caller, new ExecuteOptions("manual", false, false, maxRows), ct);
    }

    /// <summary>A JSON object of parameter values as a plain dictionary (null: none).</summary>
    public static Dictionary<string, object?> ParamsOf(JsonNode? node) => node is JsonObject o ? (Dictionary<string, object?>)Js.Plain(o)! : [];

    // ------------------------------------------------------------ runs

    internal sealed record ExecuteOptions(string Trigger, bool Store, bool KeepRows, int? MaxRows = null, string? RunId = null, bool Replace = false);

    internal async Task<ReportRun> ExecuteAsync(ReportDefinition def, IReadOnlyDictionary<string, object?> parameters, string timeZone, ReportsCaller caller, ExecuteOptions o, CancellationToken ct)
    {
        var settings = Settings;
        var timeoutMs = settings.TimeoutSeconds * 1000;
        var started = _time.GetTimestamp();
        var run = await ReportsRunEngine.Run(new RunReportOptions
        {
            Definition = def,
            Params = parameters,
            TimeZone = timeZone,
            User = caller.Name,
            Trigger = o.Trigger,
            Now = Now,
            MaxRows = o.MaxRows ?? settings.MaxRows,
            TimeoutMs = timeoutMs,
            RunId = o.RunId,
            ExecuteDataset = (ds, bound, signal, context) => ExecuteDatasetAsync(ds, bound, signal, context, caller, timeoutMs, started, ct),
        });
        if (o.Store)
        {
            var stored = StoredRun.From(run, o.KeepRows);
            if (o.Replace)
            {
                // The finished run keeps the request it was handed over with (the status view says what kind of work it was)
                stored.Summary.Work = (await Store.GetRunAsync(run.Id, ct))?.Summary.Work;
                await Store.ReplaceRunAsync(stored, ct);
            }
            else await Store.SaveRunAsync(stored, ct);
        }
        return run;
    }

    private async Task<ExecutedDataset> ExecuteDatasetAsync(ReportDataset ds, IReadOnlyDictionary<string, object?> bound, CancellationToken signal, ExecuteContext context, ReportsCaller caller, int timeoutMs, long started, CancellationToken outer)
    {
        var provider = ProviderOf(ds.Source.Provider);
        var info = (await provider.SourcesAsync(null, signal)).FirstOrDefault(s => s.Id == ds.Source.Source)
            ?? throw await UnknownSourceAsync(provider, ds.Source.Source, caller, 404, signal);
        CheckKind(ds, info);
        var left = Math.Max(1, timeoutMs - (int)_time.GetElapsedTime(started).TotalMilliseconds);
        return await provider.ExecuteAsync(new ReportDataRequest
        {
            Source = ds.Source.Source,
            Query = ds.Source.Query,
            Model = ds.Source.Model,
            Options = ds.Source.Options,
            Parameters = bound,
            Resolved = context.Resolved,
            MaxRows = context.MaxRows,
            TimeoutMs = left,
            Signal = signal,
            TimeZone = context.TimeZone,
            User = context.User,
            Caller = caller,
            Services = _services,
        });
    }

    public async Task<ReportRun> RunReportByIdAsync(string id, JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(id, ct);
        RequireAccess(def, caller, ReportsPermissions.Run);
        return await ExecuteAsync(def, ParamsOf(body?["params"]), (string?)body?["timeZone"] ?? "UTC", caller, new ExecuteOptions("manual", true, false), ct);
    }

    public Task<ReportRun> RunReportByIdAsync(string id, IReadOnlyDictionary<string, object?> parameters, string timeZone, ReportsCaller caller, CancellationToken ct = default) =>
        RunWith(id, parameters, timeZone, caller, ct);

    private async Task<ReportRun> RunWith(string id, IReadOnlyDictionary<string, object?> parameters, string timeZone, ReportsCaller caller, CancellationToken ct)
    {
        var def = await RequireDefinitionAsync(id, ct);
        RequireAccess(def, caller, ReportsPermissions.Run);
        return await ExecuteAsync(def, parameters, timeZone, caller, new ExecuteOptions("manual", true, false), ct);
    }

    public async Task<(List<ReportRun> Items, int Total)> ListRunsAsync(string reportId, int? page, int? size, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Read);
        var sz = Math.Min(100, Math.Max(1, size ?? 25));
        var pg = Math.Max(1, page ?? 1);
        var (items, total) = await Store.ListRunsAsync(reportId, (pg - 1) * sz, sz, ct);
        return (items.Select(s =>
        {
            var run = s.ToRun();
            run.Datasets = []; run.Charts = []; run.Texts = [];
            run.Stats = s.Summary.Stats;
            run.RowsKept = null;
            return run;
        }).ToList(), total);
    }

    public async Task<ReportRun> GetRunAsync(string reportId, string runId, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Read);
        return (await RequireStoredRunAsync(reportId, runId, ct)).ToRun();
    }

    private async Task<StoredRun> RequireStoredRunAsync(string reportId, string runId, CancellationToken ct)
    {
        var stored = SafeId.IsMatch(runId) ? await Store.GetRunAsync(runId, ct) : null;
        if (stored == null || stored.ReportId != reportId) throw ReportException.Of("not_found", $"the run \"{runId}\" does not exist");
        return stored;
    }

    // ------------------------------------------------------------ favorites

    public async Task SetFavoriteAsync(string id, bool favorite, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(id, ct);
        RequireAccess(def, caller, ReportsPermissions.Read);
        var key = FavoriteKey(caller) ?? throw new ReportException(403, "forbidden", "favorites need a signed-in user");
        await Store.SetFavoriteAsync(key, id, favorite, ct);
    }

    // ------------------------------------------------------------ capabilities

    /// <summary>The formats the server makes (with their titles) and those only a live worker makes: what a form picks from.</summary>
    public (IReadOnlyList<(string Format, string Title)> Formats, IReadOnlyList<string> Queued) FormatChoices() =>
        ([.. _exporters.Values.Select(e => (e.Format, e.Title))], [.. _workerFormats.Where(f => !_exporters.ContainsKey(f)).Order(StringComparer.Ordinal)]);

    public IReadOnlyDictionary<string, object?> Capabilities()
    {
        var messaging = Messaging();
        var delivery = new List<string>();
        if (HasDelivery) delivery.Add("hook");
        if (messaging != null) delivery.Add("messaging");
        return new Dictionary<string, object?>
        {
            ["reports"] = new
            {
                formats = _exporters.Values.Select(e => new { format = e.Format, title = e.Title, contentType = e.ContentType }).ToList(),
                // formats only a live worker can make: exports in them are queued (202)
                timeoutSeconds = Settings.TimeoutSeconds,
                queuedFormats = _workerFormats.Where(f => !_exporters.ContainsKey(f)).Order(StringComparer.Ordinal).ToList(),
                schedules = HasScheduler,
                delivery,
                builder = _providers.Values.Any(),
                attachments = messaging != null && (new[] { "email", "chat" }.Any(c => messaging.SupportsAttachments(c))),
            },
        };
    }
}

/// <summary>A source in <c>GET /reports/sources</c>: the provider and the source's description.</summary>
public sealed class ReportSourceListItem
{
    public string Provider { get; set; } = "";
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? Language { get; set; }
    public string? Dialect { get; set; }
    public ReportSourceCapabilities Capabilities { get; set; } = new();

    public static ReportSourceListItem Of(string provider, ReportSourceInfo i) => new()
    {
        Provider = provider, Id = i.Id, Title = i.Title, Description = i.Description, Language = i.Language, Dialect = i.Dialect, Capabilities = i.Capabilities,
    };
}
