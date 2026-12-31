using Qodalis.Server.Abstractions.Config;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Plugin.Flows;
using Qodalis.Server.Mcp;
using Qodalis.Server.Security;
using Qodalis.Server.Abstractions.Actions;
using Qodalis.Server.Definitions;

namespace Qodalis.Server.Extensions;

/// <summary>Registers the flows plugin.</summary>
public static class FlowsBuilderExtensions
{
    /// <summary>
    /// Adds the flows plugin: the step registry with the built-in step types, an in-memory store (<c>AddFlowsEfCore</c> or
    /// <see cref="QdFlowsBuilder.UseStore(IFlowsStore)"/> replaces it, in either order), the <c>flow:*</c> events and the <c>flows:*</c> permissions,
    /// <see cref="FlowsService"/>, the run engine with its <see cref="FlowWorker"/> (a hosted service), the event and schedule triggers
    /// (<see cref="FlowTriggers"/>, a hosted service; schedules need the jobs plugin), the daily prune of old runs, the API (<c>/api/v1/qd/flows</c>,
    /// gated by <c>flows:read</c>; the service checks the finer permissions) and the Console's Flows page when the package carries its build.
    /// Other plugins share step types as <see cref="IFlowStepProvider"/>s in the container, whatever the order. Once per builder.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddFlows(f =&gt; f.SetSecrets(new Dictionary&lt;string, string&gt; { ["API_KEY"] = "..." }).AddStep(myStep));
    /// </code>
    /// </example>
    /// <summary>
    /// The lists forms and flow steps pick from: <c>flows</c> (a flow by name, for <c>flows:read</c>) and <c>flows.cache-namespaces</c> (the namespaces the
    /// <c>cache.invalidate</c> step may name: <c>flows.steps</c> and the option <c>cacheNamespaces</c>; for who edits flows).
    /// </summary>
    private static void AddChoices(QdBuilder builder, FlowsServiceSettings settings)
    {
        builder.AddChoiceProvider("flows", async request =>
        {
            if (builder.RuntimeServices?.GetService<FlowsService>() is not { } service) return [];
            var caller = new QdPrincipal(request.Caller?.Caller?.UserId ?? "system", request.Caller?.Caller?.UserName ?? "system", request.Caller == null ? ["*"] : [.. request.Caller.Caller?.Permissions ?? []]);
            var page = await service.ListAsync(caller, new FlowQuery { Page = "1", Size = "50", Q = string.IsNullOrWhiteSpace(request.Q) ? null : request.Q.Trim() });
            return page.Items.Select(f => new QdConfigChoice
            {
                Value = f.Name,
                Label = string.IsNullOrEmpty(f.Title) ? f.Name : f.Title,
                Description = string.IsNullOrEmpty(f.Description) ? f.Name : f.Description,
                Badge = f.Enabled ? null : "disabled",
            }).ToList();
        }, new QdChoiceProviderOptions { Permission = [FlowsPermissions.Read], Replace = true });
        builder.AddChoiceProvider("flows.cache-namespaces", request =>
        {
            IReadOnlyList<QdConfigChoice> list = [.. FlowCacheInvalidateStep.Allowed(settings.CacheNamespaces).Select(value => new QdConfigChoice { Value = value })];
            return Task.FromResult(list);
        }, new QdChoiceProviderOptions { Permission = [FlowsPermissions.Edit, FlowsPermissions.Cache, FlowsPermissions.Admin, "config:read"], Replace = true });
    }

    public static QdBuilder AddFlows(this QdBuilder builder, Action<QdFlowsBuilder>? configure = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(FlowsService))) return builder;
        var options = new QdFlowsBuilder();
        configure?.Invoke(options);
        var settings = options.Settings;
        var assembly = typeof(FlowsService).Assembly;

        builder.AddInstalledPlugin(assembly);
        builder.AddEventsOnce(FlowsEvents.Source, FlowsEvents.Declare);
        builder.AddPermissionsOnce("flows", p => p.Group("Flows")
            .Add(FlowsPermissions.Read, "See flows, their versions, runs and the step catalog")
            .Add(FlowsPermissions.Edit, "Create, change, duplicate, restore and delete flows")
            .Add(FlowsPermissions.Publish, "Publish versions of flows and enable or disable them")
            .Add(FlowsPermissions.Run, "Start, cancel and retry runs of flows")
            .Add(FlowsPermissions.Tasks, "Work on the tasks of flows")
            .Add(FlowsPermissions.Cache, "Let flows delete cache entries (the cache.invalidate step): a flow that deletes entries must grant it, and whoever publishes the flow must hold it")
            .Add(FlowsPermissions.Admin, "Prune runs, manage the flow definition sources, and every task of every flow (reassign, cancel)"));
        // Any signed-in caller with flows:read reaches the API; the service checks edit, publish, run and admin per action
        builder.AddRoutePermission(FlowsController.Prefix, FlowsPermissions.Read, FlowsPermissions.Read);
        // A person who only works on tasks needs no other flows permission: the longest path wins
        builder.AddRoutePermission($"{FlowsController.Prefix}/tasks", FlowsPermissions.Tasks, FlowsPermissions.Tasks);
        // The webhook trigger's endpoint is public (the token is the credential); it sits outside /api/v1/qd because the server opens no public prefix there
        builder.AddPublicRoute(FlowWebhooks.Prefix);
        if (options.Time != null) builder.Services.Replace(ServiceDescriptor.Singleton(options.Time));
        else builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(settings);
        AddChoices(builder, settings);
        if (options.Store != null)
        {
            builder.Services.RemoveAll<IFlowsStore>();
            builder.Services.AddSingleton(options.Store);
        }
        else if (options.StoreType != null)
        {
            builder.Services.RemoveAll<IFlowsStore>();
            builder.Services.AddSingleton(typeof(IFlowsStore), options.StoreType);
        }
        else builder.Services.TryAddSingleton<IFlowsStore, InMemoryFlowsStore>();
        // What an event did to a flow, for the numbers of GET /events/stats (nothing without the events subscribers service)
        Action<string, QdEventSubscriberOutcome>? FlowCounter(IServiceProvider sp) =>
            sp.GetService<IQdEventSubscribers>()?.ForSource(FlowsEvents.Source) is { } registrar ? (id, outcome) => registrar.Count(id, outcome, QdEventSubscriberKinds.Flow) : null;
        Func<AuditEntry, CancellationToken, Task> audit(IServiceProvider sp) => options.Audit ?? ((entry, _) => sp.GetService<IAuditStore>()?.LogAsync(entry) ?? Task.CompletedTask);
        // The key the step cache's entry keys are keyed with (contract 39): in the private namespace flows.steps-key, read once per process
        builder.Services.AddSingleton(sp => new FlowStepCacheKey(() => sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>()?.Namespace(FlowStepCacheKey.Namespace, new Qodalis.Server.Abstractions.Cache.QdCacheNamespaceOptions { Private = true }))
            .Listen(sp.GetRequiredService<IQdEventBus>()));
        builder.Services.AddSingleton(sp =>
        {
            var registry = new FlowStepRegistry();
            // A schedule trigger needs the jobs plugin: available while a job registry is in the container
            FlowBuiltInSteps.Register(registry, () => sp.GetService<IQdJobRegistry>() != null, new FlowStepDeps
            {
                Executor = sp.GetService<ICliPluginCommandExecutor>(),
                Http = new FlowHttpDeps { Action = settings.HttpAction ?? new(), AllowedHosts = settings.HttpAllowedHosts ?? (() => []) },
                EventBus = sp.GetRequiredService<IQdEventBus>(),
                Catalog = sp.GetService<IQdEventCatalog>(),
                Notifications = () => sp.GetService<IQdNotifications>(),
                // Step results live in the namespace flows.steps of the server's cache (contract 35.6)
                StepCache = () => sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>()?.Namespace(FlowStepCache.Namespace, new Qodalis.Server.Abstractions.Cache.QdCacheNamespaceOptions { Private = true }),
                StepCacheKey = () => sp.GetRequiredService<FlowStepCacheKey>().GetAsync(),
                CacheService = () => sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>(),
                CacheNamespaces = () => settings.CacheNamespaces,
            });
            // People: the step that asks a person (its task is made by the tasks service)
            registry.Register(FlowTaskStep.Create(sp.GetRequiredService<FlowTasksService>()), "flows");
            // Run a flow and wait for an event: their executors belong to services of this plugin
            if (registry.Get("control.subflow") is { } subflow) registry.Register(subflow with { Execute = sp.GetRequiredService<FlowSubflowService>().Execute }, "flows");
            if (registry.Get("control.waitForEvent") is { } waitForEvent) registry.Register(waitForEvent with { Execute = sp.GetRequiredService<FlowEventWaiters>().Execute }, "flows");
            foreach (var (step, plugin) in options.HostSteps) registry.Register(step, plugin);
            return registry;
        });
        builder.Services.AddSingleton(sp => new FlowSubflowService(() => sp.GetRequiredService<FlowsService>(), sp.GetRequiredService<IFlowsStore>(), sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows")));
        builder.Services.AddSingleton(sp => new FlowEventWaiters(() => sp.GetRequiredService<FlowsService>(), sp.GetRequiredService<IFlowsStore>(), sp.GetRequiredService<IQdEventBus>(),
            sp.GetRequiredService<TimeProvider>(), sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows"), () => sp.GetService<IQdEventCatalog>(), FlowCounter(sp),
            () => sp.GetRequiredService<FlowStepRegistry>()));
        // The guards other plugins register (IFlowGuards): who may read what runs hold, who may put a version live
        builder.Services.AddSingleton(sp => new FlowGuardSet(() => sp.GetServices<IFlowGuards>(), sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows")));
        // What the tasks plugin asks of flows: names of flows and the end of waits (the contract types live in the abstractions)
        builder.Services.AddSingleton<IFlowsNames>(sp => new FlowsNamesAdapter(sp.GetRequiredService<FlowsService>()));
        builder.Services.AddSingleton<IFlowsScopes>(sp => new FlowsScopesAdapter(sp.GetRequiredService<FlowsService>()));
        builder.Services.AddSingleton<IFlowsRecipes>(sp => new FlowsRecipesAdapter(sp.GetRequiredService<FlowsService>()));
        builder.Services.AddSingleton(sp => new FlowWebhooks(sp.GetRequiredService<IFlowsStore>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<FlowSecretResolver>(),
            () => sp.GetService<FlowWorker>()?.Wake(), sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows")));
        builder.Services.AddSingleton<FlowStepsCatalogCache>();
        builder.Services.AddSingleton<FlowYamlSchemaCache>();
        builder.Services.AddSingleton(sp =>
        {
            var catalog = sp.GetRequiredService<IQdPermissionCatalog>();
            var service = new FlowsService(new FlowsServiceOptions
            {
                Store = sp.GetRequiredService<IFlowsStore>(),
                Registry = sp.GetRequiredService<FlowStepRegistry>(),
                EventBus = sp.GetRequiredService<IQdEventBus>(),
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows"),
                Settings = sp.GetRequiredService<FlowsServiceSettings>(),
                HasPermission = name => catalog.Find(name) != null,
                CommandPermissions = command => sp.GetService<ICliPluginCommandExecutor>()?.RequiredPermissions(command) ?? [],
                Audit = audit(sp),
                // A run queued, cancelled or retried: the worker looks at it now instead of at its next poll
                OnRunQueued = () => sp.GetService<FlowWorker>()?.Wake(),
                ReservedEventType = type => sp.GetService<IQdEventCatalog>()?.Find(type) is { Publishable: false },
                EventTrigger = (type, permissions) => QdEventPolicy.CheckTrigger(sp.GetService<IQdEventCatalog>()?.Find(type), p => QdPermissionMatcher.HasPermission(permissions, p)),
                CloseRunTasks = async runId => await sp.GetRequiredService<FlowTasksService>().RunEndedAsync(runId),
                Guards = sp.GetRequiredService<FlowGuardSet>(),
                SecretUse = (caller, name) => sp.GetService<Qodalis.Server.Abstractions.Secrets.IQdSecretUseCheck>()?.MayUse(caller, name) ?? true,
                // `GET /flows/stats` is kept in the server's cache for 10 seconds (contract 35.5)
                Cache = () => sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>()?.Namespace("flows"),
                StepCache = () => sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>()?.Namespace(FlowStepCache.Namespace, new Qodalis.Server.Abstractions.Cache.QdCacheNamespaceOptions { Private = true }),
            });
            // Who may start a flow: users, groups (of the users plugin) or a permission
            service.ActorMatcher = (caller, actors, ct) => sp.GetRequiredService<FlowTasksService>().MatchesAsync(caller, actors, ct);
            return service;
        });
        // Tasks for people (section 7c): the step human.task makes them, a person completes them, and the sweep expires and reminds
        builder.Services.AddSingleton(sp => new FlowTasksService(new FlowTasksServiceOptions
        {
            Store = sp.GetRequiredService<IFlowsStore>(),
            Signal = (runId, nodeId, visit, result, ct) => sp.GetRequiredService<FlowsService>().SignalAsync(runId, nodeId, visit, result, ct),
            EventBus = sp.GetRequiredService<IQdEventBus>(),
            Audit = audit(sp),
            Notifications = () => sp.GetService<IQdNotifications>(),
            Directory = options.TaskDirectory ?? (() => sp.GetService<IFlowTaskDirectory>()),
            Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows"),
            TimeProvider = sp.GetRequiredService<TimeProvider>(),
        }));
        builder.Services.AddSingleton(sp => new CompiledCache(sp.GetRequiredService<FlowStepRegistry>()));
        // Custom actions (section 7a): the step types custom.<name>; the ones in code are added now, the stored ones when the host starts
        builder.Services.AddSingleton<IFlowActionFlows>(sp => new FlowActionFlows(sp.GetRequiredService<FlowsService>()));
        builder.Services.AddSingleton(sp =>
        {
            var compiled = sp.GetRequiredService<CompiledCache>();
            var actions = new FlowActionsService(new FlowActionsServiceOptions
            {
                Store = sp.GetRequiredService<IFlowsStore>(),
                Registry = sp.GetRequiredService<FlowStepRegistry>(),
                EventBus = sp.GetRequiredService<IQdEventBus>(),
                Steps = new FlowActionStepDeps
                {
                    Executor = () => sp.GetService<ICliPluginCommandExecutor>(),
                    Http = () => new FlowHttpDeps { Action = settings.HttpAction ?? new(), AllowedHosts = settings.HttpAllowedHosts ?? (() => []) },
                    Flows = () => sp.GetRequiredService<IFlowActionFlows>(),
                    Expressions = () => sp.GetRequiredService<FlowStepRegistry>().Expressions,
                },
                Audit = audit(sp),
                Secrets = sp.GetRequiredService<FlowSecretResolver>(),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows"),
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                OnChanged = compiled.Clear,
                MayRun = (caller, flow, ct) => sp.GetRequiredService<FlowsService>().MayRunAsync(caller, flow, ct),
            });
            foreach (var definition in options.CodeActions) actions.AddCode(definition);
            return actions;
        });
        // The caches this plugin keeps in its own process (contract 35.4): visible and clearable on the Cache tab, never their content
        builder.Services.AddHostedService(sp =>
        {
            var compiledGraphs = sp.GetRequiredService<CompiledCache>();
            var expressions = sp.GetRequiredService<FlowStepRegistry>().Expressions;
            return new Qodalis.Server.Cache.QdLocalCacheRegistrar(sp.GetService<Qodalis.Server.Abstractions.Cache.IQdCache>(),
            [
                new Qodalis.Server.Abstractions.Cache.QdLocalCacheRegistration
                {
                    Name = "flows.compiled-graphs", Title = "Compiled flow graphs",
                    Stats = () => new(compiledGraphs.Size, 0, compiledGraphs.Hits, compiledGraphs.Misses), Clear = compiledGraphs.Clear,
                },
                // The parse caches belong to this host's step registry: another host in the process has its own entries and numbers, and a clear here does not touch it
                new Qodalis.Server.Abstractions.Cache.QdLocalCacheRegistration
                {
                    Name = "flows.expressions", Title = "Parsed expressions and templates",
                    Stats = () => { var e = expressions.Stats(); return new(e.Entries, 0, e.Hits, e.Misses); }, Clear = expressions.Clear,
                },
            ]);
        });
        builder.Services.AddHostedService(sp => new FlowActionsHost(sp.GetRequiredService<FlowActionsService>(), options.ActionRefresh));
        // What the jobs plugin (runtime jobs) and custom actions use of this plugin, through the seam of the abstractions
        builder.Services.AddSingleton<IRunActionHost>(sp => new FlowsRunActionHost(sp.GetRequiredService<FlowsService>(), sp.GetRequiredService<FlowStepRegistry>(), sp.GetRequiredService<FlowSecretResolver>()));
        builder.Services.AddSingleton<Qodalis.Server.Definitions.IRunActionRegistry>(sp => sp.GetRequiredService<IRunActionHost>());
        builder.Services.AddSingleton(sp =>
        {
            var host = sp.GetRequiredService<FlowsServiceSettings>().HostSecrets;
            return FlowSecrets.CreateResolver(new FlowSecretSources { Host = host, Service = (name, flow) => sp.GetService<IFlowSecretService>()?.Get(name, flow) });
        });
        builder.Services.AddSingleton(sp =>
        {
            FlowWorker? worker = null;
            var engine = new FlowEngine(new FlowEngineOptions
            {
                Store = sp.GetRequiredService<IFlowsStore>(),
                Registry = sp.GetRequiredService<FlowStepRegistry>(),
                Compiled = sp.GetRequiredService<CompiledCache>(),
                EventBus = sp.GetRequiredService<IQdEventBus>(),
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows"),
                Settings = sp.GetRequiredService<FlowsServiceSettings>(),
                Secrets = sp.GetRequiredService<FlowSecretResolver>(),
                Wake = after => worker?.Wake(after),
                EventWaits = (runId, nodeId, visit, stepType, flow, permissions, now) => sp.GetRequiredService<FlowEventWaiters>().EventsFor(runId, nodeId, visit, stepType, flow, permissions, now),
                Restricts = flow => sp.GetRequiredService<FlowGuardSet>().RestrictsAsync(flow),
                // A run that ends cancels its open tasks and the runs its subflow steps wait for, and tells the run that waits for it
                BeforeRunEnd = async (run, flags) =>
                {
                    if (flags.Task) await sp.GetRequiredService<FlowTasksService>().RunEndedAsync(run.Id);
                    await sp.GetRequiredService<FlowSubflowService>().RunEndedAsync(run, flags);
                },
                OnRunEnd = (run, flags) =>
                {
                    if (flags.Task) sp.GetRequiredService<FlowTasksService>().RunEnded(run.Id);
                },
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
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows"),
            });
            return worker;
        });
        builder.Services.AddSingleton(sp => new FlowPluginSteps(sp.GetRequiredService<FlowStepRegistry>(), FlowPluginSteps.FromProviders(sp.GetServices<IFlowStepProvider>),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows")));
        // Before the worker and the triggers: the plugins' step types are in the registry when runs start. Plugins share them as IFlowStepProviders in the
        // container, so they reach flows however the plugin was added (as an entry or directly) and in either order
        builder.Services.AddHostedService(sp => new FlowPluginStepsStarter(sp.GetRequiredService<FlowPluginSteps>(), sp.GetRequiredService<IQdEventBus>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows"), () => _ = sp.GetRequiredService<FlowTriggers>().SyncAsync()));
        builder.Services.AddHostedService(sp => new FlowSubscribersHost(sp.GetRequiredService<IFlowsStore>(), sp.GetService<IQdEventSubscribers>(), () => sp.GetRequiredService<FlowTriggers>().Index.PluginTriggers()));
        builder.Services.AddSingleton(sp => new FlowTriggers(new FlowTriggersOptions
        {
            Store = sp.GetRequiredService<IFlowsStore>(),
            EventBus = sp.GetRequiredService<IQdEventBus>(),
            TimeProvider = sp.GetRequiredService<TimeProvider>(),
            Jobs = sp.GetService<IQdJobRegistry>(),
            Expressions = sp.GetRequiredService<FlowStepRegistry>().Expressions,
            Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows"),
            Audit = audit(sp),
            Wake = () => sp.GetService<FlowWorker>()?.Wake(),
            Catalog = () => sp.GetService<IQdEventCatalog>(),
            Count = FlowCounter(sp),
            StepType = type => sp.GetRequiredService<FlowStepRegistry>().Get(type),
        }));
        // The definition sources load when the host starts, after the plugins' step types are in the registry and before the worker and the triggers look at the flows
        builder.Services.AddSingleton(sp =>
        {
            var sources = new FlowSources(new FlowSourcesOptions
            {
                Service = sp.GetRequiredService<FlowsService>(),
                Store = sp.GetRequiredService<IFlowsStore>(),
                EventBus = sp.GetRequiredService<IQdEventBus>(),
                Notifications = () => sp.GetService<IQdNotifications>(),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows"),
                TimeProvider = sp.GetRequiredService<TimeProvider>(),
                StateDir = options.StateDir,
                WatchDebounce = options.SourceDebounce,
                Providers = sp.GetServices<IFlowDefinitionSourceProvider>,
            });
            sp.GetRequiredService<FlowsService>().SetSources(sources);
            var root = sp.GetService<IHostEnvironment>()?.ContentRootPath ?? Directory.GetCurrentDirectory();
            foreach (var item in options.CodeFlows) sources.AddCode(item);
            foreach (var create in options.DefinitionSources) sources.Add(create(root));
            if (options.SettingsSources != null) sources.UseSettingsSources(options.SettingsSources);
            return sources;
        });
        builder.Services.AddHostedService(sp => new FlowMyWorkRegistrar(sp, sp.GetRequiredService<FlowTasksService>(), sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows")));
        builder.Services.AddHostedService(sp => new FlowEventWaitersHost(sp.GetRequiredService<FlowEventWaiters>(), sp.GetRequiredService<FlowSubflowService>()));
        builder.Services.AddHostedService(sp => new FlowSourcesHost(sp.GetRequiredService<FlowSources>(), sp.GetRequiredService<IQdEventBus>(),
            sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows")));
        // No worker, triggers or prune (tests and tooling): the service and the API still work
        if (options.BackgroundWork)
        {
            builder.Services.AddHostedService(sp => sp.GetRequiredService<FlowWorker>());
            builder.Services.AddHostedService(sp => sp.GetRequiredService<FlowTriggers>());
            builder.Services.AddHostedService(sp => new FlowTasksHost(sp.GetRequiredService<FlowTasksService>(), options.TaskSweep));
            builder.Services.AddHostedService(sp => new FlowsBackground(sp.GetRequiredService<FlowsService>(), sp.GetRequiredService<FlowsServiceSettings>(), sp.GetService<IQdJobRegistry>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Flows")));
        }
        builder.Services.AddSingleton<IQdAttentionProvider, FlowsAttentionProvider>();
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Events.IQdCopyRuns>(sp => new FlowsCopyRuns(sp.GetRequiredService<FlowWorker>()));
        // The `flows` command (as the calling principal) and the MCP tools (shown when MCP is on, by permission)
        builder.AddProcessor<FlowsCommands>();
        builder.Services.AddMcpToolProvider<FlowsMcpToolProvider>();
        builder.AddApplicationPart(assembly);
        // The Console's Flows page, when the package carries its build (@qodalis/console-module-flows, embedded at build; the plugin works without it)
        if (options.ConsolePage) builder.AddConsoleModule(FlowsConsolePage.Module, assembly);
        return builder;
    }
}

/// <summary>Starts the sweep of the tasks (expiry and reminders) when the host starts and stops it with the host.</summary>
internal sealed class FlowTasksHost(FlowTasksService tasks, TimeSpan? sweep) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        tasks.Start(sweep);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken) => await tasks.DisposeAsync();
}

/// <summary>Starts the index of the event waits when the host starts and stops it, and the subflow bookkeeping, with the host.</summary>
internal sealed class FlowEventWaitersHost(FlowEventWaiters waiters, FlowSubflowService subflows) : Microsoft.Extensions.Hosting.IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => waiters.StartAsync(cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await waiters.DisposeAsync();
        await subflows.DisposeAsync();
    }
}

/// <summary>Tells the heartbeat whether this copy runs the flows worker.</summary>
internal sealed class FlowsCopyRuns(FlowWorker worker) : Qodalis.Server.Abstractions.Events.IQdCopyRuns
{
    public bool? Flows => worker.IsRunning;
}
