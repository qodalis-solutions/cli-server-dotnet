using Microsoft.AspNetCore.Http;

namespace Qodalis.Server.Plugins;

/// <summary>
/// The plugin service <c>server.hosts</c> (<see cref="Name"/>): which <c>Host</c> names this server answers. A plugin that lets people enter host names (the site plugin)
/// asks it whether a name would be refused. See <see cref="Security.QdHostPolicy"/>.
/// </summary>
public sealed class QdServerHosts(Security.QdServerOptions options, IServiceProvider services)
{
    /// <summary>The name the service is shared under.</summary>
    public const string Name = "server.hosts";

    /// <summary>True when the server has no sign-in and so answers only the host names it lists (plus loopback names and IP literals).</summary>
    public bool Enforcing => Security.QdHostPolicy.Enforcing(options, services);

    /// <summary>Whether this host name would be answered.</summary>
    public bool Knows(string host) => Security.QdHostPolicy.Knows(options, host);
}

/// <summary>
/// The plugin service <c>server.root</c> (<see cref="Name"/>): who answers <c>GET /</c>. The admin plugin sets <see cref="ConsoleRedirect"/> (its setting
/// <c>redirectRoot</c>) and asks every owner before it redirects; a plugin that serves the root (the site plugin) adds an owner that says whether it answers the request.
/// The rule does not depend on the order the plugins are mounted in.
/// </summary>
public sealed class QdServerRoot
{
    /// <summary>The name the service is shared under.</summary>
    public const string Name = "server.root";

    private readonly List<Func<HttpContext, Task<bool>>> _owners = [];

    /// <summary>Whether <c>GET /</c> goes to the Console (null: the server has no such setting).</summary>
    public Func<bool>? ConsoleRedirect { get; set; }

    /// <summary>Adds a plugin that may serve <c>/</c>.</summary>
    public void AddOwner(Func<HttpContext, Task<bool>> owner)
    {
        lock (_owners) _owners.Add(owner);
    }

    /// <summary>Whether some owner serves <c>/</c> for this request.</summary>
    public async Task<bool> OwnedAsync(HttpContext context)
    {
        Func<HttpContext, Task<bool>>[] owners;
        lock (_owners) owners = [.. _owners];
        foreach (var owner in owners)
            if (await owner(context)) return true;
        return false;
    }
}

/// <summary>Shares <see cref="QdServerHosts"/> as the plugin service <c>server.hosts</c> once the server starts (it needs the finished service provider).</summary>
internal sealed class QdServerHostsStartup(QdServerHosts hosts, QdPluginServices plugins) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        plugins.Set(QdServerHosts.Name, hosts);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
