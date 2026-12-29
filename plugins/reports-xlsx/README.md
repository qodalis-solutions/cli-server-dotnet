# Qodalis.Server.Plugin.Reports.Xlsx

Excel (`xlsx`) export for the [reports plugin](../reports/README.md) of the Qodalis CLI server, built with [ClosedXML](https://github.com/ClosedXML/ClosedXML).

```bash
dotnet add package Qodalis.Server.Plugin.Reports
dotnet add package Qodalis.Server.Plugin.Reports.Xlsx
```

```csharp
qd.AddReportsXlsx();   // or qd.AddPlugin<ReportsXlsxPluginEntry>(); registers after reports (order 71)
```

The reports plugin picks up every `IReportExporter` in the services, so the format shows up in `reports export --format xlsx`
and in the API once the package is added. The workbook:

- a first **Summary** sheet: title, run time, time zone, status, the parameters, the stats (value and change) and a note listing the charts (charts are not drawn: use the HTML, PDF or PNG export);
- one sheet per dataset: a bold, frozen header of the column labels, an autofilter, column widths, typed cells (numbers, booleans, dates) and number formats; a failed dataset is a sheet with its error.

Rules:

- `percent` values are percentages already (25 = 25 %): the cell keeps 25 with the format `#,##0.0"%"`; a stat's `change` is a fraction (`+0.0%`).
- Dates and datetimes hold the wall-clock time of the run's time zone (a workbook has no zone); durations are a fraction of a day with `[h]:mm:ss`.
- Integers above 2^53 that arrive as text stay text.
- A string is always a string: a value starting with `=`, `+`, `-` or `@` is stored as text, never as a formula.
- Sheet names follow Excel's rules (31 characters, no `[]:*?/\`, unique ignoring case).
