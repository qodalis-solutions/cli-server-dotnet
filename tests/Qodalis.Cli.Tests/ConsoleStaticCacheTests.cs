using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Admin.Extensions;

namespace Qodalis.Cli.Tests;

/// <summary>The Console's files (contract section 12): hashed assets are kept for a year, the entry page is read again every time.</summary>
public class ConsoleStaticCacheTests
{
    [Fact]
    public async Task ConsoleAssets_AreImmutable_AndTheEntryPageIsNoCache()
    {
        var site = Path.Combine(Path.GetTempPath(), $"qcli-console-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(site, "assets"));
        await File.WriteAllTextAsync(Path.Combine(site, "index.html"), "<html>console</html>");
        await File.WriteAllTextAsync(Path.Combine(site, "assets", "index-abc123.js"), "console.log(1)");
        await File.WriteAllTextAsync(Path.Combine(site, "favicon.txt"), "icon");
        try
        {
            using var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services => services.AddControllers().AddCli(cli => cli.AddAdmin(o =>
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

            Assert.Equal("public, max-age=31536000, immutable", (await client.GetAsync("/qcli/admin/assets/index-abc123.js")).Headers.CacheControl?.ToString());
            Assert.Equal("no-cache", (await client.GetAsync("/qcli/admin/index.html")).Headers.CacheControl?.ToString());
            Assert.Equal("no-cache", (await client.GetAsync("/qcli/admin/some/page")).Headers.CacheControl?.ToString());
            Assert.Null((await client.GetAsync("/qcli/admin/favicon.txt")).Headers.CacheControl);
            await host.StopAsync();
        }
        finally
        {
            Directory.Delete(site, true);
        }
    }
}
