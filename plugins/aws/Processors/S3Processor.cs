using System.Globalization;
using Amazon.S3;
using Amazon.S3.Model;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Aws.Services;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Aws.Processors;

/// <summary>
/// Utility methods for S3 URI parsing and byte formatting.
/// </summary>
internal static class S3Helpers
{
    /// <summary>
    /// Parses an S3 URI (e.g., "s3://bucket/key") into its bucket and key components.
    /// </summary>
    /// <param name="uri">The S3 URI to parse.</param>
    /// <returns>A tuple of (Bucket, Key) if valid, or <c>null</c> if the URI format is invalid.</returns>
    public static (string Bucket, string Key)? ParseS3Uri(string uri)
    {
        var match = System.Text.RegularExpressions.Regex.Match(uri, @"^s3://([^/]+)/?(.*)$");
        if (!match.Success) return null;
        return (match.Groups[1].Value, match.Groups[2].Value);
    }

    /// <summary>
    /// Formats a byte count into a human-readable string (e.g., "1.5 MB"), invariant culture.
    /// </summary>
    /// <param name="bytes">The number of bytes.</param>
    /// <returns>A formatted string with the appropriate unit.</returns>
    public static string FormatBytes(long bytes)
    {
        if (bytes == 0) return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var i = (int)Math.Floor(Math.Log(bytes) / Math.Log(1024));
        return (bytes / Math.Pow(1024, i)).ToString("F1", CultureInfo.InvariantCulture) + " " + units[i];
    }
}

/// <summary>
/// Handles the "s3 ls" command to list S3 buckets or objects within a bucket.
/// </summary>
internal class S3LsProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "ls";

    /// <inheritdoc />
    public override bool? AcceptsRawInput { get; set; } = true;

    /// <inheritdoc />
    public override string Description { get; set; } = "List S3 buckets or objects in a bucket";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter(), AwsOutput.OutputParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="S3LsProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the S3 client.</param>
    public S3LsProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: without a value a progress and a table Name, Created (datetime) of the buckets (a row lists the
    /// bucket); with <c>s3://bucket[/prefix]</c> a table Last Modified (datetime), Size (bytes), Key of the objects
    /// (a row pre-signs the object).
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var value = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(value))
        {
            try
            {
                var client = AwsOutput.Client<AmazonS3Client>(_credentialManager, command);
                var response = await AwsOutput.WithProgress(output, command, "Listing buckets ...",
                    () => client.ListBucketsAsync(cancellationToken));
                var buckets = response.Buckets ?? [];

                if (buckets.Count == 0)
                {
                    output.Info("No buckets found.");
                    return 0;
                }

                return AwsOutput.WriteList(output, command, buckets,
                    buckets.Select(b => new object?[] { b.BucketName, AwsOutput.Date(b.CreationDate) }).ToList(),
                    [Col.Text("Name"), Col.DateTime("Created")],
                    buckets.Select(b => string.IsNullOrEmpty(b.BucketName) ? null : $"aws s3 ls s3://{b.BucketName}").ToList(),
                    textItems: buckets.Select(b => $"{AwsOutput.DateText(b.CreationDate, "yyyy-MM-dd")}  {b.BucketName}").ToList());
            }
            catch (Exception ex)
            {
                return AwsOutput.Error(output, $"Failed to list buckets: {ex.Message}");
            }
        }

        var parsed = S3Helpers.ParseS3Uri(value);
        if (parsed == null)
        {
            return AwsOutput.Error(output, $"Invalid S3 URI: \"{value}\". Expected format: s3://bucket[/prefix]");
        }

        var (bucket, prefix) = parsed.Value;
        try
        {
            var client = AwsOutput.Client<AmazonS3Client>(_credentialManager, command);
            var objects = await AwsOutput.WithProgress(output, command, $"Listing objects in s3://{bucket}/{prefix} ...", async () =>
            {
                var request = new ListObjectsV2Request
                {
                    BucketName = bucket,
                    Prefix = string.IsNullOrEmpty(prefix) ? null : prefix,
                };
                var all = new List<S3Object>();
                ListObjectsV2Response page;
                do
                {
                    page = await client.ListObjectsV2Async(request, cancellationToken);
                    all.AddRange(page.S3Objects ?? []);
                    request.ContinuationToken = page.NextContinuationToken;
                } while (page.IsTruncated);
                return all;
            });

            if (objects.Count == 0)
            {
                output.Info($"No objects found in s3://{bucket}/{prefix}");
                return 0;
            }

            return AwsOutput.WriteList(output, command, objects,
                objects.Select(o => new object?[] { AwsOutput.Date(o.LastModified), o.Size, o.Key }).ToList(),
                [Col.DateTime("Last Modified"), Col.Bytes("Size"), Col.Text("Key")],
                objects.Select(o => string.IsNullOrEmpty(o.Key) ? null : $"aws s3 presign s3://{bucket}/{o.Key}").ToList(),
                textRows: objects.Select(o => new[]
                {
                    AwsOutput.DateText(o.LastModified, "yyyy-MM-dd HH:mm:ss"),
                    S3Helpers.FormatBytes(o.Size),
                    o.Key ?? "",
                }).ToList());
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to list objects: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "s3 cp" command to copy objects between S3 locations (S3-to-S3 only).
/// </summary>
internal class S3CpProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "cp";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Copy objects between S3 locations (S3-to-S3 only)";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "dest",
            Aliases = ["-d"],
            Description = "Destination S3 URI (s3://bucket/key)",
            Type = CommandParameterType.String,
            Required = true,
        },
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="S3CpProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the S3 client.</param>
    public S3CpProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, then a success text. Not destructive: no confirm.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var source = QdValueHelpers.GetPositionalText(command);
        var dest = AwsOutput.Arg(command, "dest");

        if (string.IsNullOrEmpty(source))
            return AwsOutput.Error(output, "Source S3 URI is required. Usage: s3 cp <s3://bucket/key> --dest <s3://bucket/key>");

        if (string.IsNullOrEmpty(dest))
            return AwsOutput.Error(output, "Destination is required. Use --dest <s3://bucket/key>.");

        var srcParsed = S3Helpers.ParseS3Uri(source);
        if (srcParsed == null || string.IsNullOrEmpty(srcParsed.Value.Key))
            return AwsOutput.Error(output, $"Invalid source S3 URI: \"{source}\". Expected format: s3://bucket/key");

        var dstParsed = S3Helpers.ParseS3Uri(dest);
        if (dstParsed == null || string.IsNullOrEmpty(dstParsed.Value.Key))
            return AwsOutput.Error(output, $"Invalid destination S3 URI: \"{dest}\". Expected format: s3://bucket/key");

        try
        {
            var client = AwsOutput.Client<AmazonS3Client>(_credentialManager, command);
            await AwsOutput.WithProgress(output, command, $"Copying {source} to {dest} ...", () => client.CopyObjectAsync(new CopyObjectRequest
            {
                SourceBucket = srcParsed.Value.Bucket,
                SourceKey = srcParsed.Value.Key,
                DestinationBucket = dstParsed.Value.Bucket,
                DestinationKey = dstParsed.Value.Key,
            }, cancellationToken));
            output.Success($"Copied {source} to {dest}");
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to copy object: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "s3 rm" command to delete an S3 object, with optional dry-run support.
/// </summary>
internal class S3RmProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "rm";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Delete an S3 object";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.DryRunParameter("Preview without deleting"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
        AwsOutput.YesParameter("Delete without asking"),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="S3RmProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the S3 client.</param>
    public S3RmProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: <c>--dry-run</c> a warning; otherwise asks <c>Delete &lt;uri&gt;?</c> (flag <c>yes</c>, also
    /// <c>-y</c>), a progress, a success text.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var value = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(value))
            return AwsOutput.Error(output, "S3 URI is required. Usage: s3 rm <s3://bucket/key>");

        var parsed = S3Helpers.ParseS3Uri(value);
        if (parsed == null || string.IsNullOrEmpty(parsed.Value.Key))
            return AwsOutput.Error(output, $"Invalid S3 URI: \"{value}\". Expected format: s3://bucket/key");

        if (AwsOutput.IsDryRun(command))
        {
            output.Warning($"[DRY RUN] Would delete {value}");
            return 0;
        }

        if (!await AwsOutput.ConfirmDestructive(command, output, $"Delete {value}?"))
        {
            output.Info("Not deleted.");
            return 0;
        }

        try
        {
            var client = AwsOutput.Client<AmazonS3Client>(_credentialManager, command);
            await AwsOutput.WithProgress(output, command, $"Deleting {value} ...", () => client.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = parsed.Value.Bucket,
                Key = parsed.Value.Key,
            }, cancellationToken));
            output.Success($"Deleted {value}");
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to delete object: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "s3 mb" command to create a new S3 bucket.
/// </summary>
internal class S3MbProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "mb";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Create an S3 bucket";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [AwsOutput.RegionParameter(), AwsOutput.ProfileParameter()];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="S3MbProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the S3 client.</param>
    public S3MbProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: a progress, a success text, then an action List -> <c>aws s3 ls s3://&lt;name&gt;</c>.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var bucketName = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(bucketName))
            return AwsOutput.Error(output, "Bucket name is required. Usage: s3 mb <bucket-name>");

        try
        {
            var client = AwsOutput.Client<AmazonS3Client>(_credentialManager, command);
            await AwsOutput.WithProgress(output, command, $"Creating bucket {bucketName} ...",
                () => client.PutBucketAsync(new PutBucketRequest { BucketName = bucketName }, cancellationToken));
            output.Success($"Bucket \"{bucketName}\" created successfully.");
            output.Actions([new CliAction { Label = "List", Command = $"aws s3 ls s3://{bucketName}" }]);
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to create bucket: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "s3 rb" command to delete an S3 bucket, with optional dry-run support.
/// </summary>
internal class S3RbProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    /// <inheritdoc />
    public override string Command { get; set; } = "rb";

    /// <inheritdoc />
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [AwsPermissions.Write];

    /// <inheritdoc />
    public override string Description { get; set; } = "Delete an S3 bucket";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        AwsOutput.DryRunParameter("Preview without deleting"),
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
        AwsOutput.YesParameter("Delete the bucket without asking"),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="S3RbProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the S3 client.</param>
    public S3RbProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>
    /// Output v2: <c>--dry-run</c> a warning; otherwise asks <c>Delete bucket &lt;name&gt;?</c> (flag <c>yes</c>,
    /// also <c>-y</c>), a progress, a success text.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var bucketName = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(bucketName))
            return AwsOutput.Error(output, "Bucket name is required. Usage: s3 rb <bucket-name>");

        if (AwsOutput.IsDryRun(command))
        {
            output.Warning($"[DRY RUN] Would delete bucket \"{bucketName}\"");
            return 0;
        }

        if (!await AwsOutput.ConfirmDestructive(command, output, $"Delete bucket {bucketName}?"))
        {
            output.Info("Not deleted.");
            return 0;
        }

        try
        {
            var client = AwsOutput.Client<AmazonS3Client>(_credentialManager, command);
            await AwsOutput.WithProgress(output, command, $"Deleting bucket {bucketName} ...",
                () => client.DeleteBucketAsync(new DeleteBucketRequest { BucketName = bucketName }, cancellationToken));
            output.Success($"Bucket \"{bucketName}\" deleted successfully.");
            return 0;
        }
        catch (Exception ex)
        {
            return AwsOutput.Error(output, $"Failed to delete bucket: {ex.Message}");
        }
    }
}

/// <summary>
/// Handles the "s3 presign" command to generate a time-limited pre-signed URL for an S3 object.
/// </summary>
internal class S3PresignProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "presign";

    /// <inheritdoc />
    public override string Description { get; set; } = "Generate a pre-signed URL for an S3 object";

    /// <inheritdoc />
    public override bool? ValueRequired { get; set; } = true;

    /// <inheritdoc />
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "expires",
            Aliases = ["-e"],
            Description = "URL expiration in seconds (default: 3600)",
            Type = CommandParameterType.Number,
            DefaultValue = "3600",
        },
        AwsOutput.RegionParameter(),
        AwsOutput.ProfileParameter(),
    ];

    private readonly AwsCredentialManager _credentialManager;

    /// <summary>
    /// Initializes a new instance of <see cref="S3PresignProcessor"/>.
    /// </summary>
    /// <param name="credentialManager">The credential manager used to create the S3 client.</param>
    public S3PresignProcessor(AwsCredentialManager credentialManager) => _credentialManager = credentialManager;

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the pre-signed URL (a text), then an info text "Expires in &lt;n&gt; seconds." (signed locally, no progress).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        var value = QdValueHelpers.GetPositionalText(command);

        if (string.IsNullOrEmpty(value))
            return Task.FromResult(AwsOutput.Error(output, "S3 URI is required. Usage: s3 presign <s3://bucket/key>"));

        var parsed = S3Helpers.ParseS3Uri(value);
        if (parsed == null || string.IsNullOrEmpty(parsed.Value.Key))
            return Task.FromResult(AwsOutput.Error(output, $"Invalid S3 URI: \"{value}\". Expected format: s3://bucket/key"));

        var expiresIn = AwsOutput.Int(command, "expires", 3600);
        if (expiresIn <= 0)
            return Task.FromResult(AwsOutput.Error(output, "--expires must be a positive number of seconds."));

        try
        {
            var client = AwsOutput.Client<AmazonS3Client>(_credentialManager, command);
            var url = client.GetPreSignedURL(new GetPreSignedUrlRequest
            {
                BucketName = parsed.Value.Bucket,
                Key = parsed.Value.Key,
                Expires = DateTime.UtcNow.AddSeconds(expiresIn),
            });

            output.Text(url);
            output.Info($"Expires in {expiresIn.ToString(CultureInfo.InvariantCulture)} seconds.");
            return Task.FromResult(0);
        }
        catch (Exception ex)
        {
            return Task.FromResult(AwsOutput.Error(output, $"Failed to generate pre-signed URL: {ex.Message}"));
        }
    }
}

/// <summary>
/// Parent processor for S3 commands, aggregating ls, cp, rm, mb, rb, and presign sub-commands.
/// </summary>
public class S3Processor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override string Command { get; set; } = "s3";

    /// <inheritdoc />
    public override string Description { get; set; } = "Amazon S3 operations — list, copy, remove objects and buckets";

    /// <inheritdoc />
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>
    /// Initializes a new instance of <see cref="S3Processor"/> with its sub-command processors.
    /// </summary>
    /// <param name="credentialManager">The credential manager passed to child processors.</param>
    public S3Processor(AwsCredentialManager credentialManager)
    {
        Processors =
        [
            new S3LsProcessor(credentialManager),
            new S3CpProcessor(credentialManager),
            new S3RmProcessor(credentialManager),
            new S3MbProcessor(credentialManager),
            new S3RbProcessor(credentialManager),
            new S3PresignProcessor(credentialManager),
        ];
    }

    /// <inheritdoc />
    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken ct = default)
        => Task.FromResult(string.Empty);

    /// <summary>Output v2: the sub-commands (a heading and a table Command, Description).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        AwsOutput.WriteSubCommands(output, "aws s3", Description, Processors);
}
