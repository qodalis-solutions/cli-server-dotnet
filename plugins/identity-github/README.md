# Qodalis.Server.Plugin.Identity.GitHub

"Continue with GitHub" for the [identity plugin](../identity/README.md): OAuth authorization code with PKCE, the primary **verified** email, an optional organization allow-list.

```bash
dotnet add package Qodalis.Server.Plugin.Identity.GitHub
```

```csharp
qd.AddUsers();
qd.AddIdentity(o => o.AllowSignUp()).AddGitHub(o => { o.ClientId = "..."; o.ClientSecret = "..."; });
```

Create an OAuth app on GitHub with the callback `https://<your server>/api/v1/qd/identity/github/callback`. From the Console the provider is a plugin of its own (`identity-github`, loads after `identity`).

| Option / setting | |
|---|---|
| `ClientId`, `ClientSecret` | The OAuth app. Settings `clientId`, `clientSecret` (secret): the options are their defaults |
| `Enabled` / setting `enabled` | Offer the button (default true) |
| `AllowedOrganizations` / setting `allowedOrganizations` | The person must be a member of one (checked with `GET /user/orgs`, which adds scope `read:org`), else `not_allowed` |
| `Scopes` | Default `read:user user:email` |
| `BaseUrl`, `ApiUrl` | GitHub Enterprise (default `https://github.com`, `https://api.github.com`) |
| `TimeoutMs` | Per request, default 10000 |

The access token is used for the profile calls and then dropped: it is never stored or logged. Without a verified primary email the profile has none (the account is then never matched by email).
