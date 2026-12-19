using Microsoft.Data.SqlClient;
using Qodalis.Cli.Abstractions.DataExplorer;

namespace Qodalis.Cli.Plugin.DataExplorer.Mssql;

/// <summary>
/// Data explorer provider for Microsoft SQL Server databases using Microsoft.Data.SqlClient.
/// </summary>
public class MssqlDataExplorerProvider : IDataExplorerProvider
{
    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="MssqlDataExplorerProvider"/> class.
    /// </summary>
    /// <param name="connectionString">The MSSQL connection string.</param>
    public MssqlDataExplorerProvider(string connectionString)
    {
        _connectionString = connectionString;
    }

    /// <summary>
    /// Retrieves the database schema for all tables and views in the <c>dbo</c> schema, including column metadata.
    /// </summary>
    /// <param name="options">The provider options containing the data source name.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The schema result containing tables and columns, or <c>null</c> on failure.</returns>
    public async Task<DataExplorerSchemaResult?> GetSchemaAsync(
        DataExplorerProviderOptions options,
        CancellationToken cancellationToken = default)
    {
        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        await using var tablesCmd = connection.CreateCommand();
        tablesCmd.CommandText = "SELECT TABLE_NAME, TABLE_TYPE FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_SCHEMA = 'dbo' ORDER BY TABLE_NAME";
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
            colCmd.CommandText = "SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = 'dbo' AND TABLE_NAME = @tableName ORDER BY ORDINAL_POSITION";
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

    /// <inheritdoc />
    /// <remarks>SQL Server quotes names in brackets: <c>[Users]</c>.</remarks>
    public string QuoteName(string name) => $"[{name.Replace("]", "]]")}]";

    /// <summary>
    /// Executes a SQL query against the Microsoft SQL Server database and returns the results.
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

        await using var connection = new SqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        if (!context.Options.ReadOnly)
        {
            await ReadAsync(connection, null, context, result, cancellationToken);
            return result;
        }

        // Read-only sources (the default): SQL Server has no read-only transaction, so the query runs in a
        // transaction that is always rolled back
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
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
        SqlConnection connection,
        SqlTransaction? transaction,
        DataExplorerExecutionContext context,
        DataExplorerResult result,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = context.Query;

        // `@name` parameters stay and are passed by name (an array becomes `@ids_0, @ids_1, ...`, a missing name fails with
        // `missing_parameter`, `@@` stays); a query without parameters runs as written
        if (DataExplorerParameterBinder.HasParameters(context.Parameters))
        {
            var bound = DataExplorerParameterBinder.Bind(context.Query, context.Parameters!, SqlParameterStyle.Named);
            command.CommandText = bound.Sql;
            foreach (var (name, value) in bound.NamedValues)
            {
                command.Parameters.AddWithValue($"@{name}", value ?? DBNull.Value);
            }
        }

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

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
}
