using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Handles the "dynamodb tables" command to list all DynamoDB tables.
/// </summary>
internal class DynamoDbTablesProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "tables";

    /// <inheritdoc />
    public override string Description { get; set; } = "List DynamoDB tables";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="DynamoDbTablesProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the DynamoDB client.</param>
    public DynamoDbTablesProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table Table; a row describes the table.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonDynamoDBClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing DynamoDB tables ...",
                () => client.ListTablesAsync(new ListTablesRequest(), cancellationToken));
            var tableNames = response.TableNames ?? [];

            if (tableNames.Count == 0)
            {
                output.Info("No DynamoDB tables found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, tableNames,
                tableNames.Select(t => new object?[] { t }).ToList(),
                [Col.Text("Table")],
                tableNames.Select(t => (string?)$"aws dynamodb describe {t}").ToList(),
                textItems: tableNames.ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list DynamoDB tables: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "dynamodb describe" command to show details about a specific DynamoDB table.
/// </summary>
internal class DynamoDbDescribeProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "describe";

    /// <inheritdoc />
    public override string Description { get; set; } = "Describe a DynamoDB table";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="DynamoDbDescribeProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the DynamoDB client.</param>
    public DynamoDbDescribeProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, a heading (the table name), a key-value TableName, TableStatus (status), ItemCount
    /// (number), TableSizeBytes (bytes), KeySchema, CreationDateTime (datetime), then an action Scan.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var tableName = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(tableName))
            return AwsOutput.Error(output, "Table name is required. Usage: dynamodb describe <table-name>");

        try
        {
            var client = AwsOutput.Client<AmazonDynamoDBClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, $"Describing table {tableName} ...",
                () => client.DescribeTableAsync(new DescribeTableRequest { TableName = tableName }, cancellationToken));
            var table = response.Table;

            if (table == null)
                return AwsOutput.Error(output, $"Table \"{tableName}\" not found.");

            var keySchema = table.KeySchema != null
                ? string.Join(", ", table.KeySchema.Select(k => $"{k.AttributeName} ({k.KeyType?.Value})"))
                : "(unknown)";

            output.Heading(table.TableName ?? tableName, icon: CliIcons.Db);
            output.KeyValue(
            [
                new KeyValuePair<string, object?>("TableName", table.TableName ?? "(unknown)"),
                new KeyValuePair<string, object?>("TableStatus", CliTyped.Status(table.TableStatus?.Value, AwsOutput.DynamoDbTableTones)),
                new KeyValuePair<string, object?>("ItemCount", CliTyped.Number(table.ItemCount)),
                new KeyValuePair<string, object?>("TableSizeBytes", CliTyped.Bytes(table.TableSizeBytes)),
                new KeyValuePair<string, object?>("KeySchema", keySchema),
                new KeyValuePair<string, object?>("CreationDateTime", CliTyped.DateTime(AwsOutput.Date(table.CreationDateTime))),
            ]);
            output.Actions([new CliAction { Label = "Scan", Command = $"aws dynamodb scan {tableName}" }]);
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to describe DynamoDB table: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "dynamodb scan" command to scan items from a DynamoDB table.
/// </summary>
internal class DynamoDbScanProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "scan";

    /// <inheritdoc />
    public override string Description { get; set; } = "Scan items from a DynamoDB table";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.Param("limit", "-l", "Maximum number of items to return (default: 25)", CommandParameterType.Number, "25"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="DynamoDbScanProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the DynamoDB client.</param>
    public DynamoDbScanProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a json block of the items (unchanged).</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var tableName = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(tableName))
            return AwsOutput.Error(output, "Table name is required. Usage: dynamodb scan <table-name>");

        var limit = AwsOutput.Int(command, "limit", 25);

        try
        {
            var client = AwsOutput.Client<AmazonDynamoDBClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, $"Scanning {tableName} ...",
                () => client.ScanAsync(new ScanRequest { TableName = tableName, Limit = limit }, cancellationToken));
            output.Json((response.Items ?? []).Select(SerializeItem).ToArray());
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to scan DynamoDB table: {ex.Message}");
        }
    }

    /// <summary>
    /// Converts a DynamoDB item (attribute map) into a plain dictionary for JSON serialization.
    /// </summary>
    /// <param name="item">The DynamoDB attribute map representing a single item.</param>
    /// <returns>A dictionary with string keys and native .NET values.</returns>
    internal static Dictionary<string, object?> SerializeItem(Dictionary<string, AttributeValue> item)
    {
        return item.ToDictionary(kvp => kvp.Key, kvp => SerializeAttributeValue(kvp.Value));
    }

    private static object? SerializeAttributeValue(AttributeValue av)
    {
        if (av.S != null) return av.S;
        if (av.N != null) return av.N;
        if (av.BOOL) return av.BOOL;
        if (av.NULL) return null;
        if (av.SS?.Count > 0) return av.SS;
        if (av.NS?.Count > 0) return av.NS;
        if (av.L?.Count > 0) return av.L.Select(SerializeAttributeValue).ToArray();
        if (av.M?.Count > 0) return SerializeItem(av.M);
        return av.S ?? av.N ?? (object?)"(unknown)";
    }
}

/// <summary>
/// Handles the "dynamodb query" command to query items from a DynamoDB table using a key condition expression.
/// </summary>
internal class DynamoDbQueryProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "query";

    /// <inheritdoc />
    public override string Description { get; set; } = "Query items from a DynamoDB table";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.Param("key", "-k", "KeyConditionExpression for the query", required: true),
        AwsOutput.Param("filter", "-f", "FilterExpression for the query"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="DynamoDbQueryProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the DynamoDB client.</param>
    public DynamoDbQueryProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a json block of the items (unchanged).</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var tableName = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(tableName))
            return AwsOutput.Error(output, "Table name is required. Usage: dynamodb query <table-name> --key <expression>");

        var keyCondition = AwsOutput.Arg(command, "key");
        if (string.IsNullOrEmpty(keyCondition))
            return AwsOutput.Error(output, "--key (KeyConditionExpression) is required. Usage: dynamodb query <table-name> --key <expression>");

        var filterExpression = AwsOutput.Arg(command, "filter");

        try
        {
            var client = AwsOutput.Client<AmazonDynamoDBClient>(_credentialManager, command);
            var request = new QueryRequest { TableName = tableName, KeyConditionExpression = keyCondition };
            if (!string.IsNullOrEmpty(filterExpression)) request.FilterExpression = filterExpression;

            var response = await AwsOutput.WithProgress(output, command, $"Querying {tableName} ...",
                () => client.QueryAsync(request, cancellationToken));
            output.Json((response.Items ?? []).Select(DynamoDbScanProcessor.SerializeItem).ToArray());
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to query DynamoDB table: {ex.Message}");
        }
    }
}

/// <summary>
/// Parent processor for DynamoDB commands, aggregating tables, describe, scan, and query sub-commands.
/// </summary>
public class DynamoDbProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "dynamodb";

    /// <inheritdoc />
    public override string Description { get; set; } = "AWS DynamoDB operations — tables, describe, scan, query";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="DynamoDbProcessor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public DynamoDbProcessor(AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new DynamoDbTablesProcessor(credentialManager),
            new DynamoDbDescribeProcessor(credentialManager),
            new DynamoDbScanProcessor(credentialManager),
            new DynamoDbQueryProcessor(credentialManager),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws dynamodb", Description, Processors);
}
