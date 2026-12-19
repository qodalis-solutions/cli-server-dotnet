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
- **API** `/api/v1/qcli/reports` (reports, preview, compile, import, providers, sources and schemas, runs, exports, links, schedules, favorites), signed files at `/api/qcli/reports/files/{token}` (anonymous), `reports` terminal commands, MCP tools `reports_list|get|run|export`, a block in `GET /capabilities`.
- **Storage**: in memory by default. For database storage install the separate `Qodalis.Cli.Plugin.Reports.EfCore` plugin (`cli.AddReportsEfCore(...)`, like content-efcore); it keeps reports, runs, schedules and favorites in a database. Exports beyond csv/json/html/svg: `Qodalis.Cli.Plugin.Reports.Xlsx` and `.Pdf`.
- **API** `/api/v1/qcli/reports` (reports, preview, compile, import, providers, sources and schemas, runs, exports, links, schedules, favorites), signed files at `/api/qcli/reports/files/{token}` (anonymous), `reports` terminal commands (below), MCP tools `reports_list|get|run|export`, a block in `GET /capabilities`.
- **Storage**: in memory by default; `Qodalis.Cli.Plugin.Reports.EfCore` keeps reports, runs, schedules and favorites in a database. Exports beyond csv/json/html/svg: `Qodalis.Cli.Plugin.Reports.Xlsx` and `.Pdf`.
- **Schedules** run as jobs of the jobs plugin (`reports:schedule:<id>`, with the schedule's time zone) and deliver by the host's hook or by messaging (files attached when the provider takes them, else signed links).
- **Settings**: `maxRows`, `timeoutSeconds`, `runRetentionDays`, `filesDir`, `linkSecret`, `publicBaseUrl`.

- **Same results on every server**: the SQL the builder emits, the chart data, the parameter presets and the CSV bytes are pinned by the shared vectors `2026-12-19-reports-vectors.json`, which the Node, Python and .NET servers all run.
- **Text blocks** use a copy of the messaging plugin's template renderer (`ReportsTemplate`), so messaging stays optional; a test keeps the copy identical.

## Terminal commands

`reports list|show|run|export|runs|schedules <id>|schedule run`, and reports are created and edited from the terminal too (reports:write). Every step is a prompt with a flag of the same name: a wizard in the web terminal, flags in scripts, jobs and MCP (a missing value with nobody to ask is one error naming the flag; confirmations take `--yes`).

- `reports create` (wizard: id, title, category, permission, parameters, datasets with the visual builder or a query and a preview, blocks suggested from the data, summary). Script grammar: `--id --title --category --description --required-permission`, `--param-def key:type[:default[:options]]` (options `value[=Label]` separated by `|`), `--dataset id:provider:source[:query]` (a builder model as JSON when the text after the third colon starts with `{`), `--block auto | table:dataset[:title] | stat:dataset:column:aggregate[:label] | chart:kind:dataset:x:col[,col][:title] | text:markdown`, `--json` / `--definition-file`, `--no-preview`, `--yes`. Repeat a flag for several.
- `reports edit <id>` (menu: details, parameters, datasets, blocks, layout; saved together), `reports set <id> --title --category --description --required-permission`, `reports params add|rm`, `reports datasets add|edit|rm` (`--provider --source --id --query|--query-file|--table --column name[:function[:alias]] --where "col op value|@param" --order col[:desc] --limit --model`), `reports blocks add|edit|rm|move` (`--type --dataset --title --width --columns --sort --value --aggregate --label --format --kind --x --series --split-by --bucket --markdown --to`).
- `reports import --json|--url (https)|--file [--overwrite]`, `reports definition <id>`, `reports duplicate <id>`, `reports rm <id>`, `reports preview <id> [--param k=v]`.
- `reports schedules add <id>` (cron presets, IANA time zone, params, formats, delivery), `reports schedules rm|enable|disable|run <schedule-id>`.
- `requiredPermission` is chosen from the server's permission catalog; a name outside it is accepted only with `--required-permission`.
