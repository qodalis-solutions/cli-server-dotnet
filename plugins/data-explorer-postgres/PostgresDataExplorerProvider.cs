using System.Data.Common;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Postgres;

/// <summary>
/// Data explorer provider for PostgreSQL databases using Npgsql: queries, scripts, the object tree with schemas (describe,
/// browse, count), the query plan and streamed exports. Every name that reaches SQL is quoted here, one part at a time, and
/// every value is a parameter. A query is read through a server-side cursor, so at most <c>MaxRows + 1</c> rows leave the
/// database; a running statement is stopped on the database (Npgsql sends a cancel request when the token fires) and the
/// source's timeout is also set as the database's own <c>statement_timeout</c>.
/// </summary>
public class PostgresDataExplorerProvider : IDataExplorerProvider
{
    /// <summary>Rows handed over per chunk of an export.</summary>
    public const int ExportChunkRows = 500;

    /// <summary>The name of the server-side cursor a capped read declares.</summary>
    private const string Cursor = "qd_cursor";

    /// <summary>A table with at least this many estimated rows is not counted for a browse page: the estimate is its total.</summary>
    private const int EstimateFromRows = 10_000;

    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgresDataExplorerProvider"/> class.
    /// </summary>
    /// <param name="connectionString">The PostgreSQL connection string.</param>
    public PostgresDataExplorerProvider(string connectionString)
    {
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    public DataExplorerCapabilityHints? Capabilities => new()
    {
        Browse = DataExplorerBrowseMode.Page,
        BrowseSort = true,
        // a running statement is stopped on the database: Npgsql sends a cancel request when the token fires
        Cancel = DataExplorerCancelMode.Database,
        Parameters = true,
    };

    /// <inheritdoc />
    public string QuoteName(string name) => PostgresCatalog.QuoteIdent(name);

    // ── Raw sets ────────────────────────────────────────────────────

    /// <summary>The rows one statement answered, before the server's caps and column rules.</summary>
    private sealed class RawSet
    {
        public List<string> Columns { get; init; } = [];
        public List<string?> ColumnTypes { get; init; } = [];
        public List<object> Rows { get; init; } = [];
        public long? AffectedRows { get; init; }
    }

    /// <summary>A statement with its values bound as <c>$1</c>, <c>$2</c>...</summary>
    private sealed record Prepared(string Text, IReadOnlyList<object?> Values);

    /// <summary>Binds the request's <c>@name</c> parameters as <c>$1</c>, <c>$2</c>... (a statement without parameters runs as it is).</summary>
    private static Prepared Prepare(string query, Dictionary<string, object> parameters)
    {
        var given = (IReadOnlyDictionary<string, object?>)parameters;
        if (!DataExplorerParameterBinder.HasParameters(given)) return new Prepared(query, []);
        var bound = DataExplorerParameterBinder.Bind(query, given, SqlParameterStyle.Dollar);
        return new Prepared(bound.Sql, bound.Values);
    }

    /// <summary>
    /// A positional parameter. Text goes untyped (<c>unknown</c>) so PostgreSQL reads it as the column or operator needs it
    /// (a date as text compared with a <c>timestamptz</c>), as it does for the Node server's driver.
    /// </summary>
    private static NpgsqlParameter ToParameter(object? value) => value switch
    {
        null => new NpgsqlParameter { Value = DBNull.Value },
        string text => new NpgsqlParameter { Value = text, NpgsqlDbType = NpgsqlDbType.Unknown },
        _ => new NpgsqlParameter { Value = value },
    };

    private static bool IsReadOnly(DataExplorerProviderOptions options) => options.ReadOnly;

    /// <summary>The database-side timeout: the source's timeout when it has one.</summary>
    private static int? TimeoutOf(DataExplorerProviderOptions options) => options.Timeout > 0 ? options.Timeout : null;

    /// <summary>Rows to read for a request: one past the cap, so the server can tell the result was cut; 0 means no cap.</summary>
    private static long LimitOf(DataExplorerExecutionContext context) => context.MaxRows > 0 ? (long)context.MaxRows + 1 : 0;

    // ── Values ──────────────────────────────────────────────────────

    /// <summary>
    /// A value as the server's normalisation expects it: <c>date</c> as <see cref="DateOnly"/> (the text <c>2026-01-02</c>, never
    /// shifted by a time zone), <c>infinity</c> and <c>-infinity</c> of a date or timestamp as that text (read from the value's binary form, so a
    /// real 9999-12-31 stays itself), <c>json</c> and <c>jsonb</c> parsed, <c>numeric</c> as PostgreSQL's own text (any precision, exact; <c>NaN</c>,
    /// <c>Infinity</c> and <c>-Infinity</c> as text), and anything JSON cannot carry (addresses, geometry, ranges) as its text.
    /// </summary>
    internal static object? ReadValue(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var type = ((NpgsqlDataReader)reader).GetPostgresType(ordinal).InternalName;
        switch (type)
        {
            case "date":
                if (InfinityOf(RawOf(reader, ordinal), 4) is { } dateInfinity) return dateInfinity;
                return reader.GetFieldValue<DateOnly>(ordinal);
            case "timestamp":
            case "timestamptz":
                if (InfinityOf(RawOf(reader, ordinal), 8) is { } stampInfinity) return stampInfinity;
                return Plain(reader.GetValue(ordinal));
            case "json":
            case "jsonb":
                return ParseJson(reader.GetString(ordinal));
            case "numeric":
                return NumericText(RawOf(reader, ordinal));
            case "timetz":
                return reader.GetValue(ordinal) is DateTimeOffset offset ? TimeTzText(offset) : reader.GetValue(ordinal)?.ToString();
            case "interval":
                return IntervalText(reader.GetFieldValue<NpgsqlInterval>(ordinal));
        }
        return Plain(reader.GetValue(ordinal));
    }

    /// <summary>The binary form of a value as the server sent it.</summary>
    private static byte[] RawOf(DbDataReader reader, int ordinal)
    {
        using var stream = reader.GetStream(ordinal);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>
    /// A <c>numeric</c> in its binary form (digit count, weight, sign, display scale, base-10000 digits) as the text PostgreSQL writes: every digit
    /// exact whatever the precision (the driver's decimal holds 28), the scale as stored (<c>12.50</c>), <c>NaN</c>, <c>Infinity</c> and <c>-Infinity</c>.
    /// </summary>
    internal static string NumericText(byte[] raw)
    {
        static int Short(byte[] b, int at) => (short)((b[at] << 8) | b[at + 1]);
        var digitCount = Short(raw, 0);
        var weight = Short(raw, 2);
        var sign = (ushort)Short(raw, 4);
        var scale = (ushort)Short(raw, 6);
        if (sign == 0xC000) return "NaN";
        if (sign == 0xD000) return "Infinity";
        if (sign == 0xF000) return "-Infinity";
        var digits = new int[digitCount];
        for (var i = 0; i < digitCount; i++) digits[i] = Short(raw, 8 + (2 * i));
        // The digit at base-10000 position `i` counts from `weight` downwards; positions outside the stored digits are zero
        int Digit(int position) => position >= 0 && position < digitCount ? digits[position] : 0;
        var text = new StringBuilder();
        if (sign == 0x4000) text.Append('-');
        if (weight < 0)
        {
            text.Append('0');
        }
        else
        {
            for (var position = 0; position <= weight; position++)
                text.Append(position == 0 ? Digit(position).ToString(CultureInfo.InvariantCulture) : Digit(position).ToString("0000", CultureInfo.InvariantCulture));
        }
        if (scale > 0)
        {
            var fraction = new StringBuilder();
            for (var position = weight + 1; fraction.Length < scale; position++) fraction.Append(Digit(position).ToString("0000", CultureInfo.InvariantCulture));
            text.Append('.').Append(fraction.ToString(0, scale));
        }
        return text.ToString();
    }

    /// <summary>
    /// <c>infinity</c> or <c>-infinity</c> when a date (4 bytes) or timestamp (8 bytes) in its binary form is the server's infinity, else <c>null</c>.
    /// </summary>
    internal static string? InfinityOf(byte[] raw, int size)
    {
        if (raw.Length != size) return null;
        if (size == 4) return Convert.ToHexString(raw) switch { "7FFFFFFF" => "infinity", "80000000" => "-infinity", _ => null };
        return Convert.ToHexString(raw) switch { "7FFFFFFFFFFFFFFF" => "infinity", "8000000000000000" => "-infinity", _ => null };
    }

    /// <summary>A <c>timetz</c> as PostgreSQL writes it: <c>03:04:05+02</c>, <c>03:04:05.5-05:30</c>.</summary>
    internal static string TimeTzText(DateTimeOffset value)
    {
        var offset = value.Offset;
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        var magnitude = offset.Duration();
        var zone = sign + magnitude.Hours.ToString("00", CultureInfo.InvariantCulture);
        if (magnitude.Minutes != 0 || magnitude.Seconds != 0) zone += ":" + magnitude.Minutes.ToString("00", CultureInfo.InvariantCulture);
        if (magnitude.Seconds != 0) zone += ":" + magnitude.Seconds.ToString("00", CultureInfo.InvariantCulture);
        return value.ToString("HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture).TrimEnd('.') + zone;
    }

    /// <summary>An <c>interval</c> as PostgreSQL writes it in its default style: <c>1 year 2 mons 3 days 04:05:06.5</c>.</summary>
    internal static string IntervalText(NpgsqlInterval value)
    {
        var parts = new List<string>();
        var years = value.Months / 12;
        var months = value.Months % 12;
        if (years != 0) parts.Add($"{years} year{(Math.Abs(years) == 1 ? string.Empty : "s")}");
        if (months != 0) parts.Add($"{months} mon{(Math.Abs(months) == 1 ? string.Empty : "s")}");
        if (value.Days != 0) parts.Add($"{value.Days} day{(Math.Abs(value.Days) == 1 ? string.Empty : "s")}");
        if (value.Time != 0 || parts.Count == 0)
        {
            var micro = Math.Abs(value.Time);
            var hours = micro / 3_600_000_000;
            var minutes = micro / 60_000_000 % 60;
            var seconds = micro / 1_000_000 % 60;
            var fraction = micro % 1_000_000;
            var time = $"{hours:00}:{minutes:00}:{seconds:00}" + (fraction != 0 ? "." + fraction.ToString("000000", CultureInfo.InvariantCulture).TrimEnd('0') : string.Empty);
            var sign = value.Time < 0 ? "-" : parts.Any(p => p.StartsWith('-')) ? "+" : string.Empty;
            parts.Add(sign + time);
        }
        return string.Join(' ', parts);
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
            case string or bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal or BigInteger
                or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid or byte[] or JsonElement:
                return value;
            case System.Collections.IDictionary dictionary:
                var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (System.Collections.DictionaryEntry entry in dictionary) copy[Convert.ToString(entry.Key, CultureInfo.InvariantCulture) ?? string.Empty] = Plain(entry.Value);
                return copy;
            case Array array:
                var items = new List<object?>(array.Length);
                foreach (var item in array) items.Add(Plain(item));
                return items;
            default:
                return value.ToString();
        }
    }

    /// <summary>The database's name for a result column's type (<c>int4</c>, <c>int8</c>, <c>numeric</c>, <c>timestamptz</c>, <c>_text</c>...).</summary>
    private static string? TypeNameOf(NpgsqlDataReader reader, int ordinal)
    {
        try
        {
            return reader.GetPostgresType(ordinal).InternalName;
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ── Statements ──────────────────────────────────────────────────

    /// <summary>
    /// A statement as one batch command: PostgreSQL parses it as one prepared statement (extended protocol), so only one statement
    /// can run, whatever the text holds; a plain command would split the text at its semicolons.
    /// </summary>
    private static NpgsqlBatch BatchOf(NpgsqlConnection connection, Prepared statement, string? text = null)
    {
        var batch = new NpgsqlBatch(connection);
        var command = new NpgsqlBatchCommand(text ?? statement.Text);
        foreach (var value in statement.Values) command.Parameters.Add(ToParameter(value));
        batch.BatchCommands.Add(command);
        return batch;
    }

    /// <summary>Reads the columns, types and rows of the reader, cut at <paramref name="limit"/> rows (0: no cut); a statement with no columns is a write.</summary>
    private static async Task<RawSet> ReadSetAsync(NpgsqlDataReader reader, long limit, CancellationToken cancellationToken)
    {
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
            types.Add(TypeNameOf(reader, i));
        }
        var rows = new List<object>();
        while ((limit <= 0 || rows.Count < limit) && await reader.ReadAsync(cancellationToken))
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = ReadValue(reader, i);
            rows.Add(row!);
        }
        return new RawSet { Columns = columns, ColumnTypes = types, Rows = rows };
    }

    private static async Task<RawSet> PlainAsync(NpgsqlConnection connection, Prepared statement, long limit, CancellationToken cancellationToken)
    {
        await using var batch = BatchOf(connection, statement);
        await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
        return await ReadSetAsync(reader, limit, cancellationToken);
    }

    private static async Task DeclareAsync(NpgsqlConnection connection, Prepared statement, CancellationToken cancellationToken)
    {
        await using var batch = BatchOf(connection, statement, $"DECLARE {Cursor} NO SCROLL CURSOR FOR {statement.Text}");
        await batch.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Fetches the next <paramref name="count"/> rows of the cursor (an integer made by this provider, the one count that cannot be a parameter).</summary>
    private static async Task<RawSet> FetchAsync(NpgsqlConnection connection, long count, CancellationToken cancellationToken)
    {
        var n = Math.Max(1, count);
        await using var command = new NpgsqlCommand($"FETCH FORWARD {n.ToString(CultureInfo.InvariantCulture)} FROM {Cursor}", connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await ReadSetAsync(reader, 0, cancellationToken);
    }

    private static async Task ExecAsync(NpgsqlConnection connection, string text, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(text, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Reads the statement's rows: at most <paramref name="limit"/> through a server-side cursor, or all of them through a plain query.</summary>
    private static async Task<RawSet> RunStatementAsync(NpgsqlConnection connection, Prepared statement, long limit, bool cursor, CancellationToken cancellationToken)
    {
        if (!cursor || limit <= 0) return await PlainAsync(connection, statement, limit, cancellationToken);
        await DeclareAsync(connection, statement, cancellationToken);
        var raw = await FetchAsync(connection, limit, cancellationToken);
        await ExecAsync(connection, $"CLOSE {Cursor}", cancellationToken);
        return raw;
    }

    /// <summary>The text without its leading whitespace and comments.</summary>
    private static string StripLeading(string text)
    {
        var rest = text;
        while (true)
        {
            var next = Regex.Replace(rest, @"^\s+", string.Empty);
            next = Regex.Replace(next, @"^--[^\n]*(\n|$)", string.Empty);
            next = Regex.Replace(next, @"^/\*[\s\S]*?\*/", string.Empty);
            if (next == rest) return rest;
            rest = next;
        }
    }

    /// <summary>
    /// Whether a statement can sit behind a cursor. A read-only source can only hold queries (a <c>WITH</c> that changes data fails in
    /// a read-only transaction anyway); a writable one keeps a <c>WITH</c> that changes data and <c>SELECT ... INTO</c> on the plain path (a statement the server has to run to the end, so its rows past the cap are read and dropped, not built).
    /// </summary>
    internal static bool Cursorable(string text, bool readOnly)
    {
        var head = StripLeading(text);
        if (readOnly) return Regex.IsMatch(head, @"^(select|values|table|with)\b|^\(", RegexOptions.IgnoreCase);
        if (!Regex.IsMatch(head, @"^(select|values|table|with)\b|^\(", RegexOptions.IgnoreCase)) return false;
        // A cursor cannot hold a statement that changes data (a WITH with INSERT, UPDATE, DELETE or MERGE) or creates a table (SELECT ... INTO):
        // decided on the words of the text, so a string or a comment that says "into" does not keep a read off the cursor
        var tokens = Qodalis.Server.Services.DataExplorerPolicy.TokenizeSql(text, Qodalis.Server.Services.DataExplorerPolicy.SqlReadingFor(DataExplorerDialect.Postgres));
        return !tokens.Any(token => token.Kind == Qodalis.Server.Services.DataExplorerPolicyParts.SqlTokenKind.Word && token.Value is "INTO" or "INSERT" or "UPDATE" or "DELETE" or "MERGE");
    }

    // ── Connection, transactions ────────────────────────────────────

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        // The data explorer's own timeout governs (the driver's 30 s command timeout would cut a longer one short)
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_connectionString) { CommandTimeout = 0 }.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Sets the database's own statement timeout (bound through <c>set_config</c>, so the value is never part of the text).</summary>
    private static async Task SetStatementTimeoutAsync(NpgsqlConnection connection, int timeoutMs, bool local, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT set_config($1, $2, $3)", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = "statement_timeout" });
        command.Parameters.Add(new NpgsqlParameter { Value = Math.Max(1, timeoutMs).ToString(CultureInfo.InvariantCulture) });
        command.Parameters.Add(new NpgsqlParameter { Value = local });
        await command.ExecuteScalarAsync(cancellationToken);
    }

    /// <summary>A read-only transaction that is always rolled back; the database stops a statement after <paramref name="timeoutMs"/>.</summary>
    private static async Task<T> InReadOnlyAsync<T>(NpgsqlConnection connection, int? timeoutMs, Func<Task<T>> run, CancellationToken cancellationToken)
    {
        await ExecAsync(connection, "BEGIN READ ONLY", cancellationToken);
        try
        {
            if (timeoutMs != null) await SetStatementTimeoutAsync(connection, timeoutMs.Value, true, cancellationToken);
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
                // The connection is closed right after; a failed rollback leaves nothing behind
            }
        }
    }

    /// <summary>One transaction of a writable source: committed when <paramref name="run"/> succeeds, rolled back when it fails.</summary>
    private static async Task<T> InWritableAsync<T>(NpgsqlConnection connection, int? timeoutMs, Func<Task<T>> run, CancellationToken cancellationToken)
    {
        await ExecAsync(connection, "BEGIN", cancellationToken);
        try
        {
            if (timeoutMs != null) await SetStatementTimeoutAsync(connection, timeoutMs.Value, true, cancellationToken);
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
    /// What a failure means: the cancellation a token that fired caused, a <c>timeout</c> when the database's own statement timeout
    /// ended the statement first (it is set to the source's timeout, so it can win the race with the server's timer), else the error.
    /// </summary>
    internal static Exception Translate(Exception error, CancellationToken cancellationToken, DataExplorerProviderOptions options) =>
        cancellationToken.IsCancellationRequested ? new OperationCanceledException(cancellationToken)
        : error is PostgresException { SqlState: "57014" } ? new DataExplorerException($"Query timed out after {options.Timeout}ms", DataExplorerErrorCodes.Timeout)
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

    // ── Execute ─────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var statement = Prepare(context.Query, context.Parameters);
        var readOnly = IsReadOnly(context.Options);
        var limit = LimitOf(context);
        await using var connection = await OpenAsync(cancellationToken);
        RawSet set;
        try
        {
            set = await ExecuteOneAsync(connection, statement, context.Options, readOnly, limit, cancellationToken);
        }
        catch (Exception ex) when (Translate(ex, cancellationToken, context.Options) != ex)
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

    /// <summary>Runs one statement in the transaction mode its source needs.</summary>
    private static async Task<RawSet> ExecuteOneAsync(NpgsqlConnection connection, Prepared statement, DataExplorerProviderOptions options, bool readOnly, long limit, CancellationToken cancellationToken)
    {
        var cursor = limit > 0 && Cursorable(statement.Text, readOnly);
        var timeout = TimeoutOf(options);
        if (readOnly) return await InReadOnlyAsync(connection, timeout, () => RunStatementAsync(connection, statement, limit, cursor, cancellationToken), cancellationToken);
        if (cursor) return await InWritableAsync(connection, timeout, () => RunStatementAsync(connection, statement, limit, cursor, cancellationToken), cancellationToken);
        if (timeout != null) await SetStatementTimeoutAsync(connection, timeout.Value, false, cancellationToken);
        return await RunStatementAsync(connection, statement, limit, false, cancellationToken);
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

    /// <summary>
    /// Runs the statements in order on one connection inside one transaction: rolled back at the end for a read-only source,
    /// committed for a writable one unless a statement failed. A failing statement throws a <see cref="DataExplorerBatchException"/>
    /// with the sets that completed.
    /// </summary>
    public async Task<List<DataExplorerResultSet>?> ExecuteBatchAsync(DataExplorerExecutionContext context, IReadOnlyList<string> statements, CancellationToken cancellationToken = default)
    {
        var results = new List<DataExplorerResultSet>();
        // A missing parameter fails before anything connects
        var prepared = statements.Select(text => Prepare(text, context.Parameters)).ToList();
        var readOnly = IsReadOnly(context.Options);
        var limit = LimitOf(context);
        await using var connection = await OpenAsync(cancellationToken);
        async Task<bool> Run()
        {
            for (var i = 0; i < prepared.Count; i++)
            {
                var started = Environment.TickCount64;
                try
                {
                    var cursor = limit > 0 && Cursorable(prepared[i].Text, readOnly);
                    results.Add(SetOf(await RunStatementAsync(connection, prepared[i], limit, cursor, cancellationToken), started, statements[i]));
                }
                catch (Exception ex)
                {
                    if (Translate(ex, cancellationToken, context.Options) is var mapped && mapped != ex) throw mapped;
                    throw new DataExplorerBatchException($"Statement {i + 1} failed: {ex.Message}", results, ex);
                }
            }
            return true;
        }
        var timeout = TimeoutOf(context.Options);
        try
        {
            await (readOnly ? InReadOnlyAsync(connection, timeout, Run, cancellationToken) : InWritableAsync(connection, timeout, Run, cancellationToken));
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
        await using var connection = await OpenAsync(cancellationToken);
        async Task<bool> Run()
        {
            if (!Cursorable(statement.Text, readOnly))
            {
                var raw = await PlainAsync(connection, statement, limit, cancellationToken);
                if (raw.Columns.Count == 0) throw new InvalidOperationException("Only a query that returns rows can be exported");
                for (var i = 0; i < raw.Rows.Count; i += ExportChunkRows) await onRows(raw.Columns, raw.Rows.Skip(i).Take(ExportChunkRows).ToList());
                return true;
            }
            await DeclareAsync(connection, statement, cancellationToken);
            long total = 0;
            while (true)
            {
                var wanted = limit <= 0 ? ExportChunkRows : Math.Min(ExportChunkRows, limit - total);
                if (wanted <= 0) break;
                var raw = await FetchAsync(connection, wanted, cancellationToken);
                if (raw.Columns.Count == 0) throw new InvalidOperationException("Only a query that returns rows can be exported");
                if (raw.Rows.Count > 0) await onRows(raw.Columns, raw.Rows);
                total += raw.Rows.Count;
                if (raw.Rows.Count < wanted || cancellationToken.IsCancellationRequested) break;
            }
            return true;
        }
        var timeout = TimeoutOf(context.Options);
        try
        {
            await (readOnly ? InReadOnlyAsync(connection, timeout, Run, cancellationToken) : InWritableAsync(connection, timeout, Run, cancellationToken));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or DataExplorerBatchException or DataExplorerException) && Translate(ex, cancellationToken, context.Options) != ex)
        {
            throw Translate(ex, cancellationToken, context.Options);
        }
        return true;
    }

    // ── Catalog ─────────────────────────────────────────────────────

    /// <summary>The catalog rows of a query (by column name), with the schema and table as bound parameters.</summary>
    private static async Task<List<CatalogRow>> CatalogAsync(NpgsqlConnection connection, string text, CancellationToken cancellationToken, params object[] values)
    {
        await using var command = new NpgsqlCommand(text, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<CatalogRow>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new CatalogRow();
            for (var i = 0; i < reader.FieldCount; i++) row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    /// <inheritdoc />
    public async Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await CatalogAsync(connection, PostgresCatalog.SchemaSql, cancellationToken);
        return new DataExplorerSchemaResult { Source = options.Name, Tables = PostgresCatalog.SchemaTablesOf(rows) };
    }

    /// <inheritdoc />
    public async Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var reference = PostgresCatalog.ObjectRefOf(obj);
        await using var connection = await OpenAsync(cancellationToken);
        return await GuardedAsync(context.Options, cancellationToken, () => InReadOnlyAsync(connection, TimeoutOf(context.Options), async () =>
        {
            var properties = (await CatalogAsync(connection, PostgresCatalog.PropertiesSql, cancellationToken, reference.Schema, reference.Table)).FirstOrDefault()
                ?? throw new InvalidOperationException($"Unknown object: {obj.Name}");
            var columns = await CatalogAsync(connection, PostgresCatalog.ColumnsSql, cancellationToken, reference.Schema, reference.Table);
            var constraints = await CatalogAsync(connection, PostgresCatalog.ConstraintsSql, cancellationToken, reference.Schema, reference.Table);
            var indexes = await CatalogAsync(connection, PostgresCatalog.IndexesSql, cancellationToken, reference.Schema, reference.Table);
            var parts = PostgresCatalog.DescribeParts(columns, constraints, indexes, properties);
            parts.Properties.Insert(0, new DataExplorerProperty { Name = "type", Value = PostgresCatalog.TypeOfKind(properties.Text("kind")) });
            return parts;
        }, cancellationToken));
    }

    /// <summary>The relations: one catalog query for the tables and columns, one for the keys, one for the foreign keys.</summary>
    public async Task<DataExplorerRelationsResult?> ListRelationsAsync(DataExplorerRelationsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await GuardedAsync(context.Options, cancellationToken, () => InReadOnlyAsync(connection, TimeoutOf(context.Options), async () =>
        {
            object[] ns = [request.Namespace is { } n ? n : DBNull.Value];
            var columns = await CatalogAsync(connection, PostgresRelations.ColumnsSql, cancellationToken, ns);
            var keys = await CatalogAsync(connection, PostgresRelations.KeysSql, cancellationToken, ns);
            var foreignKeys = await CatalogAsync(connection, PostgresRelations.ForeignKeysSql, cancellationToken, ns);
            return PostgresRelations.RelationsOf(columns, keys, foreignKeys);
        }, cancellationToken));
    }

    /// <summary>
    /// The account: its role attributes and memberships, the effective table privileges (<c>has_table_privilege</c>) of every
    /// table and view the source allows, the database and schema CREATE rights and the ACL entries that apply to it. Each query
    /// runs in its own read-only transaction, so one that fails (a restricted catalog) becomes <c>unknown</c> and a note, not a failure.
    /// </summary>
    public async Task<DataExplorerAccessResult?> DescribeAccessAsync(DataExplorerAccessRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();
        var timeout = TimeoutOf(context.Options);
        await using var connection = await OpenAsync(cancellationToken);
        Task<List<CatalogRow>?> Read(string what, string text) =>
            DataExplorerAccessHelpers.AttemptAccessAsync(notes, what, cancellationToken, () => GuardedAsync(context.Options, cancellationToken, () => InReadOnlyAsync(connection, timeout, () => CatalogAsync(connection, text, cancellationToken), cancellationToken)));
        var identity = (await Read("the account", PostgresRelations.AccessIdentitySql))?.FirstOrDefault();
        var roles = await Read("the account's roles", PostgresRelations.AccessRolesSql);
        var objects = await Read("the object privileges", PostgresRelations.AccessObjectsSql);
        var grants = await Read("the grants", PostgresRelations.AccessGrantsSql);
        return PostgresRelations.AccessOf(identity, roles, objects, grants, notes, request.Allowed);
    }

    /// <inheritdoc />
    public async Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var started = Environment.TickCount64;
        var reference = PostgresCatalog.ObjectRefOf(obj);
        var size = Math.Max(1, request.Size ?? 50);
        var page = Math.Max(1, request.Page ?? 1);
        await using var connection = await OpenAsync(cancellationToken);
        return await GuardedAsync(context.Options, cancellationToken, () => InReadOnlyAsync(connection, TimeoutOf(context.Options), async () =>
        {
            var columns = await CatalogAsync(connection, PostgresCatalog.BrowseColumnsSql, cancellationToken, reference.Schema, reference.Table);
            if (columns.Count == 0) throw new InvalidOperationException($"Unknown object: {obj.Name}");
            var known = columns.Select(c => c.Text("name")!).ToHashSet(StringComparer.Ordinal);
            foreach (var field in fields ?? []) if (!known.Contains(field)) throw new InvalidOperationException($"Unknown column: {field}");
            if (request.Sort != null && !known.Contains(request.Sort.Field)) throw new InvalidOperationException($"Cannot sort by {request.Sort.Field}: not a column of {obj.Name}");
            var key = columns.Where(c => c.Number("pk_position") > 0).OrderBy(c => c.Number("pk_position")).Select(c => c.Text("name")!).ToList();
            var order = new List<string>();
            if (request.Sort != null) order.Add($"{PostgresCatalog.QuoteIdent(request.Sort.Field)} {(request.Sort.Descending == true ? "DESC" : "ASC")}");
            foreach (var name in key) if (name != request.Sort?.Field) order.Add($"{PostgresCatalog.QuoteIdent(name)} ASC");
            if (order.Count == 0) order.Add($"{PostgresCatalog.QuoteIdent(columns[0].Text("name")!)} ASC");
            var select = fields is { Count: > 0 } ? string.Join(", ", fields.Select(PostgresCatalog.QuoteIdent)) : "*";
            var text = $"SELECT {select} FROM {PostgresCatalog.QualifiedName(reference)} ORDER BY {string.Join(", ", order)} LIMIT $1 OFFSET $2";
            var raw = await PlainAsync(connection, new Prepared(text, [(long)size, (long)(page - 1) * size]), 0, cancellationToken);
            var total = await TotalOfAsync(connection, reference, obj.Name, cancellationToken);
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
        var reference = PostgresCatalog.ObjectRefOf(obj);
        var timeout = TimeoutOf(context.Options);
        // The count gets half the time, so a table too big to count can still answer with the planner's estimate
        int? countTimeout = timeout == null ? null : Math.Max(1, timeout.Value / 2);
        try
        {
            await using var connection = await OpenAsync(cancellationToken);
            return await InReadOnlyAsync(connection, countTimeout, async () =>
            {
                await RequireObjectAsync(connection, reference, obj.Name, cancellationToken);
                return new DataExplorerObjectCount(await CountRowsAsync(connection, reference, cancellationToken), false);
            }, cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == "57014" && !cancellationToken.IsCancellationRequested)
        {
            await using var connection = await OpenAsync(cancellationToken);
            var estimate = await EstimateOfAsync(connection, reference, cancellationToken);
            if (estimate == null) throw;
            return new DataExplorerObjectCount(estimate.Value, true);
        }
    }

    private static async Task<long> CountRowsAsync(NpgsqlConnection connection, PostgresObjectRef reference, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"SELECT COUNT(*) AS n FROM {PostgresCatalog.QualifiedName(reference)}", connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    private static async Task RequireObjectAsync(NpgsqlConnection connection, PostgresObjectRef reference, string name, CancellationToken cancellationToken)
    {
        if ((await CatalogAsync(connection, PostgresCatalog.EstimateSql, cancellationToken, reference.Schema, reference.Table)).Count == 0)
            throw new InvalidOperationException($"Unknown object: {name}");
    }

    /// <summary>The planner's row estimate, or <c>null</c> when the table was never analysed.</summary>
    private static async Task<long?> EstimateOfAsync(NpgsqlConnection connection, PostgresObjectRef reference, CancellationToken cancellationToken)
    {
        var rows = await CatalogAsync(connection, PostgresCatalog.EstimateSql, cancellationToken, reference.Schema, reference.Table);
        var estimate = rows.FirstOrDefault()?.Number("estimated_rows");
        return estimate is >= 0 ? (long)Math.Round(estimate.Value, MidpointRounding.AwayFromZero) : null;
    }

    /// <summary>The total of a browsed object: the planner's estimate for a big table, an exact count for a small one.</summary>
    private static async Task<long> TotalOfAsync(NpgsqlConnection connection, PostgresObjectRef reference, string name, CancellationToken cancellationToken)
    {
        var estimate = await EstimateOfAsync(connection, reference, cancellationToken);
        if (estimate is >= EstimateFromRows) return estimate.Value;
        return await CountRowsAsync(connection, reference, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var statement = Prepare(context.Query, context.Parameters);
        await using var connection = await OpenAsync(cancellationToken);
        // The plan is only asked for (no ANALYZE), and the statement is never executed; the transaction is read-only anyway
        var raw = await GuardedAsync(context.Options, cancellationToken, () => InReadOnlyAsync(connection, TimeoutOf(context.Options), async () =>
        {
            await using var batch = BatchOf(connection, statement, $"EXPLAIN (FORMAT JSON) {statement.Text}");
            await using var reader = await batch.ExecuteReaderAsync(cancellationToken);
            return await reader.ReadAsync(cancellationToken) ? reader.GetString(0) : null;
        }, cancellationToken));
        var plan = raw == null ? null : PostgresPlan.TreeOf(raw);
        object? parsed = raw;
        if (raw != null)
        {
            try { parsed = JsonSerializer.Deserialize<JsonElement>(raw); } catch (JsonException) { }
        }
        if (plan != null) return new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Tree, Plan = plan, Raw = parsed };
        return new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Text, Text = raw ?? "null", Raw = parsed };
    }
}
