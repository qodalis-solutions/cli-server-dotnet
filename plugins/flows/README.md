# Qodalis.Cli.Plugin.Flows

Flows for the Qodalis CLI server: automations built from a trigger, steps and branches.

See the flows contract in the web-cli repository (`docs/superpowers/specs/2026-12-24-flows-and-events-design.md`).

## What exists now

- **Model, expressions, validation:** `FlowModel` (canonical form), `FlowExpression` (the expression and template language), `FlowValidator`, `FlowConfigCheck`.
- **Stores:** `IFlowsStore` with `InMemoryFlowsStore`; `Qodalis.Cli.Plugin.Flows.EfCore` for a database.
- **Service:** `FlowsService` (flows, drafts, versions, publish, enable, manual runs, runs, cancel, retry, prune) with permissions, audit and `flow:*` events.
- **Engine and worker:** `FlowEngine` and the hosted `FlowWorker` (claim and lease, checkpoints, retries, timeouts, waits, secrets).
- **Triggers:** manual, event and schedule (`FlowTriggers`; schedules need the jobs plugin).
- **Steps:** `control.*` and `action.*` (command, HTTP, publish event, notify).
- **Steps from plugins:** a plugin shares step types, without referencing this package, by registering an `IFlowStepProvider` in DI
  (`services.AddSingleton<IFlowStepProvider, MySteps>()`). Types are named `<pluginId>.<name>` (the id `^[a-z][a-z0-9-]{0,39}$`, the name
  `^[a-z][a-zA-Z0-9_]{0,39}$`; `trigger`, `control` and `action` are reserved). They are collected when the host starts (a wrong name stops it, naming
  the plugin) and again on `server:plugins-changed` (wrong names are logged and left out). A plugin that is gone, or a type it no longer shares, stays
  listed as unavailable ("the plugin <id> is not installed"): flows that use it still read, they cannot be published, and a run in flight fails the step
  with `step_unavailable`. The messaging plugin shares `messaging.send` (needs `messaging:send`) and the jobs plugin `jobs.trigger` (needs `jobs:manage`).

- **YAML (section 8 of the contract):** `Qodalis.Cli.Plugin.Flows.Yaml`. `FlowYamlReader.Read(text, registry, context)` gives `{ Flows, Errors }`
  with line and column (YamlDotNet's parser supplies the events and their marks; plain scalars, the refusals of anchors, aliases, tags, merge keys and
  duplicate keys, and the placing of validation issues are the plugin's own code); `FlowYamlWriter.Write(flows, registry)` is the plugin's own writer, so the
  bytes equal those of the Node and Python servers; `FlowYamlSchema.Get(registry)` is the JSON Schema of a document, rebuilt when the registry's
  `Signature()` changes. The 111 read and 53 write cases of the shared vectors run as tests. No route, command or tool uses them yet.

## Registering it

```csharp
cli.AddFlows(f => f
    .SetSecrets(new Dictionary<string, string> { ["API_KEY"] = "..." })   // secrets.API_KEY in flows (a function works too)
    .AddStep(myStep));                                                    // a step type of the host: demo.roll_dice
// or, as a plugin entry with settings in the Console: cli.AddPlugin<FlowsPluginEntry>();
// a database: cli.AddFlowsEfCore(o => o.UseSqlite("Data Source=flows.db"));   (Qodalis.Cli.Plugin.Flows.EfCore)
```

Without a database the flows are kept in memory and "Needs attention" says so. Step types of other plugins (`IFlowStepProvider`) reach flows however the plugin
was added and in either order.

### Options (`CliFlowsBuilder`)

| Option | Meaning |
|---|---|
| `MaxRunSeconds` | A run older than this ends `timed_out` (default 86400) |
| `RunRetentionDays` | Finished runs older than this are deleted once a day (default 30) |
| `WorkerIntervalMs` | How often an instance looks for runs to advance (default 2000) |
| `MaxParallelRuns` | Runs one instance advances at a time (default 10) |
| `HttpAllowedHosts` | Hosts `action.http` may call (empty: any public host; entries may start with `*.`) |
| `SetSettings(() => FlowsRuntimeSettings)` | The five values above read live (what the plugin entry passes) |
| `UseMemory()`, `UseStore(store)`, `UseStore<T>()` | The store (default memory; `AddFlowsEfCore` sets a database one, in either order) |
| `AddStep(step, plugin = "host")` | A step type of the host (`<prefix>.<name>`, not `trigger.`, `control.` or `action.`) |
| `SetSecrets(map)` / `SetSecrets(func)` | `secrets.NAME`, asked first (then `QCLI_FLOW_SECRET_<NAME>`, then an `IFlowSecretService`) |
| `SetAudit(func)`, `SetTimeProvider(time)`, `SetHttpAction(deps)` | Audit sink, clock, the HTTP client of `action.http` |
| `SetConsolePage(false)` | Leaves the Console page out |
| `Background(false)` | No worker, triggers or daily prune (tests and tooling) |

### Plugin settings (`FlowsPluginEntry`, applied without a restart)

`httpAllowedHosts` (list), `maxRunSeconds` (1 to 31536000, 86400), `runRetentionDays` (1 to 3650, 30), `workerIntervalMs` (200 to 60000, 2000), `maxParallelRuns` (1 to 100, 10).

## API (`/api/v1/qcli/flows`)

The gate is `flows:read`; the service checks the permission of each action. Lists take `page` (from 1) and `size` (1 to 100, default 20) and answer `{ items, total }`.
Errors are `{ error, message, field? }` (403: `{ error: "forbidden", message, permission }`).

| Route | Permission | Answer |
|---|---|---|
| `GET /` (`q`, `enabled`, `origin`) | `flows:read` | `{ items, total }` |
| `POST /` `{ name, title?, description?, definition? }` | `flows:edit` | 201 the flow |
| `GET /{id}` (id or name) | `flows:read` | the flow with `definition`, `draftRevision`, `issues` |
| `PUT /{id}` `{ title?, description?, definition?, expectedRevision }` | `flows:edit` | the flow; 409 `conflict` |
| `DELETE /{id}` (`?force=true`) | `flows:edit` | 204; 409 `has_active_runs` |
| `POST /{id}/duplicate` `{ name, title? }` | `flows:edit` | 201 the copy |
| `POST /{id}/validate` `{ definition? }` | `flows:read` | `{ valid, issues }` |
| `POST /{id}/publish` `{ note? }` | `flows:publish` | `{ version }` |
| `POST /{id}/enable`, `POST /{id}/disable` | `flows:publish` | the flow row |
| `GET /{id}/versions`, `GET /{id}/versions/{n}` | `flows:read` | paged rows, the version with its definition |
| `POST /{id}/versions/{n}/restore` | `flows:edit` | the flow (the version is the new draft) |
| `POST /{id}/run` `{ input?, version?: number \| "draft" }` | `flows:run` (`draft` also `flows:edit`) | 202 `{ runId }` |
| `GET /runs` (`flow`, `status`, `from`, `to`) | `flows:read` | `{ items, total }`, newest first |
| `GET /runs/{id}`, `GET /runs/{id}/steps` | `flows:read` | the run with its `definition`; paged step rows |
| `POST /runs/{id}/cancel`, `POST /runs/{id}/retry` | `flows:run` | `{ runId, cancelRequested }`, `{ runId }` |
| `GET /steps` | `flows:read` | the step catalog, with an `ETag` (304 to `If-None-Match`) |
| `GET /schema` | `flows:read` | the JSON Schema of a flow as YAML for the step types available now, with an `ETag` from the registry signature (304 to `If-None-Match`) |
| `POST /yaml/check` `{ yaml, defaults?: { name?, title? } }` | `flows:read` | `{ flows, errors }` (each error `line`, `column`, `code`, `message`); writes nothing |
| `POST /yaml` `{ ids: [id or name] }` or `{ name?, title?, description?, enabled?, definition }` | `flows:read` | `{ yaml }` |
| `POST /import` `{ yaml, overwrite? }` | `flows:edit` (`flows:publish` for a flow with `enabled: true`) | `{ flows: [{ id, name, created }] }`; all or none |

The three YAML routes take at most 256 KB (413 `too_large`). Import: any problem of the text is 400 `invalid_yaml` with `errors` and nothing is imported; a
taken name (also twice in one text) is 409 `name_taken`; `overwrite: true` replaces the draft of an existing flow of the Console (a new draft revision) and a
flow of a file or of code is 409 `code_flow`; flows are drafts and disabled, `enabled: true` publishes and enables them and the importer must hold every
permission the flow lists (403 `permission_escalation`, nothing imported). Audit entry `flows.import` per flow, and the `flow:created` / `flow:updated` events.

Prune (`flows:admin`) is `FlowsService.PruneRunsAsync` and the job `flows:prune-runs`; it has no route.

## Commands (`flows`)

They run as the calling principal (a server without sign-in: the system) through `FlowsService`, so the API's permissions and audit apply; a refused or failed
command is one `Error:` line and exit code 1. Every subcommand takes `--json` (the service's answer). The bare `flows` and `flows runs` are the lists.

| Command | Permission | Notes |
|---|---|---|
| `flows list [--q <text>] [--enabled true\|false] [--skip n --take n]` | `flows:read` | table: name, title, state, version (`*`: the draft has changes), trigger, last run |
| `flows show <name>` | `flows:read` | state, trigger, steps and the problems of the draft |
| `flows show <name> --yaml` | `flows:read` | the flow as YAML |
| `flows validate <name>` | `flows:read` | exit code 1 when the draft has errors |
| `flows check --definition <yaml>` | `flows:read` | `line:column code message` per problem, exit code 1 when there are any; saves nothing |
| `flows export <name>` | `flows:read` | the flow as YAML (`--json`: `{ yaml }`) |
| `flows import --definition <yaml> [--overwrite]` | `flows:edit` | drafts, all or none; problems print as `line:column code message` and exit code 1 |
| `flows steps` | `flows:read` | the step catalog |
| `flows publish <name> [--note <text>]` | `flows:publish` | |
| `flows enable <name>`, `flows disable <name>` | `flows:publish` | |
| `flows duplicate <name> --as <new-name>` | `flows:edit` | copies the draft |
| `flows delete <name> --yes [--force]` | `flows:edit` | `--force` cancels active runs |
| `flows run <name> [--input <json>] [--draft] [--wait]` | `flows:run` | `--wait` prints the final status; exit code 0 only for `completed` |
| `flows runs [list] [--flow <name>] [--status <list>] [--skip n --take n]` | `flows:read` | newest first |
| `flows runs show <id>` | `flows:read` | the run with its steps |
| `flows runs cancel <id>`, `flows runs retry <id>` | `flows:run` | |
| `flows runs prune --older <30d\|12h\|90m> --yes` | `flows:admin` | finished runs only; at least 1m |

## MCP tools

Registered with `AddFlows()` and listed when MCP is on, by the caller's permissions (every call goes through `FlowsService` as the caller). There is no delete tool.

| Tool | Permission | |
|---|---|---|
| `flows_list`, `flows_get`, `flows_steps`, `flows_schema`, `flows_check_yaml`, `flows_export`, `flows_validate`, `flows_runs`, `flows_run_get` | `flows:read` | read-only hint |
| `flows_save_draft` (creates, or saves the draft with `expectedRevision`; `yaml` instead of `definition`) | `flows:edit` | |
| `flows_import` (`yaml`, `overwrite`) | `flows:edit` | |
| `flows_publish`, `flows_set_enabled` | `flows:publish` | |
| `flows_run` (`input`, `draft`, `wait`: up to 60 s), `flows_run_retry`, `flows_run_cancel` | `flows:run` | a draft run also needs `flows:edit` |

A failed call is `isError: true` with the API's body (`{ error, message, ... }`) as structured content.

## Console

The page `flows` (group `operations`, order 20, titles in 11 languages, widgets `overview` and `palette`, search `/?q=`) is served from the package when it carries
the build of `@qodalis/console-module-flows` under `wwwroot/flows`. That module is not published yet, so the package has no `QcliConsoleModule` and the page is
left out until it does.

## Still missing

Definition sources (`/sources`: code, files, directory,
packages) and custom actions.
