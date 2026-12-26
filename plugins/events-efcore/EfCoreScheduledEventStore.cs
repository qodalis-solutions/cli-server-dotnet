using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Events.EfCore;

/// <summary>
/// The delayed events in a database (contract 28.1): any copy claims a due row with a conditional update (the claim lasts a minute, then another copy may take it), publishes it
/// as an ordinary event and deletes the row. Retention never touches the table. At most 100,000 rows. Every cap is part of the insert statement itself (contract 30), and the
/// due time is the database's own current time unless a clock is given (tests), so copies whose clocks differ agree.
/// </summary>
public sealed class EfCoreScheduledEventStore(IDbContextFactory<EventsDbContext> factory, TimeProvider? clock = null, Func<EventsDbContext, CancellationToken, Task>? ensure = null, SemaphoreSlim? sqliteGate = null) : ICliScheduledEventStore
{
    public bool Durable => true;

    public int Limit => CliScheduledEvents.MaxDatabase;

    /// <summary>A context; for a write on SQLite (one writer at a time) the writes of this process queue on the gate.</summary>
    private sealed class Lease(EventsDbContext db, SemaphoreSlim? gate) : IAsyncDisposable
    {
        public EventsDbContext Db { get; } = db;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            gate?.Release();
        }
    }

    private async Task<Lease> WriteAsync(CancellationToken ct)
    {
        var db = await OpenAsync(ct);
        if (sqliteGate == null || db.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) != true) return new Lease(db, null);
        try
        {
            await sqliteGate.WaitAsync(ct);
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
        return new Lease(db, sqliteGate);
    }

    private async Task<EventsDbContext> OpenAsync(CancellationToken ct)
    {
        var db = await factory.CreateDbContextAsync(ct);
        db.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        if (ensure != null)
        {
            try
            {
                await ensure(db, ct);
            }
            catch
            {
                await db.DisposeAsync();
                throw;
            }
        }
        return db;
    }

    /// <summary>The time every comparison uses: the database's own current time, or the injected clock.</summary>
    private async Task<DateTimeOffset> NowAsync(EventsDbContext db, CancellationToken ct)
    {
        if (clock != null) return clock.GetUtcNow();
        var sql = db.Database.ProviderName switch
        {
            { } p when p.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) => "SELECT to_char(now() AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS.MS\"Z\"') AS \"Value\"",
            { } p when p.Contains("MySql", StringComparison.OrdinalIgnoreCase) || p.Contains("Pomelo", StringComparison.OrdinalIgnoreCase) => "SELECT DATE_FORMAT(UTC_TIMESTAMP(3), '%Y-%m-%dT%H:%i:%s.%fZ') AS `Value`",
            { } p when p.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) => "SELECT FORMAT(SYSUTCDATETIME(), 'yyyy-MM-ddTHH:mm:ss.fffZ') AS [Value]",
            { } p when p.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) => "SELECT strftime('%Y-%m-%dT%H:%M:%fZ', 'now') AS \"Value\"",
            _ => null,
        };
        if (sql == null) return DateTimeOffset.UtcNow;
        var text = (await db.Database.SqlQueryRaw<string>(sql).ToListAsync(ct)).FirstOrDefault() ?? "";
        text = System.Text.RegularExpressions.Regex.Replace(text, @"(\.\d{3})\d*Z$", "$1Z");
        return CliScheduledEvents.ParseRealIso(text) ?? DateTimeOffset.UtcNow;
    }

    private static CliScheduledEvent ToEvent(ScheduledEventEntity r) => new()
    {
        Id = r.Id, Type = r.Type, Source = r.Source, Data = Parse(r.DataJson), Audience = Parse(r.AudienceJson), Hops = r.Hops, NotBefore = r.NotBefore, RequestedAt = r.RequestedAt,
        RequestedBy = r.RequestedBy, CorrelationId = r.CorrelationId, CausationId = r.CausationId,
    };

    private static JsonObject Parse(string text)
    {
        try
        {
            return JsonNode.Parse(text) as JsonObject ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The advisory lock key of one table (section 32): a 64-bit FNV-1a hash of its purpose and its schema-qualified name, so deployments or schemas that share a database do not
    /// serialize on one constant, and unrelated code that takes advisory locks does not collide with it by accident. Stable across processes.
    /// </summary>
    public static long LockKey(string? schema, string table)
    {
        var hash = 14695981039346656037UL;
        foreach (var b in System.Text.Encoding.UTF8.GetBytes($"qcli-scheduled-events:{schema}.{table}")) hash = (hash ^ b) * 1099511628211UL;
        return unchecked((long)hash);
    }

    /// <summary>
    /// One conditional insert: the row goes in only while the table is under <c>MaxRows</c> and the caller under <c>MaxOwnerRows</c> (the counts are part of the statement, so the caps
    /// hold without a count-then-insert gap; on PostgreSQL an advisory lock makes the count and the insert one step across copies). The same id answers <c>Exists</c>.
    /// </summary>
    public async Task<CliScheduledAddResult> AddAsync(CliScheduledEvent e, CliScheduledLimits limits, CancellationToken ct = default)
    {
        await using var held = await WriteAsync(ct);
        var db = held.Db;
        var set = db.Set<ScheduledEventEntity>();
        if (await set.AnyAsync(r => r.Id == e.Id, ct)) return CliScheduledAddResult.Exists;
        var entity = db.Model.FindEntityType(typeof(ScheduledEventEntity))!;
        var helper = db.GetService<ISqlGenerationHelper>();
        var table = helper.DelimitIdentifier(entity.GetTableName()!, entity.GetSchema());
        string Q(string name) => helper.DelimitIdentifier(name);
        string[] columns = [nameof(ScheduledEventEntity.Id), nameof(ScheduledEventEntity.Type), nameof(ScheduledEventEntity.Source), nameof(ScheduledEventEntity.DataJson), nameof(ScheduledEventEntity.AudienceJson),
            nameof(ScheduledEventEntity.CorrelationId), nameof(ScheduledEventEntity.CausationId), nameof(ScheduledEventEntity.Hops), nameof(ScheduledEventEntity.NotBefore), nameof(ScheduledEventEntity.RequestedAt),
            nameof(ScheduledEventEntity.RequestedBy), nameof(ScheduledEventEntity.CreatedAt)];
        var values = new List<object?>
        {
            e.Id, e.Type, e.Source, e.Data.ToJsonString(), e.Audience.ToJsonString(), e.CorrelationId, e.CausationId, e.Hops, e.NotBefore, e.RequestedAt, e.RequestedBy,
            CliScheduledEvents.Iso(await NowAsync(db, ct)),
        };
        var owner = !string.IsNullOrEmpty(e.RequestedBy);
        var provider = db.Database.ProviderName ?? "";
        var from = provider.Contains("MySql", StringComparison.OrdinalIgnoreCase) || provider.Contains("Pomelo", StringComparison.OrdinalIgnoreCase) ? " FROM DUAL" : "";
        var sql = $"INSERT INTO {table} ({string.Join(", ", columns.Select(Q))}) SELECT {string.Join(", ", columns.Select((_, i) => "@p" + i))}{from} WHERE (SELECT COUNT(*) FROM {table}) < @p{columns.Length}";
        values.Add(limits.MaxRows);
        if (owner)
        {
            sql += $" AND (SELECT COUNT(*) FROM {table} WHERE {Q(nameof(ScheduledEventEntity.RequestedBy))} = @p{columns.Length + 1}) < @p{columns.Length + 2}";
            values.Add(e.RequestedBy);
            values.Add(limits.MaxOwnerRows);
        }
        try
        {
            // Typed parameters: a null is a typed NULL (a bare DBNull has no store type mapping, and PostgreSQL cannot infer the type of an untyped one in a SELECT list)
            using var factory = db.Database.GetDbConnection().CreateCommand();
            var parameters = values.Select((v, i) =>
            {
                var parameter = factory.CreateParameter();
                parameter.ParameterName = "@p" + i;
                parameter.DbType = v is int ? System.Data.DbType.Int32 : System.Data.DbType.String;
                parameter.Value = v ?? DBNull.Value;
                return parameter;
            }).ToArray<object>();
            if (provider.Contains("Npgsql", StringComparison.OrdinalIgnoreCase))
            {
                // Two concurrent statements both count the table before either inserts (read committed): one advisory lock per table makes the count and the insert one step across copies
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await db.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({LockKey(entity.GetSchema(), entity.GetTableName()!)})", ct);
                await db.Database.ExecuteSqlRawAsync(sql, parameters, ct);
                await tx.CommitAsync(ct);
            }
            else await db.Database.ExecuteSqlRawAsync(sql, parameters, ct);
        }
        catch (Exception ex) when (QcliEfStoreSchema.IsUniqueViolation(ex))
        {
            return CliScheduledAddResult.Exists;
        }
        if (await set.AnyAsync(r => r.Id == e.Id, ct)) return CliScheduledAddResult.Added;
        // Not stored: the table is full, or this caller holds too many
        return await set.CountAsync(ct) >= limits.MaxRows ? CliScheduledAddResult.Full : CliScheduledAddResult.OwnerFull;
    }

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return await db.Set<ScheduledEventEntity>().CountAsync(ct);
    }

    public async Task<CliScheduledEvent?> GetAsync(string id, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        var row = await db.Set<ScheduledEventEntity>().FirstOrDefaultAsync(r => r.Id == id, ct);
        return row == null ? null : ToEvent(row);
    }

    public async Task<IReadOnlyDictionary<string, int>> CountsByTypeAsync(CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        return (await db.Set<ScheduledEventEntity>().GroupBy(r => r.Type).Select(g => new { Type = g.Key, N = g.Count() }).ToListAsync(ct)).ToDictionary(x => x.Type, x => x.N);
    }

    public async Task<(IReadOnlyList<CliScheduledEvent> Items, int Total)> ListAsync(string? pattern, int skip, int take, CancellationToken ct = default)
    {
        await using var db = await OpenAsync(ct);
        IQueryable<ScheduledEventEntity> query = db.Set<ScheduledEventEntity>();
        if (!string.IsNullOrEmpty(pattern) && pattern != "*")
        {
            if (pattern.EndsWith(":*", StringComparison.Ordinal))
            {
                var prefix = pattern[..^1];
                query = query.Where(r => r.Type.StartsWith(prefix));
            }
            else query = query.Where(r => r.Type == pattern);
        }
        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(r => r.NotBefore).ThenBy(r => r.Id).Skip(skip).Take(take).ToListAsync(ct);
        return ([.. rows.Select(ToEvent)], total);
    }

    public async Task<bool> CancelAsync(string id, CancellationToken ct = default)
    {
        await using var held = await WriteAsync(ct);
        var db = held.Db;
        // Taken with a claim of its own, so a row that a copy is releasing is not cancelled (it goes out)
        var token = Guid.NewGuid().ToString();
        var now = await NowAsync(db, ct);
        var nowIso = CliScheduledEvents.Iso(now);
        var lease = CliScheduledEvents.Iso(now.AddSeconds(60));
        await db.Set<ScheduledEventEntity>().Where(r => r.Id == id && (r.ClaimToken == null || string.Compare(r.LeaseUntil, nowIso) < 0))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ClaimToken, token).SetProperty(r => r.LeaseUntil, lease), ct);
        var mine = await db.Set<ScheduledEventEntity>().AnyAsync(r => r.Id == id && r.ClaimToken == token, ct);
        if (!mine) return false;
        await db.Set<ScheduledEventEntity>().Where(r => r.Id == id && r.ClaimToken == token).ExecuteDeleteAsync(ct);
        return true;
    }

    /// <summary><paramref name="now"/> is the calling copy's clock and is not used when the database decides what is due (contract 30).</summary>
    public async Task<IReadOnlyList<CliScheduledClaim>> ClaimDueAsync(DateTimeOffset now, int limit, TimeSpan claim, CancellationToken ct = default)
    {
        await using var held = await WriteAsync(ct);
        var db = held.Db;
        var at = await NowAsync(db, ct);
        var nowIso = CliScheduledEvents.Iso(at);
        var lease = CliScheduledEvents.Iso(at + claim);
        var token = Guid.NewGuid().ToString();
        var ids = await db.Set<ScheduledEventEntity>().Where(r => string.Compare(r.NotBefore, nowIso) <= 0 && (r.ClaimToken == null || string.Compare(r.LeaseUntil, nowIso) < 0))
            .OrderBy(r => r.NotBefore).ThenBy(r => r.Id).Take(limit).Select(r => r.Id).ToListAsync(ct);
        if (ids.Count == 0) return [];
        // One conditional update: a row another copy claimed meanwhile no longer matches
        await db.Set<ScheduledEventEntity>().Where(r => ids.Contains(r.Id) && string.Compare(r.NotBefore, nowIso) <= 0 && (r.ClaimToken == null || string.Compare(r.LeaseUntil, nowIso) < 0))
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ClaimToken, token).SetProperty(r => r.LeaseUntil, lease), ct);
        var rows = await db.Set<ScheduledEventEntity>().Where(r => r.ClaimToken == token).OrderBy(r => r.NotBefore).ThenBy(r => r.Id).ToListAsync(ct);
        return [.. rows.Select(r => new CliScheduledClaim(ToEvent(r), token))];
    }

    public async Task CompleteAsync(CliScheduledClaim claim, CancellationToken ct = default)
    {
        await using var held = await WriteAsync(ct);
        var db = held.Db;
        var id = claim.Event.Id;
        var token = claim.Token;
        await db.Set<ScheduledEventEntity>().Where(r => r.Id == id && r.ClaimToken == token).ExecuteDeleteAsync(ct);
    }

    public async Task UnclaimAsync(CliScheduledClaim claim, CancellationToken ct = default)
    {
        await using var held = await WriteAsync(ct);
        var db = held.Db;
        var id = claim.Event.Id;
        var token = claim.Token;
        await db.Set<ScheduledEventEntity>().Where(r => r.Id == id && r.ClaimToken == token).ExecuteUpdateAsync(s => s.SetProperty(r => r.ClaimToken, (string?)null).SetProperty(r => r.LeaseUntil, (string?)null), ct);
    }
}
