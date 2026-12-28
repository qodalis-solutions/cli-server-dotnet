using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.FileSystem;
using Qodalis.Cli.Mcp;
using Qodalis.Cli.Models;
using Qodalis.Cli.Plugin.FileSystem;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Extensions;

/// <summary>
/// Fluent builder for configuring CLI services, including command processors, modules, filesystem, and data explorer providers.
/// </summary>
public partial class CliBuilder
{
    private readonly List<ICliModule> _modules = [];
    private readonly List<CliInstalledPlugin> _installedPlugins = [];
    private readonly List<CliConsoleExtension> _consoleExtensions = [];
    private readonly CliPermissionCatalog _permissions = new();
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
    public IReadOnlyList<CliInstalledPlugin> InstalledPlugins => _installedPlugins;

    /// <summary>The Console extensions registered so far, in registration order.</summary>
    public IReadOnlyList<CliConsoleExtension> ConsoleExtensions => _consoleExtensions;

    /// <summary>The old name of <see cref="ConsoleExtensions"/> (the same list).</summary>
    [Obsolete("Use CliBuilder.ConsoleExtensions.")]
    public IReadOnlyList<CliConsoleExtension> DashboardExtensions => ConsoleExtensions;

    /// <summary>
    /// Adds a page to the Qodalis Console (a Console extension): the Console lists it in its navigation and loads
    /// <see cref="CliConsoleExtension.Entry"/> (an ES module the plugin serves) when it is opened. Served by the
    /// admin plugin at <c>GET /api/v1/qcli/console/extensions</c> (and the old <c>/api/v1/qcli/dashboard/extensions</c>),
    /// in registration order. Throws <see cref="ArgumentException"/> <c>invalid Console extension: &lt;reason&gt;</c> or
    /// <see cref="InvalidOperationException"/> <c>Console extension already registered: &lt;id&gt;</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// cli.AddConsoleExtension(new CliConsoleExtension
    /// {
    ///     Id = "billing", Title = "Billing", Icon = "💳", Group = "data", Permission = "billing:read",
    ///     Entry = "/billing/admin/extension.js", Styles = ["/billing/admin/extension.css"],
    /// });
    /// </code>
    /// </example>
    public CliBuilder AddConsoleExtension(CliConsoleExtension extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        var valid = extension.Validate();
        if (_consoleExtensions.Any(e => e.Id == valid.Id))
            throw new InvalidOperationException($"Console extension already registered: {valid.Id}");
        _consoleExtensions.Add(valid);
        return this;
    }

    /// <summary>The old name of <see cref="AddConsoleExtension"/>.</summary>
    [Obsolete("Use CliBuilder.AddConsoleExtension.")]
    public CliBuilder AddDashboardExtension(CliConsoleExtension extension) => AddConsoleExtension(extension);

    /// <summary>
    /// Lists the package <paramref name="assembly"/> belongs to among the installed plugins (once). The built-in
    /// plugins (users, admin, jobs, storage providers, ...) call it themselves; call it from a plugin of your own.
    /// The host application's own assembly is never listed. The package's icon is read from its
    /// <c>QodalisCliIcon</c> assembly metadata (see <see cref="CliInstalledPlugin.IconMetadataKey"/>).
    /// </summary>
    public CliBuilder AddInstalledPlugin(Assembly assembly)
    {
        if (assembly == Assembly.GetEntryAssembly() || assembly.IsDynamic)
            return this;

        var plugin = CliInstalledPlugin.FromAssembly(assembly);
        if (_installedPlugins.All(p => p.Id != plugin.Id))
            _installedPlugins.Add(plugin);
        return this;
    }

    /// <summary>
    /// Server-wide security options (shell, allowed origins, authentication requirement).
    /// </summary>
    public CliServerOptions ServerOptions { get; } = new();

    /// <summary>
    /// Leaves the CLI's HTTP routes and sockets out (<see cref="CliServerOptions.CliRoutes"/>): for a second service that
    /// only validates tokens and serves the host's own routes (with the users plugin in guard-only mode).
    /// </summary>
    public CliBuilder WithoutCliRoutes()
    {
        ServerOptions.CliRoutes = false;
        return this;
    }

    /// <summary>
    /// Lets callers who are not signed in install server and Console plugins and change settings on a server without
    /// authentication (<see cref="CliServerOptions.AllowAnonymousAdmin"/>). Unsafe outside a trusted network; logs a
    /// startup warning.
    /// </summary>
    public CliBuilder AllowAnonymousAdmin(bool allow = true)
    {
        ServerOptions.AllowAnonymousAdmin = allow;
        return this;
    }

    /// <summary>
    /// Enables (or disables) the interactive shell WebSockets. Disabled by default.
    /// Enabling alone does not grant access: with the users plugin the session needs
    /// <c>shell:execute</c>; without it configure a token, an authorize callback or
    /// <c>AllowAnonymous</c> via <see cref="EnableShell(Action{CliShellOptions})"/>,
    /// otherwise the shell stays locked (every connection is closed with 4401).
    /// </summary>
    public CliBuilder EnableShell(bool enabled = true)
    {
        ServerOptions.EnableShell = enabled;
        return this;
    }

    /// <summary>
    /// Enables the interactive shell and configures its access mode, limits and environment.
    /// </summary>
    /// <example>
    /// <code>
    /// cli.EnableShell(o =&gt;
    /// {
    ///     o.Token = builder.Configuration["Shell:Token"];
    ///     o.IdleTimeout = TimeSpan.FromMinutes(10);
    /// });
    /// </code>
    /// </example>
    public CliBuilder EnableShell(Action<CliShellOptions> configure)
    {
        ServerOptions.EnableShell = true;
        configure(ServerOptions.Shell);
        return this;
    }

    /// <summary>This deployment's id (see <see cref="CliServerOptions.DeploymentId"/>; also <c>QCLI_DEPLOYMENT_ID</c>).</summary>
    public CliBuilder SetDeploymentId(string deploymentId)
    {
        ServerOptions.DeploymentId = deploymentId;
        ServerOptions.ResolveDeploymentId();
        return this;
    }

    /// <summary>
    /// The host names a server <b>without sign-in</b> answers besides localhost and IP addresses (see <see cref="CliServerOptions.AllowedHosts"/>; also <c>QCLI_ALLOWED_HOSTS</c>).
    /// </summary>
    public CliBuilder SetAllowedHosts(params string[] hosts)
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
    public CliBuilder SetAllowedOrigins(params string[] origins)
    {
        ServerOptions.AllowedOrigins.Clear();
        ServerOptions.AllowedOrigins.AddRange(origins.Where(o => !string.IsNullOrWhiteSpace(o)).Select(o => o.Trim()));
        return this;
    }

    /// <summary>
    /// Enables the MCP endpoint (<c>POST /api/qcli/mcp</c>, MCP Streamable HTTP, stateless, JSON responses):
    /// AI clients call the registered commands as tools with the caller's permissions. Off by default.
    /// With the users plugin the endpoint takes session or API tokens (<c>commands:execute</c>); without an
    /// authentication provider set <see cref="McpOptions.Token"/> to require a static bearer token.
    /// </summary>
    /// <example>
    /// <code>
    /// cli.AddMcp(o =&gt;
    /// {
    ///     o.Exclude = ["aws_*"];
    ///     o.Instructions = "Tools run commands on the Qodalis CLI server.";
    /// });
    /// </code>
    /// </example>
    public CliBuilder AddMcp(Action<McpOptions>? configure = null)
    {
        var options = new McpOptions();
        configure?.Invoke(options);
        ServerOptions.Mcp = options;
        return this;
    }

    internal CliBuilder(IServiceCollection services)
    {
        Services = services;
        AddInstalledPlugin(typeof(CliBuilder).Assembly);
        AddPermissions(CliPermissionCatalog.AddCoreEntries, CliPermissionSurface.Cli);
        AddEventsOnce(Events.CliCoreEvents.Source, Events.CliCoreEvents.Declare);
        Services.AddSingleton<ICliPermissionCatalog>(_ => _permissions.Freeze());
        Services.AddSingleton(_processorModules);
        RegisterCoreChoices();
    }

    /// <summary>
    /// Adds permissions to the catalog users choose from when they grant permissions (the Console's and the
    /// console's pickers, <c>GET /api/v1/qcli/permissions</c>). Entries default to the <c>host</c> surface: the
    /// permissions the host application's own routes check, the only ones a <c>host</c> API token may carry.
    /// Plugins pass <see cref="CliPermissionSurface.Cli"/>. Startup only; an invalid or duplicate entry throws.
    /// </summary>
    /// <example>
    /// <code>
    /// cli.AddPermissions(p =&gt; p.Group("Rates")
    ///     .Add("rates:read", "Official exchange rates")
    ///     .Add("banks:read", "Banks and their buy and sell rates"));
    /// </code>
    /// </example>
    public CliBuilder AddPermissions(Action<CliPermissionCatalogBuilder> configure, string surface = CliPermissionSurface.Host)
    {
        var builder = new CliPermissionCatalogBuilder(surface);
        configure(builder);
        _permissions.AddRange(builder.Entries);
        return this;
    }

    /// <summary>
    /// <see cref="AddPermissions(Action{CliPermissionCatalogBuilder}, string)"/> once per <paramref name="source"/> on this
    /// builder: for plugins whose <c>Add*</c> method may run twice. Entries that collide with another source still throw.
    /// </summary>
    public CliBuilder AddPermissionsOnce(string source, Action<CliPermissionCatalogBuilder> configure,
        string surface = CliPermissionSurface.Cli)
    {
        if (!_permissionSources.Add(source)) return this;
        return AddPermissions(configure, surface);
    }

    /// <summary>
    /// Declares the permissions a plugin's routes need on a protected server: <paramref name="read"/> for GET and
    /// HEAD under <paramref name="path"/>, <paramref name="write"/> (default <paramref name="read"/>) for the other
    /// methods. The longest declared path wins, and declared paths win over the core table.
    /// </summary>
    /// <param name="path">A path under a CLI prefix (<c>/api/v1/qcli/...</c>, <c>/api/qcli/...</c>).</param>
    /// <param name="read">Permission for GET and HEAD.</param>
    /// <param name="write">Permission for the other methods.</param>
    /// <exception cref="ArgumentException">The path is not under a CLI prefix.</exception>
    public CliBuilder AddRoutePermission(string path, string read, string? write = null)
    {
        var normalized = (path ?? string.Empty).TrimEnd('/').ToLowerInvariant();
        if (!normalized.StartsWith('/') || !CliRoutePolicy.IsCliPath(normalized) || normalized.StartsWith("/ws/", StringComparison.Ordinal))
            throw new ArgumentException($"invalid route permission: {path}", nameof(path));
        // a permission cannot reach into a public route (declared before or after): the public route would silently win or lose
        if (ServerOptions.RoutePermissions.Any(r => r.Public && (r.Path == normalized || r.Path.StartsWith(normalized + "/", StringComparison.Ordinal) || normalized.StartsWith(r.Path + "/", StringComparison.Ordinal))))
            throw new ArgumentException($"the route {path} overlaps a public route", nameof(path));
        if (ServerOptions.RoutePermissions.All(r => r.Path != normalized))
            ServerOptions.RoutePermissions.Add(new CliRoutePermission(normalized, read, write));
        return this;
    }

    /// <summary>
    /// Makes the routes under <paramref name="path"/> anonymous on a protected server (the content plugin's public API
    /// for the host's site): no sign-in and no permission, whatever the longest-prefix table says below it. A request that
    /// carries a user's bearer token still gets its identity (<see cref="Qodalis.Cli.Security.CliPrincipalHttpContextExtensions.GetCliPrincipal"/>)
    /// when the users plugin is mounted. Same rule as <see cref="AddRoutePermission"/> otherwise.
    /// </summary>
    /// <param name="path">A path under a CLI prefix, e.g. <c>/api/qcli/content/public</c>.</param>
    /// <exception cref="ArgumentException">The path is not under a CLI prefix, is a core path of the server (execute, fs, data-explorer, mcp, jobs, audit, config, users, admin, …) or overlaps a route another plugin declared.</exception>
    public CliBuilder AddPublicRoute(string path)
    {
        var normalized = (path ?? string.Empty).TrimEnd('/').ToLowerInvariant();
        if (!normalized.StartsWith('/') || !CliRoutePolicy.IsCliPath(normalized) || normalized.StartsWith("/ws/", StringComparison.Ordinal))
            throw new ArgumentException($"invalid public route: {path}", nameof(path));
        // a public route belongs to the plugin that declares it: never a CLI core path, never one that overlaps another plugin's route
        if (!CliRoutePolicy.IsPluginOwnedPath(normalized))
            throw new ArgumentException($"a public route must be under a plugin's own path, not the server's ({path})", nameof(path));
        if (ServerOptions.RoutePermissions.Any(r => r.Path != normalized && (r.Path.StartsWith(normalized + "/", StringComparison.Ordinal) || normalized.StartsWith(r.Path + "/", StringComparison.Ordinal))
                || (r.Path == normalized && !r.Public)))
            throw new ArgumentException($"the public route {path} overlaps a route another plugin declared", nameof(path));
        if (ServerOptions.RoutePermissions.All(r => r.Path != normalized))
            ServerOptions.RoutePermissions.Add(new CliRoutePermission(normalized, string.Empty, null, Public: true));
        return this;
    }

    /// <summary>
    /// Marks a route as self-service: when the users plugin's <c>ServerAccessPermission</c> is set, a signed-in caller who lacks it
    /// may still use it (the caller's own account pages). The route still needs sign-in and keeps its own permission; it is not
    /// public. <paramref name="path"/> is exact; a trailing <c>/*</c> also covers everything below it (on a segment boundary).
    /// </summary>
    /// <param name="method">An HTTP method.</param>
    /// <param name="path">A path under a CLI prefix, e.g. <c>/api/v1/qcli/myplugin/me</c> or <c>/api/v1/qcli/myplugin/links/*</c>.</param>
    /// <exception cref="ArgumentException">The path is not under a CLI prefix, or is a socket.</exception>
    public CliBuilder AddSelfServiceRoute(string method, string path) => AddSelfServiceRoute(method, path, pluginOwned: false);

    /// <summary>
    /// <see cref="AddSelfServiceRoute(string, string)"/> for a plugin: the route must be under the plugin's own paths
    /// (<see cref="CliRoutePolicy.IsPluginOwnedPath"/>); a core path, or a wildcard-only prefix such as <c>/api/v1/qcli/*</c>, is rejected.
    /// </summary>
    /// <exception cref="ArgumentException">The path is not a plugin's own, or is a wildcard-only prefix.</exception>
    public CliBuilder AddPluginSelfServiceRoute(string method, string path) => AddSelfServiceRoute(method, path, pluginOwned: true);

    private CliBuilder AddSelfServiceRoute(string method, string path, bool pluginOwned)
    {
        var raw = (path ?? string.Empty).Trim().ToLowerInvariant();
        var prefix = raw.EndsWith("/*", StringComparison.Ordinal);
        var normalized = (prefix ? raw[..^2] : raw).TrimEnd('/');
        if (string.IsNullOrWhiteSpace(method) || !normalized.StartsWith('/') || !CliRoutePolicy.IsCliPath(normalized) || normalized.StartsWith("/ws/", StringComparison.Ordinal))
            throw new ArgumentException($"invalid self-service route: {method} {path}", nameof(path));
        if (pluginOwned && !CliRoutePolicy.IsPluginOwnedPath(normalized))
            throw new ArgumentException($"invalid self-service route: {method} {path} (a plugin's self-service route must be under its own path, not the server's)", nameof(path));
        var verb = method.Trim().ToUpperInvariant();
        if (!ServerOptions.SelfServiceRoutes.Any(r => r.Method == verb && r.Path == normalized && r.Prefix == prefix))
            ServerOptions.SelfServiceRoutes.Add(new CliSelfServiceRoute(verb, normalized, prefix));
        return this;
    }

    private static readonly string[] OwnSocketNames = ["events", "shell", "logs"];

    /// <summary>
    /// Serves a plugin's WebSocket at its versioned path (<c>/ws/v1/qcli/&lt;plugin&gt;/&lt;name&gt;</c>) and without the
    /// version (<c>/ws/qcli/...</c>), next to the server's own sockets (same origin check, same sign-in, the socket's
    /// permission on a protected server; see <see cref="CliPluginSocket"/>). Needs <c>UseCli()</c>. A path already served
    /// keeps its first handler.
    /// </summary>
    /// <exception cref="ArgumentException">The path is not <c>/ws/v1/qcli/...</c>, or it is one of the server's own sockets (events, shell, logs).</exception>
    public CliBuilder AddSocket(CliPluginSocket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        const string versionedPrefix = "/ws/v1/qcli/";
        var versioned = socket.Path ?? string.Empty;
        if (!versioned.StartsWith(versionedPrefix, StringComparison.Ordinal) || versioned.Length == versionedPrefix.Length)
            throw new ArgumentException($"invalid socket path: {versioned}", nameof(socket));
        var unversioned = "/ws/qcli/" + versioned[versionedPrefix.Length..];
        // The server's own sockets are not for a plugin to take
        foreach (var path in new[] { versioned, unversioned })
        {
            if (OwnSocketNames.Any(name => path.Equals($"/ws/v1/qcli/{name}", StringComparison.OrdinalIgnoreCase) || path.Equals($"/ws/qcli/{name}", StringComparison.OrdinalIgnoreCase)))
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
    public CliBuilder AddProcessor<T>() where T : class, ICliCommandProcessor
    {
        Services.AddSingleton<ICliCommandProcessor, T>();
        return this;
    }

    /// <summary>
    /// Registers a command processor instance.
    /// </summary>
    /// <param name="processor">The processor instance to register.</param>
    /// <returns>This builder instance for chaining.</returns>
    public CliBuilder AddProcessor(ICliCommandProcessor processor)
    {
        Services.AddSingleton<ICliCommandProcessor>(processor);
        return this;
    }

    /// <summary>
    /// Discovers and registers all <see cref="ICliCommandProcessor"/> implementations from the specified assembly.
    /// </summary>
    /// <param name="assembly">The assembly to scan for command processors.</param>
    /// <returns>This builder instance for chaining.</returns>
    public CliBuilder AddProcessorsFromAssembly(Assembly assembly)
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
    public CliBuilder AddModule(ICliModule module)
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
            .Select(p => new CliPermission(p?.Name!, p?.Description!, p?.Group!, CliPermissionSurface.Cli))
            .ToList();
        if (fresh.Count > 0) _permissions.AddRange(fresh);

        return this;
    }

    /// <summary>
    /// Registers an additional assembly to be included as an MVC application part,
    /// enabling controller discovery from plugins.
    /// </summary>
    public CliBuilder AddApplicationPart(Assembly assembly)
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
    public CliBuilder AddFileSystem(Action<FileSystemOptions>? configure = null)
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
                // the same list: AddCli adds the server's data directory to it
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
        AddConsoleModule(CliConsoleModules.FileSystem, typeof(CliBuilder).Assembly);
        return this;
    }

    /// <summary>
    /// Registers a data explorer provider by type with the specified options.
    /// </summary>
    /// <typeparam name="T">The data explorer provider type.</typeparam>
    /// <param name="configure">Action to configure the provider options (name, description, language, etc.).</param>
    /// <returns>This builder instance for chaining.</returns>
    public CliBuilder AddDataExplorerProvider<T>(Action<DataExplorerProviderOptions> configure)
        where T : class, IDataExplorerProvider
    {
        HasDataExplorer = true;
        AddInstalledPlugin(typeof(T).Assembly);
        // The Console's Data explorer page (once), when this package carries its build
        AddConsoleModule(CliConsoleModules.DataExplorer, typeof(CliBuilder).Assembly);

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
    public CliBuilder AddDataExplorerProvider(Func<(IDataExplorerProvider Provider, DataExplorerProviderOptions Options)?> create, Assembly? package = null)
    {
        ArgumentNullException.ThrowIfNull(create);
        HasDataExplorer = true;
        if (package != null) AddInstalledPlugin(package);
        AddConsoleModule(CliConsoleModules.DataExplorer, typeof(CliBuilder).Assembly);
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
    public CliBuilder AddDataExplorerProvider(IDataExplorerProvider provider, Action<DataExplorerProviderOptions> configure)
    {
        HasDataExplorer = true;
        AddInstalledPlugin(provider.GetType().Assembly);
        AddConsoleModule(CliConsoleModules.DataExplorer, typeof(CliBuilder).Assembly);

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
