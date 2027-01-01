# Qodalis Server (.NET)

A **Qodalis server** runs commands and plugins behind your application. Two products by Qodalis Solutions work with it: **Qodalis Console**, the web interface to operate it, and **Qodalis CLI**, the terminal where every server feature is also a command. The server (Node.js, .NET or Python, the same API on all three) runs inside your application or on its own, and plugins add users and sign-in, jobs, flows, content, reports, messaging, files, databases, Docker, a public API, and your own. The [Qodalis Console](https://github.com/qodalis-solutions/qodalis-console) is the web interface of a server, with pages for every plugin, permissions per person and group, 11 languages and light and dark themes. The [Qodalis CLI](https://cli.qodalis.com/docs) is the terminal you embed in Angular, React, Vue or plain TypeScript, where every server feature is also a command. It all runs on your own machines (on premise, your cloud account, a container next to your app); a hosted service with a private instance per organization is planned and not available yet.

This repository is the **.NET server** (ASP.NET Core): you write command processors in C# and add plugins, and it serves the Console and the terminal. How to install and mount it follows.

[![NuGet](https://img.shields.io/nuget/v/Qodalis.Server?label=Qodalis.Server)](https://www.nuget.org/packages/Qodalis.Server)
[![NuGet](https://img.shields.io/nuget/v/Qodalis.Server.Abstractions?label=Qodalis.Server.Abstractions)](https://www.nuget.org/packages/Qodalis.Server.Abstractions)
[![Build & Test](https://github.com/qodalis-solutions/server-dotnet/actions/workflows/build.yml/badge.svg)](https://github.com/qodalis-solutions/server-dotnet/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)

## Overview

You write command processors in C#, register them with `AddQd()`, and the Qodalis web terminal discovers and runs them over REST and WebSocket. Optional plugins add a file system API, data explorer providers (SQL, MongoDB, Redis, ...), scheduled jobs, users and API tokens, an admin console and an MCP endpoint for AI clients.

It is one of three Qodalis servers that expose the same API:

| Repository | Role |
|---|---|
| [web-cli](https://github.com/qodalis-solutions/web-cli) | Qodalis CLI: the terminal for the browser (Angular, React, Vue, vanilla) and its client plugins |
| **server-dotnet** | This server (.NET / ASP.NET Core) |
| [server-node](https://github.com/qodalis-solutions/server-node) | Node.js / Express server |
| [server-python](https://github.com/qodalis-solutions/server-python) | Python / FastAPI server |
| [qodalis-console](https://github.com/qodalis-solutions/qodalis-console) | Qodalis Console, the web interface of the servers, served by the admin plugin at `/qd/admin` |
| [mcp-cli](https://github.com/qodalis-solutions/mcp-cli) | `@qodalis/mcp-cli`, a stdio MCP bridge for Claude Code and other MCP clients |

Requires **.NET 10**.

## Quick start

```bash
dotnet new web -n MyQdServer && cd MyQdServer
dotnet add package Qodalis.Server
```

`Program.cs`:

```csharp
using Qodalis.Server;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddControllers()
    .AddQd(cli =>
    {
        // CORS and WebSocket Origin allow-list (the library configures no CORS otherwise).
        qd.SetAllowedOrigins("http://localhost:4200");
        qd.AddProcessor<GreetCommandProcessor>();
    });

var app = builder.Build();

app.UseWebSockets();
app.UseCors();
app.MapControllers();
app.UseQd();

app.Run();

public class GreetCommandProcessor : CliCommandProcessor
{
    public override string Command { get; set; } = "greet";
    public override string Description { get; set; } = "Greets the user";

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
        => Task.FromResult($"Hello, {command.Value ?? "World"}!");
}
```

Run it with `dotnet run`, then point a web-cli terminal at the server URL and type `greet Alice`. See the [web-cli docs](https://cli.qodalis.com/docs) for the client side.

Optionally serialize responses in camelCase and close open sockets cleanly on shutdown, as the bundled host does:

```csharp
builder.Services.AddControllers().AddQd(/* ... */).AddJsonOptions(o =>
{
    o.JsonSerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
    o.JsonSerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});

// after app.UseQd():
var events = app.Services.GetRequiredService<Qodalis.Server.Services.IQdEventSocketManager>();
var logs = app.Services.GetRequiredService<Qodalis.Server.Services.IQdLogSocketManager>();
app.Lifetime.ApplicationStopping.Register(() =>
{
    events.BroadcastDisconnectAsync().GetAwaiter().GetResult();
    logs.BroadcastDisconnectAsync().GetAwaiter().GetResult();
});
```

## Features

- **Command processors** with typed parameters, aliases, defaults, sub-commands, permissions and streaming output (`ICliStreamCommandProcessor`).
- **Modules** that bundle processors (`ICliModule` / `CliModule`), plus assembly scanning.
- **Dependency injection**: processors registered by type are resolved from the ASP.NET Core container.
- **WebSockets** for server events, log streaming and an opt-in, authenticated PTY shell.
- **Plugins**: file system (memory, OS, JSON, SQLite, EF Core, S3), data explorer (SQLite, PostgreSQL, MySQL, SQL Server, MongoDB, Redis, Elasticsearch), jobs, users, Qodalis Console, AWS.
- **MCP endpoint** that exposes commands and plugin features as tools to AI clients.
- **Config providers**: the server's settings, read and changed at runtime from the Console, the `config` command and MCP tools, each provider in its own store or the default one: memory, a JSON file, a section of appsettings.json, a database or Redis.
- **Version discovery** so clients negotiate the API version.

## Packages

| Package | Purpose |
|---|---|
| [`Qodalis.Server.Abstractions`](https://www.nuget.org/packages/Qodalis.Server.Abstractions) | Interfaces for plugin authors (`ICliCommandProcessor`, parameters, modules, data explorer, jobs, shared definition sources, the parameter model the run kinds and the YAML reader/writer core of flows and runtime jobs) |
| [`Qodalis.Server`](https://www.nuget.org/packages/Qodalis.Server) | ASP.NET Core integration: controllers, `QdBuilder`, WebSockets, MCP, base classes |

Plugins are published separately; see [Plugins](#plugins).

## Writing commands

### Parameters

```csharp
public class TimeCommandProcessor : CliCommandProcessor
{
    public override string Command { get; set; } = "time";
    public override string Description { get; set; } = "Shows the current server time";

    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
    [
        new CliCommandParameterDescriptor
        {
            Name = "utc",
            Description = "Show time in UTC",
            Type = CommandParameterType.Boolean,
        },
        new CliCommandParameterDescriptor
        {
            Name = "format",
            Aliases = ["-f"],
            Description = "Date/time format string",
            Type = CommandParameterType.String,
            DefaultValue = "yyyy-MM-dd HH:mm:ss",
        },
    ];

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
    {
        var utc = command.Args.ContainsKey("utc");
        var format = command.Args.TryGetValue("format", out var f) ? f.ToString()! : "yyyy-MM-dd HH:mm:ss";
        var now = utc ? DateTime.UtcNow : DateTime.Now;
        return Task.FromResult($"{(utc ? "UTC" : "Local")}: {now.ToString(format)}");
    }
}
```

Parameter types (`CommandParameterType`): `String`, `Number`, `Boolean`, `Array`, `Object`.

### Sub-commands

Nest processors through `Processors` to build hierarchies such as `math add --a 5 --b 3`:

```csharp
public class MathCommandProcessor : CliCommandProcessor
{
    public override string Command { get; set; } = "math";
    public override string Description { get; set; } = "Performs basic math operations";
    public override bool? AllowUnlistedCommands { get; set; } = false;
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; } =
        [new MathAddProcessor(), new MathMultiplyProcessor()];

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
        => Task.FromResult("Usage: math add|multiply --a <number> --b <number>");
}
```

### Processor members

| Member | Type | Default | Description |
|---|---|---|---|
| `Command` | `string` | required | Command name |
| `Description` | `string` | required | Help text |
| `HandleAsync` | method | required (unless the output method is written) | Execution logic, returns the output text |
| `HandleOutputAsync` | method (`ICliOutputCommandProcessor`) | – | Writes typed blocks, see [Output v2](#output-v2-the-output-method) |
| `Parameters` | `IEnumerable<ICliCommandParameterDescriptor>?` | `null` | Declared parameters |
| `Processors` | `IEnumerable<ICliCommandProcessor>?` | `null` | Sub-commands |
| `AllowUnlistedCommands` | `bool?` | `null` | Accept sub-commands not in `Processors` |
| `ValueRequired` | `bool?` | `null` | Require a positional value |
| `AcceptsRawInput` | `bool?` | `null` | Take an optional positional input |
| `RequiredPermissions` | `IEnumerable<string>?` | `null` | Permissions checked on execute (users plugin) |
| `Aliases` | `IEnumerable<string>?` | `null` | Other names; the server resolves them (and their permissions) like the command |
| `Examples` | `IEnumerable<CliCommandExample>?` | `null` | Example lines (`new("time --utc", "UTC time")`) shown by `help <command>` in the web CLI |
| `Documentation` | `string?` | `null` | Longer help text for `help <command>` (paragraphs separated by a blank line) |
| `Module`, `Icon` | `string?` | `server:<name>`, 🖥 | The group and emoji the web CLI's `help` lists the command under |

A parameter's `AllowedValues` lists the only values it takes: the web CLI shows them in help, completes them with Tab
and refuses others before sending; MCP tools list them as an `enum`. `Examples` lists example values, shown in help and
as `examples` in MCP. Every member above is a default interface member,
so processors that implement `ICliCommandProcessor` directly keep compiling.
| `Version` | `string` | `"1.0.0"` | Processor version |
| `Author` | `ICliCommandAuthor` | library author | Author metadata |

### Command input

`CliProcessCommand` carries the parsed input:

| Property | Description |
|---|---|
| `Command` | Command name (`time`) |
| `Value` | Positional argument (`hello` in `echo hello`) |
| `Args` | Named parameters (`--format "HH:mm"`) |
| `ChainCommands` | Sub-command chain (`["add"]` in `math add`) |
| `RawCommand` | Original input |
| `Data` | Arbitrary payload from the client |

### Paging

A command that lists records pages them, so a terminal never gets thousands of rows. Declare `--skip` / `--take`, read them and write the rows with `WritePagedTable`; the web terminal prints `Rows 51–100 of 236 · next: orders --skip 100` under the table.

```csharp
using Qodalis.Server.Abstractions.Helpers;

public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = QdPaging.Parameters();

public async Task<ICliStructuredResponse?> HandleStructuredAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
{
    var page = QdPaging.From(command);          // --skip (default 0), --take (default 50, at most 500)
    var total = await db.Orders.CountAsync(cancellationToken);
    var rows = await db.Orders.OrderBy(o => o.Id).Skip(page.Skip).Take(page.Take)
        .Select(o => new[] { o.Id.ToString(), o.Customer }).ToArrayAsync(cancellationToken);

    var builder = new CliResponseBuilder();
    builder.WritePagedTable(["Id", "Customer"], rows, page, total);   // or hasMore: when the total is costly
    return builder.Build();
}
```

Tables from commands that do not page are cut at `QdServerOptions.MaxTableRows` (default 200, `0` = no limit) and the terminal says rows were left out.

### Output v2: the output method

A command that implements `ICliOutputCommandProcessor` writes typed blocks through `ICliOutput` instead of returning
text: headings, typed tables (statuses with a tone, sizes, durations, dates, booleans, tags), key-values, panels,
badges, trees, code, diffs, sparkline and bar charts, callouts, links, follow-up actions, live progress and prompts.
The server sends each block as it is written on `/execute/stream` and collects them on `/execute` and MCP. A client
that only renders v1 blocks (no `outputVersion: 2` in the request: older web CLIs, MCP) gets them downgraded to
text, tables, lists and key-values, so the command is written once. The output method wins over the stream,
structured and text methods; `CliCommandProcessor.HandleAsync` returns the plain text of the blocks, so a processor
that writes the output method does not need to override it.

```csharp
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;

public class CliJobsListProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "jobs";
    public override string Description { get; set; } = "Lists the jobs";

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var jobs = await store.ListAsync(ct);
        output.Heading("Jobs", icon: CliIcons.Clock);
        output.Table(jobs,                                   // objects: cells read by key (Last run -> lastRun)
            [
                Col.Text("Name"),
                Col.Status("State", new() { ["running"] = CliTones.Success, ["failed"] = CliTones.Error }),
                Col.Duration("Took"),                        // milliseconds or a TimeSpan: "1.5 s", "5m 3s"
                Col.DateTime("Last run"),                    // a DateTime: ISO 8601, shown "3 min ago"
            ],
            new CliTableOptions { RowCommand = j => $"jobs show {((Job)j).Name}" });
        if (jobs.Any(j => j.State == "failed")) output.Callout("warning", "Some jobs failed", title: "Heads up");

        if (await output.ConfirmAsync("Prune the history?", @default: false))   // --yes answers it
        {
            var progress = output.Progress("Pruning", total: jobs.Count);
            // ... progress.Update(n); ...
            progress.Done("Pruned");
        }
        output.Actions([new CliAction { Label = "Logs", Command = "admin logs" }]);
        return 0;
    }
}
```

- **Prompts** (`ConfirmAsync`, `SelectAsync`, `MultiSelectAsync`, `InputAsync`, `PasswordAsync`) are asked only on an
  interactive `/execute/stream` request (`interactive: true`): the server sends `event: prompt` and the client
  answers with `POST /api/v1/qd/execute/stream/answer` (`{ streamId, id, value }` or `{ streamId, id, cancelled:
  true }`; 204, or 404 for an unknown, finished or someone else's prompt). A confirm is answered `true` by its flag
  (`--yes` by default). Without a client that can answer, a prompt returns its default, or throws
  `CliPromptUnavailableException`: uncaught, the command ends with exit code 1 and `This command needs an answer (...)`.
  A prompt waits `QdServerOptions.PromptTimeoutSeconds` (default 300) and is cancelled when the request ends.
  Prompts live in the server's memory: behind a load balancer, use sticky sessions.
- **Live updates**: a block written again with the same id (`output.Update(id, block)`, a progress handle) replaces
  the earlier one; `/execute` keeps the last version of each id.
- `Col.*`, `CliTyped.*` (typed key-value entries), `Span.Of` / `Icon.Of` (rich text), `CliTones`, `CliIcons` and
  `CliColumnTypes` are in `Qodalis.Server.Abstractions` / `Qodalis.Server.Models`. `CliCollectingOutput` collects the
  blocks for tests. `CliOutputFormat.FormatCell` and `CliOutputDowngrade.DowngradeOutput` are the shared rules
  (the same in the Node and Python servers). The demo's `demo output [--prompt]` writes one of every block.
- `GET /capabilities` reports `outputVersion: 2` and `prompts: true`.

### Registration

```csharp
builder.Services.AddControllers().AddQd(cli =>
{
    qd.AddProcessor<GreetCommandProcessor>();                // by type, resolved from DI (singleton)
    qd.AddProcessor(new TimeCommandProcessor());             // pre-built instance
    qd.AddProcessorsFromAssembly(typeof(Program).Assembly);  // every ICliCommandProcessor in the assembly
    qd.AddModule(new WeatherModule());                       // a module's processors
});
```

Core has one built-in command, `http` (`CliHttpCommandProcessor` in `Qodalis.Server.Processors`: `http get|post <url>` sent from the server, module `core`), which needs the `http:request` permission; hosts opt in with `cli.AddProcessor<CliHttpCommandProcessor>()`. The demo's example commands (`echo`, `status`, `system`, `hash`, `base64`, ...) live in `demo/Processors`, not in the packages.

Processors are singletons. To use scoped services such as a `DbContext`, inject `IServiceScopeFactory` and create a scope inside `HandleAsync`.

### Modules

```csharp
public class WeatherModule : CliModule
{
    public override string Name => "weather";
    public override string Version => "1.0.0";
    public override string Description => "Provides weather information commands";
    public override IEnumerable<ICliCommandProcessor> Processors { get; } = [new CliWeatherCommandProcessor()];
}
```

`plugins/weather/` is a complete reference module. A module can bring the permissions its commands require to the
[permission catalog](#permission-catalog): `Permissions` (`CliModulePermission(name, description, group)`), added by
`cli.AddModule` with surface `cli`; a name already in the catalog stays as registered (see `AwsModule`).
`GET /api/v1/qd/commands` lists a module's commands with the module's name as `module` (unless a command names one
itself), so the Console's Plugins page groups them under the module.

Each command, and each sub-command in `processors`, lists the permissions it declares itself (`RequiredPermissions`)
as `requiredPermissions`; the field is left out when it declares none. Running a command also needs the permissions of
the commands above it and, on a protected server, `commands:execute`; neither is repeated:

```json
{
  "command": "aws",
  "module": "aws",
  "requiredPermissions": ["aws:read"],
  "processors": [
    {
      "command": "s3",
      "processors": [
        { "command": "ls" },
        { "command": "rm", "requiredPermissions": ["aws:write"] }
      ]
    }
  ]
}
```

## Configuration

All options are set on the `QdBuilder` passed to `AddQd(cli => ...)`.

| Method | Description |
|---|---|
| `SetAllowedOrigins(params string[])` | CORS and WebSocket Origin allow-list; `http://127.0.0.1:*` matches any port. Same-origin requests always pass. |
| `EnableShell()` / `EnableShell(Action<QdShellOptions>)` | Enables the interactive shell sockets (off by default) |
| `AddMcp(Action<McpOptions>?)` | Enables `POST /api/qd/mcp` |
| `AddFileSystem(Action<FileSystemOptions>?)` | Enables `/api/qd/fs/*` |
| `AddDataExplorerProvider<T>(...)` / `AddDataExplorerProvider(instance, ...)` | Registers a data explorer source (read-only by default, see [Data explorer sources](#data-explorer-sources)) |
| `AddProcessor`, `AddProcessorsFromAssembly`, `AddModule` | Registers commands |
| `AddApplicationPart(Assembly)` | Adds a plugin assembly's controllers |
| `AddPermissions(Action<QdPermissionCatalogBuilder>, surface = "host")` | Adds entries to the permission catalog users pick from (see [Permission catalog](#permission-catalog)) |
| `Services` | The `IServiceCollection`, for plugin registrations |
| `ServerOptions.MaxTableRows` | Rows an unpaged table may return before it is cut (default 200, `0` = no limit); see [Paging](#paging) |
| `ServerOptions.PromptTimeoutSeconds` | Seconds a prompt waits for its answer before it is cancelled (default 300); see [Output v2](#output-v2-the-output-method) |
| `AddConfigProvider<T>()`, `AddConfigProvider(instance)`, `AddConfigProvider(sp => ...)` | Registers a config provider (see [Config providers](#config-providers)) |
| `SetConfigStore(store)`, `ConfigureConfig(o => ...)` | Where writable settings are kept; the `config` command and what the `host` provider lists |
| `WithoutQdRoutes()` | Leaves out every CLI route and socket (`/api/qd/*`, `/api/v1/qd/*`, `/api/v2/qd/*`, `/api/cli/*`, `/ws/*`): no controllers of core or plugins (also those MVC discovers on its own: a Web SDK host lists every referenced `Qodalis.Server*` assembly as an application part, and `AddQd` removes their controllers; the host's own controllers stay), `UseQd()` throws. For a service that only uses the guards and services, e.g. with the users plugin's `UseGuardOnly()`; the permission catalog, events and services stay |

### Permission catalog

The server keeps a catalog of the permissions users can choose when they grant them (the Console's and the console's pickers, `GET /api/v1/qd/permissions` of the users plugin). Each entry is `{ name, description, group, surface }`:

```json
{ "name": "files:read", "description": "List, read and download files", "group": "Files", "surface": "cli" }
```

Core registers the permissions its route policy checks and its `http` command needs (`commands:execute`, `shell:execute`, `http:request`, `files:read`, `files:write`, `data:query`, `jobs:read`, `jobs:manage`, `logs:read`, `admin:access`, `config:read`, `config:write`, `audit:read`, `audit:clear`, `events:read`, `events:publish`); the users plugin adds its 12 (`users:*`, `groups:*`, `sessions:*`, `tokens:*`); plugins add theirs when mounted (the flows plugin `flows:read|edit|publish|run|tasks|admin`, the jobs plugin `jobs:edit` for jobs defined at runtime, the databases plugin `databases:read|migrate|query`). None is granted to a group but `admin` (`*`): see the release note in the [change log](CHANGELOG.md). Your app adds the permissions its own routes check:

```csharp
qd.AddPermissions(p => p.Group("Rates")
    .Add("rates:read", "Official exchange rates")
    .Add("banks:read", "Banks and their buy and sell rates"));
```

- Your entries get the `host` surface: they are the only permissions a `host` API token can carry (see [host tokens](plugins/users/README.md#host-tokens-iapitokenmanager)). Plugins register theirs with `AddPermissions(configure, QdPermissionSurface.Cli)`.
- `IQdPermissionCatalog.All` lists the `cli` entries (core, then plugins, in registration order), then the `host` entries, whatever order the calls ran in. `Find(name)` is case-insensitive.
- A name is lower case with one `:` and no `*` (`^[a-z0-9_.-]+:[a-z0-9_.-]+$`); a description is 1-200 characters on one line, a group 1-64 characters. An invalid entry fails startup with `invalid permission entry: <name>`, a name already registered (case-insensitive, also one a plugin owns, in either call order) with `permission already registered: <name>`.
- Registration is startup only: `AddPermissions` after the catalog is first resolved throws.
- The catalog is for choosing, not for validating: groups and `cli` tokens still accept any permission, including wildcards and commands' own `RequiredPermissions`.

### Shell (`QdShellOptions`)

The shell gives OS-level access, so it is disabled unless enabled, and enabling it does not open it: exactly one access mode decides who may connect.

| Mode | When | Client sends |
|---|---|---|
| `users` | the users plugin is installed | `?ticket=` of a session holding `shell:execute` |
| `token` | `Token` is set (no users plugin) | `Authorization: Bearer <token>` (browsers: `?ticket=` from `POST /api/v1/qd/sessions/ws-ticket`, or `?_header_Authorization=Bearer%20<token>`) |
| `custom` | `Authorize` is set (no users plugin) | whatever the callback checks |
| `anonymous` | only with `AllowAnonymous = true` | nothing; logs a startup warning |
| `locked` | enabled, none of the above | every connection closed with `4401` |

```csharp
qd.EnableShell(o => o.Token = builder.Configuration["Shell:Token"]); // long random secret
```

From server 3.5.0 a `token`-mode server answers `POST /api/v1/qd/sessions/ws-ticket` (bearer = the shell token) with a single-use ticket valid for 30 seconds (`201 { ticket, expiresIn: 30 }`; `401` without a bearer, `403` for a wrong token, `503` when too many tickets are outstanding). The web terminal 3.0 and later uses it by itself when the token is in the server entry's `headers`, so the token is never in a URL. An older server (3.0 to 3.4) needs the users plugin or a `getWebSocketParams` workaround that puts the token in the URL. Clients that set headers themselves (scripts, non-browser clients) keep sending the header.

| Option | Default | Description |
|---|---|---|
| `Token` | none | Bearer token (constant-time comparison, never logged) |
| `Authorize` | none | `Func<HttpContext, ValueTask<bool>>` access check |
| `AllowAnonymous` | `false` | Ignored once `Token` or `Authorize` is set |
| `MaxSessionsPerUser` | `3` | Per user or remote address (close `4429`) |
| `MaxSessions` | `20` | Total concurrent shells |
| `IdleTimeout` | 15 min | Without input (close `4408`); `null` = never |
| `MaxDuration` | none | Total lifetime |
| `SessionCheckInterval` | 30 s | Users-mode re-validation (capped at 60 s) |
| `WorkingDirectory` | server user's home | |
| `Shell` | detected (`$SHELL`, bash, sh; PowerShell on Windows) | |
| `EnvironmentAllow` / `EnvironmentSet` | empty | Extra variables passed through / set |

The child process gets a minimal environment (`PATH`, `HOME`, `USER`, `LANG`, `TERM`, `COLUMNS`, `LINES`, `SHELL` plus the lists above), never the full server environment. When a shell ends, its whole process tree is terminated, including detached and double-forked children (tracked by a per-shell `QD_SHELL_ID` environment marker). In users mode an open shell closes when its session ends or loses `shell:execute`, and the audit log records `shell_opened` / `shell_closed`. `GET /api/v1/qd/capabilities` reports `shell` and `shellAuth`.

Rejected connections are accepted and then closed with a readable code: `4401` (login required, session ended, not configured), `4403` (forbidden), `4404` (disabled), `4408` (timed out), `4429` (too many sessions). A disallowed `Origin` gets HTTP 403.

### MCP (`McpOptions`)

```csharp
qd.AddMcp(o =>
{
    o.Tools = ["weather_*", "fs_*", "server_info"]; // optional allow-list, trailing * = prefix
    o.Exclude = ["fs_delete"];                       // optional deny-list, applied after Tools
});
```

| Option | Default | Description |
|---|---|---|
| `Enabled` | `true` | Turn the endpoint off without removing the configuration |
| `Tools` | all | Allow-list of tool names |
| `Exclude` | none | Deny-list, applied after `Tools` |
| `Token` | none | Bearer token required when the server has **no** authentication provider |
| `Instructions` | none | Returned by `initialize` |
| `ReadOnly` | `false` | List and allow only tools annotated read-only |
| `Shell` | `false` | List and run the `shell_*` tools on the endpoint (see below) |

The endpoint is MCP Streamable HTTP, stateless, with JSON responses (`initialize`, `ping`, `tools/list`, `tools/call`). Tools are:

| Source | Tools | Permission |
|---|---|---|
| server | `server_info` | none |
| commands | one per leaf command, value-taking or parameterized processor (`weather_current`, `math_add`, ...) | `commands:execute` + `RequiredPermissions` |
| file system | `fs_list`, `fs_stat`, `fs_read`, `fs_write`, `fs_mkdir`, `fs_delete` | `files:read` / `files:write` |
| data explorer | 18 tools: `data_sources`, `data_schema`, `data_query`, `data_objects`, `data_describe`, `data_browse`, `data_count`, `data_explain`, `data_relations`, `data_access`, `data_cancel`, `data_export`, `data_saved_*` (a write needs the `confirmationToken` of its preview; see [MCP tools of the data explorer](#mcp-tools-of-the-data-explorer)) | `data:query` + the source's `RequiredPermissions` |
| flows plugin | `flows_list`, `flows_get`, `flows_steps`, `flows_schema`, `flows_check_yaml`, `flows_export`, `flows_validate`, `flows_runs`, `flows_stats`, `flows_run_get`, `flows_save_draft`, `flows_import`, `flows_publish`, `flows_set_enabled`, `flows_sources`, `flows_tasks`, `flows_task_get`, `flows_task_complete`, `flows_run`, `flows_run_retry`, `flows_run_cancel`, `flows_actions_*` | `flows:read` / `edit` / `publish` / `run` / `tasks` / `admin` |
| jobs plugin | `jobs_list`, `jobs_get`, `jobs_history`, `jobs_trigger`, `jobs_pause`, `jobs_resume`, `jobs_stop`, `jobs_cancel`, `jobs_delete_runs`; `jobs_definitions_list`, `_get`, `_schema`, `_check_yaml`, `_save`, `_delete`, `_test` | `jobs:read` / `jobs:manage` / `jobs:edit` |

With the users plugin, requests authenticate with a session or an API token (`Authorization: Bearer qd_pat_...`) and `tools/list` only lists what the caller may call. Plugins add tools by implementing `IMcpToolProvider` and calling `services.AddMcpToolProvider<T>()`.

Connect Claude Code directly, or through the [`@qodalis/mcp-cli`](https://github.com/qodalis-solutions/mcp-cli) bridge:

```bash
claude mcp add --transport http qd http://localhost:8046/api/qd/mcp --header "Authorization: Bearer <token>"
claude mcp add qd -e QD_URL=http://localhost:8046 -e QD_TOKEN=<token> -- npx -y @qodalis/mcp-cli
```

### Tool classes, previews and blocks

Every tool has a **class**: `read` (changes nothing), `change` or `destructive` (deletes or cannot be undone). The class comes from the tool's own `ClassifyAsync` when it has one,
else from the annotations: `DestructiveHint` is `destructive`, `ReadOnlyHint` is `read`, anything else is `change`. A command is `change` unless its processor sets `ReadOnly`
(it only reads) or `Destructive` (a processor cannot set both; a sub-command inherits its parent's mark unless it sets its own). The commands tool provider turns
the marks into `ReadOnlyHint` and `DestructiveHint`. The MCP endpoint does not use the class itself (it keeps the annotations and `McpOptions.ReadOnly`); the AI assistant uses it
to decide what asks for the person's approval. A tool whose class depends on its arguments sets `ClassifyAsync`: `data_query` answers per statement (a read for a `SELECT` or a
read-only source, `change` for a write, `destructive` for a `DROP`, a `DELETE` without a `WHERE` or several statements at once).

A tool may also set `PreviewAsync`: a dry run that changes nothing and answers a `QdToolPreview` with output v2 blocks (text, table, key-value, code, diff, callout). It is shown to
the person in an approval card (the flows, reports, jobs, messaging, config and plugin tools have one). **A preview is for the person only: it is never sent to the model.**
Both are also on the tool service `IQdTools` (`ListAsync`, `GetAsync`, `ClassifyAsync`, `ValidateAsync`, `PreviewAsync`, `CallAsync`), which the MCP endpoint and the assistant share.

`McpToolResult` carries an optional `Blocks`, the output v2 blocks behind `Text`. The commands provider fills it; the MCP endpoint ignores it, so what a client receives is unchanged.

The shell has tools too (`shell_run`, `shell_start`, `shell_read`, `shell_stop`, permission `shell:execute`; `shell_run` takes an optional `timeoutSeconds`, default 60 seconds,
capped by the shell's `MaxDuration` and at 86400). They exist when `EnableShell` is on in the `users` or `anonymous` access mode (with no shell token or `Authorize` callback), and the MCP endpoint
hides them unless `McpOptions.Shell` is `true` (default `false`, also in read-only mode). The tool service the AI assistant uses has them whenever the shell allows them.

### Security

Without an authentication plugin the server is open. Install the users plugin (`cli.AddUsers()` and `app.UseQodalisUsers()` before `app.UseQd()`); with its default `ProtectServer = true` every CLI route and socket requires a session, except sign-in and version discovery. `host` API tokens (created by your app for its own routes) are refused on every CLI route and socket, protected or not. See [plugins/users/README.md](plugins/users/README.md).

## Config providers

The server's configuration is read and changed through **config providers** that the server, its plugins and the host register: the same contract and JSON as the Node and Python servers. The admin plugin serves them over HTTP (the Console's Settings page), the `config` command in the terminal and the `config_*` tools over MCP.

```csharp
using Qodalis.Server.Abstractions.Config;

qd.AddConfigProvider(new QdStoredConfigProvider(new QdStoredConfigProviderOptions
{
    Id = "billing", Title = "Billing",
    Sections =
    [
        new()
        {
            Id = "invoices",
            Settings =
            [
                new() { Key = "dueDays", Type = QdConfigEntryTypes.Number, Default = 30,
                        Validation = new() { Min = 1, Max = 90 }, Apply = v => billing.DueDays = (int)v! },
                new() { Key = "apiKey", Type = QdConfigEntryTypes.Secret },
            ],
        },
    ],
}));
qd.SetConfigStore(new JsonFileConfigStore("config.json")); // the default store (default: in memory)
qd.SetAppSettingsConfigStore("billing");                   // billing in appsettings.json, section Qd:Config
```

- **Contract** (`Qodalis.Server.Abstractions.Config`): `IQdConfigProvider` (`Id`, `Title`, `Order`, `RequiredPermission`, `GetSectionsAsync`) and, for writable providers, `IQdConfigWriter` (`ValidateAsync`, `UpdateAsync`). Entries are typed `string`, `number`, `boolean`, `string[]`, `enum`, `secret`, `json`, `duration` (`500ms`, `30s`, `15m`, `12h`, `7d`) or `url`, with a source (`default`, `file`, `environment`, `database`, `runtime`), `mutable`, `requiresRestart`, `sensitive`, validation (`min`, `max`, `pattern`, `options`, `required`) and an `editor` hint. Each writable section has a version: a change made against an older one gets 409.
- **`QdStoredConfigProvider`** describes settings in code and keeps changes in its config store; `Apply` makes the effective value take effect at startup and after every change. `QdCustomConfigProvider.Create()` is the free key/value `custom` provider.
- **Stores** (a store keeps only the values changed from their defaults, with a version per section, keyed by provider and section: one store can serve several providers):

| Store | Source | Where |
|---|---|---|
| `InMemoryConfigStore` (default) | `runtime` | memory: changes apply at once and are lost on restart |
| `JsonFileConfigStore(path)` | `file` | one JSON file, rewritten on every change (temp file + rename, mode 0600) |
| `JsonFileConfigStore(path, new() { Section = "qd" })` | `file` | a section of a JSON settings file: `qd`, or nested as `app.qd` / `App:Qd`. The file is re-read on every write and only the section replaced: the other keys, their order, the indentation, line endings and the file's mode stay (comments are read but not kept) |
| `AppSettingsConfigStore` (`cli.SetAppSettingsConfigStore(id?)`) | `file` | the app's `appsettings.json` (or `appsettings.{Environment}.json`, `o.Environment = "Development"`) in the content root, section `Qd:Config`, each section with its version: `Qd:Config:<provider>:<section>:values:<key>`. A host reading the file with `reloadOnChange` (ASP.NET Core's default) sees every change in its `IConfiguration` |
| `EfCoreConfigStore` ([`Qodalis.Server.Plugin.Config.EfCore`](plugins/config-efcore/README.md), `cli.AddEfCoreConfigStore(o => o.UseNpgsql(...), providerId: "jobs")`) | `database` | table `QdConfig`, one row per section, the version a concurrency token |
| `RedisConfigStore` ([`Qodalis.Server.Plugin.Config.Redis`](plugins/config-redis/README.md), `cli.AddRedisConfigStore(o => o.Url = "redis://cache:6379/0", providerId: "jobs")`) | `database` | one Redis hash per section (`qd:config:<provider>:<section>`), writes checked against the version by a Lua script |

- **Each provider can have its own store** (some in `appsettings.json`, some in a database, some in Redis). The store a provider gets, first match wins:
  1. the host's store for its id: `cli.SetConfigStore(store, "jobs")`, `cli.SetConfigStore<TStore>("jobs")` (resolved from the container, one instance for every id and the default given that type), `cli.SetConfigStore(sp => ..., "jobs")`, `cli.ConfigureConfig(o => o.Stores["jobs"] = store)` (`SetConfigStore` wins for the same id), `AddEfCoreConfigStore(..., providerId)`, `AddRedisConfigStore(..., providerId)`, `SetAppSettingsConfigStore(id)`;
  2. the provider's own: `new QdStoredConfigProviderOptions { Store = store }`, `provider.SetStore(store)` before it is registered, `QdCustomConfigProvider.Create(store: ...)`, or the plugin that adds it: `ConfigureJobs(o => o.ConfigStore = ...)` (`jobs`), `AddUsers(o => o.ConfigStore = ...)` (`users`), `AddPortal(o => o.ConfigStore = ...)` (`portal`), `AddAdmin(o => o.LogsConfigStore = ...)` (`logs`);
  3. the default store: `cli.SetConfigStore(store)`, `SetConfigStore<TStore>()`, `SetConfigStore(sp => ...)`, `AddEfCoreConfigStore(...)` / `AddRedisConfigStore(...)` without an id, `SetAppSettingsConfigStore()`;
  4. in memory.

  A store for an id can also be set at runtime with `QdConfigRegistry.SetStore(store, id)`, until that provider is registered; afterwards it throws. Stored values are applied while the server starts; `QdConfigService.ReadyAsync()` waits for every store (`IQdConfigStore.ReadyAsync`, optional: e.g. the Redis store connects) and every provider's values. Versions and conflicts are per store and section. Implement `IQdConfigStore` (`ReadAsync`, `WriteAsync`, optional `Describe()` and `ReadyAsync`) to keep them elsewhere. Secrets are stored as given: keep the file, table or keys readable by the server only.
- **Where changes are saved**: every store says where it keeps the settings with `Describe()` (`{ kind: memory|file|database|redis|custom, title, detail, persistent }`), shown as each stored provider's `store` and as `defaultStore` by `GET /config`, on the Console's Config page and by `config list`. `detail` names the file (relative to the working directory, or its name only outside it) and its section, the provider, database name and table (`SQL Server database qd, table QdConfig`), or the Redis host, port, database and key prefix, never credentials or a connection string. A store returning null from `Describe()` is a `custom` store named after its class, persistent unless its source is `runtime` (`QdConfigStoreHelpers.Describe`, `DescribeName`, `DescribeLine`). Every change is audited with the kind of store it was written to (`properties.store` of `config.update`) and published with it (`store` of `config:changed`); a provider that saves itself has neither.

| Store | `Describe()` | `config list` |
|---|---|---|
| `InMemoryConfigStore` | `{ "kind": "memory", "title": "In memory", "detail": "", "persistent": false }` | `In memory` |
| `JsonFileConfigStore` | `{ "kind": "file", "title": "JSON file", "detail": "config.json", "persistent": true }` | `JSON file (config.json)` |
| `JsonFileConfigStore` with `Section` | `{ "kind": "file", "title": "JSON file", "detail": "config/app.json, section qd", "persistent": true }` | `JSON file (config/app.json, section qd)` |
| `AppSettingsConfigStore` | `{ "kind": "file", "title": "appsettings.json", "detail": "section Qd:Config", "persistent": true }` | `appsettings.json (section Qd:Config)` |
| `EfCoreConfigStore` | `{ "kind": "database", "title": "Database", "detail": "PostgreSQL database qd, table QdConfig", "persistent": true }` | `Database (PostgreSQL database qd, table QdConfig)` |
| `RedisConfigStore` | `{ "kind": "redis", "title": "Redis", "detail": "cache:6379/0, prefix qd:config", "persistent": true }` | `Redis (cache:6379/0, prefix qd:config)` |

`config list` starts with the default store and ends each stored provider's line with its store:

```text
Default store: JSON file (qd-demo-config.json), kept across restarts
server  Server  (read-only)
cors  CORS  · JSON file (qd-demo-config.json)
jobs  Jobs  · Database (SQLite database qd-demo.sqlite, table QdConfig)
demo  Demo app  · appsettings.json (section Qd:Config)
custom  Custom  · Redis (cache:6379/0, prefix qd:config)
```

- **Where settings come from**: every provider view has `storage` (`{ kind, description, sources }`; a provider sets it with its optional `Storage` property), then, for a stored provider, `store` (fields in this order: `id, title, description, order, writable, storage, store?, sections`): `store` for every `QdStoredConfigProvider` (`cors`, `mcp`, `jobs`, `logs`, `users`, `portal`, `custom`, ...), `runtime` for `server`, `options` for `auth`, `configuration` for `host` with its sources in the order they apply, file names only (`Server options`, `appsettings.json`, `appsettings.Development.json`, `User secrets`, `Environment variables`, `Command line`, from `IConfigurationRoot.Providers`), and `custom` (`Saved by the provider` or `Read by the provider`) for a provider without it. `config list` shows a read-only provider's sources: `host  Host  (read-only; from Server options, appsettings.json, Environment variables)`.
- **Modules** bring their own providers with `ICliModule.ConfigProviders`.
- **Built-in providers**: `server` (the process, read-only), `host` (the server options, the allowed environment variables and `IConfiguration` keys, secrets masked; `cli.ConfigureConfig(o => o.Environment.Allow.Add("APP_*"))`), `cors` (allowed origins at runtime), `mcp` (tool lists, instructions, read-only mode), `filesystem` (storage and roots, read-only), `custom`; from plugins `auth` and `logs` (admin), `jobs` (history retention) and `users` (sessions, lockout, passwords). A host provider with a built-in id replaces the built-in.
- **Secrets** are never returned: `value: null` and `isSet`. `null` resets a setting to its default (clears a secret, removes a free key).
- **Permissions** `config:read` and `config:write` (plus a provider's `RequiredPermission`) on a protected server; every change is audited as `config.update` (old and new values, secrets as `***`, `via` api, terminal or mcp) and published as `config:changed` (audience `config:read`, keys only, plus `origin`, the id of the copy that saved). **Settings reach every copy**: on a `config:changed` from another copy, the core's stored providers (`QdStoredConfigProvider.ReloadSectionAsync`, `IQdReloadableConfigProvider`) and the Console plugins' settings (admin plugin) read the named section again from the store and run its `Apply` as a local save does; a copy ignores its own event. A section that cannot be read or applied keeps its old value, logs a warning and fails the health entry `config:reload` until a later reload of it works. The subscription is a system one titled "Reloads changed settings" (source `core`, and the admin plugin's for `console-plugins`) in `GET /events/subscribers`. **A reload never puts an older value over a newer one**: reloads and saves of one section run one at a time, and a snapshot is applied when its version differs from the one the copy holds (a store that lost a section counts again from 1, so a newer-only rule would leave the copy on the old value for ever). **Settings catch up**: a failed reload is tried again after 5 s, 10 s, 20 s ... at most 5 minutes, until it works, and every 5 minutes each copy compares the versions of its sections with the store (one query for all sections when the store has `VersionsAsync`: the database, Redis, memory and JSON file ones do; a store without it makes the copy read every section) and reloads the ones whose version differs, so a lost `config:changed` is repaired; `config:reload` fails while a section is behind. `ConfigureConfig(o => o.CatchUp...)` sets the times, for tests.

| Method | Path | Description |
|---|---|---|
| GET | `/api/v1/qd/config` | `{ defaultStore, providers: [...] }`: the store providers use unless they have their own, and the providers the caller may see (`config:read`), each stored one with its `store` |
| GET | `/api/v1/qd/config/{provider}` | One provider, with its `store` (403, 404) |
| PATCH | `/api/v1/qd/config/{provider}/{section}` | `{ changes, version? }` (`config:write`): 200 with the section, applied keys and new version; 400 `{ error, errors }`; 409 `{ error, version }` |

Terminal: `config list`, `config get <provider>[.<section>[.<key>]]`, `config set <provider>.<section>.<key> <value> [--expected-version v]`, `config reset <provider>.<section>.<key>` (left out with `ConfigureConfig(o => o.Command = false)`). MCP: `config_list` (the default store, providers with their `storage` and `store`, and section summaries), `config_get` (read-only) and `config_set`; `McpOptions.ReadOnly = true` lists and allows only tools annotated read-only.

## Restart

Some changes take effect only after a restart: a setting with `RequiresRestart`, a plugin installed later. The server
keeps the list of them and can restart itself, from the Console, `admin restart --yes` (admin plugin) or the API.

```csharp
builder.Services.AddControllers().AddQd(cli =>
{
    // auto (default): exit under a detected supervisor, else not supported
    // exit: stop the host, exit code ExitCode (default 75) for Docker, systemd, PM2, Kubernetes or IIS to start it again
    // self: once the host stopped, start the same command again (same arguments, environment, working directory)
    // handler: your function, once the host stopped
    qd.ConfigureRestart(o => o.Mode = QdServerRestartModes.Self);
});

var restart = app.Services.GetRequiredService<QdServerRestart>();   // or IQdServerRestart
restart.MarkRequired(new("plugin:tickets", "tickets", "Tickets plugin installed"));
restart.ClearRequired("plugin:tickets");
restart.OnShutdown("pool", () => pool.CloseAsync());                 // your own clean-up, in registration order
```

- **Pending list**: `MarkRequired(new(id, source, description))` (once per id), `ClearRequired(id)`; empty after every
  start. The config service marks a changed entry with `RequiresRestart` as `config:<provider>.<section>.<key>` (source
  `config`, `CORS: Mode changed`) and clears it when the value is set back to what it was at start (a secret stays
  marked: its value is never seen).
- **Supervisor detection** (`auto`): PM2 (`pm_id`), systemd (`INVOCATION_ID`), IIS (an `ASPNETCORE_IIS_*` variable, or
  the in-process host `w3wp` / `iisexpress`: IIS starts the app pool again), Kubernetes (`KUBERNETES_SERVICE_HOST`,
  `kubepods` in `/proc/1/cgroup`), Docker (`/.dockerenv`, `docker` in `/proc/1/cgroup`). Without one, restarting is not
  supported until `Mode` is set.
- **Graceful shutdown**: every WebSocket (events, logs, shells) closed with **1012** (service restart; a client that
  never answers the close is left after 5 s), the `OnShutdown` hooks, then the host's stop
  (`IHostApplicationLifetime.StopApplication()` with the host's shutdown timeout set to `ShutdownTimeout`, 10 s):
  Kestrel stops accepting and lets in-flight requests finish, hosted services such as the job scheduler stop, the
  container disposes the plugins' services.
- **`exit`** sets `Environment.ExitCode` (75) and stops the host: `app.Run()` returns and the process exits with it.
- **`self`** starts `Environment.ProcessPath` with the original arguments once the host stopped (the port is free); under
  the `dotnet` host (`dotnet app.dll`, `dotnet run` without an apphost) `dotnet <entry dll> <arguments>`. Same
  environment and working directory, the output where this process writes. Exit code 1 when it cannot be started.
- **`handler`**: `o.Handler = async context => ...` (`context.Reason`, `Pending`, `By`) runs once the host stopped.
- **Sign-in**: on a server without an auth provider protecting it, restarting is refused (403) unless
  `AllowAnonymous` is set.
- **Tests**: `o.Runtime` (`IQdServerRestartRuntime`: the environment and files the detection reads, stopping the host,
  starting a process) replaces what the process does, so tests never stop their host or start processes.

| Route | Permission | Does |
|---|---|---|
| `GET /api/v1/qd/server/restart` | `admin:access` | The status below |
| `POST /api/v1/qd/server/restart` `{ reason? }` | `server:restart` | 202 `{ restarting: true, pending: [ids] }`, then the restart; 409 `{ error: 'restart not supported: no supervisor detected; set restart.mode' }` or `restart already in progress`; 403 without sign-in; 400 `reason must be a string`, `reason must be at most 500 characters` |

```json
{
  "supported": true,
  "mode": "self",
  "supervisor": null,
  "startedAt": "2026-11-25T10:00:00.000Z",
  "pending": [
    { "id": "config:cors.cors.mode", "source": "config", "description": "CORS: Mode changed", "since": "2026-11-25T10:04:05.000Z" }
  ]
}
```

`mode` is the mode in effect (`auto` shows `exit`), null when not supported, with `reason`
(`no supervisor detected; set restart.mode`). `startedAt` changes once the server is back: poll it (or
`GET /api/qd/versions`) to know when.

- **Permission** `server:restart` (core catalog, group `Server`, `QdRoutePolicy.ServerRestart`).
- **Audit** `server.restart`: `target` `server`, `details` the reason, `properties` `{ reason, by, pending, mode, supervisor, via }`.
- **Events** (audience `admin:access`): `server:restart-required` `{ pending }` whenever the list changes,
  `server:restarting` `{ reason, by, pending, mode }` before the shutdown.

## System notifications

What the server tells its users and admins (the Console's bell and Notifications page, the `notifications` command):
updates, restarts, plugin problems, security warnings. The same keys, routes, JSON and events as the Node and Python
servers (`docs/notifications-spec.md` of `@qodalis/server-node`).

```csharp
// The host's code and plugins' registrations (QdPluginContext.Notifications); IQdNotifications in the container
qd.Notifications.Notify(new() { Key = "billing:quota", Kind = "billing", Severity = "warning",
    Title = "Quota almost used", Message = "92% of this month's quota", Link = "/billing", RequiredPermission = "billing:read" });
qd.Notifications.Resolve("billing:quota");        // the condition ended
qd.ConfigureNotifications(o => o.MaxAgeDays = 7); // File (<data dir>/notifications.json), Persist, MaxItems (500), MaxAgeDays (30)
```

- **A key names a condition**: publishing it again updates the notification (same id); identical content changes
  nothing, changed content is unread and shown again for everyone. `ResolveMissing(prefix, keep)` resolves what a source
  no longer sees.
- **Visibility**: a user sees a notification without `RequiredPermission` or whose permission they hold; each user has
  their own read and dismissed state. On a server without sign-in there is one reader, `anonymous`, who sees everything.
- **Kept** in `<data dir>/notifications.json` (atomic writes), at most 500, 30 days after their last change.
- **API** `/api/v1/qd/notifications` (any signed-in user): `GET ?unread=true&severity=&limit=` `{ items, unreadCount }`,
  `POST /read-all`, `POST /{id}/read`, `DELETE /{id}` (dismiss), `DELETE /{id}?scope=all` (clear for everyone, permission
  **`notifications:manage`**). The command `notifications [list|read <id>|--all|clear <id> [--all]]`, the MCP tool
  `notifications_list`.
- **Event** `notification:changed` `{ action, id, key, item?, unreadCount }`: each events socket gets its own `unreadCount`
  and `item.read` (`IQdEventSocketManager.SetPersonalizer`).
- **The server's own** (`admin:access`): `server.restart-required` (changes wait for a restart), `security.anonymous-admin`
  (`AllowAnonymousAdmin` without sign-in), `plugin.failed:<name>` and `plugin.needs-configuration:<name>` (at this start;
  resolved at the next start when the plugin loads).
- **Updates** (admin plugin, while the plugin store is on): `GET /api/v1/qd/updates` and `POST /api/v1/qd/updates/check`
  (permission **`updates:read`** or `plugins:install`; MCP `updates_list`) list the Console and server plugins installed
  from the plugin store with a newer version, the plugins added in code with a newer package (and the install command per
  platform) and the server package (`Qodalis.Server`'s newest version on NuGet). Checked 60 s after a start, then every 6
  hours: the jobs plugin's job `updates:check` when it is mounted, else a timer (`AddAdmin(o => o.UpdateChecks.Enabled =
  false)` turns it off; Check now still works). Each update is a notification (`update:*`, `updates:read`); the last
  result is kept in `<data dir>/updates.json`, and a plugin store that does not answer keeps the last items.

## Server plugins from code or the Console

Every official plugin except `admin` can be added two ways, through the same entry point and with the same settings:

- **In code:** `cli.AddPlugin<TEntry>(options)`. The options are the defaults of the plugin's settings, with origin `code`.
- **From the Console:** installed at runtime from the plugin store (see the admin plugin's
  [server plugins](plugins/admin/README.md#server-plugins-from-the-plugin-store)) and loaded at the next start.

Either way the plugin's settings appear on the Console's Config page, in `config list` and in MCP `config_*`. A
saved setting overrides the code's value, which overrides the default.

```csharp
builder.Services.AddControllers().AddQd(cli =>
{
    qd.ConfigureServerPlugins(o => o.DataDir = Path.Combine(builder.Environment.ContentRootPath, "qd-data"));
    qd.AddPlugin<UsersPluginEntry>(new { protectServer = true });
    qd.AddPlugin<WeatherPluginEntry>(new { defaultLocation = "Paris" });
    qd.AddPlugin<PostgresPluginEntry>(new { name = "app" });   // its connection: config set data-explorer-postgres.settings.connectionString ...
});
```

### The entry contract

A plugin package declares its entry with an assembly attribute. The entry registers what the host would register in code:

```csharp
[assembly: QdPlugin(typeof(WeatherPluginEntry), Id = "weather", Order = QdPluginOrder.Default)]

public sealed class WeatherPluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context)
    {
        var settings = context.Settings(new() { Title = "Weather", Settings =
        [
            new() { Key = "defaultLocation", Type = QdConfigEntryTypes.String, Default = "London" },
        ] });
        context.Builder.AddWeather(o => o.DefaultLocation = () => settings.GetValue("settings", "defaultLocation")?.ToString());
    }
}
```

`QdPluginContext` gives the plugin the following:

| Member | What it is |
|---|---|
| `PluginId`, `PackageName`, `Version` | Who it is |
| `Source` | `code` or `marketplace` |
| `Options` | The code options: `{ key: value }` or `{ section: { key: value } }` |
| `Builder`, `Services` | Where it registers |
| `Logger` | Category `Qodalis.Server.Plugin:<id>`, buffered until logging starts |
| `DataDir` | `<data dir>/plugin-data/<id>`, created |
| `ServerDataDir` | The server's data directory |
| `Restart` | The restart service |
| `Notifications` | The server's notifications (see [System notifications](#system-notifications)) |

It also has three methods:

- **`Settings(options)`:** returns a `QdStoredConfigProvider`. Read its values lazily: they load when the server starts.
- **`BootSettings(options)`:** for settings needed while the services are registered, such as a config store's or
  a database's connection. They are kept in `plugin-settings.json` and read immediately.
- **`NeedsConfiguration(missing)`:** for a plugin that needs another plugin it builds on.

`[QdPlugin]` may also go on an entry class (the filesystem and data explorer entries live in the server itself).

**Load order.** Plugins added in code and installed plugins run together, after the host's own registrations, in
their declared order, then in the order they were added:

| Constant | Value | Used by |
|---|---|---|
| | 5 | users-efcore |
| `QdPluginOrder.Auth` | 10 | users |
| `QdPluginOrder.ConfigStore` | 20 | config-redis, config-efcore |
| `QdPluginOrder.Core` | 30 | databases, the data explorer |
| `QdPluginOrder.Default` | 50 | most plugins |
| | 60 | portal |
| `QdPluginOrder.Source` | 70 | the data explorer sources |

A plugin's declared dependencies (below) come first: a plugin required by another loads before it, and a plugin
takes the lowest order of the plugins that require it (its *effective order*). Without declarations the order is
exactly the one above.

### Plugin dependencies

A plugin declares the plugins (or capabilities) it needs; the server loads them first, and a plugin whose dependencies
are missing is not loaded instead of failing at runtime. The plugin store installer installs them with it and protects
the plugins that need them. The same contract on the Node and Python servers (shared test vectors).

**Declaring.** Four properties of `IQdPluginEntry`, default-implemented (null: none), so an entry declares only what
it needs:

```csharp
[assembly: QdPlugin(typeof(StorePluginEntry), Id = "store")]

public sealed class StorePluginEntry : IQdPluginEntry
{
    // hard: not loaded without them; "before:<range>" when it extends the other plugin and loads before it
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["contacts"] = ">=1.2", ["users"] = "before:*" };

    // loaded first when present and in range; never blocks
    public IReadOnlyDictionary<string, string>? Optional => new Dictionary<string, string> { ["search"] = "*" };

    // hard: any loaded plugin that provides it
    public IReadOnlyList<string>? RequiresCapability => ["messaging.email"];

    // capabilities (its own id always)
    public IReadOnlyList<string>? Provides => ["store"];

    public void Register(QdPluginContext context) { /* ... */ }
}
```

- Keys are plugin store ids (`users`, `data-explorer-postgres`); capabilities match `^[a-z0-9][a-z0-9._-]{0,63}$`
  (`messaging.email`) and are, by convention, the name of the service the provider shares.
- `before:<range>` (`{ "range": "*", "order": "before" }` in JSON): the plugin extends the other one and loads
  **before** it (users-efcore gives users its token store). Presence and version are checked the same way.
- A plugin installed from the plugin store also has the declarations the plugin store gives for its version (copied to
  `installed.json` at install, so its dependents are known without loading it); a property of its entry wins.
- A package the host added without an entry (`AddModule`, its extension methods) counts as a loaded plugin whose id is
  its package name without `Qodalis.Server.Plugin.`, lower-cased, dots to dashes (`Qodalis.Server.Plugin.Users.EfCore` ->
  `users-efcore`).
- An invalid declaration (bad id or capability, a range that cannot be read, a plugin requiring itself) never throws: the
  dependency is `invalid` (and, when hard, the plugin `needs-dependencies`).

**Ranges.** `*` or empty (anything); comparators separated by spaces, all of which must hold: `>=1.2`, `>1.0`, `<2`,
`<=1.2.3`, `=1.2.3`, `^1.2` (`>=1.2.0 <2.0.0`; `^0.3` = `>=0.3.0 <0.4.0`), `~1.2` (`>=1.2.0 <1.3.0`), `1.2.3` (exact),
`1.2` (a prefix: `>=1.2.0 <1.3.0`). Alternatives with `||` (`^1.0.0-beta.30 || ^3.0.0`; an empty alternative is invalid); no `x`. A comparator without a prerelease tag compares the release only, so
`1.0.0-beta.35` satisfies `>=1.0`; one with a tag uses semver precedence (`>=1.0.0-beta.36` refuses `1.0.0-beta.35`).
Versions are normalized first (Python's `1.0.0b35` is `1.0.0-beta.35`, a leading `v` and `+build` dropped); a version
that cannot be read satisfies only `*`. `QdPluginDependencyResolver.Satisfies(version, range)` in
`Qodalis.Server.Abstractions` (namespace `Qodalis.Server.Abstractions.Plugins`, with the resolver of the load order).

**Statuses.** A plugin with a hard dependency `missing`, `incompatible` (outside the range), `invalid` or in a `cycle`
is `needs-dependencies`: it registers nothing and startup goes on. So is a plugin whose dependency did not load at its
turn (failed, needs configuration, needs dependencies itself): `not-loaded`. `QdServerPlugins.States()` and the
installed plugins (`GET /api/v1/qd/plugins/installed`, with `pluginId`) carry `requires`, `optional`,
`requiresCapability`, `provides`, `dependencies` (each `{ kind, id, range, order?, status, version?, providedBy?,
message? }`) and `dependents`; `installed.json` keeps `status: "needs-dependencies"` with `unmetDependencies`. The log
says `store needs dependencies: contacts (missing), messaging >=1.2 (found 1.1.0)`, and the notification
`plugin.needs-dependencies:<id>` ("Plugin store needs other plugins") is resolved once it loads.

**Services between plugins.** `context.Services` stays; `context.Provide(name, value)` shares a service with the
other plugins (`builder.PluginServices`, also `QdPluginServices` in the server's services) remembering its provider
(a warning when another plugin replaces it), and `context.Plugin(id)` describes a plugin or host package of this start,
`{ Id, Version, Status }` (null when none, or one that loads later): how a plugin checks an optional dependency,
`if (context.Plugin("search")?.Status == "loaded")`. Interfaces of shared services belong in small `*.Abstractions`
packages versioned with their provider (a convention).

**Installing.** The admin plugin's server plugin store (`/api/v1/qd/server/marketplace`) reads the four fields from
the plugin store's version records (an older plugin store without them: no dependencies, as before):

- `GET /plan?action=install|update|remove&name=<id>&version=<v>`: what the change does: `install` and `update` (the
  plugins installed or updated with it: the newest version in range that this server can install), `satisfied`,
  `optional` (listed, never installed), `capabilities`, `conflicts` (`missing`, `incompatible`, `invalid`,
  `needs-setup`, `blocked`, `capability`, `breaks-dependent`) and `dependents`; `ok` is false with conflicts (install,
  update) or dependents (remove). A capability nobody present provides is never installed automatically: the
  conflict names the plugin store's providers.
- `POST /installed { name, version?, dependencies? }` installs what it requires first (dependencies before
  dependents, each package's integrity checked, marked `auto: true`), then the plugin; `installed` lists them in order.
  `dependencies: false` installs it alone (it shows `needs-dependencies`). A conflict: `409 { error, code:
  "dependency-conflict", plan }`; a failure stops there: `{ error, code: "dependency-failed", failed, installed }`.
- `PUT /installed/{name} { version?, force? }` installs what the new version requires; `409 { code:
  "breaks-dependents", plan }` when an installed plugin requires a range it leaves, unless `force`.
- `DELETE /installed/{name}?force=true`: `409 { code: "has-dependents", dependents }` while installed or loaded
  plugins require it (or a capability only it provides), unless `force`.
- `GET /api/v1/qd/plugins/dependencies`: the graph, `{ nodes: [{ id, package, version, status, source, provides }],
  edges: [{ from, to, kind, range, order?, capability?, status, version?, message? }] }`; a dependency nobody has is a
  node with `status: "missing"`.

In code: `ServerPluginMarketplace.PlanAsync`, and `InstallPluginAsync`, `UpdatePluginAsync`, `RemovePluginAsync` with
`ServerPluginChangeOptions { Dependencies, Force }`.

**Commands.** `admin plugins deps [id]`: what a plugin requires (a status per line) and what requires it; without an
id, every plugin with dependencies and the problems. `admin plugins install <name> [--no-deps]` installs the plugins it
requires with it (`--dry-run` shows the plan); `admin plugins remove|update <name> [--force]` refuse while installed plugins need it.

**Official plugins.** `users-efcore` requires `users` (`before:*`). The data explorer sources declare `data-explorer`
optional (a source works without it; with it, its rules apply), `public-api` declares `users` optional (without it,
it needs configuration) and `portal` `docs` and `public-api` optional (it needs one of them). The other stores
(`audit-efcore`, `config-efcore`, `jobs-efcore`, `public-api-efcore`, `filesystem-*`) and the database drivers declare
nothing. Today's official set loads in the same order as before (a test).

**Statuses.** Each plugin ends up `loaded`, `failed`, `skipped` (the host already has the package),
`needs-configuration` or `needs-dependencies` (a plugin it requires is missing, incompatible or did not load: see
[Plugin dependencies](#plugin-dependencies)):

- **`needs-configuration`:** a `Required` setting has no value, or the plugin called `NeedsConfiguration`. The
  missing keys are listed in `missing` (`<section>.<key>` of the provider in `settings`, e.g. `settings.connectionString`). The plugin's settings stay registered so they
  can be filled in, and it stays idle until then. For example, a data explorer source adds nothing and a storage
  answers that it needs configuration. A change applies after a restart.
- **`failed`:** the plugin threw. Its registrations are rolled back, the error is logged and kept, and the server
  starts all the same.

The state is shown in these places:

- `QdServerPlugins.States()`: `{ name, package, version, status, error?, source, missing?, settings?, requires?, optional?, requiresCapability?, provides?, dependencies?, dependents? }`.
- The installed plugins list (`GET /api/v1/qd/plugins/installed`: `source`, `status`, `missing`, `settings`, `pluginId`, the dependency fields).
- `installed.json`, for installed plugins.

**Settings storage.** When the server keeps its settings in memory (no default store set), the plugins' settings go
in `<data dir>/plugin-settings.json` (mode 0600), so a value saved from the Console survives a restart. A host
store, or a config store plugin, takes over otherwise.

**Config entries** carry `required` and `origin` (`code`, `setting` or `default`): who decided the value. A secret
has an origin too, and its value is never returned.

### Plugins installed at runtime

`<data dir>/server-plugins/installed.json` lists the installed plugins:

```json
{ "plugins": [ { "name": "weather", "package": "Qodalis.Server.Plugin.Weather", "version": "1.0.0-beta.32",
  "integrity": "sha512-...", "title": "Weather", "installedAt": "...", "installedBy": "admin",
  "status": "loaded", "settings": "weather" } ] }
```

The data directory defaults to the `QD_DATA_DIR` environment variable, else `qd-data` in the working directory; set
it with `cli.ConfigureServerPlugins(o => o.DataDir = ...)`. It holds everything the server writes at runtime:
`server-plugins/`, the admin plugin's `console-plugins/`, `plugin-data/<id>/` and `plugin-settings.json`, so it must be
writable. In a container that runs as a non-root user, point it at a volume. When the admin plugin store is on and a
plugins folder cannot be created or written, the server logs one startup WARNING naming it, and installing, updating or
removing a plugin answers 500 with `{ "error": "cannot write the plugins folder <folder>: permission denied (EACCES).
Set DataDir (or QD_DATA_DIR) to a writable folder" }` (the `admin console|plugins install` commands print the same).
The admin plugin's plugin store writes this file. Each package's assemblies live in `server-plugins/<package>/<version>/`.

At startup, every package loads into a collectible `QdPluginLoadContext`. An assembly the host already has
resolves to the host's copy, so the contracts exist once and a plugin never replaces a host assembly. These are
`Qodalis.Server*`, the framework, and any package the host references.

`ConfigureServerPlugins(o => o.Enabled = false)` turns runtime plugins off. Plugins added in code still load.

A package that needs the host's code declares
`[assembly: AssemblyMetadata("QodalisCliAutoInstall", "false")]` (with `QodalisCliAutoInstallReason`). It is listed
in the plugin store but never installed.

### Official entries

| Plugin | Entry | Order | Settings (required ones marked *) |
|---|---|---|---|
| weather | `WeatherPluginEntry` | 50 | defaultLocation |
| docker | `DockerPluginEntry` | 50 | endpoint* (no default), tlsCa, tlsCert, tlsKey, tlsVerify, hosts (JSON), readOnly, hide, protect, timeoutSeconds, composeRoots, allowUnprotected, composeCommand, composeHosts, composeEnv, composeTimeoutSeconds, statsIntervalSeconds, statsHistoryHours; the demo server enables it only with `QD_DOCKER_ENDPOINT` (compose folders: `QD_DOCKER_COMPOSE_ROOTS`) |
| aws | `AwsPluginEntry` | 50 | region, profile, accessKeyId and secretAccessKey (secrets), applied when changed |
| docs | `DocsPluginEntry` | 50 | folder, basePath, title, name (served without `UseQodalisDocs`) |
| audit | `AuditPluginEntry` | 50 | maxEntries |
| filesystem | `FileSystemPluginEntry` (in the server) | 50 | roots*, readOnly |
| filesystem-json, -sqlite, -s3, -efcore | `JsonFilePluginEntry`, `SqlitePluginEntry`, `S3PluginEntry`, `FileSystemEfCorePluginEntry` | 50 | file / database / bucket* and keys / dialect and connectionString*, readOnly (all read-only by default) |
| data explorer | `DataExplorerPluginEntry` (in the server) | 30 | forceReadOnly, maxRows, rateLimitQueries, rateLimitWindowSeconds (for the sources added after it), confirmationSecret, savedQueries |
| data-explorer-postgres, -mysql, -mssql, -redis, -mongo, -elasticsearch, -sql | `PostgresPluginEntry`, ... | 70 | name, description, connectionString* (node* for Elasticsearch, database* for MongoDB, filename for SQLite), readOnly, timeoutMs, maxRows |
| users | `UsersPluginEntry` | 10 | protectServer, allowNonExpiringTokens, defaultAdminPassword (provider `users-plugin`; its middleware first in the pipeline) |
| database-postgres, database-mssql | `PostgresDatabasePluginEntry`, `SqlServerDatabasePluginEntry` | 1 | connectionString* (used by the databases plugin and the EF Core stores of that dialect without a connection of their own) |
| users-efcore, audit-efcore, jobs-efcore, public-api-efcore, config-efcore | `UsersEfCorePluginEntry`, ... | 5 / 50 / 50 / 50 / 20 | dialect (sqlite, postgres, mssql), connectionString (empty: the driver plugin's), tablePrefix |
| config-redis | `RedisConfigPluginEntry` | 20 | url*, keyPrefix, ttlSeconds (kept in `plugin-settings.json`, never in Redis) |
| cache-redis | `CacheRedisPluginEntry` | 50 | url* (default `QD_CACHE_REDIS_URL`), keyPrefix, mode (`hybrid` or `redis`) |
| events-rabbitmq | `EventsRabbitMqPluginEntry` | 50 | url* (default `QD_RABBITMQ_URL`), secret* (default `QD_EVENTS_SECRET`, 32+ characters), exchange, prefetch |
| databases | `DatabasesPluginEntry` | 30 | name, dialect, connectionString (empty: the driver plugin's), migrationsFolder, applyOnStartup |
| jobs | `JobsPluginEntry` | 50 | its `jobs` provider (history retention) |
| public-api | `PublicApiPluginEntry` | 50 | basePath, title, serverUrl, requestsPerDay, requestsPerMinute, usageRetentionDays (needs the users plugin) |
| portal | `PortalPluginEntry` | 60 | path, name, logoUrl (needs docs or public-api) |
| logs-seq | `SeqLogsPluginEntry` | 50 | serverUrl*, apiKey, serviceName, minimumLevel, readHistory |

A few entries find what they depend on at runtime, from the host, from a driver plugin or from packages installed with
the plugin:

- The EF Core entries find their dialect's provider (`Microsoft.EntityFrameworkCore.Sqlite`, shipped with them;
  `Npgsql.EntityFrameworkCore.PostgreSQL`, `Microsoft.EntityFrameworkCore.SqlServer`).
- The databases entry finds its ADO.NET driver (`Microsoft.Data.Sqlite`, `Npgsql`, `MySqlConnector`,
  `Microsoft.Data.SqlClient`).

**PostgreSQL and SQL Server from the plugin store**: install the driver plugin of the database,
[database-postgres](plugins/database-postgres) (`Qodalis.Server.Plugin.Database.Postgres`: Npgsql and its EF Core provider)
or [database-mssql](plugins/database-mssql) (`Qodalis.Server.Plugin.Database.SqlServer`: Microsoft.Data.SqlClient and the
EF Core SQL Server provider), and set its connection. It loads first (order `QdPluginOrder.Driver`), shares its folder's
assemblies with the other installed plugins (`QdPluginContext.ShareAssemblies()`: each loads the driver in its own load
context, bound to its own copy of EF Core; code of the host finds them too) and registers its dialect and connection on
`QdBuilder.DatabaseDrivers`. The databases plugin and the stores then take `dialect` `postgres` or `mssql` and use that
connection unless they set their own; with neither they are `needs-configuration` (`settings.connectionString or the
database-postgres plugin's connection`), and without the driver they fail with `the postgres provider is not installed
(Npgsql.EntityFrameworkCore.PostgreSQL: install the database-postgres plugin, or add the package to the host)`. A
driver plugin of your own derives from `QdDatabaseDriverPluginEntry`.

Packages that are part of the server (`Qodalis.Server`, and with it the filesystem and data explorer) are added in code only.

## Use with your app's sign-in

When your application already signs users in (cookies, JWT, an identity provider), the users plugin can take its users from your app instead of its own logins. The browser terminal, the MCP endpoint and the admin console then all use your session.

```csharp
builder.Services.AddControllers().AddQd(cli =>
{
    // Your app's origin: the browser terminal and the Console call the API and open sockets from it
    qd.SetAllowedOrigins("https://app.example.com");

    qd.AddUsers(options => options
        // Runs on every CLI request and socket upgrade, and again on open sockets (see below)
        .UseExternalAuth(async (context, cancellationToken) =>
        {
            if (context.User.Identity?.IsAuthenticated != true) return null;
            var account = await accounts.FindAsync(context.User, cancellationToken);
            if (account is null) return null;
            return new ExternalAuthResult
            {
                User = new User { Id = account.Id, Name = account.Email, Email = account.Email, Disabled = account.Disabled },
                Permissions = account.QdPermissions,   // e.g. ["commands:execute", "logs:read"]
                IsAdmin = account.IsAdmin,
            };
        })
        // Your app owns accounts and roles: the CLI's user and group endpoints answer 501
        .ReadOnlyUsers()
        .ReadOnlyGroups());

    qd.AddAdmin(o => o.SignInUrl = "https://app.example.com/sign-in");
});

var app = builder.Build();

app.UseWebSockets();
app.UseCors();
app.UseAuthentication();   // your sign-in: sets HttpContext.User for the adapter
app.UseQodalisUsers();     // after CORS and authentication, before UseAuthorization and UseQd
app.UseQodalisAdmin();     // after UseWebSockets, before MapControllers
app.UseAuthorization();
app.MapControllers();
app.UseQd();
```

The order matters: the users middleware reads `HttpContext.User`, so your authentication must run first, and it must run before `UseQd()`, which serves the CLI routes and sockets.

- **The adapter** (`UseExternalAuth`) returns the user for a request, or `null` when it is not signed in. It can be async, so it can load the account, its roles and its disabled state from your database. A user returned with `Disabled = true` is refused.
- **Permissions:** a command's `RequiredPermissions` are checked against the user's permissions: those in `ExternalAuthResult.Permissions`, those of the groups the user is in (`User.Groups`, from the group store), and every permission when `IsAdmin` is set. Running commands needs `commands:execute`, the logs stream needs `logs:read`.
- **WebSockets:** the browser cannot send headers on a WebSocket, so clients first get a single-use ticket (`POST /api/v1/qd/sessions/ws-ticket` with your session) and connect with `?ticket=`; the web CLI does this by itself. Open sockets are checked again through the adapter every `QdShellOptions.SessionCheckInterval` (30 s by default, at most 60 s) and closed with `4401` when the user is gone, disabled, or lost the socket's permission.
- **Read-only stores:** with `ReadOnlyUsers()` / `ReadOnlyGroups()` the CLI's create, update and delete endpoints answer `501` instead of writing; the session response carries `usersReadOnly` / `groupsReadOnly` so clients can hide those commands.
- **Qodalis Console:** `AddAdmin` uses the users plugin when present, and with an external adapter the Console signs in through your app: `GET /api/v1/qd/auth/mode` answers `external` with `SignInUrl`, its own username/password form is off, and your app opens it as `/qd/admin/#token=<your bearer token>` (a URL fragment, never sent to servers or logs). See [plugins/admin/README.md](plugins/admin/README.md#sign-in-with-the-host-apps-session).

Details: [plugins/users/README.md](plugins/users/README.md#external-auth-adapter).

## Endpoints

| Method | Path | Description |
|---|---|---|
| GET | `/api/qd/versions` | Version discovery (supported and preferred versions) |
| GET | `/api/v1/qd/version` | Server version |
| GET | `/api/v1/qd/capabilities` | OS, shell and enabled features, plus the blocks plugins add (`cli.AddCapabilities("reports", () => new { Formats = [...] })`, or an `IQdCapabilitiesContributor` in DI; read on every request, the server's own fields win) |
| GET | `/api/v1/qd/commands` | Registered commands |
| GET | `/api/v1/qd/commands/stats` | Executions per root command since start (count, failures, mean duration, last times) |
| POST | `/api/v1/qd/execute` | Execute a command |
| POST | `/api/v1/qd/execute/stream` | Execute with streamed output (SSE: `output`, `prompt`, `done`, `error`) |
| POST | `/api/v1/qd/execute/stream/answer` | Answer a prompt of an interactive stream (see [Output v2](#output-v2-the-output-method)) |
| GET | `/api/qd/fs/ls`, `cat`, `stat`, `download` | File system, with `AddFileSystem()` |
| POST | `/api/qd/fs/upload`, `mkdir` | File system |
| DELETE | `/api/qd/fs/rm` | File system |
| GET | `/api/qd/data-explorer/sources`, `schema`, `objects`, `objects/describe`, `relations`, `access` | Data explorer, with a provider registered |
| POST | `/api/qd/data-explorer/execute`, `explain`, `cancel`, `export`, `objects/browse`, `objects/count` | Run, plan, cancel and export a query; page through and count an object |
| GET/POST/PUT/DELETE | `/api/qd/data-explorer/saved-queries[/{id}]` | Saved queries |
| POST | `/api/qd/mcp` | MCP endpoint, with `AddMcp()` |
| GET, PATCH | `/api/v1/qd/config[/{provider}[/{section}]]` | Config providers, with the admin plugin (see [Config providers](#config-providers)) |
| GET, POST, DELETE | `/api/v1/qd/notifications[/read-all\|/{id}/read\|/{id}]` | System notifications (see [System notifications](#system-notifications)) |
| WS | `/ws/v1/qd/events` | Server events (see [Server events](#server-events)) |
| WS | `/ws/v1/qd/logs` | Log stream (`?level=` filter) |
| WS | `/ws/v1/qd/docker/exec` | Interactive exec session in a container (docker plugin; `docker:exec`; refusals are an error message then close 1000) |
| WS | `/ws/v1/qd/shell` | Interactive PTY shell, with `EnableShell()` |

Every WebSocket is also served without the version segment (`/ws/qd/events`, ...). The jobs, admin, audit and users plugins add routes under `/api/v1/qd` (see their READMEs), among them the Console's chart data: `jobs/stats`, `logs/histogram` and `status/history`.

## The health list

`GET /api/v1/qd/status/services` (the Console's System page, Health tab) is never empty on a running server: what the server depends on is registered **when it starts**, with an id, a name and a description that says what it is, and has the state it has. An entry is `unknown` only for something not used or checked yet; `failing` entries (and only those) are what the attention list and the Overview's "Needs attention" show, so a healthy server shows nothing there.

| id | name | description | `ok` when | `failing` when |
|---|---|---|---|---|
| `events` | Events | the transport in use: `memory`, `database (PostgreSQL)`, `RabbitMQ` | the transport started | it cannot start or a publish or read fails; `ok` again after it recovered |
| `cache` | Cache | the store in use: `memory`, `Redis`, `hybrid (memory and Redis)` | the store started; for Redis and the hybrid store, after a ping at start answered | a store call fails, or the ping at start did |
| `config` | Settings store | the store in use (`JSON file (qd-config.json)`, `Redis (...)`); listed only when settings are stored, not while they stay in memory | the store was read | it could not be read |
| `config:reload` (not an event) | Settings reload | only while a section is behind | | a section could not be reloaded |
| `copies:<key>` | | the problems of [Copies](#transports-groups-and-dead-letters) | | the problem holds |

`events` and `cache` are `ok` as soon as they started and really answered (the start is their first check: the memory store at once, Redis and the hybrid store only after a ping at start, `failing` with the error when it fails; the events transports connect at start). An entry is never `ok` before what it describes was started or contacted. Plugins list what they reach outside the process the same way, with `QdPluginHealth.Register(health, id, name, description)` (`Qodalis.Server.Abstractions.Health`; the registry is `IQdServiceHealth`, also the plugin service `health`): registered at start, `ok` after the first successful use or an existing cheap check, `failing` after a failed one, removed when the plugin stops (`Unregister`: reports for that id that arrive later, such as a request still in flight, are ignored until it is registered again; an id that was never registered is created by its first report; a removed Docker host leaves the list at the next read of the settings; a Docker request that timed out or was cancelled on a working connection does not mark the host failing, only a failed connection does). No plugin adds a periodic network check of its own for this. Ids are `<plugin>` or `<plugin>:<what>`:

| plugin | id | name | description | `ok` after | `failing` after |
|---|---|---|---|---|---|
| databases | `databases:<name>` | Database: `<name>` | `PostgreSQL`, `MySQL`, `SQL Server`, `SQLite` | a session was opened on it: the plugin's own probe at start (one session per database, in the background, 15 s at most), a migration run, stats, the overview or the `databases.query` step (the stores of other plugins open their own Entity Framework connections, which this entry does not see) | opening a session failed (the connection; a query that fails inside a session does not count) |
| messaging | `messaging:<provider id>` | Messaging: `<provider id>` | `<type> provider` (not for `console` and `capture`) | the provider accepted a send | a send failed with a temporary error (a permanent one is about the message) |
| docker | `docker:<host>` | Docker: `<host>` | the endpoint | the engine answered (any status) | the engine could not be reached (a failed connection; a timeout on a connection that worked does not count) |
| weather | `weather` | Weather | Open-Meteo | a call was answered (an unknown place is an answer) | a call failed or answered 5xx |
| identity | `identity:<provider id>` | Sign-in: `<title>` | `<title> sign-in` | a profile was read, or the provider refused the person (access denied, not allowed) | the provider failed (`provider_error`) |
| admin | `plugin-store` | Plugin store | its URL (the server plugins' store, else the Console's) | an update check read it | an update check could not |
| admin | `nuget-registry` | NuGet registry | the feed (`https://api.nuget.org/v3-flatcontainer`) | an update check read the server package's versions | an update check could not |

While a Redis store fails (`cache`, `config`) the server fails fast for 1 second after a timeout, pings the store every 5 seconds until it answers (so an idle server recovers by itself) and answers settings requests 503 `store_unavailable`; what it does and its limits are in [Redis: what happens when it is down or slow](plugins/cache-redis/README.md#redis-what-happens-when-it-is-down-or-slow).

The jobs, flows, reports, content and users stores and the events-database transport reach their database on their own connections, so the `databases:<name>` entry of the same database reports what the databases plugin's own sessions (its start-up probe among them) see; the Redis cache and settings stores and the RabbitMQ transport are `cache`, `config` and `events`. What is not listed (the PDF renderer's browser, the S3 file system, the AWS commands, the data explorer sources, the public API, `url-fetch`) has no cheap place to see a first use and is used per request with the caller's own credentials.

## Server events

Every server has one event bus, `IQdEventBus` (`Qodalis.Server.Abstractions.Events`, registered by `AddQd`). Plugins
publish their changes on it, and your app can publish its own events and react to any of them in code. The events
WebSocket (`/ws/v1/qd/events`) is one subscriber: it sends each event to the sockets of its audience as one flat
JSON object.

```json
{ "type": "job:completed", "timestamp": "2026-11-06T10:15:00.000Z", "jobId": "cleanup", "executionId": "…", "duration": 1520 }
```

```csharp
using Qodalis.Server.Abstractions.Events;

var bus = app.Services.GetRequiredService<IQdEventBus>();

// React in code: "*" is every event, "user:*" every type starting with "user:", anything else one type.
// In-process handlers get every event whatever its audience; a handler's exception is logged and never fails the publisher.
using var subscription = bus.Subscribe("user:*", async (e, ct) =>
    logger.LogInformation("{Type} {User} by {Actor}", e.Type, e.Data["username"], e.Data.GetValueOrDefault("actor")));

// Publish: the fields (anonymous object, dictionary or POCO) are serialized camelCase and merged into the message.
await bus.PublishAsync("plan:changed", new { planId = "pro", actor = "alice" },
    QdEventAudience.WithPermission("plans:read"));
```

**Audience** (not sent on the wire): everyone (the default), `QdEventAudience.WithPermission("jobs:read")` (sockets
whose user has the permission), `QdEventAudience.User(userId)` (that user's sockets) or both,
`new QdEventAudience("tokens:read", userId)` (the user or anyone with the permission). On a server without
authentication every socket receives every event. A socket keeps the permissions it was opened with.

**Catalog** (published at the layer every caller goes through: REST API, MCP tools and commands alike, so a host's own
job manager, user store or file storage provider gets them too; `actor` is the user name when known):

| Type | Fields | Audience |
|---|---|---|
| `job:started` | jobId, executionId | `jobs:read` |
| `job:completed` | jobId, executionId, duration | `jobs:read` |
| `job:failed` | jobId, executionId, error | `jobs:read` |
| `job:cancelled`, `job:timed_out` | jobId, executionId | `jobs:read` |
| `job:retrying` | jobId, executionId, attempt, maxRetries, delayMs | `jobs:read` |
| `job:paused`, `job:resumed`, `job:stopped` | jobId, status (`paused`, `active`, `stopped`) | `jobs:read` |
| `job:triggered`, `job:updated` | jobId | `jobs:read` |
| `job:runs-deleted` | jobId, executionId (one run) or count (bulk) | `jobs:read` |
| `user:created`, `user:updated`, `user:deleted` | userId, username | `users:read` |
| `group:created`, `group:updated`, `group:deleted` | group | `groups:read` |
| `token:created`, `token:revoked` | tokenId, name, userId | `tokens:read` or the owner |
| `session:opened`, `session:closed` | userId, username, sessionId | `sessions:read` |
| `fs:changed` | action (`upload`, `mkdir`, `delete`, `write`, `move`, `copy`), path, newPath (move, copy) | `files:read` |
| `command:executed` | command (the processor name only, never arguments), success, durationMs, userId | `audit:read` |
| `audit:recorded` | the audit entry as the audit API returns it (its time is the event's `timestamp`) | `audit:read` |
| `log:entry` | timestamp, level, message, source (a log line of this process; admin plugin) | `logs:read` |

`user:updated` covers profile, password, enabled/disabled and group membership changes; `session:closed` covers
sign-out, expiry and revocation. The control messages `connected`, `disconnect` and `session-kicked` are unchanged.
`IQdEventSocketManager.BroadcastMessageAsync` and `SendToUserAsync` still send raw messages.

### Event envelope and catalog

In-process subscribers receive each event with an envelope: `Id` (UUID v4), `Source` (the publisher, `core` unless set),
`CorrelationId` and `CausationId` (optional, to follow a chain of work) and `Hops` (how many events caused this one,
0 for a first event; a consumer that republishes passes `Hops + 1`). Publishers set them in the fourth argument:

```csharp
await bus.PublishAsync("invoice:paid", new { invoiceId = "inv-42" }, QdEventAudience.WithPermission("billing:read"),
    new QdEventPublishOptions(Source: "billing", CorrelationId: "order-7", Hops: 1));
```

The envelope is **not** part of the WebSocket message (a data field such as `id` would collide); the flat message above does
not change. The overload with options is a default interface method, so a host's own `IQdEventBus` keeps compiling.
A plugin stamps its id as the source of what it publishes with `bus.ForSource("my-plugin")` (an explicit `Source` wins); the
plugins of this repository do, with their assembly name (`Qodalis.Server.Plugin.Jobs`), the server's own events stay `core`, and
`events publish` sends `manual`.

Plugins and the core declare the event types they publish; the catalog lists them:

```csharp
qd.AddEventsOnce("orders", e => e
    .Add("order:created", "An order was placed", "Orders", permission: "orders:read", sample: new JsonObject { ["orderId"] = "o-1" }));
```

`AddEventsOnce(source, ...)` declares once per source on a builder. Declaring one type from two sources throws at startup,
naming both. `permission` is the audience's permission, `schema` a JSON Schema of the data, `sample` an example. The catalog is
`IQdEventCatalog` in the container (`Add(source, declarations)`, `All()`, `Find(type)`, `Search(q)`).

- `GET /api/v1/qd/events/catalog?q=&page=&size=` (permission `events:read`) answers `{ items: [{ type, description, group, source, permission?, schema?, sample? }], total }`, sorted by type; `q` matches the type and the description, ignoring case; a bad `page` or `size` is a 400 `{ error, field }`.
- `events catalog [--q text] [--page n] [--size n] [--json]` lists it in the terminal (`events:read`).
- `GET /api/v1/qd/events/subscribers?type=&kind=&q=&page=&size=` (permission `events:admin`; `size` up to 500) answers `{ items, total, incomplete? }`: who reacts to events (flows, runs waiting for an event, jobs, handlers of the server and its plugins, sockets by pattern). `incomplete: true` when a plugin did not answer in 2 s. `events subscribers [--type <type>] [--kind <kind>] [--q text]` prints it. Plugins describe their catch-all groups through `IQdEventSubscribers.ForSource(id).Register(group, provider)`.
- `GET /api/v1/qd/events/stats?types=&subscribers=` (permission `events:admin`; 1 to 100, default 10) answers the numbers the bus keeps on this copy: `{ enabled, instanceId, instances, since, totals: { published, delivered, failed, pending, inFlight, dead, socketsSent, socketsDropped, connections, rates: { published, delivered, failed } }, types: [{ type, published, delivered, rate, lastPublishedAt?, internal? }], subscribers: [{ key, kind, source, group?, id?, title?, delivered, failed, retried, deadLettered, pending, inFlight, dead, rate, lastDeliveredAt?, lastFailedAt?, lastError? }] }`. `rates` are per second over the last minute; `pending`, `inFlight` and `dead` are the transport's (shared between copies on a durable transport). Types come busiest first, subscribers with failures, dead letters or a backlog first. A type declared with the audience `internal` (`server:heartbeat`, `log:remote`, ...) carries `internal: true` (also in `GET /events/types/<type>/stats`); `?internal=0` (or `false`) leaves those rows out of `types` and the others move up, while the totals still count them (`1` or `true` or nothing: included; any other value is a 400). The 50 busiest types that get a history point per interval are chosen declared public first, then declared internal, then undeclared. A `local` event (`log:entry`, a captured log line published on this copy only) is not counted as published or delivered, since it is not traffic of the deployment. `GET /events/stats/history?from=&to=&step=&type=&subscriber=` answers `{ enabled, step, points: [{ t, published, delivered, failed, pending, inFlight, dead }] }` (`from` and `to` in epoch seconds, default the last hour at 10-second points, an earlier start 5-minute buckets, `step` 10 to 86400; `published`, `delivered` and `failed` count the interval that ends at `t`; 404 `no_history` for a type or key that was never among the 50 busiest of an interval); `GET /events/types/<type>/stats` and `GET /events/subscribers/<key>/stats` the numbers of one, with the last hour (404 `unknown_type` / `unknown_subscriber`); `GET /events/history?subscriber=<key>` answers `{ items: [], total: 0, recorded: false }` (no bundled transport records deliveries). A bad query is `400 { error, field?, code: "invalid_request" }`. `events stats [--type <type>] [--subscriber <key>] [--top <n>] [--json]` prints the same. A flow's or job's row is shown only to a caller who may read it.
- `events publish <type> [--data <json>]` publishes an event with source `manual` (`events:publish`): the audience is the catalog entry's `permission` when the type declares one, else everyone.

The core and the admin, audit, databases, docker, jobs, messaging, reports and users plugins declare their events.
`reports.schedules.changed` and `session-kicked` are internal and stay undeclared. Besides what the Node server declares,
.NET declares `job:unregistered` and `server:restarting`.

### Run commands and HTTP calls from a plugin

A plugin that acts for a user (a flow, a scheduled job) runs terminal commands and makes HTTP calls through two actions
in `Qodalis.Server.Abstractions`, so the permission and network rules are the server's, not its own.

```csharp
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Abstractions.Commands;

var executor = services.GetRequiredService<ICliPluginCommandExecutor>();

// Commands, as a caller: refused without their permissions (exit code 1, text "permission_denied: a:b, c:d")
var run = await CommandAction.RunAsync(executor, new CommandActionInput { Commands = ["echo hi", "jobs list --json"] }, caller, ct);
// run.ExitCode, run.Outputs, run.Text

// HTTP, SSRF-guarded
try
{
    var answer = await HttpAction.RunAsync(new HttpActionDeps(), new HttpActionInput
    {
        Method = "POST", Url = "https://api.example.com/x", Body = new JsonObject { ["a"] = 1 },
        AllowedHosts = ["*.example.com"], IdempotencyKey = "run1:step:0", ExpectStatus = ["2xx", 404], TimeoutMs = 10_000,
    }, ct);
    // answer.Status, answer.Headers, answer.Body, answer.Truncated
}
catch (QdActionException e)
{
    Console.WriteLine($"{e.Code} {e.Message} {e.Output}"); // http_blocked | http_status | http_error
}
```

- `ICliPluginCommandExecutor` (`ExecuteAsync(raw, caller, ct)`, `RequiredPermissions(raw)`, `Text(response)`) is a singleton, there before any plugin registers. It parses the line like the terminal, needs `commands:execute` plus the permissions of the command's processors (`CliPluginCommandAccess.MissingPermissions(required, granted)` is the server's matcher: trailing `*`, renamed permissions), runs the command with the caller as the ambient caller, honours disabled processors, and the executor service publishes `command:executed` and counts the run. An unknown command answers exit code 1. `caller` is a `QdPrincipal` (`Qodalis.Server.Security`, now in the abstractions).
- **Ambient caller**: `QdCallerScope.Begin(principal)` (an `AsyncLocal`; dispose to restore the previous one) makes a caller current for code that runs outside a request. `GetQdPrincipal()` of an `HttpContext?` or an `IHttpContextAccessor?` returns the request's principal, and the scope's caller only when there is no request, so a request's principal always wins over an outer scope. The server's commands read the caller that way.
- A raw line is parsed by the command's own parameters: the leading words that name sub-commands are the chain; a flag declared `Boolean` never takes the next word (`--flag=false` sets it explicitly); a flag of another type takes the next word (a negative number included); an undeclared flag takes the next word unless that is a flag, else it is `true`; `--` ends the flags; quoted words stay one word; everything else is positional.
- `CommandAction.RunAsync` runs the lines in order and stops at the first non-zero exit code unless `ContinueOnError`; `ExitCode` is the first non-zero one, `Outputs` and `Text` (joined with a newline) are those of every command that ran.
- `HttpAction.RunAsync`: `Method` defaults to `GET`; a string `Body` is sent as is, any other value as JSON (`Content-Type: application/json` unless `Headers` set one), none for null; `IdempotencyKey` is sent as `Idempotency-Key`. Only `http` and `https`; every address the name resolves to is checked (no loopback, private or link-local), redirects are not followed (a 3xx is the answer), and `AllowedHosts`, when not empty, must match the host (`*.example.com` matches `sub.example.com`, not `example.com`). The answer has lower-case `Headers`, a `Body` parsed from JSON when the content type says so (else text) and at most 256 KB of it (`Truncated` beyond). `ExpectStatus` (default `["2xx"]`) lists codes or classes, as strings or numbers; another status is `http_status` and the answer is the error's `Output`. `http_blocked` is a refused target, `http_error` a network failure or a timeout (`TimeoutMs`, default 30000). `HttpActionDeps` injects a handler (tests) or `AllowPrivate` / a resolver for the default guarded one.
- `QdGuardedHttp` (the guarded client the messaging webhooks use) and `QdAddressGuard` live in the abstractions now; messaging uses them from there.

### Transports, groups and dead letters

The bus runs over a **transport** (`IQdEventTransport`). `memory` (default) keeps everything in the process. Two plugins let several copies of a server see each other's events:

| Transport | Plugin | Setup |
|---|---|---|
| `database` | `events-efcore` (`Qodalis.Server.Plugin.Events.EfCore`) | `cli.AddEventsEfCore(o => o.UseNpgsql(cs))`: the tables `QdEvents`, `QdEventGroups`, `QdEventDeliveries` (SQLite, PostgreSQL, MySQL, SQL Server) |
| `rabbitmq` | `events-rabbitmq` (`Qodalis.Server.Plugin.Events.RabbitMq`) | `cli.AddEventsRabbitMq(o => { o.Url = "amqp://..."; o.Secret = "32+ characters"; })`: a topic exchange, a queue per group with retry queues (5 s, 30 s, 3 min, 18 min) and a dead queue, signed CloudEvents 1.0 messages |

A plain subscription (`Subscribe(pattern, handler)`) is a **broadcast**: every copy sees every event. A subscription with a `Group` (`QdEventSubscribeOptions { Group, MaxAttempts, Parallel, MaxBatch }`) is a **group**: one copy of the group acts once on each event, at least once, with the retries above and a dead letter after `MaxAttempts` (default 5). `SubscribeBatch` gives the handler the list of what is ready (at most `MaxBatch`, 1 to 200); it succeeds or fails as a whole. The flows triggers and waits, the `on_event` jobs and the identity links are groups. `events dead-letters --group <g>`, `events replay` and `events discard` (API `/api/v1/qd/events/dead-letters`; listing needs `events:admin`, replay and discard `events:operate`, checked before the body) handle what failed for good. `POST .../dead-letters/replay|discard` take `{ group, ids?, confirm?, before? }`: `ids` absent is the whole group, present it is a non-empty list of at most 500 texts, and `before` is a time; anything else is 400 `invalid_request`. `QD_EVENTS_TRANSPORT=memory|database|rabbitmq` picks the transport: `memory` ignores the plugins, the others fail the start when their plugin is not mounted. Every copy has an instance id (`QD_INSTANCE_ID`, shown in `GET /status`).

Groups are the queues. `GET /api/v1/qd/events/groups?q=&page=&size=` (`events:admin`) lists every group with its backlog, what runs, its dead letters, its state (`running` or `paused`), its rate and what pausing it stops. Acting needs `events:operate`: `POST .../groups/<group>/pause` and `/resume`, `/purge` (drops what waits, never what runs or the dead letters), `/dead-letters/replay-all` and `/dead-letters/discard-all` (runs of 500 that answer `{ count, more, before }`; send `before` back for the next run). The official groups (`flows.triggers`, `flows.waits`, `jobs.events`, `identity.links`) are `system` and need `confirm=<group name>`. A subscription sets `RatePerSecond` (0.1 to 1000) to limit how fast a group starts work. `events groups` and `events group pause|resume|purge|replay-all|discard-all <group>` do the same from the CLI; every action is audited.

Copies (several servers on one database or RabbitMQ): each copy publishes the internal event `server:heartbeat` every 15 seconds and keeps the last one of every other copy for 2 minutes. `GET /api/v1/qd/status/copies` (`admin:access`) lists them (instance id, version, start time, host, plugins, what each runs, health, `status: { cpu, cores, memory }`, the age of its heartbeat) and the problems found: a group with a backlog no copy consumes, no copy running the jobs scheduler, the flows worker or the outbox relay, copies on different versions or plugins (each only after it held for 60 seconds; they are health entries `copies:*` and items that need attention). `GET /events/stats` and the `consumers` of `GET /events/groups` add the copies up, `GET /events/stats?copy=<instanceId>` shows one. `GET /api/v1/qd/status/live` and `/ready` need no sign-in and reveal nothing (for a load balancer or orchestrator); a plugin that is not ready when its hosted service returns registers an `IQdReadyProbe`, one that runs background work registers an `IQdCopyRuns`. Warnings and errors of another copy appear in the logs with the copy's name. `status.cpu` is the process's CPU time per wall time in **percent of one core** (the unit of `cpuUsagePercent` of `GET /api/v1/qd/status`; a process using two cores reads 200, so it can exceed 100), `status.memory` the working set in MB, and `status.cores` the cores the process may use (`cpuCores` in `GET /status`; an older copy omits it): divide the CPU by the cores for a share of the machine.

A delayed event: `POST .../events/publish` with `delaySeconds` or `notBefore` (a time with a zone, at most 7 days ahead), `events publish <type> --delay 30`, the `publish_event` step's `delaySeconds`, or `QdEventPublishOptions.NotBefore` in code. It waits in the scheduled events store (memory, or the events database; RabbitMQ needs `ScheduledEvents` set) and is released once, as an ordinary event with the same id. `GET .../events/scheduled` and `DELETE .../events/scheduled/<id>` (`events:operate`) list and cancel what waits (each caller sees the rows of their audience). Limits: 16 KB of data, 500 scheduled events per person or token.

**The outbox**: write an event in the same transaction as your own change with `db.EnqueueQdEvent("shop:order-placed", data)` (package `Qodalis.Server.Plugin.Databases.EfCore`: `modelBuilder.AddQdEventOutbox()` for the table, `services.AddQdEventOutbox<TContext>()` for the relay). A relay publishes the rows in order, one copy at a time, as the plugin that enqueued them; a row the bus refuses for good is removed and counted. **Every deployment that shares a broker or a Redis with another needs its own `QD_DEPLOYMENT_ID`** (it is part of the default RabbitMQ exchange and of the default Redis key prefix; `default` without it).

**What stamping is, and is not.** A plugin runs inside the server's process and is trusted code. The source stamp on its events (`context.EventsFor(sp)`, `bus.ForSource(id)`, the outbox's `db.EnqueueQdEvent(context, ...)`) and its cache namespace (`context.CacheFor(sp)`) say who published and keep honest plugins from stepping on each other by mistake; they are attribution, **not a boundary against a hostile plugin**, which can resolve the server's own bus and cache from the container. Do not install plugins you do not trust. The handles a plugin is given are still its own: they are bound to the id the loader assigned (never one the plugin states), and the server's own cache namespaces (`users`, `http`, ...) are refused to every plugin.

## Cache

Every server has one cache, `IQdCache` (`Qodalis.Server.Abstractions.Cache`, registered by `AddQd`): JSON values under keys of 1 to 512 characters, **namespaces** (the text before the first `:`; a plugin takes `cache.Namespace("my-plugin")`), **tags**, `Ttl` and `SlidingTtl`, `GetOrCreateAsync` with single flight (one factory run per key, with a store lock across copies when the store can lock) and stale-while-revalidate, `DeleteByTagAsync`, `DeleteByPrefixAsync`, `InvalidateOn(pattern, tags)` (drops tags when an event arrives) and counters per namespace. A value read before an invalidation is never stored after it. `cache.Local` is the same namespace in the **process memory** whatever store is mounted: it is never shared with another copy and never listed; the users plugin keeps who a caller is there (`PrincipalCacheSeconds`, default 10, at most 60, 0 turns it off: a change made on the same copy takes effect at once, another copy honours a revoked session for up to that many seconds unless the event transport is shared).

```csharp
var cache = services.GetRequiredService<IQdCache>().Namespace("shop");
var rates = await cache.GetOrCreateAsync("rates", () => LoadRatesAsync(), new QdCacheOptions { Ttl = 60, Tags = ["rates"] });
await cache.DeleteByTagAsync("rates");
```

The store is memory (bounded by entries and bytes, least recently used out first) unless a plugin mounts another: `cache-redis` (`cli.AddCacheRedis()`, modes `redis` and `hybrid`, see its README) or `services.AddQdCacheOverDistributedCache()` over the host's `IDistributedCache` (tags and prefixes by versions, no key list, no lock). `QD_CACHE_BACKEND=memory|redis|hybrid|distributed` picks it. Used by the server itself: principals (above), the public content API (response cache, dropped by `content:changed`), the Plugin store's lists and details (300 s, `?refresh=1`, at most once every 10 s), data source schemas (600 s, `?refresh=1`; one cached read behind the `/schema` route, `data schema` and the `data_schema` tool, in the private namespace `data-explorer`: the Cache page lists the keys and never shows a value), weather, and any public API route: `[RequirePublicApi("rates:read", CacheSeconds = 60, CacheTags = ["rates"])]` keeps a controller action's answer after every guard (one entry per token unless `CacheShared`; every hit still counts in the quota).

**The rule for a plugin author.** Anything kept only to avoid recomputing or refetching a value that can be written as JSON goes through `IQdCache` (its namespace, or `cache.Local` when the value is about this machine), with `GetOrCreateAsync`, a TTL and tags, and is invalidated with `InvalidateOn(<the change event>)`, never by a local delete alone. What stays in the process: live handles and clients, secrets, synchronous hot paths (compiled flow graphs, expression caches), state that is not derived from anything (trigger indexes, lockouts, rate limits), durable fallbacks (a last good file) and everything inside the events machinery (transports, the bus, the subscribers list, event numbers): **the events code never uses the cache**, because the cache's invalidation travels over events.

**Several copies.** An explicit `DeleteAsync`, `DeleteByTagAsync`, `DeleteByPrefixAsync` or clear of a store that is not shared (memory), on an event transport the copies share (database or RabbitMQ), is announced as the internal event `cache:invalidated` (`{ origin, namespace, keys? | tags? | prefixes? | all }`, at most 100 keys an event, more become `all` for the namespace; declared by the core, never in the history, no flow triggers) and every other copy applies it to its own store; a copy ignores its own, and an apply is never announced again. The Plugin store's `refresh=1` and the data explorer's refresh therefore clear every copy. With the Redis store nothing is announced by the service (the store is shared; the two-level mode announces its memory in front with the same event, built by `QdCacheInvalidation.Events`), and `InvalidateOn` is unchanged. With the memory events transport there is nothing to tell. The last update check (`admin:updates`, twice the check interval: one copy checks and the others read), `GET /flows/stats` (`flows:stats:<range>`, 10 seconds, tag `flows:stats`) and, on `cache.Local` because they are about this machine, the attention list (`attention:items`, 30 seconds) and the docker compose-version check (`docker:compose-check:*`, 60 seconds) are kept in this cache and show in `GET /cache/stats`.

**Caches kept in the process register** (contract 35.4). A plugin that keeps something in its own memory (compiled code, parsed text, a few seconds of rows) makes it visible with `cache.RegisterLocal(new QdLocalCacheRegistration { Name = "<plugin>.<what>", Title = "...", Stats = () => new QdLocalCacheNumbers(entries, bytes, hits, misses), Clear = () => ... })` (one per name; dispose the result to unregister it, and `QdLocalCacheRegistrar` does so when the server stops). `GET /cache/stats` lists them in `stores` with `kind: "registered"`, `title`, `plugin`, `canClear` (and `unavailable: true` with zeros when `Stats` throws), never keys or values; they are this copy's numbers and cannot be chosen with `?store=`. One with a `Clear` is emptied with `POST /cache/clear { "registered": "<name>" }` (answers `{ cleared: true, copy, deleted }`: `copy` is the name this copy's heartbeats use, `deleted` the entries it held less the ones it holds; the cache is cleared on this copy only) or `cache clear --registered <name> --yes`; both need `cache:manage`, are audited (`cache.clear`, "registered <name> (this copy only)") and touch this copy only. `cache stats` prints them under "Kept in this process". Registered by the server's own plugins: `flows.compiled-graphs`, `flows.expressions`, `events-database.groups` (stats only: the plugin passes the function, the events code never calls the cache) and `docker.folder-checks`.

**HTTP helpers** (`Qodalis.Server.Abstractions.Http`): `QdHttpCache.Etag`/`WeakEtag`, `QdCacheControl`, `QdHttpCache.NotModified`, and `Response.SendCachedAsync` for a hand-written ETag answer. **`[QdResponseCache(Ttl = 60, Tags = [...])]`** keeps the GET and HEAD answers of a route: it never stores or serves a request with `Authorization`, `Cookie`, `X-Api-Key` or a signed-in caller, only keeps 200 answers without cookies, and replays the handler's headers and `ETag` (`X-Cache: HIT|MISS`, `Age`). Console files are `immutable` only under their own hash (`?v=`).

**API, command and permissions**: `GET /api/v1/qd/cache/stats`, `GET /keys?namespace&q&page&size&store` (`cache:read`), `GET /entry?key` and `POST /clear` with exactly one of `key`, `tag`, `namespace`, `all` or `registered` (`cache:manage`, audited as `cache.clear`); the terminal command `cache stats|keys|get|clear`.

**Stores**: `GET /cache/stats` lists every cache the server holds in `stores`, each `{ id, kind (memory|redis|distributed), shared, lists, entries, bytes, maxEntries, maxBytes, hits, misses, evictions }`: `main` (the mounted store, always, the default), `memory` (only in two-level mode: this copy's memory level in front of Redis) and `local` (the process-local cache that `Local` handles use; it is listed now and the ` (local)` suffix on namespace names is gone). `/cache/stats`, `/keys`, `/entry`, `/clear` (body field `store`) and the `cache` command (`--store`, so the MCP command tools too) take `store` (default `main`; another id is 400 `unknown_store`) and act on that store alone: stats per namespace, keys, one entry, delete by key, tag, namespace or everything. Clearing `memory` or `local` acts on this copy only; clearing `main` in two-level mode clears Redis and every copy drops its memory level. A store with `lists: false` (the `IDistributedCache` store) offers stats and clear only (`keys` is empty, `entry` is 400 `not_supported`). A private entry's value is never shown in any store: every entry of the server's `users` namespace, every entry of a private namespace and every per-token HTTP answer (an `http:` key ending in `|token:<id>`) answers `{ key, private: true, size, bytes, expiresAt, tags, value: "" }` (the value present and empty, as the Node and Python servers answer); a shared public `http:` answer (a feed, a public page) is not private and its value is shown. The items of `GET /cache/keys` carry `private` (true or false) so a list can badge them. **Private namespaces.** `cache.Namespace("vault", new QdCacheNamespaceOptions { Private = true })` declares a namespace (and every namespace inside it) private: the Cache page, `GET /cache/entry` and `cache get` show its entries' key, size, expiry and tags, never the value. The flows plugin keeps the results of cached steps in the private namespace `flows.steps` and the key their entry names are keyed with in `flows.steps-key` (clearing it is harmless: a new key is made and the earlier results are never hit). The value is stored as it was produced (a masked value would break the steps that use it): with a Redis store it is at rest there like any cached answer, so keep that Redis where only the server can reach it. `GET /cache/stats` carries `announceFailures`: the deletes this copy could not announce to the others (each is also warned about, once a minute); the others keep the entry until it expires. The entries of `GET /status/services` (`IQdServiceHealth`) carry `since`, the ISO time the entry entered its current state (a repeated report of the same state does not move it). A failing store is reported on the health entry `cache` and the cache behaves as empty meanwhile.

## Plugins

| Package | Description | Setup |
|---|---|---|
| [`Qodalis.Server.Plugin.FileSystem`](plugins/filesystem) | Storage abstraction with in-memory and OS providers (included with `Qodalis.Server`) | `cli.AddFileSystem(o => o.UseOsFileSystem(os => os.AllowedPaths.Add("/data")))` |
| [`Qodalis.Server.Plugin.FileSystem.Json`](plugins/filesystem-json) | JSON file storage | `o.UseJsonFile(...)` |
| [`Qodalis.Server.Plugin.FileSystem.Sqlite`](plugins/filesystem-sqlite) | SQLite storage | `o.UseSqlite(...)` |
| [`Qodalis.Server.Plugin.FileSystem.EfCore`](plugins/filesystem-efcore) | Any EF Core database | `o.UseEfCore(...)` |
| [`Qodalis.Server.Plugin.FileSystem.S3`](plugins/filesystem-s3) | Amazon S3 or compatible | `o.UseS3(...)` |
| [`Qodalis.Server.Plugin.DataExplorer.Sql`](plugins/data-explorer-sql) | SQLite queries | `cli.AddDataExplorerSql(...)` |
| [`Qodalis.Server.Plugin.DataExplorer.Postgres`](plugins/data-explorer-postgres) | PostgreSQL | `cli.AddDataExplorerPostgres(...)` |
| [`Qodalis.Server.Plugin.DataExplorer.Mysql`](plugins/data-explorer-mysql) | MySQL | `cli.AddDataExplorerMysql(...)` |
| [`Qodalis.Server.Plugin.DataExplorer.Mssql`](plugins/data-explorer-mssql) | SQL Server | `cli.AddDataExplorerMssql(...)` |
| [`Qodalis.Server.Plugin.DataExplorer.Mongo`](plugins/data-explorer-mongo) | MongoDB | `cli.AddDataExplorerMongo(...)` |
| [`Qodalis.Server.Plugin.DataExplorer.Redis`](plugins/data-explorer-redis) | Redis | `cli.AddDataExplorerRedis(...)` |
| [`Qodalis.Server.Plugin.DataExplorer.Elasticsearch`](plugins/data-explorer-elasticsearch) | Elasticsearch | `cli.AddDataExplorerElasticsearch(...)` |
| [`Qodalis.Server.Plugin.Jobs`](plugins/jobs) | Scheduled background jobs (cron or interval, retries, overlap policy, `MaxConcurrentRuns`), and jobs defined at runtime (`jobs:edit`): definitions with YAML, API, `jobs definitions` commands, MCP tools, files as read-only definition sources, parameters on `trigger` and the flow step `jobs.trigger` with `wait` | `cli.AddJob<T>(...)` |
| [`Qodalis.Server.Plugin.Jobs.EfCore`](plugins/jobs-efcore) | EF Core job history storage | `cli.AddEfCoreJobStorage(...)` |
| [`Qodalis.Server.Plugin.Databases`](plugins/databases) | Databases (PostgreSQL, MySQL, SQL Server, SQLite): size, connections, load and largest tables, and migrations applied under a lock, tracked, run from the Console, terminal, MCP and API; the flow step `databases.query` (`databases:query`) | `cli.AddDatabases(...)` |
| [`Qodalis.Server.Plugin.Config.EfCore`](plugins/config-efcore) | The config providers' settings in a database (table `QdConfig`) | `cli.AddEfCoreConfigStore(..., providerId?)` |
| [`Qodalis.Server.Plugin.Config.Redis`](plugins/config-redis) | The config providers' settings in Redis: one hash per section, versioned writes checked atomically | `cli.AddRedisConfigStore(o => o.Url = ..., providerId?)` |
| [`Qodalis.Server.Plugin.Cache.Redis`](plugins/cache-redis) | The server cache in Redis: every copy shares entries, tags and the single-flight lock; a two-level mode with a memory in front | `cli.AddCacheRedis(o => o.Url = "redis://cache:6379/0")` |
| [`Qodalis.Server.Plugin.Events.EfCore`](plugins/events-efcore) | The events transport over a database: copies see each other, groups act once with retries and dead letters | `cli.AddEventsEfCore(o => o.UseNpgsql(cs))` |
| [`Qodalis.Server.Plugin.Events.RabbitMq`](plugins/events-rabbitmq) | The events transport over RabbitMQ with retry and dead queues and signed messages | `cli.AddEventsRabbitMq(o => { o.Url = "amqp://..."; o.Secret = "..."; })` |
| [`Qodalis.Server.Plugin.Database.Postgres`](plugins/database-postgres) | The PostgreSQL driver of the databases plugin and the EF Core stores installed from the plugin store (Npgsql and its EF Core provider) | `cli.AddPlugin<PostgresDatabasePluginEntry>(...)` |
| [`Qodalis.Server.Plugin.Database.SqlServer`](plugins/database-mssql) | The SQL Server driver of the databases plugin and the EF Core stores installed from the plugin store (Microsoft.Data.SqlClient and its EF Core provider) | `cli.AddPlugin<SqlServerDatabasePluginEntry>(...)` |
| [`Qodalis.Server.Plugin.Databases.EfCore`](plugins/databases-efcore) | A DbContext's EF Core migrations in the databases plugin; the EF Core stores' schemas as sources | `d.AddEfCore<AppDbContext>("main")` |
| [`Qodalis.Server.Plugin.Users`](plugins/users) | Users, sessions, groups, permissions, API tokens | `cli.AddUsers(...)` + `app.UseQodalisUsers()` |
| [`Qodalis.Server.Plugin.Audit`](plugins/audit) | Audit log: who did what and when (the users plugin adds it) | `cli.AddAudit()` |
| [`Qodalis.Server.Plugin.Audit.EfCore`](plugins/audit-efcore) | EF Core audit log storage | `cli.AddEfCoreAuditStore(...)` |
| [`Qodalis.Server.Plugin.Users.EfCore`](plugins/users-efcore) | EF Core API token storage, and the identity plugin's links (`QdIdentities`) | `cli.AddEfCoreApiTokenStore(...)`, `cli.AddEfCoreIdentityStore(...)` |
| [`Qodalis.Server.Plugin.Identity`](plugins/identity) | Sign in with external providers on top of the users plugin: the provider flow (authorization code with PKCE), sign-up, linked accounts, the password-form switch, `identity` commands; a provider is always its own plugin | `cli.AddIdentity(...)` |
| [`Qodalis.Server.Plugin.Identity.GitHub`](plugins/identity-github) | "Continue with GitHub" for the identity plugin: the verified primary email, an optional organization allow-list | `cli.AddIdentity().AddGitHub(o => { o.ClientId = ...; o.ClientSecret = ...; })` |
| [`Qodalis.Server.Plugin.PublicApi`](plugins/public-api) | Public API: host routes guarded by host tokens with per-account quotas, usage per token, the public OpenAPI document and Swagger UI | `cli.AddPublicApi(...)` + `app.UseQodalisPublicApi()` + `.RequirePublicApi("rates:read")` |
| [`Qodalis.Server.Plugin.PublicApi.EfCore`](plugins/public-api-efcore) | EF Core usage counters, shared by every process | `cli.AddEfCorePublicApiUsageStore(...)` |
| [`Qodalis.Server.Plugin.Docs`](plugins/docs) | Markdown guides from folders or code, served as JSON and read with `docs` | `cli.AddDocs(...)` + `app.UseQodalisDocs()` |
| [`Qodalis.Server.Plugin.Portal`](plugins/portal) | The documentation site (guides, API reference) at one mount | `cli.AddPortal(...)` + `app.UseQodalisPortal()` |
| [`Qodalis.Server.Plugin.Logs.Seq`](plugins/logs-seq) | Logs in Seq: persistent, shared by several services, the Console's log history | `cli.AddSeqLogs(...)` |
| [`Qodalis.Server.Plugin.Admin`](plugins/admin) | Qodalis Console at `/qd/admin` and the `admin` command | `cli.AddAdmin(...)` + `app.UseQodalisAdmin()` |
| [`Qodalis.Server.Plugin.Weather`](plugins/weather) | Example plugin: `weather current`, `weather forecast`, the weather API (`/api/v1/qd/weather`) and the Console's Weather page | `cli.AddWeather()` |
| [`Qodalis.Server.Plugin.Content`](plugins/content) | Articles and links with comments, moderation, a feed importer (RSS/Atom), public API, feeds and sitemap; Console page, terminal (`content`), MCP | `cli.AddContent(...)` |
| [`Qodalis.Server.Plugin.Content.EfCore`](plugins/content-efcore) | EF Core store for the content plugin (own context or `ApplyQdContent()` in yours; `qd-content` schema source) | `cli.AddContentEfCore(...)` |
| [`Qodalis.Server.Plugin.Site`](plugins/site) | A website builder: sites with pages of blocks, menus, forms, media, redirects and versions served at a path or host; Console page, terminal (`site`), MCP | `cli.AddSite(...)` |
| [`Qodalis.Server.Plugin.Site.EfCore`](plugins/site-efcore) | EF Core store for the site plugin (own context or `ApplyQdSite()` in yours) | `cli.AddSiteEfCore(...)` |
| [`Qodalis.Server.Plugin.Flows`](plugins/flows) | Flows: automations built from a trigger (manual with parameters, event, schedule, webhook), steps and branches, with versions, drafts and runs. The definition model, expression language (`FlowExpression`, in `Qodalis.Server.Abstractions`), validation, stores (memory, EF Core), the service, the run engine and hosted worker (claim and lease, checkpoints, retries, signals), built-in steps and blocks (command, HTTP, publish event, notify, log, assert, loop, wait for event, subflow, tasks for people with actors, runners, lanes and outcomes), custom actions, steps shared by plugins (`IFlowStepProvider`: `messaging.send`, `jobs.trigger`, `reports.generate`, `databases.query`, `filesystem.read`/`write`, `docker.container`, `users.notify`), YAML (read, write, schema, check, import, export), definition sources (code, files, a directory, a package folder), the API (`/api/v1/qd/flows`, the public webhook `/api/qd/flows/hooks/<token>`), the `flows` command, MCP tools and the Console page (registered here; its bundle waits for `@qodalis/console-module-flows`). Permissions `flows:read`, `edit`, `publish`, `run`, `tasks`, `admin` | `cli.AddFlows(...)` |
| [`Qodalis.Server.Plugin.Flows.EfCore`](plugins/flows-efcore) | EF Core store for the flows plugin (flows, runs, actions, tasks, webhook tokens; migrations 1 to 7; own context or `ApplyQdFlows()` in yours; `qd-flows` schema source; one conditional `ExecuteUpdate` claims a run) | `cli.AddFlowsEfCore(o => o.UseSqlite(...))` |
| [`Qodalis.Server.Plugin.Tasks`](plugins/tasks) | Tasks: projects with a board, workflow statuses, labels, members and roles, tasks with a readable ref (`RB-42`), assignees, subtasks, comments with mentions, activity, watchers, My work (with providers other plugins add), events `task:*`, the `todo` command, MCP tools `tasks_*`, notifications and a daily reminders digest, the API (`/api/v1/qd/tasks`) and the Console page. Permissions `tasks:use`, `tasks:admin` | `cli.AddTasks()` |
| [`Qodalis.Server.Plugin.Tasks.EfCore`](plugins/tasks-efcore) | EF Core store for the tasks plugin (`QdTasks*` tables; own context or `ApplyQdTasks()` in yours; `qd-tasks` schema source; row locks and deadlock retry) | `cli.AddTasksEfCore(o => o.UseSqlite(...))` |
| [`Qodalis.Server.Plugin.Site.EfCore`](plugins/site-efcore) | EF Core store for the site plugin (`QdSite*` tables; own context or `ApplyQdSite()` in yours; `qd-site` schema source) | `cli.AddSiteEfCore(...)` |
| [`Qodalis.Server.Plugin.Reports.EfCore`](plugins/reports-efcore) | EF Core store for the reports plugin (own context or `ApplyQdReports()` in yours; `qd-reports` schema source) | `cli.AddReportsEfCore(...)` |
| [`Qodalis.Server.Plugin.Messaging`](plugins/messaging) | Email, SMS, push and chat: `IQdMessaging.SendAsync` (with attachments), queued delivery with retries and provider failover, templates, delivery log, suppressions, webhooks, public unsubscribe; Console page, terminal (`messaging`), MCP | `cli.AddMessaging(...)` |
| [`Qodalis.Server.Plugin.Reports`](plugins/reports) | Reports: definitions, a visual query builder compiled to SQL, the run engine with chart data computed on the server, csv/json/html/svg exports, schedules on the jobs plugin with delivery by hook or messaging, signed download links, data providers (`data-explorer`, `code`, yours), the API, `reports` commands and MCP tools | `cli.AddReports(...)` |
| [`Qodalis.Server.Plugin.Reports.Xlsx`](plugins/reports-xlsx) | Excel (`xlsx`) export for the reports plugin: a Summary sheet and a sheet per dataset with typed cells, number formats, frozen header and autofilter (ClosedXML) | `cli.AddReportsXlsx()` |
| [`Qodalis.Server.Plugin.Reports.Pdf`](plugins/reports-pdf) | PDF and PNG export for the reports plugin: the HTML report printed by headless Chromium, one chart as a 2x PNG; JavaScript off, every network request blocked, `maxConcurrent` pages (Microsoft.Playwright) | `cli.AddReportsPdf()` |
| [`Qodalis.Server.Plugin.Messaging.EfCore`](plugins/messaging-efcore) | EF Core store for the messaging plugin (own context or `ApplyQdMessaging()` in yours; `qd-messaging` schema source) | `cli.AddMessagingEfCore(...)` |
| [`Qodalis.Server.Plugin.Messaging.Smtp`](plugins/messaging-smtp) / [`.Resend`](plugins/messaging-resend) / [`.Fcm`](plugins/messaging-fcm) / [`.Telegram`](plugins/messaging-telegram) | Provider types: SMTP (MailKit), Resend (with delivery webhooks), Firebase Cloud Messaging push, Telegram bot | `cli.AddMessagingSmtp()` / `AddMessagingResend()` / `AddMessagingFcm()` / `AddMessagingTelegram()` |
| [`Qodalis.Server.Plugin.Docker`](plugins/docker) | Docker containers, images, compose stacks (create, update and deploy them with the `docker compose` CLI), volumes and networks of one or more hosts through the Docker Engine API: a Console page, the terminal (`docker`), MCP, a REST API and an interactive exec WebSocket; opt-in, hide / protect / read-only rules, audit | `cli.AddDocker(...)` |
| [`Qodalis.Server.Plugin.Ai`](plugins/ai) | The AI assistant: a person with `ai:use` asks in plain language and the server carries it out with its own tools, as that person, asking for approval before a change; conversations in memory or a SQL database, token budgets, the API at `/api/v1/qd/ai`. Permissions `ai:use`, `ai:admin`, `ai:audit` | `cli.AddAi(...)` |
| [`Qodalis.Server.Plugin.Ai.Anthropic`](plugins/ai-anthropic) / [`.OpenAi`](plugins/ai-openai) / [`.Ollama`](plugins/ai-ollama) | The model providers of the assistant: Anthropic, OpenAI-compatible (OpenAI, Azure OpenAI, local servers) and Ollama. Each only translates; the conversation and the tools' results go to the address of its connection | `cli.AddPlugin<AnthropicPluginEntry>()` / `OpenAiPluginEntry` / `OllamaPluginEntry` |
| [`plugins/aws`](plugins/aws) | AWS commands (S3, EC2, Lambda, CloudWatch, SNS, SQS, IAM, DynamoDB, ECS) | `cli.AddModule(new AwsModule())` |

Each plugin folder has a README with its options and namespaces (for example, the `UseOsFileSystem` / `UseInMemory` helpers come from `using Qodalis.Server.Plugin.FileSystem;`). Custom file storage implements `IFileStorageProvider` (`o.Provider = new MyProvider()`); custom data sources implement `IDataExplorerProvider`.

### Plugin commands

Every plugin README has a `Terminal commands` section. Commands served by this server (registered by the plugin's
`Add*` method or `cli.AddModule`; permissions enforced on a protected server, along the command chain):

| Plugin | Commands | Permission |
|---|---|---|
| [admin](plugins/admin/README.md#terminal-commands) | `admin status [--history]`, `admin plugins [list\|show\|enable\|disable <id>\|deps\|search\|info\|installed\|install\|update\|remove]` (plan with `--dry-run`; disable and remove ask first), `admin updates [check]`, `admin console [list\|search\|info\|config\|install\|update\|remove]` (remove asks first), `admin clients`, `admin logs [--level] [--search] [--service] [--since] [-n]`, `admin restart [--yes]` (asks first) | `admin:access`; `logs` also `logs:read`; `restart` also `server:restart`; plugin changes `plugins:install`, Console plugin changes `console:install`; `updates` `updates:read` or `plugins:install` |
| [flows](plugins/flows/README.md#commands-flows) | `flows list\|show\|validate\|check\|export\|import\|steps\|stats\|sources\|publish\|enable\|disable\|duplicate\|delete\|run\|runs\|tasks\|actions` | `flows:read`; changes `flows:edit`, `flows:publish`, `flows:run`, `flows:tasks`, `flows:admin` |
| [databases](plugins/databases/README.md#terminal-commands) | `databases list\|stats\|migrations\|runs\|up\|down` | `databases:read`; `up`/`down` `databases:migrate` |
| [docker](plugins/docker/README.md#terminal-commands) | `docker [hosts\|ps\|inspect\|logs\|stats\|start\|stop\|restart\|kill\|pause\|unpause\|rm\|exec\|images\|pull\|rmi\|stacks (compose) [up\|down\|rm]\|volumes\|networks\|system ...]` (removals and prunes ask first; `--yes`; `--host`, `--json`) | `docker:read`; actions `docker:manage`; `exec` `docker:exec`; removals, prunes, create, `stacks up\|down\|rm` `docker:admin` |
| [docs](plugins/docs/README.md#terminal-commands) | `docs list [--group]`, `docs read <slug>` | none |
| [public-api](plugins/public-api/README.md#terminal-commands) | `api usage [--user <name\|id>] [--days N]` | none for your own; `tokens:read` for another account |
| [aws](plugins/aws/README.md#terminal-commands) | `aws configure\|status\|s3\|ec2\|lambda\|cloudwatch\|sns\|sqs\|iam\|ecs\|dynamodb ...` | `aws:read`; changes also `aws:write` |
| [weather](plugins/weather/README.md#terminal-commands) | `weather [current\|forecast] [location]` | none |

Lists take `--json`. Server settings are the core `config` command ([Config providers](#config-providers)). Plugins
driven by web CLI plugins: jobs (`server jobs ...`, `@qodalis/cli-server-jobs`), users and audit (`adduser`, `token`,
`link approve`, `audit`, ..., `@qodalis/cli-users`), data explorer (`data-explorer`, `@qodalis/cli-data-explorer`),
filesystem (`scp`, `@qodalis/cli-scp`), live logs (`server logs`, `@qodalis/cli-server-logs`).

### Data explorer sources

Sources are **read-only by default**: set `ReadOnly = false` on a source that must write. The server checks each query before the provider runs it:

- SQL: statements starting with `SELECT`, `WITH`, `EXPLAIN`, `SHOW`, `DESCRIBE`, `VALUES` or `TABLE`, without write keywords (`COMMIT`, `ROLLBACK`, `DENY`, `EXECUTE AS`, `REVERT` and `SETUSER` count as writes), without a hidden second statement (MySQL `/*! ... */`) and without a carriage return that is not followed by a line feed. Comments and strings are ignored as MySQL, PostgreSQL, SQL Server and SQLite each read them: a query must pass under every reading; a word counts only in statement position and only for its own dialect, so a column named `backup` is fine.
- Functions that reach outside the query are refused on every read-only source: `pg_sleep`, `SLEEP`, `WAITFOR`, the PostgreSQL `dblink` family, `OPENQUERY`, `OPENROWSET`, `set_config` and the like. On a source with allowed objects or masks, so are functions that run query text (`query_to_xml`, `sp_executesql` and the like).
- MongoDB (`Shell` or `Json` language): `show collections` or `db.<collection>.find|findOne|countDocuments|estimatedDocumentCount|distinct|aggregate(...)` without `$out`/`$merge` (JSON `\u` escapes decoded).
- Redis: read commands only (`GET`, `HGETALL`, `LRANGE`, `KEYS`, `SCAN`, ...).
- Elasticsearch: `GET`/`HEAD`, or `POST` to `_search`, `_count`, `_msearch`, `_mget`, `_field_caps`, `_validate/query` after index names only (not `/logs/_doc/_search`).
- Other languages are refused on read-only sources, unless the provider only reads (`IDataExplorerProvider.ReadOnlyQueries`).

A read-only source refuses every `SET` and `DECLARE`, also one that only sets its own `@name` variables (they are not a read: only a statement that starts with `SELECT`, `WITH`, `EXPLAIN`, `SHOW`, `DESCRIBE`, `VALUES` or `TABLE` passes).

The SQL providers also run the query in a read-only transaction (SQLite `query_only`, PostgreSQL `SET TRANSACTION READ ONLY`, MySQL `SET SESSION TRANSACTION READ ONLY` then `START TRANSACTION READ ONLY` (a DDL statement ends a transaction by an implicit commit, so the session is read-only first), SQL Server a transaction that is always rolled back). The statements of a script run one after the other in one transaction; PostgreSQL sends each statement as one command, so a second statement the checks did not see is refused by the driver.

SQL Server runs the statements of a batch without a `;` between them, so the one-statement rule cannot hold there: the write keywords (`COMMIT` and `ROLLBACK` included, so the batch cannot leave the rolled-back transaction) are what keeps a second statement out. Statements outside that list still run inside the transaction, and the rollback does not undo all of them (`NEXT VALUE FOR` sequences, `WAITFOR`, and with enough privileges `DBCC`, `KILL` or `SHUTDOWN`): give the source an account that can only read.

| Option | Default | Effect |
|---|---|---|
| `RequiredPermissions` | none | The caller needs them all (besides `data:query`); other callers do not see the source in `/sources` or `data_sources`, and `schema`, `execute` and the MCP tools answer 403 (MCP: an error result). Ignored on an open server |
| `ReadOnly` | `true` | The rules above; refusals are failed results with `errorCode: "read_only"` |
| `AllowedObjects` | all | Globs (`*`, case-insensitive) of tables (`schema.table` or `table`), collections, Redis keys or Elasticsearch indices; the schema lists only those, and a query naming another object is refused (`object_not_allowed`) |
| `MaskColumns` | none | Globs of columns/fields whose values become `***` (`null` stays `null`), nested document fields too; SQL queries may select them only by their own name (`masked_column`, below) |
| `DropColumns` | none | Globs of columns/fields removed from results and from the schema |
| `Masking` | `Strict` | What the source does with `MaskColumns` and `DropColumns`: `DataExplorerMaskingMode.Strict`, `Results` or `Off` (see "Masking modes" below; an undefined value is an `ArgumentException` when the source is registered) |
| `Audit` | `true` | Every execute (refusals too) is written to the audit log as `data_query` when the server has one (the users or audit plugin): `Details` is the source, `Properties` hold `source`, `query` (first 2000 characters), `success`, `rowCount`, `durationMs` and `error` |
| `RateLimit` | none | `new DataExplorerRateLimit { MaxQueries = 30, WindowSeconds = 60 }`: executes per caller (user id, or client address when anonymous) and source; more answer 429 |
| `ExportPermissions` | none | Needed to export (`canExport` in `/sources`). `POST export` enforces them: 403 without |
| `ExportMaxRows` | `100000` | Most rows an export delivers (sent up front in `X-Qd-Export-Max-Rows`) |
| `Timeout`, `MaxRows` | `30000` ms, `1000` | The query timeout, and the most rows a result holds (`truncated: true` when cut); a run of a plugin through `IQdDataExplorerService` can lower, never raise them. A trusted run (the reports plugin) has no row cap unless the source or the run sets `MaxRows`; MongoDB keeps 1000 for every caller |
| `Kind`, `Terms` | from `Language` | What the source holds (`Relational`, `Document`, `KeyValue`, `Search`, `Other`) and what it calls its objects and fields (`table`/`column`, `collection`/`field`, `key`, `index`); a source with the dialect `Postgres` or `Mssql` also names the namespace `schema`. An explicit `Terms` wins whole |
| `Relations`, `Access` | `true` | Set `false` to switch the relations diagram or the access report off on a source whose provider can offer them |
| `FixNameCase` | `true` | A read-only SQL query that names a table or column without quotes that exists only with other capitals runs again with the name quoted (`executedQuery` in the result) |

`GET /sources` adds `readOnly`, `canExport`, `masking` (`off`, `results`, `strict`: only for a source that has `MaskColumns` or `DropColumns`) and, for SQL sources whose plugin says it, `dialect` (`postgres`, `mssql`, `mysql`, `sqlite`; `DataExplorerProviderOptions.Dialect`) to each source. `AllowedObjects` and the read-only check are a convenience filter: give the source a database account that can only read what its users may see, since that account is the real boundary.

`AllowedObjects` reads the tables after `FROM` (every item of the list), `JOIN`, `INTO`, `UPDATE`, `TABLE`, `USING` and `DESCRIBE`, the collections of `$lookup`, `$graphLookup`, `$unionWith`, `$out` and `$merge`, and refuses Elasticsearch bodies that name an index (`_msearch`, `_mget`, terms lookups). The schema lists the tables of the default schema by name, so write patterns without a schema (`invoices`) unless the queries qualify the names; a pattern with a schema (`public.invoices`) matches only queries that name it so.

`MaskColumns` and `DropColumns` match the column and field names of the result, and fields of JSON text in a cell. On a SQL source with either option, a query may name a masked or dropped column only as a plain item of the select list (`SELECT email, name FROM users`), and the result must show it under its own name; anything else, as "What strict mode accepts" lists (`email AS e`, `upper(email)`, `WHERE email = ...`, `ORDER BY email`, a `UNION`, a whole row such as `row_to_json(u)`, a `U&"..."` name, a column alias list such as `FROM t AS x(a, b)`, a `*` inside a CTE, a derived table, `LATERAL`, `CROSS APPLY` or a set operation, `FOR XML`, `FOR JSON`, `SELECT ... INTO`) is refused with `errorCode: "masked_column"`, and a result without the column is withheld. On Elasticsearch a wildcard in a field name, a `q` that names a masked field, a path of more than 32 parts and a `+field` sort are refused. `SELECT *` is masked as usual. A browse never sorts by a masked column or by the parent of a masked document field (`masked_column`: the order of the rows would give away what the mask hides; `Masking = Results` and `Off` sort by it, see "Masking modes"), and `describe` leaves the `sql` and `definition` properties out when columns are dropped or masked. This is still a filter on the query text (database errors can quote values, and writable sources cannot name those columns outside the select list either): keep data that must stay hidden out of the account's reach (a view, column grants).

What counts as an alias on a masked column is every form the databases accept, not only `AS`: `email x`, `email AS x`, `email 'x'` (SQL Server, MySQL and SQLite read a string after a name as its alias), `email "x"`, `email [x]` (SQL Server, SQLite), `` email `x` `` (MySQL, SQLite), and the T-SQL `x = email`, `'x' = email`, `[x] = email`. A select item is a plain mention only when nothing but `,` or `FROM` follows the name; a string, a number or anything else after it makes it an expression and the query is refused. Also refused on such a source: `x IN users` (SQLite reads a table there, so a masked table is a value), and on PostgreSQL a row used by functional notation (`u.quote_literal`, `u.to_jsonb`, `u.concat`: `quote_literal(u)` is the whole row as text; the names of the PostgreSQL core functions that take a row are refused after `<alias>.`, a column of the same name is refused too without the schema, write it quoted).

#### Restrictions: a filter over query text, not a security boundary

`AllowedObjects`, `MaskColumns`, `DropColumns` and `ReadOnly` are a best-effort filter over query text. They are **not a security boundary**: a database has more ways to name a table, a column or a value than any checker reads, and what the checks cannot read they cannot stop. Keep data that must stay hidden out of the database account's reach: column grants, views that leave the columns out, a read-only login. Everything below describes what the filter does, not what it guarantees. The same is true of `Masking = Results` (only a result column whose name is a rule is masked or dropped, so an alias or an expression returns the real value) and of `Masking = Off` (no rule applies at all).

#### What strict mode accepts

On a SQL source with `AllowedObjects`, or with `MaskColumns` or `DropColumns` in `Strict` masking (the default), the checks accept only the texts their recogniser can parse. That is a best-effort filter over text, not a guarantee: engines differ in how they read names and tokens (collations, words that are both keywords and column names, operators), so a text the recogniser reads one way an engine may read another, and the filter is not a security boundary. One small grammar reads the whole text under every reading of the source's dialect (a source with no `dialect` must pass the grammar of all four, so give every source its dialect: the plugins do); whatever it cannot follow is refused with `cannot follow <construct> at position N (expected ...)` and runs nowhere. Accepted:

- **One statement** (a trailing `;` is fine): `SELECT`, `WITH [RECURSIVE] ... SELECT`, `VALUES`, `UNION [ALL]`, `INTERSECT`, `EXCEPT` and parenthesised queries (a text that starts with `EXPLAIN` or `ANALYZE` is refused: the explain operation, which never runs the statement, is the way to a plan); on a writable source also `INSERT`, `UPDATE` and `DELETE` (their target must be allowed, their subqueries and `RETURNING`/`OUTPUT` items follow the rules below). A second statement, a data-modifying CTE, `SELECT ... INTO`, `FOR UPDATE`, `FOR JSON`/`FOR XML`, `SHOW`, `DESCRIBE`, `TABLE x`, `COPY` and any DDL or `MERGE` that holds a query are refused (statements that hold none, such as `CREATE TABLE t (...)`, keep their separate checks).
- **FROM**: tables `[catalog.][schema.]name` (at most three parts, plain or quoted, each read as the engine resolves it), CTE names and subqueries with an alias, each with an optional alias; `[INNER|LEFT|RIGHT|FULL [OUTER]|CROSS] JOIN` with `ON`, `USING (columns)` and `NATURAL JOIN` (not on a source that masks columns); SQL Server `CROSS|OUTER APPLY (subquery) alias`, `WITH (hint, ...)` and one hint in parentheses from a fixed list (`NOLOCK`, `READUNCOMMITTED`, `ROWLOCK`, ...), join hints after a join type (`INNER HASH JOIN`, `LEFT OUTER LOOP JOIN`, `MERGE`) and a closing `OPTION (RECOMPILE, MAXDOP n, FAST n, MAXRECURSION n, FORCE ORDER, KEEP PLAN, HASH|MERGE|CONCAT UNION, HASH|ORDER GROUP, HASH|LOOP|MERGE JOIN, ...)` from a fixed list; MySQL `FROM DUAL`, index hints and `PARTITION (...)`; `FOR SHARE [OF t] [NOWAIT|SKIP LOCKED]` (PostgreSQL, MySQL) and MySQL `LOCK IN SHARE MODE` (a read-only source still decides whether a locking read may run); PostgreSQL and MySQL `LATERAL (subquery) alias`; PostgreSQL and SQL Server `TABLESAMPLE`; SQLite `INDEXED BY`. Refused: function calls (`generate_series(...)`, `OPENROWSET(...)`), `VALUES`, `ONLY`, `PIVOT`, `FOR SYSTEM_TIME`, an alias column list (`AS x(a, b)`), linked-server names of four parts, `##global` temporary tables.
- **Expressions** (select items, `WHERE`, `ON`, `GROUP BY`, `HAVING`, `ORDER BY`, `LIMIT`/`OFFSET`/`TOP`, window clauses): operators, literals, parameters, function calls (also `DISTINCT`, `ORDER BY`, `FILTER`, `WITHIN GROUP`, `OVER (...)`), `CASE`, casts in each dialect's syntax, `BETWEEN`, `IN`, `EXISTS`, `ANY`/`ALL`, `LIKE`, `IS [NOT] DISTINCT FROM`, `COLLATE`, `AT TIME ZONE`, subscripts, array and JSON operators, subqueries anywhere. Typed literals (`date '2020-01-01'`, `uuid '...'`, `interval '1 day'`) and prefixed strings (`N'x'`, `X'41'`, `B'01'`, `E'x'`, `_utf8'x'`) are read only in the dialects that have the form (verified live: PostgreSQL has the typed ones, MySQL only `DATE`, `TIME` and `TIMESTAMP`; SQL Server and SQLite none); elsewhere `date 'x'` is the column `date` with the alias `'x'`. A word an engine can read as a column although SQL takes it for a constant (`user`, `unknown`, `true`, `localtime`, `current_role`, `value`, ..., per dialect) is a column mention where the engine reads it as one. On PostgreSQL `@` is the prefix operator "absolute value", so `@id` reads the column `id`; `@name` is a parameter only when `name` is in the request's `parameters` (the binder rewrites exactly those to `$n`). T-SQL `$IDENTITY`, `$ROWGUID` and `$action` are refused. Refused: a cast to `regclass` and the other `reg*` types (quoted or not), `IN <table>` (SQLite), typed literals the checks do not know, ODBC escapes.
- **Names** match `AllowedObjects` the way the engine resolves them (verified on live servers): a pattern with a dot matches a name of as many parts, `*` never crosses a dot, a pattern without one matches the last part (a table of that name in any schema or database). PostgreSQL folds an unquoted name to lower case and compares a quoted one exactly (`"Users"` is not `users`); MySQL compares exactly (table names are case-sensitive on Linux); SQL Server and SQLite ignore ASCII case, and SQL Server ignores spaces at the end of a name. A wildcard pattern (`*`, `c*`, `sys.*`) never allows a system catalog or information schema (`sys.*`, `information_schema.*`, `pg_catalog.*`, `pg_*`, `mysql.*`, `performance_schema.*`, `sqlite_*`, SQL Server's `sysobjects` family): they need an exact entry (`sys.columns`).
- **Non-ASCII names are refused.** On a restricted source an identifier (quoted or not, in any position: column, table, alias, function) that holds a character outside printable ASCII is refused in every dialect, with a message that names it (`Names with non-ASCII characters cannot be checked on a restricted source; this source restricts what may be read`): SQL Server's collations read small capitals, `ß`, `æ`, `œ`, `þ` and thousands of ignorable code points as plain letters, and other engines fold in their own ways, so a rule by spelling cannot tell what the engine resolves. A rule may itself spell a name with such characters (`MaskColumns = ["prénom"]`): exactly that name, code point for code point with no folding, is then accepted and treated per the rule. **Cost:** a source whose schema uses non-ASCII table or column names must list each such name exactly in its rules, or use `Masking = Results` (which never refuses text), or no restriction. Identifiers longer than the engine keeps (PostgreSQL 63 bytes, which it cuts silently; MySQL 64 characters; SQL Server 128) are refused too.
- **Aliases are names too.** A select-item alias, table alias, derived-table alias or CTE name equal to a masked or dropped column's name is refused on a source that masks.
- **Limits**: nesting (parentheses, subqueries, calls, `CASE`) deeper than 64 steps is refused instead of read (each nested call counts two); the text may be at most 100,000 characters, and reading it takes time linear in its length.
- Function lists stay deny-lists (see "What these checks cannot stop"), and views and functions are the documented limit: a function or view named in an accepted query reads what it reads.

#### Masking modes

`Masking` on the source options chooses what a source does with `MaskColumns` and `DropColumns` (an undefined value is a configuration error: `Register` throws an `ArgumentException`; `GET /sources` and the MCP `data_sources` tool report the effective mode of a source that has rules, as `off`, `results` or `strict`):

| Mode | Query text | Result columns |
|---|---|---|
| `Strict` (default when the source has rules) | refuses what the checks cannot follow (everything above) | masked or dropped by name |
| `Results` | never refused because of a mask or drop | masked or dropped by name, in every operation (execute, browse, export, describe, relations, MCP) |
| `Off` | never refused | rules ignored (kept in the configuration, not applied) |

`Results` is a convenience, not protection: an alias or an expression returns the real value (`SELECT email AS e` shows it), and a browse sort or a filter on a masked column is allowed and its order leaks (the values still come back masked). Browse `sort` and `fields` on a masked column are refused in `Strict` only. `AllowedObjects` and read-only are separate and unaffected by the mode.

```csharp
qd.AddDataExplorerPostgres(connectionString, o =>
{
    o.Name = "billing";
    o.Description = "Billing database";
    o.RequiredPermissions = ["data:billing"];
    o.AllowedObjects = ["invoices", "customers"];
    o.MaskColumns = ["email", "*phone*"];
    o.DropColumns = ["password_hash"];
    o.RateLimit = new DataExplorerRateLimit { MaxQueries = 30, WindowSeconds = 60 };
    o.ExportPermissions = ["data:export"];
});
```

A SQL query can use named parameters: `Query = "SELECT * FROM orders WHERE region IN (@regions) AND placed >= @from"`, `Parameters = { regions: ["north", "south"], from: "2026-12-01" }`. `@name` outside strings, quoted names and comments is bound as a value (never pasted into the text); an array expands to a list (an empty one to `NULL`); a name without a value fails with `ErrorCode = "missing_parameter"`. The PostgreSQL, SQL Server, MySQL and SQLite sources bind them through `DataExplorerParameterBinder.Bind(query, parameters, style)` (`SqlParameterStyle.Dollar` for `$1`, `Question` for `?`, `Named` for `@name`; `@@x` is left alone), which a custom SQL provider can use too; a query sent without parameters runs as written.

#### Parameters a statement declares itself

`@name` is a parameter only when the statement does not declare or assign it. A name that is declared (`DECLARE @x int`), assigned (`SET @x = 1`, `SET @x += 1`,
T-SQL `SELECT @x = col FROM t`, MySQL `SELECT @x := 1`) or filled (`SELECT 1 INTO @x`) is the statement's own variable: it stays in the SQL as written, needs no value
(never `missing_parameter`) and compares without regard to case. A value supplied for such a name is not used and the answer's `messages` say so:
`The value given for @x is not used: the statement declares or assigns @x itself.` (one per name, in the order the statement first writes them). `@@name` is never a parameter,
PostgreSQL (`$1`) has no such names, parentheses nest (a `SET` or `SELECT` inside a subquery starts no list of the outer statement) and a script is read as a whole, so a name one of its statements
declares is not a parameter in the others. `DataExplorerParameterBinder.DeclaredNames(query, style)` and `IgnoredParameterMessages(...)` expose the rule to a custom SQL provider.
The shared vectors are `2026-12-27-sql-declared-names-vectors.json` of the web-cli specs.

#### Query length

A query text may have at most 100,000 characters (`DataExplorerPolicy.MaxQueryLength`). `execute`, `explain`, `export` (by query) and the write confirmation's count queries check it first, before the text is split or read in any other way, and refuse a longer text with `errorCode: "query_too_long"`: HTTP 200 with `success: false` on `execute` (like its other refusals), 413 `{ error, errorCode }` on `explain` and `export`. A `query` that is not a string is 400. A saved query keeps its own limit of 100,000 characters.

#### The workbench routes

Under `/api/qd/data-explorer`, besides `sources`, `schema` and `execute`: `GET objects` (a page of the source's objects), `GET objects/describe`, `POST objects/browse`, `POST objects/count`, `POST explain`, `POST cancel` (a `requestId` of the caller's own run, 204), `POST export` and the saved query routes below. A provider implements as many of the optional members as its database allows (`Capabilities`, `ListObjectsAsync`, `ResolveObjectAsync`, `DescribeObjectAsync`, `BrowseObjectAsync`, `CountObjectAsync`, `ExplainAsync`, `ExecuteBatchAsync`, `ExportRowsAsync`, `ListRelationsAsync`, `DescribeAccessAsync`); an operation the provider lacks answers `not_supported`, and an object a client names reaches the provider only when the source's own list holds it and `AllowedObjects` allows it. `GET sources` reports `kind`, `terms` (a relational source with the dialect `postgres` or `mssql` names its namespace term `schema`; an explicit `Terms` wins whole), `capabilities` and the row limit of each source.

`POST export` streams a CSV, JSON or NDJSON file of at most `ExportMaxRows` rows. It only reads: a query that is not a read answers `not_supported` ("Only a query that reads can be exported") and several statements `single_statement`, both as an HTTP 200 JSON body `{ success: false, error, errorCode }` and never a file; a client checks the content type before it saves. A refusal with a status of its own (`query_too_long` is 413) answers it as JSON too. CSV takes its columns from the first 500 rows; use JSON or NDJSON for documents with varying fields.

A provider may answer several result sets for one statement (`DataExplorerResult.Results`); each set goes through the same row cap, masking and column policy, and the top level mirrors the first.

A text of several SQL statements runs as one request when the provider can run a batch: every statement is checked on its own before any runs, and a failure stops the rest. The statements that did not run are still in the answer: each is a result set with `error: "Not run: an earlier statement failed"`, the failing one carries the database's message, and the request is `success: false` (a script that is rolled back says so). A write needs a token: see "Confirming a write". `parameterTypes` sends numbers a double cannot hold: see "Exact numbers". Every request body (also of the MCP endpoint) is limited to 1 MB (413 `{ error: "request body too large" }`), a body with a repeated JSON key is 400, a `statement` of `1.0` or `1e0` is read as 1 (`1.5`, `-1` and `1e400` are 400), and an unexpected failure is 500 `{ error }` with a scrubbed message and no stack trace.

#### Status codes

 A missing or wrongly typed field is 400 `{ error }` (`page` at least 1, a `cursor` of at most 512
characters, `requestId` at most 128). A refusal that is about the caller or the target has its own status: 403
`forbidden` (also an export without `exportPermissions`), 404 `unknown_source` and `unknown_object` (an object the
list does not hold, or that `allowedObjects` hides), 409 `duplicate_request` (the same caller's `requestId` is still
running), 413 `query_too_long` (on `/explain` and `/export`), 429 `rate_limited`; these answer `{ error, errorCode }` (on `/execute` only 403 and 429 answer `{ error }`,
as before, an unknown source still answers 200 with `success: false`, and so does `query_too_long`). Every other refusal (`not_supported`,
`read_only`, `object_not_allowed`, `masked_column`, `single_statement`, `cancelled`, `timeout`, `invalid_parameter`, `confirmation_required`, a provider's error) is
400 `{ error, errorCode }` on the GET routes and 200 with `success: false` on the POST routes, like `/execute`.
Messages are the provider's or the policy's text, never a stack trace or a connection string: one scrubber masks `scheme://user:pass@host`, `password=`, `pwd=`, `secret=`, `token=`, `api key=` and `authorization:` values and `Bearer`, `Basic` and `ApiKey` tokens (`***`) in every error message, audit note, relations note and 500 answer, whichever provider produced it. A browse sorted by a masked column is `masked_column`; a sort by a field that describe does not list is `not_supported`; the fields a browse reads come from the server, never from the client. The rate limit counts one
query per operation (a script is one, the estimates of a confirmation are free) and does not count listing objects.

#### Confirming a write

A request from the API or MCP that holds a statement that changes data is not run on its first call. The server answers
`success: false`, `errorCode: "confirmation_required"` and `confirmation`: `statements` (each with `statement`, `kind`,
`object?` and `estimatedRows?`, counted without running the write) and a `token`. After the person has seen them, the
client sends the same request again with `confirmationToken`. Nothing else makes a write run: `confirmed: true` and
`confirmWrites` are ignored, so a request that sends only `confirmed: true` gets a fresh `confirmation_required`.

- **What a token is.** Opaque (`v1.<expiry>.<nonce>.<signature>`), signed with HMAC-SHA256, valid for 5 minutes and single
  use. It belongs to one request: the same caller (the API token, else the user, else the client address), the same source,
  the same statements (a script has one token for its whole text), the same `parameters` and the same `parameterTypes`. A token
  for other text or parameters, for another source or caller, a used one and an expired one are each refused with a new
  `confirmation_required` and a new token.
- **What needs none.** Reads, and statements that only assign or declare the statement's own `@name` variables (see "Read-only
  sources"). A plugin that calls `IQdDataExplorerService` in process is trusted and is not asked. `/explain` and `/export` never run a write.
- **Several copies of the server.** The signing key is made when the process starts, so a token works only on the copy that
  issued it. A deployment of several copies behind a proxy sets the plugin setting `confirmationSecret` (a secret; set it
  on the Config page, or `config set data-explorer.settings.confirmationSecret <value>`, then a restart) to the same value on each copy: a token is then valid on any copy and single use on the copy that receives
  it. The set of used tokens is in memory, so a restart means confirming again.
- **Breaking change.** Before this release a write on a writable source ran on the first call, on the REST API and over MCP.
  A script, a CI job or an AI client that writes has to read the token of the first answer and send it back.

First call (nothing runs):

```bash
curl -s -X POST "$SERVER/api/qd/data-explorer/execute" \
  -H "Authorization: Bearer $QD_TOKEN" -H "Content-Type: application/json" \
  -d '{"source":"crm","query":"DELETE FROM orders WHERE status = @status","parameters":{"status":"void"}}'
```

```json
{
  "success": false,
  "source": "crm",
  "error": "This request changes data and needs confirmation",
  "errorCode": "confirmation_required",
  "confirmation": {
    "statements": [
      { "statement": "DELETE FROM orders WHERE status = @status", "kind": "delete", "object": "orders", "estimatedRows": 12 }
    ],
    "token": "v1.m5k2x9ab.3f9c1d7a5e2b4c60a1d8e7f2.9b1e...(64 hex characters)"
  }
}
```

Second call, after the person agreed: the same source, text and parameters, plus the token of that answer.

```bash
curl -s -X POST "$SERVER/api/qd/data-explorer/execute" \
  -H "Authorization: Bearer $QD_TOKEN" -H "Content-Type: application/json" \
  -d '{"source":"crm","query":"DELETE FROM orders WHERE status = @status","parameters":{"status":"void"},"confirmationToken":"v1.m5k2x9ab.3f9c1d7a5e2b4c60a1d8e7f2.9b1e..."}'
# { "success": true, "source": "crm", "columns": [], "rows": [], "affectedRows": 12, ... }
```

Over MCP the tools `data_query` and `data_saved_run` do the same. The first `tools/call` is answered, not as an error, with a
text that starts `NOT EXECUTED` and the same `confirmation` in the structured content; the second call repeats the
`arguments` and adds `confirmationToken` (`confirmed` stays in the tool schema as deprecated and is ignored):

```json
{ "jsonrpc": "2.0", "id": 7, "method": "tools/call",
  "params": { "name": "data_query", "arguments": {
    "source": "crm", "query": "DELETE FROM orders WHERE status = @status", "parameters": { "status": "void" },
    "confirmationToken": "v1.m5k2x9ab.3f9c1d7a5e2b4c60a1d8e7f2.9b1e..." } } }
```

The web CLI does both calls with `--yes` (without it a script stops with exit status 2 and prints the statements); the
Console shows the statements and sends the token when the person presses "Run anyway".

#### Exact numbers: `parameterTypes`

A JSON number is a double. A client sends an integer beyond 2^53, or a decimal with more than 15 significant digits, as a string
together with `parameterTypes` (on `/execute`, `/explain` and `/export`):

```json
{ "source": "ledger", "query": "SELECT * FROM entries WHERE id = @id AND amount = @amount",
  "parameters": { "id": "9007199254740993", "amount": "12345678901234567890.12" },
  "parameterTypes": { "id": "integer", "amount": "decimal" } }
```

- The type names are `text`, `integer`, `decimal`, `number`, `boolean`, `date`, `datetime`, `null` and `json`; another name is a 400 `{ error }`.
  Only `integer`, `decimal` and `number` change how a value is bound, and only for a string (a JSON number is bound as it is; an
  array is converted item by item).
- The literal is `[+-]?digits` for `integer` and `[+-]?(digits[.digits*]|.digits)` for `decimal` and `number`, with no exponent;
  blanks around it are ignored.
- The string is bound as an exact numeric of the database: PostgreSQL `$n::int8` or `$n::numeric`, MySQL `CAST(? AS SIGNED)` or `CAST(? AS DECIMAL(65,s))` (`s` is the digits after the point, at most 30), SQL Server `CAST(@p AS bigint)` or `CAST(@p AS decimal(38,s))`, SQLite a 64-bit integer or the text (SQLite has no exact decimal).
- A value that is not a literal of its type, or that the database cannot hold (MySQL more than 65 digits, SQL Server more than 38,
  SQLite beyond 64 bits), is refused with `errorCode: "invalid_parameter"` and the message `Invalid parameter @name: ...`.
- `parameterTypes` is part of what a confirmation token covers. The MCP tools have no `parameterTypes` input (a string parameter is bound as text). MongoDB reads `NumberLong("...")` and `NumberDecimal("...")` in the
  query text instead; Redis and Elasticsearch have no parameters.

#### Capabilities

`GET sources` tells what a source supports, so a client shows only what works: `objects`, `describe`, `browse` (`false`, `"page"` or `"cursor"`), `browseSort`, `count`, `explain`, `cancel`, `multipleResults`, `parameters`, `export` (the caller may export), `savedQueries`, `manageSavedQueries`, `relations` and `access`. A provider sets its own in `Capabilities`; the executor fills the rest from the members it implements.

What each provider of this server declares (`export` is about the caller, not the provider: it is true when the caller may export):

| Provider | objects, describe | browse | count | explain | cancel | several statements | parameters | relations | access |
|---|---|---|---|---|---|---|---|---|---|
| SQLite | yes | page, sort | exact | tree (`EXPLAIN QUERY PLAN`) | `database` | yes | yes | yes | yes |
| PostgreSQL | yes | page, sort | exact, or an estimate | tree (`EXPLAIN (FORMAT JSON)`) | `database` | yes | yes | yes | yes |
| MySQL | yes | page, sort | exact, or an estimate | tree (`EXPLAIN FORMAT=JSON`) | `database` | yes | yes | yes | yes |
| SQL Server | yes | page, sort | exact, or an estimate | tree (showplan XML) | `database` | yes | yes | yes | yes |
| MongoDB | yes (fields are sampled) | page, sort | estimated (exact for a view) | `find` and `aggregate` | `database` | no | no | no | yes |
| Redis | yes (keys; describe adds type, TTL, size) | cursor, no sort | exact | no | `request` | no | no | no | yes (no per-key rows) |
| Elasticsearch | yes (indices; describe reads the mapping) | page, sort | exact (`_count`) | `_search` requests | `request` | no (one search can answer two sets) | no | no | yes |

The Node and Python servers declare the same, except that on Node the SQLite source is `cancel: request` (Node's SQLite driver cannot interrupt a running statement, so the server stops waiting); here it is `database` (`sqlite3_interrupt`). A third-party provider declares only what it has, or sets `Capabilities` (`DataExplorerCapabilityHints`).

#### Relations and access

Two read-only operations describe a source for people and tools: the diagram of its tables and who the connection is. Both are listed in
`GET /sources` as `capabilities.relations` and `capabilities.access`, both need `data:query` (and the source's `RequiredPermissions`), count against
the source's rate limit, are audited (`data_relations`, `data_access`) and are switched off per source with `Relations = false` or `Access = false`
(the routes then answer 400 `not_supported`). A provider offers them through the optional members `ListRelationsAsync` and `DescribeAccessAsync` of
`IDataExplorerProvider` (default interface methods that answer `null`); the server detects a real implementation.

- `GET /relations?source=&namespace=&q=&limit=` answers `{ source, truncated, total, objects, relations }`: the objects named as `/objects` names them (sorted by
  name), each with its fields (`name`, `type`, `nullable`, `key`: `primary`, `unique`, `foreign`; at most 60 fields, key fields first, `moreFields`
  counts the rest), and the foreign keys among them (`from` and `to` with their fields in key order, `onDelete`, `onUpdate`). `limit` is 1 to 500 (default 200);
  `truncated` says the limit cut the list and `total` counts the objects that matched the filters before the limit. `AllowedObjects` leaves objects
  out, `MaskColumns` and `DropColumns` leave fields out, and a relation with an end that is not listed or over a hidden field is left out.
- `GET /access?source=&q=&page=&size=&refresh=` answers the account (`name`, `host`, `database`, `superuser`), its `roles`, the `server`, `readOnlySource`,
  a `summary` (`read` and `write`: `all`, `some`, `none` or `unknown`; `ddl` and `admin`: `yes`, `no` or `unknown`), the per-object `objects { items, total }`
  (only objects the account has a privilege on and `AllowedObjects` allows), the `grants` and `notes`. A catalog question that fails does not fail the
  answer: its words become `unknown` and a note says why. The answer is kept 60 seconds per source (`refresh=true` reads again). `roles` and `grants`
  need `data:manage`: without it they are left out and `grantsHidden: true` says they exist.

How each engine decides the summary is in its plugin's README. The MCP tools `data_relations` and `data_access` answer the same.

#### Cancel

`POST /cancel` stops a running request by the `requestId` the client sent with it (`/execute`, `/explain`, browse and
export take one). A client that disconnects before the answer ended stops its request too: `/execute`, `/explain`,
browse, count and `/export` pass an abort signal to the provider. A stopped run answers `errorCode: 'cancelled'`, a run
past its timeout `timeout`. The capability `cancel` tells what stopping does: `database` means the provider cancels
the query on the database (PostgreSQL through Npgsql's cancel request, MySQL `KILL QUERY`, SQL Server `SqlCommand.Cancel`, MongoDB `killOp`, SQLite `sqlite3_interrupt`), `request` means the server
stops waiting and abandons the work (Redis and Elasticsearch). The
requests that are running are kept in the memory of one server process. With several copies of the server behind a
proxy, `/cancel` can reach another copy and answer 404, so clients abort their own request first: the copy that runs
the query sees the disconnect and stops it. Behind a proxy that hides a disconnect, cancel may only stop the waiting.
A 404 from `/cancel` is not an error for a client.

#### Export

`POST /export` streams the rows as a download. The server checks the request first (permissions, objects, read-only
rules, one statement) and sends the status line and headers only when the first rows, or a successful empty result,
are ready, so a refusal is still a JSON error with its status (the answer then has `Content-Type: application/json`
and no `Content-Disposition`). A failure after the first rows ends the stream and drops the connection, so the client
sees a broken download and not a silently short file. Headers: `Content-Type` (`text/csv; charset=utf-8`,
`application/json` or `application/x-ndjson`), `Content-Disposition: attachment; filename="<source>-<yyyyMMdd-HHmmss>.<ext>"`
(UTC; the source name keeps only letters, digits, `-` and `_`), `X-Qd-Export-Max-Rows` (the source's `ExportMaxRows`)
and `Cache-Control: no-store`. The export stops at `ExportMaxRows` rows, so a client that received exactly that many
knows there may be more. The column policy applies, and the audit log gets a `data_export` entry.

Only a query that reads can be exported, on every source, whatever its `readOnly`: a statement that writes (an
`INSERT ... RETURNING`, an `UPDATE`, a MongoDB `insertOne`) answers `errorCode: 'not_supported'` with "Only a query that
reads can be exported", and a text of several statements answers `single_statement`; both are a JSON body, not a file.

- CSV: RFC 4180 with a UTF-8 byte order mark, a header row and `\r\n` line ends. A null is an empty field, objects and
  arrays are JSON text, bytes are their base64 text. Spreadsheet injection guard: a text cell that starts with `=`,
  `+`, `-`, `@`, a tab or a carriage return is written with a single quote in front (`'=1+1`), so a spreadsheet shows it
  as text and does not run it as a formula. A text that is a plain number (64-bit integers and decimals travel as
  strings) is left as it is. A result with no rows is only the byte order mark. CSV cannot change its columns midway:
  the header is fixed by the first chunk, and a value for a column that is not in it is dropped (the export still
  succeeds). CSV takes its columns from the first 500 rows; use JSON or NDJSON for documents with varying fields.
- JSON: one array with one object per line. Rows that are arrays become objects keyed by column name; a repeated name
  gets the suffix `_2`, `_3`. The keys of each row are its own, with no fixed column list, so a field that first
  appears in a later chunk is exported. An empty result is `[]`.
- NDJSON: one such object per line, keyed the same way.

#### Bounded reads

The row cap bounds what the server reads from the database, not only what it returns, so a result is never read into memory in full
(`truncated: true` says the cut). A source without `MaxRows` returns at most 1000 rows to the API and MCP. A trusted call from a
plugin (the reports plugin through the data explorer service) is not capped unless the source or the call sets `MaxRows`, except on
MongoDB, which keeps its default of 1000 rows for every caller. What each engine does:

| Engine | How a read is bounded |
|---|---|
| PostgreSQL | a server-side cursor (`DECLARE CURSOR`, `FETCH FORWARD` of at most `MaxRows + 1`); `PlainAsync` and `ReadSetAsync` stop materialising at the limit and Npgsql discards the rest |
| MySQL | the reader stops after `MaxRows + 1` rows and the statement is killed (`KILL QUERY`) |
| SQL Server | the reader stops after `MaxRows + 1` rows and `SqlCommand.Cancel` runs |
| SQLite | the reader stops at `MaxRows + 1` |
| MongoDB | `find` and `aggregate` read `limit + 1` documents through the cursor; `distinct` takes `MaxRows + 1` of what the server returned (the server's own 16 MB document limit bounds it); `maxTimeMS` on every call, writes included |
| Redis | commands rewritten or clamped (below); a string is read as `GETRANGE 0 1048575` (1 MiB) and flagged `truncated` with a message; `HGET` and `HMGET` refuse a field over 1 MiB; `XREAD BLOCK` is refused and `XREAD` reads at most 20 streams |
| Elasticsearch | an explicit `size` is lowered to `MaxRows + 1`; the client buffers at most 64 MiB of an answer; an export drops `scroll` and `aggs` |

An export is bounded by `exportMaxRows` (`ExportMaxRows`). Redis commands that could answer without limit are rewritten to cursor forms or clamped: `HGETALL`, `HKEYS` and `HVALS` run as `HSCAN`
loops (`COUNT 1000`) until the cap, `SMEMBERS` as `SSCAN`, `KEYS <pattern>` as `SCAN MATCH` (at most 2000 steps), `LRANGE`, `ZRANGE`
and `ZREVRANGE` get a stop of at most the start plus the cap (negative indexes are resolved with `LLEN` and `ZCARD`), `ZRANGEBYSCORE`,
`ZREVRANGEBYSCORE` and `ZRANGEBYLEX` get `LIMIT 0 <cap + 1>`, `XRANGE`, `XREVRANGE` and `XREAD` get `COUNT`, the `COUNT` of a scan is at
most 10,000, `SRANDMEMBER` is clamped and a `LPOP` or `RPOP` with a count above the cap is refused. A batch of statements that fails
or is cut reports every statement that did not run (see "Execute"). Every POST body is limited to 1 MB (413), and a query text to
100,000 characters.

#### Saved queries

Saved queries are private to their owner until someone with `data:manage` shares them (then everyone who may use the source sees them, an any-source query is seen by everyone who may use a source of its language). `GET`, `POST` `saved-queries` and `GET`, `PUT`, `DELETE` `saved-queries/{id}`; an update carries the `version` it read and answers 409 `{ error, errorCode: "version_conflict", current }` when the stored one moved on. The setting `savedQueries` of the data explorer entry chooses where they are kept: `auto` (the database when the package `Qodalis.Server.Plugin.DataExplorer.EfCore` is added with `cli.AddDataExplorerEfCore(...)`, else a JSON file `saved-queries.json` in the plugin's data directory), `memory`, `json`, `database` (the server refuses to start unless the EF Core package is added) or `off` (no saved queries: the routes answer 404 and the sources say `savedQueries: false`).

#### MCP tools of the data explorer

With `cli.AddMcp()` the data explorer is also a set of 18 MCP tools, defined by the shared file `mcp-data-tools.json` of the web-cli specs (the Node, .NET and Python servers list
the same names, descriptions and input schemas; a test compares them). They run through the same executor as the routes, so permissions, `RequiredPermissions`, read-only rules, allowed
objects, masked columns, rate limits, timeouts and the audit apply unchanged, and each tool needs `data:query`. An answer is the REST answer as structured JSON (a big integer stays a string);
a failure is a tool error whose structured content is `{ error, errorCode? }` (a refused saved query also has `status`). A statement that changes data never runs without the `confirmationToken` of its own preview (`confirmed` is deprecated and ignored): the first
call answers (not as an error) with `NOT EXECUTED` and what it would change.

| Tool | Does | Hints |
|---|---|---|
| `data_sources` | Lists the sources the caller may use with kind, terms and capabilities | read-only |
| `data_schema` | Tables and columns of a source | read-only |
| `data_query` | Runs a query or script (`parameters`, `statement`, `requestId`, `confirmationToken`) | destructive |
| `data_objects`, `data_describe`, `data_browse`, `data_count`, `data_explain` | Objects, one object's fields and indexes, a page of rows, a row count, a query plan | read-only |
| `data_relations`, `data_access` | The diagram and the connection's permissions (above) | read-only |
| `data_cancel` | Stops a running request by its `requestId` (only the caller's own) | not read-only, not destructive |
| `data_export` | Rows as text (`csv`, `json`, `ndjson`; `maxRows` up to 10000, default 1000; the source's export limit and permissions apply) | read-only |
| `data_saved_list`, `data_saved_get` | Saved queries the caller may see | read-only |
| `data_saved_create` | Saves a query (private; shared needs `data:manage`) | none |
| `data_saved_update`, `data_saved_delete` | Changes (with the `version`) or removes a saved query | destructive |
| `data_saved_run` | Runs a saved query by `id` or `name` (the caller's own wins over a shared one); a write needs the `confirmationToken` of its preview | destructive |

The saved query tools are listed only when the server keeps saved queries. Earlier versions listed `data_sources`, `data_schema`, `data_query`, `data_objects`, `data_describe`, `data_browse`,
`data_count` and `data_explain` with shorter descriptions: the names and inputs are the same, no old input was dropped, so there are no deprecated aliases to keep.

#### Server command

The data explorer registers the server command `data` whenever a source is added (`AddDataExplorerProvider`, `AddDataExplorerSql`, ...; nothing else to set up, unless the host registered a command named `data` itself). It is the data explorer for anything that runs **server commands**: the web terminal through `/api/v1/qd/execute`, scripts, and an AI plugin that executes server commands. The web CLI plugin [`@qodalis/cli-data-explorer`](https://www.npmjs.com/package/@qodalis/cli-data-explorer) runs in the browser and is the terminal UI of this command: its primary form is `data <command> <source> <rest...>` (`data [--server <name>]` opens a console on a source; `data-explorer` is its deprecated alias), and it runs this server command through the engine when the server has it and falls back to the HTTP API when not; `data` itself runs on the server, as the calling user. It needs `data:query`, and every sub-command goes through the same functions as the `data_*` MCP tools (`DataExplorerFacade`, also in DI), so the source's permissions, `AllowedObjects`, masks, read-only rule, row cap, rate limit and audit are the REST routes' (`grants` and `roles` of `data access` only for a caller with `data:manage`; a shared saved query only with `data:manage`). The MCP endpoint lists the 18 `data_*` tools instead of a second set of tools for the command.

```text
data sources
data schema <source>
data objects <source> [--search <text>] [--namespace <name>] [--kind <type>] [--page <n>] [--size <n>] [--cursor <c>]
data describe <source> <object>
data count <source> <object>
data browse <source> <object> [--fields a,b] [--sort <field> [--desc]] [--page <n>] [--size <n>] [--cursor <c>] [--request-id <id>]
data query <source> <text...> [--param name[:type]=value ...] [--max-rows <n>] [--statement <n|all>] [--request-id <id>] [--confirm <token>]
data explain <source> <text...> [--param ...] [--request-id <id>]
data cancel <requestId>
data export <source> (<text...> | --object <name>) [--format csv|json|ndjson] [--max-rows <n>] [--param ...] [--request-id <id>]
data relations <source> [--namespace <name>] [--search <text>] [--limit <n>]
data access <source> [--search <text>] [--page <n>] [--size <n>] [--refresh]
data saved list [--scope mine|shared|all] [--source <name>] [--search <text>] [--page <n>] [--size <n>]
data saved show <id>          (alias: get)
data saved create <name> <text...> [--source <name>] [--language <l>] [--description <t>] [--shared] [--param name=value ...]
data saved update <id> [--name <n>] [--query <text>] [--source <name> | --clear-source] [--language <l>] [--description <t>] [--shared] [--param ...] [--expected-version <n>]
data saved delete <id>
data saved run (<id> | --name <name>) [--source <name>] [--param ...] [--max-rows <n>] [--statement <n|all>] [--request-id <id>] [--confirm <token>]
```

Every sub-command takes `--json`. `help data` and `help data <sub-command>` show the options and examples.

```bash
data query crm "select id, email from users where id = @id" --param id:integer=9007199254740993
data query crm "select count(*) as n from orders" --json
data export crm "select id, total from orders" --format csv --max-rows 500
data browse crm users --sort created --desc --size 20 --fields id,email
```

- **Output** is output v2: a result set is a table whose headers carry the column types (`id (int4)`), several result sets follow one after another, a `Truncated` note says when the row cap cut the rows, `describe`, `count` and `access` are key-value blocks and tables, `explain` a tree or code, `export` the content as a code block (at most `--max-rows` rows, default 1000, up to 10,000; large exports belong to `POST /api/qd/data-explorer/export`, which streams a file). Text from the database is written with control sequences spelled out (`\x1b`), never sent to the terminal. Errors name the code (`read_only: ...`) and never carry a connection string.
- **`--json`** prints exactly the JSON the matching REST route answers, nothing else (a 64-bit integer or a decimal stays the string the API sends); for `export` it is `{ source, format, rows, truncated, maxRows, content }`, for `cancel` and `saved delete` the MCP tools' answer (the routes answer 204).
- **Exit codes:** 0 done; 1 failed or refused (`forbidden`, `read_only`, `masked_column`, `invalid_parameter`, an unknown source, ...); 2 a statement that changes data needs confirmation, or the command line is wrong (a missing argument, an unknown option value, a malformed `--param`, **an option the sub-command does not declare**). `DataCommandExit` has the three values.
- **Unknown options are an error, never ignored** (as for `todo` and `docker`): `data query crm "select 1" --max-row 5` answers `unknown option --max-row` (with `--json`: `{ "error": "unknown option --max-row", "errorCode": "usage" }`), exit code 2, and nothing runs. `--max-rows 5` works; `--` ends the options. The declared names and aliases (`-q` for `--search`) are the ones `help data <sub-command>` lists, and `--json`.
- **MCP:** the command tree is not also offered as tools (`ExposeToMcp = false` on the command): the `data_*` tools above are its only tools, so there is no `data_saved_show` next to `data_saved_get`.
- **Parameters:** `--param name=value` is text; `--param name:type=value` names one of `text`, `integer`, `decimal`, `number`, `boolean`, `date`, `datetime`, `null`, `json` (`boolean` takes `true` or `false`, `json` a JSON value, `null` no value). An `integer`, `decimal` or `number` stays text on the wire and is bound exactly (beyond 2^53, or more than 15 digits); a value that is not of its type is `invalid_parameter`. Give each name once.
- **Writes:** identical to REST. A request that changes data is **not run**: the exit code is 2, the output lists the statements, the token and the command line to run (`... --confirm <token>`), and `--json` prints the `confirmation_required` answer with `confirmation.token`. Run the identical source, text and parameters with `--confirm <token>` (single use, 5 minutes, bound to the caller); another text, another caller or a used token is refused. There is **no `--yes`** on the server: a client (a terminal UI, an agent) makes the two calls itself after the person agreed; `--yes` is a usage error.
- **Cancel:** `--request-id <id>` names a run so `data cancel <id>` (same caller) stops it; the cancellation token of the request itself (the client went away) stops the running data request as well.
- **Help text is English:** server commands have no translation mechanism.

#### The data explorer service for plugins

A plugin queries the sources through `IQdDataExplorerService` (`Qodalis.Server.Abstractions.DataExplorer`, resolved from DI, e.g. `sp.GetRequiredService<IQdDataExplorerService>()` in a plugin's own service registration). It exists from the start, also with no source, and reads the sources when called, so a plugin checks `Sources().Count`, not the service's presence.

```csharp
var explorer = sp.GetRequiredService<IQdDataExplorerService>();
explorer.Sources();                          // name, language, Dialect, ReadOnly (always true), description
await explorer.SchemaAsync("shop");          // allowed tables, without dropped columns (throws InvalidOperationException: unknown source, no schema support)
explorer.CanQuery(caller, "shop");           // the API's check: data:query and the source's RequiredPermissions
var result = await explorer.ExecuteAsync(new QdDataExplorerRequest
{
    Source = "shop",
    Query = "SELECT region, SUM(amount) AS total FROM sales WHERE sold_at >= @from GROUP BY region",
    Parameters = new() { ["from"] = "2026-12-01" },
    MaxRows = 500,                           // lowers the source's cap, never raises it
    TimeoutMs = 10_000,                      // lowers the source's timeout; the CancellationToken aborts too
    Caller = caller,                         // permissions, rate limit and audit; null = the plugin's own access (not rate-limited)
    Origin = "reports",                      // "origin" in the audit entry's properties
}, cancellationToken);
```

`ExecuteAsync` goes through the same executor as the API (permissions, rate limit, allowed objects, masked columns, row cap, audit) and is always read-only, whatever the source's own `ReadOnly`: a write answers `ErrorCode = "read_only"`. It never throws for a refused, failed or cancelled query (`Query cancelled`): see `Success`, `Error` and `ErrorCode`. A timeout or a cancel stops waiting for the driver.

#### Writable sources

A source that must change data sets `ReadOnly = false`. Everything else still applies: allowed objects, masks, the rate limit, the timeout, the row cap and the audit. A request that holds a statement that changes data is answered with `confirmation_required` and the statements (with the rows each would touch, counted without running it) until the client repeats it with the `confirmationToken` of that answer (see "Confirming a write"). The Console, the web CLI and the MCP tools all do this.

What counts as a write: `INSERT`, `UPDATE`, `DELETE`, `MERGE`, DDL and the other statements that change data or settings. A statement that only assigns or declares the statement's own `@name` variables (`SET @x := 2`, `SET @a = 1, @b = 2`, `DECLARE @x int`) is as severe as its values, so it needs no token when they only read (`SET @x = sleep(1)` stays a write, and so does `SET @x := 2; DELETE FROM t`, which has one token for the whole text). Every other `SET` is a write: `SET GLOBAL`, `SET SESSION`, `SET ROLE`, `SET IDENTITY_INSERT`, `SET NOCOUNT`, `@@x`, `SET @x += 1`, `SET @x = 1, GLOBAL y = 2`, a PostgreSQL setting, also in a script (`SELECT 1; SET GLOBAL x = 1`). A `SELECT` that calls a function the checks list as reaching outside the query or holding the connection (`pg_sleep`, `SLEEP`, `WAITFOR`, `set_config`, `nextval`, advisory locks, `dblink`, `pg_terminate_backend` and the like), or that ends in `FOR UPDATE`, is asked about as a possible write (kind `other-write`, no object, no row estimate). A function that is not on the list, a user-defined one included, counts as a read. A write answers `affectedRows` and no rows, a script runs in one transaction that is rolled back when a statement fails, `export` and `explain` never run a write, and `INSERT ... SELECT` into an allowed table can still move data around (see "What these checks cannot stop"). Prefer a database account that may write only the tables the source is for.

```csharp
qd.AddDataExplorerPostgres(connectionString, o =>
{
    o.Name = "crm";
    o.Description = "CRM database";
    o.ReadOnly = false;                       // the source may write; the account is the real boundary
    o.RequiredPermissions = ["data:crm"];     // only people with this permission see the source
    o.AllowedObjects = ["public.*"];
    o.MaxRows = 500;
    o.Timeout = 15000;
});
```

#### What these checks cannot stop

The checks read query text and every list they use is a denylist: it misses what extensions and later versions of a database add. What they cannot see, they cannot stop:

- Functions and procedures run code the checks cannot read. A user-defined function (also one in the `WHERE` of a write, which the confirmation count runs first) can read, write or call anything its owner can. Grant `EXECUTE` sparingly.
- Views, synonyms, inheritance children, foreign tables, Elasticsearch aliases and field aliases read what they point at. Allow a view only if everything under it may be shown.
- A bare SQL pattern (`orders`) matches that table in any schema, database or linked server (`otherdb.orders`, `srv.db.dbo.orders`). Use qualified patterns (`public.orders`) to pin one.
- Filters on a masked field are allowed (SQL refuses them, Mongo and Elasticsearch do not): `find({email: /^a/})` and a `term` query tell, row by row, whether a value matches. Grant the field away if that matters.
- Catalogs and listings show names: `SHOW TABLES`, `SHOW TRIGGERS` (with their bodies), `information_schema` where it is allowed, `GET /_cat/indices` on a source without `AllowedObjects`.
- Superuser and administrator functions are not all listed (`pg_file_settings`, `pg_hba_file_rules`, `pg_replication_origin_create`, `OPTION (QUERYTRACEON)`, `EXECUTE AS` with IMPERSONATE). Never connect with an administrator account.
- A mask in SQL works by the name of a result column: a table pattern such as `users.*` names no column of a result and masks nothing (use `AllowedObjects` to hide a table), and a mask on a writable source can be defeated by copying a column into another table with `INSERT ... SELECT`.
- Writes on a writable source with `AllowedObjects` can reach other tables through `ON DELETE CASCADE`, triggers and `INSERT ... SELECT` into an allowed table followed by a read. Use `ReadOnly = true` (the default) for masked data.
- "Read-only" is only as strong as the database makes it. On SQL Server it is a transaction that is rolled back, which does not undo `SHUTDOWN`, `KILL`, `DBCC`, `RECONFIGURE`, `BACKUP`, `RESTORE`, sequence steps or a `COMMIT` hidden in a text the checks missed; the other engines have the same kind of gap (DDL that commits, functions outside the transaction). The checks are best effort over text. Give the source a login that is only `db_datareader` (and `DENY` on what must stay hidden) on SQL Server, `SELECT` only elsewhere, when the data matters. Details of what the SQL checks read, and how, are in "How the SQL checks read a text" below.
- Redis evaluates `KEYS` and `SCAN MATCH` patterns itself: a pattern of many `*` is slow on Redis before 7.0.9, and `KEYS` on a large database blocks Redis. Prefer `SCAN`.
- A mask works by spelling: a database can read a different spelling, keyword or operator as the masked column (a collation that equates letters, a word that is both a keyword and a column name, PostgreSQL's `@` operator). The checks refuse every name with a non-ASCII character and read the words they know, but a column grant is the only certain mask.
- Masking is a convenience, not protection, where it cannot follow the text. `Masking = DataExplorerMaskingMode.Results` never refuses query text: only a result column whose name is a rule is masked or dropped, so an alias or an expression returns the real value and a sort or filter on a masked column tells its order (`Masking = DataExplorerMaskingMode.Off` applies no rule). In `Strict`, PostgreSQL reads `u.quote_literal` as `quote_literal(u)`, a whole row as text: the checks refuse the names of the core functions that take a row, and cannot know a user-defined or extension function that does. Every function list (outside the transaction, query text, whole rows) is a deny-list that cannot be complete: the read-only transaction and the database account are the real protection.

Give the source a database account that cannot read or change what must be protected.

#### How the SQL checks read a text

The rules below were checked against live servers (SQL Server 2019 and Azure SQL Edge, MySQL 8.4) and are the same in the Node, Python and .NET servers (the shared vectors pin them).

- **Keywords match on ASCII letters only.** `Aſ` (long s, U+017F), `ı`, `ﬁ` and the Kelvin sign are ordinary letters of a name on every database, never `AS`, `I`, `FI` or `K`.
- **SQL Server (`Dialect = Mssql`) and a source whose dialect is not known read T-SQL's reserved words with no name rule.** SQL Server never takes a reserved word as an unquoted name and runs a statement after a read with no `;` (`SELECT 1 x COMMIT`, `SELECT 1 KILL 53`, `SELECT 1 SHUTDOWN`, `SELECT 1 DELETE ..t` all run). So a reserved statement word (`INSERT UPDATE DELETE MERGE DROP CREATE ALTER TRUNCATE GRANT REVOKE DENY SET INTO COMMIT ROLLBACK EXEC EXECUTE USE KILL DBCC SHUTDOWN BACKUP RESTORE WAITFOR DECLARE BEGIN IF WHILE RETURN OPEN CLOSE PRINT ...`) at the top level after the first word makes the text a write, as an alias, an operand, after `AS` or after a dot alike. The exceptions are the grammar's: `OFFSET ... FETCH {NEXT|FIRST} ... ROWS ONLY`, `CASE ... END`, and `MERGE` as a join hint (`INNER|LEFT|RIGHT|FULL [OUTER] MERGE JOIN`, `OPTION (... MERGE JOIN|UNION ...)`). A column that is called like one is written `[open]`. Only `SELECT` and `WITH` (and `(` leading to one of them) start a read on SQL Server: `SHOW`, `DESCRIBE`, `EXPLAIN` start a procedure call there, `TABLE` and `VALUES` are syntax errors. A leading `SET NOCOUNT ON;` or `DECLARE ...;` is refused on a read-only source (one statement at a time). The words SQL Server does not reserve (`LIMIT`, `OFFSET`, `WINDOW`, `USING`, `ILIKE`, `LOCK`, `SHOW`, ...) are names there, so `FROM allowed limit, secret` reads two tables.
- **Characters that databases read differently are refused.** Outside strings, quoted names and comments, a Unicode space (U+00A0, U+3000, U+2028, ...), a zero-width character, a control character other than tab, line feed, carriage return and space, a fullwidth form, a symbol or a combining mark is refused on a read-only source and on a source with `AllowedObjects`, `MaskColumns` or `DropColumns` (the error names the character and its position), and is a write (`other-write`) on a writable one. SQL Server reads most of them as white space, MySQL as part of a name; MySQL's `--` starts a comment only before an ASCII space or control character, so `-- x UNION SELECT ...` after a no-break space runs the `UNION`.
- **Literals follow the server.** On SQL Server `1e` and `1e+` are complete numbers (`SELECT 1eSELECT 2` runs two statements) and every currency symbol starts a money literal; on MySQL a name may start with digits (`9logs`, `1e`).
- **Names are compared by spelling, and a name the checks cannot compare is refused.** In query text every identifier with a character outside printable ASCII is refused on a restricted source (a rule that spells such a name accepts exactly that name). The names of a result's columns, which the result mask reads, are compared with a fold (Unicode compatibility form, no combining marks, no case, `ı` as `i`, no trailing spaces), so `Masking = Results` still masks `ｅｍａｉｌ` and `émail` when a database returns them. The database may still read a spelling the checks do not (see "What these checks cannot stop").
- **Objects.** A SQL Server temporary table is an object named `#name`, and the pattern list decides on it; `##name` (readable by every session) and a name that starts with dots (`..t`, which SQL Server reads) or a table variable (`@t`) are refused on a source with `AllowedObjects`.
- **"Read-only" is not the same thing on every database.** PostgreSQL and MySQL start a `READ ONLY` transaction, which the database itself enforces. SQL Server has no such transaction: a read-only SQL Server source runs in a transaction that is always rolled back, and a rollback does not undo everything: `SHUTDOWN`, `KILL`, `DBCC`, `RECONFIGURE`, `BACKUP` and `RESTORE` are not transactional, sequence steps (`NEXT VALUE FOR`) and identity values stay, effects outside the database stay, and a `COMMIT` hidden in a text the checks missed ends the transaction, so every statement after it is committed. SQLite's read-only flag (`query_only`) is enforced by the database; Mongo, Elasticsearch and Redis have no transaction at all, and their read-only mode is the policy's list of read operations. For SQL Server the policy reads the text with the rules of T-SQL (above) and refuses what it cannot be sure of, but it is best effort over text: **when the data matters, give the source a login that is only in `db_datareader` (plus `DENY` on what must stay hidden), and an account on the other engines that has `SELECT` only.** The database's own permissions are the boundary; `ReadOnly`, `AllowedObjects`, `MaskColumns` and `DropColumns` are a second layer.

#### Upgrade notes

From a server before the workbench release (1.0.0-beta.N):

- **A write needs the `confirmationToken` of its first answer** (REST and MCP; breaking). `confirmed: true` and `confirmWrites` are ignored; set `confirmationSecret` when several instances serve one deployment. A statement that only sets its own `@name` variables is not a write.
- **Restricted sources refuse more** (`AllowedObjects`, `MaskColumns`, `DropColumns`; a text that is not refused now still reads nothing it should not): an alias of any kind on a masked column (`email 'x'`, `email 5`, `x = email`), PostgreSQL functional notation of a row (`u.quote_literal`, `u.concat`: a real column named like one of the core row functions is refused as `<alias>.count`, select it unqualified or quote the table), a CTE named like a table it reads, a table or alias named like a clause word, `x IN table` (SQLite), table-taking functions (`CONTAINSTABLE` and the like), ODBC escapes (`{ OJ ... }`) and an unclosed parenthesis in a table list (`This source restricts what may be read, and the checks cannot follow ...`), `FROM option` unquoted, and a recursive CTE with no `RECURSIVE` over an allowed table on PostgreSQL, MySQL or a source with no dialect. New option `Masking` (`Strict` by default, `Results`, `Off`; see "Masking modes"), reported by `GET /sources` as `masking` for a source that has rules.
- **Restricted sources are read by a recogniser** (breaking): on a source with `AllowedObjects`, or with masks or drops in `Strict` masking, a text the recogniser cannot read is refused (see "What strict mode accepts"): `EXPLAIN` text, `SHOW`, `DESCRIBE`, `TABLE x`, functions in `FROM`, JSON operators and readers on a masked source, `NATURAL JOIN`, alias lists, `FOR UPDATE`, names with non-ASCII characters, a masked column outside a plain item of the outermost select list. It is a best-effort filter over text, not a security boundary. Use `Masking = Results` for a schema with non-ASCII names, or list such names exactly in the rules.
- **Reserved words as bare names on SQL Server sources** (breaking): on `Dialect = Mssql` (and with no dialect) a reserved T-SQL word used as an unquoted alias, column or table name is a write (`SELECT 1 open`, `SELECT id, execute FROM t`), and only `SELECT` and `WITH` start a read, so `SHOW`, `DESCRIBE` and `EXPLAIN` are not reads there. Write `[open]` or `AS [open]`, set `Dialect`, and use the explain operation for plans; the same texts keep their answers under `Postgres`, `Mysql` and `Sqlite`.
- **The server command `data` exits with 2** when a statement that changes data needs confirmation and for a usage error (server commands answered 0 or 1 before): read 2 as "not run, repeat with `--confirm <token>`". `data saved update` takes `--expected-version` (`--version` stays an alias); every failure carries the REST `errorCode`.
- **A browse sorted by a masked column is refused** (`masked_column`), and a statement of a script that did not run is reported as not run, with an error on its result set.
- **Error messages never carry a secret:** `user:pass@` in URLs, `Password=` values and bearer tokens are replaced by `***` in every answer, audit note, relations note and 500 answer.
- **Reads are bounded** (see "Bounded reads" and the Redis README): the cap limits what the server reads. A request body over 1 MB is refused (413); the text of a query is logged at Debug only.
- **`parameterTypes`** sends numbers beyond 2^53 or with more than 15 digits as exact strings; a bad literal is `invalid_parameter`.
- **Plugin authors: binary compatibility is kept.** `DataExplorerParameterBinder.Bind(string, IReadOnlyDictionary<string, object?>?, SqlParameterStyle)` and the `DataExplorerMcpToolProvider(registry, executor)` constructor are kept as they were. Superseded and marked `[Obsolete]` (they still work): the `DataExplorerController(registry, executor, logger)` constructor (use the one that takes the workbench and the saved query host; the new one is the `[ActivatorUtilitiesConstructor]`) and `DataExplorerController.Execute(DataExplorerExecuteRequest, CancellationToken)` (`[NonAction]`; the route is served by `Execute(CancellationToken)`). New members of `IDataExplorerProvider` are default interface members, so no provider breaks.
- **Export only reads.** `/export` and `data_export` refuse a query that is not a read, as a JSON body.
- **MongoDB arguments are read by the shared relaxed reader.** The driver's other shell forms (`NumberInt(...)`, `BinData(...)`, `Timestamp(...)`, `UUID(...)`, `new Date(...)`, `/regex/` literals), identifiers, function calls and expressions are a parse error: write `ISODate("...")`, `ObjectId("...")`, `NumberLong(...)`, `NumberDecimal("...")` and `{ "$regex": "..." }`.
- **Redis allows one list of 81 commands** (48 reads and 33 writes, the same on the three servers; the list is in the Redis README): `SELECT` is refused (a source is one database), with the server-wide and script commands, 30 commands are new, and a command line is read as redis-cli reads it.
- **Write results** answer `columns: []`, `rows: []` and `affectedRows`; a `/execute` body that is malformed answers 400 `{ error }`; Redis scores come as `member` and `score`; Elasticsearch `_search` rows start with `_id`, `_index`, `_score`.
- **The row cap applies to every API and MCP result** (1000 when a source sets no `MaxRows`); trusted plugin calls (the reports plugin) are not capped when the source sets none (MongoDB keeps 1000 for every caller), and a `MaxRows` of the source or of the run still cuts them.
- **A query text may have at most 100,000 characters**, and the masked-column checks are stricter (alias lists and `*` inside subqueries are refused on a masked source).
- **New permission `data:manage`** (shared saved queries, roles and grants of `/access`): the administrators group has it through `*`; add it to a group that lists permissions by name.
- **Needs PostgreSQL 12 or newer** for the catalog queries.
- **Run the data explorer's account with the least rights it needs:** the checks are a filter over query text (see "What these checks cannot stop").

- **The saved queries database store is a new package,** `Qodalis.Server.Plugin.DataExplorer.EfCore`; `savedQueries = database` makes the server refuse to start without it.

## Console extensions

A plugin can add its own pages to the Qodalis Console. It serves an ES module (built with
`@qodalis/console-kit`, so it looks like the Console) and registers it; the Console lists the
page in its navigation for users holding `Permission`, loads the module when the page is opened and mounts it.
Contract: [the Console repo's `docs/extensions.md`](https://github.com/qodalis-solutions/qodalis-console/blob/develop/docs/extensions.md).

```csharp
builder.Services.AddControllers().AddQd(cli => cli
    .AddAdmin()
    .AddConsoleExtension(new QdConsoleExtension
    {
        Id = "billing",                          // /qd/admin/x/billing
        Title = "Billing",
        Titles = new Dictionary<string, string> { ["de"] = "Abrechnung" },
        Icon = "💳",
        Group = "data",                          // overview, operations, data, insights, access, system; account: the account menu
        Permission = "billing:read",
        Entry = "/billing/admin/extension.js",   // served by your plugin, same origin
        Styles = ["/billing/admin/extension.css"],
    }));
```

The admin plugin lists them at `GET /api/v1/qd/console/extensions` (behind the Console's sign-in). Every
page is listed whatever the caller's permissions; the Console hides what the user may not see and the plugin's
own API enforces access. Invalid entries fail startup (`invalid Console extension: <reason>`,
`Console extension already registered: <id>`).

Two optional fields: `Widgets` (`["overview"]`: the module's cards on the Console's Overview; `["palette"]`: entries
in its command palette) and `Search` (`"/?q="`: the palette offers "Search <title> for …" and opens the page with the
text).

### Console modules

The Console's plugin pages are modules (`@qodalis/console-module-<id>`, built in the Console repo's
`modules/`), each embedded in the package that owns its API and registered with `AddConsoleModule`:

| Page | Package | Registered by | Served at |
|---|---|---|---|
| Jobs (Overview cards, palette) | `Qodalis.Server.Plugin.Jobs` | `AddJob` / `ConfigureJobs` | `/qd/modules/jobs` |
| Audit | `Qodalis.Server.Plugin.Audit` | `AddAudit` (also through `AddUsers`) | `/qd/modules/audit` |
| Users (users, groups, sessions) | `Qodalis.Server.Plugin.Users` | `AddUsers` | `/qd/modules/users` |
| Account (account menu; the users build) | `Qodalis.Server.Plugin.Users` | `AddUsers` | `/qd/modules/account` |
| API tokens | `Qodalis.Server.Plugin.Users` | `AddUsers` | `/qd/modules/tokens` |
| Filesystem | `Qodalis.Server` | `AddFileSystem` | `/qd/modules/filesystem` |
| Data explorer | `Qodalis.Server` | `AddDataExplorerProvider` | `/qd/modules/data-explorer` |
| Databases (Overview cards) | `Qodalis.Server.Plugin.Databases` | `AddDatabases` | `/qd/databases` |
| Docker (Overview card) | `Qodalis.Server.Plugin.Docker` | `AddDocker` (also its plugin entry) | `/qd/modules/docker` |
| Weather (Overview card) | `Qodalis.Server.Plugin.Weather` | `AddWeather` (also its plugin entry) | `/qd/modules/weather` |

The files are served outside the API (no token; the page's API enforces access) with `Cache-Control: no-cache`, and
the extension's URLs carry their hash, so a new build loads at once. A package built without the module simply has
no page. `cli.ConfigureConsoleModule(id, fileProvider)` serves another build, and `null` leaves the page out. A page
built from another module's build (`QdConsoleModule.Build`, e.g. Account from `users`) follows that module's
override unless it has its own.

The extension group `account` lists a page in the Console's account menu (the signed-in user's menu) instead of the
sidebar.

A plugin of your own does the same: `cli.AddConsoleModule(new QdConsoleModule { Id, Title, … }, typeof(MyPlugin).Assembly)`
with the build under `wwwroot/<id>` (`<QdConsoleModule Include="<id>" />` and `build/Qd.ConsoleModules.targets`
copy and embed it here), or `AddConsoleModule(module, fileProvider)`.
The build takes each page from the sibling Console repo (`qodalis-console/modules/<id>/dist`), else the npm package at the repository root (`@qodalis/console-module-<id>`).

### The Qodalis Console's names

The admin UI is the **Qodalis Console**. Its routes are `/api/v1/qd/console/...`, its permission `console:install`, its
event `console:extensions-changed`, its config provider `console-plugins` (data folder `<data dir>/console-plugins/`),
its terminal command `admin console ...` and its packages `@qodalis/console-module-<id>`. The old "dashboard" names
(routes, `Add*Dashboard*` methods, `dashboard:install`, `admin dashboard`, `dashboard-plugins`,
`@qodalis/cli-dashboard-module-<id>`) were removed in 3.1.0.

## Environment variables

The one table: every `QD_*` variable of the server, its plugins and the demo.

| Variable | Default | Description |
|---|---|---|
| `QD_ALLOWED_ORIGINS` | none | Comma-separated origins allowed for CORS and WebSockets (the demo) |
| `QD_ALLOWED_HOSTS` | none | Comma-separated host names (`app.example.com`, `*.example.com`, `*` for every name; option `AllowedHosts`) a server **without sign-in** answers besides `localhost`, `*.localhost` and IP addresses; any other domain `Host` gets 403 `host_not_allowed` on HTTP and socket upgrades (DNS rebinding makes any page "same origin" with a server it reaches by its own name). The host of an allowed origin counts too. A server with sign-in is not affected |
| `QD_SHELL_TOKEN` | none | Enables the remote shell in token mode |
| `QD_INSTANCE_ID` | a UUID made at start | This copy's id (option `InstanceId`); in `GET /status` and the v2 events `hello`; never in an event |
| `QD_EVENTS_TRANSPORT` | the mounted transport plugin, else `memory` | `memory`, `database` or `rabbitmq`: `memory` ignores transport plugins, the others fail the start when their plugin is not mounted |
| `QD_EVENT_STATS` | on | `0` turns off the event numbers (counters per type and per subscriber, the sampler's history; option `EventStats = false`): `GET /events/stats` and its routes then answer `{ "enabled": false }` |
| `QD_DEPLOYMENT_ID` | `default` | This deployment's id (option `DeploymentId`; letters, digits, `-` and `_`, at most 32): part of `cache-redis`'s key prefix (`qd:cache:<id>:`), of the `IDistributedCache` store's keys and of `events-rabbitmq`'s exchange (`qd.events.<id>`). **Every deployment that shares a Redis or a broker with another needs its own** |
| `QD_RABBITMQ_URL` | none | Broker url of the `events-rabbitmq` plugin (setting `url`) |
| `QD_EVENTS_SECRET` | none | Signing secret of the `events-rabbitmq` plugin, at least 32 characters, the same on every copy (setting `secret`) |
| `QD_CACHE_BACKEND` | the mounted store plugin, else `memory` | `memory`, `redis`, `hybrid` or `distributed`: `memory` ignores store plugins; the others fail the start without their plugin and set its mode |
| `QD_CACHE_MAX_ENTRIES` / `QD_CACHE_MAX_BYTES` | 10,000 / 64 MB | Bounds of the memory store (least recently used out first) |
| `QD_CACHE_DEFAULT_TTL` | 300 | Seconds an entry lives when the caller gives no `Ttl` |
| `QD_CACHE_REDIS_URL` | none | Redis url of the `cache-redis` plugin (setting `url`) |
| `QD_DATA_DIR` | `./qd-data` | The server's data directory: runtime-installed server plugins, Console plugins, plugin data and settings. Must be writable |
| `QD_APP_VERSION` / `QD_APP_BUILT_AT` | none | The version and the build time (ISO 8601) of the application the server runs in, shown by the health and status routes |
| `QD_ADMIN_USERNAME` / `QD_ADMIN_PASSWORD` | `admin` / generated | Credentials of the standalone admin plugin (without the users plugin) |
| `QD_ADMIN_JWT_SECRET` | random per start | Signing secret of the admin plugin's tokens |
| `QD_FLOW_SECRET_<NAME>` | none | The value of the secret `NAME` for flows and jobs (`secrets.NAME`) |
| `QD_IDENTITY_PUBLIC_URL` / `QD_IDENTITY_SECRET` / `QD_IDENTITY_RETURN_ORIGINS` | none | The identity plugin: the server's public address (for provider callbacks), the secret that signs its state, and the origins a sign-in may return to |
| `QD_DOCKER_ENDPOINT` | none | Demo: the Docker endpoint the Docker plugin uses; also `QD_DOCKER_COMPOSE_ROOTS` and `QD_DOCKER_ALLOW_UNPROTECTED` (`true`) |
| `QD_GITHUB_CLIENT_ID` / `QD_GITHUB_CLIENT_SECRET` | none | Demo: a GitHub OAuth app that turns on "Continue with GitHub" (`QD_IDENTITY_SIGNUP=true` lets a new person sign up) |
| `QD_DEMO_DB` / `QD_DEMO_CONFIG` | a file in the temp folder | Demo: the SQLite file (flows, jobs, events, outbox) and the JSON file of the settings |
| `QD_DEMO_EVENTS` | `memory` | Demo: `database` runs the events over the demo database, `rabbitmq` over RabbitMQ (with `QD_RABBITMQ_URL` and `QD_EVENTS_SECRET`) |
| `QD_DEMO_EVENTS_DB` | `sqlite` | Demo: `postgres` keeps the database transport's tables in the PostgreSQL database of `QD_DEMO_POSTGRES` |
| `QD_DEMO_POSTGRES` / `QD_DEMO_REDIS_URL` / `QD_DEMO_CHROMIUM` / `QD_DEMO_CONSOLE_DIST` | none | Demo: a PostgreSQL connection string, a Redis url for the demo's settings, the path of a Chromium for the PDF reports, a local Console build |
| `QD_TEST_POSTGRES` / `QD_TEST_RABBITMQ` / `QD_TEST_REDIS` | none | Tests only: a PostgreSQL connection string, a broker url, a Redis (`localhost:6379`); `QD_TEST_RABBITMQ_CONTAINER` (the broker's docker container) enables the reconnect test. The tests that need them skip without them |
| `QD_SHELL_ID` | set by the server | Marker in the environment of every remote shell, used to collect processes that escaped it on cleanup; not a setting |

## Docker

```bash
docker run -p 8046:8046 ghcr.io/qodalis-solutions/server-dotnet
```

The image runs the bundled host (`src/Qodalis.Server.Demo`) on port 8046. `./docker-run.sh` builds and starts the demo server instead (`docker compose`, port 8046). Set `QD_SHELL_TOKEN` to enable the bundled host's shell in token mode; without it the shell stays locked.

## Versioning

Every package in this repository (`Qodalis.Server`, `Qodalis.Server.Abstractions` and every `Qodalis.Server.Plugin.*`) has the same version, and so do the Node and Python servers' packages: `3.6.1` today. A release bumps all of them together, even packages that did not change, so one version number describes a whole server release. Use the same version for every `Qodalis.Server*` package you reference.

## Development

```bash
dotnet build src/Qodalis.Server.sln                                   # build everything
dotnet test tests/Qodalis.Server.Tests/Qodalis.Server.Tests.csproj        # xUnit tests
dotnet run --project src/Qodalis.Server.Demo/Qodalis.Server.Demo.csproj  # bundled host with Swagger UI
cd demo && dotnet run                                              # demo server on http://localhost:8046
# a local Console build: QD_DEMO_CONSOLE_DIST=<Console>/dist QD_DEMO_FLOWS_CONSOLE=<Console>/modules/flows/dist QD_DEMO_JOBS_CONSOLE=<Console>/modules/jobs/dist (each optional)
```

**Heavy tests.** A test whose purpose is scale or timing (inputs of hundreds of thousands of characters, tens of thousands of keys or events, performance bounds) carries `[Trait("Category", "Heavy")]` and stays out of Build & Test; each has a small twin in the normal run. Run them with `dotnet test tests/Qodalis.Server.Tests/Qodalis.Server.Tests.csproj --filter "Category=Heavy"` (the normal run is `--filter "Category!=Heavy"`), or by hand in GitHub Actions (Heavy tests, `workflow_dispatch`), and always before a release.

**Test shards.** Build & Test runs four jobs; `QD_TEST_SHARD=2/4` makes a run execute only the second quarter of the test classes (`TestSharding`, balanced by the seconds in `tests/Qodalis.Server.Tests/shard-weights.json`; a class it does not list weighs 0.14 s a test, and a new class joins a shard by itself). `QD_TEST_SHARD_PLAN=<file>` writes the plan of all shards as JSON and runs nothing.

The data explorer policy tests that assert on wall-clock growth (`DataExplorerPolicyTimingTests`) run by default and are skipped when the environment variable `CI` is set, because a shared runner cannot time them reliably; set `DX_TIMING=1` to run them there. The same inputs still run to completion on CI, with a 60 s hang guard.

| Path | Contents |
|---|---|
| `src/Qodalis.Server.Abstractions` | Interfaces for plugin authors |
| `src/Qodalis.Server` | ASP.NET Core integration: controllers, `QdBuilder`, services, MCP, security |
| `src/Qodalis.Server.Demo` | Bundled host (the built-in `http` command and the weather module) |
| `plugins/` | Plugin packages |
| `demo/` | Demo server: its example commands as the `demo` module (`echo`, `status`, `time`, `hello`, `math`, `system`, `hash`, `base64`), jobs, the example flows (`demo/flows/*.flow.yaml`) and example jobs (`demo/Jobs/*.job.yaml`) as read-only files, and the demo people of their tasks: `ann` (group `finance`) and `bob` (group `it`), password `demo`, next to `root`/`root` |
| `tests/Qodalis.Server.Tests` | xUnit tests |

Work on `feature/*` branches and open pull requests into `develop`. Pushes to `main` publish the NuGet packages and the Docker image.

## License

[MIT](LICENSE)
