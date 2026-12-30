using Amazon.EC2;
using Amazon.EC2.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Handles the "ec2 list" command to list all EC2 instances with key details.
/// </summary>
internal class Ec2ListProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "list";

    /// <inheritdoc />
    public override string Description { get; set; } = "List all EC2 instances";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="Ec2ListProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the EC2 client.</param>
    public Ec2ListProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, then a table Instance ID (code), Name, State (status), Type, Public IP; a row describes
    /// the instance.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonEC2Client>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing instances ...",
                () => client.DescribeInstancesAsync(new DescribeInstancesRequest(), cancellationToken));
            var instances = (response.Reservations ?? []).SelectMany(res => res.Instances ?? []).ToList();

            if (instances.Count == 0)
            {
                output.Info("No instances found.");
                return 0;
            }

            static string? NameOf(Instance inst) => inst.Tags?.FirstOrDefault(t => t.Key == "Name")?.Value;

            return AwsOutput.WriteList(output, command, instances,
                instances.Select(inst => new object?[]
                {
                    inst.InstanceId, NameOf(inst), inst.State?.Name?.Value, inst.InstanceType?.Value, inst.PublicIpAddress,
                }).ToList(),
                [
                    Col.Code("Instance ID"), Col.Text("Name"), Col.Status("State", AwsOutput.Ec2StateTones),
                    Col.Text("Type"), Col.Text("Public IP"),
                ],
                instances.Select(inst => string.IsNullOrEmpty(inst.InstanceId) ? null : $"aws ec2 describe {inst.InstanceId}").ToList(),
                textRows: instances.Select(inst => new[]
                {
                    inst.InstanceId ?? "(unknown)",
                    NameOf(inst) ?? "(none)",
                    inst.State?.Name?.Value ?? "(unknown)",
                    inst.InstanceType?.Value ?? "(unknown)",
                    inst.PublicIpAddress ?? "(none)",
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list instances: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "ec2 describe" command to show detailed information about a specific EC2 instance.
/// </summary>
internal class Ec2DescribeProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "describe";

    /// <inheritdoc />
    public override string Description { get; set; } = "Describe an EC2 instance";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="Ec2DescribeProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the EC2 client.</param>
    public Ec2DescribeProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, a heading (the Name tag, else the id), a key-value of the instance (State a status,
    /// Launch Time a datetime), then actions Start (stopped) or Stop and Reboot (running).
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var instanceId = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(instanceId))
            return AwsOutput.Error(output, "Instance ID is required. Usage: ec2 describe <instance-id>");

        try
        {
            var client = AwsOutput.Client<AmazonEC2Client>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, $"Describing instance {instanceId} ...",
                () => client.DescribeInstancesAsync(new DescribeInstancesRequest { InstanceIds = [instanceId] }, cancellationToken));

            var inst = (response.Reservations ?? []).SelectMany(res => res.Instances ?? []).FirstOrDefault();
            if (inst == null)
                return AwsOutput.Error(output, $"Instance \"{instanceId}\" not found.");

            var name = inst.Tags?.FirstOrDefault(t => t.Key == "Name")?.Value;
            var state = inst.State?.Name?.Value;
            var sgList = inst.SecurityGroups is { Count: > 0 }
                ? string.Join(", ", inst.SecurityGroups.Select(sg => $"{sg.GroupId} ({sg.GroupName})"))
                : "(none)";

            output.Heading(name ?? inst.InstanceId ?? instanceId, icon: CliIcons.Server);
            output.KeyValue(
            [
                new KeyValuePair<string, object?>("Instance ID", inst.InstanceId ?? "(unknown)"),
                new KeyValuePair<string, object?>("Name", name ?? "(none)"),
                new KeyValuePair<string, object?>("State", CliTyped.Status(state, AwsOutput.Ec2StateTones)),
                new KeyValuePair<string, object?>("Type", inst.InstanceType?.Value ?? "(unknown)"),
                new KeyValuePair<string, object?>("Availability Zone", inst.Placement?.AvailabilityZone ?? "(unknown)"),
                new KeyValuePair<string, object?>("Public IP", inst.PublicIpAddress ?? "(none)"),
                new KeyValuePair<string, object?>("Private IP", inst.PrivateIpAddress ?? "(none)"),
                new KeyValuePair<string, object?>("Launch Time", CliTyped.DateTime(AwsOutput.Date(inst.LaunchTime))),
                new KeyValuePair<string, object?>("Security Groups", sgList),
            ]);

            var id = inst.InstanceId ?? instanceId;
            if (state == "stopped")
            {
                output.Actions([new CliAction { Label = "Start", Command = $"aws ec2 start {id}" }]);
            }
            else if (state == "running")
            {
                output.Actions(
                [
                    new CliAction { Label = "Stop", Command = $"aws ec2 stop {id}", Tone = CliTones.Error },
                    new CliAction { Label = "Reboot", Command = $"aws ec2 reboot {id}" },
                ]);
            }
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to describe instance: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "ec2 start" command to start a stopped EC2 instance.
/// </summary>
internal class Ec2StartProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "start";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Start an EC2 instance";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="Ec2StartProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the EC2 client.</param>
    public Ec2StartProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a success text. Not destructive: no confirm.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var instanceId = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(instanceId))
            return AwsOutput.Error(output, "Instance ID is required. Usage: ec2 start <instance-id>");

        try
        {
            var client = AwsOutput.Client<AmazonEC2Client>(_credentialManager, command);
            await AwsOutput.WithProgress(output, command, $"Starting instance {instanceId} ...",
                () => client.StartInstancesAsync(new StartInstancesRequest { InstanceIds = [instanceId] }, cancellationToken));
            output.Success($"Starting instance {instanceId}... done");
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to start instance: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "ec2 stop" command to stop a running EC2 instance, with optional dry-run support.
/// </summary>
internal class Ec2StopProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "stop";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Stop an EC2 instance";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.DryRunParameter("Preview without stopping"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
        AwsOutput.YesParameter("Stop without asking"),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="Ec2StopProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the EC2 client.</param>
    public Ec2StopProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: <c>--dry-run</c> a warning; otherwise asks <c>Stop instance &lt;id&gt;?</c> (flag <c>yes</c>, also
    /// <c>-y</c>), a progress, a success text.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var instanceId = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(instanceId))
            return AwsOutput.Error(output, "Instance ID is required. Usage: ec2 stop <instance-id>");

        if (AwsOutput.IsDryRun(command))
        {
            output.Warning($"[DRY RUN] Would stop instance {instanceId}");
            return 0;
        }

        if (!await AwsOutput.ConfirmDestructive(command, output, $"Stop instance {instanceId}?"))
        {
            output.Info("Not stopped.");
            return 0;
        }

        try
        {
            var client = AwsOutput.Client<AmazonEC2Client>(_credentialManager, command);
            await AwsOutput.WithProgress(output, command, $"Stopping instance {instanceId} ...",
                () => client.StopInstancesAsync(new StopInstancesRequest { InstanceIds = [instanceId] }, cancellationToken));
            output.Success($"Stopping instance {instanceId}... done");
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to stop instance: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "ec2 reboot" command to reboot an EC2 instance, with optional dry-run support.
/// </summary>
internal class Ec2RebootProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "reboot";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Reboot an EC2 instance";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.DryRunParameter("Preview without rebooting"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="Ec2RebootProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the EC2 client.</param>
    public Ec2RebootProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: <c>--dry-run</c> a warning; otherwise a progress and a success text. Not destructive: no confirm.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var instanceId = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(instanceId))
            return AwsOutput.Error(output, "Instance ID is required. Usage: ec2 reboot <instance-id>");

        if (AwsOutput.IsDryRun(command))
        {
            output.Warning($"[DRY RUN] Would reboot instance {instanceId}");
            return 0;
        }

        try
        {
            var client = AwsOutput.Client<AmazonEC2Client>(_credentialManager, command);
            await AwsOutput.WithProgress(output, command, $"Rebooting instance {instanceId} ...",
                () => client.RebootInstancesAsync(new RebootInstancesRequest { InstanceIds = [instanceId] }, cancellationToken));
            output.Success($"Rebooting instance {instanceId}... done");
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to reboot instance: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "ec2 sg list" command to list all EC2 security groups.
/// </summary>
internal class Ec2SgListProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "list";

    /// <inheritdoc />
    public override string Description { get; set; } = "List all security groups";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="Ec2SgListProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the EC2 client.</param>
    public Ec2SgListProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table Group ID (code), Group Name, VPC ID (code), Description.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonEC2Client>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing security groups ...",
                () => client.DescribeSecurityGroupsAsync(new DescribeSecurityGroupsRequest(), cancellationToken));
            var groups = response.SecurityGroups ?? [];

            if (groups.Count == 0)
            {
                output.Info("No security groups found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, groups,
                groups.Select(sg => new object?[] { sg.GroupId, sg.GroupName, sg.VpcId, sg.Description }).ToList(),
                [Col.Code("Group ID"), Col.Text("Group Name"), Col.Code("VPC ID"), Col.Text("Description")],
                textRows: groups.Select(sg => new[]
                {
                    sg.GroupId ?? "(unknown)",
                    sg.GroupName ?? "(unknown)",
                    sg.VpcId ?? "(none)",
                    sg.Description ?? "(none)",
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list security groups: {ex.Message}");
        }
    }
}

/// <summary>
/// Parent processor for the "ec2 sg" command group, aggregating security group sub-commands.
/// </summary>
internal class Ec2SgProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "sg";

    /// <inheritdoc />
    public override string Description { get; set; } = "EC2 security group operations";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="Ec2SgProcessor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public Ec2SgProcessor(AwsCredentialManager credentialManager)
    {
        Processors = [new Ec2SgListProcessor(credentialManager)];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws ec2 sg", Description, Processors);
}

/// <summary>
/// Parent processor for EC2 commands, aggregating instance and security group sub-commands.
/// </summary>
public class Ec2Processor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "ec2";

    /// <inheritdoc />
    public override string Description { get; set; } = "Amazon EC2 operations — manage instances and security groups";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="Ec2Processor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public Ec2Processor(AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new Ec2ListProcessor(credentialManager),
            new Ec2DescribeProcessor(credentialManager),
            new Ec2StartProcessor(credentialManager),
            new Ec2StopProcessor(credentialManager),
            new Ec2RebootProcessor(credentialManager),
            new Ec2SgProcessor(credentialManager),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws ec2", Description, Processors);
}
