using System.Net;
using Microsoft.Playwright;

namespace Qodalis.Server.Plugin.Reports.Pdf;

/// <summary>
/// <c>pdf</c>: the HTML export printed by Chromium (page size, orientation, a header with the title, a footer with the run
/// time and page numbers). <c>pageSize=</c> and <c>landscape=</c> on one export override the settings.
/// </summary>
public sealed class PdfReportExporter(PdfBrowser browser) : IReportExporter
{
    private static readonly HtmlReportExporter Html = new();

    public string Format => "pdf";
    public string Title => "PDF";
    public string ContentType => "application/pdf";
    public string Extension => "pdf";

    /// <summary>Page size and orientation: the settings, overridden per export by <c>pageSize</c> and <c>landscape</c>.</summary>
    internal static (string PageSize, bool Landscape) PageOptions(ReportsPdfOptions settings, ReportExportOptions options)
    {
        var size = settings.PageSize;
        if (options.GetValueOrDefault("pageSize") is { } given)
        {
            size = ReportsPdfOptions.NormalizePageSize(given.ToString())
                ?? throw ReportException.Of("invalid_parameter", $"pageSize must be one of {string.Join(", ", ReportsPdfOptions.PageSizes)}", ("parameter", "pageSize"));
        }
        var landscape = options.TryGetValue("landscape", out var l) && l != null ? l is true || l is "true" or "1" : settings.Landscape;
        return (size, landscape);
    }

    private const string Font = "font:8px system-ui,-apple-system,'Segoe UI',Roboto,sans-serif;color:#6b7280";

    internal static string HeaderTemplate(string title) =>
        $"<div style=\"width:100%;padding:0 12mm;{Font};white-space:nowrap;overflow:hidden;text-overflow:ellipsis\">{WebUtility.HtmlEncode(title)}</div>";

    internal static string FooterTemplate(ReportRun run)
    {
        var when = $"{ReportsFormat.DateValue(run.StartedAt, "datetime", run.TimeZone)} ({run.TimeZone})";
        return $"<div style=\"width:100%;padding:0 12mm;{Font};display:flex;justify-content:space-between\"><span>Run {WebUtility.HtmlEncode(when)}</span><span>Page <span class=\"pageNumber\"></span> of <span class=\"totalPages\"></span></span></div>";
    }

    public async Task<byte[]> ExportAsync(ReportRun run, ReportDefinition definition, ReportExportOptions options, CancellationToken cancellationToken = default)
    {
        var (pageSize, landscape) = PageOptions(browser.Options, options);
        var html = System.Text.Encoding.UTF8.GetString(await Html.ExportAsync(run, definition, options, cancellationToken));
        return await browser.WithPageAsync(async page =>
        {
            await page.SetContentAsync(html, new PageSetContentOptions { WaitUntil = WaitUntilState.Load });
            return await page.PdfAsync(new PagePdfOptions
            {
                Format = pageSize,
                Landscape = landscape,
                PrintBackground = true,
                DisplayHeaderFooter = true,
                HeaderTemplate = HeaderTemplate(run.ReportTitle),
                FooterTemplate = FooterTemplate(run),
                Margin = new Margin { Top = "18mm", Bottom = "16mm", Left = "12mm", Right = "12mm" },
            });
        }, cancellationToken: cancellationToken);
    }
}

/// <summary><c>png</c>: one chart block (<c>block=</c>), its SVG screenshotted by Chromium at 2x scale.</summary>
public sealed class PngReportExporter(PdfBrowser browser) : IReportExporter
{
    public const int Width = 800;
    public const int Height = 420;

    /// <summary>The image is drawn at this device scale (a 1600 x 840 image of the 800 x 420 chart).</summary>
    public const int Scale = 2;

    public string Format => "png";
    public string Title => "PNG";
    public string ContentType => "image/png";
    public string Extension => "png";

    private static ReportBlock ChartBlock(ReportDefinition definition, ReportExportOptions options)
    {
        var id = options.Block;
        var chartBlocks = definition.Blocks.Where(b => b.Type == "chart").ToList();
        var block = id != null ? definition.Blocks.FirstOrDefault(b => b.Id == id) : chartBlocks.Count == 1 ? chartBlocks[0] : null;
        if (block == null || block.Type != "chart")
            throw ReportException.Of(id != null ? "not_found" : "invalid_parameter", id != null ? $"the chart block \"{id}\" does not exist" : "block= is required: the report has several chart blocks", ("parameter", "block"));
        return block;
    }

    public async Task<byte[]> ExportAsync(ReportRun run, ReportDefinition definition, ReportExportOptions options, CancellationToken cancellationToken = default)
    {
        var block = ChartBlock(definition, options);
        if (!run.Charts.TryGetValue(block.Id, out var data)) throw ReportException.Of("not_found", $"the chart \"{block.Id}\" has no data in this run");
        var c = block.Chart!;
        var svg = ReportsSvg.Render(data, new ChartSvgOptions { Width = Width, Height = Height, Title = block.Title, Format = c.YFormat, Format2 = c.Y2Format, Stacked = c.Stacked == true, Horizontal = c.Horizontal == true, Percent = c.Percent == true, TimeZone = run.TimeZone });
        var html = $"<!doctype html><html><head><meta charset=\"utf-8\"><style>html,body{{margin:0;padding:0;background:#fff}}svg{{display:block}}</style></head><body>{svg}</body></html>";
        return await browser.WithPageAsync(async page =>
        {
            await page.SetContentAsync(html, new PageSetContentOptions { WaitUntil = WaitUntilState.Load });
            return await page.ScreenshotAsync(new PageScreenshotOptions { Type = ScreenshotType.Png, OmitBackground = false, Clip = new Clip { X = 0, Y = 0, Width = Width, Height = Height } });
        }, new ViewportSize { Width = Width, Height = Height }, Scale, cancellationToken);
    }
}
