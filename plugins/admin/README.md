# Qodalis.Server.Plugin.Admin

Admin plugin for the [Qodalis server for .NET](https://github.com/qodalis-solutions/server-dotnet): the **Qodalis Console**, the web interface of a Qodalis server, with JWT authentication, server status monitoring, log viewing, plugin management, and WebSocket client tracking.

## Install

```bash
dotnet add package Qodalis.Server.Plugin.Admin
```

## Quick Start

```csharp
using Qodalis.Server.Plugin.Admin.Extensions;

builder.Services.AddControllers().AddQd(cli =>
{
    qd.AddAdmin();
});

// After building the app:
app.UseQodalisAdmin();
```

The Console UI is served at `/qd/admin` and all API endpoints are mounted under `/api/v1/qd/`.

## Configuration

Configure via `AddAdmin()` or environment variables:

```csharp
qd.AddAdmin(config =>
{
    config.Username = "admin";
    config.Password = "s3cret";
    config.JwtExpiry = TimeSpan.FromHours(8);
    config.ConsolePath = "/path/to/console/dist";
    config.Theme.Mode = AdminThemeMode.System; // see "Color scheme" below
    config.SignInUrl = "https://app.example.com/sign-in"; // see "Sign in with the host app's session"
    config.Marketplace.Install = "verified"; // see "Console plugins from the plugin store"
});
```

Everything under `/qd/admin` (pages and assets) is sent with `Content-Security-Policy: frame-ancestors 'self'` and `X-Frame-Options: SAMEORIGIN`, so only the Console's own origin can frame it. `config.AllowFraming = ["https://portal.example"]` lists further origins: `frame-ancestors 'self' https://portal.example` is sent and `X-Frame-Options` is dropped.

| Environment Variable | Default | Description |
|---|---|---|
| `QD_ADMIN_USERNAME` | `admin` | Admin login username |
| `QD_ADMIN_PASSWORD` | `admin` | Admin login password |
| `QD_ADMIN_JWT_SECRET` | Auto-generated | Secret key for signing JWT tokens |

## API Endpoints

| Endpoint | Method | Description |
|---|---|---|
| `/api/v1/qd/auth/mode` | GET | Public. Which sign-in the Console shows: `{ "mode": "password" \| "external", "signInUrl": string \| null }` |
| `/api/v1/qd/auth/login` | POST | Authenticate and receive a JWT token (501 in external mode) |
| `/api/v1/qd/auth/me` | GET | Get current authenticated user info |
| `/api/v1/qd/status` | GET | Server status (uptime, process memory `memoryUsageMb`, the machine's memory `systemMemoryTotalMb`, `systemMemoryUsedMb`, `memoryLimited`, CPU, features) |
| `/api/v1/qd/status/history` | GET | The status sampled every 15 seconds (process memory, the machine's used and total memory, CPU % of one core, WebSocket clients, shell sessions), oldest first: `minutes` (default 60, 1..1440). Kept in memory for 24 hours |
| `/api/v1/qd/config` | GET | `{ defaultStore, providers }`: the store providers use unless they have their own, and the server's [config providers](../../README.md#config-providers) the caller may see (`config:read`), each stored one with its `store` |
| `/api/v1/qd/config/{provider}` | GET | One provider |
| `/api/v1/qd/config/{provider}/{section}` | PATCH | `{ changes, version? }` (`config:write`): 200 with the section; 400 per-key errors; 409 with the current version |
| `/api/v1/qd/logs` | GET | Query log entries: `level` (comma list), `search`, `service`, `from`, `to`, `limit`, `offset`. The latest 1000 entries of this process, or Seq with [`Qodalis.Server.Plugin.Logs.Seq`](../logs-seq/README.md) (any `ILogStore`) |
| `/api/v1/qd/logs/histogram` | GET | Entries per level (`DEBUG`, `INFO`, `WARN`, `ERROR`) in `buckets` equal columns (default 24, 1..200) of `[from, to)` (default the last 24 hours), with the filters of `/logs`. Counts the buffer, or asks Seq to count |
| `/api/v1/qd/plugins` | GET | List registered plugin modules |
| `/api/v1/qd/plugins/installed` | GET | List the installed server plugin packages (`id`, `name`, `version`, `description`), each with its `pluginId`; a plugin loaded through its entry adds its dependencies (`requires`, `dependencies`, `dependents`, ...) |
| `/api/v1/qd/plugins/dependencies` | GET | The plugins' dependency graph: `{ nodes, edges }` ([plugin dependencies](../../README.md#plugin-dependencies)) |
| `/api/v1/qd/plugins/{name}/toggle` | POST | Enable or disable a plugin module |
| `/api/v1/qd/ws/clients` | GET | List active WebSocket connections |
| `/api/v1/qd/console/extensions` | GET | The Console's pages (`{ extensions }`), read on every request; the plugin store's plugins carry `source: "marketplace"` |
| `/api/v1/qd/console/marketplace/*` | * | Console plugins from the plugin store (see [Plugin store API](#plugin-store-api)) |
| `/api/v1/qd/updates` | GET | The last update check (see [Updates](#updates)) |
| `/api/v1/qd/updates/check` | POST | Checks for updates now and answers the new result |

`systemMemoryTotalMb` is the RAM the server can use: the container (cgroup) limit when one is set below the installed RAM
(`memory.max`, v1 `memory.limit_in_bytes`, else the GC's container-aware `TotalAvailableMemoryBytes`; then `memoryLimited`
is true), otherwise the installed RAM. `systemMemoryUsedMb` is the memory in use: the container's usage when limited
(`memory.current`, v1 `memory.usage_in_bytes`), otherwise total minus available (`MemAvailable` of `/proc/meminfo` on
Linux, `GlobalMemoryStatusEx` on Windows, free, file-backed, purgeable and speculative pages on macOS). Each is null when
it cannot be read; register a `SystemMemoryReaders` to read them elsewhere.

The plugin registers two config providers: `auth` (read-only: the sign-in mode, the static admin's username, whether
the default credentials or an explicit JWT secret are in use, the token lifetime and the sign-in URL; never a password or
the secret) and `logs` (the ring buffer's size, 100 to 100000 entries, and its lowest level, changeable at runtime).
The `logs` changes are kept in the server's default config store unless the plugin gets its own,
`cli.AddAdmin(o => o.LogsConfigStore = store)`; the host's store for the id (`cli.SetConfigStore(store, "logs")`) still
wins.

Every log line the ring buffer captures is also published on the server's event bus (`IQdEventBus`) as `log:entry`
(`timestamp`, `level`, `message`, `source`; audience `logs:read`), which the Console's Logs page follows live.

## Authentication

Login is rate-limited to 5 attempts per IP per minute. Successful login returns a JWT token that must be included as a `Bearer` token in subsequent requests to protected admin endpoints.

With the users plugin installed, the Console signs in through it (sessions, lockout, audit) and needs the
`admin:access` permission; the static `QD_ADMIN_USERNAME`/`QD_ADMIN_PASSWORD` are only used without it.

### Sign in with the host app's session

The full setup (adapter, middleware order, permissions) is in [Use with your app's sign-in](../../README.md#use-with-your-apps-sign-in).

When the users plugin delegates authentication to your application (`UseExternalAuth`), the Console runs in
**external** mode:

- `GET /api/v1/qd/auth/mode` answers `{ "mode": "external", "signInUrl": "<SignInUrl>" }`. It is public, also on
  protected servers, so the Console can call it before anyone signs in. Otherwise it answers `"password"`.
- The Console hides its username/password form and shows "Sign in at `<signInUrl>`" with a Retry button (or tells
  users to sign in through the host application when `SignInUrl` is not set). Any 401 leads to that screen.
- `POST /api/v1/qd/auth/login` signs no one in: it answers `501` with `code: "EXTERNAL_AUTH"`, a message pointing
  to the host's sign-in and `signInUrl`. The static admin credentials are never accepted in this mode.

`SignInUrl` must be an absolute `http`/`https` URL or a root-relative path (`/sign-in`); anything else (for example
`javascript:` or `//host`) fails at startup.

**Handoff.** Send signed-in users to the Console with your bearer token in the URL fragment:

```
/qd/admin/#token=<host bearer token>
```

A fragment is never sent to servers or written to access logs. The Console reads it on startup, stores it as its
admin token, removes it from the address bar (`history.replaceState`) and sends it as `Authorization: Bearer …` on
every API call, where your external auth adapter validates it like any other request from your app.

```csharp
// Host app: the adapter accepts the app's own JWT.
qd.AddUsers(users => users.UseExternalAuth(context =>
{
    var principal = context.User; // populated by app.UseAuthentication() from the Bearer header
    if (principal.Identity?.IsAuthenticated != true) return null;
    return new ExternalAuthResult
    {
        User = new User { Id = principal.FindFirst("sub")!.Value, Name = principal.Identity.Name!, Email = principal.FindFirst("email")?.Value ?? "" },
        IsAdmin = principal.IsInRole("admin"),
    };
}));
qd.AddAdmin(o => o.SignInUrl = "/sign-in?returnUrl=%2Fadmin%2Fconsole");
```

```ts
// Host front end: an "Open console" button for a signed-in admin.
window.location.href = `/qd/admin/#token=${encodeURIComponent(accessToken)}`;
```

When the token expires, the next API call answers 401 and the Console shows the sign-in screen; after signing in
again, the host repeats the handoff.

## Color scheme

Match the Console to your own design with `Theme`:

```csharp
qd.AddAdmin(o =>
{
    o.Theme.Mode = AdminThemeMode.System;
    o.Theme.Light = new AdminThemeColors
    {
        Primary = "#2a6bba", PrimaryHover = "#1f5596", Accent = "#2a6bba",
        Background = "#f1f6fa", BackgroundAccent = "#f1f6fa", Surface = "#ffffff",
        Border = "#d9e3ec", Heading = "#142231", Text = "#142231", Muted = "#5d6f82",
    };
    o.Theme.Dark = new AdminThemeColors
    {
        Primary = "#4f9be0", PrimaryHover = "#3f8ad3", OnPrimary = "#0d1823", Accent = "#4f9be0",
        Background = "#0d1823", BackgroundAccent = "#0d1823", Surface = "#13212f", Popover = "#13212f",
        Border = "#22364a", Text = "#e6eef6", Muted = "#93a6b9",
    };
});
```

`AdminTheme`, `AdminThemeColors` and `AdminThemeMode` live in `Qodalis.Server.Plugin.Admin.Services`; each token is a
PascalCase property (`PrimaryHover`) and is written camelCase (`primaryHover`) to `theme.json`. `UseQodalisAdmin()`
throws an `ArgumentException` on an invalid theme.

`mode` is `dark` (default), `light`, or `system` to follow the browser's `prefers-color-scheme`. Each scheme takes any
subset of the tokens below; the ones you leave out keep their defaults.

Values must be plain CSS colors: hex (`#rgb`, `#rgba`, `#rrggbb`, `#rrggbbaa`), a color function with numeric arguments
(`rgb()`, `rgba()`, `hsl()`, `hsla()`, `hwb()`, `lab()`, `lch()`, `oklab()`, `oklch()`) or a named color. Anything else
(an unknown mode or token, `var()`, `url()`, `;` ...) is rejected at startup with an error naming the token, so a theme
cannot inject CSS.

The plugin serves the validated scheme at `GET /qd/admin/theme.json` (public, like the Console files, since the
sign-in page uses it), e.g. `{"mode":"system","dark":{"primary":"#4f9be0"},"light":{"primary":"#2a6bba"}}`. The
Console applies it before its first render.

The defaults match the Qodalis CLI panel: its grays, indigo accent with the violet glow, and status colors in dark; the same palette for light backgrounds in light.

| Token | CSS variable | Used for | Dark default | Light default |
| --- | --- | --- | --- | --- |
| `primary` | `--qd-primary` | Primary buttons, active navigation, toggles, focus rings | `#8a95f8` | `#4a41e0` |
| `primaryHover` | `--qd-primary-hover` | Primary buttons on hover | `#a5b4fc` | `#4338ca` |
| `onPrimary` | `--qd-on-primary` | Text and icons on `primary` | `#0f1524` | `#ffffff` |
| `accent` | `--qd-accent` | Highlighted text: links, command names, active items | `#a78bfa` | `#6d28d9` |
| `background` | `--qd-background` | Page background | `#0f1524` | `#e6e9f0` |
| `backgroundAccent` | `--qd-background-accent` | Start of the page background gradient (set it to `background` for a flat page) | `#141b2b` | `#eceef4` |
| `sidebar` | `--qd-sidebar` | Sidebar background | `#171f30` | `#f1f3f8` |
| `surface` | `--qd-surface` | Cards, panels and tables | `rgba(255, 255, 255, 0.05)` | `#f9fafc` |
| `popover` | `--qd-popover` | Dialogs and dropdown menus (opaque) | `#1a2233` | `#ffffff` |
| `control` | `--qd-control` | Inputs, secondary buttons, chips | `rgba(255, 255, 255, 0.09)` | `rgba(15, 23, 42, 0.08)` |
| `controlHover` | `--qd-control-hover` | Inputs and secondary buttons on hover | `rgba(255, 255, 255, 0.14)` | `rgba(15, 23, 42, 0.14)` |
| `field` | `--qd-field` | Background of text fields, selects and editors | `rgba(255, 255, 255, 0.05)` | `#ffffff` |
| `fieldBorder` | `--qd-field-border` | Border of text fields, selects and editors (keep it at 3:1 against the field and the page) | `#7a8393` | `#767f8d` |
| `border` | `--qd-border` | Borders and dividers | `#2c3648` | `#ced4de` |
| `overlay` | `--qd-overlay` | Backdrop behind dialogs | `rgba(0, 0, 0, 0.6)` | `rgba(17, 24, 39, 0.5)` |
| `heading` | `--qd-heading` | Headings and values | `#ffffff` | `#0b1220` |
| `text` | `--qd-text` | Body text | `rgba(255, 255, 255, 0.87)` | `#172033` |
| `muted` | `--qd-muted` | Secondary text and labels | `rgba(255, 255, 255, 0.66)` | `#3b4658` |
| `subtle` | `--qd-subtle` | Hints, placeholders, timestamps | `rgba(255, 255, 255, 0.54)` | `#515b6b` |
| `success` | `--qd-success` | Success states | `#42ba53` | `#15682d` |
| `warning` | `--qd-warning` | Warning states | `#f08a42` | `#993d00` |
| `error` | `--qd-error` | Errors and destructive actions | `#fa7d77` | `#ab1c26` |
| `info` | `--qd-info` | Informational states | `#5ea9ff` | `#0856b4` |

## Command modules

The Plugins page also lists the command modules, each with its commands and a switch that disables them
(`/api/v1/qd/plugins`). A module added with `cli.AddModule(...)` is listed with its name, version, description and
`Icon` (one emoji or an image URL). Commands registered on their own (`cli.AddProcessor<T>()`, built by dependency
injection) are listed under the module their `Module` property names. To describe such a group, add a module of the
same name with no processors of its own:

```csharp
public sealed class ShopModule : CliModule
{
    public override string Name => "shop";
    public override string Version => "1.0.0";
    public override string Description => "Shop administration";
    public override string? Icon => "🛒";
    public override IEnumerable<ICliCommandProcessor> Processors => []; // StatsCommand etc. set Module = "shop"
}

qd.AddModule(new ShopModule())
   .AddProcessor<StatsCommand>()
   .AddProcessor<OrdersCommand>();
```

## Installed plugins

The Console's Plugins page lists the server plugins the host installed: the core server, and each plugin package
added through its `Add*` method (`AddUsers`, `AddAudit`, `AddAdmin`, `AddJob`, `AddFileSystem` with its storage provider,
`AddDataExplorerProvider`, `AddEfCoreJobStorage`, `AddEfCoreAuditStore`, modules from other packages), with the
package's version and description. A plugin of your own lists itself from its builder extension:

```csharp
public static QdBuilder AddBilling(this QdBuilder qd)
{
    qd.AddInstalledPlugin(typeof(BillingModule).Assembly);
    // ... register the plugin's services
    return cli;
}
```

Each package shows its icon (`icon`: one emoji or an image URL), declared in the plugin's project as assembly
metadata; the Console shows a default icon for a package without one:

```xml
<ItemGroup>
  <AssemblyMetadata Include="QodalisCliIcon" Value="💳" />
</ItemGroup>
```

The status reports the `audit` feature when the users plugin is installed, which shows the Console's Audit page.

## Name and icon

By default the Console is "Qodalis Cli Admin" with the Qodalis Solutions logo. An application that ships it
under its own name sets `Branding` (`AdminBranding`, in `Qodalis.Server.Plugin.Admin.Services`):

```csharp
qd.AddAdmin(o =>
{
    o.Branding.Name = "RateBell";          // browser tab, sidebar, sign-in page
    o.Branding.IconUrl = "/favicon.svg";   // http(s) URL, root-relative path or base64 data:image URL
    o.Branding.QdName = "RateBell CLI";   // the terminal's welcome banner
});
```

Anything left unset keeps the Qodalis default. The terminal's copyright line, docs link and `version` stay Qodalis
CLI's. The values are served with the color scheme at `/qd/admin/theme.json` and validated at startup.

## The Console at the server's address

For an app that serves only the Console, the root address can open it. The setting `redirectRoot` (section `address` of the `console` config provider, "Open the Console at the
server's address" in the Console's Settings) is off by default. When it is on, `GET` and `HEAD` of exactly `/` (with or without a query string) answer `302` to
`/qd/admin/` (behind the path base, `/app/qd/admin/` under `UsePathBase("/app")`); every other path and method is left to the host, and when it is off the plugin does
not handle `/` at all. A change applies at once, without a restart. `RedirectRoot()` sets the default for a host that wants it on from the start; a value saved in the
Console wins over it, and resetting the setting returns to it:

```csharp
qd.AddAdmin(o => o.RedirectRoot());          // on by default
app.UseQodalisAdmin();                       // before your own endpoints, so they never see "/"
```

## Console plugins from the plugin store

A *Console plugin* is an npm package whose bundle is a Console extension (`extension.js`, optional
`extension.css`, built with `@qodalis/console-kit`'s `defineExtension`), listed in the
[plugin store](https://plugins.qodalis.com) with `kind: "console"` (`"dashboard"` is the value the API keeps on the wire). The admin plugin lists them, installs,
updates and removes them at runtime, and serves them from the server's own origin. A plugin runs inside the Console
with the signed-in user's rights, so by default only verified publishers' plugins can be installed. The plugin store is
on by default.

```csharp
qd.AddAdmin(config =>
{
    config.Marketplace.Url = "https://plugins.qodalis.com"; // default
    config.Marketplace.Install = "verified"; // default; "listed": any listed version; "off": browse only
    config.Marketplace.Dir = "/var/lib/myapp/console-plugins"; // default: <data dir>/console-plugins
});
```

| `AdminConfig.Marketplace` | Default | Description |
|---|---|---|
| `Enabled` | `true` | `false` serves none of the routes below, leaves out `admin console` and loads no installed plugin |
| `Url` | `https://plugins.qodalis.com` | The plugin store (its public API at `/api/v1/qd/marketplace`) |
| `Install` | `verified` | `verified`: listed versions of verified publishers only; `listed`: any listed version; `off`: browse only |
| `Dir` | `<data dir>/console-plugins` | Where installed plugins are kept: the server's data directory (`cli.ConfigureServerPlugins(o => o.DataDir = ...)`, else `QD_DATA_DIR`, else `qd-data` in the working directory), so one option moves every folder; an explicit `Dir` wins (add `qd-data/` to your `.gitignore`) |
| `HttpHandler` | a `SocketsHttpHandler` | The `HttpMessageHandler` for the plugin store and the CDNs (a proxy, or a fake in tests) |
| `Cdns` | jsDelivr, unpkg | Where bundles are downloaded from, in order |
| `Timeout` | 15 s | Timeout of each request |

The folders must be writable. When one cannot be created or written (a container running as a non-root user with the
default `qd-data` in a read-only app folder), the plugin logs one WARNING at startup naming it, and installing,
updating or removing a Console or server plugin answers 500 with the folder and what to set:
`{ "error": "cannot write the plugins folder /app/qd-data/console-plugins: permission denied (EACCES). Set DataDir (or QD_DATA_DIR) to a writable folder" }`
(with an explicit `Dir`: `Set the plugin store's Dir to a writable folder`). `admin console install` and `admin
plugins install` print it as `Error: ...`. Only the folder and the error code are named.

An invalid `Url` or `Install` throws `ArgumentException` (`invalid plugin store url: ...`,
`invalid plugin store install policy: ...`) when the server starts.

**Installing** reads the plugin from the plugin store (`GET /plugins/{name}`) and takes the newest listed version this
Console runs (`consoleApi` 2, read as `consoleApi ?? dashboardApi`, the plugin store's record fields) unless one is given, checks the trust policy, downloads each file of the version
record (`files: [{ path, integrity, size }]`) from jsDelivr, then unpkg (5 MB at most each), and checks its bytes
against the plugin store's `sha384-` integrity before anything is written: a mismatch on every CDN is a 502 and stores
nothing. The files are stored as `<dir>/<name>/<version>/extension.js|css` (a scoped name `@scope/name` as the
directory `@scope+name`; names and versions are validated, so nothing leaves `Dir`) and listed in
`<dir>/installed.json`, written atomically (a temporary file moved over it, mode 0600):

```json
{
  "plugins": [
    {
      "name": "@qodalis/console-module-jobs",
      "version": "1.1.0",
      "id": "jobs",
      "title": "Jobs",
      "icon": "⏱️",
      "files": [
        { "file": "extension.js", "path": "dist/extension.js", "integrity": "sha384-…", "size": 48211 },
        { "file": "extension.css", "path": "dist/extension.css", "integrity": "sha384-…", "size": 5120 }
      ],
      "installedAt": "2026-11-25T10:04:05.123Z",
      "installedBy": "admin",
      "config": { "entries": [{ "key": "refreshSeconds", "type": "number", "default": 30, "validation": { "min": 5, "max": 3600 } }] }
    }
  ]
}
```

`config` (the installed version's settings, see [Settings of Console plugins](#settings-of-console-plugins)) is
absent for a plugin without settings.

The plugin is then registered as a Console extension at once (no restart; `QdConsoleExtensions.Add` and `Remove`
change the pages at runtime): its page id is the package's suffix for `@qodalis/console-module-<id>`, else the extension's own id (`extension.id` of the version record, then of the
plugin), else the package name without its scope and its `console-module-` / `console-plugin-` prefix. An id another extension already has is a 409. Its files are served at
`/qd/modules/<id>/extension.js|css` (no sign-in, `Cache-Control: no-cache` with an ETag, the entry carrying
`?v=<hash>`), and `GET /console/extensions` lists it with `source: "marketplace"`. An update keeps the page id and
deletes the previous version's files (a `PUT` to the installed version answers 200 and changes nothing); a removal
unregisters the page and deletes the files. Changes run one at a time; `installedBy` is the signed-in user, or
`anonymous` for a terminal command on a server without sign-in.

At startup the plugin registers what `installed.json` lists, without the plugin store; a plugin whose files are missing
or no longer match their integrity, or whose id another extension took, is skipped with a warning.

Every change is audited (`console.plugin.install`, `console.plugin.update`, `console.plugin.remove`: target the
package, `properties: { name, version, id, previousVersion?, config?, configDropped? }`, the keys of the settings given
and dropped) in the server's `IAuditStore` (the audit or users plugin) and published on the event bus as
`console:extensions-changed` (`{ action, name, version, id, previousVersion? }`, audience `admin:access`), so open
Consoles reload their pages.

### Settings of Console plugins

A Console plugin may declare settings with defaults, in the config providers' entry model: `qodalis.config.entries`
of its package.json, published by the plugin store as `config: { entries }` of the version record:

```json
{
  "entries": [
    { "key": "refreshSeconds", "label": "Refresh every", "type": "number", "default": 30, "validation": { "min": 5, "max": 3600 } },
    { "key": "columns", "type": "string[]", "default": ["name", "status"] },
    { "key": "mode", "type": "enum", "default": "compact", "validation": { "options": ["compact", "full"] } }
  ]
}
```

Types `string`, `number`, `boolean`, `string[]`, `enum`, `json`, `duration` and `url`, **never `secret`** (a Console
plugin runs in the browser: it cannot keep one). Keys match `^[a-zA-Z][a-zA-Z0-9_.-]{0,63}$`, at most 50 entries, an
`enum` has `validation.options`, every default passes its own validation, at most 32 KB of JSON. The plugin store
rejects versions breaking these rules; the server checks them again (`DashboardPluginConfigs.Parse`), and a version
whose settings fail installs **without settings**, the response carrying
`"warnings": ["the settings of <name>@<version> are invalid and were ignored: <reason>"]`. Settings missing from the
details' versions are read from the version record.

The admin plugin registers the config provider **`console-plugins`** ("Console plugins", writable,
`ConsolePluginsConfigProvider`, `ConsoleMarketplace.Config`) when the server starts, unless the plugin store is off
or the host registered a provider with that id. It has **one section per installed plugin with settings**: the section
id is the page id, its title the plugin's title, its entries the installed version's with their defaults. A plugin
without settings gets no section. Its store is resolved like every provider's: the host's store for
`console-plugins` (`cli.SetConfigStore(store, "console-plugins")`, `SetConfigStore<TStore>("console-plugins")`,
`ConfigureConfig(o => o.Stores["console-plugins"] = store)`), else the default store, else memory.
`GET /api/v1/qd/config/console-plugins`:

```json
{
  "id": "console-plugins",
  "title": "Console plugins",
  "description": "Settings of the Console plugins installed from the plugin store",
  "order": 85,
  "writable": true,
  "storage": { "kind": "store", "description": "Changes are saved to its config store", "sources": [] },
  "store": { "kind": "file", "title": "JSON file", "detail": "qd-config.json", "persistent": true },
  "sections": [
    {
      "id": "tickets",
      "title": "Tickets",
      "description": "@acme/console-plugin-tickets@1.0.0",
      "mutable": true,
      "version": "1",
      "allowCustomKeys": false,
      "entries": [
        { "key": "refreshSeconds", "label": "Refresh every", "description": "", "type": "number", "value": 60, "default": 30, "source": "file", "mutable": true, "requiresRestart": false, "sensitive": false, "validation": { "min": 5, "max": 3600 } },
        { "key": "columns", "label": "columns", "description": "", "type": "string[]", "value": ["name", "status"], "default": ["name", "status"], "source": "default", "mutable": true, "requiresRestart": false, "sensitive": false },
        { "key": "mode", "label": "mode", "description": "", "type": "enum", "value": "compact", "default": "compact", "source": "default", "mutable": true, "requiresRestart": false, "sensitive": false, "validation": { "options": ["compact", "full"] } }
      ]
    }
  ]
}
```

Settings are changed like any other: `PATCH /api/v1/qd/config/console-plugins/<id>` (`config:write`), `config set
console-plugins.<id>.<key> <value>`, MCP `config_set`; the same validation (400 with per-key errors), versions (409),
audit (`config.update`) and `config:changed` event.

- **Install**: `POST /installed` takes `config: { key: value }`, checked against the version's settings **before
  anything is downloaded or stored** (400 `{ "error": "validation failed", "errors": { "refreshSeconds": "must be at
  least 5", "nope": "unknown setting" } }`; `config must be an object` for anything else) and stored with the install
  (`null` keeps the default). Values left in the store for that page id by an earlier install are cleared.
  Install-time values need `console:install`, not `config:write`.
- **Update**: `PUT /installed/{name}` takes `config` too, checked against the new version's settings. Stored values
  whose key the new version still has and whose value it still accepts are kept, the others deleted and listed in the
  response as `configDropped` (`[]` when none); a value given for a key replaces it, `null` resets it. The same version
  with `config` applies the values. A version without settings removes the section.
- **Remove**: deletes the section and every value stored for it.
- **Restart**: the sections are re-created from `installed.json` (it keeps each installed version's `config`), so
  they come back offline with their stored values; settings there that no longer pass the rules are left out with a
  warning.
- Changing stored values publishes `config:changed` (`{ provider: "console-plugins", section, keys, version,
  requiresRestart: false, store, user, origin }`, audience `config:read`; `origin` is the id of the copy that saved). The other copies of a
  server read the section again from the store on that event (a system subscription titled "Reloads changed settings"; a failure keeps the old
  values and fails the health entry `config:reload` until a later reload works).

The page reads its values from `GET /installed/{name}/config` (`admin:access`): the stored values over the defaults
and the section's version, `{ "values": {}, "version": null }` for a plugin without settings, 404 when not installed:

```json
{ "values": { "refreshSeconds": 60, "columns": ["name", "status"], "mode": "compact" }, "version": "1" }
```

### Plugin store API

Mounted at `/api/v1/qd/console/marketplace` (`ConsoleMarketplaceController`). Reading needs `admin:access`;
`POST`, `PUT` and `DELETE` need `console:install` (core catalog, group Server; the static admin of password sign-in
holds every permission). Responses are `Cache-Control: no-store`; errors are `{ "error": "..." }` (with `errors`, per
key, when settings are refused).

| Method | Endpoint | Description |
|---|---|---|
| GET | `/` | `{ "marketplaceUrl": "https://plugins.qodalis.com", "install": "verified", "consoleApi": 2 }` |
| GET | `/plugins?query=&page=&pageSize=` | The plugin store's list fetched with `kind=dashboard&dashboardApi=2` (`{ items, total, page, pageSize }`), plugins of another kind dropped (then `total` counts the items shown), each item annotated (below); 400 `invalid page` (1..1000000), `invalid pageSize` (1..100); 502 `{ "error": "plugin store unreachable" }` |
| GET | `/plugins/{name}` | One plugin with its `versions`, annotated; each version also `allowed` and `blockedReason`; 404 when not listed |
| GET | `/installed` | The installed plugins (below); `updateAvailable` when the plugin store answers |
| GET | `/installed/{name}/config` | `{ values, version }`: the values of its settings (stored over defaults) and the section's version; `{ values: {}, version: null }` without settings |
| POST | `/installed` | `{ name, version?, config? }`: 201 with the installed plugin (`warnings` when its settings were ignored); 400 invalid name or version, `needs Console API 3`, `not a Console plugin: <name>`, `validation failed` with `errors`, `config must be an object`; 403 `publisher not verified`, `install disabled`; 404 unknown plugin or version; 409 already installed, id taken; 502 `plugin store unreachable`, `integrity mismatch: <path>`, `download failed: <path>`, `file too large: <path>` |
| PUT | `/installed/{name}` | `{ version?, config? }`: updates (default: the newest fitting version), same checks; the plugin with `configDropped`; 404 when not installed |
| DELETE | `/installed/{name}` | Removes the plugin and its settings; 404 when not installed |

Scoped names go in the path raw (`/installed/@acme/tickets`) or encoded (`/installed/%40acme%2Ftickets`).

A `GET /plugins` item is the plugin store's item plus:

```json
{
  "name": "@qodalis/console-module-jobs",
  "kind": "dashboard",
  "publisher": { "name": "@qodalis", "verified": true },
  "version": "1.1.0",
  "installed": { "version": "1.0.0" },
  "updateAvailable": true,
  "allowed": true,
  "requires": { "serverPackage": "Qodalis.Server.Plugin.Jobs", "installed": true }
}
```

`installed` is null when not installed; `blockedReason` (only when `allowed` is false) is `install disabled`,
`unverified publisher` or `needs Console API <n>` (a version of the details may also be `version flagged` or
`not a Console plugin`); `requires` is null when the plugin names no .NET server package (`serverPackages.dotnet`, or
the `nuget` entry of the plugin store's list form `[{ ecosystem, name }]`), else whether the server has it
(`GET /plugins/installed`).

`GET /installed`:

```json
[
  {
    "name": "@qodalis/console-module-jobs",
    "version": "1.1.0",
    "title": "Jobs",
    "icon": "⏱️",
    "id": "jobs",
    "installedAt": "2026-11-25T10:04:05.123Z",
    "installedBy": "admin",
    "hasConfig": false,
    "updateAvailable": false
  }
]
```

`hasConfig`: the plugin has settings (the section `console-plugins.<id>`).

## Server plugins from the plugin store

The admin plugin also installs the plugin store's server plugins (`kind=server`), the .NET package of each, using the
same options as Console plugins:

```csharp
qd.AddAdmin(o => o.Marketplace = new ConsoleMarketplaceOptions
{
    Install = "verified",                                       // or "listed", "off"
    NuGetFeed = "https://api.nuget.org/v3-flatcontainer",       // the default
    TrustedDependencies = ["Npgsql", "Npgsql.*"],
});
```

An install runs these steps, and nothing is stored when a check fails:

1. **Checks.** The trust policy, the plugin's `.NET` platform, `autoInstall`, and the server range of the version
   record (NuGet `[1.0.0-beta.29, )` or npm `^1.0.0-beta.29` syntax, compared with the running `Qodalis.Server`).
   A package the host already has is refused with 409.
2. **Download.** The `.nupkg` comes from the NuGet flat container (50 MB at most) and must match the version
   record's `integrity` (`sha512-…`). A record without one is refused.
3. **Package.** The nuspec's id and version must match. The `lib/<tfm>` folder is the best one for this runtime
   (`net10.0`, else the nearest lower `netX.Y`, `netcoreapp`, `netstandard2.1`/`2.0`). The main assembly must
   declare `[assembly: QdPlugin(...)]` and must not say `QodalisCliAutoInstall=false`; both are read with
   `System.Reflection.Metadata`, without loading it. A `Qodalis.Server` dependency's range must include the server's version.
4. **Dependencies.** The server's own packages (`Qodalis.Server*`, the framework, anything the host references) are
   never downloaded. Every other dependency is installed only in one of two cases; otherwise the install is refused
   with 400 `untrusted dependency: <id>`:
   - The version record pins it with a hash: `dependencies: [{ id, version, integrity }]`. The version must fit the
     nuspec range and the sha512 is checked.
   - Its id matches `TrustedDependencies` (ids, or `Prefix.*`). It is then downloaded from the same feed at the lowest
     version of its range, without a hash.
5. **Extraction.** The `lib` files of the plugin and its dependencies go into a staging folder, then move to
   `<data dir>/server-plugins/<package>/<version>/`. An assembly the host has is never extracted.
6. **Record.** `installed.json` is written atomically and a restart is marked as required (`plugin:<name>`). The
   plugin loads at the next start (see [Server plugins](../../README.md#server-plugins-from-code-or-the-console)).

The admin plugin itself has no entry: it is added in code (`cli.AddAdmin(...)`).

An update installs the new version and deletes the old folder unless this process runs it. A removal deletes the
record (and the files unless they are running), and the plugin keeps running until a restart.

Restart handling, permission, audit and events:

- A restart is marked while the installed list differs from what runs, and cleared when it no longer does.
- Changes run one at a time and need **`plugins:install`** (core catalog, group Server, `QdRoutePolicy.PluginsInstall`).
- They are audited as `server.plugin.install|update|remove` (`details` `<package>@<version>`) and published as
  `server:plugins-changed` (audience `admin:access`).

### Server plugin store API

Routes under `/api/v1/qd/server/marketplace` need `admin:access` to read and `plugins:install` to change; they
answer 404 when the plugin store is off.

| Route | Does |
|---|---|
| `GET /` | `{ marketplaceUrl, install, platform: "dotnet", serverVersion, enabled }` |
| `GET /plugins?query=&page=&pageSize=&platform=` | `platform`: `this` (default: fetched with `kind=server&platform=dotnet&serverVersion=<this server's>`), `all` (`kind=server`, every server plugin), `node`, `python` or `dotnet` (passed on as `platform=`), 400 for anything else; a plugin without a .NET package is listed with `platform: null`, `allowed: false`, `blockedReason: "not available for dotnet"`. Each item annotated with `platform: { package, latest, installed, compatible, reason? }`, `otherPlatforms`, `autoInstall`, `updateAvailable`, `allowed`, `blockedReason` |
| `GET /plugins/{name}` | One plugin with its platforms and versions (this platform's with `allowed` and `blockedReason`) |
| `GET /installed` | The installed plugins and how they run, with their plugin dependencies (`requires`, `optional`, `requiresCapability`, `provides`, `dependencies`, `dependents`, `auto` for one installed as a dependency) |
| `GET /plan?action=install\|update\|remove&name=&version=` | What the change does to the other plugins: `install`, `update`, `satisfied`, `optional`, `capabilities`, `conflicts`, `dependents`, `ok` ([plugin dependencies](../../README.md#plugin-dependencies)) |
| `POST /installed` `{ name, version?, dependencies? }` | 202: the installed plugin with `restartRequired` and `installed` (the plugins it requires first, then it); `dependencies: false` installs it alone; 409 `{ code: "dependency-conflict", plan }` |
| `PUT /installed/{name}` `{ version?, force? }` | 202 with `changed`, `previousVersion` and `installed`; 200 `changed: false` when it already is that version; 409 `{ code: "breaks-dependents", plan }` unless `force` |
| `DELETE /installed/{name}?force=true` | 202: the removed plugin; 409 `{ code: "has-dependents", dependents }` while installed plugins require it, unless `force` |

An installed plugin as `GET /installed` lists it:

```json
{
  "name": "data-explorer-postgres", "package": "Qodalis.Server.Plugin.DataExplorer.Postgres", "version": "1.0.0-beta.32",
  "title": "Data explorer: PostgreSQL", "icon": "🐘", "description": "...",
  "installedAt": "2026-11-26T10:00:00.000Z", "installedBy": "admin",
  "status": "needs-configuration", "loadedVersion": "1.0.0-beta.32",
  "missing": ["settings.connectionString"], "settings": "data-explorer-postgres",
  "updateAvailable": false
}
```

`status` is one of:

- `loaded`
- `needs-configuration`
- `pending`: installed or updated, runs after a restart
- `failed`, with `error`
- `skipped`: the host has the package
- `needs-dependencies`: a plugin it requires is missing, incompatible or did not load (`dependencies`)
- `removed`: still running until a restart

`settings` is the config provider of its settings: `config set <settings>.settings.<key> <value>`.
Plugins added in code (`cli.AddPlugin`) are not listed here.

### Tools for the Plugin store plugins (`plugins_*`)

The plugin gives the MCP endpoint and the AI assistant nine tools to find, install and configure server plugins. They call the same services as the
`admin plugins` command and the routes above. Every tool needs `admin:access`. The tools that install, update or remove a plugin also need `plugins:install`; the settings
tools need `config:read` (`plugins_settings_get`) or `config:write` (`plugins_settings_set`) instead. The four tools that change something refuse a call with no signed-in caller, unless the
server has no sign-in and the host set `AllowAnonymousAdmin`.

| Tool | Class | Does |
|---|---|---|
| `plugins_search`, `plugins_info`, `plugins_installed` | read | Search the Plugin store's server plugins (`platform`: `this`, `all`, `node`, `python`, `dotnet`); one plugin with its versions; what is installed, with its status |
| `plugins_plan` | read | What installing, updating or removing a plugin would do (the plugins installed or updated with it, conflicts, dependents); changes nothing |
| `plugins_install`, `plugins_update` | change | Install or update a plugin (with what it requires unless `withDependencies` is false; `force` for an update that breaks a dependent). It runs after a restart. |
| `plugins_remove` | destructive | Remove an installed plugin (`force` to remove one that others require) |
| `plugins_settings_get` | read | A plugin's settings as `<section>.<key>`, with value, default and type. A secret shows only `{ secret: true, set }`. |
| `plugins_settings_set` | change | Change settings (`null` resets to the default). A secret setting takes only a `secret://` reference to a vault secret, never a value. |

`plugins_install`, `plugins_update` and `plugins_remove` have a **preview**: the dependency plan as blocks, shown to the person before the call. A preview changes nothing.
`plugins_settings_set` refuses the settings of the assistant's own plugins (`ai`, `ai-*`) with "The assistant cannot change its own settings." Restarting stays the command
`admin restart`, marked `destructive`. The AI assistant asks for approval for `plugins_install` and `plugins_update` every time by default (its setting `alwaysAsk`).

## Updates

While the plugin store is on, the plugin checks for newer versions of the Console and server plugins installed from it,
of the plugins the host adds in code, and of the server package (`Qodalis.Server`'s newest version on the NuGet flat
container): 60 s after a start (or when the last result is 6 hours old), then every 6 hours, through the jobs plugin's
system job `updates:check` when it is mounted, else a timer. Every update is a
[system notification](../../README.md#system-notifications) (`update:*`, permission `updates:read`), resolved once it
no longer applies; the last result is kept in `<data dir>/updates.json`, and in the server's cache (`admin:updates`, twice the check interval): with a shared cache one copy checks (a scheduled check is skipped when a copy checked less than 0.9 intervals ago) and the others read its result, which every copy turns into its own notifications; the file is the cold start. With the memory cache each copy checks for itself.

```csharp
qd.AddAdmin(o => o.UpdateChecks = new AdminUpdateCheckOptions { Enabled = false });   // no periodic checks; Check now still works
```

`GET /api/v1/qd/updates` answers the last result, `POST /api/v1/qd/updates/check` checks first (502 `{ error }` only
when the check itself throws). Both need the admin sign-in, and `updates:read` or `plugins:install` on a protected server
(403 `forbidden: missing permission updates:read`); the MCP tool `updates_list` `{ check? }` answers the same.

```json
{
  "checkedAt": "2026-11-26T10:00:00.000Z", "checking": false, "error": "Console plugins: plugin store unreachable",
  "server": { "kind": "core", "name": "Qodalis.Server", "package": "Qodalis.Server", "title": "Server", "icon": null,
    "current": "1.0.0-beta.33", "latest": "1.0.0-beta.34", "source": "nuget", "updateAvailable": true, "canUpdate": false,
    "reason": "update the server packages in code (every Qodalis.Server* package shares the version)",
    "install": { "dotnet": "dotnet add package Qodalis.Server --version 1.0.0-beta.34" } },
  "consolePlugins": [], "serverPlugins": [], "codePlugins": [], "count": 1
}
```

Lists hold only packages with a newer version (`serverPlugins` and `consolePlugins`: installed from the plugin store,
`canUpdate` from the trust policy; `codePlugins`: added in code, `install` per platform, this one first). A category
that does not answer keeps its last items; an install, update or removal drops the updates it applied at once.

### Health

The update check is also the check of what it reads: `plugin-store` (the Plugin store, description its URL; listed only when a store is on) and `nuget-registry` (the NuGet registry, description the feed) are listed in the server's health list at start, `unknown` until the first check, `ok` after a check that read them, `failing` after one that could not (the error is the entry's `lastError`). Both leave the list when the server stops. The check's limit is the sum of its fetches' time limits (two lists of up to 10 pages and the registry, 15 s each by default) and the cross-copy lock is held 30 s longer than that.

## Without CLI routes

On a service built with `cli.WithoutQdRoutes()` the Console's API does not exist, so `UseQodalisAdmin()` serves
nothing and logs `[qd] the CLI routes are turned off (WithoutQdRoutes); the Qodalis Console is not served`.

## Terminal commands

The plugin brings the `admin` command (registered by `cli.AddAdmin()`). It reads the same services as the admin
routes. On a protected server every sub-command needs `admin:access`; `admin logs` also needs `logs:read`,
`admin console install|update|remove` also `console:install`, `admin plugins install|update|remove` also
`plugins:install`, `admin restart` (but not `admin restart status`) `server:restart`. Server settings are the core
[`config`](../../README.md#config-providers) command; a Console plugin's settings are changed after its install with
`config set console-plugins.<id>.<key> <value>` (`config:write`). Lists take `--json` (the payload of the matching
route). Every sub-command writes output v2: typed tables and key-values (statuses, dates, durations, numbers),
callouts, progress for installs and checks, and follow-up actions (a row opens its detail command); an older web CLI
or MCP gets the same information as text and tables. Commands that remove or stop something ask first (`--yes` / `-y`
answers; where the command cannot ask, MCP or a script, it ends with exit code 1 and asks for `--yes`). `admin
updates` needs `updates:read` or `plugins:install`, like `GET /updates`.

Everything the Console's plugin pages do has a command: the module list and toggle (`admin plugins`, `show`,
`enable`, `disable`), a plugin's page (`admin plugins show`), the dependency graph (`deps`), the plugin store's server
plugins (`search`, `info`, the plan before `install`/`update`/`remove`, `installed`), its Console plugins (`admin
console ...`, `config` for their settings), and the Updates tab (`admin updates [check]`).

| Command | Permission | Does |
|---|---|---|
| `admin`, `admin status [--json]` | `admin:access` | Server package and version, platform, uptime, memory, CPU, connections, commands, jobs, features (`GET /status`) |
| `admin status --history [--minutes 60] [--json]` | `admin:access` | Summary of the status samples of the last minutes (1-1440): count, min/avg/max memory and CPU, peak connections (`GET /status/history`) |
| `admin plugins`, `admin plugins list [--json]` | `admin:access` | Command modules: id, name, version, enabled or disabled, commands; each row opens `admin plugins show <id>` (`GET /plugins`) |
| `admin plugins show <id> [--json]` | `admin:access` | One plugin as its Console page shows it: version, status (with a callout when it needs configuration, other plugins or a restart, or failed), source, package, module state and commands, settings provider, requires, required by, install record; actions Configure (`config get <provider>`), Enable/Disable, Dependencies, Restart, Remove (`GET /plugins/{id}`, `/plugins/installed`, `/server/marketplace/installed`) |
| `admin plugins enable <id> [--json]`, `admin plugins disable <id> [--yes] [--json]` | `admin:access` | Turns a module's commands on or off, like `POST /plugins/{id}/toggle` but idempotent (`... is already enabled.`); disabling asks first; the `admin` module itself cannot be disabled from the terminal |
| `admin plugins search [<query>] [--platform this\|all\|node\|python\|dotnet] [--json]` | `admin:access` | The plugin store's server plugins: plugin, this server's package, version, platforms, publisher, verified, status (installed, update available, installable, blocked, in code) and why; each row opens `admin plugins info <name>` (`GET /server/marketplace/plugins`) |
| `admin plugins info <name> [--json]` | `admin:access` | One server plugin of the plugin store: package, latest, installed, status, publisher, platforms, and this server's versions with the server range each needs, what it requires, whether it may be installed (`GET /server/marketplace/plugins/{name}`) |
| `admin plugins installed [--json]` | `admin:access` | The server plugins installed from the plugin store: package, version, update available, status (loaded, pending restart, needs configuration, failed with its error, removed), when and by whom; callouts for the ones needing settings or a restart |
| `admin plugins deps [<id>] [--json]` | `admin:access` | Plugin dependencies: what a plugin requires (a status per line) and what requires it; without an id, every plugin with dependencies and the problems (`GET /plugins/dependencies`) |
| `admin plugins install <name>[@version] [--no-deps] [--dry-run] [--yes] [--json]` | `admin:access`, `plugins:install` | Shows the plan when other plugins come with it (`GET /server/marketplace/plan`), asks (default yes), then installs this server's package with the API's checks, and the plugins it requires first (`--no-deps`: alone); it runs after a restart (`POST /server/marketplace/installed`). `--dry-run`: the plan only (exit 1 when it cannot be done) |
| `admin plugins update <name>[@version] [--force] [--dry-run] [--yes] [--json]` | `admin:access`, `plugins:install` | The plan, a confirm (default yes), then the newest compatible version or the one given, with what it requires; refused when installed plugins need the current version, unless `--force` (`PUT /server/marketplace/installed/{name}`) |
| `admin plugins remove <name> [--force] [--dry-run] [--yes] [--json]` | `admin:access`, `plugins:install` | The plugins that require it, then asks; refused while installed plugins require it, unless `--force` (which also answers the confirm); it runs until a restart (`DELETE /server/marketplace/installed/{name}`) |
| `admin updates [--json]` | `admin:access`, `updates:read` or `plugins:install` | The last update check: server and Console plugins from the plugin store, plugins added in code, the server package, each with the command (or the install line) that updates it (`GET /updates`) |
| `admin updates check [--json]` | `admin:access`, `updates:read` or `plugins:install` | Checks the plugin store and NuGet now, then lists the updates (`POST /updates/check`) |
| `admin clients [--json]` | `admin:access` | Connected WebSocket clients: id, type, connected since, address (`GET /ws/clients`) |
| `admin logs [--level warn,error] [--search <text>] [--service <name>] [--since 5m\|1h\|7d\|<ISO date>] [-n 50] [--json]` | `admin:access`, `logs:read` | The newest matching log entries (1-1000), oldest first, as a table time, level, source, message, from the log store `GET /logs` reads: the in-memory history, or Seq with `Qodalis.Server.Plugin.Logs.Seq` (`--service` filters by the service that wrote the entries, which only a persistent store such as Seq records) |
| `admin console`, `admin console list [--json]` | `admin:access` | The Console plugins installed from the plugin store: page id, package, version, update available, when and by whom (`GET /console/marketplace/installed`) |
| `admin console search [<query>] [--json]` | `admin:access` | The plugin store's Console plugins: package, version, publisher, verified, status and why, a missing server plugin (`GET /console/marketplace/plugins`) |
| `admin console info <name> [--store] [--json]` | `admin:access` | An installed plugin: page, files, and its settings with their values, defaults and rules; `--store`: the plugin store's entry and versions, installed or not (`GET /console/marketplace/plugins/{name}`) |
| `admin console config <name> [--json]` | `admin:access` | Its settings and values, where they live (provider `console-plugins`, section `<id>`) and the `config set` that changes one (`GET /console/marketplace/installed/{name}/config`) |
| `admin console install <name>[@version] [--config '<json>'] [--json]` | `admin:access`, `console:install` | Installs the newest version this Console runs, or the one given, with values for its settings, with the API's checks (`POST /console/marketplace/installed`) |
| `admin console update <name> [--config '<json>'] [--json]` | `admin:access`, `console:install` | Updates to the newest version, reporting the settings it drops (`PUT /console/marketplace/installed/{name}`) |
| `admin console remove <name> [--yes] [--json]` | `admin:access`, `console:install` | Asks, then removes the page, its files and its settings (`DELETE /console/marketplace/installed/{name}`) |
| `admin restart [--yes] [--reason <text>]` | `admin:access`, `server:restart` | The changes waiting for a restart and the mode, then asks `Restart the server now?` (`--yes` / `-y` answers it; where the command cannot ask, MCP or a script, it ends with exit code 1 and asks for `--yes`); restarts the server like `POST /server/restart` (audited with `via: command`; see [Restart](../../README.md#restart)) |
| `admin restart status [--json]` | `admin:access` | Start time, restart mode and supervisor (or why it cannot restart), the pending changes (`GET /server/restart`) |

`admin console`, `admin updates` and `admin plugins search|info|installed|install|update|remove` are left out when
the plugin store is turned off (`config.Marketplace.Enabled = false`).

On a server without the users plugin, `/execute` is open, and so are these commands. To follow the log live, use
`server logs` of the web CLI plugin `@qodalis/cli-server-logs` (the `/ws/v1/qd/logs` socket, `logs:read`).

How the web CLI shows them (an older web CLI or MCP gets the same as `Key: value` lines and `a | b` tables):

```text
$ admin plugins
ID         Name       Version  Status      Commands
weather    weather    1.0.0    ● enabled          1
databases  databases  1.0.0    ● enabled          1
admin      admin      1.0.0    ● enabled          1

$ admin plugins show weather
🔌 weather 1.0.0
Source    code
Module    ● enabled
Commands  [weather]
Settings  none
Required by  none
1 Disable

$ admin plugins disable weather
? Disable weather? Its 1 command is refused until it is enabled again. (y/N) y
Disabled weather (1 command).

$ admin logs --level warn,error -n 2
Last 2 of 7 entries
Time                 Level    Source                                  Message
2026-11-25 10:01:12  ● WARN   Qodalis.Server.Plugin.Jobs.QdJobScheduler  cleanup took 12 s
2026-11-25 10:03:40  ● ERROR  Microsoft.EntityFrameworkCore           connection timeout

$ admin console search
Package                       Version  Publisher  Verified  Status         Detail
@qodalis/console-module-jobs  1.1.0    @qodalis   ✓         ● installable
@acme/console-plugin-tickets   2.0.0    @acme      ✗         ● blocked      unverified publisher

$ admin console install @acme/console-plugin-tickets --config '{"refreshSeconds":1,"mode":"huge"}'
Error: validation failed
  refreshSeconds: must be at least 5
  mode: must be one of: compact, full

$ admin console install @acme/console-plugin-tickets --config '{"refreshSeconds":60}'
✓ Installed @acme/console-plugin-tickets@1.0.0: the Console page "Tickets" (/x/tickets).
1 Settings · 2 Info

$ admin console config @acme/console-plugin-tickets
🔑 @acme/console-plugin-tickets settings
Key             Value              Type      Default            Rule                  Changed
refreshSeconds  60                 number    30                 min 5; max 3600       ✓
columns         ["name","status"]  string[]  ["name","status"]                        ✗
mode            compact            enum      compact            one of compact, full  ✗
ℹ Changing them
  They live in the config provider console-plugins, section tickets (version 1): config set
  console-plugins.tickets.<key> <value> changes one, config reset console-plugins.tickets.<key> restores its default.
1 Show in config · 2 Change

$ admin console update @acme/console-plugin-tickets --config '{"theme":"dark"}'
Updated @acme/console-plugin-tickets from 1.0.0 to 2.0.0.
⚠ Settings dropped (the new version no longer accepts them): refreshSeconds, mode
1 Settings

$ admin console remove @acme/console-plugin-tickets
? Remove the Console plugin @acme/console-plugin-tickets@2.0.0 (the page tickets) and its settings? (y/N) y
Removed @acme/console-plugin-tickets@2.0.0 (the page tickets).
```

Server plugins (the restart between the two `admin plugins installed`):

```text
$ admin plugins search
Plugin   Package                     Version        Platforms             Publisher  Verified  Status         Detail
weather  Qodalis.Server.Plugin.Weather  1.0.0-beta.31  dotnet, node, python  qodalis    ✓         ● installable
kanban   (not for dotnet)                           node                  acme       ✗         ● blocked      not available for dotnet

$ admin plugins install store --dry-run
Plugin    Action      Version  From  Detail
store     ● install   2.0.0
contacts  ● install   1.3.0          required by store (>=1.2)
ℹ The plan can be carried out
  Nothing was changed (--dry-run).

$ admin plugins install weather@1.0.0-beta.30
? Install weather 1.0.0-beta.30? (Y/n)
✓ Installed weather: Qodalis.Server.Plugin.Weather@1.0.0-beta.30.
⚠ Restart required
  Restart the server to apply it: admin restart (or the Console).
1 Restart

$ admin plugins installed
1 server plugin(s) from https://plugins.qodalis.com (install: verified)
Plugin   Package                     Version        Update  Status     Error  Installed      By
weather  Qodalis.Server.Plugin.Weather  1.0.0-beta.30  ✓       ● pending         1 minute ago   anonymous
⚠ Restart required
  weather: Restart the server to apply it: admin restart (or the Console).
1 Update weather · 2 Restart

$ admin plugins remove weather
? Remove the server plugin weather 1.0.0-beta.31? (y/N) y
Removed weather (Qodalis.Server.Plugin.Weather@1.0.0-beta.31).
⚠ Restart required
  Restart the server to apply it: admin restart (or the Console).
1 Restart

$ admin updates
Last checked  10 minutes ago
Updates       1
Kind           Name     Package                     Current        Latest         Update with
server plugin  weather  Qodalis.Server.Plugin.Weather  1.0.0-beta.30  1.0.0-beta.31  admin plugins update weather
1 Check now
```

## License

MIT

## The Qodalis Console's names

The admin UI is the **Qodalis Console**: the routes `/api/v1/qd/console/extensions` and `/api/v1/qd/console/marketplace/*`,
the permission `console:install`, the event `console:extensions-changed`, the config provider `console-plugins` (folder
`<data dir>/console-plugins`), `admin console ...` and the official modules' packages `@qodalis/console-module-<id>`.
The old "dashboard" names (routes, `dashboard:install`, `dashboard:extensions-changed`, `dashboard-plugins`,
`admin dashboard ...`, `@qodalis/cli-dashboard-module-<id>`, `AdminConfig.DashboardPath`, `dashboardPlugins`) were
removed in 3.1.0. The npm pin in `package.json` is `@qodalis/console`; the build takes the sibling `qodalis-console`
repo, then `@qodalis/console`.

## Error pages

The server answers an unmatched `GET`/`HEAD` that accepts `text/html` (an `Accept` header naming `text/html` or `application/xhtml+xml`; `*/*` or none does not count) with its own page, outside `/api` and `/ws`; every other request keeps the framework's answer (an empty 404). Kinds 404, 403 (the host-not-allowed refusal), 500 (an exception no middleware took, never its message or stack) and 503 (Maintenance). Under `/api` and `/ws` the answers are always JSON: an unknown path is `404 { "error": "Not found", "code": "not_found" }` for every method (a route that matched and answers 404 itself keeps its answer), an unexpected exception is `500 { "error": "Internal server error", "code": "internal" }` with no detail (the detail goes to the log once). Headers of a page: `Content-Type: text/html; charset=utf-8`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff`, `Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; img-src 'self' data:; base-uri 'none'; form-action 'none'`, `Referrer-Policy: no-referrer`, `Vary: Accept, Accept-Language`, 503 also `Retry-After: 120`; `HEAD` has no body. The built-in page is chosen by `Accept-Language` (quality, then order; region tags by their base) among `en de es fr it ja ko pt ro ru zh`, English otherwise.

Settings, section `errorPages` of the `console` provider (written with `config:write`, like every setting): `notFound`, `noAccess`, `serverError`, `maintenancePage` (string, `editor: html`, empty or `null` = built-in page) and `maintenance` (boolean, default false). Tokens `{{path}}`, `{{status}}`, `{{serverName}}`, `{{homeUrl}}` are filled in **one pass**, HTML-escaped, so a value is never read as a token. `{{path}}` is the decoded path without the query, at most 500 characters. `serverName` is the branding name, else the app name (`SetAppInfo`), else `Qodalis Server`. `homeUrl` is `/` while a site or the Console redirect answers `/`, else `/qd/admin/`. A page is refused on save (400) when it is not text, is longer than 256 KB (UTF-8 bytes), contains `<script`, `<iframe`, `<object`, `<embed` or `<base`, contains `http-equiv`, or has an attribute `on...=` inside a start tag. `GET /api/v1/qd/console/error-pages/defaults?language=` (admin access) answers `{ items: [{ status, setting, html }], total: 4 }`, the built-in pages with their tokens, for the editor. Builder: `AddAdmin(a => a.SetErrorPage(404, html))` sets the default of a kind (a stored value wins; a refused page throws).

While `maintenance` is on, an unmatched address and every site answer 503 with the maintenance page; `/qd`, `/api` and `/ws` and the routes of plugins and the host are not affected. The core server exposes the plugin service `server.errorPages` (`QdErrorPages`): a plugin that owns an address (the site plugin, for the root site's own 404) adds an owner with `AddNotFoundOwner`; it runs after every route.

Terminal commands for the pages (the settings `console` / `errorPages` written through the config service, so they are validated, audited and need `config:write` and a signed-in caller): `admin maintenance status|on|off` and `admin error-pages show [404|403|500|503] [--default]|set <page> --html <text>|--file <path in Files>|reset <page>` (`--file` also needs `files:read`).
