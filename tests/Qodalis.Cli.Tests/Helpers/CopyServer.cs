using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Admin.Extensions;

namespace Qodalis.Cli.Tests.Helpers;

/// <summary>One copy of a server in a test: a full host with its own instance id on a transport several copies share (<see cref="CopiesHub"/>).</summary>
internal sealed class CopyServer : IAsyncDisposable
{
    private CopyServer(IHost host, string id)
    {
        Host = host;
        Id = id;
        Client = host.GetTestClient();
    }

    public IHost Host { get; }
    public string Id { get; }
    public HttpClient Client { get; }
    public T Service<T>() where T : notnull => Host.Services.GetRequiredService<T>();

    public static async Task<CopyServer> StartAsync(CopiesHub hub, string id, Action<CliBuilder>? configure = null, bool admin = false)
    {
        var builder = new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddCli(cli =>
            {
                cli.AllowAnonymousAdmin();
                TestMarker.Declare(cli);
                cli.ServerOptions.InstanceId = id;
                cli.Services.AddCliEventTransport(new CopiesHubTransport(hub));
                configure?.Invoke(cli);
                if (admin) cli.AddAdmin();
            }));
            web.Configure(app =>
            {
                app.UseWebSockets();
                app.UseRouting();
                app.UseCors();
                if (admin) app.UseQodalisAdmin();
                app.UseEndpoints(e => e.MapControllers());
                app.UseCli();
            });
        });
        return new CopyServer(await builder.StartAsyncOrDispose(), id);
    }

    public static async Task<bool> UntilAsync(Func<Task<bool>> condition, int ms = 8000)
    {
        for (var i = 0; i < ms / 20; i++)
        {
            if (await condition()) return true;
            await Task.Delay(20);
        }
        return await condition();
    }

    public static Task<bool> UntilAsync(Func<bool> condition, int ms = 8000) => UntilAsync(() => Task.FromResult(condition()), ms);

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Host.StopAsync();
        Host.Dispose();
    }
}
