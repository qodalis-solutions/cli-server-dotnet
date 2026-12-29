using System.Data.Common;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Plugin.Databases;

/// <summary>
/// Schema helpers that work on every dialect: quoting, table and column checks, renames, and the adoption of a
/// previous release's table (server-dotnet#99). Identifiers are validated before they are quoted, so a name can
/// never inject SQL.
/// </summary>
public static class QdSqlSchema
{
    private static string Checked(string name) =>
        QdTableNames.IsSqlIdentifier(name) ? name : throw new ArgumentException($"invalid identifier: {name}");

    /// <summary>An identifier quoted for the dialect.</summary>
    public static string QuoteIdent(string dialect, string name)
    {
        var n = Checked(name);
        return dialect switch
        {
            QdSqlDialects.MySql => $"`{n}`",
            QdSqlDialects.SqlServer => $"[{n}]",
            _ => $"\"{n}\"",
        };
    }

    /// <summary>A table with its schema, quoted (<c>"qd"."QdFiles"</c>); SQLite and MySQL have no schemas here.</summary>
    public static string QuoteTable(string dialect, string table, string? schema = null)
    {
        var t = QuoteIdent(dialect, table);
        return schema != null && dialect is QdSqlDialects.Postgres or QdSqlDialects.SqlServer ? $"{QuoteIdent(dialect, schema)}.{t}" : t;
    }

    /// <summary>True when the table exists (in <paramref name="schema"/>, or the connection's default schema).</summary>
    public static async Task<bool> TableExistsAsync(QdSqlSession db, string table, string? schema = null)
    {
        Checked(table);
        var rows = db.Dialect switch
        {
            QdSqlDialects.Postgres => await db.QueryAsync(
                "SELECT 1 AS x FROM information_schema.tables WHERE table_name = ? AND table_schema = COALESCE(?, current_schema())", table, schema),
            QdSqlDialects.MySql => await db.QueryAsync(
                "SELECT 1 AS x FROM information_schema.tables WHERE table_name = ? AND table_schema = DATABASE()", table),
            QdSqlDialects.SqlServer => await db.QueryAsync(
                "SELECT 1 AS x FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME = ? AND TABLE_SCHEMA = COALESCE(?, SCHEMA_NAME())", table, schema),
            _ => await db.QueryAsync("SELECT 1 AS x FROM sqlite_master WHERE type = 'table' AND name = ?", table),
        };
        return rows.Count > 0;
    }

    /// <summary>True when the table has the column.</summary>
    public static async Task<bool> ColumnExistsAsync(QdSqlSession db, string table, string column, string? schema = null)
    {
        Checked(table);
        Checked(column);
        if (db.Dialect == QdSqlDialects.Sqlite)
            return (await db.QueryAsync($"PRAGMA table_info({QuoteIdent(db.Dialect, table)})"))
                .Any(r => string.Equals(r["name"] as string, column, StringComparison.Ordinal));
        var rows = db.Dialect switch
        {
            QdSqlDialects.Postgres => await db.QueryAsync(
                "SELECT 1 AS x FROM information_schema.columns WHERE table_name = ? AND column_name = ? AND table_schema = COALESCE(?, current_schema())",
                table, column, schema),
            QdSqlDialects.MySql => await db.QueryAsync(
                "SELECT 1 AS x FROM information_schema.columns WHERE table_name = ? AND column_name = ? AND table_schema = DATABASE()", table, column),
            _ => await db.QueryAsync(
                "SELECT 1 AS x FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = ? AND COLUMN_NAME = ? AND TABLE_SCHEMA = COALESCE(?, SCHEMA_NAME())",
                table, column, schema),
        };
        return rows.Count > 0;
    }

    /// <summary>True when <paramref name="table"/> has an index named <paramref name="index"/>.</summary>
    public static async Task<bool> IndexExistsAsync(QdSqlSession db, string table, string index, string? schema = null)
    {
        Checked(table);
        Checked(index);
        var rows = db.Dialect switch
        {
            QdSqlDialects.Postgres => await db.QueryAsync(
                "SELECT 1 AS x FROM pg_indexes WHERE tablename = ? AND indexname = ? AND schemaname = COALESCE(?, current_schema())",
                table, index, schema),
            QdSqlDialects.MySql => await db.QueryAsync(
                "SELECT 1 AS x FROM information_schema.statistics WHERE table_name = ? AND index_name = ? AND table_schema = DATABASE()",
                table, index),
            QdSqlDialects.SqlServer => await db.QueryAsync(
                "SELECT 1 AS x FROM sys.indexes WHERE name = ? AND object_id = OBJECT_ID(?)",
                index, schema != null ? $"{Checked(schema)}.{table}" : table),
            _ => await db.QueryAsync("SELECT 1 AS x FROM sqlite_master WHERE type = 'index' AND tbl_name = ? AND name = ?", table, index),
        };
        return rows.Count > 0;
    }

    /// <summary>Renames a table (in its schema).</summary>
    public static Task RenameTableAsync(QdSqlSession db, string from, string to, string? schema = null)
    {
        var d = db.Dialect;
        return d switch
        {
            QdSqlDialects.SqlServer => db.ExecuteAsync("EXEC sp_rename ?, ?", schema != null ? $"{Checked(schema)}.{Checked(from)}" : Checked(from), Checked(to)),
            QdSqlDialects.MySql => db.ExecuteAsync($"RENAME TABLE {QuoteIdent(d, from)} TO {QuoteIdent(d, to)}"),
            _ => db.ExecuteAsync($"ALTER TABLE {QuoteTable(d, from, schema)} RENAME TO {QuoteIdent(d, to)}"),
        };
    }

    /// <summary>Renames a column (SQLite 3.25 and later).</summary>
    public static Task RenameColumnAsync(QdSqlSession db, string table, string from, string to, string? schema = null)
    {
        var d = db.Dialect;
        if (d == QdSqlDialects.SqlServer)
            return db.ExecuteAsync("EXEC sp_rename ?, ?, 'COLUMN'", $"{(schema != null ? Checked(schema) + "." : "")}{Checked(table)}.{Checked(from)}", Checked(to));
        return db.ExecuteAsync($"ALTER TABLE {QuoteTable(d, table, schema)} RENAME COLUMN {QuoteIdent(d, from)} TO {QuoteIdent(d, to)}");
    }

    /// <summary>
    /// Moves a table of a previous release to its new name and columns: when <paramref name="legacy"/> exists and
    /// <paramref name="table"/> does not, renames the table, then each column of <paramref name="columns"/>
    /// (old → new) present under its old name. Returns true when it renamed anything.
    /// </summary>
    public static async Task<bool> AdoptLegacyTableAsync(QdSqlSession db, string legacy, string table,
        IReadOnlyDictionary<string, string>? columns = null, string? schema = null)
    {
        if (legacy == table || !await TableExistsAsync(db, legacy, schema) || await TableExistsAsync(db, table, schema))
            return false;
        await RenameTableAsync(db, legacy, table, schema);
        foreach (var (from, to) in columns ?? new Dictionary<string, string>())
        {
            if (from != to && await ColumnExistsAsync(db, table, from, schema))
                await RenameColumnAsync(db, table, from, to, schema);
        }
        return true;
    }

    internal sealed record HistoryTables(string Migrations, string Runs);

    /// <summary>
    /// The upgrade of the history from 3.0.0 (spec 2026-12-29-qd-rename-design), before anything reads it: <c>QcliMigrations</c> and
    /// <c>QcliMigrationRuns</c> become <c>QdMigrations</c> and <c>QdMigrationRuns</c> (with the primary key; not when the host owns the schema),
    /// then the source ids in the history rows are rewritten from <c>qcli-&lt;x&gt;</c> to <c>qd-&lt;x&gt;</c>, so no migration runs again. Idempotent: an
    /// interrupted run resumes at the next start (the old table present and the new one absent, or sources still under the old prefix); the old and the
    /// new table both present is an error naming both.
    /// </summary>
    /// <returns>True when it changed anything.</returns>
    internal static async Task<bool> UpgradePreviousHistoryAsync(QdSqlSession db, HistoryTables tables, string? schema, bool ownsSchema)
    {
        var changed = false;
        if (!ownsSchema)
        {
            foreach (var current in new[] { tables.Migrations, tables.Runs })
            {
                if (!current.StartsWith(QdTableNames.DefaultPrefix, StringComparison.Ordinal) || current.Length == QdTableNames.DefaultPrefix.Length) continue;
                var previous = QdPreviousNames.Table(current[QdTableNames.DefaultPrefix.Length..]);
                if (!await TableExistsAsync(db, previous, schema)) continue;
                if (await TableExistsAsync(db, current, schema))
                    throw new Qodalis.Server.Upgrade.QdUpgradeException(
                        $"both {previous} (3.0.0) and {current} exist: the server will not merge them. Drop or rename one of them and start again");
                await RenameTableAsync(db, previous, current, schema);
                await RenameKeyAsync(db, current, "PK_" + previous, "PK_" + current, schema);
                changed = true;
            }
        }
        if (!await TableExistsAsync(db, tables.Migrations, schema)) return changed;
        var rows = await db.QueryAsync($"SELECT {QuoteIdent(db.Dialect, "Source")} AS s, {QuoteIdent(db.Dialect, "Id")} AS i FROM {QuoteTable(db.Dialect, tables.Migrations, schema)} WHERE {QuoteIdent(db.Dialect, "Source")} LIKE ?",
            QdPreviousNames.SourcePrefix + "%");
        foreach (var row in rows)
        {
            var source = (string)row["s"]!;
            var id = (string)row["i"]!;
            var renamed = "qd-" + source[QdPreviousNames.SourcePrefix.Length..];
            var table = QuoteTable(db.Dialect, tables.Migrations, schema);
            var (cs, ci) = (QuoteIdent(db.Dialect, "Source"), QuoteIdent(db.Dialect, "Id"));
            // Both rows (a run that was interrupted, then the migration ran under the new id): the one under the new id wins
            var existing = await db.QueryAsync($"SELECT 1 AS x FROM {table} WHERE {cs} = ? AND {ci} = ?", renamed, id);
            if (existing.Count > 0) await db.ExecuteAsync($"DELETE FROM {table} WHERE {cs} = ? AND {ci} = ?", source, id);
            else await db.ExecuteAsync($"UPDATE {table} SET {cs} = ? WHERE {cs} = ? AND {ci} = ?", renamed, source, id);
            changed = true;
        }
        return changed;
    }

    /// <summary>Renames a constraint (the primary key EF or the history created under the old table's name); a name the database does not have, or cannot rename (SQLite, MySQL), stays.</summary>
    private static async Task RenameKeyAsync(QdSqlSession db, string table, string from, string to, string? schema)
    {
        try
        {
            switch (db.Dialect)
            {
                case QdSqlDialects.Postgres:
                    await db.ExecuteAsync($"ALTER TABLE {QuoteTable(db.Dialect, table, schema)} RENAME CONSTRAINT {QuoteIdent(db.Dialect, from)} TO {QuoteIdent(db.Dialect, to)}");
                    break;
                case QdSqlDialects.SqlServer:
                    await db.ExecuteAsync("IF OBJECT_ID(?) IS NOT NULL EXEC sp_rename ?, ?, 'OBJECT'", (schema != null ? schema + "." : "") + from, (schema != null ? schema + "." : "") + from, to);
                    break;
            }
        }
        catch (DbException)
        {
            // A key under another name: nothing to rename
        }
    }

    private sealed record Types(string Key, string Text, string Long, string Time, string Int);

    private static Types TypesOf(string dialect) => dialect switch
    {
        QdSqlDialects.Postgres => new("varchar(150)", "varchar(255)", "text", "timestamptz", "integer"),
        QdSqlDialects.MySql => new("varchar(150)", "varchar(255)", "longtext", "datetime(3)", "int"),
        QdSqlDialects.SqlServer => new("nvarchar(150)", "nvarchar(255)", "nvarchar(max)", "datetime2", "int"),
        _ => new("TEXT", "TEXT", "TEXT", "TEXT", "INTEGER"),
    };

    /// <summary>Creates the history tables when missing (<c>QdMigrations</c>, <c>QdMigrationRuns</c>), as the Node and Python servers do.</summary>
    internal static async Task EnsureHistoryTablesAsync(QdSqlSession db, HistoryTables tables, string? schema)
    {
        var d = db.Dialect;
        var t = TypesOf(d);
        string Q(string name) => QuoteIdent(d, name);
        async Task Create(string table, string[] columns)
        {
            if (await TableExistsAsync(db, table, schema)) return;
            await db.ExecuteAsync($"CREATE TABLE {QuoteTable(d, table, schema)} ({string.Join(", ", columns)})");
        }

        await Create(tables.Migrations,
        [
            $"{Q("Source")} {t.Key} NOT NULL", $"{Q("Id")} {t.Key} NOT NULL", $"{Q("Name")} {t.Text} NOT NULL",
            $"{Q("Checksum")} {t.Key} NULL", $"{Q("AppliedAt")} {t.Time} NOT NULL", $"{Q("DurationMs")} {t.Int} NOT NULL",
            $"{Q("AppliedBy")} {t.Text} NULL", $"{Q("RunId")} {t.Key} NULL",
            $"CONSTRAINT {Q("PK_" + tables.Migrations)} PRIMARY KEY ({Q("Source")}, {Q("Id")})",
        ]);
        await Create(tables.Runs,
        [
            $"{Q("Id")} {t.Key} NOT NULL", $"{Q("Direction")} {t.Key} NOT NULL", $"{Q("Target")} {t.Key} NULL",
            $"{Q("Trigger")} {t.Key} NOT NULL", $"{Q("Actor")} {t.Text} NULL", $"{Q("StartedAt")} {t.Time} NOT NULL",
            $"{Q("FinishedAt")} {t.Time} NULL", $"{Q("Status")} {t.Key} NOT NULL", $"{Q("Error")} {t.Long} NULL",
            $"{Q("Applied")} {t.Long} NULL",
            $"CONSTRAINT {Q("PK_" + tables.Runs)} PRIMARY KEY ({Q("Id")})",
        ]);
    }

    /// <summary>
    /// Takes the database's migration lock on the session: waits for it (<paramref name="wait"/>), or returns false at
    /// once when another process holds it. SQLite has one writer per file and no session locks: always true.
    /// </summary>
    internal static async Task<bool> AcquireLockAsync(QdSqlSession db, string key, bool wait)
    {
        switch (db.Dialect)
        {
            case QdSqlDialects.Postgres:
                {
                    var rows = await db.QueryAsync($"SELECT {(wait ? "pg_advisory_lock" : "pg_try_advisory_lock")}(hashtext(?))::text AS ok", key);
                    return wait || rows[0]["ok"] as string == "true";
                }
            case QdSqlDialects.MySql:
                {
                    var rows = await db.QueryAsync("SELECT GET_LOCK(?, ?) AS ok", key, wait ? -1 : 0);
                    return Convert.ToInt64(rows[0]["ok"] ?? 0L) == 1;
                }
            case QdSqlDialects.SqlServer:
                {
                    var rows = await db.QueryAsync(
                        "DECLARE @r int; EXEC @r = sp_getapplock @Resource = ?, @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = ?; SELECT @r AS ok",
                        key, wait ? -1 : 0);
                    return Convert.ToInt64(rows[0]["ok"] ?? -1L) >= 0;
                }
            default:
                return true;
        }
    }

    /// <summary>Releases the lock <see cref="AcquireLockAsync"/> took.</summary>
    internal static Task ReleaseLockAsync(QdSqlSession db, string key) => db.Dialect switch
    {
        QdSqlDialects.Postgres => db.QueryAsync("SELECT pg_advisory_unlock(hashtext(?))::text AS ok", key),
        QdSqlDialects.MySql => db.QueryAsync("SELECT RELEASE_LOCK(?) AS ok", key),
        QdSqlDialects.SqlServer => db.ExecuteAsync("EXEC sp_releaseapplock @Resource = ?, @LockOwner = 'Session'", key),
        _ => Task.CompletedTask,
    };
}
