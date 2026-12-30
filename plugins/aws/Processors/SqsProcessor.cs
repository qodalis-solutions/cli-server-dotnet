using Amazon.SQS;
using Amazon.SQS.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Handles the "sqs list" command to list all SQS queue URLs.
/// </summary>
internal class SqsListProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "list";

    /// <inheritdoc />
    public override string Description { get; set; } = "List SQS queues";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="SqsListProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the SQS client.</param>
    public SqsListProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a table Name (the URL's last segment), URL (code).</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var client = AwsOutput.Client<AmazonSQSClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Listing SQS queues ...",
                () => client.ListQueuesAsync(new ListQueuesRequest(), cancellationToken));
            var queueUrls = response.QueueUrls ?? [];

            if (queueUrls.Count == 0)
            {
                output.Info("No SQS queues found.");
                return 0;
            }

            return AwsOutput.WriteList(output, command, queueUrls,
                queueUrls.Select(url => new object?[] { url.Split('/').Last(), url }).ToList(),
                [Col.Text("Name"), Col.Code("URL")],
                textItems: queueUrls.ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list SQS queues: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "sqs send" command to send a message to an SQS queue.
/// </summary>
internal class SqsSendProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "send";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Send a message to an SQS queue";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.Param("message", "-m", "Message body to send", required: true),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="SqsSendProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the SQS client.</param>
    public SqsSendProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a success text with the MessageId. Not destructive: no confirm.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var queueUrl = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(queueUrl))
            return AwsOutput.Error(output, "Queue URL is required. Usage: sqs send <queue-url> --message <body>");

        var messageBody = AwsOutput.Arg(command, "message");
        if (string.IsNullOrEmpty(messageBody))
            return AwsOutput.Error(output, "--message is required. Usage: sqs send <queue-url> --message <body>");

        try
        {
            var client = AwsOutput.Client<AmazonSQSClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Sending the message ...",
                () => client.SendMessageAsync(new SendMessageRequest { QueueUrl = queueUrl, MessageBody = messageBody }, cancellationToken));
            output.Success($"Message sent successfully. MessageId: {response.MessageId}");
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to send message: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "sqs receive" command to receive messages from an SQS queue.
/// </summary>
internal class SqsReceiveProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "receive";

    /// <inheritdoc />
    public override string Description { get; set; } = "Receive messages from an SQS queue";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.Param("max", "-n", "Maximum number of messages to receive (default: 1)", CommandParameterType.Number, "1"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
        AwsOutput.OutputParameter("Output format (table|json)"),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="SqsReceiveProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the SQS client.</param>
    public SqsReceiveProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: a progress, then a table Message ID (code), Body; <c>--output json</c> the messages (MessageId,
    /// ReceiptHandle, Body) as before. Not destructive: no confirm.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var queueUrl = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(queueUrl))
            return AwsOutput.Error(output, "Queue URL is required. Usage: sqs receive <queue-url>");

        var max = AwsOutput.Int(command, "max", 1);

        try
        {
            var client = AwsOutput.Client<AmazonSQSClient>(_credentialManager, command);
            var response = await AwsOutput.WithProgress(output, command, "Receiving messages ...",
                () => client.ReceiveMessageAsync(new ReceiveMessageRequest { QueueUrl = queueUrl, MaxNumberOfMessages = max }, cancellationToken));
            var messages = response.Messages ?? [];

            if (messages.Count == 0)
            {
                output.Info("No messages available in the queue.");
                return 0;
            }

            return AwsOutput.WriteList(output, command,
                messages.Select(msg => new { msg.MessageId, msg.ReceiptHandle, msg.Body }).ToArray(),
                messages.Select(msg => new object?[] { msg.MessageId, msg.Body }).ToList(),
                [Col.Code("Message ID"), Col.Text("Body")],
                textRows: messages.Select(msg => new[] { msg.MessageId ?? "", msg.Body ?? "" }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to receive messages: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "sqs purge" command to delete all messages from an SQS queue, with optional dry-run support.
/// </summary>
internal class SqsPurgeProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "purge";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Purge all messages from an SQS queue";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.DryRunParameter("Show what would be purged without actually purging"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
        AwsOutput.YesParameter("Purge without asking"),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="SqsPurgeProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the SQS client.</param>
    public SqsPurgeProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: <c>--dry-run</c> a warning; otherwise asks <c>Purge all messages from &lt;url&gt;?</c> (flag
    /// <c>yes</c>, also <c>-y</c>), a progress, a success text.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var queueUrl = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(queueUrl))
            return AwsOutput.Error(output, "Queue URL is required. Usage: sqs purge <queue-url>");

        if (AwsOutput.IsDryRun(command))
        {
            output.Warning($"[dry-run] Would purge all messages from queue: {queueUrl}");
            return 0;
        }

        if (!await AwsOutput.ConfirmDestructive(command, output, $"Purge all messages from {queueUrl}?"))
        {
            output.Info("Not purged.");
            return 0;
        }

        try
        {
            var client = AwsOutput.Client<AmazonSQSClient>(_credentialManager, command);
            await AwsOutput.WithProgress(output, command, $"Purging {queueUrl} ...",
                () => client.PurgeQueueAsync(new PurgeQueueRequest { QueueUrl = queueUrl }, cancellationToken));
            output.Success($"Queue purged successfully: {queueUrl}");
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to purge queue: {ex.Message}");
        }
    }
}

/// <summary>
/// Parent processor for SQS commands, aggregating list, send, receive, and purge sub-commands.
/// </summary>
public class SqsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "sqs";

    /// <inheritdoc />
    public override string Description { get; set; } = "AWS SQS operations — list, send, receive, purge";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="SqsProcessor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public SqsProcessor(AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new SqsListProcessor(credentialManager),
            new SqsSendProcessor(credentialManager),
            new SqsReceiveProcessor(credentialManager),
            new SqsPurgeProcessor(credentialManager),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws sqs", Description, Processors);
}
