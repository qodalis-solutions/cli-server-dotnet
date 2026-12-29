using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mssql;

/// <summary>
/// Data explorer provider for Microsoft SQL Server databases using Microsoft.Data.SqlClient: queries, scripts, the object tree (describe,
/// browse, count), the query plan and streamed exports. Every name that reaches SQL is quoted here and every value is a parameter. A read
/// stops after <c>MaxRows + 1</c> rows and the statement is cancelled on the server (<c>SqlCommand.Cancel</c> sends the attention signal, as
/// does a token that fires); the source's timeout is the command timeout, which the driver enforces with the same attention signal.
/// </summary>
public class MssqlDataExplorerProvider : IDataExplorerProvider
{
    /// <summary>Rows handed over per chunk of an export.</summary>
    public const int ExportChunkRows = 500;

    /// <summary>A table with at least this many estimated rows is not counted for a browse page: the estimate is its total.</summary>
    private const int EstimateFromRows = 10_000;

    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="MssqlDataExplorerProvider"/> class.
    /// </summary>
    /// <param name="connectionString">The MSSQL connection string.</param>
    public MssqlDataExplorerProvider(string connectionString)
    {
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    public DataExplorerCapabilityHints? Capabilities => new()
    {
        Browse = DataExplorerBrowseMode.Page,
        BrowseSort = true,
        // a running statement is stopped on the server: SqlCommand.Cancel (and a token that fires) send the attention signal
        Cancel = DataExplorerCancelMode.Database,
        Parameters = true,
    };

    /// <inheritdoc />
    /// <remarks>SQL Server quotes names in brackets: <c>[Users]</c>.</remarks>
    public string QuoteName(string name) => MssqlCatalog.QuoteIdent(name);

    // ── Raw sets and values ─────────────────────────────────────────

    /// <summary>The rows one statement answered, before the server's caps and column rules.</summary>
    internal sealed class RawSet
    {
        public List<string> Columns { get; init; } = [];
        public List<string?> ColumnTypes { get; init; } = [];
        public List<object> Rows { get; init; } = [];
        public long? AffectedRows { get; init; }
    }

    /// <summary>A statement with its values passed by name (<c>@name</c> stays in the text).</summary>
    private sealed record Prepared(string Text, IReadOnlyDictionary<string, object?>? Values);

    private static Prepared Prepare(string query, Dictionary<string, object> parameters, IEnumerable<string>? declared = null)
    {
        var given = (IReadOnlyDictionary<string, object?>)parameters;
        if (!DataExplorerParameterBinder.HasParameters(given)) return new Prepared(query, null);
        var bound = DataExplorerParameterBinder.Bind(query, given, SqlParameterStyle.Named, declared);
        return new Prepared(bound.Sql, bound.NamedValues);
    }

    private static bool IsReadOnly(DataExplorerProviderOptions options) => options.ReadOnly;

    /// <summary>Seconds of the command timeout: the source's timeout rounded up, 0 (no limit) without one.</summary>
    internal static int CommandTimeoutOf(int timeoutMs) => timeoutMs > 0 ? Math.Max(1, (int)Math.Ceiling(timeoutMs / 1000.0)) : 0;

    /// <summary>Rows to read for a request: one past the cap, so the server can tell the result was cut; 0 means no cap.</summary>
    internal static long LimitOf(DataExplorerExecutionContext context) => context.MaxRows > 0 ? (long)context.MaxRows + 1 : 0;

    /// <summary>
    /// A value as the server's normalisation expects it: <c>date</c> as <see cref="DateOnly"/>, <c>time</c> as SQL Server's text (see
    /// <see cref="TimeText"/>), <c>uniqueidentifier</c> as lower case text with dashes (the same on every server), a <c>decimal</c> beyond a decimal's range as its exact text, and anything JSON cannot carry as its text.
    /// </summary>
    internal static object? ReadValue(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        switch (reader.GetDataTypeName(ordinal).ToLowerInvariant())
        {
            case "date":
                return reader.GetFieldValue<DateOnly>(ordinal);
            case "time":
                return TimeText(reader.GetFieldValue<TimeSpan>(ordinal));
            case "uniqueidentifier":
                return GuidText(reader.GetGuid(ordinal));
            case "decimal" or "numeric":
                try
                {
                    return reader.GetDecimal(ordinal);
                }
                catch (OverflowException)
                {
                    return reader is SqlDataReader sql ? sql.GetSqlDecimal(ordinal).ToString() : reader.GetValue(ordinal).ToString();
                }
        }
        try
        {
            return Plain(reader.GetValue(ordinal));
        }
        catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or InvalidCastException or NotSupportedException)
        {
            // a CLR type (hierarchyid, geography) whose assembly the host does not have
            return null;
        }
    }

    /// <summary>A <c>uniqueidentifier</c> in lower case with dashes (SQL Server writes it in upper case; every server here shows the same text).</summary>
    internal static string GuidText(Guid value) => value.ToString("D", CultureInfo.InvariantCulture).ToLowerInvariant();

    /// <summary>
    /// A <c>time</c> as SQL Server writes it: <c>HH:mm:ss</c> and the fraction up to 100 ns (<c>03:04:05.1234567</c>) with its trailing zeros
    /// trimmed, no fraction when there is none.
    /// </summary>
    internal static string TimeText(TimeSpan value)
    {
        var fraction = (value.Ticks % TimeSpan.TicksPerSecond).ToString("0000000", CultureInfo.InvariantCulture).TrimEnd('0');
        return $"{value.Hours:00}:{value.Minutes:00}:{value.Seconds:00}" + (fraction.Length > 0 ? "." + fraction : string.Empty);
    }

    /// <summary>A driver value JSON can carry; anything else is its text.</summary>
    internal static object? Plain(object? value) => value switch
    {
        null or DBNull => null,
        string or bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal
            or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid or byte[] => value,
        _ => value.ToString(),
    };

    /// <summary>The type names of a reader's columns, with length, precision or scale where the driver gives them.</summary>
    private static List<string?> TypesOf(DbDataReader reader)
    {
        var types = new List<string?>(reader.FieldCount);
        System.Collections.ObjectModel.ReadOnlyCollection<DbColumn>? schema = null;
        try
        {
            schema = reader.GetColumnSchema();
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or SqlException)
        {
            // the type names then come without lengths
        }
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var column = schema != null && i < schema.Count ? schema[i] : null;
            types.Add(MssqlCatalog.ColumnTypeName(reader.GetDataTypeName(i), column?.ColumnSize, column?.NumericPrecision, column?.NumericScale));
        }
        return types;
    }

    // ── Session ─────────────────────────────────────────────────────

    /// <summary>One connection, the transaction on it and the command timeout of every command.</summary>
    private sealed class Session(SqlConnection connection, int commandTimeout)
    {
        public SqlConnection Connection { get; } = connection;
        public SqlTransaction? Transaction { get; set; }

        public SqlCommand Command(string text, IEnumerable<KeyValuePair<string, object?>>? values = null)
        {
            var command = Connection.CreateCommand();
            command.Transaction = Transaction;
            command.CommandText = text;
            command.CommandTimeout = commandTimeout;
            foreach (var (name, value) in values ?? [])
                command.Parameters.AddWithValue(name.StartsWith('@') ? name : "@" + name, value ?? DBNull.Value);
            return command;
        }
    }

    /// <summary>Runs <paramref name="run"/> on a connection of its own (closed afterwards), with the command timeout of <paramref name="timeoutMs"/>.</summary>
    private async Task<T> WithSessionAsync<T>(int timeoutMs, CancellationToken cancellationToken, Func<Session, Task<T>> run)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);
        return await run(new Session(connection, CommandTimeoutOf(timeoutMs)));
    }

    /// <summary>A transaction that is always rolled back (SQL Server has no read-only one).</summary>
    private static async Task<T> InReadOnlyAsync<T>(Session session, Func<Task<T>> run, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await session.Connection.BeginTransactionAsync(cancellationToken);
        session.Transaction = transaction;
        try
        {
            return await run();
        }
        finally
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                // The connection is closed right after; the server rolls back an open transaction itself
            }
            session.Transaction = null;
        }
    }

    /// <summary>One transaction of a writable source: committed when <paramref name="run"/> succeeds, rolled back when it fails.</summary>
    private static async Task<T> InWritableAsync<T>(Session session, Func<Task<T>> run, CancellationToken cancellationToken)
    {
        await using var transaction = (SqlTransaction)await session.Connection.BeginTransactionAsync(cancellationToken);
        session.Transaction = transaction;
        try
        {
            var result = await run();
            await transaction.CommitAsync(cancellationToken);
            return result;
        }
        catch
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                // The connection is closed right after
            }
            throw;
        }
        finally
        {
            session.Transaction = null;
        }
    }

    /// <summary>
    /// What a failure means: the cancellation a token that fired caused, a <c>timeout</c> when the command timeout ended the statement
    /// (SqlClient error number -2), else the error.
    /// </summary>
    internal static Exception Translate(Exception error, CancellationToken cancellationToken, DataExplorerProviderOptions options) =>
        cancellationToken.IsCancellationRequested ? new OperationCanceledException(cancellationToken)
        : error is SqlException { Number: -2 } ? new DataExplorerException($"Query timed out after {options.Timeout}ms", DataExplorerErrorCodes.Timeout)
        : error;

    private static async Task<T> GuardedAsync<T>(DataExplorerProviderOptions options, CancellationToken cancellationToken, Func<Task<T>> run)
    {
        try
        {
            return await run();
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or DataExplorerException or DataExplorerBatchException) && Translate(ex, cancellationToken, options) != ex)
        {
            throw Translate(ex, cancellationToken, options);
        }
    }

    // ── Reading a batch ─────────────────────────────────────────────

    /// <summary>
    /// Runs one batch and reads every recordset of it (a batch with none answers the rows it changed). With a <paramref name="limit"/> the read
    /// stops after that many rows of a recordset and the statement is cancelled on the server, so a table of millions of rows is never sent
    /// whole. <paramref name="onChunk"/> (an export) gets the rows of the first recordset in chunks of <see cref="ExportChunkRows"/>, the
    /// read waiting for it, and the rest of the batch is cancelled.
    /// </summary>
    private static async Task<List<RawSet>> ReadAsync(Session session, Prepared statement, long limit, Func<List<string>, List<object>, Task>? onChunk, CancellationToken cancellationToken)
    {
        await using var command = session.Command(statement.Text, statement.Values);
        // Only a lone SELECT may be cancelled at the cap: in a batch of several statements the later ones must still run
        var cancelAtCap = limit > 0 && IsSingleSelect(statement.Text);
        DbDataReader? reader = null;
        var read = new ReadState();
        try
        {
            reader = await command.ExecuteReaderAsync(cancellationToken);
            await ReadSetsAsync(reader, limit, cancelAtCap, onChunk, read, cancellationToken);
        }
        finally
        {
            if (reader != null)
            {
                if (read.Stopped)
                {
                    try
                    {
                        command.Cancel();
                    }
                    catch (Exception)
                    {
                        // Best effort: the command timeout still ends the work
                    }
                }
                try
                {
                    await reader.DisposeAsync();
                }
                catch (SqlException) when (read.Stopped)
                {
                    // "Operation cancelled by user": the answer of the statement that was stopped
                }
            }
        }
        return read.Sets;
    }

    /// <summary>What <see cref="ReadSetsAsync"/> read, and whether it stopped before the end of the batch (so the caller cancels the command).</summary>
    internal sealed class ReadState
    {
        internal List<RawSet> Sets { get; } = [];
        internal bool Stopped { get; set; }
    }

    /// <summary>
    /// Reads every recordset of a reader. At <paramref name="limit"/> rows of a recordset the read stops and the command is cancelled only when
    /// <paramref name="cancelAtCap"/> (a lone SELECT) or for an export; otherwise the rest of that recordset is skipped by the reader, without
    /// building the rows, and the next recordset is read, so the statements after a capped one still run.
    /// </summary>
    internal static async Task ReadSetsAsync(DbDataReader reader, long limit, bool cancelAtCap, Func<List<string>, List<object>, Task>? onChunk, ReadState state, CancellationToken cancellationToken)
    {
        long affected = 0;
        do
        {
            if (reader.FieldCount == 0) continue;
            if (onChunk != null && state.Sets.Count > 0)
            {
                // An export reads the first recordset only
                state.Stopped = true;
                break;
            }
            var columns = new List<string>(reader.FieldCount);
            for (var i = 0; i < reader.FieldCount; i++) columns.Add(reader.GetName(i));
            var types = TypesOf(reader);
            var rows = new List<object>();
            long seen = 0;
            while (await reader.ReadAsync(cancellationToken))
            {
                if (limit > 0 && seen >= limit)
                {
                    // Past the cap: the row is read and dropped
                    continue;
                }
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++) row[i] = ReadValue(reader, i);
                rows.Add(row!);
                seen++;
                if (limit > 0 && seen >= limit && (cancelAtCap || onChunk != null))
                {
                    state.Stopped = true;
                    break;
                }
                if (onChunk != null && rows.Count >= ExportChunkRows)
                {
                    var chunk = rows;
                    rows = [];
                    await onChunk(columns, chunk);
                }
            }
            if (onChunk != null && rows.Count > 0)
            {
                var rest = rows;
                rows = [];
                await onChunk(columns, rest);
            }
            state.Sets.Add(new RawSet { Columns = columns, ColumnTypes = types, Rows = rows });
            if (state.Stopped) break;
        }
        while (await reader.NextResultAsync(cancellationToken));
        if (!state.Stopped) affected = Math.Max(reader.RecordsAffected, 0);
        if (state.Sets.Count == 0) state.Sets.Add(new RawSet { AffectedRows = affected });
    }

    /// <summary>
    /// Whether a text is one plain <c>SELECT</c> and nothing else: it starts with <c>SELECT</c>, has no <c>;</c> before its end and no statement
    /// or set operator word outside parentheses (the words of the classifier's own T-SQL lists; the <c>FETCH</c> of <c>OFFSET ... FETCH NEXT</c> and the <c>END</c> of a <c>CASE</c> are let through). Only then can the command be
    /// cancelled once the row cap is reached: a batch that holds more statements has to run on.
    /// </summary>
    internal static bool IsSingleSelect(string text)
    {
        var tokens = Qodalis.Server.Services.DataExplorerPolicy.TokenizeSql(text, Qodalis.Server.Services.DataExplorerPolicy.SqlReadingFor(DataExplorerDialect.Mssql));
        var depth = 0;
        var cases = 0;
        var first = true;
        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == Qodalis.Server.Services.DataExplorerPolicyParts.SqlTokenKind.Punct)
            {
                if (token.Value == "(") depth++;
                else if (token.Value == ")") depth = Math.Max(0, depth - 1);
                else if (token.Value == ";" && depth == 0 && i < tokens.Count - 1) return false;
                continue;
            }
            if (token.Kind != Qodalis.Server.Services.DataExplorerPolicyParts.SqlTokenKind.Word)
            {
                if (first) return false;
                continue;
            }
            if (first)
            {
                // A number or string before the first word is no SELECT
                if (token.Value != "SELECT" || token.LiteralBefore) return false;
                first = false;
                continue;
            }
            if (depth > 0) continue;
            if (token.Value == "CASE") cases++;
            // The `END` that closes a `CASE`, a function written like a write word (`REPLACE(a, b, c)`) and the `FETCH` of `OFFSET ... FETCH NEXT` continue the select
            if (token.Value == "END" && cases > 0)
            {
                cases--;
                continue;
            }
            if (Qodalis.Server.Services.DataExplorerPolicy.IsFunctionWord(token.Value) && i + 1 < tokens.Count && tokens[i + 1].Value == "(") continue;
            if (token.Value == "FETCH" && i + 1 < tokens.Count && tokens[i + 1].Value == "NEXT") continue;
            if (Qodalis.Server.Services.DataExplorerPolicy.IsTsqlStatementStarter(token.Value)) return false;
        }
        return !first;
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
        var startedTick = Environment.TickCount64;
        var statement = Prepare(context.Query, context.Parameters);
        var readOnly = IsReadOnly(context.Options);
        var limit = LimitOf(context);
        List<RawSet> sets;
        try
        {
            sets = await WithSessionAsync(context.Options.Timeout, cancellationToken, session => readOnly
                ? InReadOnlyAsync(session, () => ReadAsync(session, statement, limit, null, cancellationToken), cancellationToken)
                : ReadAsync(session, statement, limit, null, cancellationToken));
        }
        catch (Exception ex) when (ex is not DataExplorerException && Translate(ex, cancellationToken, context.Options) != ex)
        {
            throw Translate(ex, cancellationToken, context.Options);
        }
        var first = sets[0];
        return new DataExplorerResult
        {
            Success = true,
            Source = context.Options.Name,
            Language = context.Options.Language,
            DefaultOutputFormat = context.Options.DefaultOutputFormat,
            ExecutionTime = started.ElapsedMilliseconds,
            Columns = first.Columns,
            ColumnTypes = first.ColumnTypes,
            Rows = first.Rows,
            RowCount = first.Rows.Count,
            AffectedRows = first.AffectedRows,
            // A batch with several recordsets answers the first as the result and all of them as `Results`
            Results = sets.Count > 1 ? sets.Select(raw => SetOf(raw, startedTick)).ToList() : null,
        };
    }

    /// <summary>
    /// Runs the statements in order on one connection inside one transaction: rolled back at the end for a read-only source, committed for a
    /// writable one unless a statement failed. A failing statement throws a <see cref="DataExplorerBatchException"/> with the sets that completed.
    /// </summary>
    public async Task<List<DataExplorerResultSet>?> ExecuteBatchAsync(DataExplorerExecutionContext context, IReadOnlyList<string> statements, CancellationToken cancellationToken = default)
    {
        // A missing parameter fails before anything connects
        // A name another statement of the script declares is the script's own variable, not a parameter
        var scriptDeclared = DataExplorerParameterBinder.DeclaredNames(context.Query, SqlParameterStyle.Named);
        var prepared = statements.Select(text => Prepare(text, context.Parameters, scriptDeclared)).ToList();
        var results = new List<DataExplorerResultSet>();
        var readOnly = IsReadOnly(context.Options);
        var limit = LimitOf(context);
        try
        {
            await WithSessionAsync(context.Options.Timeout, cancellationToken, async session =>
            {
                async Task<bool> Run()
                {
                    for (var i = 0; i < prepared.Count; i++)
                    {
                        var started = Environment.TickCount64;
                        try
                        {
                            // Each statement is one batch; every recordset of it is a result set, a batch with none gives one with the rows it changed
                            foreach (var raw in await ReadAsync(session, prepared[i], limit, null, cancellationToken)) results.Add(SetOf(raw, started, statements[i]));
                        }
                        catch (Exception ex)
                        {
                            if (Translate(ex, cancellationToken, context.Options) is var mapped && mapped != ex) throw mapped;
                            throw new DataExplorerBatchException($"Statement {i + 1} failed: {ex.Message}", results, ex);
                        }
                    }
                    return true;
                }
                return await (readOnly ? InReadOnlyAsync(session, Run, cancellationToken) : InWritableAsync(session, Run, cancellationToken));
            });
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
            await WithSessionAsync(context.Options.Timeout, cancellationToken, async session =>
            {
                async Task<bool> Run()
                {
                    var sets = await ReadAsync(session, statement, limit, (columns, rows) => onRows(columns, rows), cancellationToken);
                    if (sets[0].Columns.Count == 0) throw new InvalidOperationException("Only a query that returns rows can be exported");
                    return true;
                }
                return await (readOnly ? InReadOnlyAsync(session, Run, cancellationToken) : InWritableAsync(session, Run, cancellationToken));
            });
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or DataExplorerException) && Translate(ex, cancellationToken, context.Options) != ex)
        {
            throw Translate(ex, cancellationToken, context.Options);
        }
        return true;
    }

    // ── Catalog ─────────────────────────────────────────────────────

    /// <summary>The catalog rows of a query (by column name), with the schema and table as bound parameters.</summary>
    private static async Task<List<CatalogRow>> CatalogAsync(Session session, string text, CancellationToken cancellationToken, params string?[] names)
    {
        var values = names.Select((value, i) => new KeyValuePair<string, object?>($"p{i + 1}", value));
        await using var command = session.Command(text, values);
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
        var rows = await WithSessionAsync(options.Timeout, cancellationToken, session => CatalogAsync(session, MssqlCatalog.SchemaSql, cancellationToken));
        return new DataExplorerSchemaResult { Source = options.Name, Tables = MssqlCatalog.SchemaTablesOf(rows) };
    }

    /// <inheritdoc />
    public async Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var reference = MssqlCatalog.ObjectRefOf(obj);
        return await GuardedAsync(context.Options, cancellationToken, () => WithSessionAsync(context.Options.Timeout, cancellationToken, session => InReadOnlyAsync(session, async () =>
        {
            var names = new[] { reference.Schema, reference.Table };
            var info = (await CatalogAsync(session, MssqlCatalog.PropertiesSql, cancellationToken, names)).FirstOrDefault()
                ?? throw new InvalidOperationException($"Unknown object: {obj.Name}");
            var columns = await CatalogAsync(session, MssqlCatalog.ColumnsSql, cancellationToken, names);
            var indexes = await CatalogAsync(session, MssqlCatalog.IndexesSql, cancellationToken, names);
            var foreignKeys = await CatalogAsync(session, MssqlCatalog.ForeignKeysSql, cancellationToken, names);
            CatalogRow? stats = null;
            try
            {
                stats = (await CatalogAsync(session, MssqlCatalog.StatsSql, cancellationToken, names)).FirstOrDefault();
            }
            catch (SqlException) when (!cancellationToken.IsCancellationRequested)
            {
                // The partition statistics need a permission the account may lack: the description is then given without them
            }
            return MssqlCatalog.DescribeParts(columns, indexes, foreignKeys, info, stats);
        }, cancellationToken)));
    }

    /// <summary>The relations: one catalog query for the tables and columns, one for the keys, one for the foreign keys.</summary>
    public async Task<DataExplorerRelationsResult?> ListRelationsAsync(DataExplorerRelationsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default) =>
        await GuardedAsync(context.Options, cancellationToken, () => WithSessionAsync(context.Options.Timeout, cancellationToken, session => InReadOnlyAsync(session, async () =>
        {
            var columns = await CatalogAsync(session, MssqlRelations.ColumnsSql, cancellationToken, request.Namespace);
            var keys = await CatalogAsync(session, MssqlRelations.KeysSql, cancellationToken, request.Namespace);
            var foreignKeys = await CatalogAsync(session, MssqlRelations.ForeignKeysSql, cancellationToken, request.Namespace);
            return MssqlRelations.RelationsOf(columns, keys, foreignKeys);
        }, cancellationToken)));

    /// <summary>
    /// The account: <c>SUSER_SNAME()</c>, <c>USER_NAME()</c>, <c>IS_SRVROLEMEMBER('sysadmin')</c>, the database permissions of
    /// <c>fn_my_permissions(NULL, 'DATABASE')</c>, the database roles and <c>HAS_PERMS_BY_NAME</c> per table. A query that fails (a
    /// catalog the account cannot read) becomes <c>unknown</c> and a note.
    /// </summary>
    public async Task<DataExplorerAccessResult?> DescribeAccessAsync(DataExplorerAccessRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();
        return await GuardedAsync(context.Options, cancellationToken, () => WithSessionAsync(context.Options.Timeout, cancellationToken, session => InReadOnlyAsync(session, async () =>
        {
            Task<List<CatalogRow>?> Read(string what, string text) => DataExplorerAccessHelpers.AttemptAccessAsync(notes, what, cancellationToken, () => CatalogAsync(session, text, cancellationToken));
            var identity = (await Read("the account", MssqlRelations.AccessIdentitySql))?.FirstOrDefault();
            var permissions = await Read("the database permissions", MssqlRelations.AccessDatabasePermissionsSql);
            var roles = await Read("the account's roles", MssqlRelations.AccessRolesSql);
            var objects = await Read("the object permissions", MssqlRelations.AccessObjectsSql);
            var grants = await Read("the grants", MssqlRelations.AccessGrantsSql);
            return MssqlRelations.AccessOf(identity, permissions, roles, objects, grants, notes, request.Allowed);
        }, cancellationToken)));
    }

    /// <inheritdoc />
    public async Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var started = Environment.TickCount64;
        var reference = MssqlCatalog.ObjectRefOf(obj);
        var size = Math.Max(1, request.Size ?? 50);
        var page = Math.Max(1, request.Page ?? 1);
        return await GuardedAsync(context.Options, cancellationToken, () => WithSessionAsync(context.Options.Timeout, cancellationToken, session => InReadOnlyAsync(session, async () =>
        {
            var columns = await CatalogAsync(session, MssqlCatalog.BrowseColumnsSql, cancellationToken, reference.Schema, reference.Table);
            if (columns.Count == 0) throw new InvalidOperationException($"Unknown object: {obj.Name}");
            var known = columns.Select(c => c.Text("name")!).ToHashSet(StringComparer.Ordinal);
            foreach (var field in fields ?? []) if (!known.Contains(field)) throw new InvalidOperationException($"Unknown column: {field}");
            if (request.Sort != null && !known.Contains(request.Sort.Field)) throw new InvalidOperationException($"Cannot sort by {request.Sort.Field}: not a column of {obj.Name}");
            var text = BrowseText(reference, columns, fields, request.Sort);
            var values = new Dictionary<string, object?> { ["p1"] = (long)(page - 1) * size, ["p2"] = (long)size };
            var raw = (await ReadAsync(session, new Prepared(text, values), 0, null, cancellationToken))[0];
            var total = await TotalOfAsync(session, reference, cancellationToken);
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
        }, cancellationToken)));
    }

    /// <summary>
    /// The text of a browse page: the sort field first, then the primary key (so a page is stable), else the first column; names quoted
    /// part by part, the page as <c>OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY</c>.
    /// </summary>
    internal static string BrowseText(MssqlObjectRef reference, IReadOnlyList<CatalogRow> columns, IReadOnlyList<string>? fields, DataExplorerBrowseSort? sort)
    {
        var key = columns.Where(c => c.Number("pk_position") > 0).OrderBy(c => c.Number("pk_position")).Select(c => c.Text("name")!).ToList();
        var order = new List<string>();
        if (sort != null) order.Add($"{MssqlCatalog.QuoteIdent(sort.Field)} {(sort.Descending == true ? "DESC" : "ASC")}");
        foreach (var name in key) if (name != sort?.Field) order.Add($"{MssqlCatalog.QuoteIdent(name)} ASC");
        if (order.Count == 0) order.Add($"{MssqlCatalog.QuoteIdent(columns[0].Text("name")!)} ASC");
        var select = fields is { Count: > 0 } ? string.Join(", ", fields.Select(MssqlCatalog.QuoteIdent)) : "*";
        return $"SELECT {select} FROM {MssqlCatalog.QualifiedName(reference)} ORDER BY {string.Join(", ", order)} OFFSET @p1 ROWS FETCH NEXT @p2 ROWS ONLY";
    }

    /// <inheritdoc />
    public async Task<DataExplorerObjectCount?> CountObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var reference = MssqlCatalog.ObjectRefOf(obj);
        // The count gets half the time, so a table too big to count can still answer with the catalog's estimate
        var countTimeout = context.Options.Timeout > 0 ? Math.Max(1, context.Options.Timeout / 2) : 0;
        try
        {
            return await WithSessionAsync(countTimeout, cancellationToken, session => InReadOnlyAsync(session, async () =>
            {
                if ((await CatalogAsync(session, MssqlCatalog.BrowseColumnsSql, cancellationToken, reference.Schema, reference.Table)).Count == 0) throw new InvalidOperationException($"Unknown object: {obj.Name}");
                return new DataExplorerObjectCount(await CountRowsAsync(session, reference, cancellationToken), false);
            }, cancellationToken));
        }
        catch (SqlException ex) when (ex.Number == -2 && !cancellationToken.IsCancellationRequested)
        {
            var estimate = await WithSessionAsync(context.Options.Timeout, cancellationToken, session => EstimateOfAsync(session, reference, cancellationToken));
            if (estimate == null) throw new DataExplorerException($"Query timed out after {context.Options.Timeout}ms", DataExplorerErrorCodes.Timeout);
            return new DataExplorerObjectCount(estimate.Value, true);
        }
    }

    private static async Task<long> CountRowsAsync(Session session, MssqlObjectRef reference, CancellationToken cancellationToken)
    {
        await using var command = session.Command($"SELECT COUNT_BIG(*) AS n FROM {MssqlCatalog.QualifiedName(reference)}");
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    /// <summary>The catalog's row estimate (a view has none, and the account may lack the permission), or <c>null</c>.</summary>
    private static async Task<long?> EstimateOfAsync(Session session, MssqlObjectRef reference, CancellationToken cancellationToken)
    {
        try
        {
            var estimate = (await CatalogAsync(session, MssqlCatalog.EstimateSql, cancellationToken, reference.Schema, reference.Table)).FirstOrDefault()?.Number("estimated_rows");
            return estimate is >= 0 ? (long)Math.Round(estimate.Value, MidpointRounding.AwayFromZero) : null;
        }
        catch (SqlException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The total of a browsed object: the catalog's estimate for a big table, an exact count for a small one.</summary>
    private static async Task<long> TotalOfAsync(Session session, MssqlObjectRef reference, CancellationToken cancellationToken)
    {
        var estimate = await EstimateOfAsync(session, reference, cancellationToken);
        if (estimate is >= EstimateFromRows) return estimate.Value;
        return await CountRowsAsync(session, reference, cancellationToken);
    }

    // ── Explain ─────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<DataExplorerPlanResult?> ExplainAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var statement = Prepare(context.Query, context.Parameters);
        // SET SHOWPLAN_XML ON makes the server answer the plan instead of running the next batch; each of the three is a batch of its own,
        // on one connection, in a transaction that is rolled back
        var xml = await GuardedAsync(context.Options, cancellationToken, () => WithSessionAsync(context.Options.Timeout, cancellationToken, session => InReadOnlyAsync(session, async () =>
        {
            await using (var on = session.Command("SET SHOWPLAN_XML ON")) await on.ExecuteNonQueryAsync(cancellationToken);
            try
            {
                await using var command = session.Command(statement.Text, statement.Values);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                return await reader.ReadAsync(cancellationToken) && !reader.IsDBNull(0) ? Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;
            }
            finally
            {
                try
                {
                    await using var off = session.Command("SET SHOWPLAN_XML OFF");
                    await off.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch (Exception)
                {
                    // The transaction is rolled back and the connection closed next
                }
            }
        }, cancellationToken)));
        var plan = MssqlPlan.TreeOf(xml);
        return plan != null
            ? new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Tree, Plan = plan, Raw = xml }
            : new DataExplorerPlanResult { Format = DataExplorerPlanFormat.Text, Text = xml, Raw = xml };
    }
}
