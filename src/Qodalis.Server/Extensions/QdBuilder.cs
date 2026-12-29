using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.FileSystem;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Extensions;

/// <summary>
/// Fluent builder for configuring CLI services, including command processors, modules, filesystem, and data explorer providers.
/// </summary>
public partial class QdBuilder
{
    private readonly List<ICliModule> _modules = [];
    private readonly List<QdInstalledPlugin> _installedPlugins = [];
    private readonly List<QdConsoleExtension> _consoleExtensions = [];
    private readonly QdPermissionCatalog _permissions = new();
    private readonly CliProcessorModules _processorModules = new();
    private readonly HashSet<string> _permissionSources = new(StringComparer.Ordinal);

    internal IFileStorageProvider? FileStorageProvider { get; private set; }

    /// <summary>True once the filesystem storage is set (<see cref="AddFileSystem"/>, by the host or a plugin).</summary>
    public bool HasFileStorage => FileStorageProvider != null;
    internal bool HasDataExplorer { get; private set; }
    internal List<Assembly> AdditionalAssemblyParts { get; } = [];

    /// <summary>
    /// Gets the service collection for registering additional services.
    /// </summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Returns all registered modules.
    /// </summary>
    public IReadOnlyList<ICliModule> Modules => _modules;

    /// <summary>
    /// The server plugin packages installed so far, shown on the Console's plugins page.
    /// </summary>
    public IReadOnlyList<QdInstalledPlugin> InstalledPlugins => _installedPlugins;

    /// <summary>The Console extensions registered so far, in registration order.</summary>
    public IReadOnlyList<QdConsoleExtension> ConsoleExtensions => _consoleExtensions;

    /// <summary>
    /// Adds a page to the Qodalis Console (a Console extension): the Console lists it in its navigation and loads
    /// <see cref="QdConsoleExtension.Entry"/> (an ES module the plugin serves) when it is opened. Served by the
    /// admin plugin at <c>GET /api/v1/qd/console/extensions</c>,
    /// in registration order. Throws <see cref="ArgumentException"/> <c>invalid Console extension: &lt;reason&gt;</c> or
    /// <see cref="InvalidOperationException"/> <c>Console extension already registered: &lt;id&gt;</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddConsoleExtension(new QdConsoleExtension
    /// {
    ///     Id = "billing", Title = "Billing", Icon = "💳", Group = "data", Permission = "billing:read",
    ///     Entry = "/billing/admin/extension.js", Styles = ["/billing/admin/extension.css"],
    /// });
    /// </code>
    /// </example>
    public QdBuilder AddConsoleExtension(QdConsoleExtension extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        var valid = extension.Validate();
        if (_consoleExtensions.Any(e => e.Id == valid.Id))
            throw new InvalidOperationException($"Console extension already registered: {valid.Id}");
        _consoleExtensions.Add(valid);
        return this;
    }

    /// <summary>
    /// Lists the package <paramref name="assembly"/> belongs to among the installed plugins (once). The built-in
    /// plugins (users, admin, jobs, storage providers, ...) call it themselves; call it from a plugin of your own.
    /// The host application's own assembly is never listed. The package's icon is read from its
    /// <c>QodalisCliIcon</c> assembly metadata (see <see cref="QdInstalledPlugin.IconMetadataKey"/>).
    /// </summary>
    public QdBuilder AddInstalledPlugin(Assembly assembly)
    {
        if (assembly == Assembly.GetEntryAssembly() || assembly.IsDynamic)
            return this;

        var plugin = QdInstalledPlugin.FromAssembly(assembly);
        if (_installedPlugins.All(p => p.Id != plugin.Id))
            _installedPlugins.Add(plugin);
        return this;
    }

    /// <summary>
    /// Server-wide security options (shell, allowed origins, authentication requirement).
    /// </summary>
    public QdServerOptions ServerOptions { get; } = new();

    /// <summary>
    /// Leaves the CLI's HTTP routes and sockets out (<see cref="QdServerOptions.QdRoutes"/>): for a second service that
    /// only validates tokens and serves the host's own routes (with the users plugin in guard-only mode).
    /// </summary>
    public QdBuilder WithoutQdRoutes()
    {
        ServerOptions.QdRoutes = false;
        return this;
    }

    /// <summary>
    /// Lets callers who are not signed in install server and Console plugins and change settings on a server without
    /// authentication (<see cref="QdServerOptions.AllowAnonymousAdmin"/>). Unsafe outside a trusted network; logs a
    /// startup warning.
    /// </summary>
    public QdBuilder AllowAnonymousAdmin(bool allow = true)
    {
        ServerOptions.AllowAnonymousAdmin = allow;
        return this;
    }

    /// <summary>
    /// Enables (or disables) the interactive shell WebSockets. Disabled by default.
    /// Enabling alone does not grant access: with the users plugin the session needs
    /// <c>shell:execute</c>; without it configure a token, an authorize callback or
    /// <c>AllowAnonymous</c> via <see cref="EnableShell(Action{QdShellOptions})"/>,
    /// otherwise the shell stays locked (every connection is closed with 4401).
    /// </summary>
    public QdBuilder EnableShell(bool enabled = true)
    {
        ServerOptions.EnableShell = enabled;
        return this;
    }

    /// <summary>
    /// Enables the interactive shell and configures its access mode, limits and environment.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.EnableShell(o =&gt;
    /// {
    ///     o.Token = builder.Configuration["Shell:Token"];
    ///     o.IdleTimeout = TimeSpan.FromMinutes(10);
    /// });
    /// </code>
    /// </example>
    public QdBuilder EnableShell(Action<QdShellOptions> configure)
    {
        ServerOptions.EnableShell = true;
        configure(ServerOptions.Shell);
        return this;
    }

    /// <summary>This deployment's id (see <see cref="QdServerOptions.DeploymentId"/>; also <c>QD_DEPLOYMENT_ID</c>).</summary>
    public QdBuilder SetDeploymentId(string deploymentId)
    {
        ServerOptions.DeploymentId = deploymentId;
        ServerOptions.ResolveDeploymentId();
        return this;
    }

    /// <summary>
    /// The host names a server <b>without sign-in</b> answers besides localhost and IP addresses (see <see cref="QdServerOptions.AllowedHosts"/>; also <c>QD_ALLOWED_HOSTS</c>).
    /// </summary>
    public QdBuilder SetAllowedHosts(params string[] hosts)
    {
        ServerOptions.AllowedHosts.Clear();
        ServerOptions.AllowedHosts.AddRange(hosts.Where(h => !string.IsNullOrWhiteSpace(h)).Select(h => h.Trim()));
        return this;
    }

    /// <summary>
    /// Restricts CORS and WebSocket upgrades to the given origins (e.g. <c>http://localhost:4300</c>,
    /// <c>http://127.0.0.1:*</c>). The library's default CORS policy (applied by <c>app.UseCors()</c>) answers these
    /// origins; without any it sends no CORS headers. Changeable at runtime through the <c>cors</c> config provider.
    /// </summary>
    public QdBuilder SetAllowedOrigins(params string[] origins)
    {
        ServerOptions.AllowedOrigins.Clear();
        ServerOptions.AllowedOrigins.AddRange(origins.Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim()));
        return this;
    }

    /// <summary>
    /// Enables the MCP endpoint (<c>POST /api/qd/mcp</c>, MCP Streamable HTTP, stateless, JSON responses):
    /// AI clients call the registered commands as tools with the caller's permissions. Off by default.
    /// With the users plugin the endpoint takes session or API tokens (<c>commands:execute</c>); without an
    /// authentication provider set <see cref="McpOptions.Token"/> to require a static bearer token.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddMcp(o =&gt;
    /// {
    ///     o.Exclude = ["aws_*"];
    ///     o.Instructions = "Tools run commands on the Qodalis CLI server.";
    /// });
    /// </code>
    /// </example>
    public QdBuilder AddMcp(Action<McpOptions>? configure = null)
    {
        var options = new McpOptions();
        configure?.Invoke(options);
        ServerOptions.Mcp = options;
        return this;
    }

    internal QdBuilder(IServiceCollection services)
    {
        Services = services;
        AddInstalledPlugin(typeof(QdBuilder).Assembly);
        AddPermissions(QdPermissionCatalog.AddCoreEntries, QdPermissionSurface.Cli);
        AddEventsOnce(Events.QdCoreEvents.Source, Events.QdCoreEvents.Declare);
        Services.AddSingleton<IQdPermissionCatalog>(_ => _permissions.Freeze());
        Services.AddSingleton(_processorModules);
        RegisterCoreChoices();
    }

    /// <summary>
    /// Adds permissions to the catalog users choose from when they grant permissions (the Console's and the
    /// console's pickers, <c>GET /api/v1/qd/permissions</c>). Entries default to the <c>host</c> surface: the
    /// permissions the host application's own routes check, the only ones a <c>host</c> API token may carry.
    /// Plugins pass <see cref="QdPermissionSurface.Cli"/>. Startup only; an invalid or duplicate entry throws.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddPermissions(p =&gt; p.Group("Rates")
    ///     .Add("rates:read", "Official exchange rates")
    ///     .Add("banks:read", "Banks and their buy and sell rates"));
    /// </code>
    /// </example>
    public QdBuilder AddPermissions(Action<QdPermissionCatalogBuilder> configure, string surface = QdPermissionSurface.Host)
    {
        var builder = new QdPermissionCatalogBuilder(surface);
        configure(builder);
        _permissions.AddRange(builder.Entries);
        return this;
    }

    /// <summary>
    /// <see cref="AddPermissions(Action{QdPermissionCatalogBuilder}, string)"/> once per <paramref name="source"/> on this
    /// builder: for plugins whose <c>Add*</c> method may run twice. Entries that collide with another source still throw.
    /// </summary>
    public QdBuilder AddPermissionsOnce(string source, Action<QdPermissionCatalogBuilder> configure,
        string surface = QdPermissionSurface.Cli)
    {
        if (!_permissionSources.Add(source)) return this;
        return AddPermissions(configure, surface);
    }

    /// <summary>
    /// Declares the permissions a plugin's routes need on a protected server: <paramref name="read"/> for GET and
    /// HEAD under <paramref name="path"/>, <paramref name="write"/> (default <paramref name="read"/>) for the other
    /// methods. The longest declared path wins, and declared paths win over the core table.
    /// </summary>
    /// <param name="path">A path under a CLI prefix (<c>/api/v1/qd/...</c>, <c>/api/qd/...</c>).</param>
    /// <param name="read">Permission for GET and HEAD.</param>
    /// <param name="write">Permission for the other methods.</param>
    /// <exception cref="ArgumentException">The path is not under a CLI prefix.</exception>
    public QdBuilder AddRoutePermission(string path, string read, string? write = null)
    {
        var normalized = (path ?? string.Empty).TrimEnd('/').ToLowerInvariant();
        if (!normalized.StartsWith('/') || !QdRoutePolicy.IsQdPath(normalized) || normalized.StartsWith("/ws/", StringComparison.Ordinal))
            throw new ArgumentException($"invalid route permission: {path}", nameof(path));
        // a permission cannot reach into a public route (declared before or after): the public route would silently win or lose
        if (ServerOptions.RoutePermissions.Any(r => r.Public && (r.Path == normalized || r.Path.StartsWith(normalized + "/", StringComparison.Ordinal) || normalized.StartsWith(r.Path + "/", StringComparison.Ordinal))))
            throw new ArgumentException($"the route {path} overlaps a public route", nameof(path));
        if (ServerOptions.RoutePermissions.All(r => r.Path != normalized))
            ServerOptions.RoutePermissions.Add(new QdRoutePermission(normalized, read, write));
        return this;
    }

    /// <summary>
    /// Makes the routes under <paramref name="path"/> anonymous on a protected server (the content plugin's public API
    /// for the host's site): no sign-in and no permission, whatever the longest-prefix table says below it. A request that
    /// carries a user's bearer token still gets its identity (<see cref="Qodalis.Server.Security.QdPrincipalHttpContextExtensions.GetQdPrincipal"/>)
    /// when the users plugin is mounted. Same rule as <see cref="AddRoutePermission"/> otherwise.
    /// </summary>
    /// <param name="path">A path under a CLI prefix, e.g. <c>/api/qd/content/public</c>.</param>
    /// <exception cref="ArgumentException">The path is not under a CLI prefix, is a core path of the server (execute, fs, data-explorer, mcp, jobs, audit, config, users, admin, …) or overlaps a route another plugin declared.</exception>
    public QdBuilder AddPublicRoute(string path)
    {
        var normalized = (path ?? string.Empty).TrimEnd('/').ToLowerInvariant();
        if (!normalized.StartsWith('/') || !QdRoutePolicy.IsQdPath(normalized) || normalized.StartsWith("/ws/", StringComparison.Ordinal))
            throw new ArgumentException($"invalid public route: {path}", nameof(path));
        // a public route belongs to the plugin that declares it: never a CLI core path, never one that overlaps another plugin's route
        if (!QdRoutePolicy.IsPluginOwnedPath(normalized))
            throw new ArgumentException($"a public route must be under a plugin's own path, not the server's ({path})", nameof(path));
        if (ServerOptions.RoutePermissions.Any(r => r.Path != normalized && (r.Path.StartsWith(normalized + "/", StringComparison.Ordinal) || normalized.StartsWith(r.Path + "/", StringComparison.Ordinal))
                || (r.Path == normalized && !r.Public)))
            throw new ArgumentException($"the public route {path} overlaps a route another plugin declared", nameof(path));
        if (ServerOptions.RoutePermissions.All(r => r.Path != normalized))
            ServerOptions.RoutePermissions.Add(new QdRoutePermission(normalized, string.Empty, null, Public: true));
        return this;
    }

    /// <summary>
    /// Marks a route as self-service: when the users plugin's <c>ServerAccessPermission</c> is set, a signed-in caller who lacks it
    /// may still use it (the caller's own account pages). The route still needs sign-in and keeps its own permission; it is not
    /// public. <paramref name="path"/> is exact; a trailing <c>/*</c> also covers everything below it (on a segment boundary).
    /// </summary>
    /// <param name="method">An HTTP method.</param>
    /// <param name="path">A path under a CLI prefix, e.g. <c>/api/v1/qd/myplugin/me</c> or <c>/api/v1/qd/myplugin/links/*</c>.</param>
    /// <exception cref="ArgumentException">The path is not under a CLI prefix, or is a socket.</exception>
    public QdBuilder AddSelfServiceRoute(string method, string path) => AddSelfServiceRoute(method, path, pluginOwned: false);

    /// <summary>
    /// <see cref="AddSelfServiceRoute(string, string)"/> for a plugin: the route must be under the plugin's own paths
    /// (<see cref="QdRoutePolicy.IsPluginOwnedPath"/>); a core path, or a wildcard-only prefix such as <c>/api/v1/qd/*</c>, is rejected.
    /// </summary>
    /// <exception cref="ArgumentException">The path is not a plugin's own, or is a wildcard-only prefix.</exception>
    public QdBuilder AddPluginSelfServiceRoute(string method, string path) => AddSelfServiceRoute(method, path, pluginOwned: true);

    private QdBuilder AddSelfServiceRoute(string method, string path, bool pluginOwned)
    {
        var raw = (path ?? string.Empty).Trim().ToLowerInvariant();
        var prefix = raw.EndsWith("/*", StringComparison.Ordinal);
        var normalized = (prefix ? raw[..^2] : raw).TrimEnd('/');
        if (string.IsNullOrWhiteSpace(method) || !normalized.StartsWith('/') || !QdRoutePolicy.IsQdPath(normalized) || normalized.StartsWith("/ws/", StringComparison.Ordinal))
            throw new ArgumentException($"invalid self-service route: {method} {path}", nameof(path));
        if (pluginOwned && !QdRoutePolicy.IsPluginOwnedPath(normalized))
            throw new ArgumentException($"invalid self-service route: {method} {path} (a plugin's self-service route must be under its own path, not the server's)", nameof(path));
        var verb = method.Trim().ToUpperInvariant();
        if (!ServerOptions.SelfServiceRoutes.Any(r => r.Method == verb && r.Path == normalized && r.Prefix == prefix))
            ServerOptions.SelfServiceRoutes.Add(new QdSelfServiceRoute(verb, normalized, prefix));
        return this;
    }

    private static readonly string[] OwnSocketNames = ["events", "shell", "logs"];

    /// <summary>
    /// Serves a plugin's WebSocket at its versioned path (<c>/ws/v1/qd/&lt;plugin&gt;/&lt;name&gt;</c>) and without the
    /// version (<c>/ws/qd/...</c>), next to the server's own sockets (same origin check, same sign-in, the socket's
    /// permission on a protected server; see <see cref="QdPluginSocket"/>). Needs <c>UseQd()</c>. A path already served
    /// keeps its first handler.
    /// </summary>
    /// <exception cref="ArgumentException">The path is not <c>/ws/v1/qd/...</c>, or it is one of the server's own sockets (events, shell, logs).</exception>
    public QdBuilder AddSocket(QdPluginSocket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        const string versionedPrefix = "/ws/v1/qd/";
        var versioned = socket.Path ?? string.Empty;
        if (!versioned.StartsWith(versionedPrefix, StringComparison.Ordinal) || versioned.Length == versionedPrefix.Length)
            throw new ArgumentException($"invalid socket path: {versioned}", nameof(socket));
        var unversioned = "/ws/qd/" + versioned[versionedPrefix.Length..];
        // The server's own sockets are not for a plugin to take
        foreach (var path in new[] { versioned, unversioned })
        {
            if (OwnSocketNames.Any(name => path.Equals($"/ws/v1/qd/{name}", StringComparison.OrdinalIgnoreCase) || path.Equals($"/ws/qd/{name}", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"the socket path {path} belongs to the server", nameof(socket));
        }
        foreach (var path in new[] { versioned, unversioned })
            ServerOptions.PluginSockets.TryAdd(path, socket);
        return this;
    }

    /// <summary>
    /// Registers a command processor by type.
    /// </summary>
    /// <typeparam name="T">The command processor type.</typeparam>
    /// <returns>This builder instance for chaining.</returns>
    public QdBuilder AddProcessor<T>() where T : class, ICliCommandProcessor
    {
        Services.AddSingleton<ICliCommandProcessor, T>();
        return this;
    }

    /// <summary>
    /// Registers a command processor instance.
    /// </summary>
    /// <param name="processor">The processor instance to register.</param>
    /// <returns>This builder instance for chaining.</returns>
    public QdBuilder AddProcessor(ICliCommandProcessor processor)
    {
        Services.AddSingleton<ICliCommandProcessor>(processor);
        return this;
    }

    /// <summary>
    /// Discovers and registers all <see cref="ICliCommandProcessor"/> implementations from the specified assembly.
    /// </summary>
    /// <param name="assembly">The assembly to scan for command processors.</param>
    /// <returns>This builder instance for chaining.</returns>
    public QdBuilder AddProcessorsFromAssembly(Assembly assembly)
    {
        var processorTypes = assembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(ICliCommandProcessor).IsAssignableFrom(t));

        foreach (var type in processorTypes)
        {
            Services.AddSingleton(typeof(ICliCommandProcessor), type);
        }

        return this;
    }

    /// <summary>
    /// Registers a CLI module, its command processors, its config providers (<see cref="ICliModule.ConfigProviders"/>)
    /// and its permissions (<see cref="ICliModule.Permissions"/>, surface <c>cli</c>; a name already in the catalog
    /// stays as registered).
    /// </summary>
    /// <param name="module">The module to register.</param>
    /// <returns>This builder instance for chaining.</returns>
    public QdBuilder AddModule(ICliModule module)
    {
        _modules.Add(module);
        AddInstalledPlugin(module.GetType().Assembly);

        foreach (var processor in module.Processors)
        {
            Services.AddSingleton<ICliCommandProcessor>(processor);
            _processorModules.Add(processor, module.Name);
        }

        foreach (var provider in module.ConfigProviders ?? [])
        {
            AddConfigProvider(provider);
        }

        // A name already in the catalog (the host's, or the module added twice) stays as registered
        var fresh = (module.Permissions ?? [])
            .Where(p => p?.Name == null || _permissions.Find(p.Name) == null)
            .DistinctBy(p => p?.Name?.ToLowerInvariant())
            .Select(p => new QdPermission(p?.Name!, p?.Description!, p?.Group!, QdPermissionSurface.Cli))
            .ToList();
        if (fresh.Count > 0) _permissions.AddRange(fresh);

        return this;
    }

    /// <summary>
    /// Registers an additional assembly to be included as an MVC application part,
    /// enabling controller discovery from plugins.
    /// </summary>
    public QdBuilder AddApplicationPart(Assembly assembly)
    {
        // Once per assembly name: plugins installed from the marketplace load their own copies of the plugins they build
        // on, and a second copy's controllers would route the same paths twice (500 on every one of them)
        var name = assembly.GetName().Name;
        if (AdditionalAssemblyParts.Any(a => a == assembly || string.Equals(a.GetName().Name, name, StringComparison.Ordinal)))
            return this;
        AdditionalAssemblyParts.Add(assembly);
        return this;
    }

    /// <summary>The filesystem API's options once <see cref="AddFileSystem"/> ran (the last call wins).</summary>
    internal FileSystemOptions? FileSystemApiOptions { get; private set; }

    /// <summary>
    /// Enables the filesystem API with optional configuration for allowed paths and custom providers.
    /// </summary>
    /// <param name="configure">Optional action to configure filesystem options.</param>
    /// <returns>This builder instance for chaining.</returns>
    public QdBuilder AddFileSystem(Action<FileSystemOptions>? configure = null)
    {
        var options = new FileSystemOptions();
        configure?.Invoke(options);

        if (options.Provider != null)
        {
            FileStorageProvider = options.Provider;
        }
        else if (options.AllowedPaths.Count > 0)
        {
            FileStorageProvider = new OsFileStorageProvider(new OsProviderOptions
            {
                AllowedPaths = options.AllowedPaths,
                // the same list: AddQd adds the server's data directory to it
                DeniedPaths = options.DeniedPaths,
            });
        }
        else
        {
            FileStorageProvider = new InMemoryFileStorageProvider();
        }

        FileSystemApiOptions = options;
        Services.AddSingleton(options);
        Services.AddSingleton<FileSystemPathValidator>();
        AddInstalledPlugin(typeof(FileSystemOptions).Assembly);
        AddInstalledPlugin(FileStorageProvider.GetType().Assembly);
        // The Console's Filesystem page, when this package carries its build
        AddConsoleModule(QdConsoleModules.FileSystem, typeof(QdBuilder).Assembly);
        return this;
    }

    /// <summary>
    /// Registers a data explorer provider by type with the specified options.
    /// </summary>
    /// <typeparam name="T">The data explorer provider type.</typeparam>
    /// <param name="configure">Action to configure the provider options (name, description, language, etc.).</param>
    /// <returns>This builder instance for chaining.</returns>
    public QdBuilder AddDataExplorerProvider<T>(Action<DataExplorerProviderOptions> configure)
        where T : class, IDataExplorerProvider
    {
        HasDataExplorer = true;
        AddInstalledPlugin(typeof(T).Assembly);
        // The Console's Data explorer page (once), when this package carries its build
        AddConsoleModule(QdConsoleModules.DataExplorer, typeof(QdBuilder).Assembly);

        var options = new DataExplorerProviderOptions
        {
            Name = typeof(T).Name,
            Description = typeof(T).Name
        };
        configure(options);

        Services.AddSingleton(new DataExplorerProviderRegistration
        {
            ProviderType = typeof(T),
            Options = options
        });

        Services.AddSingleton<T>();

        return this;
    }

    /// <summary>
    /// Registers a data explorer source built when the data explorer is first used (from a plugin's settings, which load
    /// after the services are registered): <paramref name="create"/> returns the provider and its options, or null to
    /// leave the source out (its settings missing).
    /// </summary>
    /// <param name="create">Builds the provider and its options (null: not configured).</param>
    /// <param name="package">Its package, listed among the installed plugins (a plugin's entry is listed already).</param>
    public QdBuilder AddDataExplorerProvider(Func<(IDataExplorerProvider Provider, DataExplorerProviderOptions Options)?> create, Assembly? package = null)
    {
        ArgumentNullException.ThrowIfNull(create);
        HasDataExplorer = true;
        if (package != null) AddInstalledPlugin(package);
        AddConsoleModule(QdConsoleModules.DataExplorer, typeof(QdBuilder).Assembly);
        Services.AddSingleton(new DataExplorerProviderRegistration
        {
            Options = new DataExplorerProviderOptions { Name = package?.GetName().Name ?? "source", Description = string.Empty },
            Deferred = create,
        });
        return this;
    }

    /// <summary>The number of data explorer sources registered so far.</summary>
    internal int DataExplorerSourceCount => Services.Count(d => d.ServiceType == typeof(DataExplorerProviderRegistration));

    /// <summary>
    /// Registers a data explorer provider instance with the specified options.
    /// </summary>
    /// <param name="provider">The provider instance.</param>
    /// <param name="configure">Action to configure the provider options.</param>
    /// <returns>This builder instance for chaining.</returns>
    public QdBuilder AddDataExplorerProvider(IDataExplorerProvider provider, Action<DataExplorerProviderOptions> configure)
    {
        HasDataExplorer = true;
        AddInstalledPlugin(provider.GetType().Assembly);
        AddConsoleModule(QdConsoleModules.DataExplorer, typeof(QdBuilder).Assembly);

        var options = new DataExplorerProviderOptions
        {
            Name = provider.GetType().Name,
            Description = provider.GetType().Name
        };
        configure(options);

        Services.AddSingleton(new DataExplorerProviderRegistration
        {
            ProviderInstance = provider,
            Options = options
        });

        return this;
    }
}
