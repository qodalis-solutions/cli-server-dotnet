using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using MySqlConnector;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mysql;

/// <summary>
/// Data explorer provider for MySQL databases using MySqlConnector: queries, scripts, the object tree (describe, browse, count),
/// the query plan and streamed exports. Every name that reaches SQL is quoted here and every value is a parameter. A read stops
/// after <c>MaxRows + 1</c> rows and the running statement is stopped on the database (<c>KILL QUERY</c>, which MySqlConnector
/// sends when the token fires); the source's timeout is also set as the database's own time limit.
/// </summary>
public class MysqlDataExplorerProvider : IDataExplorerProvider
{
    /// <summary>Rows handed over per chunk of an export.</summary>
    public const int ExportChunkRows = 500;

    /// <summary>A table with at least this many estimated rows is not counted for a browse page: the estimate is its total.</summary>
    private const int EstimateFromRows = 10_000;

    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="MysqlDataExplorerProvider"/> class.
    /// </summary>
    /// <param name="connectionString">The MySQL connection string.</param>
    public MysqlDataExplorerProvider(string connectionString)
    {
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    public DataExplorerCapabilityHints? Capabilities => new()
    {
        Browse = DataExplorerBrowseMode.Page,
        BrowseSort = true,
        // a running statement is stopped on the database: MySqlConnector sends KILL QUERY when the token fires
        Cancel = DataExplorerCancelMode.Database,
        Parameters = true,
    };

    /// <inheritdoc />
    /// <remarks>MySQL quotes names in backticks (double quotes are strings without <c>ANSI_QUOTES</c>).</remarks>
    public string QuoteName(string name) => MysqlCatalog.QuoteIdent(name);

    // ── Raw sets and values ─────────────────────────────────────────

    /// <summary>The rows one statement answered, before the server's caps and column rules.</summary>
    private sealed class RawSet
    {
        public List<string> Columns { get; init; } = [];
        public List<string?> ColumnTypes { get; init; } = [];
        public List<object> Rows { get; init; } = [];
        public long? AffectedRows { get; init; }
    }

    /// <summary>A statement with its values bound as <c>?</c>.</summary>
    private sealed record Prepared(string Text, IReadOnlyList<object?> Values);

    private static Prepared Prepare(string query, Dictionary<string, object> parameters, IEnumerable<string>? declared = null)
    {
        var given = (IReadOnlyDictionary<string, object?>)parameters;
        if (!DataExplorerParameterBinder.HasParameters(given)) return new Prepared(query, []);
        var bound = DataExplorerParameterBinder.Bind(query, given, SqlParameterStyle.Question, declared);
        return new Prepared(bound.Sql, bound.Values);
    }

    private static bool IsReadOnly(DataExplorerProviderOptions options) => options.ReadOnly;

    /// <summary>The database-side timeout: the source's timeout when it has one.</summary>
    private static int? TimeoutOf(DataExplorerProviderOptions options) => options.Timeout > 0 ? options.Timeout : null;

    /// <summary>Rows to read for a request: one past the cap, so the server can tell the result was cut; 0 means no cap.</summary>
    private static long LimitOf(DataExplorerExecutionContext context) => context.MaxRows > 0 ? (long)context.MaxRows + 1 : 0;

    /// <summary>MySQL's name for a result column's type (lower case, <c>bigint unsigned</c> for an unsigned one).</summary>
    internal static string? TypeNameOf(string? driverName, Type? fieldType = null)
    {
        if (string.IsNullOrEmpty(driverName)) return null;
        var name = driverName.ToLowerInvariant();
        // The driver names the type without its flag: an unsigned integer is the one whose .NET type is unsigned
        return name is "tinyint" or "smallint" or "mediumint" or "int" or "bigint" && fieldType != null && (fieldType == typeof(byte) || fieldType == typeof(ushort) || fieldType == typeof(uint) || fieldType == typeof(ulong))
            ? name + " unsigned"
            : name;
    }

    /// <summary>
    /// A value as the server's normalisation expects it: <c>DATE</c> as <see cref="DateOnly"/> (the text <c>2026-01-02</c>, never
    /// shifted by a time zone), <c>JSON</c> parsed, a <c>DECIMAL</c> beyond a decimal's range as its exact text, and anything JSON
    /// cannot carry as its text.
    /// </summary>
    internal static object? ReadValue(MySqlDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        switch (reader.GetDataTypeName(ordinal).ToUpperInvariant())
        {
            case "DATE":
                return reader.GetFieldValue<DateOnly>(ordinal);
            case "TIME":
                return TimeText(reader.GetTimeSpan(ordinal));
            case "JSON":
                return ParseJson(reader.GetString(ordinal));
            case "DECIMAL":
            case "NEWDECIMAL":
                try
                {
                    return reader.GetDecimal(ordinal);
                }
                catch (OverflowException)
                {
                    return reader.GetMySqlDecimal(ordinal).ToString();
                }
        }
        return Plain(reader.GetValue(ordinal));
    }

    /// <summary>A <c>TIME</c> as MySQL writes it: <c>HH:MM:SS</c> with the hours beyond 24 a <c>TIME</c> can hold (<c>838:59:59</c>), a sign when negative, a fraction when it has one.</summary>
    internal static string TimeText(TimeSpan value)
    {
        var magnitude = value.Duration();
        var hours = (long)magnitude.TotalHours;
        var text = $"{(value < TimeSpan.Zero ? "-" : string.Empty)}{hours:00}:{magnitude.Minutes:00}:{magnitude.Seconds:00}";
        var micro = magnitude.Ticks % TimeSpan.TicksPerSecond / 10;
        return micro == 0 ? text : text + "." + micro.ToString("000000", CultureInfo.InvariantCulture).TrimEnd('0');
    }

    private static object? ParseJson(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException)
        {
            return text;
        }
    }

    /// <summary>A driver value JSON can carry; anything else is its text.</summary>
    internal static object? Plain(object? value)
    {
        switch (value)
        {
            case null or DBNull:
                return null;
            case string or bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal
                or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid or byte[] or JsonElement:
                return value;
            case MySqlDateTime date:
                return date.IsValidDateTime ? date.GetDateTime() : date.ToString();
            case MySqlDecimal number:
                return number.ToString();
            default:
                return value.ToString();
        }
    }

    // ── Connection ──────────────────────────────────────────────────

    /// <summary>
    /// A connection of its own, never pooled (a pooled connection keeps this provider's session settings, and a late
    /// <c>KILL QUERY</c> must not reach another request's statement). <c>TINYINT(1)</c> stays a number, as in the Node server, and
    /// the data explorer's own timeout governs (the driver's 30 s command timeout would cut a longer one short).
    /// </summary>
    private async Task<MySqlConnection> OpenAsync(DataExplorerProviderOptions options, int? timeoutMs, CancellationToken cancellationToken)
    {
        var builder = new MySqlConnectionStringBuilder(_connectionString) { Pooling = false, TreatTinyAsBoolean = false, DefaultCommandTimeout = 0 };
        var connection = new MySqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            // so a `timestamp` column reads the same whatever the server's time zone
            await ExecAsync(connection, "SET time_zone = '+00:00'", cancellationToken);
            if (timeoutMs != null) await SetTimeLimitAsync(connection, timeoutMs.Value, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>The database's own time limit of a statement: MySQL <c>MAX_EXECUTION_TIME</c> (selects), MariaDB <c>max_statement_time</c>.</summary>
    private static async Task SetTimeLimitAsync(MySqlConnection connection, int timeoutMs, CancellationToken cancellationToken)
    {
        var ms = Math.Max(1, timeoutMs);
        try
        {
            await using var command = new MySqlCommand("SET SESSION MAX_EXECUTION_TIME = @ms", connection);
            command.Parameters.AddWithValue("@ms", ms);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (MySqlException)
        {
            try
            {
                await using var command = new MySqlCommand("SET SESSION max_statement_time = @s", connection);
                command.Parameters.AddWithValue("@s", ms / 1000.0);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
            catch (MySqlException)
            {
                // The server has neither: the request's own timeout still stops the wait
            }
        }
    }

    private static async Task ExecAsync(MySqlConnection connection, string text, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(text, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>A read-only transaction that is always rolled back.</summary>
    private static async Task<T> InReadOnlyAsync<T>(MySqlConnection connection, Func<Task<T>> run, CancellationToken cancellationToken)
    {
        // The session itself is read-only first: a DDL statement ends a transaction by an implicit commit, and the one after it would
        // run outside the read-only transaction (the connection is not pooled, so nothing outlives this call)
        await ExecAsync(connection, "SET SESSION TRANSACTION READ ONLY", cancellationToken);
        await ExecAsync(connection, "START TRANSACTION READ ONLY", cancellationToken);
        try
        {
            return await run();
        }
        finally
        {
            try
            {
                await ExecAsync(connection, "ROLLBACK", CancellationToken.None);
            }
            catch (Exception)
            {
                // The connection is closed right after; the server rolls back an open transaction itself
            }
        }
    }

    /// <summary>One transaction of a writable source: committed when <paramref name="run"/> succeeds, rolled back when it fails.</summary>
    private static async Task<T> InWritableAsync<T>(MySqlConnection connection, Func<Task<T>> run, CancellationToken cancellationToken)
    {
        await ExecAsync(connection, "START TRANSACTION", cancellationToken);
        try
        {
            var result = await run();
            await ExecAsync(connection, "COMMIT", cancellationToken);
            return result;
        }
        catch
        {
            try
            {
                await ExecAsync(connection, "ROLLBACK", CancellationToken.None);
            }
            catch (Exception)
            {
                // The connection is closed right after
            }
            throw;
        }
    }

    /// <summary>
    /// What a failure means: the cancellation a token that fired caused, a <c>timeout</c> when the database's own time limit ended
    /// the statement first (MySQL error 3024, MariaDB 1969; it is set to the source's timeout, so it can win the race with the
    /// server's timer), else the error.
    /// </summary>
    internal static Exception Translate(Exception error, CancellationToken cancellationToken, DataExplorerProviderOptions options) =>
        cancellationToken.IsCancellationRequested ? new OperationCanceledException(cancellationToken)
        : error is MySqlException { Number: 3024 or 1969 } ? new DataExplorerException($"Query timed out after {options.Timeout}ms", DataExplorerErrorCodes.Timeout)
        : error;

    private static async Task<T> GuardedAsync<T>(DataExplorerProviderOptions options, CancellationToken cancellationToken, Func<Task<T>> run)
    {
        try
        {
            return await run();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or DataExplorerException) && Translate(ex, cancellationToken, options) != ex)
        {
            throw Translate(ex, cancellationToken, options);
        }
    }

    // ── Reading a statement ─────────────────────────────────────────

    private static MySqlCommand CommandOf(MySqlConnection connection, Prepared statement)
    {
        var command = new MySqlCommand(statement.Text, connection);
        foreach (var value in statement.Values) command.Parameters.Add(new MySqlParameter { Value = value ?? DBNull.Value });
        return command;
    }

    /// <summary>
    /// Reads one statement, prepared on the server (so only one statement can run, whatever the text holds). The read stops after
    /// <paramref name="limit"/> rows (0: no limit): the statement is then stopped on the database, so a table of millions of rows is
    /// never sent whole. <paramref name="onChunk"/> receives the rows in chunks of <see cref="ExportChunkRows"/>, the read waiting for it.
    /// </summary>
    private static async Task<RawSet> ReadAsync(MySqlConnection connection, Prepared statement, long limit, Func<List<string>, List<object>, Task>? onChunk, CancellationToken cancellationToken)
    {
        await using var command = CommandOf(connection, statement);
        await command.PrepareAsync(cancellationToken);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (reader.FieldCount == 0)
        {
            while (await reader.NextResultAsync(cancellationToken)) { }
            return new RawSet { AffectedRows = Math.Max(reader.RecordsAffected, 0) };
        }
        var columns = new List<string>(reader.FieldCount);
        var types = new List<string?>(reader.FieldCount);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(reader.GetName(i));
            types.Add(TypeNameOf(reader.GetDataTypeName(i), reader.GetFieldType(i)));
        }
        var rows = new List<object>();
        long seen = 0;
        var capped = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = ReadValue(reader, i);
            rows.Add(row!);
            seen++;
            if (limit > 0 && seen >= limit)
            {
                capped = true;
                break;
            }
            if (onChunk != null && rows.Count >= ExportChunkRows)
            {
                var chunk = rows;
                rows = [];
                await onChunk(columns, chunk);
            }
        }
        if (capped) await StopAsync(command, reader);
        if (onChunk != null && rows.Count > 0)
        {
            var rest = rows;
            rows = [];
            await onChunk(columns, rest);
        }
        return new RawSet { Columns = columns, ColumnTypes = types, Rows = rows };
    }

    /// <summary>Stops the statement that is still sending rows (<c>KILL QUERY</c>), so the rest is never sent; the reader is then drained.</summary>
    private static async Task StopAsync(MySqlCommand command, MySqlDataReader reader)
    {
        try
        {
            command.Cancel();
        }
        catch (Exception)
        {
            // Best effort: the time limit still ends the work
        }
        try
        {
            while (await reader.NextResultAsync()) { }
        }
        catch (MySqlException)
        {
            // "Query execution was interrupted": the answer of the statement that was stopped
        }
    }

    private static DataExplorerResultSet SetOf(RawSet raw, long startedMs, string? statement = null) => new()
    {
        Columns = raw.Columns,
        ColumnTypes = raw.ColumnTypes,
        Rows = raw.Rows,
        RowCount = raw.Rows.Count,
        Truncated = false,
        AffectedRows = raw.AffectedRows,
        Statement = statement,
        ExecutionTime = Math.Max(0, Environment.TickCount64 - startedMs),
    };

    // ── Execute ─────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var statement = Prepare(context.Query, context.Parameters);
        var readOnly = IsReadOnly(context.Options);
        var limit = LimitOf(context);
        RawSet set;
        try
        {
            await using var connection = await OpenAsync(context.Options, TimeoutOf(context.Options), cancellationToken);
            set = readOnly
                ? await InReadOnlyAsync(connection, () => ReadAsync(connection, statement, limit, null, cancellationToken), cancellationToken)
                : await ReadAsync(connection, statement, limit, null, cancellationToken);
        }
        catch (Exception ex) when (ex is not DataExplorerException && Translate(ex, cancellationToken, context.Options) != ex)
        {
            throw Translate(ex, cancellationToken, context.Options);
        }
        return new DataExplorerResult
        {
            Success = true,
            Source = context.Options.Name,
            Language = context.Options.Language,
            DefaultOutputFormat = context.Options.DefaultOutputFormat,
            ExecutionTime = started.ElapsedMilliseconds,
            Columns = set.Columns,
            ColumnTypes = set.ColumnTypes,
            Rows = set.Rows,
            RowCount = set.Rows.Count,
            AffectedRows = set.AffectedRows,
        };
    }

    /// <summary>
    /// Runs the statements in order on one connection inside one transaction: rolled back at the end for a read-only source,
    /// committed for a writable one unless a statement failed. A failing statement throws a <see cref="DataExplorerBatchException"/>
    /// with the sets that completed.
    /// </summary>
    public async Task<List<DataExplorerResultSet>?> ExecuteBatchAsync(DataExplorerExecutionContext context, IReadOnlyList<string> statements, CancellationToken cancellationToken = default)
    {
        // A missing parameter fails before anything connects
        // A name another statement of the script declares is the script's own variable, not a parameter
        var scriptDeclared = DataExplorerParameterBinder.DeclaredNames(context.Query, SqlParameterStyle.Question);
        var prepared = statements.Select(text => Prepare(text, context.Parameters, scriptDeclared)).ToList();
        var results = new List<DataExplorerResultSet>();
        var readOnly = IsReadOnly(context.Options);
        var limit = LimitOf(context);
        try
        {
            await using var connection = await OpenAsync(context.Options, TimeoutOf(context.Options), cancellationToken);
            async Task<bool> Run()
            {
                for (var i = 0; i < prepared.Count; i++)
                {
                    var started = Environment.TickCount64;
                    try
                    {
                        results.Add(SetOf(await ReadAsync(connection, prepared[i], limit, null, cancellationToken), started, statements[i]));
                    }
                    catch (Exception ex)
                    {
                        if (Translate(ex, cancellationToken, context.Options) is var mapped && mapped != ex) throw mapped;
                        throw new DataExplorerBatchException($"Statement {i + 1} failed: {ex.Message}", results, ex);
                    }
                }
                return true;
            }
            await (readOnly ? InReadOnlyAsync(connection, Run, cancellationToken) : InWritableAsync(connection, Run, cancellationToken));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or DataExplorerBatchException or DataExplorerException) && Translate(ex, cancellationToken, context.Options) != ex)
        {
            throw Translate(ex, cancellationToken, context.Options);
        }
        return results;
    }

    /// <summary>Streams the rows of a query in chunks of 500, one chunk at a time, waiting for the receiver.</summary>
    public async Task<bool> ExportRowsAsync(DataExplorerExecutionContext context, Func<List<string>?, List<object>, Task> onRows, CancellationToken cancellationToken = default)
    {
        var statement = Prepare(context.Query, context.Parameters);
        var readOnly = IsReadOnly(context.Options);
        var limit = LimitOf(context);
        try
        {
            await using var connection = await OpenAsync(context.Options, TimeoutOf(context.Options), cancellationToken);
            async Task<bool> Run()
            {
                var raw = await ReadAsync(connection, statement, limit, (columns, rows) => onRows(columns, rows), cancellationToken);
                if (raw.Columns.Count == 0) throw new InvalidOperationException("Only a query that returns rows can be exported");
                return true;
            }
            await (readOnly ? InReadOnlyAsync(connection, Run, cancellationToken) : InWritableAsync(connection, Run, cancellationToken));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or DataExplorerException) && Translate(ex, cancellationToken, context.Options) != ex)
        {
            throw Translate(ex, cancellationToken, context.Options);
        }
        return true;
    }

    // ── Catalog ─────────────────────────────────────────────────────

    /// <summary>The catalog rows of a query (by column name), with the table name as a bound parameter.</summary>
    private static async Task<List<CatalogRow>> CatalogAsync(MySqlConnection connection, string text, CancellationToken cancellationToken, string? name = null)
    {
        await using var command = new MySqlCommand(text, connection);
        if (name != null) command.Parameters.AddWithValue("@name", name);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<CatalogRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new CatalogRow();
            for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : Plain(reader.GetValue(i));
            rows.Add(row);
        }
        return rows;
    }

    /// <inheritdoc />
    public async Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(options, null, cancellationToken);
        var rows = await CatalogAsync(connection, MysqlCatalog.SchemaSql, cancellationToken);
        return new DataExplorerSchemaResult { Source = options.Name, Tables = MysqlCatalog.SchemaTablesOf(rows) };
    }

    /// <inheritdoc />
    public async Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(context.Options, TimeoutOf(context.Options), cancellationToken);
        return await GuardedAsync(context.Options, cancellationToken, () => InReadOnlyAsync(connection, async () =>
        {
            var properties = (await CatalogAsync(connection, MysqlCatalog.PropertiesSql, cancellationToken, obj.Name)).FirstOrDefault()
                ?? throw new InvalidOperationException($"Unknown object: {obj.Name}");
            var columns = await CatalogAsync(connection, MysqlCatalog.ColumnsSql, cancellationToken, obj.Name);
            var foreignKeys = await CatalogAsync(connection, MysqlCatalog.ForeignKeysSql, cancellationToken, obj.Name);
            var indexes = await CatalogAsync(connection, MysqlCatalog.IndexesSql, cancellationToken, obj.Name);
            var isView = properties.Text("table_type")?.Contains("VIEW", StringComparison.Ordinal) == true;
            var definition = isView ? (await CatalogAsync(connection, MysqlCatalog.ViewSql, cancellationToken, obj.Name)).FirstOrDefault()?.Text("definition") : null;
            return MysqlCatalog.DescribeParts(columns, foreignKeys, indexes, properties, definition);
        }, cancellationToken));
    }

    /// <summary>The relations: one catalog query for the tables and columns, one for the indexes, one for the foreign keys (of the current database).</summary>
    public async Task<DataExplorerRelationsResult?> ListRelationsAsync(DataExplorerRelationsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(context.Options, TimeoutOf(context.Options), cancellationToken);
        return await GuardedAsync(context.Options, cancellationToken, () => InReadOnlyAsync(connection, async () =>
        {
            var columns = await CatalogAsync(connection, MysqlRelations.ColumnsSql, cancellationToken);
            var keys = await CatalogAsync(connection, MysqlRelations.KeysSql, cancellationToken);
            var foreignKeys = await CatalogAsync(connection, MysqlRelations.ForeignKeysSql, cancellationToken);
            return MysqlRelations.RelationsOf(columns, keys, foreignKeys);
        }, cancellationToken));
    }

    /// <summary>The first column of every row of a statement as text (<c>SHOW GRANTS</c> names its column after the account).</summary>
    private static async Task<List<string>> FirstColumnAsync(MySqlConnection connection, string text, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand(text, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var lines = new List<string>();
        while (await reader.ReadAsync(cancellationToken)) lines.Add(Convert.ToString(Plain(reader.GetValue(0)), System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
        return lines;
    }

    /// <summary>
    /// The account: <c>CURRENT_USER()</c> and <c>SHOW GRANTS</c> parsed into per-object privileges. When the account holds roles
    /// (MySQL 8) the grants are read again <c>USING</c> them, so the roles' privileges count. A grant statement that fails
    /// becomes <c>unknown</c> and a note.
    /// </summary>
    public async Task<DataExplorerAccessResult?> DescribeAccessAsync(DataExplorerAccessRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var objects = await request.Objects();
        var notes = new List<string>();
        await using var connection = await OpenAsync(context.Options, TimeoutOf(context.Options), cancellationToken);
        var identity = (await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the account", cancellationToken, () => GuardedAsync(context.Options, cancellationToken, () => CatalogAsync(connection, MysqlRelations.AccessIdentitySql, cancellationToken))))?.FirstOrDefault();
        var lines = await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the grants", cancellationToken, () => GuardedAsync(context.Options, cancellationToken, () => FirstColumnAsync(connection, MysqlRelations.AccessGrantsSql, cancellationToken)));
        var roles = (lines ?? []).SelectMany(MysqlRelations.RolesOfGrant).ToList();
        if (lines != null && roles.Count > 0)
        {
            var using_ = await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the grants of the roles", cancellationToken, () => GuardedAsync(context.Options, cancellationToken, () => FirstColumnAsync(connection, MysqlRelations.GrantsUsingSql(roles.Select(r => r.Quoted)), cancellationToken)));
            if (using_ != null) lines = using_;
        }
        var product = System.Text.RegularExpressions.Regex.IsMatch(identity?.Text("version") ?? string.Empty, "mariadb", System.Text.RegularExpressions.RegexOptions.IgnoreCase) ? "MariaDB" : "MySQL";
        return MysqlRelations.AccessOf(identity, lines, roles.Select(r => r.Label).ToList(), objects, notes, product);
    }

    /// <inheritdoc />
    public async Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var started = Environment.TickCount64;
        var size = Math.Max(1, request.Size ?? 50);
        var page = Math.Max(1, request.Page ?? 1);
        await using var connection = await OpenAsync(context.Options, TimeoutOf(context.Options), cancellationToken);
        return await GuardedAsync(context.Options, cancellationToken, () => InReadOnlyAsync(connection, async () =>
        {
            var columns = await CatalogAsync(connection, MysqlCatalog.BrowseColumnsSql, cancellationToken, obj.Name);
            if (columns.Count == 0) throw new InvalidOperationException($"Unknown object: {obj.Name}");
            var known = columns.Select(c => c.Text("name")!).ToHashSet(StringComparer.Ordinal);
            foreach (var field in fields ?? []) if (!known.Contains(field)) throw new InvalidOperationException($"Unknown column: {field}");
            if (request.Sort != null && !known.Contains(request.Sort.Field)) throw new InvalidOperationException($"Cannot sort by {request.Sort.Field}: not a column of {obj.Name}");
            var key = columns.Where(c => c.Number("pk_position") > 0).OrderBy(c => c.Number("pk_position")).Select(c => c.Text("name")!).ToList();
            var order = new List<string>();
            if (request.Sort != null) order.Add($"{MysqlCatalog.QuoteIdent(request.Sort.Field)} {(request.Sort.Descending == true ? "DESC" : "ASC")}");
            foreach (var name in key) if (name != request.Sort?.Field) order.Add($"{MysqlCatalog.QuoteIdent(name)} ASC");
            if (order.Count == 0) order.Add($"{MysqlCatalog.QuoteIdent(columns[0].Text("name")!)} ASC");
            var select = fields is { Count: > 0 } ? string.Join(", ", fields.Select(MysqlCatalog.QuoteIdent)) : "*";
            // not a prepared statement: a number as LIMIT or OFFSET is bound client-side, which every server version accepts
            var text = $"SELECT {select} FROM {MysqlCatalog.QuoteIdent(obj.Name)} ORDER BY {string.Join(", ", order)} LIMIT @size OFFSET @offset";
            RawSet raw;
            await using (var command = new MySqlCommand(text, connection))
            {
                command.Parameters.AddWithValue("@size", (long)size);
                command.Parameters.AddWithValue("@offset", (long)(page - 1) * size);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                var names = new List<string>();
                var types = new List<string?>();
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    names.Add(reader.GetName(i));
                    types.Add(TypeNameOf(reader.GetDataTypeName(i), reader.GetFieldType(i)));
                }
                var rows = new List<object>();
                while (await reader.ReadAsync(cancellationToken))
                {
                    var row = new object?[reader.FieldCount];
                    for (var i = 0; i < row.Length; i++) row[i] = ReadValue(reader, i);
                    rows.Add(row!);
                }
                raw = new RawSet { Columns = names, ColumnTypes = types, Rows = rows };
            }
            var total = await TotalOfAsync(connection, obj.Name, cancellationToken);
            var set = SetOf(raw, started);
            return new DataExplorerBrowseResult
            {
                Columns = set.Columns,
                ColumnTypes = set.ColumnTypes,
                Rows = set.Rows,
                RowCount = set.RowCount,
                Truncated = false,
                ExecutionTime = set.ExecutionTime,
                Page = page,
                Size = size,
                Total = total,
            };
        }, cancellationToken));
    }

    /// <inheritdoc />
    public async Task<DataExplorerObjectCount?> CountObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var timeout = TimeoutOf(context.Options);
        // The count gets half the time, so a table too big to count can still answer with the engine's estimate
        int? countTimeout = timeout == null ? null : Math.Max(1, timeout.Value / 2);
        try
        {
            await using var connection = await OpenAsync(context.Options, countTimeout, cancellationToken);
            return await InReadOnlyAsync(connection, async () =>
            {
                if ((await CatalogAsync(connection, MysqlCatalog.EstimateSql, cancellationToken, obj.Name)).Count == 0) throw new InvalidOperationException($"Unknown object: {obj.Name}");
                return new DataExplorerObjectCount(await CountRowsAsync(connection, obj.Name, cancellationToken), false);
            }, cancellationToken);
        }
        catch (MySqlException ex) when (ex.Number is 3024 or 1969 && !cancellationToken.IsCancellationRequested)
        {
            await using var connection = await OpenAsync(context.Options, null, cancellationToken);
            var estimate = await EstimateOfAsync(connection, obj.Name, cancellationToken);
            if (estimate == null) throw;
            return new DataExplorerObjectCount(estimate.Value, true);
        }
    }

    private static async Task<long> CountRowsAsync(MySqlConnection connection, string name, CancellationToken cancellationToken)
    {
        await using var command = new MySqlCommand($"SELECT COUNT(*) AS n FROM {MysqlCatalog.QuoteIdent(name)}", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>The engine's row estimate (a view has none), or <c>null</c>.</summary>
    private static async Task<long?> EstimateOfAsync(MySqlConnection connection, string name, CancellationToken cancellationToken)
    {
        var estimate = (await CatalogAsync(connection, MysqlCatalog.EstimateSql, cancellationToken, name)).FirstOrDefault()?.Number("table_rows");
        return estimate is >= 0 ? (long)Math.Round(estimate.Value, MidpointRounding.AwayFromZero) : null;
    }

    /// <summary>The total of a browsed object: the engine's estimate for a big table, an exact count for a small one.</summary>
    private static async Task<long> TotalOfAsync(MySqlConnection connection, string name, CancellationToken cancellationToken)
    {
        var estimate = await EstimateOfAsync(connection, name, cancellationToken);
        if (estimate is >= EstimateFromRows) return estimate.Value;
        return await CountRowsAsync(connection, name, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var statement = Prepare(context.Query, context.Parameters);
        await using var connection = await OpenAsync(context.Options, TimeoutOf(context.Options), cancellationToken);
        // The plan is only asked for (no ANALYZE), and the statement is never executed; the transaction is read-only anyway
        var answer = await GuardedAsync(context.Options, cancellationToken, () => InReadOnlyAsync(connection, async () =>
        {
            await using var command = CommandOf(connection, new Prepared($"EXPLAIN FORMAT=JSON {statement.Text}", statement.Values));
            await command.PrepareAsync(cancellationToken);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? reader.GetString(0) : null;
        }, cancellationToken));
        var plan = answer == null ? null : MysqlPlan.TreeOf(answer);
        object? parsed = answer;
        if (answer != null)
        {
            try { parsed = JsonSerializer.Deserialize<JsonElement>(answer); } catch (JsonException) { }
        }
        if (plan != null) return new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Tree, Plan = plan, Raw = parsed };
        string text;
        try
        {
            text = answer == null ? "null" : JsonSerializer.Serialize(JsonSerializer.Deserialize<JsonElement>(answer), new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            text = answer ?? "null";
        }
        return new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Text, Text = text, Raw = parsed };
    }
}
