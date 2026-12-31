using Qodalis.Server.Abstractions.Helpers;
using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Qodalis.Server.Plugin.Databases.EfCore;

/// <summary>
/// Creates a CLI EF Core store's tables (users-efcore, jobs-efcore, audit-efcore, filesystem-efcore,
/// public-api-efcore): renames the previous release's tables first (<c>audit_entries</c> → <c>QdAuditEntries</c>,
/// with their indexes, keeping the data; server-dotnet#99), then creates the database or only the missing tables.
/// The stores run it on first use; with the databases plugin it is their schema's first migration.
/// </summary>
public static class QdEfStoreSchema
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
    /// <param name="renames">Previous release's table → the entity's table (<c>audit_entries</c> → <c>QdAuditEntries</c>); empty to skip.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    public static Task EnsureAsync(DbContext db, IReadOnlyDictionary<string, string> renames, CancellationToken cancellationToken = default) =>
        EnsureAsync(db, renames, [], cancellationToken);

    /// <summary>
    /// As <see cref="EnsureAsync(DbContext, IReadOnlyDictionary{string, string}, CancellationToken)"/>, and a table named in <paramref name="emptyWhenRenamed"/> (an entity's table)
    /// loses every row when it is renamed from its name in 3.0.0 (<c>QcliApiTokens</c>), in the same transaction as the rename (before it, where the database has none): for rows that
    /// must not outlive that release (API tokens of 3.0.0, which are refused). A table that needs no rename, and the legacy tables of older releases, are never emptied.
    /// </summary>
    /// <param name="db">The store's context (its connection and transaction are used).</param>
    /// <param name="renames">Previous release's table → the entity's table; empty to skip.</param>
    /// <param name="emptyWhenRenamed">The entity tables whose rows are deleted when the rename happens.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    public static async Task EnsureAsync(DbContext db, IReadOnlyDictionary<string, string> renames, IReadOnlyCollection<string> emptyWhenRenamed, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsRelational())
        {
            // EF's in-memory provider and other non-relational ones: nothing to rename, no tables to create
            await db.Database.EnsureCreatedAsync(cancellationToken);
            return;
        }

        // The tables of 3.0.0 (QcliFlows) become the tables of 3.1.0 (QdFlows): derived from the model, unless the host owns the schema
        var previous = PreviousPrefixRenames(db);
        var adopted = false;
        if ((renames.Count > 0 || previous.Count > 0) && await RelationalExistsAsync(db, cancellationToken))
            adopted = await AdoptLegacyTablesAsync(db, previous, renames, emptyWhenRenamed, cancellationToken);

        try
        {
            // EnsureCreated asks the provider's database creator whether the database exists, and some creators (the MySQL provider of Oracle) open a second connection built
            // from the connection string of this one, which the driver has stripped of its password once it is open. A connection that is open proves the database exists:
            // the missing tables are then made from the model, as EnsureCreated would
            if (!IsOpen(db) && await db.Database.EnsureCreatedAsync(cancellationToken)) return;
            var missing = await MissingTablesAsync(db, cancellationToken);
            if (missing.Count > 0) await CreateTablesAsync(db, missing, cancellationToken);
            // Indexes a rename could not carry over (SQLite) are made again under the model's names
            if (adopted) await EnsureIndexesAsync(db, cancellationToken);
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
            // An index on a column a later migration adds: the table of an earlier version lacks the column now, and the migration that adds it creates the index
            if (await ColumnMissingAsync(db, index, cancellationToken)) continue;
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
            if (!await QdSqlSchema.TableExistsAsync(session, table, create.Schema)) return;
            foreach (var column in create.Columns.Where(c => columns.Count == 0 || columns.Contains(c.Name)))
                if (!await QdSqlSchema.ColumnExistsAsync(session, table, column.Name, create.Schema)) missing.Add(column);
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
                await WithSessionAsync(db, cancellationToken, async session => exists = await QdSqlSchema.ColumnExistsAsync(session, table, column.Name, create.Schema));
                if (!exists) throw;
            }
        }
        return added;
    }

    private static async Task<bool> ColumnMissingAsync(DbContext db, CreateIndexOperation index, CancellationToken ct)
    {
        var missing = false;
        await WithSessionAsync(db, ct, async session =>
        {
            // a table the database does not have yet (a later migration creates it, with its indexes): there is nothing to index now
            if (!await QdSqlSchema.TableExistsAsync(session, index.Table, index.Schema)) { missing = true; return; }
            foreach (var column in index.Columns)
                if (!await QdSqlSchema.ColumnExistsAsync(session, index.Table, column, index.Schema)) { missing = true; return; }
        });
        return missing;
    }

    private static async Task<bool> IndexExistsAsync(DbContext db, CreateIndexOperation index, CancellationToken ct)
    {
        var exists = false;
        await WithSessionAsync(db, ct, async session =>
            exists = await QdSqlSchema.IndexExistsAsync(session, index.Table, index.Name, index.Schema));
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
                if (!await QdSqlSchema.TableExistsAsync(session, table!, schema)) missing.Add((table!, schema));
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
        IsOpen(db) || await db.GetService<IRelationalDatabaseCreator>().ExistsAsync(ct);

    /// <summary>True when the context's connection is already open (a migration session's): the database is there, and nothing needs a second connection to ask.</summary>
    private static bool IsOpen(DbContext db) => db.Database.GetDbConnection().State == System.Data.ConnectionState.Open;

    /// <summary>
    /// The model's tables named with the default prefix (<c>QdFlows</c>) and the 3.0.0 name each had (<c>QcliFlows</c>); none when the store's options
    /// say the host owns the schema (<see cref="QdTableNameOptions.OwnsSchema"/>) or a custom prefix is used.
    /// </summary>
    private static IReadOnlyDictionary<string, string> PreviousPrefixRenames(DbContext db)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var tables = db.GetService<IDbContextOptions>().FindExtension<QdEfTables>();
        if (tables?.OwnsSchema == true) return result;
        foreach (var entity in db.Model.GetEntityTypes())
        {
            var table = entity.GetTableName();
            if (table != null && table.StartsWith(QdTableNames.DefaultPrefix, StringComparison.Ordinal) && table.Length > QdTableNames.DefaultPrefix.Length)
                result[table] = QdPreviousNames.Table(table[QdTableNames.DefaultPrefix.Length..]);
        }
        return result;
    }

    /// <summary>
    /// Renames each previous table that exists to its entity's table (when that one does not), and its keys and indexes. A table of 3.0.0
    /// (<paramref name="previous"/>: new name → old name) and its new name both existing is an error naming both: nothing is merged or picked.
    /// The legacy tables of earlier releases (<paramref name="renames"/>: old name → new name) follow, as before. One transaction when the database
    /// allows DDL in one (not MySQL); an interrupted rename on a database that does not resumes at the next start.
    /// </summary>
    private static async Task<bool> AdoptLegacyTablesAsync(DbContext db, IReadOnlyDictionary<string, string> previous, IReadOnlyDictionary<string, string> renames, IReadOnlyCollection<string> emptyWhenRenamed, CancellationToken ct)
    {
        var renamedAny = false;
        // One copy of the server at a time: the others wait for the lock (PostgreSQL advisory lock, SQL Server applock, MySQL GET_LOCK; SQLite has one writer),
        // then find the tables renamed and do nothing. The lock is taken before the transaction starts and released after it ends.
        await WithSessionAsync(db, ct, async lockSession =>
        {
            const string LockKey = "qd:store-upgrade:rename-tables";
            await QdSqlSchema.AcquireLockAsync(lockSession, LockKey, wait: true);
            try
            {
                var transaction = db.Database.CurrentTransaction == null && !db.Database.ProviderName!.Contains("MySql", StringComparison.OrdinalIgnoreCase)
                    ? await db.Database.BeginTransactionAsync(ct) : null;
                try
                {
                    await WithSessionAsync(db, ct, async session =>
                    {
                        foreach (var entity in db.Model.GetEntityTypes())
                        {
                            var table = entity.GetTableName();
                            if (table == null) continue;
                            var schema = entity.GetSchema();
                            var olds = new List<string>();
                            if (previous.TryGetValue(table, out var before)) olds.Add(before);
                            olds.AddRange(renames.Where(r => r.Value == table).Select(r => r.Key));
                            foreach (var legacy in olds)
                            {
                                if (previous.ContainsKey(table) && legacy == previous[table] && await QdSqlSchema.TableExistsAsync(session, legacy, schema)
                                    && await QdSqlSchema.TableExistsAsync(session, table, schema))
                                    throw new Qodalis.Server.Upgrade.QdUpgradeException(
                                        $"both {legacy} (3.0.0) and {table} exist: the server will not merge them. Drop or rename one of them and start again");
                                // Rows that must not outlive the release that wrote them go first, in the transaction of the rename: a crash between the two
                                // (MySQL has no transaction for DDL) leaves an empty table that the next start renames
                                if (emptyWhenRenamed.Contains(table) && previous.TryGetValue(table, out var from30) && legacy == from30
                                    && await QdSqlSchema.TableExistsAsync(session, legacy, schema) && !await QdSqlSchema.TableExistsAsync(session, table, schema))
                                    await session.ExecuteAsync($"DELETE FROM {QdSqlSchema.QuoteTable(session.Dialect, legacy, schema)}");
                                // Checks that the old table exists and the new one does not before it renames, so no error is expected and none is swallowed
                                if (!await QdSqlSchema.AdoptLegacyTableAsync(session, legacy, table, null, schema)) continue;
                                renamedAny = true;
                                await RenameIndexesAsync(session, entity, legacy, table, schema);
                            }
                        }
                        if (renamedAny && session.Dialect == QdSqlDialects.Sqlite) await DropOldIndexesOfSqliteAsync(session, db);
                    });
                    if (transaction != null) await transaction.CommitAsync(ct);
                }
                finally
                {
                    if (transaction != null) await transaction.DisposeAsync();
                }
            }
            finally
            {
                await QdSqlSchema.ReleaseLockAsync(lockSession, LockKey);
            }
        });
        return renamedAny;
    }

    /// <summary>
    /// SQLite cannot rename an index: the indexes the renamed tables still carry under their old names (<c>IX_QcliFlows_X</c>) are dropped, and
    /// <see cref="EnsureIndexesAsync"/> creates them again under the model's names at the end of <see cref="EnsureAsync"/>.
    /// </summary>
    private static async Task DropOldIndexesOfSqliteAsync(QdSqlSession session, DbContext db)
    {
        foreach (var entity in db.Model.GetEntityTypes())
        {
            var table = entity.GetTableName();
            if (table == null || !table.StartsWith(QdTableNames.DefaultPrefix, StringComparison.Ordinal)) continue;
            var rows = await session.QueryAsync("SELECT name FROM sqlite_master WHERE type = 'index' AND tbl_name = ? AND sql IS NOT NULL", table);
            foreach (var row in rows)
            {
                var name = row["name"] as string;
                if (name != null && name.Contains(QdPreviousNames.TablePrefix, StringComparison.Ordinal))
                    await session.ExecuteAsync($"DROP INDEX IF EXISTS {QdSqlSchema.QuoteIdent(session.Dialect, name)}");
            }
        }
    }

    /// <summary>
    /// Renames the primary key and indexes EF named after the old table (<c>PK_audit_entries</c> → <c>PK_QdAuditEntries</c>).
    /// Only names change; on SQLite (no index renames) and when a name is not found they stay as they are.
    /// </summary>
    private static async Task RenameIndexesAsync(QdSqlSession session, IEntityType entity, string legacy, string table, string? schema)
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
                    case QdSqlDialects.Postgres:
                        await session.ExecuteAsync(
                            $"ALTER INDEX IF EXISTS {QdSqlSchema.QuoteTable(session.Dialect, oldName, schema)} RENAME TO {QdSqlSchema.QuoteIdent(session.Dialect, newName)}");
                        break;
                    case QdSqlDialects.SqlServer:
                        var prefix = schema != null ? $"{schema}." : "";
                        if (newName == key)
                            await session.ExecuteAsync("IF OBJECT_ID(?) IS NOT NULL EXEC sp_rename ?, ?, 'OBJECT'", prefix + oldName, prefix + oldName, newName);
                        else
                            await session.ExecuteAsync("IF EXISTS (SELECT 1 FROM sys.indexes WHERE name = ? AND object_id = OBJECT_ID(?)) EXEC sp_rename ?, ?, 'INDEX'",
                                oldName, prefix + table, $"{prefix}{table}.{oldName}", newName);
                        break;
                    case QdSqlDialects.MySql when newName != key:
                        await session.ExecuteAsync(
                            $"ALTER TABLE {QdSqlSchema.QuoteIdent(session.Dialect, table)} RENAME INDEX {QdSqlSchema.QuoteIdent(session.Dialect, oldName)} TO {QdSqlSchema.QuoteIdent(session.Dialect, newName)}");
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

    /// <summary>
    /// Rewrites the source names of 3.0.0 (<see cref="QdPreviousNames.Source"/>) stored in <paramref name="property"/> of <paramref name="entity"/>'s table (<c>Qodalis.Cli.Plugin.Admin</c> →
    /// <c>Qodalis.Server.Plugin.Admin</c>: an event's source decides who may claim <c>system</c>), so an official plugin's rows keep their standing. Idempotent.
    /// </summary>
    /// <returns>How many distinct names it rewrote.</returns>
    public static async Task<int> RewriteOfficialNamesAsync(DbContext db, Type entity, string property, CancellationToken cancellationToken = default)
    {
        if (!db.Database.IsRelational() || db.Model.FindEntityType(entity) is not { } type || type.GetTableName() is not { } table) return 0;
        var store = StoreObjectIdentifier.Table(table, type.GetSchema());
        var column = type.FindProperty(property)?.GetColumnName(store) ?? property;
        var rewritten = 0;
        await WithSessionAsync(db, cancellationToken, async session =>
        {
            var d = session.Dialect;
            if (!await QdSqlSchema.TableExistsAsync(session, table, type.GetSchema())) return;
            var qt = QdSqlSchema.QuoteTable(d, table, type.GetSchema());
            var qc = QdSqlSchema.QuoteIdent(d, column);
            // The names a 3.0.0 server assigned, matched from the start of the whole value (LIKE may fold the case: the rewrite decides)
            var patterns = new List<string> { QdPreviousNames.Package, QdPreviousNames.Package + ".%", QdPreviousNames.SourcePathPrefix + "%" };
            patterns.AddRange(QdPreviousNames.PackagePrefixes.Select(p => p.Old + "%"));
            var where = string.Join(" OR ", patterns.Select(_ => $"{qc} LIKE ?"));
            var rows = await session.QueryAsync($"SELECT DISTINCT {qc} AS v FROM {qt} WHERE {where}", [.. patterns.Cast<object?>()]);
            foreach (var row in rows)
            {
                if (row["v"] is not string old || QdPreviousNames.Source(old) is var renamed && renamed == old) continue;
                await session.ExecuteAsync($"UPDATE {qt} SET {qc} = ? WHERE {qc} = ?", renamed, old);
                rewritten++;
            }
        });
        return rewritten;
    }

    /// <summary>Runs <paramref name="work"/> on the context's connection (opened and closed around it when needed).</summary>
    private static async Task WithSessionAsync(DbContext db, CancellationToken ct, Func<QdSqlSession, Task> work)
    {
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(ct);
        try
        {
            var session = new QdSqlSession(connection, QdSqlDialects.Of(connection), db.GetInfrastructure(), ct)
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
    /// (<see cref="QdEfStoreRenames{TContext}"/>), then creates what is missing; <paramref name="upgrades"/> follow
    /// it (see <see cref="IndexUpgrade{TContext}"/>).
    /// </summary>
    public static IQdMigrationSource Source<TContext>(string name, string description, params QdMigration[] upgrades)
        where TContext : DbContext =>
        new QdCodeMigrationSource(name,
        [
            new QdMigration
            {
                Id = "1",
                Name = description,
                Transaction = false,
                Up = QdMigrationStep.FromCode(async session =>
                {
                    await using var lease = await QdEfCoreContexts.CreateAsync<TContext>(session);
                    var renames = session.Services.GetService(typeof(QdEfStoreRenames<TContext>)) as QdEfStoreRenames<TContext>;
                    await EnsureAsync(lease.Context, renames?.Renames ?? new Dictionary<string, string>(), session.CancellationToken);
                }),
            },
            .. upgrades,
        ]);

    /// <summary>A migration that adds the columns of <typeparamref name="TContext"/>'s table of <paramref name="entity"/> that the table lacks (<see cref="EnsureColumnsAsync"/>).</summary>
    public static QdMigration ColumnUpgrade<TContext>(string id, string description, Type entity, params string[] columns) where TContext : DbContext =>
        new()
        {
            Id = id,
            Name = description,
            Transaction = false,
            Up = QdMigrationStep.FromCode(async session =>
            {
                await using var lease = await QdEfCoreContexts.CreateAsync<TContext>(session);
                if (lease.Context.Model.FindEntityType(entity)?.GetTableName() is { } table)
                    await EnsureColumnsAsync(lease.Context, table, columns, session.CancellationToken);
            }),
        };

    /// <summary>A migration that adds columns to the tables of several entities (each target is an entity and the columns of its table that may be missing).</summary>
    public static QdMigration ColumnsUpgrade<TContext>(string id, string description, params (Type Entity, string[] Columns)[] targets) where TContext : DbContext =>
        new()
        {
            Id = id,
            Name = description,
            Transaction = false,
            Up = QdMigrationStep.FromCode(async session =>
            {
                await using var lease = await QdEfCoreContexts.CreateAsync<TContext>(session);
                foreach (var (entity, columns) in targets)
                    if (lease.Context.Model.FindEntityType(entity)?.GetTableName() is { } table)
                        await EnsureColumnsAsync(lease.Context, table, columns, session.CancellationToken);
            }),
        };

    /// <summary>
    /// A migration that creates the tables of <typeparamref name="TContext"/>'s model that the database lacks (<see cref="EnsureAsync"/> without renames), for a store
    /// that adds tables to a database of an earlier version.
    /// </summary>
    public static QdMigration TableUpgrade<TContext>(string id, string description) where TContext : DbContext =>
        new()
        {
            Id = id,
            Name = description,
            Transaction = false,
            Up = QdMigrationStep.FromCode(async session =>
            {
                await using var lease = await QdEfCoreContexts.CreateAsync<TContext>(session);
                await EnsureAsync(lease.Context, new Dictionary<string, string>(), session.CancellationToken);
            }),
        };

    /// <summary>
    /// A migration that creates the indexes of <typeparamref name="TContext"/>'s model that the tables do not have
    /// (<see cref="EnsureIndexesAsync"/>), for a store that adds indexes to tables of an earlier version.
    /// </summary>
    public static QdMigration IndexUpgrade<TContext>(string id, string description) where TContext : DbContext =>
        new()
        {
            Id = id,
            Name = description,
            Transaction = false,
            Up = QdMigrationStep.FromCode(async session =>
            {
                await using var lease = await QdEfCoreContexts.CreateAsync<TContext>(session);
                await EnsureIndexesAsync(lease.Context, session.CancellationToken);
            }),
        };
}

/// <summary>
/// The previous release's tables of a store and their new names (<c>audit_entries</c> → <c>QdAuditEntries</c>),
/// registered by the store; empty with <c>LegacyTableNames</c>.
/// </summary>
public sealed class QdEfStoreRenames<TContext>(IReadOnlyDictionary<string, string> renames) where TContext : DbContext
{
    public IReadOnlyDictionary<string, string> Renames { get; } = renames;

    /// <summary>
    /// Legacy name → resolved name for each table of <paramref name="tables"/>, or none with
    /// <see cref="Qodalis.Server.Abstractions.Helpers.QdTableNameOptions.LegacyTableNames"/>.
    /// </summary>
    public static QdEfStoreRenames<TContext> For(QdEfTables tables, Qodalis.Server.Abstractions.Helpers.QdTableNameOptions options,
        IReadOnlyDictionary<string, string> legacyByBase) =>
        new(options.LegacyTableNames
            ? new Dictionary<string, string>()
            : legacyByBase.Where(l => l.Value != tables.Table(l.Key)).ToDictionary(l => l.Value, l => tables.Table(l.Key)));
}
