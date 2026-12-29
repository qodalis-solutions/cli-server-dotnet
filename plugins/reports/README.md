# Qodalis.Cli.Plugin.Reports

Reports for a CLI server: define a report once (where the data comes from, its parameters, how it is shown), then view it, download it and send it on a schedule. Contract: `web-cli/docs/superpowers/specs/2026-12-19-reports-plugin-design.md`.

```csharp
cli.AddReports(r => r
    .AddDataSource("app.stats", (p, ctx) => Task.FromResult(ExecutedDataset.Of(["day", "n"], new object?[] { "2026-12-10", 3 })))
    .AddReport(definition)                 // a ReportDefinition: parameters, datasets, blocks
    .UseDelivery<MyDelivery>());           // scheduled runs with delivery { kind: "hook" }
```

- **Data providers**: every dataset reads `{ provider, source, query? | model? }`. Built in: `data-explorer` (every data explorer source; the visual builder compiles for the source's dialect; only the `@names` a query uses are bound) and `code` (the handlers above; writing a report on one needs `reports:admin`). Add yours with `IReportDataProvider` in DI or `r.AddDataProvider(...)`.
- **Other plugins' reports**: register an `ICliReportContributor` (Abstractions) in DI; the jobs, audit and users plugins ship theirs this way.
- **API** `/api/v1/qcli/reports` (reports, preview, compile, import, providers, sources and schemas, runs, exports, links, schedules, favorites), signed files at `/api/qcli/reports/files/{token}` (anonymous), `reports` terminal commands (below), the MCP tools (below), a block in `GET /capabilities`.
- **Storage**: in memory by default; `Qodalis.Cli.Plugin.Reports.EfCore` keeps reports, runs, schedules and favorites in a database. Exports beyond csv/json/html/svg: `Qodalis.Cli.Plugin.Reports.Xlsx` and `.Pdf` (PDF and PNG need Chromium).
- **Schedules** run as jobs of the jobs plugin (`reports:schedule:<id>`, with the schedule's time zone) and deliver by the host's hook or by messaging (files attached when the provider takes them, else signed links).
- **Settings**: `maxRows`, `timeoutSeconds`, `runRetentionDays`, `filesDir`, `linkSecret`, `publicBaseUrl`, and the [definition source settings](#definition-sources) (`definitionFiles`, `definitionDirectory`, `definitionUrls`, `definitionUrlToken`, `definitionMode`).
- **Console page**: the package embeds the build of `@qodalis/console-module-reports` and the server serves its files at `/qcli/modules/reports/` (anonymous; the page's API enforces access). The page itself is part of the Qodalis Console, the admin SPA served by the admin plugin at `/qcli/admin` (Reports, in the Insights group, for callers holding `reports:read`); a server without the admin plugin, or a package built without the module, has no page.

- **Same results on every server**: the SQL the builder emits, the chart data, the parameter presets and the CSV bytes are pinned by the shared vectors `2026-12-19-reports-vectors.json`, which the Node, Python and .NET servers all run.
- **Text blocks** use a copy of the messaging plugin's template renderer (`ReportsTemplate`), so messaging stays optional; a test keeps the copy identical.

## MCP tools

With MCP enabled (`cli.AddMcp()`), 17 tools, each checked against the caller's permissions:

- **Read and run**: `reports_list`, `reports_get` (`reports:read`); `reports_run`, `reports_export` (`reports:run`; the export answers a signed download link, or `{ status: "queued", runId }` when a worker makes the format); `reports_run_status` (`reports:read`; follows a queued run).
- **Sources and authoring** (`reports:write`): `reports_providers`, `reports_sources`, `reports_schema`, `reports_preview`, `reports_compile`, `reports_create`, `reports_update`, `reports_delete`.
- **Origins** (`reports:admin`): `reports_origins` (the [definition sources](#definition-sources), their state and errors).
- **Schedules** (`reports:schedule`): `reports_schedule_create`, `reports_schedule_update`, `reports_schedule_delete`.

## Terminal commands

`reports list|show|run|export|run-status|runs|schedules <id>`, `reports origins` and `origins reload <id>` (the definition sources, `reports:admin`), `schedule run <report-id> <schedule-id>`, and reports are created and edited from the terminal too (reports:write). Every step is a prompt with a flag of the same name: a wizard in the web terminal, flags in scripts, jobs and MCP (a missing value with nobody to ask is one error naming the flag; confirmations take `--yes`).

- `reports create` (wizard: id, title, category, permission, parameters, datasets with the visual builder or a query and a preview, blocks suggested from the data, summary). Script grammar, where **the order of the flags matters**: details `--id --title --category --description --required-permission --icon`; `--param-def key:type[:default]` (repeat; `key*` is required) with `--param-options key=a,b=Label` (comma-separated values, each optionally `value=Label`; a value without a label is its own label; one flag per parameter); `--dataset <id>` starts a dataset and the flags after it belong to it: `--provider --source`, then `--query` or `--query-file` or the visual builder `--table --column name[:function[:alias]] --where "col op value|@param" --order col[:desc] --limit`, and `--map queryParam=reportParam`; `--block <id>` starts a block: `--type stat|table|chart|text --on <dataset> --block-title --width` and per type `--value --aggregate --label --format` (stat), `--columns --sort` (table), `--kind --x --y col[:aggregate] --split --bucket --format` (chart), `--markdown` (text). Without `--block`, the suggested blocks are added (`--no-blocks` adds none). Also `--json` / `--definition-file`, `--no-preview`, `--yes`. Repeat a flag for several.

  ```
  reports create --id orders --title Orders --param-def range:dateRange:last-30-days \
    --dataset by-day --provider data-explorer --source main --table orders --column placed_at:day:day --column total:sum:total --where "placed_at inRange @range" --order day \
    --dataset raw --provider data-explorer --source main --query "SELECT * FROM orders" \
    --block trend --type chart --on by-day --kind line --x day --y total --block list --type table --on raw --yes
  ```
- `reports edit <id>` (a menu in a terminal that can answer prompts: details, parameters, datasets, blocks, layout; saved together; a client without a terminal gets a usage error pointing to the scriptable forms), `reports set <id> --title --category --description --required-permission --icon`, `reports params add <id> --param-def ...` and `rm <id> <key>`, `reports datasets add <id> --dataset <id> ...`, `edit <id> <dataset-id> [flags of add]` and `rm <id> <dataset-id>`, `reports blocks add <id> --block <id> ...`, `edit <id> <block-id> [flags of add]` (what the flags do not mention stays), `move <id> <block-id> --to <position from 1>|--before <block>|--after <block>` and `rm <id> <block-id>`.
- `--query-file`, `--definition-file` and `reports import --file <path>` read through the server's file storage (the filesystem plugin's `IFileStorageProvider`); they are refused when the server has none.
- `reports import --json|--url|--file [--overwrite]`: `--url` is https only, refuses localhost and private addresses (the host is resolved and every address checked; a redirect is refused), times out after 15 seconds and takes up to 1 MB. `reports definition <id>`, `reports duplicate <id>`, `reports rm <id>`, `reports preview <id> [--param k=v]`.
- A definition error prints `Error: <path>: <message>` (exit 1); a cancelled prompt prints `Cancelled.` (exit 1). The MCP tools answer the same text (`<path>: <message>`) with `{ error, code, path }` as structured content.
- `reports schedules add <id>` (cron presets, IANA time zone, params, formats, delivery), `reports schedules rm|enable|disable|run <schedule-id>`. A schedule runs now in either form: `reports schedules run <schedule-id>` or `reports schedule run <report-id> <schedule-id>`.
- `requiredPermission` is chosen from the server's permission catalog; a name outside it is accepted only with `--required-permission`.

## API and worker

A host that keeps Chromium (and the background work) out of its API runs the plugin twice: in the API with `Background = false` and no
`Qodalis.Cli.Plugin.Reports.Pdf`, in a worker with `Background = true` and the PDF exporter. Both use the same reports database, the same
jobs plugin store and **the same files directory** (`FilesDir`: a shared volume, the worker writes the file and the API serves its link). A
process that cannot do a piece of work hands it to one that can; without the jobs plugin nothing changes (schedules stay 409
`jobs_unavailable`, a missing format stays 400 `format_unavailable`).

- **The channel** is a queue in the reports store, not the jobs scheduler (a scheduler only runs the jobs registered in its own process): a
  run in status `queued` that carries its request (`summary.work`). Every process with `Background = true` and the jobs plugin looks at the
  queue every 5 seconds (a hosted service) and takes the runs it can do; the claim is one atomic `UPDATE ... WHERE Status = 'queued'` (EF
  Core `ExecuteUpdate`, then the row is read back and is yours when `Worker` is you), so two workers never run one. A queued run nobody
  takes fails after 10 minutes (`no_worker`), a `running` one of a worker that stopped fails as `interrupted`. The EF Core store has the
  `Worker` column of `QcliReportRuns` and the `QcliReportWorkers` table (migration `2` of the `qcli-reports` source; the store adds them to
  tables of an earlier release on first use).
- **The link secret** (`linkSecret`): when it is not set and the store is shared (the EF Core store), the secret lives in the store under the key
  `reports.linkSecret` (64 hex characters, inserted once, atomically), so the API and the worker sign and verify with the same key; a
  `link-secret` file of an earlier release in the state directory seeds it. The in-memory store keeps the state directory file.
- **Which formats a worker has**: each background process with the jobs plugin writes a heartbeat row (`QcliReportWorkers`: its exporter
  formats and the time) at start and every minute and deletes it at shutdown; one younger than 3 minutes is alive. `/capabilities` →
  `reports.formats` (this process), `reports.queuedFormats` (format names only a live worker has; read every 30 seconds) and
  `reports.timeoutSeconds`.
- **Exports**: `GET` or `POST /{id}/export` (and `GET /{id}/runs/{runId}/export`, which reuses the stored run's rows) in a format this
  process lacks and a live worker has answers **202** `{ runId, reportId, status: "queued", format }`. `GET /runs/{runId}` answers
  `{ runId, reportId, kind, status: "queued" | "running" | "done" | "failed", format?, queuedAt, error?, file? }`; `done` carries
  `file: { format, name, size, url, expiresAt }` (a signed link that works without signing in). A worker whose file is not in the API's
  `FilesDir` ends the run as `failed` with `file_unavailable`. The worker publishes `reports:export-ready` (`runId`, `reportId`, `format`,
  `user`, `name`) or `reports:export-failed` (`error`) to the user who asked. With no live worker that has the format the answer stays 400
  `format_unavailable` (`... and no worker that can make it is running`).
- **Run now** (`POST /{id}/schedules/{sid}/run-now`) from a process that does not run the background work, or whose schedule has a format only
  a worker makes, answers **202** `{ queued: true, job: "reports:schedule:<sid>", runId }`; the worker triggers that job, which takes the
  run id, so its history and logs are in the jobs plugin. A schedule can use a format only the worker has.
- **Terminal and MCP**: `reports export <id> --format pdf` shows a spinner while the worker works (up to `TimeoutSeconds` + 30 seconds) and
  prints the link; `reports run-status <runId>` shows a run later; `reports schedule run` prints `Queued: runs in the worker (run <id>)`.
  `reports_export` answers `{ status: "queued", runId }` and `reports_run_status` follows it.

Options: `WorkPollMilliseconds` (default 5000; 0: no timer, call `ProcessWorkAsync()`), `WaitPollMilliseconds` (default 1000), `WorkerId`.

## Definition sources

Reports come from `AddReport`, from other plugins, and from **definition sources**: configuration, JSON files, a drop-in folder, an
assembly's embedded resources, an https URL, or a source of your own. A source returns the whole set of definitions on each load;
the plugin compares it with the previous load (added, changed, removed) and validates every definition exactly like `AddReport`.
Contract: `web-cli/docs/superpowers/specs/2026-12-20-report-definition-sources-design.md`.

```csharp
cli.AddReports(r => r
    // appsettings.json, environment variables, a secret store: Qcli:Reports:Definitions (the default section)
    .AddDefinitionsFromConfiguration()                       // or .AddDefinitionsFromConfiguration(config.GetSection("MyReports"))
    // files by path or glob (*, **), relative to the content root; edits are picked up (debounced 500 ms)
    .AddDefinitionFiles(["reports/*.json", "shared/**/*.json"])
    // every *.json of a folder (recursive: true for its sub-folders); the folder must exist
    .AddDefinitionDirectory("reports/drop-in", recursive: true)
    // manifest resources ending .report.json of an assembly (optionally those starting with a prefix)
    .AddEmbeddedDefinitions(typeof(Program).Assembly, "MyApp.Reports.")
    // an https URL, refreshed every 15 minutes; the last good copy serves while it is down at start
    .AddDefinitionUrl("https://example.com/reports.json", refreshMinutes: 15, headers: new Dictionary<string, string> { ["Authorization"] = "Bearer ..." })
    // yours: IReportDefinitionSource (below), by instance or by type (made through DI)
    .AddDefinitionSource<MyStoreSource>());
```

**appsettings.json**: each child of the section is one definition (a named key or a number); arrays are numbered keys, and the
values are converted by the definition's schema (numbers and booleans where the model has them, text elsewhere; free-form members such
as `source.options` and a parameter's `default` by value shape: `true`/`false`, a number whose canonical text is the value, else text):

```json
{ "Qcli": { "Reports": { "Definitions": { "sales": {
  "Id": "sales", "Title": "Sales", "Category": "Sales",
  "Parameters": [{ "Key": "range", "Label": "Period", "Type": "dateRange", "Default": "last-30-days" }],
  "Datasets": [{ "Id": "d", "Source": { "Provider": "data-explorer", "Source": "main", "Query": "SELECT day, total FROM sales WHERE day >= @range_from" },
                 "Columns": [{ "Key": "day", "Type": "date" }, { "Key": "total", "Type": "number", "Decimals": 2 }] }],
  "Blocks": [{ "Id": "t", "Type": "table", "Dataset": "d", "PageSize": 25 }]
} } } } }
```

**Environment variables** use `__` for the levels (`Qcli__Reports__Definitions__0__Id=sales`, `...__0__Datasets__0__Source__Provider=data-explorer`); the
names of the schema match in any case. Anything with a lot of structure is easier as **one JSON text** (the exact form for a secret
store or a single variable): `Qcli__Reports__Definitions__sales='{"id":"sales","title":"Sales",...}'` is parsed as is.

**Files, URLs and embedded resources** hold one definition (an object), a list (an array), or the export's wrappers `{ "definition": {...} }`
and `{ "definitions": [...] }`: the JSON of `reports definition <id>`, the Console's export and `reports import`. Unknown properties are
kept (they round-trip through `reports definition <id>`). Files are UTF-8 JSON (a byte order mark is fine); a `.json` that is not a definition is an error, other extensions are ignored. The
URL source uses the address checks of `reports import --url` (https, no local or private address, every resolved address checked, no
redirects, 15 s, 1 MB). `AddEmbeddedDefinitions` is the packaged form: mark the files `<EmbeddedResource Include="reports\*.report.json" />`.

**A source of your own**:

```csharp
public sealed class MyStoreSource(IMyReportStore store) : IReportDefinitionSource
{
    public string Id => "my-store";                          // ^[a-z0-9][a-z0-9._-]{0,63}$, unique
    public string? Title => "my store";                      // the Console's badge says "From my store"
    public ReportDefinitionMode Mode => ReportDefinitionMode.Code;
    public async Task<IReadOnlyList<ReportDefinition>> LoadAsync(ReportDefinitionLoadContext context, CancellationToken ct) =>
        (await store.AllAsync(ct)).Select(r => new ReportDefinition { /* ... */ OriginDetail = $"row {r.Id}" }).ToList();  // the whole set, every time
    public IChangeToken? Watch() => store.ChangeToken;      // optional: a token that fires on a change (a new one each time asked)
}
```

Another plugin can also call `ICliReports.AddDefinitionSourceAsync(source)` on the running server: it is loaded at once (a fault is recorded on the source) and watched.

A source registered in DI (`services.AddSingleton<IReportDefinitionSource, MyStoreSource>()`) is found by the plugin, so another plugin can add
one without touching `AddReports`.

**Modes.** `code` (default): the source owns its reports (`origin: "code"`, `originSource: "<id>"`, `originDetail`: the file relative to the base
folder, the configuration key, the URL without its query); they are read-only in the Console and API (edit and delete answer `409 code_report`,
Duplicate makes an editable Console copy). A reload replaces the changed reports and removes the ones the source no longer has; their
runs, schedules and favorites stay. `seed`: a definition whose id does not exist yet is imported once as a Console report (`origin: "ui"`,
`originSource` kept); an existing id is never touched, and one deleted in the Console is not made again (the ids per source are kept in `<state folder>/seeded.json` when the store is durable, else in process). Every built-in takes
`mode:`, `id:` (defaults: `configuration`, `files`, `directory`, `embedded.<assembly>`, `url.<host>`) and `failOnError:`.

**Conflicts and faults.** Two `code` sources (or a source and `AddReport` or a plugin) with the same id are a startup error naming both
origins; a `seed` id that is a code report is skipped with a warning. At startup an invalid definition, an unreadable or missing file, an
unreachable URL with no cached copy, or a source whose `LoadAsync` throws stops the server with
`Reports: source <id>: <file|key|url>: <path>: <message>`; pass `failOnError: false` (the default for a URL) to log it and go on without that source's
reports. On a reload the source's previous set stays, the error is logged once per distinct message, shown in `GET /definition-sources`, raised as
an attention item (`reports.source:<id>`, cleared by the next good load) and published as the event `reports:source-error`.

**API, terminal, MCP.** `GET /api/v1/qcli/reports` items and `GET /reports/{id}` carry `originSource`, `originTitle` (the source's title, so readers without `reports:admin` see it) and `originDetail` (exports and duplicates leave them out; `?origin=` and the MCP `reports_list` argument `origin` take
`code`, `ui` or a source id); `GET /reports/definition-sources` (`reports:admin`) lists `{ id, title, kind, mode, reports, lastLoadedAt, error? }` (the
rows `code` and `plugins` first); `POST /reports/definition-sources/{id}/reload` loads one now (`422 source_error` when it fails, the previous reports stay;
`409 not_reloadable` for `code` and `plugins`). `reports origins` lists the sources, `reports origins reload <id>` reloads one, MCP has `reports_origins`.

**Settings** (restart not needed; the sources are rebuilt when they change; paths are relative to the server's data folder): `definitionFiles`
(patterns), `definitionDirectory`, `definitionUrls`, `definitionUrlToken` (secret, sent as `Authorization: Bearer` to those URLs) and `definitionMode`
(`code` | `seed`, for these sources). Their ids are `settings.files`, `settings.directory` and `settings.url.<host>`.

The demo loads `demo/reports/orders-by-status.json` through a files source: drop another `*.json` into that folder and it appears as a read-only report.

## Flow step

With the flows plugin mounted, this plugin shares the step `reports.generate` (`ReportsFlowSteps`): `report`, `parameters` and an optional `format` (csv, xlsx; a format only a worker makes fails with `format_unavailable`) -> `{ runId, status, fileId?, url? }`, run as the flow (it must grant `reports:run`); with a format the run is exported and a 24 hour download link is made.

## Choices

`reports` (the reports the caller may see, by id with the title) and `reports.formats` (the formats the server makes; those only a worker makes carry the badge `worker`) for `reports:read`.
