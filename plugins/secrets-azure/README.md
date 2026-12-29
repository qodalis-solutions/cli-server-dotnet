# Qodalis.Cli.Plugin.Secrets.Azure

[Azure Key Vault](https://learn.microsoft.com/azure/key-vault/) as an external backend of the secrets vault of the [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). A **mount** attaches the secrets of a vault to a folder of the vault: they appear in lists, folders, the overview, choices and `secret://` references under the same access rules, expiry and usage counting as any other secret.

No SDK and no dependency: HTTPS calls with `HttpClient` and an OAuth2 client credentials token of an app registration (cached, renewed before it expires, and replaced after a 401). The values are read through an in-memory cache (never written to `secrets.json`, an export, a log, an audit entry or an event), refreshed on the mount's interval and on demand; when Azure cannot be reached the last values are served as `stale` until the mount's maximum age.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Secrets.Azure
```

```csharp
cli.AddPlugin<AzureSecretsPluginEntry>();   // registers the backend `azure-key-vault`; it mounts nothing by itself
```

## Mount a vault

```bash
secrets mount-add azure/prod --backend azure-key-vault \
  --setting vaultUrl=https://my-vault.vault.azure.net --setting tenantId=<tenant> --setting clientId=<app> \
  --secret clientSecret        # asked without echo; or clientSecret=@azure-secret (a file of the secrets-input folder)
secrets mount-test prod
```

| Setting | Default | Description |
|---|---|---|
| `vaultUrl` | required | `https://<name>.vault.azure.net` |
| `tenantId`, `clientId` | required | The tenant and the application (client) id of the app registration |
| `clientSecret` | required | A client secret of the registration: a managed secret of the mount, never returned |
| `separator` | `--` | What stands for `/` in a name (Key Vault names hold letters, digits and `-` only): `prod--db` appears as `prod/db`; empty for flat names |
| `authorityHost`, `scope` | public cloud | The sign-in server and token scope of a sovereign cloud |

The registration needs the access policy (or RBAC role) to **get** and **list** secrets, and **set** and **delete** for a writable mount.

## How a secret becomes a vault secret

A value whose content type is `application/json` and that holds an object becomes a `keyvalue` secret (a field is `secret://azure/prod/db#password`); any other value is `text`. Disabled secrets are left out, the expiry date (`exp`) comes along, and versions are numbered by age (the newest is the current one) with an old one readable.

## Writing

Only when the mount is not read-only: `PUT /secrets/<name>` (a map is stored as JSON with that content type); a name Key Vault cannot hold is refused with a message. Deleting soft-deletes the secret (it can be recovered in Azure until it is purged). At most 5000 secrets per mount, 4 MB per answer; messages never hold a client secret or a token.
