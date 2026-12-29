# Qodalis.Cli.Plugin.Secrets.Aws

[AWS Secrets Manager](https://aws.amazon.com/secrets-manager/) as an external backend of the secrets vault of the [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). A **mount** attaches the secrets of a region (optionally under a name prefix) to a folder of the vault: they appear in lists, folders, the overview, choices and `secret://` references under the same access rules, expiry and usage counting as any other secret.

No SDK and no dependency: the calls are HTTPS requests with `HttpClient`, signed with AWS Signature Version 4 by `System.Security.Cryptography` (`SigV4.Sign`, with test vectors shared with the Node and Python servers). The values are read through an in-memory cache (never written to `secrets.json`, an export, a log, an audit entry or an event), refreshed on the mount's interval and on demand; when AWS cannot be reached the last values are served as `stale` until the mount's maximum age.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Secrets.Aws
```

```csharp
cli.AddPlugin<AwsSecretsPluginEntry>();   // registers the backend `aws-secrets-manager`; it mounts nothing by itself
```

## Mount a region

```bash
secrets mount-add aws/prod --backend aws-secrets-manager \
  --setting region=eu-north-1 --setting namePrefix=prod/ --setting accessKeyId=AKIA… \
  --secret secretAccessKey     # asked without echo; or secretAccessKey=@aws-secret (a file of the secrets-input folder)
secrets mount-test prod
```

| Setting | Default | Description |
|---|---|---|
| `region` | required | The AWS region (`eu-north-1`) |
| `accessKeyId`, `secretAccessKey` | required | The access key of an IAM user or role; the secret is a managed secret of the mount, never returned. Without keys the mount is refused ("no credentials") unless `useServerCredentials` is on |
| `useServerCredentials` | `false` | Sign with the credentials the server itself runs with (`AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`, `AWS_SESSION_TOKEN`): the mount then reaches everything the server's account can |
| `sessionToken` | none | The token of temporary (STS) credentials; `AWS_SESSION_TOKEN` when the keys come from the environment |
| `namePrefix` | none | Only secrets whose name starts with it appear, and it is dropped from their names |
| `endpoint` | `https://secretsmanager.<region>.amazonaws.com` | A VPC endpoint or LocalStack |

The IAM identity needs `secretsmanager:ListSecrets`, `GetSecretValue` and `ListSecretVersionIds`, and `PutSecretValue`, `CreateSecret` and `DeleteSecret` for a writable mount.

## How a secret becomes a vault secret

A `SecretString` that is a JSON object becomes a `keyvalue` secret (a field is `secret://aws/prod/db#password`; nested values are kept as JSON text); any other string is `text`; a `SecretBinary` is a `file` secret. Versions are numbered by age (the version with the stage `AWSCURRENT` is the current one) and an old one can be revealed.

## Writing

Only when the mount is not read-only: a new version with `PutSecretValue` (or `CreateSecret` for a new name). Deleting calls `DeleteSecret` with Secrets Manager's own recovery window (the secret can be restored in AWS). Throttling (`ThrottlingException`, HTTP 429/503) is retried up to three times with a growing wait. At most 5000 secrets per mount, 4 MB per answer; messages never hold a key.
