using Npgsql;
using NpgsqlTypes;
using Qodalis.Cli.Abstractions.DataExplorer;

namespace Qodalis.Cli.Plugin.DataExplorer.Postgres;

/// <summary>
/// Data explorer provider for PostgreSQL databases using Npgsql.
/// </summary>
public class PostgresDataExplorerProvider : IDataExplorerProvider
{
    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="PostgresDataExplorerProvider"/> class.
    /// </summary>
    /// <param name="connectionString">The PostgreSQL connection string.</param>
    public PostgresDataExplorerProvider(string connectionString)
    {
        _connectionString = connectionString;
    }

    /// <summary>
    /// Retrieves the database schema for all tables and views in the <c>public</c> schema, including column metadata.
    /// </summary>
    /// <param name="options">The provider options containing the data source name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The schema result containing tables and columns, or <c>null</c> on failure.</returns>
    public async Task<DataExplorerSchemaResult?> GetSchemaAsync(
        DataExplorerProviderOptions options,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var tablesCmd = connection.CreateCommand();
        tablesCmd.CommandText = "SELECT table_name, table_type FROM information_schema.tables WHERE table_schema = 'public' ORDER BY table_name";
        await using var tablesReader = await tablesCmd.ExecuteReaderAsync(cancellationToken);

        var tables = new List<DataExplorerSchemaTable>();
        var tableNames = new List<(string Name, string Type)>();
        while (await tablesReader.ReadAsync(cancellationToken))
        {
            tableNames.Add((tablesReader.GetString(0), tablesReader.GetString(1)));
        }

        await tablesReader.DisposeAsync();

        foreach (var (tableName, tableType) in tableNames)
        {
            await using var colCmd = connection.CreateCommand();
            colCmd.CommandText = "SELECT column_name, data_type, is_nullable FROM information_schema.columns WHERE table_schema = 'public' AND table_name = @tableName ORDER BY ordinal_position";
            colCmd.Parameters.AddWithValue("@tableName", tableName);
            await using var colReader = await colCmd.ExecuteReaderAsync(cancellationToken);

            var columns = new List<DataExplorerSchemaColumn>();
            while (await colReader.ReadAsync(cancellationToken))
            {
                columns.Add(new DataExplorerSchemaColumn
                {
                    Name = colReader.GetString(0),
                    Type = colReader.GetString(1),
                    Nullable = colReader.GetString(2) == "YES",
                    PrimaryKey = false
                });
            }

            tables.Add(new DataExplorerSchemaTable
            {
                Name = tableName,
                Type = tableType,
                Columns = columns
            });
        }

        return new DataExplorerSchemaResult
        {
            Source = options.Name,
            Tables = tables
        };
    }

    /// <summary>
    /// Executes a SQL query against the PostgreSQL database and returns the results.
    /// </summary>
    /// <param name="context">The execution context containing the query, parameters, and options.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The query result containing columns, rows, and metadata.</returns>
    public async Task<DataExplorerResult> ExecuteAsync(
        DataExplorerExecutionContext context,
        CancellationToken cancellationToken = default)
    {
        var result = new DataExplorerResult
        {
            Success = true,
            Source = context.Options.Name,
            Language = context.Options.Language,
            DefaultOutputFormat = context.Options.DefaultOutputFormat
        };

        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        if (!context.Options.ReadOnly)
        {
            await ReadAsync(connection, null, context, result, cancellationToken);
            return result;
        }

        // Read-only sources (the default): a read-only transaction (as BEGIN READ ONLY), always rolled back
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, transaction))
        {
            await readOnly.ExecuteNonQueryAsync(cancellationToken);
        }
        try
        {
            await ReadAsync(connection, transaction, context, result, cancellationToken);
        }
        finally
        {
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            catch (Exception)
            {
                // The connection is closed below either way.
            }
        }

        return result;
    }

    /// <summary>Runs the query on <paramref name="connection"/> (in <paramref name="transaction"/>, when given) into <paramref name="result"/>.</summary>
    private static async Task ReadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        DataExplorerExecutionContext context,
        DataExplorerResult result,
        CancellationToken cancellationToken)
    {
        // A read-only query (in a transaction) is one batch command: Npgsql refuses a second statement in it, and
        // PostgreSQL parses it as one prepared statement (extended protocol), so only one statement runs. A command
        // would split the text at its semicolons and run each statement.
        // `@name` parameters sent as `$1, $2, ...` (the same name reuses its number, an array expands to a list, a missing
        // name fails with `missing_parameter`, `@@` stays); a query without parameters runs as written
        var query = context.Query;
        IReadOnlyList<object?> values = [];
        if (DataExplorerParameterBinder.HasParameters(context.Parameters))
        {
            var bound = DataExplorerParameterBinder.Bind(query, context.Parameters!, SqlParameterStyle.Dollar);
            query = bound.Sql;
            values = bound.Values;
        }

        await using var batch = new NpgsqlBatch(connection, transaction);
        await using var command = connection.CreateCommand();
        NpgsqlParameterCollection parameters;
        if (transaction != null)
        {
            var single = new NpgsqlBatchCommand(query);
            batch.BatchCommands.Add(single);
            parameters = single.Parameters;
        }
        else
        {
            command.CommandText = query;
            parameters = command.Parameters;
        }

        foreach (var value in values)
        {
            parameters.Add(ToParameter(value));
        }

        await using var reader = transaction != null
            ? await batch.ExecuteReaderAsync(cancellationToken)
            : await command.ExecuteReaderAsync(cancellationToken);

        var columns = new List<string>();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            columns.Add(reader.GetName(i));
        }

        result.Columns = columns;

        var rows = new List<object>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var row = new object[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[i] = reader.IsDBNull(i) ? null! : reader.GetValue(i);
            }

            rows.Add(row);
        }

        result.Rows = rows;
        result.RowCount = rows.Count;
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
}
