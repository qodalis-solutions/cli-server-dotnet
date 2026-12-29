# Qodalis.Server.Plugin.Reports.Pdf

PDF (`pdf`) and PNG (`png`) export for the [reports plugin](../reports/README.md) of the Qodalis CLI server, through headless
Chromium ([Microsoft.Playwright](https://playwright.dev/dotnet/)).

```bash
dotnet add package Qodalis.Server.Plugin.Reports
dotnet add package Qodalis.Server.Plugin.Reports.Pdf
```

```csharp
qd.AddReportsPdf(o => { o.PageSize = "Letter"; o.MaxConcurrent = 2; });   // or qd.AddPlugin<ReportsPdfPluginEntry>() (after reports, order 71)
```

The reports plugin picks up every `IReportExporter` in the services, so `pdf` and `png` show up in `reports export --format pdf`
and in the API once the package is added.

- **`pdf`**: the reports plugin's HTML export printed by Chromium: page size and orientation, backgrounds, a header with the
  report title, a footer with the run time and `Page x of y`. `pageSize=` and `landscape=` on a download override the settings.
- **`png`**: one chart block (`block=`; optional when the report has one chart), the chart's SVG screenshotted at 2x
  (an 800 x 420 chart is a 1600 x 840 image).

## Settings

`ReportsPdfOptions` in code, or the plugin's settings (`chromiumPath`, `pageSize`, `landscape`, `maxConcurrent`) when it is added as a plugin; they are read while the server starts.

| Key | Default | Meaning |
|---|---|---|
| `chromiumPath` | `""` | The Chromium or Chrome executable; empty: Playwright's managed Chromium |
| `pageSize` | `A4` | `A4`, `Letter`, `A3` or `Legal` |
| `landscape` | `false` | Landscape instead of portrait |
| `maxConcurrent` | `2` | Pages rendered at once (1-8); other exports wait for a free slot |

## Installing a browser

The package does **not** download a browser. Microsoft.Playwright ships a script that does, and it needs PowerShell (`pwsh`).
The package version decides which Chromium revision the managed browser is (1.66: revision 1260, Chrome 161):

```bash
# Playwright's managed Chromium: the script is copied next to your build output (the cache of the user that runs the server)
dotnet build
pwsh bin/Debug/net10.0/playwright.ps1 install chromium
# Docker / a slim Linux image: also the system libraries Chromium needs
pwsh bin/Release/net10.0/playwright.ps1 install --with-deps chromium
# or the distribution's package, then set chromiumPath to its executable
apt-get install -y chromium        # /usr/bin/chromium
```

Without `pwsh`, run the Node CLI once (`npx playwright-core install chromium`, any Playwright 1.66 gives revision 1260) or point `chromiumPath`
at a Chromium or Chrome you have: Playwright drives it through the DevTools protocol, and a browser of a nearby revision works
(a different major version may misbehave). On a machine whose `~/.cache/ms-playwright` (Linux) or `~/Library/Caches/ms-playwright` (macOS) already holds the right revision, nothing is needed.

Without a browser (or with a wrong `chromiumPath`) an export answers `400` with code `format_unavailable` and a message
that says how to install one; the rest of the server is not affected.

## How it runs

One browser per process, launched with the first export and reused (launched again if it died), closed when the host stops.
Each export opens a page in a fresh context with **JavaScript disabled and every network request blocked** (the report HTML is
self-contained), prints or screenshots it, and closes it. At most `maxConcurrent` pages are open at once.
