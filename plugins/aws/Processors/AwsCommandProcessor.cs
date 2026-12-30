using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Handles the "aws configure set" command to persist AWS credentials and region.
/// </summary>
internal class AwsConfigureSetProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "set";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Set AWS credentials and region";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "key",
            Aliases = ["-k"],
            Description = "AWS access key ID",
            Type = CommandParameterType.String,
        },
        new CliCommandParameterDescriptor
        {
            Name = "secret",
            Aliases = ["-s"],
            Description = "AWS secret access key",
            Type = CommandParameterType.String,
        },
        new CliCommandParameterDescriptor
        {
            Name = "region",
            Aliases = ["-r"],
            Description = "AWS region",
            Type = CommandParameterType.String,
        },
        new CliCommandParameterDescriptor
        {
            Name = "profile",
            Aliases = ["-p"],
            Description = "AWS profile name",
            Type = CommandParameterType.String,
            DefaultValue = "default",
        },
    ];

    private readonly AwsConfigService _configService;
    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="AwsConfigureSetProcessor"/>.
    /// </summary>
    /// <param name="configService">The AWS configuration service.</param>
    /// <param name="credentialManager">The credential manager whose cache is cleared on config changes.</param>
    public AwsConfigureSetProcessor(AwsConfigService configService, AwsCredentialManager credentialManager)
    {
        _configService = configService;
        _credentialManager = credentialManager;
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a success text, then an action Test the connection -> <c>aws status</c>.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var key = AwsOutput.Arg(command, "key");
        var secret = AwsOutput.Arg(command, "secret");
        var region = AwsOutput.Arg(command, "region");
        var profile = AwsOutput.Arg(command, "profile");

        if (key != null && secret != null)
        {
            _configService.SetCredentials(key, secret);
            _credentialManager.ClearCache();
        }
        else if (key != null || secret != null)
        {
            return Task.FromResult(AwsOutput.Error(output, "Both --key and --secret must be provided together."));
        }

        if (region != null)
        {
            _configService.SetRegion(region);
            _credentialManager.ClearCache();
        }

        if (profile != null)
        {
            _configService.SetProfile(profile);
            _credentialManager.ClearCache();
        }

        if (key == null && secret == null && region == null && profile == null)
        {
            return Task.FromResult(AwsOutput.Error(output, "Provide at least one of --key/--secret, --region, or --profile."));
        }

        output.Success("AWS configuration updated.");
        output.Actions([new CliAction { Label = "Test the connection", Command = "aws status" }]);
        return Task.FromResult(0);
    }
}

/// <summary>
/// Handles the "aws configure get" command to display the current AWS configuration with secrets masked.
/// </summary>
internal class AwsConfigureGetProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "get";

    /// <inheritdoc />
    public override string Description { get; set; } = "Show current AWS configuration (secrets masked)";

    private readonly AwsConfigService _configService;

    /// <summary>
    /// Initializes a new instance of <see cref="AwsConfigureGetProcessor"/>.
    /// </summary>
    /// <param name="configService">The AWS configuration service to read from.</param>
    public AwsConfigureGetProcessor(AwsConfigService configService) => _configService = configService;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a key-value Access Key ID, Secret Access Key, Region, Profile (texts, secrets masked).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var summary = _configService.GetConfigSummary();
        output.KeyValue(summary.Select(e => new KeyValuePair<string, object?>(e.Key, e.Value)));
        return Task.FromResult(0);
    }
}

/// <summary>
/// Handles the "aws configure profiles" command to list available AWS profiles from disk.
/// </summary>
internal class AwsConfigureProfilesProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "profiles";

    /// <inheritdoc />
    public override string Description { get; set; } = "List available AWS profiles from ~/.aws/credentials and ~/.aws/config";

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a table Profile (text), one row per profile, sorted.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var profiles = new SortedSet<string>(StringComparer.Ordinal);

        var credentialsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aws", "credentials");
        var configPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aws", "config");

        ParseProfiles(credentialsPath, @"^\[([^\]]+)\]", profiles);
        ParseProfiles(configPath, @"^\[(?:profile\s+)?([^\]]+)\]", profiles);

        if (profiles.Count == 0)
        {
            output.Info("No AWS profiles found in ~/.aws/credentials or ~/.aws/config.");
            return Task.FromResult(0);
        }

        output.Table(profiles.Select(p => new object?[] { p }).ToList(), [Col.Text("Profile")]);
        return Task.FromResult(0);
    }

    private static void ParseProfiles(string filePath, string pattern, SortedSet<string> profiles)
    {
        try
        {
            var content = File.ReadAllText(filePath);
            var regex = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.Multiline);
            foreach (System.Text.RegularExpressions.Match match in regex.Matches(content))
            {
                profiles.Add(match.Groups[1].Value.Trim());
            }
        }
        catch
        {
            // File doesn't exist or is unreadable -- skip
        }
    }
}

/// <summary>
/// Parent processor for the "aws configure" command group, aggregating set, get, and profiles sub-commands.
/// </summary>
internal class AwsConfigureProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "configure";

    /// <inheritdoc />
    public override string Description { get; set; } = "Manage AWS credentials and configuration";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="AwsConfigureProcessor"/> with its sub-command processors.
    /// </summary>
    /// <param name="configService">The AWS configuration service.</param>
    /// <param name="credentialManager">The credential manager for cache invalidation.</param>
    public AwsConfigureProcessor(AwsConfigService configService, AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new AwsConfigureSetProcessor(configService, credentialManager),
            new AwsConfigureGetProcessor(configService),
            new AwsConfigureProfilesProcessor(),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws configure", Description, Processors);
}

/// <summary>
/// Handles the "aws status" command to verify AWS connectivity using STS GetCallerIdentity.
/// </summary>
internal class AwsStatusProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "status";

    /// <inheritdoc />
    public override string Description { get; set; } = "Test AWS connectivity using STS GetCallerIdentity";

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="AwsStatusProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the STS client.</param>
    public AwsStatusProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, a success text, a key-value Account, Arn, UserId.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = _credentialManager.GetClient<AmazonSecurityTokenServiceClient>();
            var response = await AwsOutput.WithProgress(output, command, "Checking the AWS connection ...",
                () => client.GetCallerIdentityAsync(new GetCallerIdentityRequest(), cancellationToken));

            output.Success("AWS connection successful.");
            output.KeyValue(
            [
                new KeyValuePair<string, object?>("Account", response.Account ?? "(unknown)"),
                new KeyValuePair<string, object?>("Arn", response.Arn ?? "(unknown)"),
                new KeyValuePair<string, object?>("UserId", response.UserId ?? "(unknown)"),
            ]);
            return 0;
        }
        catch (Exception ex) when (
            ex.GetType().Name is "CredentialsProviderError" or "NoSuchKey" ||
            ex.Message?.Contains("Could not load credentials") == true ||
            ex.Message?.Contains("No credentials") == true)
        {
            return AwsOutput.Error(output,
                "No AWS credentials configured. Run \"aws configure set --key <key> --secret <secret>\" or set AWS_ACCESS_KEY_ID / AWS_SECRET_ACCESS_KEY environment variables.");
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"AWS status check failed: {ex.Message}");
        }
    }
}

/// <summary>
/// Root command processor for all AWS operations, registering service-specific sub-processors
/// (S3, EC2, Lambda, CloudWatch, SNS, SQS, ECS, DynamoDB, IAM).
/// </summary>
public class AwsCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "aws";

    /// <summary>Every sub-command; the changing ones also need <c>aws:write</c>.</summary>
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Read];

    /// <inheritdoc />
    public override string Description { get; set; } = "AWS cloud resource management";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    private readonly AwsConfigService _configService;
    private readonly AwsCredentialManager _credentialManager;

    /// <summary>The region, profile and credentials the commands use (<c>aws configure</c> changes them too).</summary>
    public AwsConfigService ConfigService => _configService;

    /// <summary>Drops the cached clients (after the configuration changed).</summary>
    public void ClearClients() => _credentialManager.ClearCache();

    /// <summary>
    /// Initializes a new instance of <see cref="AwsCommandProcessor"/> with all AWS service sub-processors.
    /// </summary>
    public AwsCommandProcessor()
    {
        _configService = new AwsConfigService();
        _credentialManager = new AwsCredentialManager(_configService);

        Processors =
        [
            new AwsConfigureProcessor(_configService, _credentialManager),
            new AwsStatusProcessor(_credentialManager),
            new S3Processor(_credentialManager),
            new Ec2Processor(_credentialManager),
            new LambdaProcessor(_credentialManager),
            new CloudWatchProcessor(_credentialManager),
            new SnsProcessor(_credentialManager),
            new SqsProcessor(_credentialManager),
            new EcsProcessor(_credentialManager),
            new DynamoDbProcessor(_credentialManager),
            new IamProcessor(_credentialManager),
        ];
    }

    /// <summary>The client factory (tests replace the clients with fakes).</summary>
    internal AwsCredentialManager CredentialManager => _credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a heading "AWS cloud resource management" and a table of the sub-commands.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws", Description, Processors);
}
