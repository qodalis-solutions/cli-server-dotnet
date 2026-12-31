using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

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

/// <summary>
/// The plugin service <c>server.mounts</c> (<see cref="Name"/>): the first path segments this server really answers (Node: <c>server.mounts</c>). A plugin that gives the
/// root of the host to content (the site plugin) refuses theme pages and links under them. Nothing is cached: the list is built on every call, because controllers and
/// plugins register late. It holds the always-served prefixes (<c>api</c>, <c>ws</c>, <c>qd</c>, <c>assets</c>), the literal first segment of every action and endpoint route,
/// the public routes of the plugins, the prefixes of the Console modules and what a plugin adds with <see cref="Add"/> (the admin plugin adds the Console's prefix). Middleware that answers a path without a route (Swagger, health checks, <c>wwwroot</c>, a path base) is not seen: it must call <see cref="Add"/> itself.
/// </summary>
public sealed class QdServerMounts(IServiceProvider services)
{
    /// <summary>The name the service is shared under.</summary>
    public const string Name = "server.mounts";

    private static readonly string[] Fixed = ["api", "ws", "qd", "assets"];
    private readonly List<Func<IEnumerable<string>>> _providers = [];

    /// <summary>Adds a source of mounted paths (<c>/qd/admin</c>, a public prefix), asked on every call to <see cref="Segments"/>, so a setting that moves the mount applies at once.</summary>
    public void Add(Func<IEnumerable<string>> paths)
    {
        lock (_providers) _providers.Add(paths);
    }

    /// <summary>The first path segments (lower case, no slashes), without duplicates.</summary>
    public IReadOnlyList<string> Segments()
    {
        var all = new HashSet<string>(Fixed, StringComparer.Ordinal);
        void Take(string? path)
        {
            var first = FirstSegment(path);
            if (first != null) all.Add(first);
        }
        foreach (var d in services.GetService<IActionDescriptorCollectionProvider>()?.ActionDescriptors.Items ?? [])
            Take(d.AttributeRouteInfo?.Template);
        foreach (var source in services.GetServices<EndpointDataSource>())
            foreach (var endpoint in source.Endpoints)
                if (endpoint is RouteEndpoint route) Take(route.RoutePattern.RawText);
        foreach (var rule in services.GetService<Security.QdServerOptions>()?.RoutePermissions.ToArray() ?? [])
            if (rule.Public) Take(rule.Path);
        Func<IEnumerable<string>>[] providers;
        lock (_providers) providers = [.. _providers];
        foreach (var provider in providers)
            foreach (var path in provider()) Take(path);
        return [.. all];
    }

    /// <summary>The first segment of a route template or path, when it is a literal (not a parameter or a catch-all).</summary>
    internal static string? FirstSegment(string? path)
    {
        // "~/shop/x" is the route written from the root, past the controller's own prefix: its first segment is "shop"
        if (path != null && path.StartsWith("~/", StringComparison.Ordinal)) path = path[1..];
        var first = path?.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split('?')[0];
        if (string.IsNullOrEmpty(first) || first.StartsWith('{') || first.StartsWith('*') || first.StartsWith('~') || first.Contains('{')) return null;
        return first.ToLowerInvariant();
    }
}

/// <summary>Shares <see cref="QdServerMounts"/> as the plugin service <c>server.mounts</c> once the server starts.</summary>
internal sealed class QdServerMountsStartup(QdServerMounts mounts, QdPluginServices plugins) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        plugins.Set(QdServerMounts.Name, mounts);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
