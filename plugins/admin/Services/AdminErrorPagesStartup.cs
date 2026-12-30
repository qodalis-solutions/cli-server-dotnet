using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.ErrorPages;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// Plugs the admin plugin into the plugin service <c>server.errorPages</c>: the customized pages and Maintenance (the <c>errorPages</c> section of the <c>console</c> provider),
/// the branding name as the server's name and the start address a page links to (<c>/</c> while a site or the Console redirect answers it, else the Console).
/// </summary>
internal sealed class AdminErrorPagesStartup(IServiceProvider services) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        var pages = services.GetService<QdErrorPages>();
        var console = services.GetService<AdminConfigProviders.ConsoleConfigProvider>();
        if (pages == null || console == null) return Task.CompletedTask;
        var config = services.GetRequiredService<AdminConfig>();
        var root = services.GetService<QdPluginServices>()?.Get<QdServerRoot>(QdServerRoot.Name);
        pages.Custom = console.ErrorPage;
        pages.Maintenance = console.Maintenance;
        pages.ServerName = () => config.Branding?.Name;
        pages.HomeUrl = async context =>
        {
            var baseUrl = context.Request.PathBase.Value ?? "";
            if (root?.ConsoleRedirect?.Invoke() == true) return $"{baseUrl}/";
            if (root != null && await root.OwnedAsync(context)) return $"{baseUrl}/";
            return $"{baseUrl}/qd/admin/";
        };
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
