using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Config.EfCore;

/// <summary>
/// Keeps the config providers' writable settings in a database through EF Core (table <c>QdConfig</c>, source
/// <c>database</c>): one row per provider section holding its values as JSON and its version. A change is written with
/// the version as a concurrency token, so two servers sharing the database never lose a change and a stale version is
/// refused. The table is created on first use, by the databases plugin (<c>AddConfigStoreSchema</c>), or by the host's
/// migrations with <c>modelBuilder.ApplyConfigStorageModel()</c>.
/// </summary>
public class EfCoreConfigStore : IQdConfigStore
{
    private const int MaxAttempts = 5;

    private readonly IDbContextFactory<ConfigStorageDbContext> _dbFactory;
    private readonly IReadOnlyDictionary<string, string> _renames;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private volatile bool _initialized;

    public EfCoreConfigStore(IDbContextFactory<ConfigStorageDbContext> dbFactory,
        QdEfStoreRenames<ConfigStorageDbContext>? renames = null, TimeProvider? time = null)
    {
        _dbFactory = dbFactory;
        _renames = renames?.Renames ?? new Dictionary<string, string>();
        _time = time ?? TimeProvider.System;
    }

    public string Source => QdConfigSources.Database;

    /// <summary>
    /// <c>SQL Server database qd, table QdConfig</c>: the provider, the database's name when known and the table;
    /// never the connection string or credentials (a SQLite database by its file name only).
    /// </summary>
    public QdConfigStoreDescription? Describe()
    {
        string? provider = null, database = null, table = null;
        try
        {
            using var db = _dbFactory.CreateDbContext();
            provider = ProviderTitle(db.Database.ProviderName);
            var entity = db.Model.FindEntityType(typeof(ConfigSectionEntity));
            var name = entity?.GetTableName();
            if (!string.IsNullOrEmpty(name)) table = entity!.GetSchema() is { Length: > 0 } schema ? $"{schema}.{name}" : name;
            if (db.Database.IsRelational()) database = DatabaseName(db.Database.GetDbConnection());
        }
        catch (Exception)
        {
            // Described with what is known
        }
        var parts = new List<string>();
        var head = provider ?? "Database";
        if (!string.IsNullOrEmpty(database)) head += $" database {database}";
        parts.Add(head);
        parts.Add($"table {table ?? "QdConfig"}");
        return new QdConfigStoreDescription
        {
            Kind = QdConfigStoreKinds.Database,
            Title = "Database",
            Detail = string.Join(", ", parts),
            Persistent = true,
        };
    }

    /// <summary>The EF Core provider as people name it.</summary>
    public static string? ProviderTitle(string? providerName)
    {
        if (string.IsNullOrEmpty(providerName)) return null;
        var name = providerName.ToLowerInvariant();
        if (name.Contains("sqlserver")) return "SQL Server";
        if (name.Contains("npgsql") || name.Contains("postgres")) return "PostgreSQL";
        if (name.Contains("mysql")) return "MySQL";
        if (name.Contains("sqlite")) return "SQLite";
        if (name.Contains("inmemory")) return "In-memory database";
        if (name.Contains("oracle")) return "Oracle";
        return providerName.Split('.').Last();
    }

    /// <summary>The database's name from the connection (no connection is opened); a SQLite file by its name only.</summary>
    public static string? DatabaseName(System.Data.Common.DbConnection connection)
    {
        string? name;
        try
        {
            name = connection.Database;
            if (string.IsNullOrEmpty(name) || name == "main") name = connection.DataSource;
            else return SafeName(name);
        }
        catch (Exception)
        {
            return null;
        }
        if (string.IsNullOrEmpty(name) || name == ":memory:" || name.StartsWith("file::memory:", StringComparison.OrdinalIgnoreCase))
            return null;
        // SQLite: the data source is the file
        return connection.GetType().Name.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) ? SafeName(Path.GetFileName(name)) : null;
    }

    /// <summary>A name only: anything that looks like a connection string or a URL is never shown.</summary>
    private static string? SafeName(string? name) =>
        string.IsNullOrWhiteSpace(name) || name.Contains('=') || name.Contains(';') || name.Contains("://", StringComparison.Ordinal) || name.Contains('@')
            ? null
            : name.Trim();

    /// <summary>The sections saved under the provider ids of 3.0.0 (<c>qcli.secrets</c>) move to the new ids (<c>qd.secrets</c>); a section the new id already has wins.</summary>
    private static async Task RenamePreviousProvidersAsync(ConfigStorageDbContext db, CancellationToken ct)
    {
        var olds = await db.Sections.Where(s => s.Provider.StartsWith(Qodalis.Server.Abstractions.Helpers.QdPreviousNames.ConfigProviderPrefix)).ToListAsync(ct);
        if (olds.Count == 0) return;
        foreach (var old in olds)
        {
            var provider = Qodalis.Server.Abstractions.Helpers.QdPreviousNames.ConfigProvider(old.Provider);
            var exists = await db.Sections.AnyAsync(s => s.Provider == provider && s.Section == old.Section, ct);
            if (!exists)
                db.Sections.Add(new ConfigSectionEntity { Provider = provider, Section = old.Section, Version = old.Version, Data = old.Data, UpdatedAt = old.UpdatedAt });
            db.Sections.Remove(old);
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task<ConfigStorageDbContext> CreateDbContextAsync(CancellationToken cancellationToken)
    {
        var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        if (_initialized) return db;
        await _initLock.WaitAsync(cancellationToken);
        try
        {
            if (!_initialized)
            {
                await QdEfStoreSchema.EnsureAsync(db, _renames, cancellationToken);
                await RenamePreviousProvidersAsync(db, cancellationToken);
                _initialized = true;
            }
        }
        catch
        {
            await db.DisposeAsync();
            throw;
        }
        finally
        {
            _initLock.Release();
        }
        return db;
    }

    private static QdConfigStoredSection Parse(ConfigSectionEntity? row)
    {
        if (row == null) return QdConfigStoredSection.Empty;
        JsonNode? json;
        try
        {
            json = JsonNode.Parse(row.Data);
        }
        catch (JsonException)
        {
            json = null;
        }
        return new QdConfigStoredSection(QdConfigStoredSection.ValuesFromJson(json), row.Version);
    }

    public async Task<QdConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default)
    {
        await using var db = await CreateDbContextAsync(cancellationToken);
        var row = await db.Sections.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Provider == provider && s.Section == section, cancellationToken);
        return Parse(row);
    }

    /// <summary>The versions of the sections asked for, from one query over the table (no values read).</summary>
    public async Task<IReadOnlyList<long>?> VersionsAsync(IReadOnlyList<(string Provider, string Section)> sections, CancellationToken cancellationToken = default)
    {
        await using var db = await CreateDbContextAsync(cancellationToken);
        var rows = await db.Sections.AsNoTracking().Select(s => new { s.Provider, s.Section, s.Version }).ToListAsync(cancellationToken);
        var byKey = rows.ToDictionary(r => (r.Provider, r.Section), r => r.Version);
        return sections.Select(s => byKey.GetValueOrDefault((s.Provider, s.Section))).ToList();
    }

    public async Task<QdConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes,
        long? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var db = await CreateDbContextAsync(cancellationToken);
            var row = await db.Sections.FirstOrDefaultAsync(s => s.Provider == provider && s.Section == section, cancellationToken);
            var current = Parse(row);
            // Throws QdConfigConflictException on a stale expected version
            var next = QdConfigStoreHelpers.Next(current, changes, expectedVersion);
            var data = new QdConfigStoredSection(next.Values, next.Version).ValuesToJson().ToJsonString();
            var now = _time.GetUtcNow().UtcDateTime;
            if (row == null)
            {
                db.Sections.Add(new ConfigSectionEntity { Provider = provider, Section = section, Version = next.Version, Data = data, UpdatedAt = now });
            }
            else
            {
                row.Version = next.Version;
                row.Data = data;
                row.UpdatedAt = now;
            }
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return next.Clone();
            }
            catch (DbUpdateException) when (attempt < MaxAttempts)
            {
                // Another server wrote the section meanwhile (version changed, or its first row was inserted): read again.
                // With an expected version the next attempt answers the conflict.
            }
            catch (DbUpdateConcurrencyException)
            {
                var latest = await ReadAsync(provider, section, cancellationToken);
                throw new QdConfigConflictException(latest.Version.ToString(CultureInfo.InvariantCulture));
            }
        }
    }
}
