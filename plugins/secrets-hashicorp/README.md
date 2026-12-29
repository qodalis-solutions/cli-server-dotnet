# Qodalis.Cli.Plugin.Secrets.HashiCorp

[HashiCorp Vault](https://www.vaultproject.io/) as an external backend of the secrets vault of the [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). A **mount** attaches a KV secrets engine (version 2 or 1) to a folder of the vault: the Vault's secrets appear there, in lists, folders, the overview, choices and `secret://` references, under the same access rules, expiry and usage counting as any other secret.

The values are read through an in-memory cache (never written to `secrets.json`, an export, a log, an audit entry or an event), refreshed on the mount's interval and on demand. When Vault cannot be reached the last values are served as `stale` until the mount's maximum age.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Secrets.HashiCorp
```

```csharp
cli.AddPlugin<HashicorpSecretsPluginEntry>();   // registers the backend `hashicorp-vault`; it mounts nothing by itself
```

## Mount a Vault folder

```bash
secrets mount-add vault/prod --backend hashicorp-vault \
  --setting address=https://vault.example.com:8200 --setting mountPath=secret --setting pathPrefix=apps/prod \
  --secret token            # asked without echo; or token=@vault-token (a file of the secrets-input folder), token=secret://name
secrets mount-test prod
```

Or declare it in code (read-only in the Console, never stored): `cli.AddSecretMount("prod", "vault/prod", "hashicorp-vault", new JsonObject { ["address"] = address, ["token"] = new JsonObject { ["secretRef"] = "vault:token" } })`.

| Setting | Default | Description |
|---|---|---|
| `address` | required | Scheme, host and port of the Vault server |
| `namespace` | none | A Vault Enterprise namespace (`X-Vault-Namespace`) |
| `mountPath` | `secret` | Where the KV engine is mounted in Vault |
| `kvVersion` | `2` | `2` (versioned) or `1` |
| `pathPrefix` | none | Only this folder of the engine appears under the mount |
| `auth` | `token` | `token`, or `approle` (`roleId`, `secretId`, `approleMount`; the token of a login is replaced at 70% of its lease and after a 403) |
| `token`, `secretId` | none | Managed secrets of the mount, never returned |
| `caCert` | none | PEM of the CA that signed a private Vault certificate |
| `skipTlsVerify` | `false` | Trust any certificate: a test Vault only |

## How a KV entry becomes a secret

A map with one key `value` (text) is a `text` secret; any other map is a `keyvalue` secret, so a field is reachable as `secret://vault/prod/db#password`. Numbers, booleans and nested objects are kept as text (nested objects as JSON). KV 2 versions are shown (metadata only) and an old version can be revealed.

## Writing

Only when the mount is not read-only. A `text` secret is written as `{ "value": ... }`, other types as their fields. Deleting a secret of a KV 2 engine deletes its latest version in Vault (Vault can undelete it); on KV 1 the key is removed.

## Limits

At most 5000 secrets and 12 folder levels per mount (mount a deeper folder with `pathPrefix`), 4 MB per answer, and the mount's timeout per call. Messages never hold a token, a secret id or the body of an error that echoes one.
