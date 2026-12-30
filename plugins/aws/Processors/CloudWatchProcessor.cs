using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Amazon.CloudWatchLogs;
using Amazon.CloudWatchLogs.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Handles the "cloudwatch alarms" command to list CloudWatch metric alarms.
/// </summary>
internal class CloudWatchAlarmsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "alarms";

    /// <inheritdoc />
    public override string Description { get; set; } = "List CloudWatch alarms";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="CloudWatchAlarmsProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the CloudWatch client.</param>
    public CloudWatchAlarmsProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, then a table Name, State (status), Metric, Namespace; a row lists the namespace's
    /// metrics.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonCloudWatchClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing alarms ...",
                () => client.DescribeAlarmsAsync(new DescribeAlarmsRequest(), cancellationToken));
            var alarms = response.MetricAlarms ?? [];

            if (alarms.Count == 0)
            {
                output.Info("No alarms found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, alarms,
                alarms.Select(a => new object?[] { a.AlarmName, a.StateValue?.Value, a.MetricName, a.Namespace }).ToList(),
                [Col.Text("Name"), Col.Status("State", AwsOutput.AlarmStateTones), Col.Text("Metric"), Col.Text("Namespace")],
                alarms.Select(a => string.IsNullOrEmpty(a.Namespace) ? null : $"aws cloudwatch metrics {a.Namespace}").ToList(),
                textRows: alarms.Select(a => new[]
                {
                    a.AlarmName ?? "(unknown)",
                    a.StateValue?.Value ?? "(unknown)",
                    a.MetricName ?? "(unknown)",
                    a.Namespace ?? "(unknown)",
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list alarms: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "cloudwatch logs" command to fetch log events from a CloudWatch log group.
/// </summary>
internal class CloudWatchLogsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "logs";

    /// <inheritdoc />
    public override string Description { get; set; } = "Fetch log events from a CloudWatch log group";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.Param("filter", "-f", "Filter pattern for log events"),
        AwsOutput.Param("limit", "-l", "Maximum number of events to return (default: 50)", CommandParameterType.Number, "50"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="CloudWatchLogsProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the CloudWatch Logs client.</param>
    public CloudWatchLogsProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table Time (datetime), Message.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var logGroupName = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(logGroupName))
            return AwsOutput.Error(output, "Log group name is required. Usage: cloudwatch logs <log-group>");

        var limit = AwsOutput.Int(command, "limit", 50);
        var filterPattern = AwsOutput.Arg(command, "filter");

        try
        {
            var client = AwsOutput.Client<AmazonCloudWatchLogsClient>(_credentialManager, command);
            var request = new FilterLogEventsRequest { LogGroupName = logGroupName, Limit = limit };
            if (!string.IsNullOrEmpty(filterPattern)) request.FilterPattern = filterPattern;

            var response = await AwsOutput.WithProgress(output, command, $"Fetching log events from {logGroupName} ...",
                () => client.FilterLogEventsAsync(request, cancellationToken));
            var events = response.Events ?? [];

            if (events.Count == 0)
            {
                output.Info("No log events found.");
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
            return AwsOutput.Error(output, $"Failed to fetch log events: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "cloudwatch metrics" command to list available metrics for a given namespace.
/// </summary>
internal class CloudWatchMetricsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "metrics";

    /// <inheritdoc />
    public override string Description { get; set; } = "List CloudWatch metrics for a namespace";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="CloudWatchMetricsProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the CloudWatch client.</param>
    public CloudWatchMetricsProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table Metric, Dimensions (tags <c>Name=Value</c>).</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var ns = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(ns))
            return AwsOutput.Error(output, "Namespace is required. Usage: cloudwatch metrics <namespace>");

        try
        {
            var client = AwsOutput.Client<AmazonCloudWatchClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, $"Listing metrics in {ns} ...",
                () => client.ListMetricsAsync(new ListMetricsRequest { Namespace = ns }, cancellationToken));
            var metrics = response.Metrics ?? [];

            if (metrics.Count == 0)
            {
                output.Info($"No metrics found for namespace \"{ns}\".");
                return 0;
            }

            static string[] Dimensions(Metric m) => (m.Dimensions ?? []).Select(d => $"{d.Name}={d.Value}").ToArray();

            return AwsOutput.WriteList(output, command, metrics,
                metrics.Select(m => new object?[] { m.MetricName, Dimensions(m) }).ToList(),
                [Col.Text("Metric"), Col.Tags("Dimensions")],
                textRows: metrics.Select(m => new[] { m.MetricName ?? "(unknown)", string.Join(", ", Dimensions(m)) }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list metrics: {ex.Message}");
        }
    }
}

/// <summary>
/// Parent processor for CloudWatch commands, aggregating alarms, logs, and metrics sub-commands.
/// </summary>
public class CloudWatchProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "cloudwatch";

    /// <inheritdoc />
    public override string Description { get; set; } = "Amazon CloudWatch — alarms, logs, and metrics";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="CloudWatchProcessor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public CloudWatchProcessor(AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new CloudWatchAlarmsProcessor(credentialManager),
            new CloudWatchLogsProcessor(credentialManager),
            new CloudWatchMetricsProcessor(credentialManager),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws cloudwatch", Description, Processors);
}
