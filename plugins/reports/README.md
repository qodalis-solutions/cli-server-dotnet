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
- **Settings**: `maxRows`, `timeoutSeconds`, `runRetentionDays`, `filesDir`, `linkSecret`, `publicBaseUrl`.
- **Console page**: the package embeds the build of `@qodalis/console-module-reports` and the server serves its files at `/qcli/modules/reports/` (anonymous; the page's API enforces access). The page itself is part of the Qodalis Console, the admin SPA served by the admin plugin at `/qcli/admin` (Reports, in the Insights group, for callers holding `reports:read`); a server without the admin plugin, or a package built without the module, has no page.

- **Same results on every server**: the SQL the builder emits, the chart data, the parameter presets and the CSV bytes are pinned by the shared vectors `2026-12-19-reports-vectors.json`, which the Node, Python and .NET servers all run.
- **Text blocks** use a copy of the messaging plugin's template renderer (`ReportsTemplate`), so messaging stays optional; a test keeps the copy identical.

## MCP tools

With MCP enabled (`cli.AddMcp()`), 15 tools, each checked against the caller's permissions:

- **Read and run**: `reports_list`, `reports_get` (`reports:read`); `reports_run`, `reports_export` (`reports:run`; the export answers a signed download link).
- **Sources and authoring** (`reports:write`): `reports_providers`, `reports_sources`, `reports_schema`, `reports_preview`, `reports_compile`, `reports_create`, `reports_update`, `reports_delete`.
- **Schedules** (`reports:schedule`): `reports_schedule_create`, `reports_schedule_update`, `reports_schedule_delete`.

## Terminal commands

`reports list|show|run|export|runs|schedules <id>`, `schedule run <report-id> <schedule-id>`, and reports are created and edited from the terminal too (reports:write). Every step is a prompt with a flag of the same name: a wizard in the web terminal, flags in scripts, jobs and MCP (a missing value with nobody to ask is one error naming the flag; confirmations take `--yes`).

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
