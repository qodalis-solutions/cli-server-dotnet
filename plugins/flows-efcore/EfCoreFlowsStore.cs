using System.Data;
using System.Linq.Expressions;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Flows.EfCore;

/// <summary>Options of the EF Core flows store (<c>AddFlowsEfCore(..., o =&gt; ...)</c>).</summary>
public sealed class EfCoreFlowsStoreOptions : QdTableNameOptions
{
    /// <summary>
    /// Creates the flows tables on first use when they do not exist. On for the plugin's own context; off for the host's
    /// (<c>AddFlowsEfCore&lt;THostContext&gt;()</c>), whose migrations create them (<c>modelBuilder.ApplyQdFlows()</c>). Set it explicitly to change that.
    /// </summary>
    public bool? EnsureCreated { get; set; }
}

/// <summary>
/// <see cref="IFlowsStore"/> in a database through EF Core, over <typeparamref name="TContext"/>: the plugin's <see cref="FlowsDbContext"/>, or a host's
/// <c>DbContext</c> whose model has the flows entities (<see cref="FlowsModelBuilderExtensions.ApplyQdFlows"/>). Dates are ISO 8601 UTC text (so a
/// text comparison is a time comparison and the conditional updates run in the database), documents are JSON text. Reads track nothing; conditional
/// writes are <c>ExecuteUpdate</c> statements, never read-modify-write on the client.
/// </summary>
public sealed class EfCoreFlowsStore<TContext> : IFlowsStore where TContext : DbContext
{
    private readonly IServiceProvider _services;
    private readonly bool _ensureCreated;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private volatile bool _initialized;

    public EfCoreFlowsStore(IServiceProvider services, EfCoreFlowsStoreOptions? options = null)
    {
        _services = services;
        _ensureCreated = options?.EnsureCreated ?? typeof(TContext) == typeof(FlowsDbContext);
    }

    public string Kind => "sql";

    // ---------------------------------------------------------------- context

    private sealed class Lease(TContext context, AsyncServiceScope? scope) : IAsyncDisposable
    {
        public TContext Db { get; } = context;

        /// <summary>The store's write gate while this lease holds it (SQLite only).</summary>
        public SemaphoreSlim? Gate { get; set; }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            Gate?.Release();
            if (scope != null) await scope.Value.DisposeAsync();
        }
    }

    /// <summary>
    /// The names of 3.0.0 a flow can store (the rule of <c>fixtures/upgrade/stored-names.json</c>): the removed event type <c>dashboard:extensions-changed</c> (a trigger, a wait,
    /// the <c>event</c> keys of a document), <c>dashboard:*</c> permissions of the runners, of a custom action and of a definition (the keys <c>permission</c> and <c>permissions</c>),
    /// and a code source id derived from an assembly of the old package. Idempotent. A trigger filter, the match of a wait and every other text an author wrote are not touched.
    /// Only the rows that may hold such a name are read (a <c>LIKE</c> on the column), so a start with nothing to rewrite loads no flow.
    /// </summary>
    private static async Task RewritePreviousNamesAsync(DbContext db, CancellationToken ct)
    {
        var changed = false;
        foreach (var f in await db.Set<FlowEntity>().AsTracking().Where(f =>
                     f.DraftJson.ToLower().Contains("dashboard") || (f.RunnersJson != null && f.RunnersJson.ToLower().Contains("dashboard"))
                     || (f.TriggerEvent != null && f.TriggerEvent.ToLower().StartsWith("dashboard"))
                     || (f.OriginSource != null && f.OriginSource.StartsWith("embedded.qodalis.cli"))).ToListAsync(ct))
        {
            var draft = QdPreviousNames.RewriteDocument(f.DraftJson);
            var runners = f.RunnersJson == null ? null : QdPreviousNames.RewriteDocument(f.RunnersJson);
            var ev = f.TriggerEvent == null ? null : QdPreviousNames.EventType(f.TriggerEvent);
            var origin = f.OriginSource == null ? null : QdPreviousNames.OriginSource(f.OriginSource);
            if (draft == f.DraftJson && runners == f.RunnersJson && ev == f.TriggerEvent && origin == f.OriginSource) continue;
            (f.DraftJson, f.RunnersJson, f.TriggerEvent, f.OriginSource) = (draft, runners, ev, origin);
            changed = true;
        }
        foreach (var v in await db.Set<FlowVersionEntity>().AsTracking().Where(v => v.DefinitionJson.ToLower().Contains("dashboard")).ToListAsync(ct))
        {
            var text = QdPreviousNames.RewriteDocument(v.DefinitionJson);
            if (text != v.DefinitionJson) { v.DefinitionJson = text; changed = true; }
        }
        foreach (var a in await db.Set<FlowActionEntity>().AsTracking().Where(a => a.DefinitionJson.ToLower().Contains("dashboard")).ToListAsync(ct))
        {
            var text = QdPreviousNames.RewriteDocument(a.DefinitionJson);
            if (text != a.DefinitionJson) { a.DefinitionJson = text; changed = true; }
        }
        foreach (var w in await db.Set<FlowEventWaitEntity>().AsTracking().Where(w => w.Type.ToLower().StartsWith("dashboard")).ToListAsync(ct))
        {
            var type = QdPreviousNames.EventType(w.Type);
            if (type != w.Type) { w.Type = type; changed = true; }
        }
        if (changed) await db.SaveChangesAsync(ct);
    }

    private async Task<Lease> OpenAsync(CancellationToken ct)
    {
        Lease lease;
        if (_services.GetService<IDbContextFactory<TContext>>() is { } factory) lease = new Lease(await factory.CreateDbContextAsync(ct), null);
        else
        {
            var scope = _services.CreateAsyncScope();
            lease = new Lease(scope.ServiceProvider.GetRequiredService<TContext>(), scope);
        }
        lease.Db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        if (!_initialized && _ensureCreated)
        {
            await _initLock.WaitAsync(ct);
            try
            {
                if (!_initialized)
                {
                    await QdEfStoreSchema.EnsureAsync(lease.Db, new Dictionary<string, string>(), ct);
                    // The (Status, CreatedAt) and (Status, FlowId) indexes on tables of an earlier version (creating missing tables leaves existing ones as they are)
                    await QdEfStoreSchema.EnsureIndexesAsync(lease.Db, ct);
                    // The columns a later version added (RunnersJson) to a flows table of an earlier one
                    if (lease.Db.Model.FindEntityType(typeof(FlowEntity))?.GetTableName() is { } flowsTable)
                        await QdEfStoreSchema.EnsureColumnsAsync(lease.Db, flowsTable, [nameof(FlowEntity.RunnersJson), nameof(FlowEntity.ScopePlugin), nameof(FlowEntity.ScopeId), nameof(FlowEntity.RecipeJson)], ct);
                    // PendingJson (signals kept for a step that has not parked yet) on a runs table of an earlier version
                    if (lease.Db.Model.FindEntityType(typeof(FlowRunEntity))?.GetTableName() is { } runsTable)
                        await QdEfStoreSchema.EnsureColumnsAsync(lease.Db, runsTable, [nameof(FlowRunEntity.PendingJson), nameof(FlowRunEntity.Debug), nameof(FlowRunEntity.WaitKind), nameof(FlowRunEntity.WaitNodeId), nameof(FlowRunEntity.WaitSince), nameof(FlowRunEntity.WaitRef), nameof(FlowRunEntity.WaitDetail), nameof(FlowRunEntity.WaitDataJson)], ct);
                    if (lease.Db.Model.FindEntityType(typeof(FlowRunStepEntity))?.GetTableName() is { } stepsTable)
                        await QdEfStoreSchema.EnsureColumnsAsync(lease.Db, stepsTable, [nameof(FlowRunStepEntity.TraceJson)], ct);
                    // The indexes on columns added just now (the scope of a flow) on a table of an earlier version
                    await QdEfStoreSchema.EnsureIndexesAsync(lease.Db, ct);
                    await RewritePreviousNamesAsync(lease.Db, ct);
                    _initialized = true;
                }
            }
            catch
            {
                await lease.DisposeAsync();
                throw;
            }
            finally
            {
                _initLock.Release();
            }
        }
        return lease;
    }

    /// <summary>
    /// A lease for writing. SQLite takes one writer at a time and a writer that finds the database locked sleeps and polls (1, 2, 5, 10 ... ms) instead of
    /// being woken, so 20 runs checkpointing at once spend most of their time asleep. The store therefore queues its writes in process and lets a
    /// waiting writer start the moment the one before it commits. Other providers lock rows and need no gate.
    /// </summary>
    private async Task<Lease> OpenWriteAsync(CancellationToken ct)
    {
        var lease = await OpenAsync(ct);
        if (!IsSqlite(lease.Db.Database.ProviderName)) return lease;
        try
        {
            await _writeGate.WaitAsync(ct);
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
        lease.Gate = _writeGate;
        return lease;
    }

    public async Task ReadyAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
    }

    // ---------------------------------------------------------------- raw SQL (multi-row inserts, the claim's candidate query)

    /// <summary>The names of an entity's table and columns as the provider delimits them (the model's own names, so a prefix, a schema or a renamed column is followed).</summary>
    private sealed class RawTable
    {
        private readonly IEntityType _entity;
        private readonly ISqlGenerationHelper _sql;
        private readonly StoreObjectIdentifier _store;

        public RawTable(DbContext db, Type entity)
        {
            _entity = db.Model.FindEntityType(entity) ?? throw new InvalidOperationException($"{entity.Name} is not in the model");
            _sql = db.GetService<ISqlGenerationHelper>();
            _store = StoreObjectIdentifier.Table(_entity.GetTableName()!, _entity.GetSchema());
        }

        public string Name => _sql.DelimitIdentifier(_store.Name, _store.Schema);

        public string Col(string property) => _sql.DelimitIdentifier(_entity.FindProperty(property)?.GetColumnName(_store) ?? throw new InvalidOperationException($"no column for {property}"));
    }

    /// <summary>
    /// Multi-row <c>INSERT</c>s of at most <paramref name="chunk"/> rows each, with parameters (never values in the text). SaveChanges would send one statement
    /// per row on some providers, so the flows tables, whose writes are the hot path, are written with raw statements; the chunk keeps the parameter count (rows × columns)
    /// under every dialect's limit (2,100 on SQL Server).
    /// </summary>
    private static async Task InsertManyAsync<T>(DbContext db, IReadOnlyList<T> rows, (string Property, Func<T, object?> Get)[] columns, int chunk, CancellationToken ct)
    {
        if (rows.Count == 0) return;
        var table = new RawTable(db, typeof(T));
        var helper = db.GetService<ISqlGenerationHelper>();
        var head = $"INSERT INTO {table.Name} ({string.Join(", ", columns.Select(c => table.Col(c.Property)))}) VALUES ";
        // Parameters are made by the provider's own command (a null needs a type: EF cannot map a bare DBNull)
        using var factory = db.Database.GetDbConnection().CreateCommand();
        for (var offset = 0; offset < rows.Count; offset += chunk)
        {
            var sql = new StringBuilder(head);
            var args = new List<object>(Math.Min(chunk, rows.Count - offset) * columns.Length);
            for (var i = offset; i < Math.Min(offset + chunk, rows.Count); i++)
            {
                if (i > offset) sql.Append(", ");
                sql.Append('(');
                for (var c = 0; c < columns.Length; c++)
                {
                    if (c > 0) sql.Append(", ");
                    var parameter = factory.CreateParameter();
                    parameter.ParameterName = helper.GenerateParameterName("p" + args.Count);
                    var value = columns[c].Get(rows[i]);
                    if (value == null)
                    {
                        parameter.DbType = DbType.String;
                        parameter.Value = DBNull.Value;
                    }
                    else parameter.Value = value;
                    sql.Append(parameter.ParameterName);
                    args.Add(parameter);
                }
                sql.Append(')');
            }
            await db.Database.ExecuteSqlRawAsync(sql.ToString(), args, ct);
        }
    }

    /// <summary>The most step rows in one insert statement (13 parameters each) on a remote database: one round trip per checkpoint, 1,300 parameters, under SQL Server's 2,100.</summary>
    public const int StepInsertChunk = 100;

    /// <summary>The most run rows in one insert statement (22 parameters each) on a remote database: 1,100 parameters.</summary>
    public const int RunInsertChunk = 50;

    /// <summary>On SQLite, in process, a statement costs about 2.7 us per parameter and the time per row grows with the statement: 10 step rows measured best (100 rows took 3x as long a run).</summary>
    public const int SqliteStepInsertChunk = 10;

    /// <summary>On SQLite the run rows of a start batch measured the same at 6, 25 and 50 per statement, so the fewest statements (the contract's 50) are kept.</summary>
    public const int SqliteRunInsertChunk = 50;

    private static bool IsSqlite(string? providerName) => providerName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>The step rows per insert statement for a provider (by <c>Database.ProviderName</c>).</summary>
    public static int StepChunkFor(string? providerName) => IsSqlite(providerName) ? SqliteStepInsertChunk : StepInsertChunk;

    /// <summary>The run rows per insert statement for a provider (by <c>Database.ProviderName</c>).</summary>
    public static int RunChunkFor(string? providerName) => IsSqlite(providerName) ? SqliteRunInsertChunk : RunInsertChunk;

    private static readonly (string Property, Func<FlowRunStepEntity, object?> Get)[] StepColumns =
    [
        (nameof(FlowRunStepEntity.RunId), s => s.RunId), (nameof(FlowRunStepEntity.Seq), s => s.Seq), (nameof(FlowRunStepEntity.NodeId), s => s.NodeId), (nameof(FlowRunStepEntity.Type), s => s.Type),
        (nameof(FlowRunStepEntity.Status), s => s.Status), (nameof(FlowRunStepEntity.Visit), s => s.Visit), (nameof(FlowRunStepEntity.Attempt), s => s.Attempt), (nameof(FlowRunStepEntity.Port), s => s.Port),
        (nameof(FlowRunStepEntity.InputJson), s => s.InputJson), (nameof(FlowRunStepEntity.OutputJson), s => s.OutputJson), (nameof(FlowRunStepEntity.ErrorJson), s => s.ErrorJson),
        (nameof(FlowRunStepEntity.StartedAt), s => s.StartedAt), (nameof(FlowRunStepEntity.CompletedAt), s => s.CompletedAt), (nameof(FlowRunStepEntity.TraceJson), s => s.TraceJson),
    ];

    private static readonly (string Property, Func<FlowRunEntity, object?> Get)[] RunColumns =
    [
        (nameof(FlowRunEntity.Id), r => r.Id), (nameof(FlowRunEntity.FlowId), r => r.FlowId), (nameof(FlowRunEntity.FlowName), r => r.FlowName), (nameof(FlowRunEntity.FlowVersion), r => r.FlowVersion),
        (nameof(FlowRunEntity.Status), r => r.Status), (nameof(FlowRunEntity.TriggerJson), r => r.TriggerJson), (nameof(FlowRunEntity.InputJson), r => r.InputJson), (nameof(FlowRunEntity.StateJson), r => r.StateJson),
        (nameof(FlowRunEntity.OutputJson), r => r.OutputJson), (nameof(FlowRunEntity.ErrorJson), r => r.ErrorJson), (nameof(FlowRunEntity.DraftDefinitionJson), r => r.DraftDefinitionJson),
        (nameof(FlowRunEntity.CorrelationId), r => r.CorrelationId), (nameof(FlowRunEntity.Hops), r => r.Hops), (nameof(FlowRunEntity.DedupKey), r => r.DedupKey), (nameof(FlowRunEntity.CancelRequested), r => r.CancelRequested),
        (nameof(FlowRunEntity.StartedBy), r => r.StartedBy), (nameof(FlowRunEntity.CreatedAt), r => r.CreatedAt), (nameof(FlowRunEntity.StartedAt), r => r.StartedAt), (nameof(FlowRunEntity.CompletedAt), r => r.CompletedAt),
        (nameof(FlowRunEntity.WakeAt), r => r.WakeAt), (nameof(FlowRunEntity.ClaimToken), r => r.ClaimToken), (nameof(FlowRunEntity.LeaseUntil), r => r.LeaseUntil),
        (nameof(FlowRunEntity.Debug), r => r.Debug ?? false), (nameof(FlowRunEntity.WaitKind), r => r.WaitKind), (nameof(FlowRunEntity.WaitNodeId), r => r.WaitNodeId), (nameof(FlowRunEntity.WaitSince), r => r.WaitSince),
        (nameof(FlowRunEntity.WaitRef), r => r.WaitRef), (nameof(FlowRunEntity.WaitDetail), r => r.WaitDetail), (nameof(FlowRunEntity.WaitDataJson), r => r.WaitDataJson),
    ];

    /// <summary>A row of the claim's candidate query (ids and flows of what is due, no document column).</summary>
    private sealed class CandidateRow
    {
        public string Id { get; set; } = "";
        public string FlowId { get; set; } = "";
        public string Status { get; set; } = "";
        public bool CancelRequested { get; set; }
        public string CreatedAt { get; set; } = "";
    }

    /// <summary>A row limit the provider understands (SQL Server has no <c>LIMIT</c>; <c>OFFSET 0 ROWS FETCH NEXT</c> is allowed in a derived table).</summary>
    private static string Cut(DbContext db, int rows) =>
        db.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true ? $"OFFSET 0 ROWS FETCH NEXT {rows} ROWS ONLY" : $"LIMIT {rows}";

    /// <summary>
    /// The one statement of an idle tick: queued runs by <c>CreatedAt</c>, waiting runs whose <c>WakeAt</c> is due, running runs whose lease expired, three indexed branches
    /// joined with <c>UNION ALL</c>, each cut at <paramref name="cap"/> so the cost follows the work taken and not the backlog, then the cut of the union. No branch looks at
    /// <c>CancelRequested</c>: cancelling a waiting run makes it due at once (its <c>WakeAt</c> is the epoch). Identifiers come from the model, the cap is an integer.
    /// </summary>
    private static async Task<List<CandidateRow>> CandidatesAsync(DbContext db, string now, int cap, CancellationToken ct)
    {
        var t = new RawTable(db, typeof(FlowRunEntity));
        var helper = db.GetService<ISqlGenerationHelper>();
        string Branch(string alias, string where, string order) =>
            $"SELECT * FROM (SELECT {t.Col("Id")}, {t.Col("FlowId")}, {t.Col("Status")}, {t.Col("CancelRequested")}, {t.Col("CreatedAt")} FROM {t.Name} WHERE {where} ORDER BY {order} {Cut(db, cap)}) AS {helper.DelimitIdentifier(alias)}";
        var byCreated = $"{t.Col("CreatedAt")}, {t.Col("Id")}";
        var sql = string.Join(" UNION ALL ",
        [
            Branch("due1", $"{t.Col("Status")} = '{FlowRunStatuses.Queued}'", byCreated),
            Branch("due2", $"{t.Col("Status")} = '{FlowRunStatuses.Waiting}' AND {t.Col("WakeAt")} <= {{0}}", $"{t.Col("WakeAt")}, {t.Col("Id")}"),
            Branch("due3", $"{t.Col("Status")} = '{FlowRunStatuses.Running}' AND ({t.Col("LeaseUntil")} IS NULL OR {t.Col("LeaseUntil")} < {{1}})", byCreated),
        ]) + $" ORDER BY {byCreated} {Cut(db, cap)}";
        var rows = await db.Database.SqlQueryRaw<CandidateRow>(sql, now, now).ToListAsync(ct);
        // The wrapping query does not promise the union's order on every provider: oldest first, as the engine expects
        return [.. rows.OrderBy(r => r.CreatedAt, StringComparer.Ordinal).ThenBy(r => r.Id, StringComparer.Ordinal)];
    }

    // ---------------------------------------------------------------- mapping

    private static string? Text(JsonNode? node) => node?.ToJsonString();

    private static T? Read<T>(string? json) where T : JsonNode => string.IsNullOrEmpty(json) ? null : JsonNode.Parse(json) as T;

    private static JsonNode? ReadAny(string? json) => string.IsNullOrEmpty(json) ? null : JsonNode.Parse(json);

    private static FlowActors? RunnersOf(string? json) =>
        string.IsNullOrEmpty(json) ? null : FlowActors.FromJson(JsonNode.Parse(json)) is { IsEmpty: false } actors ? actors : null;

    private static FlowRecipe? RecipeOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return JsonNode.Parse(json) is JsonObject o && o["recipe"] is JsonValue r && r.TryGetValue<string>(out var recipe) && o["hash"] is JsonValue h && h.TryGetValue<string>(out var hash)
                ? new FlowRecipe(recipe, o["params"] as JsonObject ?? new JsonObject(), hash) : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static string? RecipeText(FlowRecipe? recipe) => recipe == null ? null : new JsonObject { ["recipe"] = recipe.Recipe, ["params"] = recipe.Params.DeepClone(), ["hash"] = recipe.Hash }.ToJsonString();

    private static string? RunnersText(FlowActors? runners) => runners == null || runners.IsEmpty ? null : runners.ToJson().ToJsonString();

    private static FlowTrigger TriggerOf(string type, string? ev, string? filter, string? cron, string? zone) =>
        new(type, string.IsNullOrEmpty(ev) ? null : ev, string.IsNullOrEmpty(filter) ? null : filter, string.IsNullOrEmpty(cron) ? null : cron, string.IsNullOrEmpty(zone) ? null : zone);

    private static FlowLimitColumns LimitsOf(int concurrent, string overlap, int queued) =>
        new(concurrent == 0 ? 10 : concurrent, overlap == "skip" ? "skip" : "queue", queued == 0 ? 1000 : queued);

    /// <summary>The columns of a flow row that are not documents (what a list projects).</summary>
    private static readonly Expression<Func<FlowEntity, FlowListRow>> ListRowOf = f => new FlowListRow
    {
        Id = f.Id, Name = f.Name, Title = f.Title, Description = f.Description, Enabled = f.Enabled, PublishedVersion = f.PublishedVersion, HasDraftChanges = f.DraftChanged,
        Trigger = new FlowTrigger(f.TriggerType, f.TriggerEvent, f.TriggerFilter, f.TriggerCron, f.TriggerTimeZone),
        Limits = new FlowLimitColumns(f.MaxConcurrentRuns, f.Overlap, f.MaxQueued),
        Origin = f.Origin, OriginSource = f.OriginSource, OriginDetail = f.OriginDetail, ContentHash = f.ContentHash, Missing = f.Missing, EnabledBySource = f.EnabledBySource,
        LastRun = f.LastRunId == null ? null : new FlowLastRun(f.LastRunId, f.LastRunStatus ?? "", f.LastRunAt ?? ""),
        LastTriggerError = TriggerErrorOf(f.LastTriggerErrorJson),
        CreatedAt = f.CreatedAt, CreatedBy = f.CreatedBy, UpdatedAt = f.UpdatedAt, UpdatedBy = f.UpdatedBy,
    };

    private static FlowTriggerError? TriggerErrorOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<FlowTriggerError>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private sealed record FlowColumns(
        string Id, string Name, string Title, string Description, bool Enabled, int? PublishedVersion, bool DraftChanged, string TriggerType, string? TriggerEvent, string? TriggerCron,
        string? TriggerTimeZone, string? TriggerFilter, int MaxConcurrentRuns, string Overlap, int MaxQueued, string? RunnersJson, string? ScopePlugin, string? ScopeId, string? RecipeJson, string Origin, string? OriginSource, string? OriginDetail, string? ContentHash,
        bool Missing, bool EnabledBySource, string? LastTriggerErrorJson, string? LastRunId, string? LastRunStatus, string? LastRunAt, string CreatedAt, string? CreatedBy, string UpdatedAt, string? UpdatedBy);

    private static FlowListRow ToListRow(FlowColumns f) => new()
    {
        Id = f.Id, Name = f.Name, Title = f.Title, Description = f.Description, Enabled = f.Enabled, PublishedVersion = f.PublishedVersion, HasDraftChanges = f.DraftChanged,
        Trigger = TriggerOf(f.TriggerType, f.TriggerEvent, f.TriggerFilter, f.TriggerCron, f.TriggerTimeZone), Limits = LimitsOf(f.MaxConcurrentRuns, f.Overlap, f.MaxQueued),
        Runners = RunnersOf(f.RunnersJson),
        Scope = string.IsNullOrEmpty(f.ScopePlugin) || string.IsNullOrEmpty(f.ScopeId) ? null : new FlowScope(f.ScopePlugin, f.ScopeId),
        Recipe = RecipeOf(f.RecipeJson),
        Origin = f.Origin == FlowOrigins.Code ? FlowOrigins.Code : FlowOrigins.Ui, OriginSource = f.OriginSource, OriginDetail = f.OriginDetail, ContentHash = f.ContentHash, Missing = f.Missing,
        EnabledBySource = f.EnabledBySource, LastRun = string.IsNullOrEmpty(f.LastRunId) ? null : new FlowLastRun(f.LastRunId, f.LastRunStatus ?? "", f.LastRunAt ?? ""),
        LastTriggerError = TriggerErrorOf(f.LastTriggerErrorJson),
        CreatedAt = f.CreatedAt, CreatedBy = f.CreatedBy, UpdatedAt = f.UpdatedAt, UpdatedBy = f.UpdatedBy,
    };

    private static readonly Expression<Func<FlowEntity, FlowColumns>> ColumnsOf = f => new FlowColumns(
        f.Id, f.Name, f.Title, f.Description, f.Enabled, f.PublishedVersion, f.DraftChanged, f.TriggerType, f.TriggerEvent, f.TriggerCron, f.TriggerTimeZone, f.TriggerFilter, f.MaxConcurrentRuns, f.Overlap,
        f.MaxQueued, f.RunnersJson, f.ScopePlugin, f.ScopeId, f.RecipeJson, f.Origin, f.OriginSource, f.OriginDetail, f.ContentHash, f.Missing, f.EnabledBySource, f.LastTriggerErrorJson, f.LastRunId, f.LastRunStatus, f.LastRunAt, f.CreatedAt, f.CreatedBy, f.UpdatedAt, f.UpdatedBy);

    private static FlowRecord ToRecord(FlowEntity e)
    {
        var row = ToListRow(new FlowColumns(e.Id, e.Name, e.Title, e.Description, e.Enabled, e.PublishedVersion, e.DraftChanged, e.TriggerType, e.TriggerEvent, e.TriggerCron, e.TriggerTimeZone, e.TriggerFilter,
            e.MaxConcurrentRuns, e.Overlap, e.MaxQueued, e.RunnersJson, e.ScopePlugin, e.ScopeId, e.RecipeJson, e.Origin, e.OriginSource, e.OriginDetail, e.ContentHash, e.Missing, e.EnabledBySource, e.LastTriggerErrorJson, e.LastRunId, e.LastRunStatus, e.LastRunAt, e.CreatedAt, e.CreatedBy, e.UpdatedAt, e.UpdatedBy));
        return new FlowRecord
        {
            Id = row.Id, Name = row.Name, Title = row.Title, Description = row.Description, Enabled = row.Enabled, PublishedVersion = row.PublishedVersion, HasDraftChanges = row.HasDraftChanges,
            Trigger = row.Trigger, Limits = row.Limits, Runners = row.Runners, Scope = row.Scope, Recipe = row.Recipe, Origin = row.Origin, OriginSource = row.OriginSource, OriginDetail = row.OriginDetail, ContentHash = row.ContentHash, Missing = row.Missing,
            EnabledBySource = row.EnabledBySource, LastRun = row.LastRun, LastTriggerError = row.LastTriggerError, CreatedAt = row.CreatedAt, CreatedBy = row.CreatedBy, UpdatedAt = row.UpdatedAt, UpdatedBy = row.UpdatedBy,
            Draft = Read<JsonObject>(e.DraftJson) ?? new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray(), ["edges"] = new JsonArray() },
            DraftRevision = e.DraftRevision,
        };
    }

    private static FlowEntity ToEntity(FlowRecord f) => new()
    {
        Id = f.Id, Name = f.Name, Title = f.Title, Description = f.Description, Enabled = f.Enabled, DraftJson = f.Draft.ToJsonString(), DraftRevision = f.DraftRevision, PublishedVersion = f.PublishedVersion,
        DraftChanged = f.HasDraftChanges, TriggerType = f.Trigger.Type, TriggerEvent = f.Trigger.Event, TriggerCron = f.Trigger.Cron, TriggerTimeZone = f.Trigger.TimeZone, TriggerFilter = f.Trigger.Filter,
        MaxConcurrentRuns = f.Limits.MaxConcurrentRuns, Overlap = f.Limits.Overlap, MaxQueued = f.Limits.MaxQueued, RunnersJson = RunnersText(f.Runners), ScopePlugin = f.Scope?.Plugin, ScopeId = f.Scope?.Id, RecipeJson = RecipeText(f.Recipe), Origin = f.Origin, OriginSource = f.OriginSource, OriginDetail = f.OriginDetail,
        ContentHash = f.ContentHash, Missing = f.Missing, EnabledBySource = f.EnabledBySource, CreatedAt = f.CreatedAt, CreatedBy = f.CreatedBy, UpdatedAt = f.UpdatedAt, UpdatedBy = f.UpdatedBy,
        LastRunId = f.LastRun?.Id, LastRunStatus = f.LastRun?.Status, LastRunAt = f.LastRun?.StartedAt,
        LastTriggerErrorJson = f.LastTriggerError == null ? null : System.Text.Json.JsonSerializer.Serialize(f.LastTriggerError),
    };

    // ---------------------------------------------------------------- flows

    public async Task<FlowPage<FlowListRow>> ListFlowsAsync(FlowListQuery query, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        IQueryable<FlowEntity> flows = l.Db.Set<FlowEntity>();
        if (!string.IsNullOrWhiteSpace(query.Q))
        {
            var needle = query.Q.Trim().ToLowerInvariant();
            flows = flows.Where(f => f.Name.ToLower().Contains(needle) || f.Title.ToLower().Contains(needle));
        }
        if (query.Enabled is { } enabled) flows = flows.Where(f => f.Enabled == enabled);
        if (query.Scope is { } scope)
        {
            var (scopePlugin, scopeId) = (scope.Plugin, scope.Id);
            flows = flows.Where(f => f.ScopePlugin == scopePlugin && f.ScopeId == scopeId);
        }
        if (!string.IsNullOrEmpty(query.Origin))
        {
            var origin = query.Origin;
            flows = origin is FlowOrigins.Ui or FlowOrigins.Code ? flows.Where(f => f.Origin == origin) : flows.Where(f => f.OriginSource == origin);
        }
        var total = await flows.CountAsync(ct);
        var rows = await flows.OrderBy(f => f.Name).Skip(query.Paging.Skip).Take(query.Paging.Size).Select(ColumnsOf).ToListAsync(ct);
        return new FlowPage<FlowListRow>([.. rows.Select(ToListRow)], total);
    }

    public async Task<IReadOnlyList<FlowTriggerRow>> ListTriggerFlowsAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<FlowEntity>().Where(f => f.Enabled && f.PublishedVersion != null)
            .Select(f => new { f.Id, f.Name, f.PublishedVersion, f.TriggerType, f.TriggerEvent, f.TriggerFilter, f.TriggerCron, f.TriggerTimeZone, f.MaxConcurrentRuns, f.Overlap, f.MaxQueued, HasError = f.LastTriggerErrorJson != null })
            .ToListAsync(ct);
        return [.. rows.Select(r => new FlowTriggerRow(r.Id, r.Name, r.PublishedVersion ?? 0, TriggerOf(r.TriggerType, r.TriggerEvent, r.TriggerFilter, r.TriggerCron, r.TriggerTimeZone), LimitsOf(r.MaxConcurrentRuns, r.Overlap, r.MaxQueued), r.HasError))];
    }

    public async Task<FlowRecord?> GetFlowAsync(string idOrName, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<FlowEntity>().Where(f => f.Id == idOrName || f.Name == idOrName).ToListAsync(ct);
        var row = rows.FirstOrDefault(r => r.Id == idOrName) ?? rows.FirstOrDefault();
        return row == null ? null : ToRecord(row);
    }

    public async Task InsertFlowAsync(FlowRecord flow, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        try
        {
            l.Db.Set<FlowEntity>().Add(ToEntity(flow));
            await l.Db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (QdEfStoreSchema.IsUniqueViolation(e))
        {
            l.Db.ChangeTracker.Clear();
            if (await l.Db.Set<FlowEntity>().AnyAsync(f => f.Name == flow.Name, ct)) throw new FlowNameTakenException(flow.Name);
            throw;
        }
    }

    public async Task<bool> RecordTriggerErrorAsync(string flowId, FlowTriggerError error, TimeSpan minInterval, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        // The row is locked for the read and the write, so two copies judge the stored time one after the other
        if (!IsSqlite(l.Db.Database.ProviderName)) await LockFlowsAsync(l.Db, [flowId], ct);
        var stored = await l.Db.Set<FlowEntity>().Where(f => f.Id == flowId).Select(f => new { f.LastTriggerErrorJson }).FirstOrDefaultAsync(ct);
        if (stored == null) return false;
        if (TriggerErrorOf(stored.LastTriggerErrorJson) is { } current
            && DateTimeOffset.TryParse(error.At, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
            && DateTimeOffset.TryParse(current.At, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var was)
            && at - was < minInterval) return false;
        var json = System.Text.Json.JsonSerializer.Serialize(error);
        await l.Db.Set<FlowEntity>().Where(f => f.Id == flowId).ExecuteUpdateAsync(s => s.SetProperty(f => f.LastTriggerErrorJson, json), ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<int> ClearTriggerErrorAsync(IReadOnlyCollection<string> flowIds, CancellationToken ct = default)
    {
        if (flowIds.Count == 0) return 0;
        var ids = flowIds.ToList();
        await using var l = await OpenWriteAsync(ct);
        var have = await l.Db.Set<FlowEntity>().CountAsync(f => ids.Contains(f.Id) && f.LastTriggerErrorJson != null, ct);
        if (have > 0) await l.Db.Set<FlowEntity>().Where(f => ids.Contains(f.Id) && f.LastTriggerErrorJson != null).ExecuteUpdateAsync(s => s.SetProperty(f => f.LastTriggerErrorJson, (string?)null), ct);
        return have;
    }

    public async Task<bool> UpdateFlowAsync(FlowRecord flow, int expectedRevision, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        var e = ToEntity(flow);
        try
        {
            // The revision is the guard: the statement matches only while nobody saved the draft meanwhile. Creation and the last run are not touched
            return await l.Db.Set<FlowEntity>().Where(f => f.Id == flow.Id && f.DraftRevision == expectedRevision).ExecuteUpdateAsync(s => s
                .SetProperty(f => f.Name, e.Name).SetProperty(f => f.Title, e.Title).SetProperty(f => f.Description, e.Description).SetProperty(f => f.Enabled, e.Enabled)
                .SetProperty(f => f.DraftJson, e.DraftJson).SetProperty(f => f.PublishedVersion, e.PublishedVersion).SetProperty(f => f.DraftChanged, e.DraftChanged)
                .SetProperty(f => f.TriggerType, e.TriggerType).SetProperty(f => f.TriggerEvent, e.TriggerEvent).SetProperty(f => f.TriggerFilter, e.TriggerFilter)
                .SetProperty(f => f.TriggerCron, e.TriggerCron).SetProperty(f => f.TriggerTimeZone, e.TriggerTimeZone)
                .SetProperty(f => f.MaxConcurrentRuns, e.MaxConcurrentRuns).SetProperty(f => f.Overlap, e.Overlap).SetProperty(f => f.MaxQueued, e.MaxQueued).SetProperty(f => f.RunnersJson, e.RunnersJson).SetProperty(f => f.ScopePlugin, e.ScopePlugin).SetProperty(f => f.ScopeId, e.ScopeId).SetProperty(f => f.RecipeJson, e.RecipeJson)
                .SetProperty(f => f.Origin, e.Origin).SetProperty(f => f.OriginSource, e.OriginSource).SetProperty(f => f.OriginDetail, e.OriginDetail).SetProperty(f => f.ContentHash, e.ContentHash)
                .SetProperty(f => f.Missing, e.Missing).SetProperty(f => f.EnabledBySource, e.EnabledBySource)
                .SetProperty(f => f.UpdatedAt, e.UpdatedAt).SetProperty(f => f.UpdatedBy, e.UpdatedBy)
                .SetProperty(f => f.DraftRevision, expectedRevision + 1), ct) == 1;
        }
        catch (Exception ex) when (QdEfStoreSchema.IsUniqueViolation(ex))
        {
            throw new FlowNameTakenException(flow.Name);
        }
    }

    public async Task<bool> SetFlowStateAsync(string id, FlowStatePatch patch, FlowStamp stamp, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        return await l.Db.Set<FlowEntity>().Where(f => f.Id == id).ExecuteUpdateAsync(s =>
        {
            if (patch.Enabled is { } enabled) s.SetProperty(f => f.Enabled, enabled);
            if (patch.Missing is { } missing) s.SetProperty(f => f.Missing, missing);
            if (patch.EnabledBySource is { } bySource) s.SetProperty(f => f.EnabledBySource, bySource);
            if (patch.PublishedVersion is { } version) s.SetProperty(f => f.PublishedVersion, version.Value);
            if (patch.DraftChanged is { } changed) s.SetProperty(f => f.DraftChanged, changed);
            if (patch.Trigger is { } trigger)
                s.SetProperty(f => f.TriggerType, trigger.Type).SetProperty(f => f.TriggerEvent, trigger.Event).SetProperty(f => f.TriggerFilter, trigger.Filter)
                    .SetProperty(f => f.TriggerCron, trigger.Cron).SetProperty(f => f.TriggerTimeZone, trigger.TimeZone);
            if (patch.Limits is { } limits) s.SetProperty(f => f.MaxConcurrentRuns, limits.MaxConcurrentRuns).SetProperty(f => f.Overlap, limits.Overlap).SetProperty(f => f.MaxQueued, limits.MaxQueued);
            if (patch.Runners is { } runners) s.SetProperty(f => f.RunnersJson, RunnersText(runners.Value));
            if (patch.Scope is { } scope) s.SetProperty(f => f.ScopePlugin, scope.Value?.Plugin).SetProperty(f => f.ScopeId, scope.Value?.Id);
            if (patch.Recipe is { } recipe) s.SetProperty(f => f.RecipeJson, RecipeText(recipe.Value));
            if (patch.ContentHash is { } hash) s.SetProperty(f => f.ContentHash, hash.Value);
            if (patch.Origin is { } origin) s.SetProperty(f => f.Origin, origin);
            if (patch.OriginSource is { } source) s.SetProperty(f => f.OriginSource, source.Value);
            if (patch.OriginDetail is { } detail) s.SetProperty(f => f.OriginDetail, detail.Value);
            s.SetProperty(f => f.UpdatedAt, stamp.UpdatedAt);
            if (stamp.UpdatedBy is { } by) s.SetProperty(f => f.UpdatedBy, by.Value);
        }, ct) == 1;
    }

    public async Task DeleteFlowAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        await l.Db.Set<FlowRunStepEntity>().Where(s => l.Db.Set<FlowRunEntity>().Any(r => r.Id == s.RunId && r.FlowId == id)).ExecuteDeleteAsync(ct);
        // The tasks of the flow's runs and their actor rows go with them
        await l.Db.Set<FlowTaskActorEntity>().Where(a => l.Db.Set<FlowTaskEntity>().Any(t => t.Id == a.TaskId && t.FlowId == id)).ExecuteDeleteAsync(ct);
        await l.Db.Set<FlowTaskEntity>().Where(t => t.FlowId == id).ExecuteDeleteAsync(ct);
        await l.Db.Set<FlowEventWaitEntity>().Where(w => l.Db.Set<FlowRunEntity>().Any(r => r.Id == w.RunId && r.FlowId == id)).ExecuteDeleteAsync(ct);
        await l.Db.Set<FlowRunEntity>().Where(r => r.FlowId == id).ExecuteDeleteAsync(ct);
        await l.Db.Set<FlowVersionEntity>().Where(v => v.FlowId == id).ExecuteDeleteAsync(ct);
        await l.Db.Set<FlowHookEntity>().Where(h => h.FlowId == id).ExecuteDeleteAsync(ct);
        await l.Db.Set<FlowEntity>().Where(f => f.Id == id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
    }

    // ---------------------------------------------------------------- event waits

    public async Task AddEventWaitAsync(FlowEventWaitRow wait, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        await l.Db.Set<FlowEventWaitEntity>().Where(w => w.RunId == wait.RunId && w.StepId == wait.StepId && w.TokenId == wait.TokenId).ExecuteDeleteAsync(ct);
        l.Db.Set<FlowEventWaitEntity>().Add(new FlowEventWaitEntity { Id = wait.Id, RunId = wait.RunId, StepId = wait.StepId, TokenId = wait.TokenId, Type = wait.Type, MatchJson = wait.MatchJson, CreatedAt = wait.CreatedAt });
        await l.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<FlowEventWaitRow>> ListEventWaitsAsync(IReadOnlyCollection<string> types, CancellationToken ct = default)
    {
        if (types.Count == 0) return [];
        await using var l = await OpenAsync(ct);
        var wanted = types.ToList();
        var rows = await l.Db.Set<FlowEventWaitEntity>().AsNoTracking().Where(w => wanted.Contains(w.Type)).OrderBy(w => w.CreatedAt).ToListAsync(ct);
        return [.. rows.Select(w => new FlowEventWaitRow(w.Id, w.RunId, w.StepId, w.TokenId, w.Type, w.MatchJson, w.CreatedAt))];
    }

    public async Task<int> DeleteEventWaitsAsync(IReadOnlyCollection<string> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return 0;
        await using var l = await OpenWriteAsync(ct);
        var wanted = ids.ToList();
        return await l.Db.Set<FlowEventWaitEntity>().Where(w => wanted.Contains(w.Id)).ExecuteDeleteAsync(ct);
    }

    public async Task InsertEventWaitsAsync(IReadOnlyList<FlowEventWaitRow> waits, CancellationToken ct = default)
    {
        if (waits.Count == 0) return;
        var first = waits[0];
        await using var l = await OpenWriteAsync(ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        await l.Db.Set<FlowEventWaitEntity>().Where(w => w.RunId == first.RunId && w.StepId == first.StepId && w.TokenId == first.TokenId).ExecuteDeleteAsync(ct);
        foreach (var wait in waits) l.Db.Set<FlowEventWaitEntity>().Add(new FlowEventWaitEntity { Id = wait.Id, RunId = wait.RunId, StepId = wait.StepId, TokenId = wait.TokenId, Type = wait.Type, MatchJson = wait.MatchJson, CreatedAt = wait.CreatedAt });
        await l.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    public async Task<int> DeleteEventWaitsOfRunAsync(string runId, string? stepId = null, CancellationToken ct = default, string? tokenId = null)
    {
        await using var l = await OpenWriteAsync(ct);
        return await l.Db.Set<FlowEventWaitEntity>().Where(w => w.RunId == runId && (stepId == null || w.StepId == stepId) && (tokenId == null || w.TokenId == tokenId)).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<FlowEventWaitCount>> EventWaitCountsAsync(int limit, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await (from w in l.Db.Set<FlowEventWaitEntity>().AsNoTracking()
                          join r in l.Db.Set<FlowRunEntity>() on w.RunId equals r.Id
                          join f in l.Db.Set<FlowEntity>() on r.FlowId equals f.Id
                          group w by new { FlowId = f.Id, FlowName = f.Name, w.Type } into g
                          select new { g.Key.FlowId, g.Key.FlowName, g.Key.Type, N = g.Count() }).ToListAsync(ct);
        // Ordered here, ordinally, so every store and every database lists the same way
        return [.. rows.OrderBy(r => r.FlowName, StringComparer.Ordinal).ThenBy(r => r.Type, StringComparer.Ordinal).Take(limit).Select(r => new FlowEventWaitCount(r.FlowId, r.FlowName, r.Type, r.N))];
    }

    public async Task<int> CountEventWaitsAsync(string? runId = null, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<FlowEventWaitEntity>().CountAsync(w => runId == null || w.RunId == runId, ct);
    }

    // ---------------------------------------------------------------- webhook tokens

    public async Task<string?> FlowOfHookAsync(string token, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<FlowHookEntity>().Where(h => h.Token == token).Select(h => h.FlowId).FirstOrDefaultAsync(ct);
    }

    public async Task<string?> HookOfFlowAsync(string flowId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<FlowHookEntity>().Where(h => h.FlowId == flowId).Select(h => h.Token).FirstOrDefaultAsync(ct);
    }

    public async Task<bool> SetHookAsync(string flowId, string token, string at, CancellationToken ct = default)
    {
        try
        {
            await using var l = await OpenWriteAsync(ct);
            await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
            var owner = await l.Db.Set<FlowHookEntity>().Where(h => h.Token == token).Select(h => h.FlowId).FirstOrDefaultAsync(ct);
            if (owner != null && owner != flowId) return false;
            await l.Db.Set<FlowHookEntity>().Where(h => h.FlowId == flowId).ExecuteDeleteAsync(ct);
            l.Db.Set<FlowHookEntity>().Add(new FlowHookEntity { Token = token, FlowId = flowId, CreatedAt = at });
            await l.Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch (Exception e) when (QdEfStoreSchema.IsUniqueViolation(e))
        {
            return false;
        }
    }

    public async Task<FlowChangeStamp> ChangeStampAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        // One query: the count and the latest UpdatedAt (an empty table answers no group)
        var row = await l.Db.Set<FlowEntity>().GroupBy(_ => 1).Select(g => new { Count = g.Count(), Latest = g.Max(f => f.UpdatedAt) }).FirstOrDefaultAsync(ct);
        return row == null ? new FlowChangeStamp(0, null) : new FlowChangeStamp(row.Count, row.Latest);
    }

    // ---------------------------------------------------------------- tasks for people

    private static FlowTaskPerson? Person(string? id, string? name) => string.IsNullOrEmpty(id) ? null : new FlowTaskPerson(id, name ?? id);

    /// <summary>An open task past its due time reads as expired (the transition itself is written by the sweep or an action).</summary>
    private static FlowTaskRecord ToTask(FlowTaskEntity e, string? now)
    {
        var task = ToTask(e);
        return now != null && task.Status == FlowTaskStatuses.Open && task.DueAt != null && string.CompareOrdinal(task.DueAt, now) <= 0 ? task with { Status = FlowTaskStatuses.Expired } : task;
    }

    private static FlowTaskRecord ToTask(FlowTaskEntity e) => new()
    {
        Id = e.Id, RunId = e.RunId, FlowId = e.FlowId, FlowName = e.FlowName, NodeId = e.NodeId, Visit = e.Visit, Title = e.Title, Description = e.Description,
        Form = Read<JsonArray>(e.FormJson) ?? [], Outcomes = Read<JsonArray>(e.OutcomesJson) ?? [], Actors = FlowActors.FromJson(Read<JsonObject>(e.ActorsJson)) ?? new FlowActors(),
        Status = e.Status, ClaimedBy = Person(e.ClaimedBy, e.ClaimedByName), ClaimedAt = e.ClaimedAt, CompletedBy = Person(e.CompletedBy, e.CompletedByName), CompletedAt = e.CompletedAt,
        Outcome = e.Outcome, Values = Read<JsonObject>(e.ValuesJson), Comment = e.Comment, DueAt = e.DueAt, RemindAt = e.RemindAt, CreatedAt = e.CreatedAt,
    };

    private static FlowTaskEntity ToEntity(FlowTaskRecord t) => new()
    {
        Id = t.Id, RunId = t.RunId, FlowId = t.FlowId, FlowName = t.FlowName, NodeId = t.NodeId, Visit = t.Visit, Title = t.Title, Description = t.Description,
        FormJson = t.Form.Count > 0 ? t.Form.ToJsonString() : null, OutcomesJson = t.Outcomes.ToJsonString(), ActorsJson = t.Actors.ToJson().ToJsonString(), Status = t.Status,
        ClaimedBy = t.ClaimedBy?.Id, ClaimedByName = t.ClaimedBy?.Name, ClaimedAt = t.ClaimedAt, CompletedBy = t.CompletedBy?.Id, CompletedByName = t.CompletedBy?.Name, CompletedAt = t.CompletedAt,
        Outcome = t.Outcome, ValuesJson = Text(t.Values), Comment = t.Comment, DueAt = t.DueAt, RemindAt = t.RemindAt, CreatedAt = t.CreatedAt,
    };

    private static List<FlowTaskActorEntity> ActorRows(string taskId, FlowActors actors) =>
        [.. FlowActorRules.Keys(actors).Select(k => new FlowTaskActorEntity { TaskId = taskId, Kind = k.Kind, Value = k.Value })];

    /// <summary>The tasks of a query's filters as one <c>IQueryable</c>: statuses, flow, run, and "mine" (an actor row with one of the keys, or a claim by the user).</summary>
    private static IQueryable<FlowTaskEntity> TasksWhere(DbContext db, IReadOnlyList<string>? status, string? flow, string? run, FlowTaskMine? mine, string? now = null)
    {
        IQueryable<FlowTaskEntity> tasks = db.Set<FlowTaskEntity>();
        if (status is { Count: > 0 } && now == null) tasks = tasks.Where(t => status.Contains(t.Status));
        else if (status is { Count: > 0 })
        {
            // Reads never write: an open task past its due time is `expired` here, in the same statement (served by the (Status, DueAt) index)
            var at = now!;
            Expression<Func<FlowTaskEntity, bool>>? any = null;
            var others = status.Where(s => s != FlowTaskStatuses.Open && s != FlowTaskStatuses.Expired).ToList();
            if (status.Contains(FlowTaskStatuses.Open))
                any = t => t.Status == FlowTaskStatuses.Open && (t.DueAt == null || string.Compare(t.DueAt, at) > 0);
            if (status.Contains(FlowTaskStatuses.Expired))
            {
                Expression<Func<FlowTaskEntity, bool>> expired = t => t.Status == FlowTaskStatuses.Expired || (t.Status == FlowTaskStatuses.Open && t.DueAt != null && string.Compare(t.DueAt, at) <= 0);
                any = any == null ? expired : Or(any, expired);
            }
            if (others.Count > 0)
            {
                Expression<Func<FlowTaskEntity, bool>> rest = t => others.Contains(t.Status);
                any = any == null ? rest : Or(any, rest);
            }
            tasks = tasks.Where(any!);
        }
        if (!string.IsNullOrEmpty(flow)) tasks = tasks.Where(t => t.FlowId == flow || t.FlowName == flow);
        if (!string.IsNullOrEmpty(run)) tasks = tasks.Where(t => t.RunId == run);
        if (mine != null)
        {
            var user = mine.UserId;
            var actors = db.Set<FlowTaskActorEntity>().AsQueryable();
            Expression<Func<FlowTaskActorEntity, bool>>? any = null;
            foreach (var key in mine.Keys)
            {
                var (kind, value) = (key.Kind, key.Value);
                Expression<Func<FlowTaskActorEntity, bool>> one = a => a.Kind == kind && a.Value == value;
                any = any == null ? one : Or(any, one);
            }
            if (any == null) tasks = tasks.Where(t => t.ClaimedBy == user);
            else
            {
                var named = actors.Where(any);
                tasks = tasks.Where(t => named.Any(a => a.TaskId == t.Id) || t.ClaimedBy == user);
            }
        }
        return tasks;
    }

    private static Expression<Func<T, bool>> Or<T>(Expression<Func<T, bool>> a, Expression<Func<T, bool>> b)
    {
        var parameter = Expression.Parameter(typeof(T), "a");
        var body = Expression.OrElse(new Replace(a.Parameters[0], parameter).Visit(a.Body)!, new Replace(b.Parameters[0], parameter).Visit(b.Body)!);
        return Expression.Lambda<Func<T, bool>>(body, parameter);
    }

    private sealed class Replace(ParameterExpression from, Expression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }

    public async Task<bool> InsertTaskAsync(FlowTaskRecord task, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        try
        {
            await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
            l.Db.Set<FlowTaskEntity>().Add(ToEntity(task));
            l.Db.Set<FlowTaskActorEntity>().AddRange(ActorRows(task.Id, task.Actors));
            await l.Db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch (Exception e) when (QdEfStoreSchema.IsUniqueViolation(e))
        {
            // One task per run, node and visit: another instance made it first
            l.Db.ChangeTracker.Clear();
            if (await l.Db.Set<FlowTaskEntity>().AnyAsync(t => t.RunId == task.RunId && t.NodeId == task.NodeId && t.Visit == task.Visit, ct)) return false;
            throw;
        }
    }

    public async Task<FlowTaskRecord?> GetTaskAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var e = await l.Db.Set<FlowTaskEntity>().Where(t => t.Id == id).FirstOrDefaultAsync(ct);
        return e == null ? null : ToTask(e);
    }

    public async Task<FlowTaskRecord?> GetTaskByVisitAsync(string runId, string nodeId, int visit, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var e = await l.Db.Set<FlowTaskEntity>().Where(t => t.RunId == runId && t.NodeId == nodeId && t.Visit == visit).FirstOrDefaultAsync(ct);
        return e == null ? null : ToTask(e);
    }

    public async Task<FlowPage<FlowTaskRecord>> ListTasksAsync(FlowTaskQuery query, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var tasks = TasksWhere(l.Db, query.Status, query.Flow, query.Run, query.Mine, query.Now);
        var total = await tasks.CountAsync(ct);
        var rows = await tasks.OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).Skip(query.Paging.Skip).Take(query.Paging.Size).ToListAsync(ct);
        return new FlowPage<FlowTaskRecord>([.. rows.Select(e => ToTask(e, query.Now))], total);
    }

    public async Task<FlowTaskCounts> CountTasksAsync(FlowTaskMine mine, string? now = null, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var user = mine.UserId;
        var row = await TasksWhere(l.Db, [FlowTaskStatuses.Open], null, null, mine, now).GroupBy(_ => 1)
            .Select(g => new { Open = g.Count(), Mine = g.Count(t => t.ClaimedBy == user), Others = g.Count(t => t.ClaimedBy != null && t.ClaimedBy != user) }).FirstOrDefaultAsync(ct);
        return row == null ? new FlowTaskCounts(0, 0) : new FlowTaskCounts(row.Open, row.Mine, row.Others);
    }

    public async Task<IReadOnlyList<string>> OpenTaskPermissionsAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<FlowTaskActorEntity>().Where(a => a.Kind == "permission" && l.Db.Set<FlowTaskEntity>().Any(t => t.Id == a.TaskId && t.Status == FlowTaskStatuses.Open)).Select(a => a.Value).Distinct().ToListAsync(ct);
    }

    public async Task<bool> ClaimTaskAsync(string id, FlowTaskPerson by, string at, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        // One conditional statement: open, and nobody else holds it
        return await l.Db.Set<FlowTaskEntity>().Where(t => t.Id == id && t.Status == FlowTaskStatuses.Open && (t.ClaimedBy == null || t.ClaimedBy == by.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ClaimedBy, by.Id).SetProperty(t => t.ClaimedByName, by.Name).SetProperty(t => t.ClaimedAt, at), ct) == 1;
    }

    public async Task<bool> ReleaseTaskAsync(string id, string? byId, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        return await l.Db.Set<FlowTaskEntity>().Where(t => t.Id == id && t.Status == FlowTaskStatuses.Open && t.ClaimedBy != null && (byId == null || t.ClaimedBy == byId))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ClaimedBy, (string?)null).SetProperty(t => t.ClaimedByName, (string?)null).SetProperty(t => t.ClaimedAt, (string?)null), ct) == 1;
    }

    public async Task<bool> CompleteTaskAsync(string id, FlowTaskPerson by, FlowTaskAnswer done, string at, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        var values = Text(done.Values);
        return await l.Db.Set<FlowTaskEntity>().Where(t => t.Id == id && t.Status == FlowTaskStatuses.Open && (t.ClaimedBy == null || t.ClaimedBy == by.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, FlowTaskStatuses.Completed).SetProperty(t => t.CompletedBy, by.Id).SetProperty(t => t.CompletedByName, by.Name)
                .SetProperty(t => t.CompletedAt, at).SetProperty(t => t.Outcome, done.Outcome).SetProperty(t => t.ValuesJson, values).SetProperty(t => t.Comment, done.Comment)
                .SetProperty(t => t.RemindAt, (string?)null), ct) == 1;
    }

    public async Task<bool> CloseTaskAsync(string id, string status, string at, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        return await l.Db.Set<FlowTaskEntity>().Where(t => t.Id == id && t.Status == FlowTaskStatuses.Open)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, status).SetProperty(t => t.CompletedAt, at).SetProperty(t => t.RemindAt, (string?)null), ct) == 1;
    }

    public async Task<IReadOnlyList<FlowTaskRecord>> CloseTasksOfRunAsync(string runId, string at, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        var open = await l.Db.Set<FlowTaskEntity>().Where(t => t.RunId == runId && t.Status == FlowTaskStatuses.Open).ToListAsync(ct);
        if (open.Count == 0) return [];
        // Each task is closed by its own conditional update and answered only when that update changed it: a task completed (or closed) between the read and the update is not
        // reported as cancelled, on providers that do not serialize writers
        var closed = new List<FlowTaskRecord>();
        foreach (var e in open)
        {
            var id = e.Id;
            var changed = await l.Db.Set<FlowTaskEntity>().Where(t => t.Id == id && t.Status == FlowTaskStatuses.Open)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Status, FlowTaskStatuses.Cancelled).SetProperty(t => t.CompletedAt, at).SetProperty(t => t.RemindAt, (string?)null), ct);
            if (changed == 1) closed.Add(ToTask(e) with { Status = FlowTaskStatuses.Cancelled, CompletedAt = at, RemindAt = null });
        }
        await tx.CommitAsync(ct);
        return closed;
    }

    public async Task<bool> ReassignTaskAsync(string id, FlowActors actors, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        var json = actors.ToJson().ToJsonString();
        var changed = await l.Db.Set<FlowTaskEntity>().Where(t => t.Id == id && t.Status == FlowTaskStatuses.Open)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ActorsJson, json).SetProperty(t => t.ClaimedBy, (string?)null).SetProperty(t => t.ClaimedByName, (string?)null).SetProperty(t => t.ClaimedAt, (string?)null), ct);
        if (changed != 1) return false;
        await l.Db.Set<FlowTaskActorEntity>().Where(a => a.TaskId == id).ExecuteDeleteAsync(ct);
        l.Db.Set<FlowTaskActorEntity>().AddRange(ActorRows(id, actors));
        await l.Db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task<IReadOnlyList<FlowTaskRecord>> DueTasksAsync(string now, int limit, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<FlowTaskEntity>().Where(t => t.Status == FlowTaskStatuses.Open && t.DueAt != null && string.Compare(t.DueAt, now) <= 0).OrderBy(t => t.DueAt).Take(limit).ToListAsync(ct);
        return [.. rows.Select(ToTask)];
    }

    public async Task<IReadOnlyList<FlowTaskRecord>> RemindableTasksAsync(string now, int limit, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<FlowTaskEntity>().Where(t => t.Status == FlowTaskStatuses.Open && t.RemindAt != null && string.Compare(t.RemindAt, now) <= 0).OrderBy(t => t.RemindAt).Take(limit).ToListAsync(ct);
        return [.. rows.Select(ToTask)];
    }

    public async Task ClearRemindAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        await l.Db.Set<FlowTaskEntity>().Where(t => t.Id == id).ExecuteUpdateAsync(s => s.SetProperty(t => t.RemindAt, (string?)null), ct);
    }

    // ---------------------------------------------------------------- custom actions

    private static FlowActionRecord ToAction(FlowActionEntity e) => new()
    {
        Id = e.Id, Name = e.Name, Title = e.Title, Group = e.GroupName, Definition = (JsonObject)JsonNode.Parse(e.DefinitionJson)!, Revision = e.Revision,
        CreatedAt = e.CreatedAt, CreatedBy = e.CreatedBy, UpdatedAt = e.UpdatedAt, UpdatedBy = e.UpdatedBy,
    };

    private static FlowActionEntity ToEntity(FlowActionRecord a) => new()
    {
        Id = a.Id, Name = a.Name, Title = a.Title, GroupName = a.Group, DefinitionJson = a.Definition.ToJsonString(), Revision = a.Revision,
        CreatedAt = a.CreatedAt, CreatedBy = a.CreatedBy, UpdatedAt = a.UpdatedAt, UpdatedBy = a.UpdatedBy,
    };

    public async Task<FlowPage<FlowActionRecord>> ListActionsAsync(string? q, FlowPageRequest paging, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        IQueryable<FlowActionEntity> actions = l.Db.Set<FlowActionEntity>();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var needle = q.Trim().ToLowerInvariant();
            actions = actions.Where(a => a.Name.ToLower().Contains(needle) || a.Title.ToLower().Contains(needle));
        }
        var total = await actions.CountAsync(ct);
        var rows = await actions.OrderBy(a => a.Name).Skip(paging.Skip).Take(paging.Size).ToListAsync(ct);
        return new FlowPage<FlowActionRecord>([.. rows.Select(ToAction)], total);
    }

    public async Task<IReadOnlyList<FlowActionRecord>> AllActionsAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return [.. (await l.Db.Set<FlowActionEntity>().OrderBy(a => a.Name).ToListAsync(ct)).Select(ToAction)];
    }

    public async Task<FlowActionRecord?> GetActionAsync(string idOrName, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var rows = await l.Db.Set<FlowActionEntity>().Where(a => a.Id == idOrName || a.Name == idOrName).ToListAsync(ct);
        var row = rows.FirstOrDefault(r => r.Id == idOrName) ?? rows.FirstOrDefault();
        return row == null ? null : ToAction(row);
    }

    public async Task InsertActionAsync(FlowActionRecord action, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        try
        {
            l.Db.Set<FlowActionEntity>().Add(ToEntity(action));
            await l.Db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (QdEfStoreSchema.IsUniqueViolation(e))
        {
            l.Db.ChangeTracker.Clear();
            if (await l.Db.Set<FlowActionEntity>().AnyAsync(a => a.Name == action.Name, ct)) throw new FlowNameTakenException(action.Name);
            throw;
        }
    }

    public async Task<bool> UpdateActionAsync(FlowActionRecord action, int expectedRevision, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        var e = ToEntity(action);
        // The revision is the guard; creation is not touched
        return await l.Db.Set<FlowActionEntity>().Where(a => a.Id == action.Id && a.Revision == expectedRevision).ExecuteUpdateAsync(s => s
            .SetProperty(a => a.Title, e.Title).SetProperty(a => a.GroupName, e.GroupName).SetProperty(a => a.DefinitionJson, e.DefinitionJson)
            .SetProperty(a => a.UpdatedAt, e.UpdatedAt).SetProperty(a => a.UpdatedBy, e.UpdatedBy).SetProperty(a => a.Revision, expectedRevision + 1), ct) == 1;
    }

    public async Task DeleteActionAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        await l.Db.Set<FlowActionEntity>().Where(a => a.Id == id).ExecuteDeleteAsync(ct);
    }

    public async Task<FlowChangeStamp> ActionStampAsync(CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var row = await l.Db.Set<FlowActionEntity>().GroupBy(_ => 1).Select(g => new { Count = g.Count(), Latest = g.Max(a => a.UpdatedAt), Revisions = g.Sum(a => (long)a.Revision) }).FirstOrDefaultAsync(ct);
        // The sum of the revisions is part of the stamp: two writes within one timestamp tick (same count, same latest) still change it
        return row == null ? new FlowChangeStamp(0, null) : new FlowChangeStamp(row.Count, row.Latest == null ? null : $"{row.Latest}#{row.Revisions}");
    }

    // ---------------------------------------------------------------- versions

    public async Task InsertVersionAsync(FlowVersionRecord v, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        l.Db.Set<FlowVersionEntity>().Add(new FlowVersionEntity { FlowId = v.FlowId, Version = v.Version, DefinitionJson = v.Definition.ToJsonString(), Note = v.Note, PublishedAt = v.PublishedAt, PublishedBy = v.PublishedBy });
        await l.Db.SaveChangesAsync(ct);
    }

    public async Task<FlowVersionRecord?> GetVersionAsync(string flowId, int version, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var e = await l.Db.Set<FlowVersionEntity>().Where(v => v.FlowId == flowId && v.Version == version).FirstOrDefaultAsync(ct);
        return e == null ? null : new FlowVersionRecord { FlowId = e.FlowId, Version = e.Version, Note = e.Note, PublishedAt = e.PublishedAt, PublishedBy = e.PublishedBy, Definition = Read<JsonObject>(e.DefinitionJson) ?? new JsonObject() };
    }

    public async Task<FlowPage<FlowVersionListRow>> ListVersionsAsync(string flowId, FlowPageRequest paging, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var all = l.Db.Set<FlowVersionEntity>().Where(v => v.FlowId == flowId);
        var total = await all.CountAsync(ct);
        var rows = await all.OrderByDescending(v => v.Version).Skip(paging.Skip).Take(paging.Size).Select(v => new { v.FlowId, v.Version, v.Note, v.PublishedAt, v.PublishedBy }).ToListAsync(ct);
        return new FlowPage<FlowVersionListRow>([.. rows.Select(v => new FlowVersionListRow { FlowId = v.FlowId, Version = v.Version, Note = v.Note, PublishedAt = v.PublishedAt, PublishedBy = v.PublishedBy })], total);
    }

    // ---------------------------------------------------------------- runs

    private static FlowRunEntity ToEntity(FlowRunRecord r) => new()
    {
        Id = r.Id, FlowId = r.FlowId, FlowName = r.FlowName, FlowVersion = r.FlowVersion, Status = r.Status, TriggerJson = Text(r.Trigger) ?? "null", InputJson = Text(r.Input) ?? "null", StateJson = r.State.ToJsonString(),
        OutputJson = Text(r.Output), ErrorJson = Text(r.Error), DraftDefinitionJson = Text(r.DraftDefinition), CorrelationId = r.CorrelationId, Hops = r.Hops, DedupKey = r.DedupKey, CancelRequested = r.CancelRequested,
        StartedBy = r.StartedBy == null ? null : new JsonObject { ["userId"] = r.StartedBy.UserId, ["userName"] = r.StartedBy.UserName }.ToJsonString(),
        CreatedAt = r.CreatedAt, StartedAt = r.StartedAt, CompletedAt = r.CompletedAt, WakeAt = r.WakeAt, ClaimToken = r.ClaimToken, LeaseUntil = r.LeaseUntil,
        Debug = r.Debug ? true : null, WaitKind = r.WaitKind, WaitNodeId = r.WaitNodeId, WaitSince = r.WaitSince, WaitRef = r.WaitRef, WaitDetail = r.WaitDetail, WaitDataJson = Text(r.WaitData),
    };

    private static FlowStartedBy? StartedByOf(string? json) =>
        Read<JsonObject>(json) is { } o ? new FlowStartedBy((string?)o["userId"] ?? "", (string?)o["userName"] ?? "") : null;

    private static FlowRunListRow ToListRow(FlowRunEntity e) => new()
    {
        Id = e.Id, FlowId = e.FlowId, FlowName = e.FlowName, FlowVersion = e.FlowVersion, Status = e.Status, Error = Read<JsonObject>(e.ErrorJson), CorrelationId = e.CorrelationId, Hops = e.Hops,
        CancelRequested = e.CancelRequested, StartedBy = StartedByOf(e.StartedBy), CreatedAt = e.CreatedAt, StartedAt = e.StartedAt, CompletedAt = e.CompletedAt,
        Debug = e.Debug == true, WakeAt = e.WakeAt, WaitKind = e.WaitKind, WaitNodeId = e.WaitNodeId, WaitSince = e.WaitSince, WaitRef = e.WaitRef, WaitDetail = e.WaitDetail, WaitData = Read<JsonObject>(e.WaitDataJson),
    };

    private static FlowRunRecord ToRecord(FlowRunEntity e)
    {
        var row = ToListRow(e);
        return new FlowRunRecord
        {
            Id = row.Id, FlowId = row.FlowId, FlowName = row.FlowName, FlowVersion = row.FlowVersion, Status = row.Status, Error = row.Error, CorrelationId = row.CorrelationId, Hops = row.Hops,
            CancelRequested = row.CancelRequested, StartedBy = row.StartedBy, CreatedAt = row.CreatedAt, StartedAt = row.StartedAt, CompletedAt = row.CompletedAt,
            Debug = row.Debug, WaitKind = row.WaitKind, WaitNodeId = row.WaitNodeId, WaitSince = row.WaitSince, WaitRef = row.WaitRef, WaitDetail = row.WaitDetail, WaitData = row.WaitData,
            Trigger = ReadAny(e.TriggerJson), Input = ReadAny(e.InputJson), State = Read<JsonObject>(e.StateJson) ?? FlowRunRecord.EmptyState(), Output = ReadAny(e.OutputJson),
            DraftDefinition = Read<JsonObject>(e.DraftDefinitionJson), DedupKey = e.DedupKey, WakeAt = row.WakeAt, ClaimToken = e.ClaimToken, LeaseUntil = e.LeaseUntil,
        };
    }

    /// <summary>The columns of a run that are not documents (what a list projects; <c>ErrorJson</c> is small and shown).</summary>
    private static readonly Expression<Func<FlowRunEntity, FlowRunEntity>> RunListColumns = r => new FlowRunEntity
    {
        Id = r.Id, FlowId = r.FlowId, FlowName = r.FlowName, FlowVersion = r.FlowVersion, Status = r.Status, ErrorJson = r.ErrorJson, CorrelationId = r.CorrelationId, Hops = r.Hops,
        CancelRequested = r.CancelRequested, StartedBy = r.StartedBy, CreatedAt = r.CreatedAt, StartedAt = r.StartedAt, CompletedAt = r.CompletedAt,
        WakeAt = r.WakeAt, Debug = r.Debug, WaitKind = r.WaitKind, WaitNodeId = r.WaitNodeId, WaitSince = r.WaitSince, WaitRef = r.WaitRef, WaitDetail = r.WaitDetail, WaitDataJson = r.WaitDataJson,
    };

    /// <summary>The flow's last-run columns follow the newest run (moved inside the write's own transaction).</summary>
    private static Task<int> TouchLastRunAsync(DbContext db, string flowId, string runId, string status, string at, CancellationToken ct) =>
        db.Set<FlowEntity>().Where(f => f.Id == flowId && (f.LastRunId == null || f.LastRunId == runId || f.LastRunAt == null || string.Compare(f.LastRunAt, at) <= 0))
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.LastRunId, runId).SetProperty(f => f.LastRunStatus, status).SetProperty(f => f.LastRunAt, at), ct);

    private static Task TouchLastRunAsync(DbContext db, FlowRunRecord run, CancellationToken ct) => TouchLastRunAsync(db, run.FlowId, run.Id, run.Status, run.StartedAt ?? run.CreatedAt, ct);

    private static async Task<HashSet<string>> ExistingKeysAsync(DbContext db, IReadOnlyCollection<string> keys, CancellationToken ct) =>
        keys.Count == 0 ? [] : [.. await db.Set<FlowRunEntity>().Where(r => r.DedupKey != null && keys.Contains(r.DedupKey)).Select(r => r.DedupKey!).ToListAsync(ct)];

    public async Task<bool> InsertRunAsync(FlowRunRecord run, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        try
        {
            await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
            if (run.DedupKey != null && (await ExistingKeysAsync(l.Db, [run.DedupKey], ct)).Count > 0) return false;
            l.Db.Set<FlowRunEntity>().Add(ToEntity(run));
            await l.Db.SaveChangesAsync(ct);
            await TouchLastRunAsync(l.Db, run, ct);
            await tx.CommitAsync(ct);
            return true;
        }
        catch (Exception e) when (run.DedupKey != null && QdEfStoreSchema.IsUniqueViolation(e))
        {
            // Another instance inserted the same key between the check and the insert
            return false;
        }
    }

    public async Task<int> InsertRunsAsync(IReadOnlyList<FlowRunRecord> runs, CancellationToken ct = default)
    {
        if (runs.Count == 0) return 0;
        try
        {
            await using var l = await OpenWriteAsync(ct);
            await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
            var existing = await ExistingKeysAsync(l.Db, [.. runs.Select(r => r.DedupKey).OfType<string>()], ct);
            var added = new List<FlowRunRecord>();
            foreach (var run in runs)
            {
                if (run.DedupKey != null && !existing.Add(run.DedupKey)) continue;
                added.Add(run);
            }
            // Multi-row inserts of at most 50 rows (22 parameters a row, under every dialect's limit), then one last-run update per flow: the newest run of the batch
            await InsertManyAsync(l.Db, [.. added.Select(ToEntity)], RunColumns, RunChunkFor(l.Db.Database.ProviderName), ct);
            var latest = new Dictionary<string, FlowRunRecord>(StringComparer.Ordinal);
            foreach (var run in added)
                if (!latest.TryGetValue(run.FlowId, out var seen) || string.CompareOrdinal(run.StartedAt ?? run.CreatedAt, seen.StartedAt ?? seen.CreatedAt) >= 0) latest[run.FlowId] = run;
            foreach (var run in latest.Values) await TouchLastRunAsync(l.Db, run, ct);
            await tx.CommitAsync(ct);
            return added.Count;
        }
        catch (Exception e) when (QdEfStoreSchema.IsUniqueViolation(e))
        {
            // A race with another instance on a key: one by one, each its own transaction
            var count = 0;
            foreach (var run in runs) if (await InsertRunAsync(run, ct)) count++;
            return count;
        }
    }

    public async Task<IReadOnlyDictionary<string, int>> ActiveRunCountsAsync(IReadOnlyCollection<string>? flowIds = null, CancellationToken ct = default)
    {
        if (flowIds is { Count: 0 }) return new Dictionary<string, int>();
        await using var l = await OpenAsync(ct);
        return await ActiveCountsAsync(l.Db, flowIds, ct);
    }

    private static async Task<Dictionary<string, int>> ActiveCountsAsync(DbContext db, IReadOnlyCollection<string>? flowIds, CancellationToken ct)
    {
        var slot = FlowRunStatuses.Slot.ToArray();
        IQueryable<FlowRunEntity> runs = db.Set<FlowRunEntity>().Where(r => slot.Contains(r.Status));
        if (flowIds != null) runs = runs.Where(r => flowIds.Contains(r.FlowId));
        return (await runs.GroupBy(r => r.FlowId).Select(g => new { FlowId = g.Key, N = g.Count() }).ToListAsync(ct)).ToDictionary(x => x.FlowId, x => x.N, StringComparer.Ordinal);
    }

    public async Task<IReadOnlyDictionary<string, FlowRunCounts>> RunCountsAsync(IReadOnlyCollection<string> flowIds, CancellationToken ct = default)
    {
        if (flowIds.Count == 0) return new Dictionary<string, FlowRunCounts>();
        await using var l = await OpenAsync(ct);
        var active = FlowRunStatuses.Active.ToArray();
        var rows = await l.Db.Set<FlowRunEntity>().Where(r => active.Contains(r.Status) && flowIds.Contains(r.FlowId)).GroupBy(r => new { r.FlowId, r.Status }).Select(g => new { g.Key.FlowId, g.Key.Status, N = g.Count() }).ToListAsync(ct);
        return rows.GroupBy(r => r.FlowId).ToDictionary(g => g.Key,
            g => new FlowRunCounts(g.Where(r => r.Status == FlowRunStatuses.Queued).Sum(r => r.N), g.Where(r => r.Status != FlowRunStatuses.Queued).Sum(r => r.N)), StringComparer.Ordinal);
    }

    public async Task<int> QueuedRunCountAsync(string flowId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<FlowRunEntity>().CountAsync(r => r.FlowId == flowId && r.Status == FlowRunStatuses.Queued, ct);
    }

    public async Task<int> UnfinishedRunCountAsync(string flowId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var active = FlowRunStatuses.Active.ToArray();
        return await l.Db.Set<FlowRunEntity>().CountAsync(r => r.FlowId == flowId && active.Contains(r.Status), ct);
    }

    /// <summary>
    /// <c>queued</c>, <c>waiting</c> and due, or <c>running</c> with an expired or released lease: the condition the claim's update repeats. A cancel asked on a waiting run
    /// made its <c>WakeAt</c> the epoch, and a run saved as waiting over a stored cancel gets the epoch too (SaveRunAsync), so it is due; no clause looks at <c>CancelRequested</c>. Translated to SQL, never evaluated on the client.
    /// </summary>
    private static Expression<Func<FlowRunEntity, bool>> Due(string now) => r =>
        r.Status == FlowRunStatuses.Queued
        || (r.Status == FlowRunStatuses.Waiting && r.WakeAt != null && string.Compare(r.WakeAt, now) <= 0)
        || (r.Status == FlowRunStatuses.Running && (r.LeaseUntil == null || string.Compare(r.LeaseUntil, now) < 0));

    public async Task<IReadOnlyList<FlowRunRecord>> ClaimRunsAsync(string now, int limit, FlowClaim claim, Func<string, int> maxConcurrent, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        var cap = Math.Max(limit * FlowStoreLimits.ClaimCandidateFactor, FlowStoreLimits.ClaimCandidateMinimum);
        // The one query of an idle tick: ids and flows of what is due, oldest first (no document column), three indexed branches cut at the cap
        var candidates = await CandidatesAsync(l.Db, now, cap, ct);
        if (candidates.Count == 0) return [];
        var queuedFlows = candidates.Where(r => r.Status == FlowRunStatuses.Queued && !r.CancelRequested).Select(r => r.FlowId).Distinct().ToList();
        // maxConcurrentRuns holds across replicas: where writers are not serialized (PostgreSQL, MySQL, SQL Server) the slots are counted and the queued runs taken in one
        // transaction that first locks the rows of the flows concerned, so a second replica waits for the first and counts after it. SQLite has one writer already.
        var locked = queuedFlows.Count > 0 && !IsSqlite(l.Db.Database.ProviderName);
        await using var tx = locked ? await l.Db.Database.BeginTransactionAsync(ct) : null;
        if (locked) await LockFlowsAsync(l.Db, queuedFlows, ct);
        // Grouped by flow over the (Status, FlowId) index alone: a `FlowId IN (...)` filter makes planners walk each flow's whole history
        var active = queuedFlows.Count > 0 ? await ActiveCountsAsync(l.Db, null, ct) : [];
        var taken = new Dictionary<string, int>(StringComparer.Ordinal);
        var ids = new List<string>();
        foreach (var r in candidates)
        {
            if (ids.Count >= limit) break;
            // A run with a cancel requested needs no slot: the engine only ends it
            if (r.Status == FlowRunStatuses.Queued && !r.CancelRequested)
            {
                if (active.GetValueOrDefault(r.FlowId) + taken.GetValueOrDefault(r.FlowId) >= maxConcurrent(r.FlowId)) continue;
                taken[r.FlowId] = taken.GetValueOrDefault(r.FlowId) + 1;
            }
            ids.Add(r.Id);
        }
        if (ids.Count == 0) return [];
        // One conditional update for all of them: a run another instance took meanwhile no longer matches its due condition
        var token = claim.Token;
        var lease = claim.LeaseUntil;
        await l.Db.Set<FlowRunEntity>().Where(r => ids.Contains(r.Id)).Where(Due(now))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, FlowRunStatuses.Running).SetProperty(r => r.ClaimToken, token).SetProperty(r => r.LeaseUntil, lease)
                // The run resumes: it waits for nothing now
                .SetProperty(r => r.WaitKind, (string?)null).SetProperty(r => r.WaitNodeId, (string?)null).SetProperty(r => r.WaitSince, (string?)null).SetProperty(r => r.WaitRef, (string?)null).SetProperty(r => r.WaitDetail, (string?)null).SetProperty(r => r.WaitDataJson, (string?)null), ct);
        var rows = await l.Db.Set<FlowRunEntity>().Where(r => r.ClaimToken == token && ids.Contains(r.Id)).OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToListAsync(ct);
        if (tx != null) await tx.CommitAsync(ct);
        return [.. rows.Select(ToRecord)];
    }

    /// <summary>Locks the rows of the flows (in id order, so two claims cannot deadlock) until the transaction ends: <c>FOR UPDATE</c>, or <c>UPDLOCK</c> on SQL Server.</summary>
    private static async Task LockFlowsAsync(DbContext db, IReadOnlyList<string> flowIds, CancellationToken ct)
    {
        var sorted = flowIds.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var t = new RawTable(db, typeof(FlowEntity));
        var sqlServer = db.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true;
        var marks = string.Join(", ", sorted.Select((_, i) => $"{{{i}}}"));
        var id = t.Col("Id");
        var sql = sqlServer
            ? $"SELECT {id} AS Value FROM {t.Name} WITH (UPDLOCK, ROWLOCK) WHERE {id} IN ({marks})"
            : $"SELECT {id} AS Value FROM {t.Name} WHERE {id} IN ({marks}) ORDER BY {id} FOR UPDATE";
        await db.Database.SqlQueryRaw<string>(sql, [.. sorted.Cast<object>()]).ToListAsync(ct);
    }

    public async Task<bool> SaveRunAsync(FlowRunRecord run, string claimToken, FlowStepWrites? steps = null, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        // The kept signals (PendingJson) are read and guarded in the same transaction: a signal recorded between the read and the write fails the guard and the park starts over, so one
        // of the two orders always sees the other
        for (var attempt = 0; ; attempt++)
        {
            await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
            var held = await l.Db.Set<FlowRunEntity>().Where(r => r.Id == run.Id && r.ClaimToken == claimToken).Select(r => new { r.PendingJson, r.StartedAt }).ToListAsync(ct);
            if (held.Count == 0) return false;
            var pending = held[0].PendingJson;
            var starting = held[0].StartedAt == null;
            var next = pending;
            var write = run;
            if (pending != null && Read<JsonArray>(pending) is { } kept)
            {
                // Kept signals go with a finished run; a run that parks on a signal takes the one for its node and visit and is due at once
                if (FlowRunStatuses.Finished.Contains(run.Status)) next = null;
                else if (run.Status == FlowRunStatuses.Waiting)
                {
                    var state = (JsonObject)run.State.DeepClone();
                    if (FlowSignals.TakeKept(kept, state))
                    {
                        write = run with { State = state, WakeAt = FlowTime.Epoch };
                        next = kept.Count > 0 ? kept.ToJsonString() : null;
                    }
                }
            }
            var touch = next != pending;
            var e = ToEntity(write);
            var parks = e.Status == FlowRunStatuses.Waiting;
            // The claim is the guard. CancelRequested is written only by RequestCancelAsync: a cancel made while the run works is not overwritten
            var written = await l.Db.Set<FlowRunEntity>().Where(r => r.Id == run.Id && r.ClaimToken == claimToken && r.PendingJson == pending).ExecuteUpdateAsync(s =>
            {
                s.SetProperty(r => r.FlowId, e.FlowId).SetProperty(r => r.FlowName, e.FlowName).SetProperty(r => r.FlowVersion, e.FlowVersion).SetProperty(r => r.Status, e.Status)
                    .SetProperty(r => r.TriggerJson, e.TriggerJson).SetProperty(r => r.InputJson, e.InputJson).SetProperty(r => r.StateJson, e.StateJson).SetProperty(r => r.OutputJson, e.OutputJson)
                    .SetProperty(r => r.ErrorJson, e.ErrorJson).SetProperty(r => r.DraftDefinitionJson, e.DraftDefinitionJson).SetProperty(r => r.CorrelationId, e.CorrelationId)
                    .SetProperty(r => r.Hops, e.Hops).SetProperty(r => r.DedupKey, e.DedupKey).SetProperty(r => r.StartedBy, e.StartedBy).SetProperty(r => r.CreatedAt, e.CreatedAt)
                    .SetProperty(r => r.StartedAt, e.StartedAt).SetProperty(r => r.CompletedAt, e.CompletedAt)
                    // A run parked while its row has a cancel requested is due at once: the stored flag decides, in the same statement, so a cancel is never lost
                    .SetProperty(r => r.WakeAt, r => parks && r.CancelRequested ? FlowTime.Epoch : e.WakeAt).SetProperty(r => r.ClaimToken, e.ClaimToken)
                    .SetProperty(r => r.LeaseUntil, e.LeaseUntil).SetProperty(r => r.Debug, e.Debug)
                    .SetProperty(r => r.WaitKind, e.WaitKind).SetProperty(r => r.WaitNodeId, e.WaitNodeId).SetProperty(r => r.WaitSince, e.WaitSince).SetProperty(r => r.WaitRef, e.WaitRef).SetProperty(r => r.WaitDetail, e.WaitDetail).SetProperty(r => r.WaitDataJson, e.WaitDataJson);
                // Only the signal and park paths write it, never an ordinary checkpoint
                if (touch) s.SetProperty(r => r.PendingJson, next);
            }, ct);
            if (written == 0)
            {
                await tx.RollbackAsync(ct);
                // The claim is gone, or a signal was kept meanwhile (the guard): look again
                if (attempt < 20 && await l.Db.Set<FlowRunEntity>().AnyAsync(r => r.Id == run.Id && r.ClaimToken == claimToken, ct)) continue;
                return false;
            }
            var inserts = steps?.Insert ?? [];
            if (inserts.Count > 0)
            {
                var seqs = inserts.Select(x => x.Seq).ToList();
                var runId = run.Id;
                await l.Db.Set<FlowRunStepEntity>().Where(x => x.RunId == runId && seqs.Contains(x.Seq)).ExecuteDeleteAsync(ct);
                await InsertManyAsync(l.Db, [.. inserts.Select(ToEntity)], StepColumns, StepChunkFor(l.Db.Database.ProviderName), ct);
            }
            foreach (var step in steps?.Update ?? [])
            {
                var s = ToEntity(step);
                await l.Db.Set<FlowRunStepEntity>().Where(x => x.RunId == s.RunId && x.Seq == s.Seq).ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.NodeId, s.NodeId).SetProperty(x => x.Type, s.Type).SetProperty(x => x.Status, s.Status).SetProperty(x => x.Visit, s.Visit).SetProperty(x => x.Attempt, s.Attempt)
                    .SetProperty(x => x.Port, s.Port).SetProperty(x => x.InputJson, s.InputJson).SetProperty(x => x.OutputJson, s.OutputJson).SetProperty(x => x.ErrorJson, s.ErrorJson)
                    .SetProperty(x => x.StartedAt, s.StartedAt).SetProperty(x => x.CompletedAt, s.CompletedAt).SetProperty(x => x.TraceJson, s.TraceJson), ct);
            }
            // The flow's row is written when a run starts and when it ends, not at every checkpoint
            if (starting || FlowRunStatuses.Finished.Contains(run.Status)) await TouchLastRunAsync(l.Db, run, ct);
            await tx.CommitAsync(ct);
            return true;
        }
    }

    private static FlowRunStepEntity ToEntity(FlowRunStepRecord s) => new()
    {
        RunId = s.RunId, Seq = s.Seq, NodeId = s.NodeId, Type = s.Type, Status = s.Status, Visit = s.Visit, Attempt = s.Attempt, Port = s.Port, InputJson = Text(s.Input), OutputJson = Text(s.Output),
        ErrorJson = Text(s.Error), StartedAt = s.StartedAt, CompletedAt = s.CompletedAt, TraceJson = Text(s.Trace),
    };

    public async Task<bool> RenewLeaseAsync(string runId, string claimToken, string leaseUntil, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        return await l.Db.Set<FlowRunEntity>().Where(r => r.Id == runId && r.ClaimToken == claimToken && r.Status == FlowRunStatuses.Running).ExecuteUpdateAsync(s => s.SetProperty(r => r.LeaseUntil, leaseUntil), ct) == 1;
    }

    public async Task<bool> ReleaseClaimAsync(string runId, string claimToken, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        return await l.Db.Set<FlowRunEntity>().Where(r => r.Id == runId && r.ClaimToken == claimToken).ExecuteUpdateAsync(s => s.SetProperty(r => r.ClaimToken, (string?)null).SetProperty(r => r.LeaseUntil, (string?)null), ct) == 1;
    }

    public async Task<FlowRunRecord?> GetRunByDedupKeyAsync(string key, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var e = await l.Db.Set<FlowRunEntity>().Where(r => r.DedupKey == key).FirstOrDefaultAsync(ct);
        return e == null ? null : ToRecord(e);
    }

    public async Task<FlowRunRecord?> GetRunAsync(string id, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var e = await l.Db.Set<FlowRunEntity>().Where(r => r.Id == id).FirstOrDefaultAsync(ct);
        return e == null ? null : ToRecord(e);
    }

    public async Task<FlowPage<FlowRunListRow>> ListRunsAsync(FlowRunQuery query, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        IQueryable<FlowRunEntity> runs = l.Db.Set<FlowRunEntity>();
        if (!string.IsNullOrEmpty(query.FlowId)) { var id = query.FlowId; runs = runs.Where(r => r.FlowId == id); }
        if (!string.IsNullOrEmpty(query.From)) { var from = query.From; runs = runs.Where(r => string.Compare(r.CreatedAt, from) >= 0); }
        if (!string.IsNullOrEmpty(query.To)) { var to = query.To; runs = runs.Where(r => string.Compare(r.CreatedAt, to) < 0); }
        var statuses = query.Status?.Distinct().ToArray() ?? [];
        var plain = true;
        if (query.WaitingFor is { Count: > 0 } kinds)
        {
            plain = false;
            var stored = kinds.Where(k => FlowWaitKinds.Stored.Contains(k)).ToArray();
            string[] atLimit = [];
            if (kinds.Contains(FlowWaitKinds.Queue) || kinds.Contains(FlowWaitKinds.Worker))
            {
                // The flows whose active runs fill their maxConcurrentRuns: read once, then the queued runs are told apart by their flow
                var counts = await ActiveCountsAsync(l.Db, null, ct);
                var limits = await l.Db.Set<FlowEntity>().Where(f => counts.Keys.Contains(f.Id)).Select(f => new { f.Id, f.MaxConcurrentRuns }).ToListAsync(ct);
                atLimit = [.. limits.Where(f => counts[f.Id] >= f.MaxConcurrentRuns).Select(f => f.Id)];
            }
            var queue = kinds.Contains(FlowWaitKinds.Queue);
            var worker = kinds.Contains(FlowWaitKinds.Worker);
            var before = query.WorkerBefore;
            var queued = FlowRunStatuses.Queued;
            runs = runs.Where(r => (r.WaitKind != null && stored.Contains(r.WaitKind))
                || (queue && r.Status == queued && atLimit.Contains(r.FlowId))
                || (worker && r.Status == queued && !atLimit.Contains(r.FlowId) && (before == null || string.Compare(r.CreatedAt, before) < 0)));
        }
        if (!string.IsNullOrEmpty(query.WaitingBefore)) { plain = false; var wb = query.WaitingBefore; runs = runs.Where(r => r.WaitSince != null && string.Compare(r.WaitSince, wb) <= 0); }
        if (query.Debug is { } debug) { plain = false; runs = debug ? runs.Where(r => r.Debug == true) : runs.Where(r => r.Debug != true); }
        if (query.Sort == "waiting") plain = false;
        if (!plain)
        {
            if (statuses.Length > 0) runs = runs.Where(r => statuses.Contains(r.Status));
            var count = await runs.CountAsync(ct);
            var ordered = query.Sort == "waiting" ? runs.OrderBy(r => r.WaitSince == null).ThenBy(r => r.WaitSince).ThenBy(r => r.Id) : runs.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id);
            var found = await ordered.Skip(query.Paging.Skip).Take(query.Paging.Size).Select(RunListColumns).ToListAsync(ct);
            return new FlowPage<FlowRunListRow>([.. found.Select(ToListRow)], count);
        }
        if (statuses.Length >= 2)
        {
            // One query per status, each on the (Status, CreatedAt) index and cut at what the page can need, then the cut of the union: the cost follows the page and not
            // the history (one `Status IN (...)` condition makes planners sort every run). The total is one count over the status index.
            var cut = query.Paging.Skip + query.Paging.Size;
            IQueryable<FlowRunEntity>? union = null;
            foreach (var status in statuses)
            {
                var one = status;
                var branch = runs.Where(r => r.Status == one).OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Take(cut).Select(RunListColumns);
                union = union == null ? branch : union.Concat(branch);
            }
            var page = await union!.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Skip(query.Paging.Skip).Take(query.Paging.Size).ToListAsync(ct);
            var counted = await runs.Where(r => statuses.Contains(r.Status)).CountAsync(ct);
            return new FlowPage<FlowRunListRow>([.. page.Select(ToListRow)], counted);
        }
        if (statuses.Length == 1) { var only = statuses[0]; runs = runs.Where(r => r.Status == only); }
        var total = await runs.CountAsync(ct);
        var rows = await runs.OrderByDescending(r => r.CreatedAt).ThenByDescending(r => r.Id).Skip(query.Paging.Skip).Take(query.Paging.Size).Select(RunListColumns).ToListAsync(ct);
        return new FlowPage<FlowRunListRow>([.. rows.Select(ToListRow)], total);
    }

    public async Task<FlowStatsRows> RunStatsAsync(FlowStatsQuery query, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var from = query.From;
        var to = query.To;
        var active = FlowRunStatuses.Active.ToArray();
        var finished = FlowRunStatuses.Finished.ToArray();
        var flowsTotal = await l.Db.Set<FlowEntity>().CountAsync(ct);
        var flowsEnabled = await l.Db.Set<FlowEntity>().CountAsync(f => f.Enabled, ct);
        // Runs in each active status now, whatever their age (the Status index holds them)
        var nowRows = await l.Db.Set<FlowRunEntity>().Where(r => active.Contains(r.Status)).GroupBy(r => r.Status).Select(g => new { Status = g.Key, N = g.Count(), Since = g.Min(r => r.WaitSince) }).ToListAsync(ct);
        IQueryable<FlowRunEntity> inRange = l.Db.Set<FlowRunEntity>().Where(r => string.Compare(r.CreatedAt, from) >= 0 && string.Compare(r.CreatedAt, to) < 0);
        var flowGroups = await inRange.GroupBy(r => new { r.FlowId, r.FlowName, r.Status })
            .Select(g => new { g.Key.FlowId, g.Key.FlowName, g.Key.Status, N = g.Count(), LastCreated = g.Max(r => r.CreatedAt), LastDone = g.Max(r => r.CompletedAt ?? r.CreatedAt) }).ToListAsync(ct);
        // Times are stored as ISO text, so a bucket is a prefix of CreatedAt (minute: 16 characters, hour: 13); the length is a literal, not a parameter, so SELECT and GROUP BY hold the same expression on every provider
        var minute = query.BucketSeconds == 60;
        var bucketGroups = minute
            ? await inRange.GroupBy(r => new { Bucket = r.CreatedAt.Substring(0, 16), r.Status }).Select(g => new { g.Key.Bucket, g.Key.Status, N = g.Count() }).ToListAsync(ct)
            : await inRange.GroupBy(r => new { Bucket = r.CreatedAt.Substring(0, 13), r.Status }).Select(g => new { g.Key.Bucket, g.Key.Status, N = g.Count() }).ToListAsync(ct);
        var limit = query.SampleLimit;
        var sample = await inRange.Where(r => finished.Contains(r.Status) && r.StartedAt != null && r.CompletedAt != null)
            .OrderByDescending(r => r.CompletedAt).ThenByDescending(r => r.Id).Take(limit).Select(r => new { r.FlowId, r.StartedAt, r.CompletedAt }).ToListAsync(ct);
        int Count(string status) => nowRows.FirstOrDefault(r => r.Status == status)?.N ?? 0;
        var rest = minute ? ":00.000Z" : ":00:00.000Z";
        return new FlowStatsRows(flowsTotal, flowsEnabled, new FlowStatsNow(Count(FlowRunStatuses.Queued), Count(FlowRunStatuses.Running), Count(FlowRunStatuses.Waiting), nowRows.FirstOrDefault(r => r.Status == FlowRunStatuses.Waiting)?.Since),
            [.. flowGroups.Select(g => new FlowStatsFlowGroup(g.FlowId, g.FlowName, g.Status, g.N, g.LastCreated ?? "", g.LastDone ?? ""))],
            [.. bucketGroups.Select(g => new FlowStatsBucketGroup(g.Bucket + rest, g.Status, g.N))],
            [.. sample.Select(r => new FlowStatsSample(r.FlowId, r.StartedAt!, r.CompletedAt!))]);
    }

    public async Task<IReadOnlyDictionary<string, string?>> LastFailureCodesAsync(IReadOnlyCollection<string> flowIds, string from, string to, CancellationToken ct = default)
    {
        var codes = new Dictionary<string, string?>(StringComparer.Ordinal);
        if (flowIds.Count == 0) return codes;
        await using var l = await OpenAsync(ct);
        string[] failed = [FlowRunStatuses.Failed, FlowRunStatuses.TimedOut];
        // One small query per flow (at most 10): the most recent failure, by when it ended
        foreach (var flowId in flowIds)
        {
            var id = flowId;
            var rows = await l.Db.Set<FlowRunEntity>().Where(r => r.FlowId == id && failed.Contains(r.Status) && string.Compare(r.CreatedAt, from) >= 0 && string.Compare(r.CreatedAt, to) < 0)
                .OrderByDescending(r => r.CompletedAt ?? r.CreatedAt).ThenByDescending(r => r.Id).Select(r => r.ErrorJson).Take(1).ToListAsync(ct);
            if (rows.Count > 0) codes[flowId] = Read<JsonObject>(rows[0])?["code"] is JsonValue v && v.TryGetValue<string>(out var code) ? code : null;
        }
        return codes;
    }

    public async Task<bool> RequestCancelAsync(string runId, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        var active = FlowRunStatuses.Active.ToArray();
        // One statement: a waiting run is claimed at once, whatever its wake time (due since the epoch), so the claim query finds it by its index and never scans for a flag
        return await l.Db.Set<FlowRunEntity>().Where(r => r.Id == runId && active.Contains(r.Status))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.CancelRequested, true).SetProperty(r => r.WakeAt, r => r.Status == FlowRunStatuses.Waiting ? FlowTime.Epoch : r.WakeAt), ct) == 1;
    }

    public async Task<bool> IsCancelRequestedAsync(string runId, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        return await l.Db.Set<FlowRunEntity>().Where(r => r.Id == runId).Select(r => r.CancelRequested).FirstOrDefaultAsync(ct);
    }

    public async Task<FlowRunRecord?> RetryRunAsync(string runId, JsonObject state, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
        var stateJson = state.ToJsonString();
        var changed = await l.Db.Set<FlowRunEntity>().Where(r => r.Id == runId && (r.Status == FlowRunStatuses.Failed || r.Status == FlowRunStatuses.TimedOut)).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.Status, FlowRunStatuses.Queued).SetProperty(r => r.StateJson, stateJson).SetProperty(r => r.OutputJson, (string?)null).SetProperty(r => r.ErrorJson, (string?)null)
            .SetProperty(r => r.StartedAt, (string?)null).SetProperty(r => r.CompletedAt, (string?)null).SetProperty(r => r.WakeAt, (string?)null).SetProperty(r => r.ClaimToken, (string?)null)
            .SetProperty(r => r.LeaseUntil, (string?)null).SetProperty(r => r.CancelRequested, false), ct);
        if (changed == 0) return null;
        var row = await l.Db.Set<FlowRunEntity>().Where(r => r.Id == runId).FirstAsync(ct);
        var run = ToRecord(row);
        await TouchLastRunAsync(l.Db, run, ct);
        await tx.CommitAsync(ct);
        return run;
    }

    public async Task<FlowSignalOutcome> SignalRunAsync(string runId, string nodeId, int visit, Qodalis.Server.Abstractions.Flows.FlowSignalResult result, string wakeAt, CancellationToken ct = default)
    {
        await using var l = await OpenWriteAsync(ct);
        // Read and guarded in one transaction: a park or another signal that wrote in between fails the guard and the decision is made again on what it wrote
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
            var row = await l.Db.Set<FlowRunEntity>().Where(r => r.Id == runId).Select(r => new { r.Status, r.StateJson, r.PendingJson }).FirstOrDefaultAsync(ct);
            if (row == null || FlowRunStatuses.Finished.Contains(row.Status) || Read<JsonObject>(row.StateJson) is not { } state) return FlowSignalOutcome.NotWaiting;
            if (state["tokens"] is not JsonArray { Count: > 0 } tokens || tokens[0] is not JsonObject tok || !FlowSignals.IsAt(tok, nodeId, visit)) return FlowSignalOutcome.NotWaiting;
            var status = row.Status;
            var previous = row.StateJson;
            var previousPending = row.PendingJson;
            if (status == FlowRunStatuses.Waiting && FlowSignals.Delivers(tok, nodeId, visit))
            {
                tok["result"] = FlowSignals.ToJson(result);
                var next = state.ToJsonString();
                // Still the state that was read: of two signals at once one wins
                var changed = await l.Db.Set<FlowRunEntity>().Where(r => r.Id == runId && r.Status == FlowRunStatuses.Waiting && r.StateJson == previous)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.StateJson, next).SetProperty(r => r.WakeAt, wakeAt), ct);
                if (changed == 0) continue;
                await tx.CommitAsync(ct);
                return FlowSignalOutcome.Delivered;
            }
            if (FlowSignals.IsWaiting(tok)) return FlowSignalOutcome.NotWaiting;
            // The step made something answerable and has not parked yet: keep the signal for the park (SaveRunAsync hands it over)
            var kept = Read<JsonArray>(previousPending) ?? [];
            if (kept.Any(k => k is JsonObject o && FlowModel.Text(o, "nodeId") == nodeId && Qodalis.Server.Expressions.FlowExpression.IsNumber(o["visit"], out var v) && (int)v == visit)) return FlowSignalOutcome.Recorded;
            kept.Add(new JsonObject { ["nodeId"] = nodeId, ["visit"] = visit, ["result"] = FlowSignals.ToJson(result) });
            var pendingText = kept.ToJsonString();
            var recorded = await l.Db.Set<FlowRunEntity>().Where(r => r.Id == runId && r.Status == status && r.StateJson == previous && r.PendingJson == previousPending)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.PendingJson, pendingText), ct);
            if (recorded == 0) continue;
            await tx.CommitAsync(ct);
            return FlowSignalOutcome.Recorded;
        }
        return FlowSignalOutcome.NotWaiting;
    }

    public async Task<FlowPage<FlowRunStepRecord>> ListStepsAsync(string runId, FlowPageRequest paging, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var all = l.Db.Set<FlowRunStepEntity>().Where(s => s.RunId == runId);
        var total = await all.CountAsync(ct);
        var rows = await all.OrderBy(s => s.Seq).Skip(paging.Skip).Take(paging.Size).ToListAsync(ct);
        return new FlowPage<FlowRunStepRecord>([.. rows.Select(s => new FlowRunStepRecord
        {
            RunId = s.RunId, Seq = s.Seq, NodeId = s.NodeId, Type = s.Type, Status = s.Status, Visit = s.Visit, Attempt = s.Attempt, Port = s.Port, Input = ReadAny(s.InputJson), Output = ReadAny(s.OutputJson),
            Error = Read<JsonObject>(s.ErrorJson), StartedAt = s.StartedAt, CompletedAt = s.CompletedAt, Trace = Read<JsonObject>(s.TraceJson),
        })], total);
    }

    public async Task<IReadOnlyList<FlowRunStepRecord>> ListStepsByStatusAsync(string runId, IReadOnlyCollection<string> statuses, CancellationToken ct = default)
    {
        await using var l = await OpenAsync(ct);
        var wanted = statuses.ToArray();
        var rows = await l.Db.Set<FlowRunStepEntity>().Where(s => s.RunId == runId && wanted.Contains(s.Status)).OrderBy(s => s.Seq).ToListAsync(ct);
        return [.. rows.Select(s => new FlowRunStepRecord
        {
            RunId = s.RunId, Seq = s.Seq, NodeId = s.NodeId, Type = s.Type, Status = s.Status, Visit = s.Visit, Attempt = s.Attempt, Port = s.Port, Input = ReadAny(s.InputJson), Output = ReadAny(s.OutputJson),
            Error = Read<JsonObject>(s.ErrorJson), StartedAt = s.StartedAt, CompletedAt = s.CompletedAt, Trace = Read<JsonObject>(s.TraceJson),
        })];
    }

    public async Task<int> PruneRunsAsync(string before, int batchSize = FlowStoreLimits.PruneBatchSize, CancellationToken ct = default)
    {
        var removed = 0;
        var finished = FlowRunStatuses.Finished.ToArray();
        for (; ; )
        {
            await using var l = await OpenWriteAsync(ct);
            await using var tx = await l.Db.Database.BeginTransactionAsync(ct);
            var ids = await l.Db.Set<FlowRunEntity>().Where(r => finished.Contains(r.Status) && r.CompletedAt != null && string.Compare(r.CompletedAt, before) < 0)
                .OrderBy(r => r.CompletedAt).Take(batchSize).Select(r => r.Id).ToListAsync(ct);
            if (ids.Count == 0) return removed;
            await l.Db.Set<FlowRunStepEntity>().Where(s => ids.Contains(s.RunId)).ExecuteDeleteAsync(ct);
            // The tasks of these runs and their actor rows go with them
            await l.Db.Set<FlowTaskActorEntity>().Where(a => l.Db.Set<FlowTaskEntity>().Any(t => t.Id == a.TaskId && ids.Contains(t.RunId))).ExecuteDeleteAsync(ct);
            await l.Db.Set<FlowTaskEntity>().Where(t => ids.Contains(t.RunId)).ExecuteDeleteAsync(ct);
            await l.Db.Set<FlowRunEntity>().Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(ct);
            await tx.CommitAsync(ct);
            removed += ids.Count;
            if (ids.Count < batchSize) return removed;
        }
    }
}
