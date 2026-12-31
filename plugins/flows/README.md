# Qodalis.Server.Plugin.Flows

Flows for the Qodalis CLI server: automations built from a trigger, steps and branches.

See the flows contract in the web-cli repository (`docs/superpowers/specs/2026-12-24-flows-and-events-design.md`).

## What is in this package

- **Model, expressions, validation:** `FlowModel` (canonical form, durations, reserved names), `FlowExpression` (the expression and template language, shared in `Qodalis.Server.Abstractions`: no reflection, no culture), `FlowValidator` and `FlowConfigCheck` (the 90 validation vectors of the contract run as tests).
- **Stores:** `IFlowsStore` with `InMemoryFlowsStore`, and `Qodalis.Server.Plugin.Flows.EfCore` for a database (SQLite, PostgreSQL, MySQL, SQL Server; EF Core migrations `1` to `7`, see [its README](../flows-efcore)).
- **Service:** `FlowsService`: flows, drafts with revisions, versions, publish, enable, restore, manual runs, runs, cancel, retry, prune, signals, with permissions, audit (`flows.create|update|delete|publish|enable|disable|restore|run|run.cancel|run.retry|runs.prune|import|source.reload|task.*|action.*`, `flows.trigger.refused`) and the `flow:*` events (`flow:created|updated|deleted|published|enabled|disabled`, `flow:run-started|waiting|completed|failed|cancelled`, `flow:task-*`, `flow:action-*`, `flow:source-error`; source `flows`).
- **Engine and worker:** `FlowEngine` and the hosted `FlowWorker`: claim and lease (60 s, renewed every 20 s), checkpoints, at-least-once steps with an idempotency key, retries, timeouts, waits, run limits, secrets, cancelling a running step. Time goes only through an injected `TimeProvider`.
- **Triggers:** manual (with parameters), event, schedule (needs the jobs plugin) and webhook (`FlowTriggers`, `FlowWebhooks`).
- **Built-in steps and blocks:** `control.*` (set, if, switch, end, fail, wait, assert/`check`, `loop`, `wait_for_event`, `subflow`/`run_flow`) and `action.*` (command, HTTP, publish event, notify, `log`), `human.task` (`task`) for people, and custom actions (`custom.<name>`).
- **Steps from plugins:** `messaging.send`, `jobs.trigger`, `reports.generate`, `databases.query`, `filesystem.read|write`, `docker.container`, `users.notify`; any plugin can share its own through an `IFlowStepProvider`.
- **Parameters, people, outcomes:** `params` on the manual trigger, tasks with actors, runners, lanes and outcomes, the task API.
- **YAML:** reader, writer, JSON Schema, check, import and export (`Qodalis.Server.Plugin.Flows.Yaml`; the 111 read and 53 write cases of the shared vectors run as tests).
- **Definition sources:** flows from code, files, a directory, a package folder and your own source, read-only in the Console, reloaded on change.
- **API, commands, MCP tools, Console page:** below; settings and builder options below; the demo server (`demo/`) loads the eleven example flows.

Steps from plugins in detail: a plugin shares step types, without referencing this package, by registering an `IFlowStepProvider` in DI
(`services.AddSingleton<IFlowStepProvider, MySteps>()`). Types are named `<pluginId>.<name>` (the id `^[a-z][a-z0-9-]{0,39}$`, the name
`^[a-z][a-zA-Z0-9_]{0,39}$`; `trigger`, `control` and `action` are reserved). They are collected when the host starts (a wrong name stops it, naming
the plugin) and again on `server:plugins-changed` (wrong names are logged and left out). A plugin that is gone, or a type it no longer shares, stays
listed as unavailable ("the plugin <id> is not installed"): flows that use it still read, they cannot be published, and a run in flight fails the step
with `step_unavailable`.

YAML in detail: `FlowYamlReader.Read(text, registry, context)` gives `{ Flows, Errors }` with line and column (the shared core in `Qodalis.Server.Abstractions`,
`Qodalis.Server.Definitions`, uses YamlDotNet's parser for the events and their marks; plain scalars, the refusals of anchors, aliases, tags, merge keys and
duplicate keys, and the placing of validation issues are the plugin's own code); `FlowYamlWriter.Write(flows, registry)` is the plugin's own writer, so the
bytes equal those of the Node and Python servers; `FlowYamlSchema.Get(registry)` is the JSON Schema of a document, rebuilt when the registry's
`Signature()` changes. The routes, commands and tools that use them are below.

## Registering it

```csharp
qd.AddFlows(f => f
    .SetSecrets(new Dictionary<string, string> { ["API_KEY"] = "..." })   // secrets.API_KEY in flows (a function works too)
    .AddStep(myStep));                                                    // a step type of the host: demo.roll_dice
// or, as a plugin entry with settings in the Console: qd.AddPlugin<FlowsPluginEntry>();
// a database: qd.AddFlowsEfCore(o => o.UseSqlite("Data Source=flows.db"));   (Qodalis.Server.Plugin.Flows.EfCore)
```

Without a database the flows are kept in memory and "Needs attention" says so. Step types of other plugins (`IFlowStepProvider`) reach flows however the plugin
was added and in either order.

### Options (`QdFlowsBuilder`)

| Option | Meaning |
|---|---|
| `MaxRunSeconds` | A run that was active (since it started or was last resumed after a wait; waiting does not use it up) for longer than this ends `timed_out` (default 86400) |
| `MaxRunDays` | A run older than this, waits included, ends `timed_out`; a `wait` longer than this (and a task `due` or event wait) is an issue at publish (default 30, at most 365) |
| `MaxRunSteps` | The steps one run may enter (each pass of a loop counts); a run over it fails with `step_limit` (default 10000, at most 100000) |
| `RunRetentionDays` | Finished runs older than this are deleted once a day (default 30) |
| `WorkerIntervalMs` | How often an instance looks for runs to advance (default 2000) |
| `MaxParallelRuns` | Runs one instance advances at a time (default 10) |
| `HttpAllowedHosts` | Hosts `action.http` may call (empty: any public host; entries may start with `*.`) |
| `SetSettings(() => FlowsRuntimeSettings)` | The five values above read live (what the plugin entry passes) |
| `UseMemory()`, `UseStore(store)`, `UseStore<T>()` | The store (default memory; `AddFlowsEfCore` sets a database one, in either order) |
| `AddStep(step, plugin = "host")` | A step type of the host (`<prefix>.<name>`, not `trigger.`, `control.` or `action.`) |
| `SetSecrets(map)` / `SetSecrets(func)` | `secrets.NAME`, asked first (then `QD_FLOW_SECRET_<NAME>`, then an `IFlowSecretService`) |
| `SetAudit(func)`, `SetTimeProvider(time)`, `SetHttpAction(deps)` | Audit sink, clock, the HTTP client of `action.http` |
| `SetConsolePage(false)` | Leaves the Console page out |
| `Background(false)` | No worker, triggers or daily prune (tests and tooling) |
| `AddFlow(yaml)` / `AddFlow(JsonNode)` | A flow in code (source `code`, read-only in the Console); the YAML text may hold several documents separated by `---` |
| `AddDefinitionFile(path)` / `AddDefinitionFiles(patterns)` | Flow files by path or glob (`*`, `**`), relative to `FlowFilesOptions.BaseDir` (default: the content root); watched |
| `AddDefinitionDirectory(dir)` | Every flow file of a directory (`Recursive` for its sub-directories); watched |
| `AddPackageFlows(dir)` | The `flows/` folder of a package directory (the directory itself when it has none); source id `embedded.<name>` |
| `AddEmbeddedFlows(assembly, prefix?)` | Flow resources of an assembly (`.flow.yaml`, `.flow.yml`, `.flow.json`) |
| `AddDefinitionSource(source)` | Your own `IDefinitionSource<FlowSourceItem>` (ids `code` and `ui` are reserved) |
| `SetStateDir(dir)`, `SetSourceDebounce(time)`, `SetSettingsSources(settings)` | Where `seeded.json` lives, the file debounce (500 ms), the sources of the plugin settings |

### Plugin settings (`FlowsPluginEntry`, applied without a restart)

`definitionFiles` (list of paths or globs relative to the server data directory), `definitionDirectory` (a directory, relative to the data directory), `definitionMode`
(`code` or `seed`, for both), `httpAllowedHosts` (list), `cacheNamespaces` (list: cache namespaces besides `flows.steps` that a `cache.invalidate` step may name, empty by default), `maxRunSeconds` (1 to 31536000, 86400), `maxRunDays` (1 to 365, 30), `maxRunSteps` (10 to 100000, 10000), `runRetentionDays` (1 to 3650, 30), `workerIntervalMs` (200 to 60000, 2000), `maxParallelRuns` (1 to 100, 10).

### Signals, run errors, run limits and cancelling

- **Signal primitive.** A step answers `FlowStepResult.WaitForSignal(until?, note?)`: the run is `waiting` (no deadline without `until`) and its step row `waiting`. `FlowsService.SignalAsync(runId, nodeId, visit, new FlowSignalResult(port, output, vars, error))` stores the result in the token (`IFlowsStore.SignalRunAsync`, once, only for that node and visit) and makes the run due at once; the node then completes by the result's port with its output (a result with `Error` fails the step, so `on_error` decides). If `until` passes first the node completes by the port `timeout` with `{ timedOut: true }`. `FlowStepContext.Visit` is the visit to address. A signal that arrives before its step is parked (a task answered, a child run finished or an event received while the step still executes) is kept: `IFlowsStore.SignalRunAsync` answers `FlowSignalOutcome.Delivered`, `Recorded` (kept with the run, one per node and visit) or `NotWaiting`, the checkpoint that parks the run takes the kept signal in the same write and makes the run due at once, and `SignalAsync` is true for the first two. Kept signals go with the write that ends the run; no producer retries. It is a service method for plugins and tasks, not an API route.
- **`run.error`.** After a failure that is routed to an error branch or continued past, expressions read `run.error` as `{ step, code, message }`; it stays after a later success and is not set when the failure ends the run (the run's own `error` has it).
- **Steps closed with their run.** A run that ends while a step waits closes that row: `cancelled` for a cancelled run, `timed_out` (with the run's error `code` and `message`) for a run limit.
- **Cancel of a running step.** While a step that is not inline executes, the worker looks for a cancel request every 2 seconds (on the injected `TimeProvider`), cancels that step's `CancellationToken` and discards whatever it returns; the step row and the run end `cancelled`. A step that ignores its token is left to finish.
- **One list of reserved flow names** (`FlowModel.ReservedFlowNames`: `steps`, `runs`, `schema`, `yaml`, `import`, `sources`, `actions`, `tasks`, `hooks`, `validate`) serves the service and the YAML reader; a validation issue found by two checks is reported once.

## API (`/api/v1/qd/flows`)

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
| `GET /stats` (`range`: `1h`, `24h`, `7d`) | `flows:read` | the overview of the flows (below) |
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

| Route | Permission | |
|---|---|---|
| `GET /sources` | `flows:admin` | `[{ id, title, kind, mode, flows, lastLoadedAt?, error?, reloadable }]` |
| `POST /sources/{id}/reload` | `flows:admin` | the row after the reload; 404 unknown, 409 `not_reloadable` (`code`), 422 `source_error` with `source` (the previous flows stay) |

Prune (`flows:admin`) is `FlowsService.PruneRunsAsync` and the job `flows:prune-runs`; it has no route.

## Overview: `GET /stats`

`GET /api/v1/qd/flows/stats?range=1h|24h|7d` (`flows:read`; 24h by default, anything else, or a repeated `range`, is 400 `invalid_field` on `range`; the permission is checked first) answers whether the flows are healthy, computed from the stored runs (the same on every copy and after a restart, no sampler). On a server the answer of each range is kept in the server's cache for 10 seconds (`flows:stats:<range>`, tag `flows:stats`, shown on `GET /cache/stats` under `flows`), so every viewer and copy shares one computation and `to` and the buckets are those of the kept one:

| Field | Meaning |
|---|---|
| `range`, `from`, `to`, `bucketSeconds` | `to` is the next bucket boundary after now (UTC), `from` is `to` minus the range; buckets are 60 s for `1h` and 3,600 s for `24h` and `7d` |
| `flows` | `total` and `enabled` flows |
| `now` | runs `running`, `waiting` and `queued` at this moment (not limited by the range) and `waitingSince`, the oldest time a waiting run has waited since (`null` when none waits) |
| `runs` | runs **created** in `[from, to)` by their status now: `completed`, `failed`, `timedOut`, `cancelled`, `active` (queued, running, waiting) and `total` (their sum); debug runs count |
| `durationMs` | `avg` (whole number, half up), `p95` (nearest rank) and `max` of `completedAt - startedAt` over the finished runs of the range that have both, the 5,000 most recently completed at most; `sample` is how many; all three `null` for an empty sample |
| `buckets` | one per bucket, dense, oldest first: `at`, `started` (every run created in it), `completed`, `failed` (failed and timed out) |
| `topFlows` | at most 10, most runs first, then name, then flow id: `runs`, `failed` (failed and timed out), `avgMs` (from the same sample, `null` without), `lastRunAt`; the name is the one stored on the flow's latest run, so a deleted flow keeps its name |
| `failing` | at most 10 flows with a failed or timed-out run, most failures first, then the most recent failure, then flow id: `failed`, `lastFailedAt` (`completedAt`, else `createdAt`, of the latest failure) and `lastError` (its error code, `null` without) |

The route is declared before `/{id}`, so a flow cannot be fetched by the name `stats` (as with `runs` and `steps`). The store groups the counts (by flow and status, by bucket and status, active runs by status) and reads rows only for the duration sample (`IFlowsStore.RunStatsAsync`, `LastFailureCodesAsync`); times are stored as ISO strings, so a bucket is a prefix of the string (`Substring(0, 16)` per minute, `13` per hour, translated to `SUBSTR`/`SUBSTRING` by the provider) and the same query runs on SQLite, PostgreSQL, MySQL and SQL Server through EF Core. The range uses the `CreatedAt` index; no migration.

## Tracing and debugging a run

- **Why a run waits** (every run): `GET /runs/{id}` and each item of `GET /runs` carry `waitingFor` while a run is `queued` or `waiting`: `{ kind, nodeId?, since, until?, ref?, detail? }` with `kind` one of `task`, `event`, `timer`, `retry`,
  `subflow`, `debugger`, `queue` (the flow has `maxConcurrentRuns` active runs) and `worker` (queued for more than 10 seconds for no other reason). The kind, the step, `since`, `ref` and `detail` are columns of the run row (`WaitKind`,
  `WaitNodeId`, `WaitSince`, `WaitRef`, `WaitDetail`, migration 8), written when the run parks and cleared by the claim that resumes it; `queue` and `worker` are worked out when the answer is built. `GET /runs` filters with
  `waitingFor=<kinds>` (comma separated), `waitingOver=<duration>` and `debug=true|false`, and sorts the longest-waiting first with `sort=waiting`.
- **Debug runs**: `POST /flows/{id}/run` with `debug: true` (needs `flows:edit` besides `flows:run`, else 403 `forbidden`) makes a run that records a `trace` on each step row (column `TraceJson`, at most 64 KB, secrets masked):
  `evaluations` (each template or expression of the step's config with the value it gave, at most 50, each value cut at 2000 characters), `vars` (at most 16 KB), `decision` (`if`, `switch`, a loop's turn, a task's outcome), `mocked` and
  `events` (`started`, `retry scheduled`, `parked`, `resumed`, `timed out`, `aborted`, `mocked`). An ordinary run records nothing. The run has `debug: true`.
- **Pause, step, mock**: the start also takes `pause` (`first` or `each`), `breakpoints` (step ids), `mocks` (`{ "<step>": { "port": "out", "output": {} } }`: the step is not executed; an unknown step or port is 400 `invalid_request`, and
  a trigger, `end` and `fail` cannot be mocked) and `fromRun` (also without `debug`: the input and trigger payload of another run, which needs `flows:read`). A paused run is `waiting` with `waitingFor.kind = "debugger"` and nothing of the
  step has run; the pause is a signal wait, so it survives a restart and works across server copies, and ends by itself after one hour: the run is cancelled with the error `debug_timeout`. `POST /runs/{id}/debug`
  (`flows:edit` and `flows:run`) with `{ action: step | continue | stop, breakpoints?, mocks? }` answers it (409 `not_paused`, 409 `not_debug`); `step` runs the step and pauses before the next, `continue` runs to the next
  breakpoint, a wait or the end, `stop` cancels. The options live in the run's state (`state.debug`). The demo has `debug-me` to try it on.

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
| `flows sources`, `flows sources reload <id>` | `flows:admin` | the definition sources; a failed reload exits 1 |
| `flows publish <name> [--note <text>]` | `flows:publish` | |
| `flows enable <name>`, `flows disable <name>` | `flows:publish` | |
| `flows duplicate <name> --as <new-name>` | `flows:edit` | copies the draft |
| `flows delete <name> --yes [--force]` | `flows:edit` | `--force` cancels active runs |
| `flows run <name> [--input <json>] [--draft] [--wait]` | `flows:run` | `--wait` prints the final status; exit code 0 only for `completed` |
| `flows run <name> --debug [--pause first\|each] [--break <step>] [--mock '<step>=<port>[:<json>]'] [--from-run <id>]` | `flows:run`, `flows:edit` | a debug run |
| `flows run show <id>`, `flows run trace <id> [--step <id>]` | `flows:read` | what the run waits for, in words; the trace per step |
| `flows run debug <id> step\|continue\|stop [--break ...] [--mock ...]` | `flows:run`, `flows:edit` | answers a paused run |
| `flows stats [--range 1h\|24h\|7d]` | `flows:read` | the overview of `GET /stats`: flows, runs now, runs by status, durations, the busiest and the failing flows |
| `flows runs [list] [--flow <name>] [--status <list>] [--waiting-for <kind>] [--waiting-over 1h] [--debug] [--skip n --take n]` | `flows:read` | newest first |
| `flows runs show <id>` | `flows:read` | the run with its steps |
| `flows runs cancel <id>`, `flows runs retry <id>` | `flows:run` | |
| `flows runs prune --older <30d\|12h\|90m> --yes` | `flows:admin` | finished runs only; at least 1m |

## MCP tools

Registered with `AddFlows()` and listed when MCP is on, by the caller's permissions (every call goes through `FlowsService` as the caller). There is no delete tool.

| Tool | Permission | |
|---|---|---|
| `flows_list`, `flows_get`, `flows_steps`, `flows_schema`, `flows_check_yaml`, `flows_export`, `flows_validate`, `flows_runs`, `flows_stats` (the overview, `range`), `flows_run_get`, `flows_run_explain` (why a run failed or where it is stuck) | `flows:read` | read-only hint |
| `flows_save_draft` (creates, or saves the draft with `expectedRevision`; `yaml` instead of `definition`) | `flows:edit` | |
| `flows_import` (`yaml`, `overwrite`) | `flows:edit` | |
| `flows_publish`, `flows_set_enabled` | `flows:publish` | |
| `flows_sources` | `flows:admin` | read-only hint; the definition sources and their errors |
| `flows_tasks` (read-only hint), `flows_task_get`, `flows_task_complete` | `flows:tasks` | the caller's tasks, one task, completing a task with an outcome |
| `flows_run` (`input`, `draft`, `wait`: up to 60 s), `flows_run_retry`, `flows_run_cancel` | `flows:run` | a draft run also needs `flows:edit` |

A failed call is `isError: true` with the API's body (`{ error, message, ... }`) as structured content.

## Console

The page `flows` (group `operations`, order 20, titles in 11 languages, widgets `overview` and `palette`, search `/?q=`) is registered with `AddConsoleModule` and served from the
package when it carries the build of `@qodalis/console-module-flows` under `wwwroot/flows`. The package embeds it at build (`@qodalis/console-module-flows`, from the Console repository or npm); without a build the page is left out (`SetConsolePage(false)` leaves it out always).

## Definition sources (flows from code and files)

Spec section 12 on top of `2026-12-20-report-definition-sources-design.md`; the loading, diffing and watching is `DefinitionSourceSync` of the abstractions.

| Source | In code | Settings |
|---|---|---|
| `code` | `AddFlow(...)` | |
| `files` | `AddDefinitionFiles(patterns, options)` | `definitionFiles` (id `settings.files`) |
| `directory` | `AddDefinitionDirectory(dir, options)` | `definitionDirectory` (id `settings.directory`) |
| `embedded` | `AddPackageFlows(dir)`, `AddEmbeddedFlows(assembly)` | |
| host-made | `AddDefinitionSource(source)`; another plugin: an `IFlowDefinitionSourceProvider` in the container | |

Files are `*.flow.yaml`, `*.flow.yml` and `*.flow.json` (a file may hold several flows); other files are ignored. Settings paths are relative to the server data
directory, code paths to the content root. A `code` source owns its flows: `origin: code`, `originSource`, `originTitle`, `originDetail` (the file); they cannot be
edited, published, deleted or overwritten by import (409 `code_flow`), Duplicate makes an editable copy; enable and disable work unless the document has an
`enabled` key, which then decides. A load publishes a new version (note `from <file>`) for a flow whose content (SHA-256 of the canonical definition with title,
description and `enabled`) changed; a flow no longer in its source is disabled and marked `missing` (versions and runs stay) and comes back, enabled, with the
file. A `seed` source (`FlowFilesOptions.Mode`, setting `definitionMode`) imports a flow once as an editable one; its seeded names are kept in `seeded.json` of the
plugin's state directory with a database store (in memory otherwise). Files are watched with a 500 ms debounce; on a reload error the previous set stays and the
error is an attention item (`flows.source`), a notification `flows:source:<id>` resolved by the next good load and the event `flow:source-error`
(`{ source, message, startup }`), with the message `Flows: source <id>: <file>: line <n>, column <m>: <message>`. At startup an error fails the host start unless the
source has `FailOnError = false` (the default for sources made from settings). Source ids are unique; `code` and `ui` are reserved. Sources start when the host starts,
before the worker and the triggers, and stop with it.

### Steps and triggers that plugins add: event waits and trigger types

A plugin's step may park the run on events and a plugin may add a **trigger type**; the tasks plugin does both (`tasks.wait`, `trigger.task`).

- `FlowStepContext.Events.WaitAsync(specs, until, data)` registers one wait per event type for the visit (replacing earlier ones) and
  `Events.ClearAsync()` drops them; a spec is `FlowEventWaitSpec(Event, Match?, Filter?)` as in `control.waitForEvent`. The step then returns
  `FlowStepResult.WaitForSignal(until)`. The waits are rows of the event waits table, so they survive a restart and any copy delivers. When an event
  reaches a row (after `Match` and `Filter`) the **step type's** `ResolveWait(event, parked)` judges it: a
  `FlowSignalResult(port, output)` resumes the run by that port (any port of the step), `null` keeps waiting; the other rows of the visit are dropped when one resumes it.
  A step type that does this sets `ParksOnEvents = true` (the run page says "waiting for an event", the run's end drops its waits, and a cycle
  through it is not a busy loop). The stores take `InsertEventWaitsAsync(rows)` (replaces the visit's rows) and `DeleteEventWaitsOfRunAsync(runId, stepId, tokenId)`.
- A trigger type is a step type with `Group = "trigger"` and `EventTrigger = new FlowEventTriggerSpec { Events, MaxHops, Matches?, Accept }`; its name may be
  `trigger.<name>` (the one use of that prefix by a plugin; the built-in names are refused). The index of published flows listens to the types
  `Events(config)` gives (the config is read from the published version, once per version); `Matches` is a synchronous prefilter called before the
  flow is counted or admitted; an event that matches calls `Accept`, which answers `FlowTriggerStart(input)` (the run's `trigger.input`) or `null` (no run), and may read a
  store; an event `MaxHops` or more events deep is dropped and audited. An `Accept` that throws starts nothing for its flow, is counted `failed`, logged once and kept as
  `lastTriggerError` of the flow, and never fails the batch of the other flows; a failure of the store (reading the flow's permissions) fails the delivery, so the events come again.
  Flows with a plugin trigger are listed in `GET /events/subscribers`.
- **Guard warnings and the last trigger error.** Every answer that carries `issues` (create, save draft, restore, duplicate, get, validate) also carries the warnings of the registered guards (for the tasks plugin `tasks_use_missing` and `not_a_member`); publish answers `{ version, issues }`, import answers `{ flows: [{ id, name, created, issues }] }` and each flow of the YAML check carries its `issues`. The last trigger error is stored with the flow as `lastTriggerError { message, at, code? }` (column `LastTriggerErrorJson`, flows migration 11): it survives a restart and every copy sees it; it is written at most once a minute per flow (judged against the stored `at`), cleared by publishing and by a run the trigger starts, and writing it is not an edit (no `updatedAt`, draft revision or audit entry).
- `CheckConfig(config)` on a step type adds problems of the values as written when a flow is validated (`invalid_field` on the node).
- YAML: a plugin trigger's settings are written flat under `trigger:`, a plugin step's under `with:`, and its ports other than `out` as `on_<port>`
  (`on_timeout`, `on_deleted`).
- **Guards.** A plugin may register an `IFlowGuards` in the container: `CanSeeRunDataAsync` (hides input, outputs, variables and error texts of runs: `dataHidden: true`),
  `RestrictsRunDataAsync` (events of such runs carry no error text), `CanPublishAsync` (asked on publish, enable and a draft run; 403 `forbidden`) and `ValidateAsync` (warnings).
  A step run by a flow's run carries the flow in `QdPrincipal.Flow` (commands and tools a step runs act as the flow).
- **My work.** When the tasks plugin is there, in either mounting order, flows registers the provider `flows` (kind `approval`, `InvalidateOn` the events that open or close a task for people)
  with `ITasksMyWork`. `IFlowsNames` gives the tasks plugin the names of flows and ends the waits of a flow taken out of a project. Nothing changes without the tasks plugin.

## Custom actions

A custom action is a definition `{ name, title?, description?, icon?, group?, inputs?, run, output? }` stored with the flows (table `QdFlowActions`, `FlowActionsService`)
that becomes the step type `custom.<name>` (port `out`, group `Custom` unless set). `inputs` is the shared parameter list (the settings of the step); `run` is a
`command`, `http` or `flow` (`wait: false` answers `{ runId, status: "started" }`), rendered over `{ input, secrets, run, flow }`; `output` is an expression or an
object or list of templates over `{ input, result }`. An `http` action needs `http:request` and a `flow` action `flows:run` in the flow's permissions. Code actions:
`builder.AddAction(definition)` (read-only, origin `code`). Instances sharing one database read the actions again at once on the internal event `flows:actions-changed` (a system subscription, "Reloads the custom actions") and follow the change stamp every 30 s as the safety net (`SetActionRefresh`).

| Route | Permission | Answer |
|---|---|---|
| `GET /actions` (`q`, `page`, `size`) | `flows:read` | `{ items, total }` |
| `GET /actions/{id}` (id or name) | `flows:read` | the action with its `definition` |
| `POST /actions/validate` `{ definition }` | `flows:read` | `{ issues }` |
| `POST /actions` `{ definition }` | `flows:edit` | 201; 409 `name_taken` |
| `PUT /actions/{id}` `{ definition, expectedRevision }` | `flows:edit` | the action; 409 `conflict`, `code_action` |
| `DELETE /actions/{id}` (`?force=true`) | `flows:edit` | 204; 409 `in_use` (with `flows`), `code_action` |
| `POST /actions/{id}/test` `{ input? }` | `flows:run` and the permissions of its kind | `{ status, output?, error?, durationMs }` |

Commands `flows actions list|show|create|update|delete|test`, MCP tools `flows_actions_list`, `flows_action_get`, `flows_action_save`, `flows_action_delete`, `flows_action_test`;
events `flow:action-created|updated|deleted`; audit `flows.action.create|update|delete|test`. A `flow` action is checked against the flow's runners when it is saved (403 `permission_escalation` with `details.flow`).

## Flow parameters

`trigger.manual` takes `params` (the shared parameter list) instead of `inputSchema`: the run's input is checked with it (defaults applied; 400 `invalid_input` with `field`)
and the flow detail answers `inputSchema` built from it. `trigger.schedule` takes `input`: every run gets `trigger.input = { ...input, scheduledAt }`.

## People: tasks, actors, runners and lanes

The step `human.task` (YAML `task`) asks a person: `{ title, description?, actors, form?, outcomes?, due?, remind? }`. `actors` is `{ users?, groups?, permission? }` (users by id or name,
groups are the roles of the users plugin, a permission matches whoever holds it, templates allowed); `form` is a parameter list; `outcomes` are the buttons (`name`, `title?`, `style`:
`default|primary|success|warning|danger`; default `approve` and `reject`) and the ports of the step, plus `timeout` with `due` (at most 30 days) and `error`. The run waits for a signal;
a person claims and completes the task (`output = { outcome, values, comment, completedBy, completedAt }`); cancelling the task fails the step with `task_cancelled`; a run that ends cancels
its open tasks; a sweep every 30 s expires tasks past due and sends reminders. Tasks are seen by their actors only (`flows:tasks` is the gate, `scope=all` and reassign or cancel need `flows:admin`).

| Route | Permission | |
|---|---|---|
| `GET /tasks` (`status` open by default or a list, `flow`, `run`, `scope=all`) | `flows:tasks` | `{ items, total }` of the caller's tasks |
| `GET /tasks/count`, `GET /tasks/{id}` | `flows:tasks` | `{ open, claimedByMe }`; one task (404 for a non-actor) |
| `POST /tasks/{id}/claim`, `/release`, `/complete` `{ outcome, values?, comment? }` | `flows:tasks` and an actor | 409 `conflict` (claimed by another), `task_closed`; 403 `not_actor` |
| `POST /tasks/{id}/reassign` `{ actors }`, `/cancel` | `flows:admin` | |

Commands: `flows tasks [--all] [--status s]`, `flows tasks show|claim|release <id>`, `flows tasks complete <id> --outcome o [--values json] [--comment c]`. Events `flow:task-created|claimed|completed|expired|cancelled`,
audit `flows.task.*`, a notification `flows:task:<id>` (kind `flows.task`) to the actors only: with a users plugin the named users and the members of the named groups (`AudienceUsers`), by
permission for a permission actor. The groups and people come from an `IFlowTaskDirectory` in the container (the users plugin registers one; `SetTaskDirectory` replaces it; without one only a
permission actor matches). `SetTaskSweep(TimeSpan)` sets the sweep (zero: none).

`runners` on a flow (`{ users?, groups?, permission? }`) say who may start it by hand: a caller who has `flows:run` but does not match (and is not `flows:admin`) gets 403 `not_runner`; triggers are not checked.
A job or custom action of kind flow is checked when it is saved (403 `permission_escalation` with `details.flow`) and then runs unchecked. `canRun` is on the list and detail answers.
`lane` on a node is text of 1 to 40 characters naming who does the step: it only groups the picture and changes nothing about a run. Both are in the YAML (`runners:` after `permissions:`, `lane:` after `name:`).

## Scope: what a flow belongs to

A definition may carry `scope: { plugin, id }` (optional, no other meaning for the flows plugin): the plugin that owns the thing the flow is about and that thing's id (the site plugin writes `{ plugin: 'site', id: '<site id>' }` on the flows it makes for a site). Rules shared with the Node and Python servers:

- **Canonical form**: `{ plugin, id }` only, in this order, after `limits` and before `runners`; omitted when there is none (a definition without it is unchanged).
- **Validation**: `plugin` matches `^[a-z][a-z0-9-]{0,39}$`; `id` is 1 to 100 characters with no white space or control character; nothing else is allowed. Otherwise the issue is `invalid_field` on `scope` and the flow cannot be published; a malformed scope belongs to nothing.
- **YAML**: a `scope` map with `plugin` and `id`, after `runners` and before `variables`.
- **List**: every row carries `scope` (`{ plugin, id }` or `null`); `GET /flows?scope=<plugin>:<id>` keeps the flows of that scope (split at the first colon, paged, combined with `q`, `enabled` and `origin`; anything else is 400 `invalid_field` on `scope`).
- **Store**: two nullable columns on the flows table, `ScopePlugin` and `ScopeId`, with an index on both (EF Core migration `12`, up and down); `FlowListQuery.Scope` and `FlowStatePatch.Scope` in the store contract.
- **For plugins**: `IFlowsScopes.DisableScopeAsync(plugin, id, by)` (`Qodalis.Server.Abstractions.Flows`, resolved from DI, null without the flows plugin) disables every enabled flow of a scope that a person switches (a flow a definition source switches by its file is left) and answers how many; the site plugin calls it when a site is deleted. `IFlowsScopes.ScopeOfAsync(flowIdOrName, version)` answers what a flow belongs to (`(plugin, id)`, or null), read from the published version a run executes when `version` is above 0 (a later change of the draft does not widen a running flow): the site plugin's steps use it to keep a flow scoped to a site inside that site (`out_of_scope`).
- **Step names**: a plugin's step may have up to three parts joined by dots (`site.page.unpublish`).

## Recipes and test runs (for plugins)

A plugin that makes flows from recipes (the site plugin's "a button starts a flow") uses `IFlowsRecipes` (`Qodalis.Server.Abstractions.Flows`, resolved from DI, null without the flows plugin): flows as JSON, `CreateAsync`, `SaveDraftAsync`, `PublishAsync`, `SetEnabledAsync`, `RemoveAsync`, `ListScopeRowsAsync`, `StartTestRunAsync`, `RunCountSinceAsync`, `RunErrorAsync`, `CheckHttpTarget` (an `https` address whose host the setting `httpAllowedHosts` lets through) and `StepAvailable`. Each call runs as the person it is given (`FlowsPortCaller`): the flows plugin checks `flows:edit`, `flows:publish`, `flows:run` and the permissions the definition declares against what they hold, and refuses with a `FlowsPortException` that carries the API's status and code.

- **The recipe marker** (`recipe: { recipe, params }` on a flow, column `RecipeJson`, migration 13): set only by a plugin calling the service in process; the HTTP API and the MCP tools never read it (a forged `recipe` in a body is dropped). It is bound to the draft the plugin made (a hash) and is kept while the draft is still that; a save made another way (the flow editor, an import, a restore of another version) clears it; a duplicate does not copy it. A plugin that edits such a flow through its own form saves with a new marker.
- **Test runs** (`FlowRunRequest.Test`, never set by the API): the input is an object that carries `test: true`, and the `overlap: skip` limit is not applied; `maxQueued` still is, because a test really does the work (mail is sent, tasks are made, addresses are called). The caller still needs `flows:run`.
- The action change stamp (what tells another copy of the server that a custom action changed) holds the sum of the revisions after the latest time, so two writes within one timestamp tick still move it.

## More blocks

| Step (YAML) | What it does |
|---|---|
| `action.log` (`log`) | `level` (`info` default, `debug`, `warning`, `error`), `message` (template), `data` (object): writes to the server log and the step row. |
| `control.assert` (`check`) | `condition` (expression), `message`: continues by `out` when true, else fails with `check_failed` (the `error` port or `on_error` decides). |
| `control.subflow` (`run_flow`) | `flow` (name), `input` (object of templates), `wait` (default true): starts another flow; with `wait` the step ends with that run's output or fails with `subflow_failed` (its error in the message); cancelling this run cancels it. The child run keeps the correlation id with `hops + 1` (at most 7 levels, then `too_deep`). The flow must grant `flows:run`; the saver of the flow must be a runner of the flow it names (checked at publish and at YAML import, `403 permission_escalation`), the run itself is not checked again. A child that ends before its parent has parked is retried for about 45 seconds. |
| `control.loop` (`loop`) | `items` (an expression giving a list, at most 1,000), `as` (default `item`): leaves by `each` once per item with `vars.<as>` and `vars.<as>_index`; the body leads back to the loop (`next: <loop id>`), which is the one cycle allowed without a wait; after the last item it leaves by `done` with `{ count }`. YAML wiring: `each:` and `done:`. Every pass counts toward the `MaxRunSteps` limit of a run. |
| `control.waitForEvent` (`wait_for_event`) | `event` (a type or `ns:*`), `match` (event paths and the values they must equal, templates rendered when the wait starts), `filter` (an expression over `event` and `data`, written without braces), `timeout` (at most 30 days): parks the run; the first matching event resumes it by `out` with `{ event }`, else it leaves by `timeout`. Waiting runs are indexed by event type in memory (`FlowEventWaiters`, rebuilt at start from the waiting rows), so an event costs a lookup and, for a match, one signal. YAML: `timeout` is the setting, the port is `on_timeout:`. |
| `action.http` / `action.command` option `cache` | `cache: { key, ttlSeconds }` (YAML `cache:` with `key:` and `ttl_seconds:`), `ttlSeconds` 1 to 86,400, `key` a template evaluated per run (`{{ trigger.input.code }}`; text around a single placeholder keeps the key text). `action.http` only with method GET (written as `GET` or left out; any other method is `invalid_field` on `cache`). A successful result is kept in the private cache namespace `flows.steps` (the Cache page and `cache get` show its entries' key, size, expiry and tags, never the value) under `<flowId>:<version>:<nodeId>:<HMAC-SHA-256 hex of (the key, a NUL byte, the sha256 hex of the request's canonical JSON)>` (keyed with a random key the server keeps, see below) with the tag `flow:<flowId>`; `version` is the flow version the run executes (0 for a draft) and the request is what the step is about to do after templates and secrets are resolved (`action.http`: method, URL, header names lower-cased, header values, body; `action.command`: the command, its arguments and input), so another URL, a rotated secret, an edited draft or another version never reads a result stored for another request; the next run with the same key and request skips the call and the step's output is the stored one plus `cached: true` (a debug run's trace says "from cache"). Never stored: a failed step, an output that is absent or `null`, a result whose JSON is over 256 KB, anything from a debug run (a debug run reads a hit but stores nothing). Publishing a new version, disabling and deleting the flow delete the tag, so the entries go on every copy (see the README's cache section). Nothing is cached when the server has no cache service. Results are stored as the step produced them (a masked value would break the steps that use it), so with a Redis store they are at rest there. The namespace is private, and the entry names are keyed: the plugin keeps one random 32-byte key as the entry `key` of the private namespace `flows.steps-key` (made on first use under the cache's lock, so copies on a shared store use one key; read once per process and never shown by the Cache page, `cache get`, the API, events or logs), so nobody who can only read the cache's key names can tell what a request was. Clearing everything, or losing that entry, is harmless: a new key is made and the earlier results are never hit again, they expire by their TTL. If the key cannot be read or made the step runs without the cache and never fails. A header value that is an object is written as JavaScript's `JSON.stringify` writes it (integer-like keys first, in ascending order), and a `url` or `command` that is not text as `String()` gives it, as on the Node server. |
| `cache.invalidate` (`invalidate_cache`) | `namespace` (written out, never a template), `tags` and/or `keys` (at most 50 each; at least one entry): deletes them in that namespace (tags and keys as the namespace's plugin wrote them, without the namespace) and answers `{ namespace, deleted }`. Allowed namespaces: `flows.steps` and those of the plugin setting `cacheNamespaces` (default none); another is `invalid_field` on `namespace` when the flow is saved and `namespace_not_allowed` if a setting change makes it so later. The flow must grant `flows:cache` (and whoever publishes it must hold it); the permission is in the catalog under "Flows". There are no steps to read or write the cache, and a cache event cannot start a flow. |

## Webhook trigger

`trigger.webhook` (YAML `webhook`) takes an optional `secret` (may be `{{ secrets.NAME }}`). `POST /api/qd/flows/hooks/<token>` starts the flow: the route is public (the 64-hex-character token
is the only credential) and sits outside `/api/v1/qd` because the server opens no public prefix there. The JSON body (at most 256 KB, 413 above; not JSON: 400 `invalid_json`; empty: `{}`) is `trigger.data`
(and `trigger.input`), the headers `trigger.headers` (lower case, without `authorization` and `cookie`). With a secret the call needs `X-Signature: sha256=<hmac-sha256 of the raw body>` (401 `bad_signature`).
Answers 202 `{ runId }`, 404 for an unknown or malformed token or a flow that is disabled or unpublished, 429 `rate_limited` over 60 calls a minute per token (counted in this process) and 429
`flow_busy` when the flow's limits refuse a run. `GET /flows/{id}/webhook` (`flows:edit`) returns `{ token, path, url, signed }` (the token is made on first use), `POST /flows/{id}/webhook/rotate`
makes a new one and the old stops working. Tokens are stored in `QdFlowHooks` (EF Core migration 6).

### Steps from plugins

Listed when the plugin is mounted (it shares them as an `IFlowStepProvider` in the container, without referencing this plugin); each runs as the flow's identity and needs the permission in the last column in the flow's `permissions`.

| Step | Settings -> output | Needs |
|---|---|---|
| `databases.query` | `connection` (a database of the databases plugin), `sql` (one statement, `@name` parameters bound from `parameters`, never spliced), `maxRows` (default 100, at most 1,000), `write` -> `{ rows, rowCount, truncated }`. Read-only means one SELECT, WITH, SHOW, DESCRIBE, EXPLAIN or VALUES statement with no writing keyword (`config_error` otherwise); a read also runs in a read-only transaction where the database has one (PostgreSQL `BEGIN READ ONLY`, MySQL `START TRANSACTION READ ONLY`, SQLite `PRAGMA query_only`, restored afterwards); on SQL Server there is no database-level read-only transaction, so only the keyword and statement check guards a read (a text check, not a parser): `databases:query` and a read-only login on that connection are what protect it (see the databases plugin README for the table per provider); `write: true` runs one statement of any kind and needs `databases:migrate` as well | `databases:query` |
| `filesystem.read` | `path`, `encoding` (`utf8` default, `base64`) -> `{ content, size }`, at most 1 MB; goes through the server's file storage (listed when one is set), so its folders and read-only rule apply (`permission_denied` otherwise) | `files:read` |
| `filesystem.write` | `path`, `content`, `encoding`, `overwrite` (default false; an existing file fails the step) -> `{ size }`, at most 10 MB | `files:write` |
| `docker.container` | `container` (name or id), `action` (`start`, `stop`, `restart`), `host` (optional) -> `{ state }`; the plugin's rules apply (protected, locked, hidden containers, read-only mode) and its audit log records the flow | `docker:manage` |
| `users.notify` | `actors` (`users`, `groups`, `permission`, as for tasks), `title`, `message`, `link` -> `{ count }`: the notification (key `flows:<flow>:<node>`) is seen only by the named users, the current members of the groups and the holders of the permission through a group; nobody matched: nothing is sent | `users:read` |
| `reports.generate` | `report`, `parameters`, `format` (a file and a 24 h download link; formats this process can make: csv, xlsx; a format only a worker makes fails with `format_unavailable`) -> `{ runId, status, fileId?, url? }` | `reports:run` |
| `messaging.send`, `jobs.trigger` | see their plugins | `messaging:send`, `jobs:manage` |

## Demo

`demo/` (the demo server) loads `demo/flows/*.flow.yaml` as read-only files (`hello`, `debug-me`, `roll-dice`, `weather-check`, `welcome-user`, `notify-on-call`, `failed-job-alert`, `nightly-report`,
`order-fulfilment`, `refund-approval`, `employee-onboarding`, `incident-response`) and one flow from code (`hello-from-code`, `AddFlow`), the host step `demo.roll_dice`, the custom actions `custom.greet` and `custom.create_account`, five example runtime jobs
(`demo/Jobs/*.job.yaml`) and the people of the task examples: `ann` (group `finance`) and `bob` (group `it`), password `demo`, next to `root`/`root`, and the flow `demo-comment-on-done` (a member of the tasks project `DEMO`: it comments on a task that moves to a done status). `scripts/flows-demo-smoke.sh`
starts it for real and runs the examples through the API.

## Differences from the Node and Python servers

The wire format, the YAML bytes, the vectors and the API are the same; these are the intended differences of this implementation:

- **Webhook:** a body that is not JSON is 400 `invalid_json`; the HMAC is over the raw bytes whatever the content type; the 60 calls a minute per token are counted in this process; the route is `/api/qd/flows/hooks/<token>` (outside `/api/v1/qd`, which opens no public prefix here).
- **EF Core:** the webhook token table is migration `6` here (Node: `5`); SQLite writes of one process are queued (SQLite lets one writer in) and the multi-row insert sizes depend on the provider.
- **Prune:** `PruneRunsAsync` (job `flows:prune-runs`, cron `0 3 * * *`) is audited as the system; there is no prune route.
- **Settings:** no Node `database` setting for jobs or flows: a database is `AddFlowsEfCore` (or `AddEfCoreJobStorage`) in code.
- **Time zones** go through `TimeZoneInfo`; the `run.url` check uses `Uri.TryCreate` (absolute http or https) instead of WHATWG `new URL`, so an exotic form such as `http:host` may differ.
- **YAML:** YamlDotNet refuses an anchor inside a flow map (reported as `yaml_unsupported`); documents after a syntax error are not read (Node continues with the next document); the 256 KB limit also applies while the body streams; `ids: null` on `POST /flows/yaml` counts as missing.
- **Files:** the file reader is strict UTF-8 (a file that is not UTF-8 text is an error) and does not follow symlinked directories.
- **Engine:** a loop over N items grows with the square of N (the loop list lives in the run's vars); a loop of 1,000 items takes about a second.
- **Tests:** the `databases.query` read-only transaction is verified through a fake session, `docker.container` through the fake engine.

### Not ported

- **Sources by package name:** Node reads flows from an npm package name; .NET has a package folder instead (`AddPackageFlows(dir)`, the `flows/` folder of the directory, source id `embedded.<name>`) and embedded resources (`AddEmbeddedFlows`).
- **Console module:** the page `flows` is registered on the server (`FlowsConsolePage.Module`, route, title, permission), but the bundle ships only when the package carries the build of `@qodalis/console-module-flows`, which does not exist yet; until it does the page is left out and the API, commands and MCP tools are the way in.
- **Nothing else of the contract is missing:** parts 3a to 3d and the sections 4 to 12 and 16 are implemented.

## Choices in the step catalog

A step input may carry `choices` in its schema (`{ "provider", "params"?, "paramsFrom"?, "allowCustom"? }`): the Console offers the options of that choice provider (`GET /api/v1/qd/choices/{provider}`), and `paramsFrom` names the sibling inputs whose values the provider takes as params (the tasks steps pass `project`). The built-in steps use `event-types`, `time-zones`, `permissions`, `flows` and `flows.cache-namespaces` (the namespaces `cache.invalidate` may name: `flows.steps` and the setting `cacheNamespaces`; `flows:edit`, `flows:cache`, `flows:admin` or `config:read`); the `flows` provider lists the flows by name for `flows:read`. A catalog entry carries `"secrets": true` when the step renders `{{ secrets.NAME }}` in its settings (`action.http`, `action.command`, `messaging.send`, `databases.query`). A `select` parameter may name a provider instead of `options` (any text is a value).
