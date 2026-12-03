# Qodalis.Cli.Plugin.Audit

The audit log of the Qodalis CLI Server: who did what, to whom or what, and when. It keeps the entries
(`IAuditStore`), serves them at `/api/v1/qcli/audit` and is the Qodalis Console's **Audit** page and the CLI's `audit`
command. The [users plugin](../users/README.md) adds it and records sign-ins, failed sign-ins, user, group, token and
shell events; an application records its own changes in the same log.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Audit
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.Audit.Extensions;

builder.Services
    .AddControllers()
    .AddCli(cli =>
    {
        cli.AddUsers();   // adds the audit plugin too
        cli.AddAudit();   // or on its own, without the users plugin
    });
```

## Recording your own changes

Resolve `IAuditStore` (`Qodalis.Cli.Abstractions.Audit`) and log an entry:

```csharp
await auditStore.LogAsync(new AuditEntry
{
    Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
    Event = "role.save",
    Actor = currentUser.Email,
    Target = "role:editor",
    Properties = new() { ["permissions"] = new[] { "jobs.view" } },
});
```

An entry has the `Event`, the user it is about (`Username`), who did it (`Actor`), what else it is about (`Target`,
e.g. `group:admins`), `Details`, `Metadata` (address, session) and the application's own values (`Properties`).

## API

| Endpoint | Permission | Description |
|---|---|---|
| `GET /api/v1/qcli/audit?event=&username=&actor=&from=&to=&limit=&offset=` | `audit:read` | Entries newest first; filters are exact and case-insensitive; `from`/`to` (ISO 8601 or epoch milliseconds) keep `from <= timestamp < to`; 100 entries without a `limit`, at most 1000 |
| `DELETE /api/v1/qcli/audit` | `audit:clear` | Clears the log, then records `audit_cleared` with who did it |

The permissions apply on a protected server (users plugin, `ProtectServer`). A store of your own receives the time
range as `AuditQueryOptions.From`/`To`.

## Events

Every recorded entry, the users plugin's and the application's own alike, is published as `audit:recorded` on the
server's event bus (`ICliEventBus`) and sent on the events WebSocket to sockets with `audit:read`: the entry as the API
returns it, flat, with its time as the event's `timestamp` (ISO 8601). The plugin wraps the registered store in
`CliEventAuditStore` (`CliEventAuditStore.Unwrap(store)` returns yours); register your store before `AddCli` finishes
(`SetAuditStore`, or in the service collection before `AddAudit`/`AddUsers`).

## Storage

The default store keeps the latest 1000 entries in memory (failed sign-ins apart, at most 200, so a flood of them keeps
the rest). Keep the log in a database with [Qodalis.Cli.Plugin.Audit.EfCore](../audit-efcore/README.md)
(`cli.AddEfCoreAuditStore(...)`), or implement `IAuditStore` and register it with `cli.SetAuditStore<T>()`.
`IAuditStore.PruneAsync(before)` deletes old entries; run it on a schedule for a store that keeps everything.

## Console page

The Qodalis Console's Audit page (`@qodalis/console-module-audit`, `audit:read`) comes with this package, with the command palette's audit search. It is embedded in the package at build (from the sibling qodalis-console (or cli-server-dashboard) repo, else the npm package) and served at `/qcli/modules/audit` outside the API; `cli.ConfigureConsoleModule("audit", files)` serves another build, `null` leaves it out (see the root README's [Console modules](../../README.md#console-modules)).

## Terminal commands

No server-side command: the web CLI plugin [`@qodalis/cli-users`](https://www.npmjs.com/package/@qodalis/cli-users)
reads the log through `GET/DELETE /api/v1/qcli/audit`.

| Command | Permission | Does |
|---|---|---|
| `audit` | `audit:read` | The audit log, newest first |
| `last [user]` | `audit:read` | Sign-in history (logins, logouts, failures) |
| `audit clear` | `audit:clear` | Clears the audit log (asks first) |

## Install from the Console or in code

The package declares an entry point (`AuditPluginEntry`, plugin id `audit`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<AuditPluginEntry>(new { maxEntries = 5000 });
```

Its settings (config provider `audit` unless noted; code options are their defaults, saved settings override them):
`maxEntries` (the in-memory log's size); a store the host set is kept. A required setting without a value lists the plugin as `needs-configuration` with `missing`; see
[Server plugins](../../README.md#server-plugins-from-code-or-the-console).

## License

MIT
