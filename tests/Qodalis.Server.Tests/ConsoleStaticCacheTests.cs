using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;

namespace Qodalis.Server.Tests;

/// <summary>The Console's files (contract section 12): hashed assets are kept for a year, the entry page is read again every time.</summary>
public class ConsoleStaticCacheTests
{
    [Fact]
    public async Task ConsoleAssets_AreImmutable_AndTheEntryPageIsNoCache()
    {
        var site = Path.Combine(Path.GetTempPath(), $"qd-console-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(site, "assets"));
        await File.WriteAllTextAsync(Path.Combine(site, "index.html"), "<html>console</html>");
        await File.WriteAllTextAsync(Path.Combine(site, "assets", "index-abc123.js"), "console.log(1)");
        await File.WriteAllTextAsync(Path.Combine(site, "favicon.txt"), "icon");
        try
        {
            using var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services => services.AddControllers().AddQd(qd => qd.AddAdmin(o =>
                {
                    o.ConsolePath = site;
                    o.JwtSecret = "console-static-cache-test-secret-long-enough";
                })));
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseQodalisAdmin();
                    app.UseEndpoints(e => e.MapControllers());
                });
            }).StartAsyncOrDispose();
            var client = host.GetTestClient();

            Assert.Equal("public, max-age=31536000, immutable", (await client.GetAsync("/qd/admin/assets/index-abc123.js")).Headers.CacheControl?.ToString());
            Assert.Equal("no-cache", (await client.GetAsync("/qd/admin/index.html")).Headers.CacheControl?.ToString());
            Assert.Equal("no-cache", (await client.GetAsync("/qd/admin/some/page")).Headers.CacheControl?.ToString());
            Assert.Null((await client.GetAsync("/qd/admin/favicon.txt")).Headers.CacheControl);
            await host.StopAsync();
        }
        finally
        {
            Directory.Delete(site, true);
        }
    }
}
