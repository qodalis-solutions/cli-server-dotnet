using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Config;
using Qodalis.Cli.Events;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Qodalis.Cli.Controllers;
using Qodalis.Cli.Processors;
using Qodalis.Cli.Connections;
using Qodalis.Cli.FileSystem;
using Qodalis.Cli.Logging;
using Qodalis.Cli.Mcp;
using Qodalis.Cli.Restart;
using Qodalis.Cli.Models;
using Qodalis.Cli.Notifications;
using Qodalis.Cli.Plugin.FileSystem;
using Qodalis.Cli.Plugins;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Extensions;

/// <summary>
/// Extension methods for <see cref="IMvcBuilder"/> to register CLI services and controllers.
/// </summary>
public static class MvcBuilderExtensions
{
    /// <summary>
    /// Registers CLI controllers, services, and command processors with the MVC pipeline.
    /// </summary>
    /// <param name="builder">The MVC builder.</param>
    /// <param name="configure">Optional action to configure CLI processors, modules, and features.</param>
    /// <returns>The MVC builder for chaining.</returns>
    public static IMvcBuilder AddCli(this IMvcBuilder builder, Action<CliBuilder>? configure = null)
    {
        var cliBuilder = new CliBuilder(builder.Services);
        // The bus attaches to its transport before every other hosted service of the plugins starts (contract 4.3)
        builder.Services.AddHostedService(sp => new CliEventBusStartup(sp));
        configure?.Invoke(cliBuilder);
        // The secrets vault: its master key is read now (a malformed one stops the server here, naming the variable); its records are loaded once the settings store settled
        cliBuilder.SecretsRuntime = new CliSecretsRuntime(cliBuilder.SecretsOptions, cliBuilder.ServerPlugins.DataDir, new CliPluginLogger("Qodalis.Cli.Secrets"));
        // Notifications: their file is known now (the data directory), before the plugins publish
        ConfigureNotifications(cliBuilder);

        // The plugins added in code (cli.AddPlugin) and those installed at runtime from the marketplace, in their declared
        // order after the host's own registrations (a failing one is left out and its error kept; the server starts all the same)
        var serverPlugins = cliBuilder.ServerPlugins;
        foreach (var (entry, id, options) in cliBuilder.CodePlugins) serverPlugins.AddCode(entry, id, options);
        serverPlugins.Load(cliBuilder);
        builder.Services.AddSingleton(serverPlugins);
        // The data directory (installed plugins and their file manifests, the plugins' settings) is never served by the
        // filesystem API, even below an allowed path
        if (cliBuilder.FileSystemApiOptions is { } fileSystem && !fileSystem.DeniedPaths.Contains(serverPlugins.DataDir))
            fileSystem.DeniedPaths.Add(serverPlugins.DataDir);
        builder.Services.AddHostedService(sp => new CliServerPluginsStartup(serverPlugins, sp));

        // Without CLI routes neither core's controllers nor any plugin's are added, and those MVC discovers on its own
        // (a Web SDK host lists every referenced MVC assembly as an application part) are removed.
        if (!cliBuilder.ServerOptions.CliRoutes)
        {
            builder.PartManager.FeatureProviders.Add(new CliControllerFilter(cliBuilder.AdditionalAssemblyParts));
        }
        else
        {
            builder.PartManager.ApplicationParts
                .Add(new AssemblyPart(typeof(CliController).Assembly));
            // A plugin assembly the host merely references (no plugin added it) routes nothing
            builder.PartManager.FeatureProviders.Add(new CliUnusedPluginControllerFilter(cliBuilder.AdditionalAssemblyParts));

            // Add any additional assembly parts registered by plugins
            foreach (var assembly in cliBuilder.AdditionalAssemblyParts)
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
            if (cliBuilder.ServerOptions.CliRoutes && cliBuilder.HasDataExplorer && registry.FindProcessor("data") == null)
            {
                registry.Register(new DataCommandProcessor(() => sp.GetService<DataExplorerFacade>(), () => sp.GetService<Qodalis.Cli.DataSources.DataExplorerSourcesApi>()));
            }
            // The config command (unless the host registered its own)
            if (cliBuilder.ServerOptions.CliRoutes && cliBuilder.ConfigOptions.Command && registry.FindProcessor("config") == null)
            {
                registry.Register(new CliConfigCommandProcessor(sp.GetRequiredService<ICliConfigService>(),
                    () => CliConfigContexts.Of(sp.GetService<IHttpContextAccessor>()?.HttpContext, cliBuilder.ServerOptions, "terminal")));
            }
            // The notifications command (unless the host registered its own)
            if (cliBuilder.ServerOptions.CliRoutes && registry.FindProcessor("notifications") == null)
            {
                registry.Register(new CliNotificationsCommandProcessor(cliBuilder.Notifications,
                    () => CliNotificationViewer.Of(sp.GetService<IHttpContextAccessor>().GetCliPrincipal(), cliBuilder.ServerOptions)));
            }
            // The events command (unless the host registered its own)
            if (cliBuilder.ServerOptions.CliRoutes && registry.FindProcessor("events") == null)
            {
                registry.Register(new CliEventsCommandProcessor(cliBuilder.EventCatalog, () => sp.GetService<ICliEventBus>(),
                    () => sp.GetService<IHttpContextAccessor>().GetCliPrincipal(), () => sp.GetService<CliEventsApi>()));
            }
            // The cache command (unless the host registered its own)
            if (cliBuilder.ServerOptions.CliRoutes && registry.FindProcessor("cache") == null)
            {
                registry.Register(new CliCacheCommandProcessor(() => sp.GetService<Qodalis.Cli.Cache.CliCacheApi>(), () => sp.GetService<IHttpContextAccessor>().GetCliPrincipal()));
            }
            // The secrets command (unless the host registered its own)
            if (cliBuilder.ServerOptions.CliRoutes && registry.FindProcessor("secrets") == null)
            {
                registry.Register(new CliSecretsCommandProcessor(() => sp.GetRequiredService<CliSecretsApi>()));
            }
            if (cliBuilder.ServerOptions.CliRoutes && registry.FindProcessor("connections") == null)
            {
                registry.Register(new CliConnectionsCommandProcessor(() => sp.GetRequiredService<CliConnectionsApi>()));
            }
            return registry;
        });
        builder.Services.AddSingleton<ICliEventCatalog>(cliBuilder.EventCatalog);
        builder.Services.AddSingleton(cliBuilder.EventCatalog);

        AddConfigServices(builder.Services, cliBuilder);
        AddRestartServices(builder.Services, cliBuilder);
        AddNotificationServices(builder.Services, cliBuilder);

        builder.Services.AddSingleton(new CliInstalledPlugins(cliBuilder.InstalledPlugins));
        builder.Services.AddSingleton(cliBuilder.PluginServices);
        // The runtime registry: the builder's extensions when first resolved, then pages added and removed at runtime
        builder.Services.AddSingleton(_ => new CliConsoleExtensions(cliBuilder.ConsoleExtensions));
#pragma warning disable CS0618 // the old name resolves to the same extensions
        builder.Services.AddSingleton(sp => new CliDashboardExtensions(sp.GetRequiredService<CliConsoleExtensions>()));
#pragma warning restore CS0618

        var serverOptions = cliBuilder.ServerOptions;
        builder.Services.AddSingleton(serverOptions);
        builder.Services.Configure<MvcOptions>(o => o.Filters.Add(new CliAuthenticationGuardFilter()));
        // The default CORS policy follows the live list of allowed origins (the cors config provider changes it at
        // runtime): an empty list sends no CORS headers. Applied where the host calls app.UseCors().
        builder.Services.AddCors(o => o.AddDefaultPolicy(policy => policy
            .SetIsOriginAllowed(serverOptions.IsOriginAllowed)
            .AllowAnyMethod()
            .AllowAnyHeader()));

        builder.Services.TryAddSingleton<CliCommandUsage>();
        builder.Services.AddSingleton<ICliCommandExecutorService, CliCommandExecutorService>();
        builder.Services.AddSingleton<Qodalis.Cli.Abstractions.Commands.ICliPluginCommandExecutor, CliPluginCommandExecutor>();
        builder.Services.TryAddSingleton<CliPromptBroker>();
        builder.Services.AddSingleton<ICliServerInfoService, CliServerInfoService>();
        builder.Services.AddSingleton<CliMcpServer>();
        // One event bus per server; the events WebSocket subscribes to it (a host may register its own bus first)
        builder.Services.TryAddSingleton(sp => CliServerInstance.From(sp.GetRequiredService<CliServerOptions>()));
        builder.Services.TryAddSingleton(sp =>
        {
            var transport = CliEventTransports.Resolve(sp.GetServices<ICliEventTransport>(), sp.GetRequiredService<CliServerOptions>());
            return new CliEventBus(sp.GetService<ILogger<CliEventBus>>(), sp.GetService<TimeProvider>(), new CliEventBusOptions
            {
                Catalog = () => sp.GetService<ICliEventCatalog>(),
                InstanceId = sp.GetRequiredService<CliServerInstance>().InstanceId,
                Transport = transport,
                Health = sp.GetService<Qodalis.Cli.Abstractions.Health.ICliServiceHealth>(),
                Trusted = cliBuilder.EventTrust,
                Stats = sp.GetRequiredService<CliServerOptions>().EventStatsEnabled(),
            });
        });
        builder.Services.TryAddSingleton<ICliEventBus>(sp => sp.GetRequiredService<CliEventBus>());
        // The cache: one per server, over the store a plugin mounted or memory (contract section 11)
        builder.Services.TryAddSingleton(sp => new Qodalis.Cli.Cache.CliCache(new Qodalis.Cli.Cache.CliCacheInit
        {
            Store = Qodalis.Cli.Cache.CliCacheStores.Resolve(sp.GetServices<Qodalis.Cli.Abstractions.Cache.ICliCacheStore>(), serverOptions.Cache, sp.GetService<TimeProvider>()),
            DefaultTtl = serverOptions.Cache.ResolveDefaultTtl(),
            MaxEntryBytes = serverOptions.Cache.ResolveMaxEntryBytes(),
            Time = sp.GetService<TimeProvider>() ?? TimeProvider.System,
            Health = sp.GetService<Qodalis.Cli.Abstractions.Health.ICliServiceHealth>(),
            Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Cache"),
            Bus = sp.GetRequiredService<CliEventBus>().SystemView("cache"),
        }));
        builder.Services.TryAddSingleton<Qodalis.Cli.Abstractions.Cache.ICliCache>(sp => sp.GetRequiredService<Qodalis.Cli.Cache.CliCache>());
        builder.Services.TryAddSingleton<Qodalis.Cli.Cache.CliCacheApi>();
        builder.Services.TryAddSingleton<Qodalis.Cli.Cache.CliRefreshGate>(sp => new Qodalis.Cli.Cache.CliRefreshGate(sp.GetService<TimeProvider>()));
        builder.Services.AddHostedService<Qodalis.Cli.Cache.CliCacheStartup>();
        builder.Services.TryAddSingleton(sp => new CliEventCustomTypes(cliBuilder.EventCatalog, () => sp.GetRequiredService<ICliConfigStore>(), null, () => sp.GetService<CliEventBus>()));
        // Who reacts to events: plugins say what their catch-all groups do, the bus and the sockets give the rest (contract 26)
        builder.Services.TryAddSingleton(sp =>
        {
            var registry = new CliEventSubscribersRegistry(() => sp.GetService<CliEventBus>(), () => sp.GetService<ICliEventSocketManager>()?.GetSubscriptionPatterns() ?? [],
                sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Events"), sp.GetService<TimeProvider>());
            cliBuilder.PluginServices.Set(CliEventSubscribers.Service, registry);
            return registry;
        });
        builder.Services.TryAddSingleton<ICliEventSubscribers>(sp => sp.GetRequiredService<CliEventSubscribersRegistry>());
        builder.Services.TryAddSingleton<CliEventsApi>();
        // Every copy is visible (contract 29.1): heartbeats, the copies list, forwarded warnings, the readiness probe
        builder.Services.TryAddSingleton(sp => CliCopiesFactory.Create(sp, cliBuilder.PluginServices));
        builder.Services.TryAddSingleton(sp => new CliRemoteLogs(sp.GetRequiredService<CliEventBus>(), () => cliBuilder.PluginServices.Get<Action<CliRemoteLogEntry>>(CliRemoteLogs.Service)));
        builder.Services.TryAddSingleton<CliReadiness>();
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Qodalis.Cli.Abstractions.Health.ICliAttentionProvider, CliCopiesAttentionProvider>());
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Microsoft.AspNetCore.Hosting.IStartupFilter, CliHostGuardStartupFilter>());
        // Outside services the host reports on and "needs attention": the built-in contributor lists the failing services
        builder.Services.TryAddSingleton<Qodalis.Cli.Abstractions.Health.ICliServiceHealth>(sp =>
        {
            var health = new Qodalis.Cli.Health.CliServiceHealth(sp.GetService<TimeProvider>());
            // For plugins (contract 37): the registry as the plugin service `health`
            cliBuilder.PluginServices.Set(Qodalis.Cli.Abstractions.Health.CliPluginHealth.Service, health);
            return health;
        });
        builder.Services.TryAddEnumerable(ServiceDescriptor.Singleton<Qodalis.Cli.Abstractions.Health.ICliAttentionProvider, Qodalis.Cli.Health.ServiceHealthAttentionProvider>());
        builder.Services.TryAddSingleton<Qodalis.Cli.Health.CliAttentionService>();
        builder.Services.TryAddSingleton(_ => Qodalis.Cli.Health.CliAppInfo.FromEnvironment());
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton<ICliEventSocketManager, CliEventSocketManager>();
        builder.Services.AddSingleton<ICliLogSocketManager, CliLogSocketManager>();
        builder.Services.AddSingleton<ILoggerProvider, WebSocketLoggerProvider>();
        builder.Services.AddSingleton<CliPluginSocketSessions>();
        builder.Services.AddSingleton<ICliPluginSocketSessions>(sp => sp.GetRequiredService<CliPluginSocketSessions>());
        builder.Services.AddSingleton<CliShellSessionRegistry>();
        builder.Services.AddSingleton<ICliShellSessions>(sp => sp.GetRequiredService<CliShellSessionRegistry>());
        builder.Services.AddSingleton<IShellSessionManager, ShellSessionManager>();

        // Register IFileStorageProvider as singleton, publishing fs:changed after every change (API, MCP tools, ...)
        var fileStorage = cliBuilder.FileStorageProvider ?? new InMemoryFileStorageProvider();
        builder.Services.AddSingleton<IFileStorageProvider>(sp => new CliEventFileStorageProvider(
            fileStorage, sp.GetRequiredService<ICliEventBus>(), sp.GetService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()));
        // The flows plugin lists filesystem.read and filesystem.write when it is mounted and a file storage is set (they go through the same storage, so the same path rules)
        if (cliBuilder.FileStorageProvider != null)
            builder.Services.AddSingleton<Qodalis.Cli.Abstractions.Flows.IFlowStepProvider>(sp => new FilesystemFlowSteps(sp.GetRequiredService<IFileStorageProvider>));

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
        builder.Services.AddSingleton(sp => new DataExplorerSchemaCache(sp.GetService<Qodalis.Cli.Abstractions.Cache.ICliCache>(), sp.GetService<Qodalis.Cli.Cache.CliRefreshGate>()));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<DataExplorerSchemaCache>());
        // The operations behind the data_* MCP tools and the `data` command (reads the sources, executor and saved queries on every call)
        builder.Services.AddSingleton(sp => new DataExplorerFacade(sp.GetRequiredService<IDataExplorerRegistry>(),
            sp.GetRequiredService<IDataExplorerExecutorService>(), sp.GetRequiredService<IDataExplorerWorkbench>(),
            sp.GetRequiredService<DataExplorerSavedQueryHost>(), sp));
        // For plugins: exists from the start (also with no source) and reads the sources when called
        builder.Services.AddSingleton<ICliDataExplorerService, DataExplorerService>();

        return builder;
    }

    /// <summary>Config providers: the default store and the stores per provider, the registry with the built-in providers, the service, its startup and MCP tools.</summary>
    private static void AddConfigServices(IServiceCollection services, CliBuilder cliBuilder)
    {
        var serverOptions = cliBuilder.ServerOptions;
        services.TryAddSingleton<ICliConfigStore, InMemoryConfigStore>();
        services.AddSingleton(sp =>
        {
            var registry = new CliConfigRegistry(sp.GetRequiredService<ICliConfigStore>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Config"));
            // The settings of plugins (code or marketplace) without a store of their own: in <data dir>/plugin-settings.json
            // while the server keeps its settings in memory, so they survive a restart; the host's stores still win
            if (registry.DefaultStore.GetType() == typeof(InMemoryConfigStore))
                foreach (var id in cliBuilder.ServerPlugins.StorelessSettings())
                    registry.SetStore(cliBuilder.ServerPlugins.PluginSettingsStore, id);
            // The host's stores per provider id: the options' map, then SetConfigStore(store, id) (the last one wins)
            foreach (var (providerId, store) in cliBuilder.ConfigOptions.Stores)
                registry.SetStore(store, providerId);
            foreach (var registration in sp.GetServices<CliConfigStoreRegistration>())
                registry.SetStore(registration.Factory(sp), registration.ProviderId);
            foreach (var provider in sp.GetServices<ICliConfigProvider>())
                registry.Add(provider);

            // The built-in providers (a provider the host registered under the same id wins)
            void BuiltIn(ICliConfigProvider provider)
            {
                if (!registry.Has(provider.Id)) registry.Add(provider);
            }
            BuiltIn(new CliServerConfigProvider(environment: () => sp.GetService<IHostEnvironment>()?.EnvironmentName));
            BuiltIn(new CliHostConfigProvider(() => HostOptions(serverOptions), sp.GetService<IConfiguration>(),
                cliBuilder.ConfigOptions.Environment));
            BuiltIn(CliRuntimeConfigProviders.Cors(serverOptions.AllowedOrigins, CliCorsMode.Origins));
            BuiltIn(CliRuntimeConfigProviders.Mcp(serverOptions.Mcp, CliRoutePolicy.McpPath));
            if (serverOptions.CliRoutes && sp.GetService<FileSystemOptions>() is { } fileSystem)
            {
                var storage = fileSystem.Provider?.Name ?? cliBuilder.FileStorageProvider?.Name ?? "os";
                BuiltIn(CliRuntimeConfigProviders.FileSystem(storage, fileSystem.AllowedPaths));
            }
            BuiltIn(CliSecretsConfigProvider.Create(cliBuilder.SecretsRuntime!.Live));
            BuiltIn(CliCustomConfigProvider.Create());
            registry.Start();
            return registry;
        });
        services.AddSingleton(sp =>
        {
            cliBuilder.RuntimeServices = sp;
            return new CliConfigService(sp.GetRequiredService<CliConfigRegistry>(), sp, sp.GetService<ILogger<CliConfigService>>())
            {
                ChoiceProviders = () => cliBuilder.Choices,
                Connections = () => cliBuilder.ConnectionHook,
            };
        });
        services.AddSingleton<ICliConfigService>(sp => sp.GetRequiredService<CliConfigService>());
        // Settings saved on another copy are read again here (contract 35.2); the admin plugin does the same for the Console plugins' settings
        services.TryAddSingleton(sp => new CliConfigReloader(sp.GetRequiredService<CliConfigRegistry>(), sp.GetRequiredService<CliServerInstance>().InstanceId,
            sp.GetService<Qodalis.Cli.Abstractions.Health.ICliServiceHealth>(), sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Config"), cliBuilder.ConfigOptions.CatchUp));
        // The settings store that cannot be reached fails the `config` entry and is pinged until it answers (contract 40)
        services.TryAddSingleton(sp => new CliConfigStoreHealth(sp.GetRequiredService<CliConfigRegistry>(), sp.GetService<Qodalis.Cli.Abstractions.Health.ICliServiceHealth>(),
            cliBuilder.ConfigOptions.CatchUp.TimeProvider));
        // The vault starts before the settings that refer to it are read (it picks its store once the settings store settled)
        var secrets = cliBuilder.SecretsRuntime!;
        services.AddSingleton(secrets);
        // The providers read the server's services at request time; set when the choices are first resolved (the config service sets it too)
        services.AddSingleton(sp => { cliBuilder.RuntimeServices ??= sp; return cliBuilder.Choices; });
        services.AddSingleton(secrets.Vault);
        services.TryAddSingleton<Qodalis.Cli.Abstractions.Secrets.ICliSecrets>(secrets.Vault);
        services.TryAddSingleton<Qodalis.Cli.Abstractions.Secrets.ICliSecretUseCheck>(_ => new CliVaultSecretUseCheck(() => secrets.Ready ? secrets.Vault : null));
        services.TryAddSingleton<Qodalis.Cli.Abstractions.Flows.IFlowSecretService>(_ => new CliVaultFlowSecretService(() => secrets.Ready ? secrets.Vault : null));
        services.AddSingleton(sp => new CliSecretsApi(secrets, () => sp.GetService<Qodalis.Cli.Abstractions.Audit.IAuditStore>(),
            () => sp.GetService<IHttpContextAccessor>().GetCliPrincipal(), serverOptions)
        {
            UsedBy = name => secrets.Vault.Usages(name),
            SubjectLabels = async (kind, ids) =>
            {
                var provider = kind switch { "user" => "users", "plugin" => "plugins", "flow" => "flows", "token" => "tokens", "group" => "groups", _ => null };
                var found = new Dictionary<string, string>();
                if (provider == null) return found;
                cliBuilder.RuntimeServices ??= sp;
                foreach (var c in await cliBuilder.Choices.LookupAsync(provider, kind == "flow" && ids.Count == 1 ? ids[0] : null))
                    if (!string.IsNullOrEmpty(c.Label) && ids.Contains(c.Value)) found[c.Value] = c.Label;
                return found;
            },
            Reveals = new Qodalis.Cli.Connections.CliActorRateLimit(cliBuilder.SecretsOptions.RevealRateLimitMax, cliBuilder.SecretsOptions.RevealRateLimitWindow),
            MountTests = new Qodalis.Cli.Connections.CliActorRateLimit(cliBuilder.SecretsOptions.MountTestRateLimitMax, cliBuilder.SecretsOptions.MountTestRateLimitWindow),
            InputDir = Path.Combine(cliBuilder.ServerPlugins.DataDir, "secrets-input"),
            PlainTextSettings = () => CliSecretSettings.FindPlainTextSettingsAsync(sp.GetRequiredService<CliConfigRegistry>()),
            Migrate = () => CliSecretSettings.MigratePlainTextSettingsAsync(sp.GetRequiredService<CliConfigRegistry>(), secrets.Vault),
        });
        services.AddHostedService(sp => new CliSecretsStartup(secrets, cliBuilder.PluginServices, sp, cliBuilder));
        services.AddHostedService(sp => new Qodalis.Cli.Connections.CliConnectionsStartup(cliBuilder, secrets, sp));
        services.AddSingleton(sp => cliBuilder.Connections ?? throw new InvalidOperationException("the connections service is not started yet"));
        services.AddSingleton(sp => new Qodalis.Cli.Connections.CliConnectionsApi(() => cliBuilder.Connections, sp.GetRequiredService<CliSecretsApi>(),
            new Qodalis.Cli.Connections.CliActorRateLimit(cliBuilder.ConnectionsOptions.RateLimitMax, cliBuilder.ConnectionsOptions.RateLimitWindow)));
        services.AddHostedService<CliConfigStartup>();
        // The stored data explorer sources: the manager exists before the upgrade (which stores a provider plugin's old source through it), the sources open after it
        services.AddSingleton(sp => new Qodalis.Cli.DataSources.DataExplorerSourcesApi(
            () => cliBuilder.PluginServices.Get<Qodalis.Cli.DataSources.DataExplorerSourceManager>(Qodalis.Cli.Abstractions.DataExplorer.DataExplorerSourceConstants.ServiceId), sp.GetRequiredService<CliSecretsApi>()));
        services.AddHostedService(sp => new Qodalis.Cli.DataSources.DataExplorerSourcesCreateStartup(cliBuilder, secrets, sp));
        // After the settings providers attached their stores: each plugin's old connection settings become connections, once
        services.AddHostedService(sp => new Qodalis.Cli.Connections.CliConnectionsUpgradeStartup(cliBuilder, sp));
        services.AddHostedService(sp => new Qodalis.Cli.DataSources.DataExplorerSourcesOpenStartup(cliBuilder, sp));
        services.AddMcpToolProvider<ConfigMcpToolProvider>();
    }

    /// <summary>Restart: the service (its runtime the options', else one in the container, else the real process) and its startup.</summary>
    private static void AddRestartServices(IServiceCollection services, CliBuilder cliBuilder)
    {
        var options = cliBuilder.RestartOptions;
        options.Validate();
        services.AddSingleton(sp => new CliServerRestart(options,
            options.Runtime ?? sp.GetService<ICliServerRestartRuntime>() ?? new CliServerProcessRuntime(
                sp.GetService<IHostApplicationLifetime>(),
                sp.GetService<Microsoft.Extensions.Options.IOptions<HostOptions>>(),
                sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Restart")),
            sp, sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Restart"), sp.GetService<TimeProvider>()));
        services.AddSingleton<Qodalis.Cli.Abstractions.Restart.ICliServerRestart>(sp => sp.GetRequiredService<CliServerRestart>());
        services.AddHostedService<CliServerRestartStartup>();
    }

    /// <summary>The notifications' file (the options', else <c>&lt;data dir&gt;/notifications.json</c>) and limits.</summary>
    private static void ConfigureNotifications(CliBuilder cliBuilder)
    {
        var options = cliBuilder.NotificationsOptions;
        options.Validate();
        cliBuilder.Notifications.Configure(new CliNotificationsOptions
        {
            Persist = options.Persist,
            File = options.File ?? Path.Combine(cliBuilder.ServerPlugins.DataDir, CliNotificationsOptions.FileName),
            MaxItems = options.MaxItems,
            MaxItemsPerUser = options.MaxItemsPerUser,
            MaxAgeDays = options.MaxAgeDays,
        });
    }

    /// <summary>Notifications: the builder's service in the container, its MCP tool and its startup (events, the server's own sources).</summary>
    private static void AddNotificationServices(IServiceCollection services, CliBuilder cliBuilder)
    {
        services.AddSingleton(cliBuilder.Notifications);
        services.AddSingleton<Qodalis.Cli.Abstractions.Notifications.ICliNotifications>(cliBuilder.Notifications);
        services.AddMcpToolProvider<NotificationsMcpToolProvider>();
        services.AddHostedService(sp => new CliNotificationsStartup(cliBuilder.Notifications, sp));
    }

    private static IEnumerable<CliHostOption> HostOptions(CliServerOptions options) =>
    [
        new("cliRoutes", "CLI routes", "The CLI's routes and sockets are served", options.CliRoutes),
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
public static class CliConfigContexts
{
    /// <summary>
    /// The context of a request: the caller's principal when signed in (on a protected server, or the Qodalis Console's
    /// sign-in), else <see cref="Anonymous"/>.
    /// </summary>
    public static CliConfigContext Of(HttpContext? httpContext, CliServerOptions options, string via)
    {
        var principal = httpContext.GetCliPrincipal();
        if (principal == null) return Anonymous(options, via);
        return new CliConfigContext(new CliConfigCaller(principal.UserId, principal.UserName, principal.Permissions, principal.Groups, principal.TokenId),
            principal.Can, via);
    }

    /// <summary>
    /// A caller who is not signed in: nothing on a protected server; on a server without authentication every permission
    /// but <c>config:write</c> (unless <see cref="CliServerOptions.AllowAnonymousAdmin"/>).
    /// </summary>
    public static CliConfigContext Anonymous(CliServerOptions options, string via) =>
        new(null, permission => !options.RequireAuthentication && CliCommandPermissions.AnonymousCan(options, permission), via);
}

/// <summary>Creates the restart service when the server starts (its <c>startedAt</c>).</summary>
/// <summary>Starts the event bus: it attaches to the transport, adds the groups subscribed while mounting and sends the events held until now.</summary>
internal sealed class CliEventBusStartup(IServiceProvider services) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var catalog = services.GetService<ICliEventCatalog>();
        var logger = services.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Events");
        // The first start of the host: events published while the plugins mounted were held
        var bus = _bus = services.GetService<CliEventBus>();
        if (bus != null) await bus.StartAsync(cancellationToken);
        if (bus != null)
        {
            // Kept for the stop: the container may be gone by then
            _copies = services.GetService<CliCopiesService>();
            _remoteLogs = services.GetService<CliRemoteLogs>();
            _readiness = services.GetService<CliReadiness>();
            _copies?.Start();
            _remoteLogs?.Start();
            _readiness?.EventsStarted(true);
        }
        if (bus != null && services.GetService<CliConfigReloader>() is { } reloader)
            _configReload = bus.Subscribe(CliConfigConstants.ChangedEvent, reloader.Handler("core"), new CliEventSubscribeOptions { Title = CliConfigReloader.Title, System = true });
        try
        {
            if (services.GetService<CliEventCustomTypes>() is { } custom)
            {
                // A first read that fails is not remembered (contract 23): the reload below tries again, so the loop is set up all the same
                try
                {
                    await custom.LoadAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning("Reading the custom event types failed; trying again within a minute: {Failure}", CliLogSafe.Failure(ex));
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
                        logger?.LogWarning("Reading the custom event types failed: {Failure}", CliLogSafe.Failure(ex));
                    }
                }
                _reload = bus?.Subscribe(CliEventCustomTypes.TypesChangedEvent, (_, _) => Reload(), new CliEventSubscribeOptions { Title = "Reloads the custom event types", System = true });
                _timerCts = new CancellationTokenSource();
                var token = _timerCts.Token;
                _ = Task.Run(async () =>
                {
                    using var timer = new PeriodicTimer(CliEventCustomTypes.ReloadInterval, services.GetService<TimeProvider>() ?? TimeProvider.System);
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
            logger?.LogWarning("Reading the custom event types failed: {Failure}", CliLogSafe.Failure(ex));
        }
        if (logger != null && services.GetService<CliServerOptions>() is { } serverOptions && CliHostPolicy.Enforcing(serverOptions, services))
        {
            var names = CliHostPolicy.Names(serverOptions);
            logger.LogInformation("No sign-in: this server answers localhost, IP addresses{Names}; add host names with AllowedHosts or QCLI_ALLOWED_HOSTS", names.Count > 0 ? $" and {string.Join(", ", names)}" : "");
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

    private CliEventBus? _bus;
    private CliCopiesService? _copies;
    private CliRemoteLogs? _remoteLogs;
    private CliReadiness? _readiness;
    private IDisposable? _reload;
    private IDisposable? _configReload;
    private CancellationTokenSource? _timerCts;
}

internal sealed class CliServerRestartStartup(CliServerRestart restart) : IHostedService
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
internal sealed class CliNotificationsStartup(CliNotificationService notifications, IServiceProvider services) : IHostedService
{
    private IDisposable? _subscription;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var bus = services.GetService<ICliEventBus>();
        var options = services.GetService<CliServerOptions>();
        notifications.EventBus = () => bus;
        if (services.GetService<TimeProvider>() is { } time) notifications.Time = time;
        if (services.GetService<ILoggerFactory>() is { } factory) notifications.Logger = factory.CreateLogger("Qodalis.Cli.Notifications");
        services.GetService<ICliEventSocketManager>()?.SetPersonalizer(Qodalis.Cli.Abstractions.Notifications.CliNotificationConstants.ChangedEvent,
            (e, principal) => notifications.Personalize(e, CliNotificationViewer.Of(principal, options)));
        CliSystemNotifications.SyncAnonymousAdmin(notifications, options is { AllowAnonymousAdmin: true, RequireAuthentication: false });
        if (services.GetService<CliServerRestart>() is { } restart)
        {
            CliSystemNotifications.SyncRestart(notifications, restart.Pending());
            _subscription = bus?.Subscribe(Qodalis.Cli.Abstractions.Restart.CliServerRestartConstants.RequiredEvent, (_, _) =>
            {
                CliSystemNotifications.SyncRestart(notifications, restart.Pending());
                return Task.CompletedTask;
            }, new CliEventSubscribeOptions { Title = "Shows or clears the restart notice", System = true });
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
internal sealed class CliConfigStartup(CliConfigRegistry registry, ILogger<CliConfigStartup> logger, CliConfigReloader? reloader = null,
    Qodalis.Cli.Abstractions.Health.ICliServiceHealth? health = null, CliConfigStoreHealth? storeHealth = null) : IHostedService
{
    /// <summary>The health entry of the settings store, listed only while the settings are kept in a store (contract 37).</summary>
    public const string HealthId = "config";

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var listed = health != null && registry.HasDefaultStore;
        if (listed) health!.Register(HealthId, "Settings store", CliConfigStoreHelpers.DescribeName(CliConfigStoreHelpers.Describe(registry.DefaultStore)));
        try
        {
            await registry.ReadyAsync();
            if (listed) health!.ReportOk(HealthId);
        }
        catch (Exception ex)
        {
            logger.LogError("Loading the stored config settings failed: {Failure}", CliLogSafe.Failure(ex));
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
