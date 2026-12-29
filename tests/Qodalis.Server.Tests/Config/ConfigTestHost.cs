using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Admin.Extensions;

namespace Qodalis.Server.Tests.Config;

/// <summary>A CLI server without authentication, with CORS (and optionally the admin plugin) for the config tests.</summary>
internal sealed class ConfigTestHost : IAsyncDisposable
{
    public static readonly QdConfigContext All = QdConfigContext.For(null, "api");

    private ConfigTestHost(IHost host)
    {
        Host = host;
        Client = host.GetTestClient();
    }

    public IHost Host { get; }
    public HttpClient Client { get; }

    public QdConfigService Config => Host.Services.GetRequiredService<QdConfigService>();
    public QdConfigRegistry Registry => Host.Services.GetRequiredService<QdConfigRegistry>();
    public T Service<T>() where T : notnull => Host.Services.GetRequiredService<T>();

    public static async Task<ConfigTestHost> StartAsync(Action<QdBuilder>? configure = null, bool admin = false)
    {
        var builder = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                // These hosts test the config features without sign-in; AllowAnonymousAdmin(false) tests the refusal
                qd.AllowAnonymousAdmin();
                TestMarker.Declare(qd);
                configure?.Invoke(qd);
                if (admin) qd.AddAdmin();
            }));
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.UseRouting();
                app.UseCors();
                if (admin) app.UseQodalisAdmin();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        });
        var host = new ConfigTestHost(await builder.StartAsyncOrDispose());
        await host.Config.ReadyAsync();
        return host;
    }

    /// <summary>Signs in to the admin console (password mode) and sends its token from now on.</summary>
    public async Task SignInAdminAsync()
    {
        var res = await Client.PostAsJsonAsync("/api/v1/qd/auth/login", new { username = "admin", password = "admin" });
        res.EnsureSuccessStatusCode();
        var token = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public async Task<HttpResponseMessage> GetWithOriginAsync(string path, string origin)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, path);
        req.Headers.Add("Origin", origin);
        return await Client.SendAsync(req);
    }

    public static string? AllowOrigin(HttpResponseMessage res) =>
        res.Headers.TryGetValues("Access-Control-Allow-Origin", out var values) ? values.FirstOrDefault() : null;

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
    }
}
