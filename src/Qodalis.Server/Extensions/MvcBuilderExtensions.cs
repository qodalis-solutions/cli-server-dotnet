using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Config;
using Qodalis.Server.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Controllers;
using Qodalis.Server.Processors;
using Qodalis.Server.Connections;
using Qodalis.Server.FileSystem;
using Qodalis.Server.Logging;
using Qodalis.Server.Mcp;
using Qodalis.Server.Restart;
using Qodalis.Server.Models;
using Qodalis.Server.Notifications;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugins;
using Qodalis.Server.Secrets;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Extensions;

/// <summary>
/// Extension methods for <see cref="IMvcBuilder"/> to register CLI services and controllers.
/// </summary>
public static class MvcBuilderExtensions
{
    /// <summary>A refusal of the file service as the failure of a flow step (its messages are written for callers: no internal detail).</summary>
    private static Qodalis.Server.Abstractions.Flows.FlowStepException FlowStepFrom(Qodalis.Server.FileSystem.FsApiException e) =>
        new(e.Status == 403 ? "permission_denied" : "step_error", e.Message, new System.Text.Json.Nodes.JsonObject { ["code"] = e.Code });

    /// <summary>
    /// Registers CLI controllers, services, and command processors with the MVC pipeline.
    /// </summary>
    /// <param name="builder">The MVC builder.</param>
    /// <param name="configure">Optional action to configure CLI processors, modules, and features.</param>
    /// <returns>The MVC builder for chaining.</returns>
    public static IMvcBuilder AddQd(this IMvcBuilder builder, Action<QdBuilder>? configure = null)
    {
        // First of all: a server started on a 3.0.0 configuration (an old variable) stops here, before it opens or creates anything
        Qodalis.Server.Upgrade.QdUpgrade.RefuseOldConfiguration();
        // The same for an old configuration section: now when the host's configuration is already registered, else before any other hosted service starts
        if (builder.Services.LastOrDefault(d => d.ServiceType == typeof(Microsoft.Extensions.Configuration.IConfiguration))?.ImplementationInstance
            is Microsoft.Extensions.Configuration.IConfiguration known)
            Qodalis.Server.Upgrade.QdUpgrade.RefuseOldSection(known);
        builder.Services.AddHostedService(sp => new Qodalis.Server.Upgrade.QdOldSectionGuard(sp.GetService<Microsoft.Extensions.Configuration.IConfiguration>()));
        var qdBuilder = new QdBuilder(builder.Services);
        // The bus attaches to its transport before every other hosted service of the plugins starts (contract 4.3)
        builder.Services.AddHostedService(sp => new QdEventBusStartup(sp));
        configure?.Invoke(qdBuilder);
        // The secrets vault: its master key is read now (a malformed one stops the server here, naming the variable); its records are loaded once the settings store settled
        qdBuilder.SecretsRuntime = new QdSecretsRuntime(qdBuilder.SecretsOptions, qdBuilder.ServerPlugins.DataDir, new QdPluginLogger("Qodalis.Server.Secrets"));
        // Notifications: their file is known now (the data directory), before the plugins publish
        ConfigureNotifications(qdBuilder);

        // The plugins added in code (qd.AddPlugin) and those installed at runtime from the marketplace, in their declared
        // order after the host's own registrations (a failing one is left out and its error kept; the server starts all the same)
        var serverPlugins = qdBuilder.ServerPlugins;
        foreach (var (entry, id, options) in qdBuilder.CodePlugins) serverPlugins.AddCode(entry, id, options);
        serverPlugins.Load(qdBuilder);
        builder.Services.AddSingleton(serverPlugins);
        // The data directory (installed plugins and their file manifests, the plugins' settings) is never served by the
        // filesystem API, even below an allowed path
        if (qdBuilder.FileSystemApiOptions is { } fileSystem && !fileSystem.DeniedPaths.Contains(serverPlugins.DataDir))
            fileSystem.DeniedPaths.Add(serverPlugins.DataDir);
        builder.Services.AddHostedService(sp => new QdServerPluginsStartup(serverPlugins, sp));

        // Without CLI routes neither core's controllers nor any plugin's are added, and those MVC discovers on its own
        // (a Web SDK host lists every referenced MVC assembly as an application part) are removed.
        if (!qdBuilder.ServerOptions.QdRoutes)
        {
            builder.PartManager.FeatureProviders.Add(new QdControllerFilter(qdBuilder.AdditionalAssemblyParts));
        }
        else
        {
            builder.PartManager.ApplicationParts
                .Add(new AssemblyPart(typeof(QdController).Assembly));
            // A plugin assembly the host merely references (no plugin added it) routes nothing
            builder.PartManager.FeatureProviders.Add(new QdUnusedPluginControllerFilter(qdBuilder.AdditionalAssemblyParts));

            // Add any additional assembly parts registered by plugins
            foreach (var assembly in qdBuilder.AdditionalAssemblyParts)
            {
                builder.PartManager.ApplicationParts
                    .Add(new AssemblyPart(assembly));
            }
        }

        builder.Services.AddSingleton<ICliCommandRegistry>(sp =>
        {
            var logger = sp.GetRequiredService<ILogger<CliCommandRegistry>>();
            var registry = new CliCommandRegistry(logger);
            var processors = sp.GetServices<ICliCommandProcessor>();
            foreach (var processor in processors)
            {
                registry.Register(processor);
            }
            // The data command whenever the data explorer is added (unless the host registered a `data` command of its own)
            if (qdBuilder.ServerOptions.QdRoutes && qdBuilder.HasDataExplorer && registry.FindProcessor("data") == null)
            {
                registry.Register(new DataCommandProcessor(() => sp.GetService<DataExplorerFacade>(), () => sp.GetService<Qodalis.Server.DataSources.DataExplorerSourcesApi>()));
            }
            // The config command (unless the host registered its own)
            if (qdBuilder.ServerOptions.QdRoutes && qdBuilder.ConfigOptions.Command && registry.FindProcessor("config") == null)
            {
                registry.Register(new CliConfigCommandProcessor(sp.GetRequiredService<IQdConfigService>(),
                    () => QdConfigContexts.Of(sp.GetService<IHttpContextAccessor>()?.HttpContext, qdBuilder.ServerOptions, "terminal")));
            }
            // The notifications command (unless the host registered its own)
            if (qdBuilder.ServerOptions.QdRoutes && registry.FindProcessor("notifications") == null)
            {
                registry.Register(new CliNotificationsCommandProcessor(qdBuilder.Notifications,
                    () => QdNotificationViewer.Of(sp.GetService<IHttpContextAccessor>().GetQdPrincipal(), qdBuilder.ServerOptions)));
            }
            // The events command (unless the host registered its own)
            if (qdBuilder.ServerOptions.QdRoutes && registry.FindProcessor("events") == null)
            {
                registry.Register(new CliEventsCommandProcessor(qdBuilder.EventCatalog, () => sp.GetService<IQdEventBus>(),
                    () => sp.GetService<IHttpContextAccessor>().GetQdPrincipal(), () => sp.GetService<QdEventsApi>()));
            }
            // The cache command (unless the host registered its own)
            if (qdBuilder.ServerOptions.QdRoutes && registry.FindProcessor("cache") == null)
            {
                registry.Register(new CliCacheCommandProcessor(() => sp.GetService<Qodalis.Server.Cache.QdCacheApi>(), () => sp.GetService<IHttpContextAccessor>().GetQdPrincipal()));
            }
            // The secrets command (unless the host registered its own)
            if (qdBuilder.ServerOptions.QdRoutes && registry.FindProcessor("secrets") == null)
            {
                registry.Register(new CliSecretsCommandProcessor(() => sp.GetRequiredService<QdSecretsApi>()));
            }
            if (qdBuilder.ServerOptions.QdRoutes && registry.FindProcessor("connections") == null)
            {
                registry.Register(new CliConnectionsCommandProcessor(() => sp.GetRequiredService<QdConnectionsApi>()));
            }
            return registry;
        });
        builder.Services.AddSingleton<IQdEventCatalog>(qdBuilder.EventCatalog);
        builder.Services.AddSingleton(qdBuilder.EventCatalog);

        AddConfigServices(builder.Services, qdBuilder);
        AddRestartServices(builder.Services, qdBuilder);
        AddNotificationServices(builder.Services, qdBuilder);

        builder.Services.AddSingleton(new QdInstalledPlugins(qdBuilder.InstalledPlugins));
        builder.Services.AddSingleton(qdBuilder.PluginServices);
        // What plugins ask of the server: which Host it answers, and who answers GET /
        qdBuilder.PluginServices.Set(QdServerRoot.Name, new QdServerRoot());
        // The server's own pages (404, 403, 500, 503): the admin plugin plugs its settings in, a plugin that owns an address answers an unmatched request first (server.errorPages)
        IServiceProvider? errorPageServices = null;
        var errorPages = new Qodalis.Server.ErrorPages.QdErrorPages(() => errorPageServices?.GetService<Qodalis.Server.Health.QdAppInfo>()?.Name);
        qdBuilder.PluginServices.Set(Qodalis.Server.ErrorPages.QdErrorPages.Name, errorPages);
        builder.Services.AddSingleton(sp =>
        {
            errorPageServices = sp;
            return errorPages;
        });
        // Registered before the host guard, so it wraps the guard and every route
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.AspNetCore.Hosting.IStartupFilter, Qodalis.Server.ErrorPages.QdErrorPagesStartupFilter>());
        builder.Services.AddSingleton(sp => new QdServerHosts(sp.GetRequiredService<QdServerOptions>(), sp));
        builder.Services.AddHostedService(sp => new QdServerHostsStartup(sp.GetRequiredService<QdServerHosts>(), qdBuilder.PluginServices));
        builder.Services.AddSingleton(sp =>
        {
            var mounts = new QdServerMounts(sp);
            mounts.Add(qdBuilder.ConsoleModulePrefixes);
            return mounts;
        });
        builder.Services.AddHostedService(sp => new QdServerMountsStartup(sp.GetRequiredService<QdServerMounts>(), qdBuilder.PluginServices));
        // The runtime registry: the builder's extensions when first resolved, then pages added and removed at runtime
        builder.Services.AddSingleton(_ => new QdConsoleExtensions(qdBuilder.ConsoleExtensions));

        var serverOptions = qdBuilder.ServerOptions;
        builder.Services.AddSingleton(serverOptions);
        builder.Services.Configure<MvcOptions>(o => o.Filters.Add(new QdAuthenticationGuardFilter()));
        // The default CORS policy follows the live list of allowed origins (the cors config provider changes it at
        // runtime): an empty list sends no CORS headers. Applied where the host calls app.UseCors().
        builder.Services.AddCors(o => o.AddDefaultPolicy(policy => policy
            .SetIsOriginAllowed(serverOptions.IsOriginAllowed)
            .AllowAnyMethod()
            .AllowAnyHeader()));

        builder.Services.TryAddSingleton<CliCommandUsage>();
        builder.Services.AddSingleton<ICliCommandExecutorService, CliCommandExecutorService>();
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Commands.ICliPluginCommandExecutor, CliPluginCommandExecutor>();
        builder.Services.TryAddSingleton<CliPromptBroker>();
        builder.Services.AddSingleton<IQdServerInfoService, QdServerInfoService>();
        // The tool service: the plugin service `tools` as well as IQdTools (the MCP endpoint and the assistant use it, the endpoint may be off)
        builder.Services.AddSingleton(sp =>
        {
            var tools = ActivatorUtilities.CreateInstance<Qodalis.Server.Tools.QdTools>(sp);
            qdBuilder.PluginServices.Set(Qodalis.Server.Tools.QdTools.PluginService, tools);
            return tools;
        });
        builder.Services.AddSingleton<Qodalis.Server.Tools.IQdTools>(sp => sp.GetRequiredService<Qodalis.Server.Tools.QdTools>());
        builder.Services.AddSingleton<QdMcpServer>();
        // Created when the host starts (all hosted services are created before any of them starts), so a plugin that starts with the host finds
        // the plugin service `tools` also when nothing else (the MCP endpoint) ever asks for the tool service
        builder.Services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(sp => new ToolServiceStartup(sp.GetRequiredService<Qodalis.Server.Tools.QdTools>()));
        // One event bus per server; the events WebSocket subscribes to it (a host may register its own bus first)
        builder.Services.TryAddSingleton(sp => QdServerInstance.From(sp.GetRequiredService<QdServerOptions>()));
        builder.Services.TryAddSingleton(sp =>
        {
            var transport = QdEventTransports.Resolve(sp.GetServices<IQdEventTransport>(), sp.GetRequiredService<QdServerOptions>());
            return new QdEventBus(sp.GetService<ILogger<QdEventBus>>(), sp.GetService<TimeProvider>(), new QdEventBusOptions
            {
                Catalog = () => sp.GetService<IQdEventCatalog>(),
                InstanceId = sp.GetRequiredService<QdServerInstance>().InstanceId,
                Transport = transport,
                Health = sp.GetService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>(),
                Trusted = qdBuilder.EventTrust,
                Stats = sp.GetRequiredService<QdServerOptions>().EventStatsEnabled(),
            });
        });
        builder.Services.TryAddSingleton<IQdEventBus>(sp => sp.GetRequiredService<QdEventBus>());
        // The cache: one per server, over the store a plugin mounted or memory (contract section 11)
        builder.Services.TryAddSingleton(sp => new Qodalis.Server.Cache.QdCache(new Qodalis.Server.Cache.QdCacheInit
        {
            Store = Qodalis.Server.Cache.QdCacheStores.Resolve(sp.GetServices<Qodalis.Server.Abstractions.Cache.IQdCacheStore>(), serverOptions.Cache, sp.GetService<TimeProvider>()),
            DefaultTtl = serverOptions.Cache.ResolveDefaultTtl(),
            MaxEntryBytes = serverOptions.Cache.ResolveMaxEntryBytes(),
            Time = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Health = sp.GetService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>(),
            Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Cache"),
            Bus = sp.GetRequiredService<QdEventBus>().SystemView("cache"),
        }));
        builder.Services.TryAddSingleton<Qodalis.Server.Abstractions.Cache.IQdCache>(sp => sp.GetRequiredService<Qodalis.Server.Cache.QdCache>());
        builder.Services.TryAddSingleton<Qodalis.Server.Cache.QdCacheApi>();
        builder.Services.TryAddSingleton<Qodalis.Server.Cache.QdRefreshGate>(sp => new Qodalis.Server.Cache.QdRefreshGate(sp.GetService<TimeProvider>()));
        builder.Services.AddHostedService<Qodalis.Server.Cache.QdCacheStartup>();
        builder.Services.TryAddSingleton(sp => new QdEventCustomTypes(qdBuilder.EventCatalog, () => sp.GetRequiredService<IQdConfigStore>(), null, () => sp.GetService<QdEventBus>()));
        // Who reacts to events: plugins say what their catch-all groups do, the bus and the sockets give the rest (contract 26)
        builder.Services.TryAddSingleton(sp =>
        {
            var registry = new QdEventSubscribersRegistry(() => sp.GetService<QdEventBus>(), () => sp.GetService<IQdEventSocketManager>()?.GetSubscriptionPatterns() ?? [],
                sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Events"), sp.GetService<TimeProvider>());
            qdBuilder.PluginServices.Set(QdEventSubscribers.Service, registry);
            return registry;
        });
        builder.Services.TryAddSingleton<IQdEventSubscribers>(sp => sp.GetRequiredService<QdEventSubscribersRegistry>());
        builder.Services.TryAddSingleton<QdEventsApi>();
        // Every copy is visible (contract 29.1): heartbeats, the copies list, forwarded warnings, the readiness probe
        builder.Services.TryAddSingleton(sp => QdCopiesFactory.Create(sp, qdBuilder.PluginServices));
        builder.Services.TryAddSingleton(sp => new QdRemoteLogs(sp.GetRequiredService<QdEventBus>(), () => qdBuilder.PluginServices.Get<Action<QdRemoteLogEntry>>(QdRemoteLogs.Service)));
        builder.Services.TryAddSingleton<QdReadiness>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Qodalis.Server.Abstractions.Health.IQdAttentionProvider, QdCopiesAttentionProvider>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.AspNetCore.Hosting.IStartupFilter, QdHostGuardStartupFilter>());
        // Outside services the host reports on and "needs attention": the built-in contributor lists the failing services
        builder.Services.TryAddSingleton<Qodalis.Server.Abstractions.Health.IQdServiceHealth>(sp =>
        {
            var health = new Qodalis.Server.Health.QdServiceHealth(sp.GetService<TimeProvider>());
            // For plugins (contract 37): the registry as the plugin service `health`
            qdBuilder.PluginServices.Set(Qodalis.Server.Abstractions.Health.QdPluginHealth.Service, health);
            return health;
        });
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Qodalis.Server.Abstractions.Health.IQdAttentionProvider, Qodalis.Server.Health.ServiceHealthAttentionProvider>());
        builder.Services.TryAddSingleton<Qodalis.Server.Health.QdAttentionService>();
        builder.Services.TryAddSingleton(_ => Qodalis.Server.Health.QdAppInfo.FromEnvironment());
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<IQdEventSocketManager, QdEventSocketManager>();
        builder.Services.AddSingleton<IQdLogSocketManager, QdLogSocketManager>();
        builder.Services.AddSingleton<ILoggerProvider, WebSocketLoggerProvider>();
        builder.Services.AddSingleton<QdPluginSocketSessions>();
        builder.Services.AddSingleton<IQdPluginSocketSessions>(sp => sp.GetRequiredService<QdPluginSocketSessions>());
        builder.Services.AddSingleton<QdShellSessionRegistry>();
        builder.Services.AddSingleton<IQdShellSessions>(sp => sp.GetRequiredService<QdShellSessionRegistry>());
        builder.Services.AddSingleton<IShellSessionManager, ShellSessionManager>();
        builder.Services.TryAddSingleton(sp => new QdShellTickets(sp.GetService<TimeProvider>()));
        // One command without a terminal, as tools (the AI assistant; the MCP endpoint only with McpOptions.Shell)
        builder.Services.AddSingleton<QdShellRunner>();
        builder.Services.AddMcpToolProvider<ShellMcpToolProvider>();

        // Register IFileStorageProvider as singleton, publishing fs:changed after every change (API, MCP tools, ...)
        var fileStorage = qdBuilder.FileStorageProvider ?? new InMemoryFileStorageProvider();
        builder.Services.AddSingleton<IFileStorageProvider>(sp => new QdEventFileStorageProvider(
            fileStorage, sp.GetRequiredService<IQdEventBus>(), sp.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()));
        // The filesystem API's service (shared with the MCP tools and plugins as the plugin service filesystem.files) and the registry of file usages (filesystem.usage)
        if (qdBuilder.FileSystemApiOptions is { } fileSystemApi)
        {
            var usageRegistry = new Qodalis.Server.Plugin.FileSystem.FileUsageRegistry();
            IServiceProvider? fileSystemRoot = null;
            var fileService = new Qodalis.Server.FileSystem.FileService(
                new Qodalis.Server.Plugin.FileSystem.DeferredFileStorageProvider("filesystem", () => fileSystemRoot?.GetService<IFileStorageProvider>()), fileSystemApi, usageRegistry);
            qdBuilder.PluginServices.Set(Qodalis.Server.FileSystem.FileService.ServiceName, fileService);
            qdBuilder.PluginServices.Set(Qodalis.Server.Plugin.FileSystem.FileUsageRegistry.ServiceName, usageRegistry);
            builder.Services.AddSingleton(usageRegistry);
            builder.Services.AddSingleton(sp =>
            {
                fileSystemRoot = sp;
                return fileService;
            });
            // the service shared with plugins answers as soon as the host runs
            builder.Services.AddHostedService(sp => new Qodalis.Server.FileSystem.FileServiceStartup(sp.GetRequiredService<Qodalis.Server.FileSystem.FileService>()));
            builder.Services.AddSingleton(sp => new Qodalis.Server.FileSystem.FsDownloadTickets(
                sp.GetRequiredService<Qodalis.Server.Abstractions.Cache.IQdCache>(), sp.GetService<Qodalis.Server.Security.IQdAuthBridge>()));
        }
        // The flows plugin lists filesystem.read and filesystem.write when it is mounted and a file storage is set (they go through the same storage, so the same path rules)
        if (qdBuilder.FileStorageProvider != null)
            builder.Services.AddSingleton<Qodalis.Server.Abstractions.Flows.IFlowStepProvider>(sp => new FilesystemFlowSteps(
                sp.GetRequiredService<IFileStorageProvider>,
                // through the file service when the API is on (name rules, canonical paths, usage hooks)
                sp.GetService<Qodalis.Server.FileSystem.FileService>() is { } files
                    ? async (path, bytes, overwrite, ct) =>
                    {
                        try { await files.WriteAsync(path, bytes, overwrite ? new Qodalis.Server.FileSystem.FsWritePrecondition { Unconditional = true } : new Qodalis.Server.FileSystem.FsWritePrecondition { IfNoneMatch = "*" }, ct); }
                        catch (Qodalis.Server.FileSystem.FsApiException e) { throw FlowStepFrom(e); }
                    }
                    : null,
                // a read takes the same path rules (. and .. refused) on every storage
                sp.GetService<Qodalis.Server.FileSystem.FileService>() != null
                    ? path =>
                    {
                        try { return Qodalis.Server.FileSystem.FsPaths.Canonical(path); }
                        catch (Qodalis.Server.FileSystem.FsApiException e) { throw FlowStepFrom(e); }
                    }
                    : null));

        // Register DataExplorer services (always register so the controller can resolve)
        builder.Services.AddSingleton<DataExplorerRegistry>(sp =>
        {
            var registry = new DataExplorerRegistry { DropSchema = name => _ = sp.GetRequiredService<DataExplorerSchemaCache>().DropAsync(name) };
            var registrations = sp.GetServices<DataExplorerProviderRegistration>().ToList();
            var policies = sp.GetServices<DataExplorerSourcePolicy>().ToList();

            for (var index = 0; index < registrations.Count; index++)
            {
                var registration = registrations[index];
                IDataExplorerProvider provider;
                var options = registration.Options;
                if (registration.Deferred != null)
                {
                    // A plugin's source: built from its settings now, left out while they are missing
                    if (registration.Deferred() is not { } built) continue;
                    (provider, options) = built;
                }
                else if (registration.ProviderInstance != null)
                {
                    provider = registration.ProviderInstance;
                }
                else if (registration.ProviderType != null)
                {
                    provider = (IDataExplorerProvider)sp.GetRequiredService(registration.ProviderType);
                }
                else
                {
                    continue;
                }

                foreach (var policy in policies.Where(p => p.After <= index)) policy.Apply(options);
                registry.Register(provider, options, new DataExplorerRegistryMeta(options.Origin ?? registration.Origin ?? DataExplorerSourceConstants.Code));
            }

            return registry;
        });
        builder.Services.AddSingleton<IDataExplorerRegistry>(sp => sp.GetRequiredService<DataExplorerRegistry>());

        builder.Services.AddSingleton<DataExplorerExecutorService>();
        builder.Services.AddSingleton<IDataExplorerExecutorService>(sp => sp.GetRequiredService<DataExplorerExecutorService>());
        // The structured operations (objects, describe, browse, count, explain, export) and the running requests
        builder.Services.AddSingleton<IDataExplorerWorkbench>(sp => sp.GetRequiredService<DataExplorerExecutorService>());
        // The saved query store (a registered IDataExplorerSavedQueryStore, or the data explorer plugin's choice)
        builder.Services.AddSingleton<DataExplorerSavedQueryHost>();
        builder.Services.AddHostedService<DataExplorerSavedQueryValidator>();
        // The one cached read of a source's schema (route, `data schema`, `data_schema`); a private cache namespace, declared at start
        builder.Services.AddSingleton(sp => new DataExplorerSchemaCache(sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>(), sp.GetService<Qodalis.Server.Cache.QdRefreshGate>()));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<DataExplorerSchemaCache>());
        // The operations behind the data_* MCP tools and the `data` command (reads the sources, executor and saved queries on every call)
        builder.Services.AddSingleton(sp => new DataExplorerFacade(sp.GetRequiredService<IDataExplorerRegistry>(),
            sp.GetRequiredService<IDataExplorerExecutorService>(), sp.GetRequiredService<IDataExplorerWorkbench>(),
            sp.GetRequiredService<DataExplorerSavedQueryHost>(), sp));
        // For plugins: exists from the start (also with no source) and reads the sources when called
        builder.Services.AddSingleton<IQdDataExplorerService, DataExplorerService>();

        return builder;
    }

    /// <summary>Config providers: the default store and the stores per provider, the registry with the built-in providers, the service, its startup and MCP tools.</summary>
    private static void AddConfigServices(IServiceCollection services, QdBuilder qdBuilder)
    {
        var serverOptions = qdBuilder.ServerOptions;
        services.TryAddSingleton<IQdConfigStore, InMemoryConfigStore>();
        services.AddSingleton(sp =>
        {
            var registry = new QdConfigRegistry(sp.GetRequiredService<IQdConfigStore>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Config"));
            // The settings of plugins (code or marketplace) without a store of their own: in <data dir>/plugin-settings.json
            // while the server keeps its settings in memory, so they survive a restart; the host's stores still win
            if (registry.DefaultStore.GetType() == typeof(InMemoryConfigStore))
                foreach (var id in qdBuilder.ServerPlugins.StorelessSettings())
                    registry.SetStore(qdBuilder.ServerPlugins.PluginSettingsStore, id);
            // The host's stores per provider id: the options' map, then SetConfigStore(store, id) (the last one wins)
            foreach (var (providerId, store) in qdBuilder.ConfigOptions.Stores)
                registry.SetStore(store, providerId);
            foreach (var registration in sp.GetServices<QdConfigStoreRegistration>())
                registry.SetStore(registration.Factory(sp), registration.ProviderId);
            foreach (var provider in sp.GetServices<IQdConfigProvider>())
                registry.Add(provider);

            // The built-in providers (a provider the host registered under the same id wins)
            void BuiltIn(IQdConfigProvider provider)
            {
                if (!registry.Has(provider.Id)) registry.Add(provider);
            }
            BuiltIn(new QdServerConfigProvider(environment: () => sp.GetService<IHostEnvironment>()?.EnvironmentName));
            BuiltIn(new QdHostConfigProvider(() => HostOptions(serverOptions), sp.GetService<IConfiguration>(),
                qdBuilder.ConfigOptions.Environment));
            BuiltIn(QdRuntimeConfigProviders.Cors(serverOptions.AllowedOrigins, QdCorsMode.Origins));
            BuiltIn(QdRuntimeConfigProviders.Mcp(serverOptions.Mcp, QdRoutePolicy.McpPath));
            if (serverOptions.QdRoutes && sp.GetService<FileSystemOptions>() is { } fileSystem)
            {
                var storage = fileSystem.Provider?.Name ?? qdBuilder.FileStorageProvider?.Name ?? "os";
                BuiltIn(QdRuntimeConfigProviders.FileSystem(storage, fileSystem.AllowedPaths, fileSystem));
            }
            BuiltIn(QdSecretsConfigProvider.Create(qdBuilder.SecretsRuntime!.Live));
            BuiltIn(QdCustomConfigProvider.Create());
            registry.Start();
            return registry;
        });
        services.AddSingleton(sp =>
        {
            qdBuilder.RuntimeServices = sp;
            return new QdConfigService(sp.GetRequiredService<QdConfigRegistry>(), sp, sp.GetService<ILogger<QdConfigService>>())
            {
                ChoiceProviders = () => qdBuilder.Choices,
                Connections = () => qdBuilder.ConnectionHook,
            };
        });
        services.AddSingleton<IQdConfigService>(sp => sp.GetRequiredService<QdConfigService>());
        // Settings saved on another copy are read again here (contract 35.2); the admin plugin does the same for the Console plugins' settings
        services.TryAddSingleton(sp => new QdConfigReloader(sp.GetRequiredService<QdConfigRegistry>(), sp.GetRequiredService<QdServerInstance>().InstanceId,
            sp.GetService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>(), sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Config"), qdBuilder.ConfigOptions.CatchUp));
        // The settings store that cannot be reached fails the `config` entry and is pinged until it answers (contract 40)
        services.TryAddSingleton(sp => new QdConfigStoreHealth(sp.GetRequiredService<QdConfigRegistry>(), sp.GetService<Qodalis.Server.Abstractions.Health.IQdServiceHealth>(),
            qdBuilder.ConfigOptions.CatchUp.TimeProvider));
        // The vault starts before the settings that refer to it are read (it picks its store once the settings store settled)
        var secrets = qdBuilder.SecretsRuntime!;
        services.AddSingleton(secrets);
        // The providers read the server's services at request time; set when the choices are first resolved (the config service sets it too)
        services.AddSingleton(sp => { qdBuilder.RuntimeServices ??= sp; return qdBuilder.Choices; });
        services.AddSingleton(secrets.Vault);
        services.TryAddSingleton<Qodalis.Server.Abstractions.Secrets.IQdSecrets>(secrets.Vault);
        services.TryAddSingleton<Qodalis.Server.Abstractions.Secrets.IQdSecretUseCheck>(_ => new QdVaultSecretUseCheck(() => secrets.Ready ? secrets.Vault : null));
        services.TryAddSingleton<Qodalis.Server.Abstractions.Flows.IFlowSecretService>(_ => new QdVaultFlowSecretService(() => secrets.Ready ? secrets.Vault : null));
        services.AddSingleton(sp => new QdSecretsApi(secrets, () => sp.GetService<Qodalis.Server.Abstractions.Audit.IAuditStore>(),
            () => sp.GetService<IHttpContextAccessor>().GetQdPrincipal(), serverOptions)
        {
            UsedBy = name => secrets.Vault.Usages(name),
            SubjectLabels = async (kind, ids) =>
            {
                var provider = kind switch { "user" => "users", "plugin" => "plugins", "flow" => "flows", "token" => "tokens", "group" => "groups", _ => null };
                var found = new Dictionary<string, string>();
                if (provider == null) return found;
                qdBuilder.RuntimeServices ??= sp;
                foreach (var c in await qdBuilder.Choices.LookupAsync(provider, kind == "flow" && ids.Count == 1 ? ids[0] : null))
                    if (!string.IsNullOrEmpty(c.Label) && ids.Contains(c.Value)) found[c.Value] = c.Label;
                return found;
            },
            Reveals = new Qodalis.Server.Connections.QdActorRateLimit(qdBuilder.SecretsOptions.RevealRateLimitMax, qdBuilder.SecretsOptions.RevealRateLimitWindow),
            MountTests = new Qodalis.Server.Connections.QdActorRateLimit(qdBuilder.SecretsOptions.MountTestRateLimitMax, qdBuilder.SecretsOptions.MountTestRateLimitWindow),
            InputDir = Path.Combine(qdBuilder.ServerPlugins.DataDir, "secrets-input"),
            PlainTextSettings = () => QdSecretSettings.FindPlainTextSettingsAsync(sp.GetRequiredService<QdConfigRegistry>()),
            Migrate = () => QdSecretSettings.MigratePlainTextSettingsAsync(sp.GetRequiredService<QdConfigRegistry>(), secrets.Vault),
        });
        services.AddHostedService(sp => new QdSecretsStartup(secrets, qdBuilder.PluginServices, sp, qdBuilder));
        services.AddHostedService(sp => new Qodalis.Server.Connections.QdConnectionsStartup(qdBuilder, secrets, sp));
        services.AddSingleton(sp => qdBuilder.Connections ?? throw new InvalidOperationException("the connections service is not started yet"));
        services.AddSingleton(sp => new Qodalis.Server.Connections.QdConnectionsApi(() => qdBuilder.Connections, sp.GetRequiredService<QdSecretsApi>(),
            new Qodalis.Server.Connections.QdActorRateLimit(qdBuilder.ConnectionsOptions.RateLimitMax, qdBuilder.ConnectionsOptions.RateLimitWindow)));
        services.AddHostedService<QdConfigStartup>();
        // The stored data explorer sources: the manager exists before the upgrade (which stores a provider plugin's old source through it), the sources open after it
        services.AddSingleton(sp => new Qodalis.Server.DataSources.DataExplorerSourcesApi(
            () => qdBuilder.PluginServices.Get<Qodalis.Server.DataSources.DataExplorerSourceManager>(Qodalis.Server.Abstractions.DataExplorer.DataExplorerSourceConstants.ServiceId), sp.GetRequiredService<QdSecretsApi>()));
        services.AddHostedService(sp => new Qodalis.Server.DataSources.DataExplorerSourcesCreateStartup(qdBuilder, secrets, sp));
        // After the settings providers attached their stores: each plugin's old connection settings become connections, once
        services.AddHostedService(sp => new Qodalis.Server.Connections.QdConnectionsUpgradeStartup(qdBuilder, sp));
        services.AddHostedService(sp => new Qodalis.Server.DataSources.DataExplorerSourcesOpenStartup(qdBuilder, sp));
        services.AddMcpToolProvider<ConfigMcpToolProvider>();
    }

    /// <summary>Restart: the service (its runtime the options', else one in the container, else the real process) and its startup.</summary>
    private static void AddRestartServices(IServiceCollection services, QdBuilder qdBuilder)
    {
        var options = qdBuilder.RestartOptions;
        options.Validate();
        services.AddSingleton(sp => new QdServerRestart(options,
            options.Runtime ?? sp.GetService<IQdServerRestartRuntime>() ?? new QdServerProcessRuntime(
                sp.GetService<IHostApplicationLifetime>(),
                sp.GetService<Microsoft.Extensions.Options.IOptions<HostOptions>>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Restart")),
            sp, sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Restart"), sp.GetService<TimeProvider>()));
        services.AddSingleton<Qodalis.Server.Abstractions.Restart.IQdServerRestart>(sp => sp.GetRequiredService<QdServerRestart>());
        services.AddHostedService<QdServerRestartStartup>();
    }

    /// <summary>The notifications' file (the options', else <c>&lt;data dir&gt;/notifications.json</c>) and limits.</summary>
    private static void ConfigureNotifications(QdBuilder qdBuilder)
    {
        var options = qdBuilder.NotificationsOptions;
        options.Validate();
        qdBuilder.Notifications.Configure(new QdNotificationsOptions
        {
            Persist = options.Persist,
            File = options.File ?? Path.Combine(qdBuilder.ServerPlugins.DataDir, QdNotificationsOptions.FileName),
            MaxItems = options.MaxItems,
            MaxItemsPerUser = options.MaxItemsPerUser,
            MaxAgeDays = options.MaxAgeDays,
        });
    }

    /// <summary>Notifications: the builder's service in the container, its MCP tool and its startup (events, the server's own sources).</summary>
    private static void AddNotificationServices(IServiceCollection services, QdBuilder qdBuilder)
    {
        services.AddSingleton(qdBuilder.Notifications);
        services.AddSingleton<Qodalis.Server.Abstractions.Notifications.IQdNotifications>(qdBuilder.Notifications);
        services.AddMcpToolProvider<NotificationsMcpToolProvider>();
        services.AddHostedService(sp => new QdNotificationsStartup(qdBuilder.Notifications, sp));
    }

    private static IEnumerable<QdHostOption> HostOptions(QdServerOptions options) =>
    [
        new("qdRoutes", "CLI routes", "The CLI's routes and sockets are served", options.QdRoutes),
        new("enableShell", "Shell", "Interactive shell sessions are accepted", options.EnableShell),
        new("shellAuth", "Shell access", "How shell sessions are authorized",
            !options.EnableShell ? "none"
            : options.Shell.AllowAnonymous ? "anonymous"
            : options.Shell.Authorize != null ? "callback"
            : !string.IsNullOrEmpty(options.Shell.Token) ? "token"
            : options.RequireAuthentication ? "users" : "locked"),
        new("maxTableRows", "Table rows", "Rows a table returns without paging (0: no limit)", options.MaxTableRows),
        new("protected", "Protected", "An auth provider protects every route", options.RequireAuthentication),
        new("externalAuthentication", "External sign-in", "The host application signs users in", options.ExternalAuthentication),
        new("mcp", "MCP", "The MCP endpoint is served", options.Mcp is { Enabled: true }),
    ];
}

/// <summary>Config contexts of the callers of the server.</summary>
public static class QdConfigContexts
{
    /// <summary>
    /// The context of a request: the caller's principal when signed in (on a protected server, or the Qodalis Console's
    /// sign-in), else <see cref="Anonymous"/>.
    /// </summary>
    public static QdConfigContext Of(HttpContext? httpContext, QdServerOptions options, string via)
    {
        var principal = httpContext.GetQdPrincipal();
        if (principal == null) return Anonymous(options, via);
        return new QdConfigContext(new QdConfigCaller(principal.UserId, principal.UserName, principal.Permissions, principal.Groups, principal.TokenId),
            principal.Can, via);
    }

    /// <summary>
    /// A caller who is not signed in: nothing on a protected server; on a server without authentication every permission
    /// but <c>config:write</c> (unless <see cref="QdServerOptions.AllowAnonymousAdmin"/>).
    /// </summary>
    public static QdConfigContext Anonymous(QdServerOptions options, string via) =>
        new(null, permission => !options.RequireAuthentication && CliCommandPermissions.AnonymousCan(options, permission), via);
}

/// <summary>Creates the restart service when the server starts (its <c>startedAt</c>).</summary>
/// <summary>Starts the event bus: it attaches to the transport, adds the groups subscribed while mounting and sends the events held until now.</summary>
internal sealed class QdEventBusStartup(IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var catalog = services.GetService<IQdEventCatalog>();
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Events");
        // The first start of the host: events published while the plugins mounted were held
        var bus = _bus = services.GetService<QdEventBus>();
        if (bus != null) await bus.StartAsync(cancellationToken);
        if (bus != null)
        {
            // Kept for the stop: the container may be gone by then
            _copies = services.GetService<QdCopiesService>();
            _remoteLogs = services.GetService<QdRemoteLogs>();
            _readiness = services.GetService<QdReadiness>();
            _copies?.Start();
            _remoteLogs?.Start();
            _readiness?.EventsStarted(true);
        }
        if (bus != null && services.GetService<QdConfigReloader>() is { } reloader)
            _configReload = bus.Subscribe(QdConfigConstants.ChangedEvent, reloader.Handler("core"), new QdEventSubscribeOptions { Title = QdConfigReloader.Title, System = true });
        try
        {
            if (services.GetService<QdEventCustomTypes>() is { } custom)
            {
                // A first read that fails is not remembered (contract 23): the reload below tries again, so the loop is set up all the same
                try
                {
                    await custom.LoadAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning("Reading the custom event types failed; trying again within a minute: {Failure}", QdLogSafe.Failure(ex));
                }
                // Every copy reads the types again when one changed them, and once a minute besides (contract 21.1)
                async Task Reload()
                {
                    try
                    {
                        await custom.LoadAsync(CancellationToken.None);
                    }
                    catch (Exception ex)
                    {
                        logger?.LogWarning("Reading the custom event types failed: {Failure}", QdLogSafe.Failure(ex));
                    }
                }
                _reload = bus?.Subscribe(QdEventCustomTypes.TypesChangedEvent, (_, _) => Reload(), new QdEventSubscribeOptions { Title = "Reloads the custom event types", System = true });
                _timerCts = new CancellationTokenSource();
                var token = _timerCts.Token;
                _ = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(QdEventCustomTypes.ReloadInterval, services.GetService<TimeProvider>() ?? TimeProvider.System);
                    try
                    {
                        while (await timer.WaitForNextTickAsync(token)) await Reload();
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning("Reading the custom event types failed: {Failure}", QdLogSafe.Failure(ex));
        }
        if (logger != null && services.GetService<QdServerOptions>() is { } serverOptions && QdHostPolicy.Enforcing(serverOptions, services))
        {
            var names = QdHostPolicy.Names(serverOptions);
            logger.LogInformation("No sign-in: this server answers localhost, IP addresses{Names}; add host names with AllowedHosts or QD_ALLOWED_HOSTS", names.Count > 0 ? $" and {string.Join(", ", names)}" : "");
        }
        if (catalog != null && logger != null)
            foreach (var warning in catalog.DeprecationWarnings) logger.LogWarning("{Warning}", warning);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _timerCts?.Cancel();
        _reload?.Dispose();
        _configReload?.Dispose();
        _readiness?.EventsStarted(false);
        _copies?.Stop();
        _remoteLogs?.Stop();
        if (_bus != null) await _bus.StopAsync(cancellationToken);
    }

    private QdEventBus? _bus;
    private QdCopiesService? _copies;
    private QdRemoteLogs? _remoteLogs;
    private QdReadiness? _readiness;
    private IDisposable? _reload;
    private IDisposable? _configReload;
    private CancellationTokenSource? _timerCts;
}

internal sealed class QdServerRestartStartup(QdServerRestart restart) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _ = restart.StartedAt;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// When the server starts: the notifications publish on the server's bus, the events socket personalises
/// <c>notification:changed</c> per reader, and the server's own sources are synced: the security warning, and restart
/// required (now and on every <c>server:restart-required</c>). The plugins' are synced by the server plugins once their
/// settings were checked.
/// </summary>
internal sealed class QdNotificationsStartup(QdNotificationService notifications, IServiceProvider services) : IHostedService
{
    private IDisposable? _subscription;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var bus = services.GetService<IQdEventBus>();
        var options = services.GetService<QdServerOptions>();
        notifications.EventBus = () => bus;
        if (services.GetService<TimeProvider>() is { } time) notifications.Time = time;
        if (services.GetService<ILoggerFactory>() is { } factory) notifications.Logger = factory.CreateLogger("Qodalis.Server.Notifications");
        services.GetService<IQdEventSocketManager>()?.SetPersonalizer(Qodalis.Server.Abstractions.Notifications.QdNotificationConstants.ChangedEvent,
            (e, principal) => notifications.Personalize(e, QdNotificationViewer.Of(principal, options)));
        QdSystemNotifications.SyncAnonymousAdmin(notifications, options is { AllowAnonymousAdmin: true, RequireAuthentication: false });
        if (services.GetService<QdServerRestart>() is { } restart)
        {
            QdSystemNotifications.SyncRestart(notifications, restart.Pending());
            _subscription = bus?.Subscribe(Qodalis.Server.Abstractions.Restart.QdServerRestartConstants.RequiredEvent, (_, _) =>
            {
                QdSystemNotifications.SyncRestart(notifications, restart.Pending());
                return Task.CompletedTask;
            }, new QdEventSubscribeOptions { Title = "Shows or clears the restart notice", System = true });
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Taken once: a second stop (a host disposed while it stops) finds nothing to dispose
        Interlocked.Exchange(ref _subscription, null)?.Dispose();
        // The file is written 250 ms after a change: the shutdown writes what is still waiting
        notifications.Flush();
        return Task.CompletedTask;
    }
}

/// <summary>Loads and applies the stored settings when the server starts.</summary>
internal sealed class QdConfigStartup(QdConfigRegistry registry, ILogger<QdConfigStartup> logger, QdConfigReloader? reloader = null,
    Qodalis.Server.Abstractions.Health.IQdServiceHealth? health = null, QdConfigStoreHealth? storeHealth = null) : IHostedService
{
    /// <summary>The health entry of the settings store, listed only while the settings are kept in a store (contract 37).</summary>
    public const string HealthId = "config";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var listed = health != null && registry.HasDefaultStore;
        if (listed) health!.Register(HealthId, "Settings store", QdConfigStoreHelpers.DescribeName(QdConfigStoreHelpers.Describe(registry.DefaultStore)));
        try
        {
            await registry.ReadyAsync();
            if (listed) health!.ReportOk(HealthId);
        }
        catch (Exception ex)
        {
            logger.LogError("Loading the stored config settings failed: {Failure}", QdLogSafe.Failure(ex));
            if (listed)
            {
                if (storeHealth != null) storeHealth.Failing(ex.GetBaseException().Message);
                else health!.ReportFailure(HealthId, ex.GetBaseException().Message);
            }
        }
        // The comparison of the held versions with the store (contract 36)
        reloader?.Start();
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        reloader?.Stop();
        storeHealth?.Dispose();
        return Task.CompletedTask;
    }
}

/// <summary>Makes the host create the tool service at startup, which shares it as the plugin service <c>tools</c>.</summary>
internal sealed class ToolServiceStartup(Qodalis.Server.Tools.QdTools tools) : Microsoft.Extensions.Hosting.IHostedService
{
    public Qodalis.Server.Tools.QdTools Tools { get; } = tools;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
