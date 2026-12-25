using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Qodalis.Cli.Plugin.Databases.EfCore;

/// <summary>
/// Creates a CLI EF Core store's tables (users-efcore, jobs-efcore, audit-efcore, filesystem-efcore,
/// public-api-efcore): renames the previous release's tables first (<c>audit_entries</c> → <c>QcliAuditEntries</c>,
/// with their indexes, keeping the data; cli-server-dotnet#99), then creates the database or only the missing tables.
/// The stores run it on first use; with the databases plugin it is their schema's first migration.
/// </summary>
public static class QcliEfStoreSchema
{
    /// <summary>Whether the database refused a write for a unique index or a primary key, on any provider.</summary>
    public static bool IsUniqueViolation(Exception error)
    {
        for (var e = error; e != null; e = e.InnerException)
        {
            var text = e.Message;
            if (text.Contains("UNIQUE constraint", StringComparison.OrdinalIgnoreCase) || text.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Duplicate entry", StringComparison.OrdinalIgnoreCase) || text.Contains("PRIMARY KEY constraint", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unique index", StringComparison.OrdinalIgnoreCase) || text.Contains("23505")) return true;
            if (e.GetType().GetProperty("Number")?.GetValue(e) as int? is 1062 or 2601 or 2627) return true;
            if (e.GetType().GetProperty("SqlState")?.GetValue(e) as string is "23505") return true;
        }
        return false;
    }

    /// <summary>
    /// Renames the legacy tables (<paramref name="renames"/>: legacy name → an entity's table), then
    /// creates what is missing. A table a host created in its own migrations is kept.
    /// </summary>
    /// <param name="db">The store's context (its connection and transaction are used).</param>
    /// <param name="renames">Previous release's table → the entity's table (<c>audit_entries</c> → <c>QcliAuditEntries</c>); empty to skip.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    public static async Task EnsureAsync(DbContext db, IReadOnlyDictionary<string, string> renames, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsRelational())
        {
            // EF's in-memory provider and other non-relational ones: nothing to rename, no tables to create
            await db.Database.EnsureCreatedAsync(cancellationToken);
            return;
        }

        if (renames.Count > 0 && await RelationalExistsAsync(db, cancellationToken))
            await AdoptLegacyTablesAsync(db, renames, cancellationToken);

        try
        {
            if (await db.Database.EnsureCreatedAsync(cancellationToken)) return;
            var missing = await MissingTablesAsync(db, cancellationToken);
            if (missing.Count > 0) await CreateTablesAsync(db, missing, cancellationToken);
        }
        catch (DbException)
        {
            // Another instance of the server may have created them meanwhile
            if ((await MissingTablesAsync(db, cancellationToken)).Count > 0) throw;
            // The tables exist but the statement failed part way (an index the database refuses): the indexes are made one by one,
            // and one that cannot be made is an error, not something to leave out
            await EnsureIndexesAsync(db, cancellationToken);
        }
    }

    /// <summary>
    /// Creates the model's indexes that tables created by an earlier version do not have (creating missing tables
    /// leaves existing ones as they are). Each index is checked by name first, so it runs on every start and does
    /// nothing once they exist; the statements come from the provider's migrations SQL generator.
    /// </summary>
    /// <param name="db">The store's context (its connection and transaction are used).</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>The names of the indexes it created.</returns>
    public static async Task<IReadOnlyList<string>> EnsureIndexesAsync(DbContext db, CancellationToken cancellationToken = default)
    {
        var created = new List<string>();
        if (!db.Database.IsRelational()) return created;

        var model = db.GetService<IDesignTimeModel>().Model;
        var indexes = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model.GetRelationalModel())
            .OfType<CreateIndexOperation>().ToList();
        var generator = db.GetService<IMigrationsSqlGenerator>();
        foreach (var index in indexes)
        {
            if (await IndexExistsAsync(db, index, cancellationToken)) continue;
            try
            {
                // Identifiers from the model, delimited by the provider: no user input reaches these statements
                foreach (var command in generator.Generate([index], model))
                    await db.Database.ExecuteSqlRawAsync(command.CommandText, cancellationToken);
                created.Add(index.Name);
            }
            catch (DbException)
            {
                // Another instance of the server may have created it meanwhile
                if (!await IndexExistsAsync(db, index, cancellationToken)) throw;
            }
        }
        return created;
    }

    /// <summary>
    /// Adds the model's columns that the existing table of <paramref name="table"/> lacks (a store that grew new columns after a release; tables
    /// created now already have them). Each column is checked by name first, so it runs on every start and does nothing once they exist.
    /// </summary>
    /// <param name="db">The store's context (its connection and transaction are used).</param>
    /// <param name="table">The entity's table name.</param>
    /// <param name="columns">The columns to check; none: every column of the table.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>The names of the columns it added.</returns>
    public static async Task<IReadOnlyList<string>> EnsureColumnsAsync(DbContext db, string table, IReadOnlyCollection<string> columns, CancellationToken cancellationToken = default)
    {
        var added = new List<string>();
        if (!db.Database.IsRelational()) return added;
        var model = db.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        var create = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model).OfType<CreateTableOperation>().FirstOrDefault(t => t.Name == table);
        if (create == null) return added;
        var missing = new List<AddColumnOperation>();
        await WithSessionAsync(db, cancellationToken, async session =>
        {
            if (!await CliSqlSchema.TableExistsAsync(session, table, create.Schema)) return;
            foreach (var column in create.Columns.Where(c => columns.Count == 0 || columns.Contains(c.Name)))
                if (!await CliSqlSchema.ColumnExistsAsync(session, table, column.Name, create.Schema)) missing.Add(column);
        });
        foreach (var column in missing)
        {
            var operation = new AddColumnOperation
            {
                Schema = create.Schema, Table = table, Name = column.Name, ClrType = column.ClrType, ColumnType = column.ColumnType, IsUnicode = column.IsUnicode,
                MaxLength = column.MaxLength, Precision = column.Precision, Scale = column.Scale, IsFixedLength = column.IsFixedLength, IsNullable = column.IsNullable,
                DefaultValue = column.DefaultValue, DefaultValueSql = column.DefaultValueSql, Collation = column.Collation,
            };
            try
            {
                var commands = db.GetService<IMigrationsSqlGenerator>().Generate([operation], db.Model);
                await db.GetService<IMigrationCommandExecutor>().ExecuteNonQueryAsync(commands, db.GetService<IRelationalConnection>(), cancellationToken);
                added.Add(column.Name);
            }
            catch (DbException)
            {
                // Another instance of the server may have added it meanwhile
                var exists = false;
                await WithSessionAsync(db, cancellationToken, async session => exists = await CliSqlSchema.ColumnExistsAsync(session, table, column.Name, create.Schema));
                if (!exists) throw;
            }
        }
        return added;
    }

    private static async Task<bool> IndexExistsAsync(DbContext db, CreateIndexOperation index, CancellationToken ct)
    {
        var exists = false;
        await WithSessionAsync(db, ct, async session =>
            exists = await CliSqlSchema.IndexExistsAsync(session, index.Table, index.Name, index.Schema));
        return exists;
    }

    /// <summary>The model's tables the database lacks.</summary>
    private static async Task<IReadOnlyList<(string Table, string? Schema)>> MissingTablesAsync(DbContext db, CancellationToken ct)
    {
        var tables = db.Model.GetEntityTypes().Select(e => (Table: e.GetTableName(), Schema: e.GetSchema())).Where(t => t.Table != null).Distinct().ToList();
        var missing = new List<(string, string?)>();
        await WithSessionAsync(db, ct, async session =>
        {
            foreach (var (table, schema) in tables)
            {
                if (!await CliSqlSchema.TableExistsAsync(session, table!, schema)) missing.Add((table!, schema));
            }
        });
        return missing;
    }

    /// <summary>
    /// Creates only <paramref name="missing"/> (with their indexes and keys): the model's create operations, as EF's
    /// <c>CreateTablesAsync</c> would generate them, without the tables that exist (a host may have created some, or
    /// the legacy rename adopted only part of a store).
    /// </summary>
    private static async Task CreateTablesAsync(DbContext db, IReadOnlyList<(string Table, string? Schema)> missing, CancellationToken ct)
    {
        bool IsMissing(string? table, string? schema) =>
            table != null && missing.Any(m => m.Table == table && (m.Schema ?? "") == (schema ?? db.Model.GetDefaultSchema() ?? ""));
        var model = db.GetService<IDesignTimeModel>().Model.GetRelationalModel();
        var operations = db.GetService<IMigrationsModelDiffer>().GetDifferences(null, model).Where(op => op switch
        {
            CreateTableOperation t => IsMissing(t.Name, t.Schema),
            CreateIndexOperation i => IsMissing(i.Table, i.Schema),
            AddForeignKeyOperation f => IsMissing(f.Table, f.Schema),
            AddPrimaryKeyOperation k => IsMissing(k.Table, k.Schema),
            AddUniqueConstraintOperation u => IsMissing(u.Table, u.Schema),
            AddCheckConstraintOperation c => IsMissing(c.Table, c.Schema),
            AlterTableOperation a => IsMissing(a.Name, a.Schema),
            AlterColumnOperation a => IsMissing(a.Table, a.Schema),
            AddColumnOperation a => IsMissing(a.Table, a.Schema),
            EnsureSchemaOperation => true,
            _ => false,
        }).ToList();
        var commands = db.GetService<IMigrationsSqlGenerator>().Generate(operations, db.Model);
        await db.GetService<IMigrationCommandExecutor>().ExecuteNonQueryAsync(commands, db.GetService<IRelationalConnection>(), ct);
    }

    private static async Task<bool> RelationalExistsAsync(DbContext db, CancellationToken ct) =>
        await db.GetService<IRelationalDatabaseCreator>().ExistsAsync(ct);

    /// <summary>Renames each legacy table that exists to its entity's table (when that one does not), and its keys and indexes.</summary>
    private static Task AdoptLegacyTablesAsync(DbContext db, IReadOnlyDictionary<string, string> renames, CancellationToken ct) =>
        WithSessionAsync(db, ct, async session =>
        {
            foreach (var entity in db.Model.GetEntityTypes())
            {
                var table = entity.GetTableName();
                if (table == null) continue;
                var schema = entity.GetSchema();
                foreach (var (legacy, _) in renames.Where(r => r.Value == table))
                {
                    try
                    {
                        if (!await CliSqlSchema.AdoptLegacyTableAsync(session, legacy, table, null, schema)) continue;
                    }
                    catch (DbException)
                    {
                        // Another instance of the server renamed it meanwhile
                        if (!await CliSqlSchema.TableExistsAsync(session, table, schema)) throw;
                        continue;
                    }
                    await RenameIndexesAsync(session, entity, legacy, table, schema);
                }
            }
        });

    /// <summary>
    /// Renames the primary key and indexes EF named after the old table (<c>PK_audit_entries</c> → <c>PK_QcliAuditEntries</c>).
    /// Only names change; on SQLite (no index renames) and when a name is not found they stay as they are.
    /// </summary>
    private static async Task RenameIndexesAsync(CliSqlSession session, IEntityType entity, string legacy, string table, string? schema)
    {
        var store = StoreObjectIdentifier.Table(table, schema);
        var names = entity.GetIndexes().Select(i => i.GetDatabaseName(store)).Where(n => n != null).Select(n => n!).ToList();
        var key = entity.FindPrimaryKey()?.GetName(store);
        foreach (var newName in names.Append(key).Where(n => n != null && n.Contains(table, StringComparison.Ordinal)))
        {
            var oldName = newName!.Replace(table, legacy, StringComparison.Ordinal);
            try
            {
                switch (session.Dialect)
                {
                    case CliSqlDialects.Postgres:
                        await session.ExecuteAsync(
                            $"ALTER INDEX IF EXISTS {CliSqlSchema.QuoteTable(session.Dialect, oldName, schema)} RENAME TO {CliSqlSchema.QuoteIdent(session.Dialect, newName)}");
                        break;
                    case CliSqlDialects.SqlServer:
                        var prefix = schema != null ? $"{schema}." : "";
                        if (newName == key)
                            await session.ExecuteAsync("IF OBJECT_ID(?) IS NOT NULL EXEC sp_rename ?, ?, 'OBJECT'", prefix + oldName, prefix + oldName, newName);
                        else
                            await session.ExecuteAsync("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = ? AND object_id = OBJECT_ID(?)) EXEC sp_rename ?, ?, 'INDEX'",
                                oldName, prefix + table, $"{prefix}{table}.{oldName}", newName);
                        break;
                    case CliSqlDialects.MySql when newName != key:
                        await session.ExecuteAsync(
                            $"ALTER TABLE {CliSqlSchema.QuoteIdent(session.Dialect, table)} RENAME INDEX {CliSqlSchema.QuoteIdent(session.Dialect, oldName)} TO {CliSqlSchema.QuoteIdent(session.Dialect, newName)}");
                        break;
                }
            }
            catch (DbException)
            {
                // A name the old table did not have: nothing to rename
            }
            catch (ArgumentException)
            {
                // Not a plain identifier
            }
        }
    }

    /// <summary>Runs <paramref name="work"/> on the context's connection (opened and closed around it when needed).</summary>
    private static async Task WithSessionAsync(DbContext db, CancellationToken ct, Func<CliSqlSession, Task> work)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(ct);
        try
        {
            var session = new CliSqlSession(connection, CliSqlDialects.Of(connection), db.GetInfrastructure(), ct)
            {
                Transaction = db.Database.CurrentTransaction?.GetDbTransaction(),
            };
            await work(session);
        }
        finally
        {
            if (opened) await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// A store's schema as a migration source for the databases plugin: migration <c>1</c> runs
    /// <see cref="EnsureAsync"/> on <typeparamref name="TContext"/> with the store's renames
    /// (<see cref="QcliEfStoreRenames{TContext}"/>), then creates what is missing; <paramref name="upgrades"/> follow
    /// it (see <see cref="IndexUpgrade{TContext}"/>).
    /// </summary>
    public static ICliMigrationSource Source<TContext>(string name, string description, params CliMigration[] upgrades)
        where TContext : DbContext =>
        new CliCodeMigrationSource(name,
        [
            new CliMigration
            {
                Id = "1",
                Name = description,
                Transaction = false,
                Up = CliMigrationStep.FromCode(async session =>
                {
                    await using var lease = await CliEfCoreContexts.CreateAsync<TContext>(session);
                    var renames = session.Services.GetService(typeof(QcliEfStoreRenames<TContext>)) as QcliEfStoreRenames<TContext>;
                    await EnsureAsync(lease.Context, renames?.Renames ?? new Dictionary<string, string>(), session.CancellationToken);
                }),
            },
            .. upgrades,
        ]);

    /// <summary>A migration that adds the columns of <typeparamref name="TContext"/>'s table of <paramref name="entity"/> that the table lacks (<see cref="EnsureColumnsAsync"/>).</summary>
    public static CliMigration ColumnUpgrade<TContext>(string id, string description, Type entity, params string[] columns) where TContext : DbContext =>
        new()
        {
            Id = id,
            Name = description,
            Transaction = false,
            Up = CliMigrationStep.FromCode(async session =>
            {
                await using var lease = await CliEfCoreContexts.CreateAsync<TContext>(session);
                if (lease.Context.Model.FindEntityType(entity)?.GetTableName() is { } table)
                    await EnsureColumnsAsync(lease.Context, table, columns, session.CancellationToken);
            }),
        };

    /// <summary>A migration that adds columns to the tables of several entities (each target is an entity and the columns of its table that may be missing).</summary>
    public static CliMigration ColumnsUpgrade<TContext>(string id, string description, params (Type Entity, string[] Columns)[] targets) where TContext : DbContext =>
        new()
        {
            Id = id,
            Name = description,
            Transaction = false,
            Up = CliMigrationStep.FromCode(async session =>
            {
                await using var lease = await CliEfCoreContexts.CreateAsync<TContext>(session);
                foreach (var (entity, columns) in targets)
                    if (lease.Context.Model.FindEntityType(entity)?.GetTableName() is { } table)
                        await EnsureColumnsAsync(lease.Context, table, columns, session.CancellationToken);
            }),
        };

    /// <summary>
    /// A migration that creates the tables of <typeparamref name="TContext"/>'s model that the database lacks (<see cref="EnsureAsync"/> without renames), for a store
    /// that adds tables to a database of an earlier version.
    /// </summary>
    public static CliMigration TableUpgrade<TContext>(string id, string description) where TContext : DbContext =>
        new()
        {
            Id = id,
            Name = description,
            Transaction = false,
            Up = CliMigrationStep.FromCode(async session =>
            {
                await using var lease = await CliEfCoreContexts.CreateAsync<TContext>(session);
                await EnsureAsync(lease.Context, new Dictionary<string, string>(), session.CancellationToken);
            }),
        };

    /// <summary>
    /// A migration that creates the indexes of <typeparamref name="TContext"/>'s model that the tables do not have
    /// (<see cref="EnsureIndexesAsync"/>), for a store that adds indexes to tables of an earlier version.
    /// </summary>
    public static CliMigration IndexUpgrade<TContext>(string id, string description) where TContext : DbContext =>
        new()
        {
            Id = id,
            Name = description,
            Transaction = false,
            Up = CliMigrationStep.FromCode(async session =>
            {
                await using var lease = await CliEfCoreContexts.CreateAsync<TContext>(session);
                await EnsureIndexesAsync(lease.Context, session.CancellationToken);
            }),
        };
}

/// <summary>
/// The previous release's tables of a store and their new names (<c>audit_entries</c> → <c>QcliAuditEntries</c>),
/// registered by the store; empty with <c>LegacyTableNames</c>.
/// </summary>
public sealed class QcliEfStoreRenames<TContext>(IReadOnlyDictionary<string, string> renames) where TContext : DbContext
{
    public IReadOnlyDictionary<string, string> Renames { get; } = renames;

    /// <summary>
    /// Legacy name → resolved name for each table of <paramref name="tables"/>, or none with
    /// <see cref="Qodalis.Cli.Abstractions.Helpers.QcliTableNameOptions.LegacyTableNames"/>.
    /// </summary>
    public static QcliEfStoreRenames<TContext> For(QcliEfTables tables, Qodalis.Cli.Abstractions.Helpers.QcliTableNameOptions options,
        IReadOnlyDictionary<string, string> legacyByBase) =>
        new(options.LegacyTableNames
            ? new Dictionary<string, string>()
            : legacyByBase.Where(l => l.Value != tables.Table(l.Key)).ToDictionary(l => l.Value, l => tables.Table(l.Key)));
}
