using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Audit;
using Qodalis.Cli.Abstractions.Commands;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Extensions;

/// <summary>Registers the flows plugin.</summary>
public static class FlowsBuilderExtensions
{
    /// <summary>
    /// Adds the flows service: the step registry with the built-in step types, an in-memory store (<c>AddFlowsEfCore</c> replaces it, in either order),
    /// the <c>flow:*</c> events and <see cref="FlowsService"/>. The worker, the triggers and the API come with later parts of the plugin. Once per builder.
    /// </summary>
    public static CliBuilder AddFlows(this CliBuilder builder, Action<FlowsServiceSettings>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(FlowsService))) return builder;
        var settings = new FlowsServiceSettings();
        configure?.Invoke(settings);

        builder.AddEventsOnce(FlowsEvents.Source, FlowsEvents.Declare);
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(settings);
        builder.Services.TryAddSingleton<IFlowsStore, InMemoryFlowsStore>();
        builder.Services.AddSingleton(_ =>
        {
            var registry = new FlowStepRegistry();
            FlowBuiltInSteps.Register(registry);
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
            });
        });
        return builder;
    }
}
