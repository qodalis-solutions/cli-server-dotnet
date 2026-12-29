using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Sql;

/// <summary>
/// Data explorer provider for SQLite databases using Microsoft.Data.Sqlite: queries, scripts, the object tree
/// (describe, browse, count), the query plan and streamed exports. Every name that reaches SQL is quoted here and every
/// value is bound; a running query is stopped on the database with <c>sqlite3_interrupt</c> when its token is cancelled.
/// </summary>
public class SqlDataExplorerProvider : IDataExplorerProvider
{
    /// <summary>Rows handed over per chunk of an export.</summary>
    public const int ExportChunkRows = 500;

    /// <summary>An object whose row count is read for <c>describe</c> is skipped when it holds more rows than this.</summary>
    private const int DescribeCountLimit = 1_000_000;

    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="SqlDataExplorerProvider"/> class.
    /// </summary>
    /// <param name="connectionString">The SQLite connection string.</param>
    public SqlDataExplorerProvider(string connectionString)
    {
        // Its own connections, never pooled: the host's code may use the same connection string, and a pooled
        // connection would hand this provider's PRAGMA query_only to the host's writes.
        _connectionString = new SqliteConnectionStringBuilder(connectionString) { Pooling = false }.ToString();
    }

    /// <inheritdoc />
    public DataExplorerCapabilityHints? Capabilities => new()
    {
        Browse = DataExplorerBrowseMode.Page,
        BrowseSort = true,
        // sqlite3_interrupt stops the statement on the database
        Cancel = DataExplorerCancelMode.Database,
        Parameters = true,
    };

    /// <summary>Quotes an identifier for SQLite: double quotes, an embedded double quote doubled. Every name goes through it.</summary>
    public static string QuoteIdent(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    /// <inheritdoc />
    public string QuoteName(string name) => QuoteIdent(name);

    // ── Connection ──────────────────────────────────────────────────

    /// <summary>
    /// The connection string of a read-only run: the file is opened read-only (as the Node provider does), so SQLite refuses
    /// a write even if every other check were bypassed. A string that sets its own <c>Mode</c>, or names an in-memory
    /// database (which has no file to open read-only), is kept as it is.
    /// </summary>
    internal static string ReadOnlyConnectionString(string connectionString)
    {
        var builder = new SqliteConnectionStringBuilder(connectionString);
        var source = builder.DataSource ?? string.Empty;
        var userSetMode = connectionString.Contains("Mode=", StringComparison.OrdinalIgnoreCase);
        if (userSetMode || source.Length == 0 || source.Contains(":memory:", StringComparison.OrdinalIgnoreCase) || builder.Mode == SqliteOpenMode.Memory) return connectionString;
        builder.Mode = SqliteOpenMode.ReadOnly;
        return builder.ToString();
    }

    /// <summary>Opens a connection of its own; <c>query_only</c> is on for a read-only run. The caller disposes it.</summary>
    private async Task<SqliteConnection> OpenAsync(bool readOnly, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(readOnly ? ReadOnlyConnectionString(_connectionString) : _connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var queryOnly = connection.CreateCommand();
            // Read-only sources (the default): SQLite refuses every write on this connection, which is never pooled.
            queryOnly.CommandText = readOnly ? "PRAGMA query_only = ON" : "PRAGMA query_only = OFF";
            await queryOnly.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Stops the running statement on the database when the token fires (SQLite cannot be interrupted any other way).</summary>
    private static CancellationTokenRegistration InterruptOnCancel(SqliteConnection connection, CancellationToken cancellationToken) =>
        cancellationToken.Register(() =>
        {
            try
            {
                if (connection.Handle is { } handle && !handle.IsInvalid) SQLitePCL.raw.sqlite3_interrupt(handle);
            }
            catch
            {
                // the connection is already closed
            }
        });

    /// <summary>The provider's failures when its token fired: an interrupted statement is a cancellation, not a database error.</summary>
    private static Exception CancelledOr(Exception error, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested ? new OperationCanceledException(cancellationToken) : error;

    // ── Parameters ──────────────────────────────────────────────────

    /// <summary>
    /// Sets the text of a command and binds <c>@name</c> parameters: an array expands to a list (<c>@ids_0, @ids_1, ...</c>), a
    /// missing name fails with <c>missing_parameter</c> (<c>:name</c> and <c>$name</c> keep working: their values are added
    /// as given); a query without parameters runs as written.
    /// </summary>
    private static void Prepare(SqliteCommand command, string text, Dictionary<string, object> parameters)
    {
        command.CommandText = text;
        var given = (IReadOnlyDictionary<string, object?>)parameters;
        if (!DataExplorerParameterBinder.HasParameters(given)) return;
        var bound = DataExplorerParameterBinder.Bind(text, given, SqlParameterStyle.Named);
        command.CommandText = bound.Sql;
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in parameters)
        {
            if (DataExplorerParameterBinder.Normalize(value) is not List<object?>) values[name] = value;
        }
        foreach (var (name, value) in bound.NamedValues) values[name] = value;
        foreach (var (name, value) in values)
        {
            command.Parameters.AddWithValue($"@{name}", ToSqliteValue(value));
        }
        foreach (var (name, value) in parameters)
        {
            if (DataExplorerParameterBinder.Normalize(value) is List<object?>) continue;
            command.Parameters.AddWithValue($":{name}", ToSqliteValue(value));
            command.Parameters.AddWithValue($"${name}", ToSqliteValue(value));
        }
    }

    /// <summary>SQLite binds numbers, text, blobs and null: dates as ISO 8601 text, decimals as floating point.</summary>
    private static object ToSqliteValue(object? value) => DataExplorerParameterBinder.Normalize(value) switch
    {
        null => DBNull.Value,
        DateTime date => date.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        DateTimeOffset date => date.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        decimal number => (double)number,
        var other => other,
    };

    // ── Statements ──────────────────────────────────────────────────

    /// <summary>The declared type of each result column, lower case, or <c>null</c> when it is not a plain table column.</summary>
    private static List<string?> TypesOf(SqliteDataReader reader)
    {
        var types = new List<string?>(reader.FieldCount);
        DataTable? schema = null;
        try
        {
            schema = reader.GetSchemaTable();
        }
        catch
        {
            // no column metadata in this build
        }
        for (var i = 0; i < reader.FieldCount; i++)
        {
            string? type = null;
            if (schema != null && i < schema.Rows.Count)
            {
                var row = schema.Rows[i];
                var table = schema.Columns.Contains("BaseTableName") ? row["BaseTableName"] as string : null;
                var declared = schema.Columns.Contains("DataTypeName") ? row["DataTypeName"] as string : null;
                if (!string.IsNullOrEmpty(table) && !string.IsNullOrEmpty(declared)) type = declared.ToLowerInvariant();
            }
            types.Add(type);
        }
        return types;
    }

    private static List<string> ColumnsOf(SqliteDataReader reader)
    {
        var columns = new List<string>(reader.FieldCount);
        for (var i = 0; i < reader.FieldCount; i++) columns.Add(reader.GetName(i));
        return columns;
    }

    private static object?[] ReadRow(SqliteDataReader reader)
    {
        var row = new object?[reader.FieldCount];
        for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        return row;
    }

    /// <summary>
    /// Runs one statement: a reader is read up to <paramref name="limit"/> rows (0: no limit), so a table of millions of
    /// rows is never loaded whole; rows are arrays, so two columns of one name keep both values. Anything else is run and
    /// reports the rows it changed.
    /// </summary>
    private static DataExplorerResultSet RunStatement(SqliteConnection connection, string text, Dictionary<string, object> parameters, long limit, CancellationToken cancellationToken)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var command = connection.CreateCommand();
        Prepare(command, text, parameters);
        using var reader = command.ExecuteReader();
        if (reader.FieldCount == 0)
        {
            while (reader.Read()) { }
            return new DataExplorerResultSet { Columns = [], Rows = [], RowCount = 0, AffectedRows = Math.Max(reader.RecordsAffected, 0), ExecutionTime = started.ElapsedMilliseconds };
        }
        var rows = new List<object>();
        var columns = ColumnsOf(reader);
        var types = TypesOf(reader);
        while ((limit <= 0 || rows.Count < limit) && reader.Read())
        {
            rows.Add(ReadRow(reader));
            if ((rows.Count & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
        }
        return new DataExplorerResultSet { Columns = columns, ColumnTypes = types, Rows = rows, RowCount = rows.Count, ExecutionTime = started.ElapsedMilliseconds };
    }

    private static long LimitOf(DataExplorerExecutionContext context) => context.MaxRows > 0 ? (long)context.MaxRows + 1 : 0;

    /// <inheritdoc />
    public async Task<DataExplorerResult> ExecuteAsync(
        DataExplorerExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        await using var connection = await OpenAsync(context.Options.ReadOnly, cancellationToken);
        using var interrupt = InterruptOnCancel(connection, cancellationToken);
        DataExplorerResultSet set;
        try
        {
            set = RunStatement(connection, context.Query, context.Parameters, LimitOf(context), cancellationToken);
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw CancelledOr(ex, cancellationToken);
        }
        return new DataExplorerResult
        {
            Success = true,
            Source = context.Options.Name,
            Language = context.Options.Language,
            DefaultOutputFormat = context.Options.DefaultOutputFormat,
            Columns = set.Columns,
            ColumnTypes = set.ColumnTypes,
            Rows = set.Rows,
            RowCount = set.RowCount,
            AffectedRows = set.AffectedRows,
        };
    }

    /// <summary>
    /// Runs the statements in order on one connection inside one transaction: rolled back at the end for a read-only
    /// source, committed for a writable one unless a statement failed.
    /// </summary>
    public async Task<List<DataExplorerResultSet>?> ExecuteBatchAsync(
        DataExplorerExecutionContext context,
        IReadOnlyList<string> statements,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        await using var connection = await OpenAsync(context.Options.ReadOnly, cancellationToken);
        using var interrupt = InterruptOnCancel(connection, cancellationToken);
        var results = new List<DataExplorerResultSet>();
        Exec(connection, "BEGIN");
        DataExplorerBatchException? failed = null;
        try
        {
            for (var i = 0; i < statements.Count; i++)
            {
                try
                {
                    var set = RunStatement(connection, statements[i], context.Parameters, LimitOf(context), cancellationToken);
                    set.Statement = statements[i];
                    results.Add(set);
                }
                catch (Exception ex)
                {
                    if (cancellationToken.IsCancellationRequested) throw CancelledOr(ex, cancellationToken);
                    failed = new DataExplorerBatchException($"Statement {i + 1} failed: {ex.Message}", results, ex);
                    break;
                }
            }
        }
        finally
        {
            // ROLLBACK can fail when a statement already ended the transaction; the connection closes either way
            try
            {
                Exec(connection, context.Options.ReadOnly || failed != null || cancellationToken.IsCancellationRequested ? "ROLLBACK" : "COMMIT");
            }
            catch
            {
                // the transaction is gone
            }
        }
        if (failed != null) throw failed;
        return results;
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Streams the rows of a query in chunks, one chunk at a time, waiting for the receiver.</summary>
    public async Task<bool> ExportRowsAsync(
        DataExplorerExecutionContext context,
        Func<List<string>?, List<object>, Task> onRows,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        await using var connection = await OpenAsync(context.Options.ReadOnly, cancellationToken);
        using var interrupt = InterruptOnCancel(connection, cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            Prepare(command, context.Query, context.Parameters);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (reader.FieldCount == 0) throw new InvalidOperationException("Only a query that returns rows can be exported");
            var columns = ColumnsOf(reader);
            var limit = LimitOf(context);
            var chunk = new List<object>();
            long total = 0;
            while ((limit <= 0 || total < limit) && reader.Read())
            {
                chunk.Add(ReadRow(reader));
                total++;
                if (chunk.Count >= ExportChunkRows)
                {
                    await onRows(columns, chunk);
                    chunk = [];
                    cancellationToken.ThrowIfCancellationRequested();
                }
            }
            if (chunk.Count > 0) await onRows(columns, chunk);
            return true;
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
        {
            // An interrupted statement is a cancellation, not a database error
            throw CancelledOr(ex, cancellationToken);
        }
    }

    // ── Catalog ─────────────────────────────────────────────────────

    private sealed record ColumnInfo(long Cid, string Name, string Type, long NotNull, string? Default, long Pk, long Hidden);

    private static List<object?[]> Query(SqliteConnection connection, string sql, params object?[] values)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"$p{i}", values[i] ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read()) rows.Add(ReadRow(reader));
        return rows;
    }

    private static string? Text(object? value) => value is null or DBNull ? null : Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture);

    private static long Number(object? value) => value is null or DBNull ? 0 : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The catalog row of a table or view, or an error when the database has none of that name (a name is only ever bound).</summary>
    private static (string Type, string? Sql) FindObject(SqliteConnection connection, string name)
    {
        var found = Query(connection, "SELECT type, sql FROM sqlite_master WHERE name = $p0 AND type IN ('table', 'view')", name);
        if (found.Count == 0) throw new InvalidOperationException($"Unknown object: {name}");
        return (Text(found[0][0])!, Text(found[0][1]));
    }

    private static List<ColumnInfo> ColumnsOfObject(SqliteConnection connection, string name) =>
        Query(connection, "SELECT cid, name, type, \"notnull\", dflt_value, pk, hidden FROM pragma_table_xinfo($p0) ORDER BY cid", name)
            .Select(r => new ColumnInfo(Number(r[0]), Text(r[1])!, Text(r[2]) ?? string.Empty, Number(r[3]), Text(r[4]), Number(r[5]), Number(r[6])))
            .ToList();

    /// <inheritdoc />
    public async Task<DataExplorerSchemaResult?> GetSchemaAsync(
        DataExplorerProviderOptions options,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        await using var connection = await OpenAsync(readOnly: true, cancellationToken);
        var objects = Query(connection, "SELECT name, type FROM sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' ORDER BY name");
        var tables = new List<DataExplorerSchemaTable>();
        foreach (var row in objects)
        {
            var name = Text(row[0])!;
            tables.Add(new DataExplorerSchemaTable
            {
                Name = name,
                Type = Text(row[1])!,
                Columns = ColumnsOfObject(connection, name)
                    .Where(c => c.Hidden != 1)
                    .Select(c => new DataExplorerSchemaColumn { Name = c.Name, Type = c.Type.Length == 0 ? "TEXT" : c.Type, Nullable = c.NotNull == 0, PrimaryKey = c.Pk > 0 })
                    .ToList(),
            });
        }
        return new DataExplorerSchemaResult { Source = options.Name, Tables = tables };
    }

    /// <summary>
    /// The relations: one catalog query for the tables and columns, one for the unique indexes, one for the foreign keys
    /// (table-valued pragmas joined to the catalog, nothing bound or spliced per table).
    /// </summary>
    public async Task<DataExplorerRelationsResult?> ListRelationsAsync(DataExplorerRelationsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        await using var connection = await OpenAsync(readOnly: true, cancellationToken);
        using var interrupt = InterruptOnCancel(connection, cancellationToken);
        try
        {
            var columns = Query(connection, SqlRelations.ColumnsSql)
                .Select(r => new SqliteColumnRow(Text(r[0])!, Text(r[1])!, Text(r[2]), Text(r[3]), r[4] is null or DBNull ? null : Number(r[4]), r[5] is null or DBNull ? null : Number(r[5])))
                .ToList();
            var unique = Query(connection, SqlRelations.UniqueSql).Select(r => new SqliteUniqueRow(Text(r[0])!, Text(r[1])!, Text(r[2]))).ToList();
            var foreignKeys = Query(connection, SqlRelations.ForeignKeysSql)
                .Select(r => new SqliteForeignKeyRow(Text(r[0])!, Number(r[1]), Number(r[2]), Text(r[3])!, Text(r[4])!, Text(r[5]), Text(r[6]) ?? string.Empty, Text(r[7]) ?? string.Empty))
                .ToList();
            return SqlRelations.RelationsOf(new SqliteRelationRows(columns, unique, foreignKeys));
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            throw CancelledOr(ex, cancellationToken);
        }
    }

    /// <summary>The file the connection string names, whether it is a memory database and whether the process may write to it.</summary>
    private SqliteAccessFacts ReadAccessFacts(SqliteConnection connection)
    {
        var builder = new SqliteConnectionStringBuilder(_connectionString);
        var source = builder.DataSource ?? string.Empty;
        var memory = source.Length == 0 || source == ":memory:" || builder.Mode == SqliteOpenMode.Memory;
        var exists = !memory && File.Exists(source);
        var writable = memory;
        if (exists)
        {
            try
            {
                using var handle = File.OpenHandle(source, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                writable = true;
            }
            catch (Exception)
            {
                writable = false;
            }
        }
        var version = Text(Query(connection, "SELECT sqlite_version()")[0][0]) ?? string.Empty;
        return new SqliteAccessFacts(memory ? ":memory:" : Path.GetFileName(source) is { Length: > 0 } name ? name : source, memory, exists, writable, version);
    }

    /// <summary>
    /// SQLite has no accounts: the report is about the file (see <see cref="SqlRelations.AccessOf"/>). The listed objects are
    /// asked for from the server, since the privileges are per object.
    /// </summary>
    public async Task<DataExplorerAccessResult?> DescribeAccessAsync(DataExplorerAccessRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var objects = await request.Objects();
        await using var connection = await OpenAsync(readOnly: true, cancellationToken);
        return SqlRelations.AccessOf(ReadAccessFacts(connection), objects);
    }

    private static string HiddenSuffix(long hidden) => hidden switch { 1 => " (hidden)", 2 => " (generated)", 3 => " (generated, stored)", _ => string.Empty };

    /// <inheritdoc />
    public async Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        await using var connection = await OpenAsync(readOnly: true, cancellationToken);
        using var interrupt = InterruptOnCancel(connection, cancellationToken);
        var name = obj.Name;
        var (type, createSql) = FindObject(connection, name);
        var columns = ColumnsOfObject(connection, name);
        var foreignKeys = Query(connection, "SELECT id, seq, \"table\", \"from\", \"to\" FROM pragma_foreign_key_list($p0) ORDER BY id, seq", name)
            .Select(r => (Id: Number(r[0]), Seq: Number(r[1]), Table: Text(r[2])!, From: Text(r[3])!, To: Text(r[4])))
            .ToList();

        // A foreign key written without a target column points at the parent's primary key
        var parentKeys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        List<string> ParentKey(string table)
        {
            if (!parentKeys.TryGetValue(table, out var key))
            {
                key = Query(connection, "SELECT name FROM pragma_table_info($p0) WHERE pk > 0 ORDER BY pk", table).Select(r => Text(r[0])!).ToList();
                parentKeys[table] = key;
            }
            return key;
        }
        string ReferencedField((long Id, long Seq, string Table, string From, string? To) fk) =>
            fk.To ?? (fk.Seq < ParentKey(fk.Table).Count ? ParentKey(fk.Table)[(int)fk.Seq] : string.Empty);

        var references = foreignKeys.GroupBy(fk => fk.Id).Select(group => new DataExplorerReference
        {
            Fields = group.Select(fk => fk.From).ToList(),
            Object = group.First().Table,
            ReferencedFields = group.Select(ReferencedField).ToList(),
        }).ToList();

        var indexList = Query(connection, "SELECT name, \"unique\", origin, partial FROM pragma_index_list($p0) ORDER BY seq", name)
            .Select(r => (Name: Text(r[0])!, Unique: Number(r[1]), Origin: Text(r[2]), Partial: Number(r[3])))
            .ToList();
        var indexes = indexList.Select(index => new DataExplorerIndex
        {
            Name = index.Name,
            Fields = Query(connection, "SELECT name FROM pragma_index_info($p0) ORDER BY seqno", index.Name).Select(r => Text(r[0]) ?? "<expression>").ToList(),
            Unique = index.Unique == 1,
            Primary = index.Origin == "pk",
            Type = index.Partial == 1 ? "partial" : null,
        }).ToList();
        // A table keyed by an INTEGER PRIMARY KEY has no index for its key: list the key as the table's own
        var keyColumns = columns.Where(c => c.Pk > 0).OrderBy(c => c.Pk).Select(c => c.Name).ToList();
        if (type == "table" && keyColumns.Count > 0 && !indexes.Any(i => i.Primary))
            indexes.Insert(0, new DataExplorerIndex { Name = "PRIMARY KEY", Fields = keyColumns, Unique = true, Primary = true });

        var foreignColumns = new Dictionary<string, DataExplorerFieldReference>(StringComparer.Ordinal);
        foreach (var fk in foreignKeys) foreignColumns[fk.From] = new DataExplorerFieldReference { Object = fk.Table, Field = ReferencedField(fk) };
        var uniqueColumns = indexes.Where(i => i.Unique && !i.Primary && i.Fields.Count == 1).Select(i => i.Fields[0]).ToHashSet(StringComparer.Ordinal);
        var fields = columns.Select(c =>
        {
            foreignColumns.TryGetValue(c.Name, out var foreign);
            DataExplorerFieldKey? key = c.Pk > 0 ? DataExplorerFieldKey.Primary : foreign != null ? DataExplorerFieldKey.Foreign : uniqueColumns.Contains(c.Name) ? DataExplorerFieldKey.Unique : null;
            return new DataExplorerField
            {
                Name = c.Name,
                Type = c.Type + HiddenSuffix(c.Hidden),
                Nullable = c.NotNull == 0 && c.Pk == 0,
                Key = key,
                Default = c.Default,
                References = foreign != null && c.Pk == 0 ? foreign : null,
            };
        }).ToList();

        var properties = new List<DataExplorerProperty>();
        if (type == "table")
        {
            // SQLite cannot interrupt a count cheaply, so the work is bounded by rows: a table past the limit has no `rows`
            var counted = Number(Query(connection, $"SELECT COUNT(*) AS n FROM (SELECT 1 FROM {QuoteIdent(name)} LIMIT $p0)", DescribeCountLimit + 1)[0][0]);
            if (counted <= DescribeCountLimit) properties.Add(new DataExplorerProperty { Name = "rows", Value = counted.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            try
            {
                var stat = Query(connection, "SELECT COUNT(*) AS pages, SUM(pgsize) AS size FROM dbstat WHERE name = $p0", name)[0];
                if (Number(stat[0]) > 0)
                {
                    properties.Add(new DataExplorerProperty { Name = "pages", Value = Number(stat[0]).ToString(System.Globalization.CultureInfo.InvariantCulture) });
                    properties.Add(new DataExplorerProperty { Name = "size", Value = $"{Number(stat[1])} bytes" });
                }
            }
            catch (SqliteException)
            {
                // dbstat is not compiled into every SQLite build
            }
        }
        if (createSql != null) properties.Add(new DataExplorerProperty { Name = type == "view" ? "definition" : "sql", Value = createSql });

        return new DataExplorerObjectDescription { Fields = fields, Indexes = indexes, References = references, Properties = properties };
    }

    /// <inheritdoc />
    public async Task<DataExplorerObjectCount?> CountObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        await using var connection = await OpenAsync(readOnly: true, cancellationToken);
        using var interrupt = InterruptOnCancel(connection, cancellationToken);
        try
        {
            FindObject(connection, obj.Name);
            return new DataExplorerObjectCount(Number(Query(connection, $"SELECT COUNT(*) AS n FROM {QuoteIdent(obj.Name)}")[0][0]), false);
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw CancelledOr(ex, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<DataExplorerBrowseResult?> BrowseObjectAsync(
        DataExplorerObject obj,
        DataExplorerBrowseRequest request,
        IReadOnlyList<string>? fields,
        DataExplorerOperationContext context,
        CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        var started = System.Diagnostics.Stopwatch.StartNew();
        await using var connection = await OpenAsync(readOnly: true, cancellationToken);
        using var interrupt = InterruptOnCancel(connection, cancellationToken);
        try
        {
            var name = obj.Name;
            var (type, _) = FindObject(connection, name);
            var columns = ColumnsOfObject(connection, name);
            var names = columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var field in fields ?? []) if (!names.Contains(field)) throw new InvalidOperationException($"Unknown column: {field}");
            if (request.Sort != null && !names.Contains(request.Sort.Field)) throw new InvalidOperationException($"Cannot sort by {request.Sort.Field}: not a column of {name}");

            // The key that makes a page stable: the primary key, else the rowid (a table that has one), else the first column
            var tieBreak = columns.Where(c => c.Pk > 0).OrderBy(c => c.Pk).Select(c => QuoteIdent(c.Name)).ToList();
            if (tieBreak.Count == 0 && type == "table")
            {
                try
                {
                    Query(connection, $"SELECT rowid FROM {QuoteIdent(name)} LIMIT 0");
                    tieBreak = ["rowid"];
                }
                catch (SqliteException)
                {
                    // WITHOUT ROWID (its key is the primary key, handled above)
                }
            }
            var order = new List<string>();
            if (request.Sort != null) order.Add($"{QuoteIdent(request.Sort.Field)} {(request.Sort.Descending == true ? "DESC" : "ASC")}");
            foreach (var part in tieBreak) if (request.Sort == null || part != QuoteIdent(request.Sort.Field)) order.Add(part);
            if (order.Count == 0 && columns.Count > 0) order.Add(QuoteIdent(columns[0].Name));

            var select = fields is { Count: > 0 } ? string.Join(", ", fields.Select(QuoteIdent)) : "*";
            var size = Math.Max(1, request.Size ?? 50);
            var page = Math.Max(1, request.Page ?? 1);
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {select} FROM {QuoteIdent(name)}{(order.Count > 0 ? " ORDER BY " + string.Join(", ", order) : string.Empty)} LIMIT $size OFFSET $offset";
            command.Parameters.AddWithValue("$size", size);
            command.Parameters.AddWithValue("$offset", (long)(page - 1) * size);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            var resultColumns = ColumnsOfObjectReader(reader);
            var types = TypesOf(reader);
            var rows = new List<object>();
            while (reader.Read()) rows.Add(ReadRow(reader));
            await reader.DisposeAsync();
            var total = Number(Query(connection, $"SELECT COUNT(*) AS n FROM {QuoteIdent(name)}")[0][0]);
            return new DataExplorerBrowseResult
            {
                Columns = resultColumns,
                ColumnTypes = types,
                Rows = rows,
                RowCount = rows.Count,
                Truncated = false,
                Page = page,
                Size = size,
                Total = total,
                ExecutionTime = started.ElapsedMilliseconds,
            };
        }
        catch (SqliteException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw CancelledOr(ex, cancellationToken);
        }
    }

    private static List<string> ColumnsOfObjectReader(SqliteDataReader reader) => ColumnsOf(reader);

    /// <summary>The operations <c>EXPLAIN QUERY PLAN</c> names at the start of a detail, longest first.</summary>
    private static readonly string[] PlanOperations =
    [
        "CORRELATED SCALAR SUBQUERY", "SCALAR SUBQUERY", "LEFT-MOST SUBQUERY", "MULTI-INDEX OR", "COMPOUND QUERY", "USE TEMP B-TREE",
        "LIST SUBQUERY", "RECURSIVE STEP", "BLOOM FILTER", "MATERIALIZE", "CO-ROUTINE", "UNION ALL", "INTERSECT", "EXCEPT", "SEARCH",
        "UNION", "SCAN", "MERGE", "SETUP", "RIGHT", "LEFT",
    ];

    private static DataExplorerPlanNode PlanNode(string detail)
    {
        foreach (var operation in PlanOperations)
        {
            if (detail.StartsWith(operation, StringComparison.OrdinalIgnoreCase)
                && (detail.Length == operation.Length || !(char.IsAsciiLetterOrDigit(detail[operation.Length]) || detail[operation.Length] == '_')))
            {
                var rest = detail[operation.Length..].Trim();
                return new DataExplorerPlanNode { Label = detail[..operation.Length], Detail = rest.Length > 0 ? rest : null };
            }
        }
        return new DataExplorerPlanNode { Label = detail };
    }

    /// <inheritdoc />
    public async Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        // Planning only: the statement itself never runs (and this connection cannot write)
        await using var connection = await OpenAsync(readOnly: true, cancellationToken);
        using var interrupt = InterruptOnCancel(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        Prepare(command, "EXPLAIN QUERY PLAN " + context.Query, context.Parameters);
        var rows = new List<(long Id, long Parent, long NotUsed, string Detail)>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (reader.Read()) rows.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3)));
        }
        var root = new DataExplorerPlanNode { Label = "Query plan" };
        var nodes = new Dictionary<long, DataExplorerPlanNode>();
        foreach (var row in rows) nodes[row.Id] = PlanNode(row.Detail);
        foreach (var row in rows) (nodes.TryGetValue(row.Parent, out var parent) ? parent : root).Children.Add(nodes[row.Id]);
        return new DataExplorerPlanResult
        {
            Format = DataExplorerPlanFormat.Tree,
            Plan = root,
            Raw = rows.Select(r => new Dictionary<string, object?> { ["id"] = r.Id, ["parent"] = r.Parent, ["notused"] = r.NotUsed, ["detail"] = r.Detail }).ToList(),
        };
    }
}
