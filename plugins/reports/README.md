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
- **Schedules** run as jobs of the jobs plugin (`reports:schedule:<id>`, with the schedule's time zone) and deliver by the host's hook or by messaging (files attached when the provider takes them, else signed links).
- **Settings**: `maxRows`, `timeoutSeconds`, `runRetentionDays`, `filesDir`, `linkSecret`, `publicBaseUrl`.

- **Same results on every server**: the SQL the builder emits, the chart data, the parameter presets and the CSV bytes are pinned by the shared vectors `2026-12-19-reports-vectors.json`, which the Node, Python and .NET servers all run.
- **Text blocks** use a copy of the messaging plugin's template renderer (`ReportsTemplate`), so messaging stays optional; a test keeps the copy identical.
