# Qodalis.Cli.Plugin.Aws

AWS cloud resource management plugin for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). Provides commands for managing S3, EC2, Lambda, CloudWatch, SNS, SQS, IAM, DynamoDB, and ECS resources directly from the CLI.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Aws
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.Aws;

builder.Services.AddControllers().AddCli(cli =>
{
    cli.AddModule(new AwsModule());
});
```

## Authentication

The plugin supports the full AWS credential chain:

1. **CLI configure command**: `aws configure set --key <key> --secret <secret> --region <region>`
2. **Environment variables**: `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, `AWS_REGION`
3. **AWS profiles**: `aws configure set --profile <name>`
4. **IAM roles**: Automatic when running on EC2/ECS/Lambda

Check connectivity: `aws status`

## Commands

### Configuration

| Command | Description |
|---------|-------------|
| `aws configure set` | Set AWS credentials and region |
| `aws configure get` | Show current configuration (secrets masked) |
| `aws configure profiles` | List available AWS profiles |
| `aws status` | Test connectivity via STS GetCallerIdentity |

### S3

| Command | Description |
|---------|-------------|
| `aws s3 ls [bucket]` | List buckets or objects in a bucket |
| `aws s3 cp <source> <dest>` | Copy objects between S3 locations |
| `aws s3 rm <path>` | Delete an object (asks first; `--yes` to skip, `--dry-run` to preview) |
| `aws s3 mb <name>` | Create a bucket |
| `aws s3 rb <name>` | Delete a bucket (asks first; `--yes` to skip, `--dry-run` to preview) |
| `aws s3 presign <path>` | Generate a pre-signed URL |

### EC2

| Command | Description |
|---------|-------------|
| `aws ec2 list` | List EC2 instances |
| `aws ec2 describe <id>` | Describe an instance |
| `aws ec2 start <id>` | Start an instance |
| `aws ec2 stop <id>` | Stop an instance (asks first; `--yes` to skip, `--dry-run` to preview) |
| `aws ec2 reboot <id>` | Reboot an instance (supports `--dry-run`) |
| `aws ec2 sg list` | List security groups |

### Lambda

| Command | Description |
|---------|-------------|
| `aws lambda list` | List Lambda functions |
| `aws lambda invoke <name>` | Invoke a function (supports `--payload`) |
| `aws lambda logs <name>` | View recent function logs |

### CloudWatch

| Command | Description |
|---------|-------------|
| `aws cloudwatch alarms` | List CloudWatch alarms |
| `aws cloudwatch logs <group>` | Fetch log events from a log group |
| `aws cloudwatch metrics <namespace>` | List metrics for a namespace |

### SNS

| Command | Description |
|---------|-------------|
| `aws sns topics` | List SNS topics |
| `aws sns publish <arn> --message <msg>` | Publish a message to a topic |
| `aws sns subscriptions [arn]` | List subscriptions |

### SQS

| Command | Description |
|---------|-------------|
| `aws sqs list` | List SQS queues |
| `aws sqs send <url> --message <msg>` | Send a message to a queue |
| `aws sqs receive <url>` | Receive messages (supports `--max`, `--output json`) |
| `aws sqs purge <url>` | Purge a queue (asks first; `--yes` to skip, `--dry-run` to preview) |

### IAM

| Command | Description |
|---------|-------------|
| `aws iam users` | List IAM users |
| `aws iam roles` | List IAM roles |
| `aws iam policies` | List customer-managed policies |

### DynamoDB

| Command | Description |
|---------|-------------|
| `aws dynamodb tables` | List DynamoDB tables |
| `aws dynamodb describe <table>` | Describe a table |
| `aws dynamodb scan <table>` | Scan items (supports `--limit`) |
| `aws dynamodb query <table> --key <expr>` | Query items |

### ECS

| Command | Description |
|---------|-------------|
| `aws ecs clusters` | List ECS clusters |
| `aws ecs services <cluster>` | List services in a cluster |
| `aws ecs tasks <cluster>` | List tasks in a cluster |

## Terminal commands

The commands are listed under [Commands](#commands). Permissions, enforced on a protected server (the users plugin)
along the command chain and added to the permission catalog by `cli.AddModule(new AwsModule())` (group `AWS`,
`AwsModule.Permissions`):

| Permission | Commands |
|---|---|
| `aws:read` | Every `aws` command (the root needs it) |
| `aws:write` (with `aws:read`) | `aws configure set`, `aws s3 cp`, `aws s3 rm`, `aws s3 mb`, `aws s3 rb`, `aws ec2 start`, `aws ec2 stop`, `aws ec2 reboot`, `aws lambda invoke`, `aws sqs send`, `aws sqs purge`, `aws sns publish` |

```text
$ aws s3 rm s3://reports/2026-11.csv      (signed in with aws:read only)
permission denied: aws:write
```

## Common Parameters

| Parameter | Alias | Description |
|-----------|-------|-------------|
| `--region` | `-r` | Override the AWS region for this command |
| `--profile` | `-p` | Use another profile from `~/.aws/credentials` for this command |
| `--output` | `-o` | Output format of the list commands: `table` (default), `json`, or `text` |
| `--dry-run` | | Preview destructive operations without executing |
| `--yes` | `-y` | Run a destructive command without asking (`s3 rm`, `s3 rb`, `ec2 stop`, `sqs purge`) |

## Output

The commands write [output v2](../../README.md#output-v2-the-output-method) (`ICliOutputCommandProcessor`; a v1
client and MCP get the same output as plain blocks):

- **Typed tables** for resource lists: sizes in bytes (S3 objects, Lambda memory), dates as ISO 8601 dates, counts
  as numbers, states as coloured statuses (EC2 `running` green, `pending`/`stopping` amber, `stopped` grey,
  `terminated` red; ECS, CloudWatch alarm and DynamoDB table statuses alike). A row opens its detail command where
  there is one (`aws ec2 list` -> `aws ec2 describe <id>`, `aws dynamodb tables` -> `aws dynamodb describe <table>`,
  ...).
- **Key-value** for single resources (`aws ec2 describe`, `aws dynamodb describe`), with actions (Start, Stop,
  Reboot, Scan).
- **Progress** while an AWS call runs; errors as `Error: <message>` (exit code 1); an empty list as an info line.
- **JSON** for DynamoDB items (`scan`, `query`) and the Lambda result (`invoke`).
- `aws`, `aws s3`, `aws ec2`, ... run alone list their sub-commands (a row runs the ones that need no value).
- `--output json` prints the SDK objects, `--output text` the tab-separated rows (or the plain list), without the
  progress line.

Destructive commands (`aws s3 rm`, `aws s3 rb`, `aws ec2 stop`, `aws sqs purge`) ask first:

```text
$ aws s3 rm s3://reports/2026-11.csv
Delete s3://reports/2026-11.csv? (y/N) n
Not deleted.
```

`--yes` (`-y`) answers yes. Without it, a request that cannot answer (`/execute`, MCP, scripts) fails with
`This command needs an answer (Delete s3://reports/2026-11.csv?). Run it in an interactive terminal, or pass --yes`.

## Dependencies

This plugin uses the AWS SDK for .NET:

- `AWSSDK.S3`
- `AWSSDK.EC2`
- `AWSSDK.Lambda`
- `AWSSDK.CloudWatch`
- `AWSSDK.CloudWatchLogs`
- `AWSSDK.SimpleNotificationService`
- `AWSSDK.SQS`
- `AWSSDK.IdentityManagement`
- `AWSSDK.DynamoDBv2`
- `AWSSDK.ECS`
- `AWSSDK.SecurityToken`

## Install from the Console or in code

The package declares an entry point (`AwsPluginEntry`, plugin id `aws`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<AwsPluginEntry>(new { region = "eu-north-1" });
```

Its settings (config provider `aws` unless noted; code options are their defaults, saved settings override them):
`region`, `profile`, `accessKeyId` and `secretAccessKey` (secrets, never returned), applied at start and when changed; without keys the AWS default credential chain is used. A required setting without a value lists the plugin as `needs-configuration` with `missing`; see
[Server plugins](../../README.md#server-plugins-from-code-or-the-console).

## License

MIT
