using Amazon.SimpleNotificationService;
using Amazon.SimpleNotificationService.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Handles the "sns topics" command to list all SNS topics.
/// </summary>
internal class SnsTopicsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "topics";

    /// <inheritdoc />
    public override string Description { get; set; } = "List SNS topics";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="SnsTopicsProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the SNS client.</param>
    public SnsTopicsProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, then a table Name (after the last <c>:</c> of the ARN), Topic ARN (code); a row lists
    /// the topic's subscriptions.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonSimpleNotificationServiceClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing SNS topics ...",
                () => client.ListTopicsAsync(new ListTopicsRequest(), cancellationToken));
            var topics = response.Topics ?? [];

            if (topics.Count == 0)
            {
                output.Info("No SNS topics found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, topics,
                topics.Select(t => new object?[] { t.TopicArn?.Split(':').Last(), t.TopicArn }).ToList(),
                [Col.Text("Name"), Col.Code("Topic ARN")],
                topics.Select(t => string.IsNullOrEmpty(t.TopicArn) ? null : $"aws sns subscriptions {t.TopicArn}").ToList(),
                textItems: topics.Select(t => t.TopicArn ?? "(unknown)").ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list SNS topics: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "sns publish" command to publish a message to an SNS topic.
/// </summary>
internal class SnsPublishProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "publish";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Publish a message to an SNS topic";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.Param("message", "-m", "Message to publish", required: true),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="SnsPublishProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the SNS client.</param>
    public SnsPublishProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a success text with the MessageId. Not destructive: no confirm.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var topicArn = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(topicArn))
            return AwsOutput.Error(output, "Topic ARN is required. Usage: sns publish <topic-arn> --message <message>");

        var message = AwsOutput.Arg(command, "message");
        if (string.IsNullOrEmpty(message))
            return AwsOutput.Error(output, "--message is required. Usage: sns publish <topic-arn> --message <message>");

        try
        {
            var client = AwsOutput.Client<AmazonSimpleNotificationServiceClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, $"Publishing to {topicArn} ...",
                () => client.PublishAsync(new PublishRequest { TopicArn = topicArn, Message = message }, cancellationToken));
            output.Success($"Message published successfully. MessageId: {response.MessageId ?? "(unknown)"}");
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to publish message: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "sns subscriptions" command to list SNS subscriptions, optionally filtered by topic ARN.
/// </summary>
internal class SnsSubscriptionsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "subscriptions";

    /// <inheritdoc />
    public override bool? AcceptsRawInput { get; set; } = true;

    /// <inheritdoc />
    public override string Description { get; set; } = "List SNS subscriptions (optionally filtered by topic ARN)";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="SnsSubscriptionsProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the SNS client.</param>
    public SnsSubscriptionsProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table Subscription ARN (code), Protocol, Endpoint, Topic ARN (code).</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var topicArn = QdValueHelpers.GetPositionalText(command);

        try
        {
            var client = AwsOutput.Client<AmazonSimpleNotificationServiceClient>(_credentialManager, command);
            var subscriptions = await AwsOutput.WithProgress(output, command, "Listing SNS subscriptions ...", async () =>
            {
                if (!string.IsNullOrEmpty(topicArn))
                {
                    var byTopic = await client.ListSubscriptionsByTopicAsync(new ListSubscriptionsByTopicRequest { TopicArn = topicArn }, cancellationToken);
                    return byTopic.Subscriptions ?? new List<Subscription>();
                }
                var all = await client.ListSubscriptionsAsync(new ListSubscriptionsRequest(), cancellationToken);
                return all.Subscriptions ?? new List<Subscription>();
            });

            if (subscriptions.Count == 0)
            {
                output.Info("No SNS subscriptions found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, subscriptions,
                subscriptions.Select(s => new object?[] { s.SubscriptionArn, s.Protocol, s.Endpoint, s.TopicArn }).ToList(),
                [Col.Code("Subscription ARN"), Col.Text("Protocol"), Col.Text("Endpoint"), Col.Code("Topic ARN")],
                textRows: subscriptions.Select(s => new[]
                {
                    s.SubscriptionArn ?? "(unknown)",
                    s.Protocol ?? "(unknown)",
                    s.Endpoint ?? "(unknown)",
                    s.TopicArn ?? "(unknown)",
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list SNS subscriptions: {ex.Message}");
        }
    }
}

/// <summary>
/// Parent processor for SNS commands, aggregating topics, publish, and subscriptions sub-commands.
/// </summary>
public class SnsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "sns";

    /// <inheritdoc />
    public override string Description { get; set; } = "AWS SNS operations — topics, publish, subscriptions";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="SnsProcessor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public SnsProcessor(AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new SnsTopicsProcessor(credentialManager),
            new SnsPublishProcessor(credentialManager),
            new SnsSubscriptionsProcessor(credentialManager),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws sns", Description, Processors);
}
