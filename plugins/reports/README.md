# Qodalis.Cli.Plugin.Reports

Reports for a CLI server: define a report once (where the data comes from, its parameters, how it is shown), then view it, download it and send it on a schedule. Contract: `web-cli/docs/superpowers/specs/2026-12-19-reports-plugin-design.md`.

This package holds the **engine** so far: the report model, definition and parameter validation (presets, `from..to` ranges), the visual query builder compiled to SQL for PostgreSQL, SQL Server, MySQL and SQLite, the run engine (datasets in parallel, stats with previous period and sparklines, chart data computed on the server, text blocks), the SVG chart renderer and the csv, json, html and svg exporters. The plugin entry, API, storage, schedules, terminal commands and MCP tools come on top of it.

- **Same results on every server**: the SQL the builder emits, the chart data, the parameter presets and the CSV bytes are pinned by the shared vectors `2026-12-19-reports-vectors.json`, which the Node, Python and .NET servers all run.
- **Text blocks** use a copy of the messaging plugin's template renderer (`ReportsTemplate`), so messaging stays optional; a test keeps the copy identical.
