using System.Globalization;
using Amazon.ECS;
using Amazon.ECS.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;
using Task = System.Threading.Tasks.Task;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Handles the "ecs clusters" command to list all ECS clusters with their status and task counts.
/// </summary>
internal class EcsClustersProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "clusters";

    /// <inheritdoc />
    public override string Description { get; set; } = "List ECS clusters";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="EcsClustersProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the ECS client.</param>
    public EcsClustersProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: one progress around ListClusters and DescribeClusters, then a table Cluster Name, Status (status),
    /// Running Tasks, Pending Tasks (numbers); a row lists the cluster's services.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonECSClient>(_credentialManager, command);
            var clusters = await AwsOutput.WithProgress(output, command, "Listing ECS clusters ...", async () =>
            {
                var list = await client.ListClustersAsync(new ListClustersRequest(), cancellationToken);
                var arns = list.ClusterArns ?? [];
                if (arns.Count == 0) return new List<Cluster>();
                var described = await client.DescribeClustersAsync(new DescribeClustersRequest { Clusters = arns }, cancellationToken);
                return described.Clusters ?? new List<Cluster>();
            });

            if (clusters.Count == 0)
            {
                output.Info("No ECS clusters found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, clusters,
                clusters.Select(c => new object?[] { c.ClusterName, c.Status, c.RunningTasksCount, c.PendingTasksCount }).ToList(),
                [
                    Col.Text("Cluster Name"), Col.Status("Status", AwsOutput.EcsClusterTones),
                    Col.Number("Running Tasks"), Col.Number("Pending Tasks"),
                ],
                clusters.Select(c => string.IsNullOrEmpty(c.ClusterName) ? null : $"aws ecs services {c.ClusterName}").ToList(),
                textRows: clusters.Select(c => new[]
                {
                    c.ClusterName ?? "(unknown)",
                    c.Status ?? "(unknown)",
                    c.RunningTasksCount.ToString(CultureInfo.InvariantCulture),
                    c.PendingTasksCount.ToString(CultureInfo.InvariantCulture),
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list ECS clusters: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "ecs services" command to list services within an ECS cluster.
/// </summary>
internal class EcsServicesProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "services";

    /// <inheritdoc />
    public override string Description { get; set; } = "List ECS services in a cluster";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="EcsServicesProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the ECS client.</param>
    public EcsServicesProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, a table Service Name, Status (status), Desired, Running, Pending (numbers), then an
    /// action Tasks -> <c>aws ecs tasks &lt;cluster&gt;</c> (default format only).
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var cluster = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(cluster))
            return AwsOutput.Error(output, "Cluster name or ARN is required. Usage: ecs services <cluster>");

        try
        {
            var client = AwsOutput.Client<AmazonECSClient>(_credentialManager, command);
            var services = await AwsOutput.WithProgress(output, command, $"Listing ECS services in {cluster} ...", async () =>
            {
                var list = await client.ListServicesAsync(new ListServicesRequest { Cluster = cluster }, cancellationToken);
                var arns = list.ServiceArns ?? [];
                if (arns.Count == 0) return new List<Service>();
                var described = await client.DescribeServicesAsync(new DescribeServicesRequest { Cluster = cluster, Services = arns }, cancellationToken);
                return described.Services ?? new List<Service>();
            });

            if (services.Count == 0)
            {
                output.Info($"No ECS services found in cluster \"{cluster}\".");
                return 0;
            }

            AwsOutput.WriteList(output, command, services,
                services.Select(s => new object?[] { s.ServiceName, s.Status, s.DesiredCount, s.RunningCount, s.PendingCount }).ToList(),
                [
                    Col.Text("Service Name"), Col.Status("Status", AwsOutput.EcsServiceTones),
                    Col.Number("Desired"), Col.Number("Running"), Col.Number("Pending"),
                ],
                textRows: services.Select(s => new[]
                {
                    s.ServiceName ?? "(unknown)",
                    s.Status ?? "(unknown)",
                    s.DesiredCount.ToString(CultureInfo.InvariantCulture),
                    s.RunningCount.ToString(CultureInfo.InvariantCulture),
                    s.PendingCount.ToString(CultureInfo.InvariantCulture),
                }).ToList());
            if (AwsOutput.Format(command) == "table")
                output.Actions([new CliAction { Label = "Tasks", Command = $"aws ecs tasks {cluster}" }]);
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list ECS services: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "ecs tasks" command to list tasks within an ECS cluster.
/// </summary>
internal class EcsTasksProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "tasks";

    /// <inheritdoc />
    public override string Description { get; set; } = "List ECS tasks in a cluster";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="EcsTasksProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the ECS client.</param>
    public EcsTasksProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, then a table Task ID (code), Status (status), Definition, Started (datetime).
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var cluster = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(cluster))
            return AwsOutput.Error(output, "Cluster name or ARN is required. Usage: ecs tasks <cluster>");

        try
        {
            var client = AwsOutput.Client<AmazonECSClient>(_credentialManager, command);
            var tasks = await AwsOutput.WithProgress(output, command, $"Listing ECS tasks in {cluster} ...", async () =>
            {
                var list = await client.ListTasksAsync(new ListTasksRequest { Cluster = cluster }, cancellationToken);
                var arns = list.TaskArns ?? [];
                if (arns.Count == 0) return new List<Amazon.ECS.Model.Task>();
                var described = await client.DescribeTasksAsync(new DescribeTasksRequest { Cluster = cluster, Tasks = arns }, cancellationToken);
                return described.Tasks ?? new List<Amazon.ECS.Model.Task>();
            });

            if (tasks.Count == 0)
            {
                output.Info($"No ECS tasks found in cluster \"{cluster}\".");
                return 0;
            }

            return AwsOutput.WriteList(output, command, tasks,
                tasks.Select(t => new object?[]
                {
                    t.TaskArn?.Split('/').Last(), t.LastStatus, t.TaskDefinitionArn?.Split('/').Last(), AwsOutput.Date(t.StartedAt),
                }).ToList(),
                [Col.Code("Task ID"), Col.Status("Status", AwsOutput.EcsTaskTones), Col.Text("Definition"), Col.DateTime("Started")],
                textRows: tasks.Select(t => new[]
                {
                    t.TaskArn?.Split('/').Last() ?? "(unknown)",
                    t.LastStatus ?? "(unknown)",
                    t.TaskDefinitionArn?.Split('/').Last() ?? "(unknown)",
                    AwsOutput.DateText(t.StartedAt, "yyyy-MM-dd HH:mm:ss", "(not started)"),
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list ECS tasks: {ex.Message}");
        }
    }
}

/// <summary>
/// Parent processor for ECS commands, aggregating clusters, services, and tasks sub-commands.
/// </summary>
public class EcsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "ecs";

    /// <inheritdoc />
    public override string Description { get; set; } = "AWS ECS operations — clusters, services, tasks";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="EcsProcessor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public EcsProcessor(AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new EcsClustersProcessor(credentialManager),
            new EcsServicesProcessor(credentialManager),
            new EcsTasksProcessor(credentialManager),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws ecs", Description, Processors);
}
