using System.Text.Json;
using Amazon;
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.EC2;
using Amazon.EC2.Model;
using Amazon.ECS;
using Amazon.ECS.Model;
using Task = System.Threading.Tasks.Task;
using Amazon.IdentityManagement;
using Amazon.IdentityManagement.Model;
using Amazon.Lambda;
using Amazon.Lambda.Model;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Aws;
using Qodalis.Server.Plugin.Aws.Processors;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Config;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>
/// The aws plugin on output v2 (the Node server's reference, <c>docs/output-v2-commands.md</c> "aws plugin"): parent
/// commands, validation, dry runs, confirms, and the tables with fake AWS clients (no network).
/// </summary>
public sealed class AwsOutputTests : IAsyncLifetime
{
    private McpPlainHost _host = null!;
    private ICliCommandRegistry _registry = null!;
    private AwsCommandProcessor _aws = null!;

    private static readonly AWSCredentials Fake = new BasicAWSCredentials("AKIAFAKE", "secret");

    public async Task InitializeAsync()
    {
        _host = await McpPlainHost.StartAsync(qd => qd.AddModule(new AwsModule()));
        _registry = _host.Host.Services.GetRequiredService<ICliCommandRegistry>();
        _aws = (AwsCommandProcessor)_registry.FindProcessor("aws")!;
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private Task<(int ExitCode, string Text)> Plain(string line) => ConfigCommands.PlainAsync(_host.Client, _registry, line);

    private Task<OutputCommands.Result> Stream(string line, Func<JsonElement, object?>? answer = null) =>
        OutputCommands.StreamAsync(_host.Client, _registry, line, answer);

    private void Use(AmazonServiceClient client) => _aws.CredentialManager.UseClient(client);

    private static string Rows(TableOutput table) => JsonSerializer.Serialize(table.Rows);

    // Parent commands

    [Fact]
    public async Task Aws_Alone_HeadingAndTheSubCommands()
    {
        var result = await Stream("aws");
        Assert.Equal(0, result.ExitCode);
        var heading = Assert.IsType<HeadingOutput>(result.Blocks[0]);
        Assert.Equal("AWS cloud resource management", heading.Text);
        Assert.Equal("server", heading.Icon);
        Assert.Null(heading.Level);
        var table = Assert.IsType<TableOutput>(result.Blocks[1]);
        Assert.Equal(["Command", "Description"], table.Headers);
        Assert.Equal(["command code", "description text"], table.Columns!.Select(c => $"{c.Key} {c.Type}"));
        Assert.Equal(["configure", "status", "s3", "ec2", "lambda", "cloudwatch", "sns", "sqs", "ecs", "dynamodb", "iam"],
            table.Rows.Select(r => ((JsonElement)r[0]!).GetString()));
        Assert.Equal(["aws configure", "aws status", "aws s3", "aws ec2", "aws lambda", "aws cloudwatch", "aws sns", "aws sqs", "aws ecs", "aws dynamodb", "aws iam"],
            table.RowCommands!);

        var plain = await Plain("aws");
        Assert.StartsWith("AWS cloud resource management\nCommand | Description\nconfigure | Manage AWS credentials and configuration\n", plain.Text);
    }

    [Fact]
    public async Task Parents_RowCommandsOnlyForSubCommandsWithoutAValue()
    {
        var s3 = await Stream("aws s3");
        Assert.Equal("Amazon S3 operations — list, copy, remove objects and buckets", ((HeadingOutput)s3.Blocks[0]).Text);
        Assert.Equal(["aws s3 ls", null, null, null, null, null], ((TableOutput)s3.Blocks[1]).RowCommands!);

        var sg = await Stream("aws ec2 sg");
        Assert.Equal("EC2 security group operations", ((HeadingOutput)sg.Blocks[0]).Text);
        Assert.Equal(["aws ec2 sg list"], ((TableOutput)sg.Blocks[1]).RowCommands!);

        var ec2 = await Stream("aws ec2");
        Assert.Equal(["aws ec2 list", null, null, null, null, "aws ec2 sg"], ((TableOutput)ec2.Blocks[1]).RowCommands!);

        foreach (var (line, description) in new[]
        {
            ("aws configure", "Manage AWS credentials and configuration"),
            ("aws lambda", "AWS Lambda operations — list, invoke, and view logs"),
            ("aws cloudwatch", "Amazon CloudWatch — alarms, logs, and metrics"),
            ("aws sns", "AWS SNS operations — topics, publish, subscriptions"),
            ("aws sqs", "AWS SQS operations — list, send, receive, purge"),
            ("aws ecs", "AWS ECS operations — clusters, services, tasks"),
            ("aws dynamodb", "AWS DynamoDB operations — tables, describe, scan, query"),
            ("aws iam", "AWS IAM operations — users, roles, policies"),
        })
        {
            var (code, text) = await Plain(line);
            Assert.Equal(0, code);
            Assert.StartsWith($"{description}\nCommand | Description\n", text);
        }
    }

    // configure

    [Fact]
    public async Task ConfigureSet_SuccessAndTheTestAction_ErrorsGainThePrefix()
    {
        var ok = await Stream("aws configure set --region eu-north-1");
        Assert.Equal(0, ok.ExitCode);
        Assert.Equal("AWS configuration updated.", ((TextOutput)ok.Blocks[0]).Value);
        Assert.Equal("success", ((TextOutput)ok.Blocks[0]).Style);
        var action = Assert.Single(((ActionsOutput)ok.Blocks[1]).Items);
        Assert.Equal(("Test the connection", "aws status"), (action.Label, action.Command));

        Assert.Equal((1, "Error: Both --key and --secret must be provided together."), await Plain("aws configure set --key AKIA1234"));

        var get = await Plain("aws configure get");
        Assert.Equal((0, "Access Key ID: (not set)\nSecret Access Key: (not set)\nRegion: eu-north-1\nProfile: default"), get);
    }

    // status

    [Fact]
    public async Task Status_ProgressSuccessAndIdentity_OrTheError()
    {
        Use(new FakeSts(new GetCallerIdentityResponse { Account = "123456789012", Arn = "arn:aws:iam::123456789012:user/me", UserId = "AIDA" }));
        var (code, text) = await Plain("aws status");
        Assert.Equal(0, code);
        Assert.Equal("Checking the AWS connection ...\nAWS connection successful.\nAccount: 123456789012\nArn: arn:aws:iam::123456789012:user/me\nUserId: AIDA", text);

        Use(new FakeSts(null));
        var failed = await Stream("aws status");
        Assert.Equal(1, failed.ExitCode);
        var progress = Assert.IsType<ProgressOutput>(failed.Blocks[0]);
        Assert.Equal(("progress-1", true, "error"), (progress.Id, progress.Done, progress.Tone));
        Assert.Equal("Error: AWS status check failed: boom", ((TextOutput)failed.Blocks[1]).Value);
        Assert.Equal("error", ((TextOutput)failed.Blocks[1]).Style);
    }

    // s3

    [Fact]
    public async Task S3Ls_BucketsTable_RowCommands_JsonAndText()
    {
        var s3 = new FakeS3();
        s3.Buckets.Add(new S3Bucket { BucketName = "photos", CreationDate = new DateTime(2024, 1, 15, 10, 0, 0, DateTimeKind.Utc) });
        Use(s3);

        var result = await Stream("aws s3 ls");
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Listing buckets ...", ((ProgressOutput)result.Blocks[0]).Label);
        var table = Assert.IsType<TableOutput>(result.Blocks[1]);
        Assert.Equal(["name text", "created datetime"], table.Columns!.Select(c => $"{c.Key} {c.Type}"));
        Assert.Equal("[[\"photos\",\"2024-01-15T10:00:00.000Z\"]]", Rows(table));
        Assert.Equal(["aws s3 ls s3://photos"], table.RowCommands!);

        Assert.Equal((0, "Listing buckets ...\nName | Created\nphotos | 2024-01-15T10:00:00.000Z"), await Plain("aws s3 ls"));

        var text = await Stream("aws s3 ls --output text");
        var list = Assert.IsType<ListOutput>(Assert.Single(text.Blocks));
        Assert.Equal(["2024-01-15  photos"], list.Items);

        var json = await Stream("aws s3 ls -o json");
        Assert.IsType<JsonOutput>(Assert.Single(json.Blocks));

        s3.Buckets.Clear();
        var empty = await Stream("aws s3 ls");
        Assert.Equal("No buckets found.", ((TextOutput)empty.Blocks[^1]).Value);
        Assert.Equal("info", ((TextOutput)empty.Blocks[^1]).Style);
    }

    [Fact]
    public async Task S3Ls_Objects_BytesAndPresignRowCommands_InvalidUri()
    {
        var s3 = new FakeS3();
        s3.Objects.Add(new S3Object { Key = "a/b.txt", Size = 1536, LastModified = new DateTime(2024, 2, 1, 8, 30, 0, DateTimeKind.Utc) });
        Use(s3);

        var result = await Stream("aws s3 ls s3://photos/a/");
        Assert.Equal("Listing objects in s3://photos/a/ ...", ((ProgressOutput)result.Blocks[0]).Label);
        var table = (TableOutput)result.Blocks[1];
        Assert.Equal(["lastModified datetime", "size bytes", "key text"], table.Columns!.Select(c => $"{c.Key} {c.Type}"));
        Assert.Equal("[[\"2024-02-01T08:30:00.000Z\",1536,\"a/b.txt\"]]", Rows(table));
        Assert.Equal(["aws s3 presign s3://photos/a/b.txt"], table.RowCommands!);

        var text = await Stream("aws s3 ls s3://photos --output text");
        Assert.Equal("2024-02-01 08:30:00\t1.5 KB\ta/b.txt", ((TextOutput)Assert.Single(text.Blocks)).Value);

        Assert.Equal((1, "Error: Invalid S3 URI: \"photos\". Expected format: s3://bucket[/prefix]"), await Plain("aws s3 ls photos"));
    }

    [Fact]
    public async Task S3Rm_Validation_DryRun_Confirm()
    {
        var s3 = new FakeS3();
        Use(s3);

        Assert.Equal((1, "Error: Invalid S3 URI: \"s3://bucket\". Expected format: s3://bucket/key"), await Plain("aws s3 rm s3://bucket"));

        var dry = await Stream("aws s3 rm s3://b/k --dry-run");
        Assert.Equal(0, dry.ExitCode);
        Assert.Empty(dry.Prompts);
        Assert.Equal("[DRY RUN] Would delete s3://b/k", ((TextOutput)Assert.Single(dry.Blocks)).Value);
        Assert.Equal("warning", ((TextOutput)dry.Blocks[0]).Style);

        var declined = await Stream("aws s3 rm s3://b/k", _ => false);
        Assert.Equal(0, declined.ExitCode);
        var prompt = Assert.Single(declined.Prompts);
        Assert.Equal("confirm", prompt.GetProperty("kind").GetString());
        Assert.Equal("Delete s3://b/k?", prompt.GetProperty("message").GetString());
        Assert.False(prompt.TryGetProperty("default", out var d) && d.ValueKind != JsonValueKind.Null);
        Assert.Equal("Not deleted.", declined.Text);
        Assert.Empty(s3.Deleted);

        var notInteractive = await Plain("aws s3 rm s3://b/k");
        Assert.Equal((1, "This command needs an answer (Delete s3://b/k?). Run it in an interactive terminal, or pass --yes"), notInteractive);
        Assert.Empty(s3.Deleted);

        var yes = await Plain("aws s3 rm s3://b/k --yes");
        Assert.Equal((0, "Deleting s3://b/k ...\nDeleted s3://b/k"), yes);
        Assert.Equal((0, "Deleting s3://b/k ...\nDeleted s3://b/k"), await Plain("aws s3 rm s3://b/k -y"));
        Assert.Equal(["b/k", "b/k"], s3.Deleted);

        var accepted = await Stream("aws s3 rm s3://b/k", _ => true);
        Assert.Equal(0, accepted.ExitCode);
        Assert.Equal("Deleted s3://b/k", ((TextOutput)accepted.Blocks[^1]).Value);

        s3.Fail = true;
        var failed = await Stream("aws s3 rm s3://b/k --yes");
        Assert.Equal(1, failed.ExitCode);
        Assert.Equal("error", ((ProgressOutput)failed.Blocks[0]).Tone);
        Assert.Equal("Error: Failed to delete object: boom", ((TextOutput)failed.Blocks[1]).Value);
    }

    [Fact]
    public async Task S3RbMbCpPresign()
    {
        var s3 = new FakeS3();
        Use(s3);

        Assert.Equal((0, "[DRY RUN] Would delete bucket \"old\""), await Plain("aws s3 rb old --dry-run"));
        var declined = await Stream("aws s3 rb old", _ => false);
        Assert.Equal("Delete bucket old?", Assert.Single(declined.Prompts).GetProperty("message").GetString());
        Assert.Equal("Not deleted.", declined.Text);
        Assert.Equal((1, "This command needs an answer (Delete bucket old?). Run it in an interactive terminal, or pass --yes"), await Plain("aws s3 rb old"));
        Assert.Equal((0, "Deleting bucket old ...\nBucket \"old\" deleted successfully."), await Plain("aws s3 rb old -y"));

        var mb = await Stream("aws s3 mb fresh");
        Assert.Equal("Creating bucket fresh ...", ((ProgressOutput)mb.Blocks[0]).Label);
        Assert.Equal("Bucket \"fresh\" created successfully.", ((TextOutput)mb.Blocks[1]).Value);
        Assert.Equal("aws s3 ls s3://fresh", Assert.Single(((ActionsOutput)mb.Blocks[2]).Items).Command);

        Assert.Equal((1, "Error: Destination is required. Use --dest <s3://bucket/key>."), await Plain("aws s3 cp s3://a/b"));
        Assert.Equal((0, "Copying s3://a/b to s3://c/d ...\nCopied s3://a/b to s3://c/d"), await Plain("aws s3 cp s3://a/b --dest s3://c/d"));

        var presign = await Stream("aws s3 presign s3://a/b.txt --expires 60");
        Assert.Equal(0, presign.ExitCode);
        Assert.StartsWith("https://", ((TextOutput)presign.Blocks[0]).Value);
        Assert.Null(((TextOutput)presign.Blocks[0]).Style);
        Assert.Equal(("Expires in 60 seconds.", "info"), (((TextOutput)presign.Blocks[1]).Value, ((TextOutput)presign.Blocks[1]).Style));
        Assert.Equal((1, "Error: --expires must be a positive number of seconds."), await Plain("aws s3 presign s3://a/b --expires -5"));
    }

    // ec2

    [Fact]
    public async Task Ec2_ListDescribeStop()
    {
        var ec2 = new FakeEc2();
        ec2.Instances.Add(new Instance
        {
            InstanceId = "i-1",
            State = new InstanceState { Name = InstanceStateName.Running },
            InstanceType = InstanceType.T3Micro,
            Tags = [new Amazon.EC2.Model.Tag { Key = "Name", Value = "web" }],
            LaunchTime = new DateTime(2024, 3, 1, 0, 0, 0, DateTimeKind.Utc),
            Placement = new Placement { AvailabilityZone = "eu-north-1a" },
        });
        Use(ec2);

        var list = await Stream("aws ec2 list");
        var table = (TableOutput)list.Blocks[1];
        Assert.Equal(["instanceId code", "name text", "state status", "type text", "publicIp text"], table.Columns!.Select(c => $"{c.Key} {c.Type}"));
        Assert.Equal("success", table.Columns![2].Tones!["running"]);
        Assert.Equal("[[\"i-1\",\"web\",\"running\",\"t3.micro\",null]]", Rows(table));
        Assert.Equal(["aws ec2 describe i-1"], table.RowCommands!);
        var json = Assert.IsType<JsonOutput>(Assert.Single((await Stream("aws ec2 list --output json")).Blocks));
        Assert.Contains("\"instanceId\":\"i-1\"", JsonSerializer.Serialize(json.Value));
        Assert.Equal("i-1\tweb\trunning\tt3.micro\t(none)", ((TextOutput)Assert.Single((await Stream("aws ec2 list -o text")).Blocks)).Value);

        var describe = await Stream("aws ec2 describe i-1");
        Assert.Equal("web", ((HeadingOutput)describe.Blocks[1]).Text);
        var kv = (KeyValueOutput)describe.Blocks[2];
        Assert.Equal("status", kv.Entries.Single(e => e.Key == "State").Type);
        Assert.Equal("2024-03-01T00:00:00.000Z", ((JsonElement)kv.Entries.Single(e => e.Key == "Launch Time").Value!).GetString());
        var actions = ((ActionsOutput)describe.Blocks[3]).Items;
        Assert.Equal(["Stop aws ec2 stop i-1 error", "Reboot aws ec2 reboot i-1 "], actions.Select(a => $"{a.Label} {a.Command} {a.Tone}"));

        Assert.Equal((0, "[DRY RUN] Would stop instance i-1"), await Plain("aws ec2 stop i-1 --dry-run"));
        var declined = await Stream("aws ec2 stop i-1", _ => false);
        Assert.Equal("Stop instance i-1?", Assert.Single(declined.Prompts).GetProperty("message").GetString());
        Assert.Equal("Not stopped.", declined.Text);
        Assert.Equal((1, "This command needs an answer (Stop instance i-1?). Run it in an interactive terminal, or pass --yes"), await Plain("aws ec2 stop i-1"));
        Assert.Empty(ec2.Stopped);
        Assert.Equal((0, "Stopping instance i-1 ...\nStopping instance i-1... done"), await Plain("aws ec2 stop i-1 --yes"));
        Assert.Equal(["i-1"], ec2.Stopped);

        // ec2 reboot is not destructive: no confirm
        Assert.Equal((0, "Rebooting instance i-1 ...\nRebooting instance i-1... done"), await Plain("aws ec2 reboot i-1"));
        Assert.Equal((1, "Error: Instance ID is required. Usage: ec2 describe <instance-id>"), await Plain("aws ec2 describe"));
    }

    // lambda, cloudwatch, sqs, ecs, dynamodb, iam

    [Fact]
    public async Task LambdaList_MemoryInBytes_LastModifiedAsIso()
    {
        Use(new FakeLambda(new FunctionConfiguration
        {
            FunctionName = "fn", Runtime = Runtime.Nodejs20X, MemorySize = 128, LastModified = "2024-01-15T10:00:00.000+0000",
        }));
        var table = (TableOutput)(await Stream("aws lambda list")).Blocks[1];
        Assert.Equal(["name text", "runtime text", "memory bytes", "lastModified datetime"], table.Columns!.Select(c => $"{c.Key} {c.Type}"));
        Assert.Equal("[[\"fn\",\"nodejs20.x\",134217728,\"2024-01-15T10:00:00.000Z\"]]", Rows(table));
        Assert.Equal(["aws lambda logs fn"], table.RowCommands!);
        Assert.Equal("fn\tnodejs20.x\t128\t2024-01-15T10:00:00.000+0000", ((TextOutput)Assert.Single((await Stream("aws lambda list -o text")).Blocks)).Value);
        Assert.IsType<JsonOutput>(Assert.Single((await Stream("aws lambda list -o json")).Blocks));
        Assert.Equal((1, "Error: --limit must be a positive number."), await Plain("aws lambda logs fn --limit 0"));
    }

    [Fact]
    public async Task CloudWatchAlarms_StatusTones()
    {
        Use(new FakeCloudWatch(new MetricAlarm { AlarmName = "cpu", StateValue = StateValue.ALARM, MetricName = "CPUUtilization", Namespace = "AWS/EC2" }));
        var result = await Stream("aws cloudwatch alarms");
        var table = (TableOutput)result.Blocks[1];
        Assert.Equal("error", table.Columns![1].Tones!["ALARM"]);
        Assert.Equal(["aws cloudwatch metrics AWS/EC2"], table.RowCommands!);
        Assert.Equal((0, "Listing alarms ...\nName | State | Metric | Namespace\ncpu | ALARM | CPUUtilization | AWS/EC2"), await Plain("aws cloudwatch alarms"));
    }

    [Fact]
    public async Task Sqs_ListReceivePurge()
    {
        var sqs = new FakeSqs();
        Use(sqs);
        var list = (TableOutput)(await Stream("aws sqs list")).Blocks[1];
        Assert.Equal("[[\"jobs\",\"https://sqs.eu-north-1.amazonaws.com/1/jobs\"]]", Rows(list));

        var receive = await Stream("aws sqs receive https://q/jobs");
        Assert.Equal("[[\"m-1\",\"hello\"]]", Rows((TableOutput)receive.Blocks[1]));
        var json = Assert.IsType<JsonOutput>(Assert.Single((await Stream("aws sqs receive https://q/jobs --output json")).Blocks));
        Assert.Contains("\"receiptHandle\":\"r-1\"", JsonSerializer.Serialize(json.Value));

        Assert.Equal((0, "[dry-run] Would purge all messages from queue: https://q/jobs"), await Plain("aws sqs purge https://q/jobs --dry-run"));
        var declined = await Stream("aws sqs purge https://q/jobs", _ => false);
        Assert.Equal("Purge all messages from https://q/jobs?", Assert.Single(declined.Prompts).GetProperty("message").GetString());
        Assert.Equal("Not purged.", declined.Text);
        Assert.Equal((1, "This command needs an answer (Purge all messages from https://q/jobs?). Run it in an interactive terminal, or pass --yes"),
            await Plain("aws sqs purge https://q/jobs"));
        Assert.Equal(0, sqs.Purged);
        Assert.Equal((0, "Purging https://q/jobs ...\nQueue purged successfully: https://q/jobs"), await Plain("aws sqs purge https://q/jobs -y"));
        Assert.Equal(1, sqs.Purged);
    }

    [Fact]
    public async Task EcsServices_TableAndTheTasksAction()
    {
        Use(new FakeEcs());
        var result = await Stream("aws ecs services prod");
        Assert.Equal("Listing ECS services in prod ...", ((ProgressOutput)result.Blocks[0]).Label);
        var table = (TableOutput)result.Blocks[1];
        Assert.Equal(["serviceName text", "status status", "desired number", "running number", "pending number"], table.Columns!.Select(c => $"{c.Key} {c.Type}"));
        Assert.Equal("[[\"api\",\"ACTIVE\",2,2,0]]", Rows(table));
        Assert.Equal("aws ecs tasks prod", Assert.Single(((ActionsOutput)result.Blocks[2]).Items).Command);
        Assert.Single((await Stream("aws ecs services prod -o text")).Blocks);
    }

    [Fact]
    public async Task DynamoDbDescribe_HeadingKeyValueAndScanAction()
    {
        Use(new FakeDynamo());
        var result = await Stream("aws dynamodb describe notes");
        var heading = (HeadingOutput)result.Blocks[1];
        Assert.Equal(("notes", "db"), (heading.Text, heading.Icon));
        var kv = (KeyValueOutput)result.Blocks[2];
        Assert.Equal(["TableName ", "TableStatus status", "ItemCount number", "TableSizeBytes bytes", "KeySchema ", "CreationDateTime datetime"],
            kv.Entries.Select(e => $"{e.Key} {e.Type}"));
        Assert.Equal("aws dynamodb scan notes", Assert.Single(((ActionsOutput)result.Blocks[3]).Items).Command);
        var plain = (await Plain("aws dynamodb describe notes")).Text;
        Assert.Contains("\nTableSizeBytes: 2.0 KB\nKeySchema: id (HASH)\n", plain);
        Assert.Equal((1, "Error: --key (KeyConditionExpression) is required. Usage: dynamodb query <table-name> --key <expression>"),
            await Plain("aws dynamodb query notes"));
    }

    [Fact]
    public async Task IamUsers_Table_AndTheAwsError()
    {
        var iam = new FakeIam();
        Use(iam);
        var table = (TableOutput)(await Stream("aws iam users")).Blocks[1];
        Assert.Equal(["User Name", "User ID", "ARN", "Created"], table.Headers);
        Assert.Equal("[[\"me\",\"AIDA1\",\"arn:aws:iam::1:user/me\",\"2023-05-06T07:08:09.000Z\"]]", Rows(table));
        Assert.Equal("me\tAIDA1\tarn:aws:iam::1:user/me\t2023-05-06", ((TextOutput)Assert.Single((await Stream("aws iam users --output text")).Blocks)).Value);

        iam.Fail = true;
        Assert.Equal((1, "Listing IAM users ...\nError: Failed to list IAM users: boom"), await Plain("aws iam users"));
    }

    // Fake clients (the processors take them from AwsCredentialManager.UseClient)

    private sealed class FakeSts(GetCallerIdentityResponse? response) : AmazonSecurityTokenServiceClient(Fake, RegionEndpoint.EUNorth1)
    {
        public override Task<GetCallerIdentityResponse> GetCallerIdentityAsync(GetCallerIdentityRequest request, CancellationToken cancellationToken = default) =>
            response != null ? Task.FromResult(response) : throw new AmazonSecurityTokenServiceException("boom");
    }

    private sealed class FakeS3() : AmazonS3Client(Fake, RegionEndpoint.EUNorth1)
    {
        public List<S3Bucket> Buckets { get; } = [];
        public List<S3Object> Objects { get; } = [];
        public List<string> Deleted { get; } = [];
        public bool Fail { get; set; }

        public override Task<ListBucketsResponse> ListBucketsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ListBucketsResponse { Buckets = [.. Buckets] });

        public override Task<ListObjectsV2Response> ListObjectsV2Async(ListObjectsV2Request request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ListObjectsV2Response { S3Objects = [.. Objects], IsTruncated = false });

        public override Task<DeleteObjectResponse> DeleteObjectAsync(DeleteObjectRequest request, CancellationToken cancellationToken = default)
        {
            if (Fail) throw new AmazonS3Exception("boom");
            Deleted.Add($"{request.BucketName}/{request.Key}");
            return Task.FromResult(new DeleteObjectResponse());
        }

        public override Task<DeleteBucketResponse> DeleteBucketAsync(DeleteBucketRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeleteBucketResponse());

        public override Task<PutBucketResponse> PutBucketAsync(PutBucketRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new PutBucketResponse());

        public override Task<CopyObjectResponse> CopyObjectAsync(CopyObjectRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CopyObjectResponse());
    }

    private sealed class FakeEc2() : AmazonEC2Client(Fake, RegionEndpoint.EUNorth1)
    {
        public List<Instance> Instances { get; } = [];
        public List<string> Stopped { get; } = [];

        public override Task<DescribeInstancesResponse> DescribeInstancesAsync(DescribeInstancesRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DescribeInstancesResponse { Reservations = [new Reservation { Instances = [.. Instances] }] });

        public override Task<StopInstancesResponse> StopInstancesAsync(StopInstancesRequest request, CancellationToken cancellationToken = default)
        {
            Stopped.AddRange(request.InstanceIds);
            return Task.FromResult(new StopInstancesResponse());
        }

        public override Task<RebootInstancesResponse> RebootInstancesAsync(RebootInstancesRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RebootInstancesResponse());
    }

    private sealed class FakeLambda(FunctionConfiguration function) : AmazonLambdaClient(Fake, RegionEndpoint.EUNorth1)
    {
        public override Task<ListFunctionsResponse> ListFunctionsAsync(ListFunctionsRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ListFunctionsResponse { Functions = [function] });
    }

    private sealed class FakeCloudWatch(MetricAlarm alarm) : AmazonCloudWatchClient(Fake, RegionEndpoint.EUNorth1)
    {
        public override Task<DescribeAlarmsResponse> DescribeAlarmsAsync(DescribeAlarmsRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DescribeAlarmsResponse { MetricAlarms = [alarm] });
    }

    private sealed class FakeSqs() : AmazonSQSClient(Fake, RegionEndpoint.EUNorth1)
    {
        public int Purged { get; private set; }

        public override Task<ListQueuesResponse> ListQueuesAsync(ListQueuesRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ListQueuesResponse { QueueUrls = ["https://sqs.eu-north-1.amazonaws.com/1/jobs"] });

        public override Task<ReceiveMessageResponse> ReceiveMessageAsync(ReceiveMessageRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReceiveMessageResponse { Messages = [new Message { MessageId = "m-1", ReceiptHandle = "r-1", Body = "hello" }] });

        public override Task<PurgeQueueResponse> PurgeQueueAsync(PurgeQueueRequest request, CancellationToken cancellationToken = default)
        {
            Purged++;
            return Task.FromResult(new PurgeQueueResponse());
        }
    }

    private sealed class FakeEcs() : AmazonECSClient(Fake, RegionEndpoint.EUNorth1)
    {
        public override Task<ListServicesResponse> ListServicesAsync(ListServicesRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ListServicesResponse { ServiceArns = ["arn:aws:ecs:eu-north-1:1:service/prod/api"] });

        public override Task<DescribeServicesResponse> DescribeServicesAsync(DescribeServicesRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DescribeServicesResponse
            {
                Services = [new Service { ServiceName = "api", Status = "ACTIVE", DesiredCount = 2, RunningCount = 2, PendingCount = 0 }],
            });
    }

    private sealed class FakeDynamo() : AmazonDynamoDBClient(Fake, RegionEndpoint.EUNorth1)
    {
        public override Task<DescribeTableResponse> DescribeTableAsync(DescribeTableRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DescribeTableResponse
            {
                Table = new TableDescription
                {
                    TableName = request.TableName,
                    TableStatus = TableStatus.ACTIVE,
                    ItemCount = 3,
                    TableSizeBytes = 2048,
                    KeySchema = [new KeySchemaElement("id", Amazon.DynamoDBv2.KeyType.HASH)],
                    CreationDateTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                },
            });
    }

    private sealed class FakeIam() : AmazonIdentityManagementServiceClient(Fake, RegionEndpoint.EUNorth1)
    {
        public bool Fail { get; set; }

        public override Task<ListUsersResponse> ListUsersAsync(ListUsersRequest request, CancellationToken cancellationToken = default) =>
            Fail
                ? throw new AmazonIdentityManagementServiceException("boom")
                : Task.FromResult(new ListUsersResponse
                {
                    Users = [new User { UserName = "me", UserId = "AIDA1", Arn = "arn:aws:iam::1:user/me", CreateDate = new DateTime(2023, 5, 6, 7, 8, 9, DateTimeKind.Utc) }],
                });
    }
}
