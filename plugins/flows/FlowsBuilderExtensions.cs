using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Commands;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Abstractions.Notifications;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Extensions;

/// <summary>Registers the flows plugin.</summary>
public static class FlowsBuilderExtensions
{
    /// <summary>
    /// Adds the flows service: the step registry with the built-in step types, an in-memory store (<c>AddFlowsEfCore</c> replaces it, in either order),
    /// the <c>flow:*</c> events, <see cref="FlowsService"/>, and the run engine with its <see cref="FlowWorker"/> (a hosted service) and compiled cache. The event and schedule triggers (<see cref="FlowTriggers"/>, a hosted service; schedules need the jobs plugin) and
    /// the API come with later parts of the plugin. Once per builder.
    /// </summary>
    public static CliBuilder AddFlows(this CliBuilder builder, Action<FlowsServiceSettings>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(FlowsService))) return builder;
        var settings = new FlowsServiceSettings();
        configure?.Invoke(settings);

        builder.AddEventsOnce(FlowsEvents.Source, FlowsEvents.Declare);
        builder.AddPermissionsOnce("flows", p => p.Group("Flows")
            .Add(FlowsPermissions.Read, "See flows, their versions and runs")
            .Add(FlowsPermissions.Edit, "Create, change, duplicate and delete flows")
            .Add(FlowsPermissions.Publish, "Publish versions of flows and enable or disable them")
            .Add(FlowsPermissions.Run, "Start, cancel and retry runs of flows")
            .Add(FlowsPermissions.Admin, "Prune runs and manage the flow definition sources"));
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(settings);
        builder.Services.TryAddSingleton<IFlowsStore, InMemoryFlowsStore>();
        builder.Services.AddSingleton(sp =>
        {
            var registry = new FlowStepRegistry();
            // A schedule trigger needs the jobs plugin: available while a job registry is in the container
            FlowBuiltInSteps.Register(registry, () => sp.GetService<ICliJobRegistry>() != null, new FlowStepDeps
            {
                Executor = sp.GetService<ICliPluginCommandExecutor>(),
                Http = new FlowHttpDeps { Action = settings.HttpAction ?? new(), AllowedHosts = settings.HttpAllowedHosts ?? (() => []) },
                EventBus = sp.GetRequiredService<ICliEventBus>(),
                Catalog = sp.GetService<ICliEventCatalog>(),
                Notifications = () => sp.GetService<ICliNotifications>(),
            });
            return registry;
        });
        builder.Services.AddSingleton(sp =>
        {
            var catalog = sp.GetRequiredService<ICliPermissionCatalog>();
            return new FlowsService(new FlowsServiceOptions
            {
                Store = sp.GetRequiredService<IFlowsStore>(),
                Registry = sp.GetRequiredService<FlowStepRegistry>(),
                EventBus = sp.GetRequiredService<ICliEventBus>(),
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Plugin.Flows"),
                Settings = sp.GetRequiredService<FlowsServiceSettings>(),
                HasPermission = name => catalog.Find(name) != null,
                CommandPermissions = command => sp.GetService<ICliPluginCommandExecutor>()?.RequiredPermissions(command) ?? [],
                Audit = (entry, ct) => sp.GetService<IAuditStore>()?.LogAsync(entry) ?? Task.CompletedTask,
                // A run queued, cancelled or retried: the worker looks at it now instead of at its next poll
                OnRunQueued = () => sp.GetService<FlowWorker>()?.Wake(),
            });
        });
        builder.Services.AddSingleton(sp => new CompiledCache(sp.GetRequiredService<FlowStepRegistry>()));
        builder.Services.AddSingleton(sp =>
        {
            var host = sp.GetRequiredService<FlowsServiceSettings>().HostSecrets;
            return FlowSecrets.CreateResolver(new FlowSecretSources { Host = host, Service = name => sp.GetService<IFlowSecretService>()?.Get(name) });
        });
        builder.Services.AddSingleton(sp =>
        {
            FlowWorker? worker = null;
            var engine = new FlowEngine(new FlowEngineOptions
            {
                Store = sp.GetRequiredService<IFlowsStore>(),
                Registry = sp.GetRequiredService<FlowStepRegistry>(),
                Compiled = sp.GetRequiredService<CompiledCache>(),
                EventBus = sp.GetRequiredService<ICliEventBus>(),
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Plugin.Flows"),
                Settings = sp.GetRequiredService<FlowsServiceSettings>(),
                Secrets = sp.GetRequiredService<FlowSecretResolver>(),
                Wake = after => worker?.Wake(after),
            });
            var compiled = sp.GetRequiredService<CompiledCache>();
            worker = new FlowWorker(new FlowWorkerOptions
            {
                Store = sp.GetRequiredService<IFlowsStore>(),
                Engine = engine,
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                Settings = sp.GetRequiredService<FlowsServiceSettings>(),
                // The trigger index knows the limits of the enabled flows; the compiled cache the rest
                Limits = id => sp.GetRequiredService<FlowTriggers>().Index.Limits(id) ?? compiled.MaxConcurrentRuns(id),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Plugin.Flows"),
            });
            return worker;
        });
        builder.Services.AddSingleton(sp => new FlowPluginSteps(sp.GetRequiredService<FlowStepRegistry>(), FlowPluginSteps.FromProviders(sp.GetServices<IFlowStepProvider>),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Plugin.Flows")));
        // Before the worker and the triggers: the plugins' step types are in the registry when runs start
        builder.Services.AddHostedService(sp => new FlowPluginStepsStarter(sp.GetRequiredService<FlowPluginSteps>(), sp.GetRequiredService<ICliEventBus>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Plugin.Flows")));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<FlowWorker>());
        builder.Services.AddSingleton(sp => new FlowTriggers(new FlowTriggersOptions
        {
            Store = sp.GetRequiredService<IFlowsStore>(),
            EventBus = sp.GetRequiredService<ICliEventBus>(),
            TimeProvider = sp.GetRequiredService<TimeProvider>(),
            Jobs = sp.GetService<ICliJobRegistry>(),
            Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Cli.Plugin.Flows"),
            Audit = (entry, ct) => sp.GetService<IAuditStore>()?.LogAsync(entry) ?? Task.CompletedTask,
            Wake = () => sp.GetService<FlowWorker>()?.Wake(),
        }));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<FlowTriggers>());
        builder.Services.AddSingleton<ICliAttentionProvider, FlowsAttentionProvider>();
        return builder;
    }
}
