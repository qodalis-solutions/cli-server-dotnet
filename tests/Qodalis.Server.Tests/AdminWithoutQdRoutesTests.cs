using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The admin console is not served without CLI routes: its API is gone.</summary>
public class AdminWithoutQdRoutesTests
{
    [Fact]
    public async Task UseQodalisAdmin_WithoutQdRoutes_ServesNothing_AndWarns()
    {
        var logs = new CapturingLoggerProvider();
        var site = Path.Combine(Path.GetTempPath(), $"qd-admin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(site);
        await File.WriteAllTextAsync(Path.Combine(site, "index.html"), "<html>admin</html>");
        try
        {
            using var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(services =>
                {
                    services.AddSingleton<ILoggerProvider>(logs);
                    services.AddControllers().AddQd(qd =>
                    {
                        qd.WithoutQdRoutes();
                        qd.AddAdmin(o => o.ConsolePath = site);
                    });
                });
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseQodalisAdmin();
                    app.UseEndpoints(e => e.MapControllers());
                });
            }).StartAsyncOrDispose();
            var client = host.GetTestClient();

            Assert.Equal(404, (int)(await client.GetAsync("/qd/admin")).StatusCode);
            Assert.Equal(404, (int)(await client.GetAsync("/qd/admin/theme.json")).StatusCode);
            Assert.Equal(404, (int)(await client.GetAsync("/api/v1/qd/status")).StatusCode);
            Assert.Single(logs.Messages, m => m == "[qd] the CLI routes are turned off (WithoutQdRoutes); the Qodalis Console is not served");
            await host.StopAsync();
        }
        finally
        {
            Directory.Delete(site, true);
        }
    }
}
