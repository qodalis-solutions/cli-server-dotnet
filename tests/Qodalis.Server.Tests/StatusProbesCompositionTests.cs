using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;
using Qodalis.Server.Plugin.Users.Extensions;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>GET /status/live</c> and <c>/status/ready</c> need no sign-in on every server composition (contract 29.1), also behind the admin
/// plugin's own guard over <c>/api/v1/qd/status*</c> and the users plugin's; <c>/status/copies</c> and <c>/status</c> keep their guards.
/// </summary>
public sealed class StatusProbesCompositionTests
{
    private const string V1 = "/api/v1/qd";

    private static async Task<IHost> StartAsync(bool users, bool admin)
    {
        var builder = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                if (users) qd.AddUsers(o => o.DefaultAdminPassword = "root-pass-123");
                if (admin) qd.AddAdmin(o =>
                {
                    o.Username = "admin";
                    o.Password = "admin-pass";
                    o.JwtSecret = "status-probes-test-secret-long-enough-for-hmac-sha";
                });
            }));
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.UseRouting();
                if (users) app.UseQodalisUsers();
                if (admin) app.UseQodalisAdmin();
                app.UseAuthorization();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        });
        return await builder.StartAsyncOrDispose();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task LiveAndReady_AnswerWithoutCredentials_CopiesAndStatusKeepTheirGuards(bool users, bool admin)
    {
        using var host = await StartAsync(users, admin);
        var client = host.GetTestClient();

        var live = await client.GetAsync($"{V1}/status/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal("""{"status":"ok"}""", await live.Content.ReadAsStringAsync());

        // HEAD answers like GET without a body (section 32)
        var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{V1}/status/live"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);

        var ready = HttpStatusCode.ServiceUnavailable;
        for (var i = 0; i < 100 && ready != HttpStatusCode.OK; i++)
        {
            ready = (await client.GetAsync($"{V1}/status/ready")).StatusCode;
            if (ready != HttpStatusCode.OK) await Task.Delay(50);
        }
        Assert.Equal(HttpStatusCode.OK, ready);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"{V1}/status/ready"))).StatusCode);

        if (users || admin)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{V1}/status/copies")).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"{V1}/status")).StatusCode);
        }
    }
}
