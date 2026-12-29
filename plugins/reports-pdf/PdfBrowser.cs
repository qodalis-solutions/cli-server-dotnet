using Microsoft.Playwright;

namespace Qodalis.Server.Plugin.Reports.Pdf;

/// <summary>
/// One headless Chromium per process (launched lazily, reused, launched again when it died, closed on shutdown) and a
/// semaphore that limits the pages open at once. Every page lives in a context with JavaScript off and every network
/// request blocked: the report HTML is self-contained.
/// </summary>
public sealed class PdfBrowser(ReportsPdfOptions options) : IAsyncDisposable, IDisposable
{
    public const string InstallHelp =
        "install a browser: build the project that references the package, then run \"pwsh bin/Debug/net10.0/playwright.ps1 install chromium\" (Docker: \"install --with-deps chromium\"), "
        + "or install the distribution's chromium package (apt-get install -y chromium) and set the chromiumPath setting to its executable";

    private readonly ReportsPdfOptions _options = options.Normalized();
    private readonly SemaphoreSlim _pages = new(Math.Clamp(options.MaxConcurrent, 1, 8));
    private readonly SemaphoreSlim _launch = new(1, 1);
    private IPlaywright? _playwright;
    private IBrowser? _browser;
    private bool _closed;
    private int _active;
    private int _peak;

    public ReportsPdfOptions Options => _options;

    internal IBrowser? CurrentBrowser => _browser;

    /// <summary>Pages open right now.</summary>
    public int ActivePages => Volatile.Read(ref _active);

    /// <summary>The most pages that were open at once.</summary>
    public int PeakPages => Volatile.Read(ref _peak);

    /// <summary>The browser launches made so far (a dead browser is launched again).</summary>
    public int Launches { get; private set; }

    internal static ReportException Unavailable(string reason) =>
        ReportException.Of("format_unavailable", $"PDF and PNG export need a Chromium browser, which could not be started ({reason}): {InstallHelp}");

    private async Task<IBrowser> GetBrowserAsync()
    {
        if (_browser is { IsConnected: true } alive) return alive;
        await _launch.WaitAsync();
        try
        {
            if (_closed) throw ReportException.Of("format_unavailable", "the reports PDF plugin is shut down");
            if (_browser is { IsConnected: true } ok) return ok;
            var path = _options.ChromiumPath;
            if (path.Length > 0 && !File.Exists(path)) throw Unavailable($"chromiumPath \"{path}\" does not exist");
            try
            {
                _playwright ??= await Playwright.CreateAsync();
                _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
                {
                    Headless = true,
                    ExecutablePath = path.Length > 0 ? path : null,
                    Args = ["--disable-dev-shm-usage"],
                });
                Launches++;
                return _browser;
            }
            catch (Exception e) when (e is not ReportException)
            {
                _browser = null;
                throw Unavailable(e.Message.Split('\n')[0].Trim());
            }
        }
        finally
        {
            _launch.Release();
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> on a new page of a context with JavaScript off and every network request blocked, then
    /// closes the page. At most <c>MaxConcurrent</c> pages are open at once.
    /// </summary>
    public async Task<T> WithPageAsync<T>(Func<IPage, Task<T>> work, ViewportSize? viewport = null, float deviceScaleFactor = 1, CancellationToken cancellationToken = default)
    {
        await _pages.WaitAsync(cancellationToken);
        IBrowserContext? context = null;
        try
        {
            var peak = Interlocked.Increment(ref _active);
            int seen;
            while ((seen = Volatile.Read(ref _peak)) < peak && Interlocked.CompareExchange(ref _peak, peak, seen) != seen) { }
            var browser = await GetBrowserAsync();
            try
            {
                context = await browser.NewContextAsync(new BrowserNewContextOptions { JavaScriptEnabled = false, ViewportSize = viewport, DeviceScaleFactor = deviceScaleFactor });
                await context.RouteAsync("**/*", route => route.AbortAsync("blockedbyclient"));
                var page = await context.NewPageAsync();
                return await work(page);
            }
            catch (PlaywrightException e) when (!browser.IsConnected)
            {
                // The browser died while rendering: the next export launches a new one
                throw Unavailable(e.Message.Split('\n')[0].Trim());
            }
        }
        finally
        {
            if (context != null)
            {
                try
                {
                    await context.CloseAsync();
                }
                catch (PlaywrightException)
                {
                }
            }
            Interlocked.Decrement(ref _active);
            _pages.Release();
        }
    }

    /// <summary>For a container disposed synchronously.</summary>
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Closes the browser (on shutdown); a later export fails with <c>format_unavailable</c>.</summary>
    public async ValueTask DisposeAsync()
    {
        await _launch.WaitAsync();
        try
        {
            _closed = true;
            var browser = _browser;
            _browser = null;
            if (browser != null)
            {
                try
                {
                    await browser.CloseAsync();
                }
                catch (PlaywrightException)
                {
                }
            }
            _playwright?.Dispose();
            _playwright = null;
        }
        finally
        {
            _launch.Release();
        }
    }
}
