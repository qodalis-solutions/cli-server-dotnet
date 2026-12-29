namespace Qodalis.Server.Plugin.Reports.Pdf;

/// <summary>The settings of the PDF and PNG exporters.</summary>
public sealed class ReportsPdfOptions
{
    public static readonly string[] PageSizes = ["A4", "Letter", "A3", "Legal"];

    /// <summary>The Chromium or Chrome executable; empty: Playwright's managed Chromium (installed with its <c>playwright.ps1 install chromium</c>).</summary>
    public string ChromiumPath { get; set; } = "";

    /// <summary>Paper size of the PDF: <c>A4</c>, <c>Letter</c>, <c>A3</c> or <c>Legal</c>.</summary>
    public string PageSize { get; set; } = "A4";

    /// <summary>Print landscape instead of portrait.</summary>
    public bool Landscape { get; set; }

    /// <summary>Pages rendered at once (1-8); other exports wait for a free slot.</summary>
    public int MaxConcurrent { get; set; } = 2;

    /// <summary>The paper size in its canonical spelling (<c>a3</c> is <c>A3</c>), else null.</summary>
    public static string? NormalizePageSize(string? size) => PageSizes.FirstOrDefault(s => s.Equals(size?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>The values in range, the rest replaced by the defaults.</summary>
    internal ReportsPdfOptions Normalized() => new()
    {
        ChromiumPath = (ChromiumPath ?? "").Trim(),
        PageSize = NormalizePageSize(PageSize) ?? "A4",
        Landscape = Landscape,
        MaxConcurrent = Math.Clamp(MaxConcurrent, 1, 8),
    };
}
