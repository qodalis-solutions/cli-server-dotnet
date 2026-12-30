using System.Globalization;
using System.Text.Json;
using Amazon.Lambda;
using Amazon.Lambda.Model;
using Amazon.CloudWatchLogs;
using Amazon.CloudWatchLogs.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Handles the "lambda list" command to list all Lambda functions.
/// </summary>
internal class LambdaListProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "list";

    /// <inheritdoc />
    public override string Description { get; set; } = "List Lambda functions";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="LambdaListProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the Lambda client.</param>
    public LambdaListProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, then a table Name, Runtime, Memory (bytes), Last Modified (datetime); a row shows the
    /// function's logs.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonLambdaClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing Lambda functions ...",
                () => client.ListFunctionsAsync(new ListFunctionsRequest(), cancellationToken));
            var functions = response.Functions ?? [];

            if (functions.Count == 0)
            {
                output.Info("No Lambda functions found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, functions,
                functions.Select(fn => new object?[]
                {
                    fn.FunctionName,
                    fn.Runtime?.Value,
                    fn.MemorySize > 0 ? (long?)fn.MemorySize * 1048576L : null,
                    AwsOutput.Date(fn.LastModified),
                }).ToList(),
                [Col.Text("Name"), Col.Text("Runtime"), Col.Bytes("Memory"), Col.DateTime("Last Modified")],
                functions.Select(fn => string.IsNullOrEmpty(fn.FunctionName) ? null : $"aws lambda logs {fn.FunctionName}").ToList(),
                textRows: functions.Select(fn => new[]
                {
                    fn.FunctionName ?? "(unknown)",
                    fn.Runtime?.Value ?? "(unknown)",
                    fn.MemorySize > 0 ? fn.MemorySize.ToString(CultureInfo.InvariantCulture) : "(unknown)",
                    fn.LastModified ?? "(unknown)",
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list Lambda functions: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "lambda invoke" command to invoke a Lambda function with an optional JSON payload.
/// </summary>
internal class LambdaInvokeProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "invoke";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Invoke a Lambda function";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.Param("payload", "-p", "JSON payload to send to the function"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="LambdaInvokeProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the Lambda client.</param>
    public LambdaInvokeProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, then a json block <c>{ StatusCode, ExecutedVersion, Result }</c> (Result: the payload
    /// parsed as JSON, else the string; null without one). Not destructive: no confirm.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var functionName = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(functionName))
            return AwsOutput.Error(output, "Function name is required. Usage: lambda invoke <function-name>");

        var payloadStr = AwsOutput.Arg(command, "payload");

        try
        {
            var client = AwsOutput.Client<AmazonLambdaClient>(_credentialManager, command);
            var request = new InvokeRequest { FunctionName = functionName };
            if (!string.IsNullOrEmpty(payloadStr)) request.Payload = payloadStr;

            var response = await AwsOutput.WithProgress(output, command, $"Invoking {functionName} ...",
                () => client.InvokeAsync(request, cancellationToken));

            var body = await ReadAsync(response.Payload, cancellationToken);
            if (!string.IsNullOrEmpty(response.FunctionError))
            {
                return AwsOutput.Error(output,
                    $"Function error ({response.FunctionError}): {(string.IsNullOrEmpty(body) ? "(no details)" : body)}");
            }

            object? result = null;
            if (!string.IsNullOrEmpty(body))
            {
                try
                {
                    result = JsonDocument.Parse(body).RootElement.Clone();
                }
                catch (JsonException)
                {
                    result = body;
                }
            }

            output.Json(new
            {
                StatusCode = response.StatusCode,
                ExecutedVersion = response.ExecutedVersion ?? "(unknown)",
                Result = result,
            });
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to invoke function: {ex.Message}");
        }
    }

    private static async Task<string?> ReadAsync(Stream? payload, CancellationToken cancellationToken)
    {
        if (payload == null) return null;
        using var reader = new StreamReader(payload);
        return await reader.ReadToEndAsync(cancellationToken);
    }
}

/// <summary>
/// Handles the "lambda logs" command to fetch recent CloudWatch log events for a Lambda function.
/// </summary>
internal class LambdaLogsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "logs";

    /// <inheritdoc />
    public override string Description { get; set; } = "View recent logs for a Lambda function";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.Param("limit", "-l", "Maximum number of log events (default: 50)", CommandParameterType.Number, "50"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="LambdaLogsProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the CloudWatch Logs client.</param>
    public LambdaLogsProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table Time (datetime), Message of the log group <c>/aws/lambda/&lt;name&gt;</c>.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var functionName = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(functionName))
            return AwsOutput.Error(output, "Function name is required. Usage: lambda logs <function-name>");

        var limit = AwsOutput.Int(command, "limit", 50);
        if (limit <= 0)
            return AwsOutput.Error(output, "--limit must be a positive number.");

        var logGroupName = $"/aws/lambda/{functionName}";

        try
        {
            var client = AwsOutput.Client<AmazonCloudWatchLogsClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, $"Fetching logs from {logGroupName} ...",
                () => client.FilterLogEventsAsync(new FilterLogEventsRequest { LogGroupName = logGroupName, Limit = limit }, cancellationToken));
            var events = response.Events ?? [];

            if (events.Count == 0)
            {
                output.Info($"No log events found for {logGroupName}.");
                return 0;
            }

            output.Table(events.Select(e => new object?[]
                {
                    DateTimeOffset.FromUnixTimeMilliseconds(e.Timestamp),
                    e.Message?.TrimEnd() ?? "",
                }).ToList(),
                [Col.DateTime("Time"), Col.Text("Message")]);
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to fetch logs: {ex.Message}");
        }
    }
}

/// <summary>
/// Parent processor for Lambda commands, aggregating list, invoke, and logs sub-commands.
/// </summary>
public class LambdaProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "lambda";

    /// <inheritdoc />
    public override string Description { get; set; } = "AWS Lambda operations — list, invoke, and view logs";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="LambdaProcessor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public LambdaProcessor(AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new LambdaListProcessor(credentialManager),
            new LambdaInvokeProcessor(credentialManager),
            new LambdaLogsProcessor(credentialManager),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws lambda", Description, Processors);
}
