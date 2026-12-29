using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Reports.Pdf;
using Qodalis.Server.Plugins;
using Xunit.Abstractions;

namespace Qodalis.Server.Tests;

public partial class ReportsPdfTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-19T10:30:00Z");

    private static ReportDefinition Def() => new()
    {
        Id = "sales",
        Title = "Quarterly Sales Overview",
        Origin = "code",
        Version = 1,
        Datasets = [new ReportDataset { Id = "orders", Source = new ReportDatasetSource { Provider = "code", Source = "h" } }],
        Blocks =
        [
            new ReportBlock { Id = "trend", Type = "chart", Dataset = "orders", Title = "Orders per day", Chart = new ReportChart { Kind = "bar", X = "day", Series = [new ReportChartSeries { Column = "n" }] } },
            new ReportBlock { Id = "table", Type = "table", Dataset = "orders" },
        ],
    };

    private static Task<ReportRun> MakeRun(ReportDefinition? def = null) => ReportsRunEngine.Run(new RunReportOptions
    {
        Definition = def ?? Def(),
        Now = Now,
        MaxRows = 100,
        TimeoutMs = 5000,
        ExecuteDataset = (_, _, _, _) => Task.FromResult(ExecutedDataset.Of(["day", "n"], ["2026-12-14", 3L], ["2026-12-15", 5L], ["2026-12-16", 2L])),
    });

    // --- A Chromium for the browser tests: QD_TEST_CHROMIUM, else the newest one in Playwright's cache; none: those tests return early ---

    private static readonly Lazy<string?> Chromium = new(FindChromium);

    private static string? FindChromium()
    {
        var env = Environment.GetEnvironmentVariable("QD_TEST_CHROMIUM");
        if (!string.IsNullOrWhiteSpace(env)) return File.Exists(env) ? env : null;
        var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), OperatingSystem.IsMacOS() ? "Library/Caches/ms-playwright" : OperatingSystem.IsWindows() ? "AppData/Local/ms-playwright" : ".cache/ms-playwright");
        if (!Directory.Exists(cache)) return null;
        foreach (var kind in new[] { "chromium_headless_shell", "chromium" })
        {
            foreach (var dir in Directory.GetDirectories(cache, $"{kind}-*").OrderByDescending(d => int.TryParse(Path.GetFileName(d).Split('-').Last(), out var r) ? r : 0))
            {
                var exe = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                    .FirstOrDefault(f => Path.GetFileName(f) is "chrome-headless-shell" or "chrome" or "Chromium" or "headless_shell" && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(f) & UnixFileMode.UserExecute) != 0));
                if (exe != null) return exe;
            }
        }
        return null;
    }

    /// <summary>A browser for a test, or null (with a note in the test output): in xunit 2.5 a test cannot skip itself, so it returns.</summary>
    private PdfBrowser? Browser(int maxConcurrent = 2, bool landscape = false, string pageSize = "A4")
    {
        if (Chromium.Value is not { } path)
        {
            output.WriteLine("SKIPPED: no Chromium found (set QD_TEST_CHROMIUM or install one into Playwright's cache)");
            return null;
        }
        return new PdfBrowser(new ReportsPdfOptions { ChromiumPath = path, MaxConcurrent = maxConcurrent, Landscape = landscape, PageSize = pageSize });
    }

    // --- Without a browser ---

    [Fact]
    public void Options_DefaultsAndNormalization()
    {
        var o = new ReportsPdfOptions();
        Assert.Equal(("", "A4", false, 2), (o.ChromiumPath, o.PageSize, o.Landscape, o.MaxConcurrent));
        var n = new PdfBrowser(new ReportsPdfOptions { ChromiumPath = "  /x  ", PageSize = "letter", MaxConcurrent = 99 }).Options;
        Assert.Equal(("/x", "Letter", 8), (n.ChromiumPath, n.PageSize, n.MaxConcurrent));
        n = new PdfBrowser(new ReportsPdfOptions { PageSize = "B5", MaxConcurrent = 0 }).Options;
        Assert.Equal(("A4", 1), (n.PageSize, n.MaxConcurrent));
    }

    [Fact]
    public void PageOptions_TheSettings_OverriddenPerExport()
    {
        var settings = new ReportsPdfOptions { PageSize = "Letter", Landscape = true };
        Assert.Equal(("Letter", true), PdfReportExporter.PageOptions(settings, new ReportExportOptions()));
        Assert.Equal(("A3", false), PdfReportExporter.PageOptions(settings, new ReportExportOptions { ["pageSize"] = "a3", ["landscape"] = "false" }));
        Assert.Equal(("Letter", true), PdfReportExporter.PageOptions(settings, new ReportExportOptions { ["landscape"] = "1" }));
        Assert.Equal(("Legal", true), PdfReportExporter.PageOptions(settings, new ReportExportOptions { ["pageSize"] = "LEGAL", ["landscape"] = true }));
        var e = Assert.Throws<ReportException>(() => PdfReportExporter.PageOptions(settings, new ReportExportOptions { ["pageSize"] = "B5" }));
        Assert.Equal(("invalid_parameter", 400), (e.Code, e.Status));
    }

    [Fact]
    public void Templates_EscapeTheTitleAndCarryTheRunTimeAndPageNumbers()
    {
        Assert.Contains("a &lt;b&gt; &amp; c", PdfReportExporter.HeaderTemplate("a <b> & c"));
        var run = new ReportRun { StartedAt = "2026-12-19T10:30:00Z", TimeZone = "Europe/Chisinau" };
        var footer = PdfReportExporter.FooterTemplate(run);
        Assert.Contains("Run 2026-12-19 12:30 (Europe/Chisinau)", footer);
        Assert.Contains("class=\"pageNumber\"", footer);
        Assert.Contains("class=\"totalPages\"", footer);
    }

    [Fact]
    public async Task ABadChromiumPath_AnswersFormatUnavailable_WithTheInstallHelp()
    {
        var path = Path.Combine(Path.GetTempPath(), "no-such-chromium");
        await using var browser = new PdfBrowser(new ReportsPdfOptions { ChromiumPath = path });
        var run = await MakeRun();
        foreach (IReportExporter exporter in new IReportExporter[] { new PdfReportExporter(browser), new PngReportExporter(browser) })
        {
            var e = await Assert.ThrowsAsync<ReportException>(() => exporter.ExportAsync(run, Def(), new ReportExportOptions()));
            Assert.Equal(("format_unavailable", 400), (e.Code, e.Status));
            Assert.Contains("no-such-chromium", e.Message);
            Assert.Contains("chromiumPath", e.Message);
            Assert.Contains("playwright.ps1 install chromium", e.Message);
        }
        Assert.Equal(0, browser.Launches);
    }

    [Fact]
    public async Task AFileThatIsNotABrowser_AnswersFormatUnavailable_AndNoPageStaysOpen()
    {
        var file = typeof(ReportsPdfTests).Assembly.Location;
        await using var browser = new PdfBrowser(new ReportsPdfOptions { ChromiumPath = file });
        var run = await MakeRun();
        var e = await Assert.ThrowsAsync<ReportException>(() => new PdfReportExporter(browser).ExportAsync(run, Def(), new ReportExportOptions()));
        Assert.Equal("format_unavailable", e.Code);
        Assert.Equal(0, browser.ActivePages);
    }

    [Fact]
    public async Task ADisposedBrowser_RefusesWithFormatUnavailable()
    {
        var browser = new PdfBrowser(new ReportsPdfOptions());
        await browser.DisposeAsync();
        var run = await MakeRun();
        var e = await Assert.ThrowsAsync<ReportException>(() => new PdfReportExporter(browser).ExportAsync(run, Def(), new ReportExportOptions()));
        Assert.Equal("format_unavailable", e.Code);
        Assert.Contains("shut down", e.Message);
    }

    [Fact]
    public async Task ABadPageSize_AnUnknownOrMissingChartBlock_AreRejectedBeforeTheBrowserStarts()
    {
        await using var browser = new PdfBrowser(new ReportsPdfOptions { ChromiumPath = "/nope" });
        var run = await MakeRun();
        var e = await Assert.ThrowsAsync<ReportException>(() => new PdfReportExporter(browser).ExportAsync(run, Def(), new ReportExportOptions { ["pageSize"] = "B5" }));
        Assert.Equal("invalid_parameter", e.Code);
        var png = new PngReportExporter(browser);
        e = await Assert.ThrowsAsync<ReportException>(() => png.ExportAsync(run, Def(), new ReportExportOptions { Block = "nope" }));
        Assert.Equal("not_found", e.Code);
        var two = Def();
        two.Blocks.Add(new ReportBlock { Id = "second", Type = "chart", Dataset = "orders", Chart = new ReportChart { Kind = "line", X = "day", Series = [new ReportChartSeries { Column = "n" }] } });
        e = await Assert.ThrowsAsync<ReportException>(() => png.ExportAsync(run, two, new ReportExportOptions()));
        Assert.Equal("invalid_parameter", e.Code);
        e = await Assert.ThrowsAsync<ReportException>(() => png.ExportAsync(run, Def(), new ReportExportOptions { Block = "table" }));
        Assert.Equal("not_found", e.Code);
        Assert.Equal(0, browser.Launches);
    }

    [Fact]
    public void TheExportersDescribeThemselves()
    {
        var browser = new PdfBrowser(new ReportsPdfOptions());
        var pdf = new PdfReportExporter(browser);
        var png = new PngReportExporter(browser);
        Assert.Equal(("pdf", "pdf", "application/pdf"), (pdf.Format, pdf.Extension, pdf.ContentType));
        Assert.Equal(("png", "png", "image/png"), (png.Format, png.Extension, png.ContentType));
        Assert.Equal(1600, PngReportExporter.Width * PngReportExporter.Scale);
        Assert.Equal(840, PngReportExporter.Height * PngReportExporter.Scale);
    }

    [Fact]
    public void AddReportsPdf_RegistersTheTwoExportersAndTheBrowserOnce_AndTheEntryDeclaresItself()
    {
        var qd = new QdBuilder(new ServiceCollection());
        qd.AddReportsPdf(o => o.PageSize = "Legal").AddReportsPdf();
        Assert.Equal(2, qd.Services.Count(d => d.ServiceType == typeof(IReportExporter)));
        using var provider = qd.Services.BuildServiceProvider();
        Assert.Equal(new[] { "pdf", "png" }, provider.GetServices<IReportExporter>().Select(e => e.Format).ToArray());
        Assert.Equal("Legal", provider.GetRequiredService<PdfBrowser>().Options.PageSize);

        Assert.Equal("*", new ReportsPdfPluginEntry().Requires!["reports"]);
        Assert.Equal(new[] { "chromiumPath", "pageSize", "landscape", "maxConcurrent" }, ReportsPdfPluginEntry.Settings.Select(s => s.Key).ToArray());
        var attr = (QdPluginAttribute)Attribute.GetCustomAttribute(typeof(PdfBrowser).Assembly, typeof(QdPluginAttribute))!;
        Assert.Equal(("reports-pdf", 71), (attr.Id, attr.Order));
    }

    // --- With Chromium ---

    [GeneratedRegex(@"MediaBox \[0 0 ([\d.]+) ([\d.]+)\]")]
    private static partial Regex MediaBoxPattern();

    private static (double W, double H) MediaBox(byte[] pdf)
    {
        var m = MediaBoxPattern().Match(Encoding.Latin1.GetString(pdf));
        Assert.True(m.Success, "no MediaBox");
        return (double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Pdf_APdfOnA4Portrait_TitledLikeTheReport()
    {
        await using var browser = Browser();
        if (browser == null) return;
        var buf = await new PdfReportExporter(browser).ExportAsync(await MakeRun(), Def(), new ReportExportOptions());
        Assert.Equal("%PDF-", Encoding.Latin1.GetString(buf, 0, 5));
        Assert.True(buf.Length > 2000);
        var (w, h) = MediaBox(buf);
        Assert.InRange(w, 595, 597);
        Assert.InRange(h, 842, 844);
        // the document info carries the HTML title (UTF-16BE, hex or literal)
        var text = Encoding.Latin1.GetString(buf);
        var hex = Regex.Match(text, @"/Title\s*<([0-9A-Fa-f]+)>");
        var title = hex.Success ? Encoding.BigEndianUnicode.GetString(Convert.FromHexString(hex.Groups[1].Value)).TrimStart('﻿') : Regex.Match(text, @"/Title\s*\(((?:\\.|[^)])*)\)").Groups[1].Value.Replace("\0", "").Replace("þÿ", "");
        Assert.Equal("Quarterly Sales Overview", title);
    }

    [Fact]
    public async Task Pdf_PageSizeAndLandscape_FromTheSettings_AndPerExport()
    {
        await using var browser = Browser(landscape: true, pageSize: "Letter");
        if (browser == null) return;
        var exporter = new PdfReportExporter(browser);
        var run = await MakeRun();
        var (lw, lh) = MediaBox(await exporter.ExportAsync(run, Def(), new ReportExportOptions()));
        Assert.InRange(lw, 791, 793);
        Assert.InRange(lh, 611, 613);
        var (aw, ah) = MediaBox(await exporter.ExportAsync(run, Def(), new ReportExportOptions { ["pageSize"] = "a3", ["landscape"] = "false" }));
        Assert.InRange(aw, 840, 845);
        Assert.InRange(ah, 1188, 1193);
    }

    [Fact]
    public async Task Exports_RunAtMostMaxConcurrentAtOnce_AndReuseOneBrowser()
    {
        await using var browser = Browser(maxConcurrent: 1);
        if (browser == null) return;
        var exporter = new PdfReportExporter(browser);
        var run = await MakeRun();
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => exporter.ExportAsync(run, Def(), new ReportExportOptions())));
        foreach (var r in results) Assert.Equal("%PDF", Encoding.Latin1.GetString(r, 0, 4));
        Assert.Equal(1, browser.PeakPages);
        Assert.Equal(1, browser.Launches);
        Assert.Equal(0, browser.ActivePages);
    }

    [Fact]
    public async Task Exports_WithTwoSlots_NeverHaveMoreThanTwoPagesOpen()
    {
        await using var browser = Browser(maxConcurrent: 2);
        if (browser == null) return;
        var png = new PngReportExporter(browser);
        var run = await MakeRun();
        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => png.ExportAsync(run, Def(), new ReportExportOptions())));
        Assert.InRange(browser.PeakPages, 1, 2);
        Assert.Equal(1, browser.Launches);
    }

    [Fact]
    public async Task ADeadBrowser_IsLaunchedAgainByTheNextExport()
    {
        await using var browser = Browser();
        if (browser == null) return;
        var exporter = new PngReportExporter(browser);
        var run = await MakeRun();
        await exporter.ExportAsync(run, Def(), new ReportExportOptions());
        await browser.CurrentBrowser!.CloseAsync();
        var buf = await exporter.ExportAsync(run, Def(), new ReportExportOptions());
        Assert.Equal(0x89, buf[0]);
        Assert.Equal(2, browser.Launches);
    }

    [Fact]
    public async Task Png_TheChartAsAPngOfTheChartSizeAt2x()
    {
        await using var browser = Browser();
        if (browser == null) return;
        var buf = await new PngReportExporter(browser).ExportAsync(await MakeRun(), Def(), new ReportExportOptions { Block = "trend" });
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }, buf[..8]);
        Assert.Equal((uint)(PngReportExporter.Width * PngReportExporter.Scale), System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(16)));
        Assert.Equal((uint)(PngReportExporter.Height * PngReportExporter.Scale), System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(20)));
        // a single chart block needs no block option
        var again = await new PngReportExporter(browser).ExportAsync(await MakeRun(), Def(), new ReportExportOptions());
        Assert.Equal("PNG", Encoding.Latin1.GetString(again, 1, 3));
    }

    [Fact]
    public async Task APageRunsNoScript_AndNoNetworkRequestEverLeaves()
    {
        await using var browser = Browser();
        if (browser == null) return;
        var hits = 0;
        using var listener = new HttpListener();
        var port = FreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync();
                    Interlocked.Increment(ref hits);
                    ctx.Response.StatusCode = 200;
                    ctx.Response.Close();
                }
                catch (Exception)
                {
                    return;
                }
            }
        });
        var failed = new List<string>();
        var (title, text) = await browser.WithPageAsync(async page =>
        {
            page.RequestFailed += (_, r) => failed.Add(r.Url);
            await page.SetContentAsync($"<!doctype html><html><body><img src=\"http://127.0.0.1:{port}/x.png\"><link rel=\"stylesheet\" href=\"http://127.0.0.1:{port}/s.css\"><script>document.title=\"ran\"</script><p id=\"p\">hi</p></body></html>");
            await Task.Delay(300);
            return (await page.TitleAsync(), await page.Locator("#p").TextContentAsync());
        });
        // Closed once, by the using: Stop followed by Dispose makes the listener bind its port again to drop the prefix, and that fails when anything took the port in between
        Assert.Equal("hi", text);
        Assert.NotEqual("ran", title);
        Assert.Equal(0, Volatile.Read(ref hits));
        Assert.Contains(failed, u => u.Contains($":{port}/x.png"));
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
