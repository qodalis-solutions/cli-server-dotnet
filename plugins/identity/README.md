# Qodalis.Cli.Plugin.Identity

Sign in with external providers for the [users plugin](../users/README.md): the provider flow (authorization code with PKCE), sign-up, linked accounts, and a switch that turns the password form off. **A provider is always its own plugin**: this package holds none; [`Qodalis.Cli.Plugin.Identity.GitHub`](../identity-github) is the first.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Identity
dotnet add package Qodalis.Cli.Plugin.Identity.GitHub
```

## Quick start

```csharp
cli.AddUsers();
cli.AddIdentity(o =>
{
    o.PublicUrl = "https://plugins.qodalis.com";   // optional: the address providers redirect to (default: the request's origin)
    o.AllowSignUp(["publishers"]);                  // off by default
}).AddGitHub(o => { o.ClientId = "..."; o.ClientSecret = "..."; });
```

From the Console (or `cli.AddPlugin<IdentityPluginEntry>()`), the plugin needs only the users plugin; add the provider plugins next to it. With the users plugin in guard-only or external-auth mode the identity plugin starts nothing (one warning is logged): the host owns sign-in there.

## Options and settings

| Option | Meaning |
|---|---|
| `PublicUrl` | The address providers redirect to; default the request's origin (the users plugin's `TrustProxy` rules). Also `QCLI_IDENTITY_PUBLIC_URL`. **Set it in production**: without it the scheme and host come from the request (behind a proxy, from `X-Forwarded-Proto`/`X-Forwarded-Host` at the users plugin's `TrustedProxyHops` from the right). |
| `Secret` | Key material of the attempt cookie; default 32 random bytes per process, so a host with several processes behind one address **must** set it. Also `QCLI_IDENTITY_SECRET`. |
| `AllowedReturnOrigins` | Origins other than the server's own a `returnTo` may point at (default none). Also `QCLI_IDENTITY_RETURN_ORIGINS`, comma separated. |
| `SignUp` / `SignUpGroups` / `LinkByEmail` / `AllowedEmailDomains` / `PasswordSignIn` | The defaults of the settings below. `OnSignUp(hook)` can refuse a sign-up or change the new user's groups and name. |

Settings (config provider `identity`, editable at runtime): `signUp` (false), `signUpGroups` (`["users"]`, each must exist), `linkByEmail` (false: a verified-email match hands an existing account to whoever controls that email at the provider), `allowedEmailDomains` (empty = any), `passwordSignIn` (true). With `passwordSignIn` off, `POST /sessions` answers 403 `password_sign_in_disabled` for everyone except members of `admin`.

## HTTP API (`/api/v1/qcli/identity`)

| Route | |
|---|---|
| `GET /providers` | Public: `{ providers: [{ id, title, icon }], signUp, password }` |
| `GET /{provider}/start?returnTo=&mode=signin\|link` | Public, a browser navigation: sets the encrypted `qcli_identity` cookie and redirects (302) to the provider. `mode=link` needs `intent` |
| `GET /{provider}/callback` | Public: always a 302 to `returnTo` (`#token=<session token>` on sign-in, `?identity=confirm&provider=&code=<sealed>` in link mode, `?identityError=<code>&provider=` on failure); always clears the cookie. **It never writes a link** |
| `GET /links` | Signed in (a session or an API token): `{ links, providers, hasPassword }` |
| `POST /link-intents` | **Session only**, body `{ "provider": "github" }`: `{ intent, expiresIn }` (a sealed, stateless intent, 120 s, 10 a minute per user) |
| `POST /links/confirm` | **Session only**, body `{ "code": "<sealed>" }`: adds the link the callback sealed into the code, `{ link }`; 400 `invalid_code`, 403 `forbidden` (another account's code), 409 `already_linked` / `provider_already_linked` |
| `DELETE /links/{provider}` | **Session only**: 204; 409 `last_sign_in_method` (checked and deleted in one atomic step of the store), 404 `not_linked` |
| `GET /users/{id}/links`, `DELETE /users/{id}/links/{provider}` | Administrators (`users:read` / `users:update`; the delete also needs the target's permissions to be covered, as the users routes do) |

An API token (any kind, any scope) never changes sign-in methods: 403 `API tokens cannot change sign-in methods`. The Console, on return with `identity=confirm`, posts the code to `/links/confirm`.

Errors are `{ "error": "<text>", "code": "<code>" }`. Failure codes a person sees: `invalid_state`, `access_denied`, `provider_error`, `not_allowed`, `sign_up_disabled`, `domain_not_allowed`, `sign_up_refused`, `account_disabled`, `already_linked`, `provider_already_linked`, `rate_limited`. `/start` and `/callback` allow 30 attempts a minute per client address.

## Terminal

`identity` (= `identity providers`), `identity links [--user <name>]`, `identity unlink <provider> [--user <name>]`.

## Links store

In memory by default. `Qodalis.Cli.Plugin.Users.EfCore` keeps them in the `QcliIdentities` table: `cli.AddEfCoreIdentityStore(o => o.UseNpgsql(connectionString))` (see its README). Your own store implements `ICliIdentityStore` and is set with `cli.SetIdentityStore<T>()`.

## Writing a provider

Implement `ICliIdentityProvider` (`Id`, `Title`, `AuthorizeUrlAsync`, `ProfileAsync`, `Configured`, optional `Enabled`/`Icon`) and register it with `cli.AddIdentityProvider(provider)`, which also opens its `start` and `callback` routes on a protected server. Throw `IdentityProviderException(code, message)` from `ProfileAsync` for a failure a person should see.

## Health

Every sign-in provider is listed in the server's health list at start as `identity:<provider id>` (name `Sign-in: <title>`, description `<title> sign-in`): `unknown` until its first profile read, `ok` after one, `failing` when the provider could not be read (`provider_error`); a person's refusal (access denied, not allowed) says the provider answered and does not fail it. The entries leave the list when the server stops.

## Security

PKCE S256 and `state` on every attempt; the cookie (AES-256-GCM, key derived with HKDF-SHA256 from the secret) is the only place the verifier lives; `returnTo` is validated at `/start` and again at `/callback`; a profile email counts only when the provider marks it verified; the provider's access token is never stored or logged; every outcome is audited (`identity.signIn`, `identity.signUp`, `identity.link`, `identity.unlink`, `identity.failed`).

## Operating notes

- The rate limits (30 a minute per client address on `start` and `callback`, 10 a minute per user on `link-intents` and `links/confirm`) are per process.
- `allowedOrganizations` (GitHub) fails closed for organizations that restrict OAuth app access until the app is approved there: the person is `not_allowed`.
- A sign-up whose provider gives no verified email gets the placeholder address `<name>@<provider id>.users.invalid`.
- Without `Secret` the attempt cookie, intents and link codes use a random key of this process (one warning is logged at start): they do not survive a restart and do not work across several processes.
