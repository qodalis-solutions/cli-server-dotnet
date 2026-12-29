using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Commands;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Definitions;
using Qodalis.Server.Plugin.Jobs.Definitions;
using Qodalis.Server.Security;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Services;

namespace Qodalis.Server.Plugin.Jobs;

/// <summary>
/// Extension methods for registering jobs and job infrastructure on <see cref="QdBuilder"/>.
/// </summary>
public static class QdBuilderJobExtensions
{
    /// <summary>
    /// Registers a job of type <typeparamref name="T"/> with the scheduler.
    /// </summary>
    /// <typeparam name="T">The job implementation type.</typeparam>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="configure">Optional callback to configure job options.</param>
    /// <returns>The builder for chaining.</returns>
    public static QdBuilder AddJob<T>(this QdBuilder builder, Action<QdJobOptions>? configure = null) where T : class, IQdJob
    {
        EnsureJobInfrastructure(builder);
        builder.Services.AddSingleton<T>();
        var options = new QdJobOptions();
        options.Name ??= typeof(T).Name;
        configure?.Invoke(options);
        GetRegistrations(builder).Add((null, typeof(T), options));
        return builder;
    }

    /// <summary>
    /// Registers an existing job instance with the scheduler.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="job">The job instance to register.</param>
    /// <param name="configure">Optional callback to configure job options.</param>
    /// <returns>The builder for chaining.</returns>
    public static QdBuilder AddJob(this QdBuilder builder, IQdJob job, Action<QdJobOptions>? configure = null)
    {
        EnsureJobInfrastructure(builder);
        var options = new QdJobOptions();
        options.Name ??= job.GetType().Name;
        configure?.Invoke(options);
        GetRegistrations(builder).Add((job, null, options));
        return builder;
    }

    /// <summary>
    /// Configures the jobs plugin as a whole, e.g. the history retention:
    /// <c>qd.ConfigureJobs(o =&gt; { o.History.MaxAge = TimeSpan.FromDays(30); o.History.MaxRunsPerJob = 500; })</c>.
    /// Applied after the configuration section <c>Jobs</c> (<c>Jobs:History:MaxAge</c>, ...), so code wins; works
    /// before or after <see cref="AddJob{T}"/>, and several calls add up.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="configure">Callback to configure the plugin's options.</param>
    /// <returns>The builder for chaining.</returns>
    public static QdBuilder ConfigureJobs(this QdBuilder builder, Action<QdJobsOptions> configure)
    {
        EnsureJobInfrastructure(builder);
        GetState(builder).Configure.Add(configure);
        return builder;
    }

    /// <summary>
    /// Replaces the job storage provider with the specified instance.
    /// </summary>
    /// <param name="builder">The CLI builder instance.</param>
    /// <param name="provider">The storage provider instance to use.</param>
    /// <returns>The builder for chaining.</returns>
    public static QdBuilder SetJobStorageProvider(this QdBuilder builder, IQdJobStorageProvider provider)
    {
        EnsureJobInfrastructure(builder);
        // Remove any previously registered storage provider
        RemoveService(builder.Services, typeof(IQdJobStorageProvider));
        builder.Services.AddSingleton<IQdJobStorageProvider>(provider);
        return builder;
    }

    /// <summary>
    /// Replaces the job storage provider with a type registered via DI.
    /// </summary>
    /// <typeparam name="T">The storage provider implementation type.</typeparam>
    /// <param name="builder">The CLI builder instance.</param>
    /// <returns>The builder for chaining.</returns>
    public static QdBuilder SetJobStorageProvider<T>(this QdBuilder builder) where T : class, IQdJobStorageProvider
    {
        EnsureJobInfrastructure(builder);
        // Remove any previously registered storage provider
        RemoveService(builder.Services, typeof(IQdJobStorageProvider));
        builder.Services.AddSingleton<IQdJobStorageProvider, T>();
        return builder;
    }

    /// <summary>
    /// Replaces the job manager behind the jobs API, the <c>jobs_*</c> MCP tools and the Console's jobs page
    /// with <typeparamref name="T"/> (a scoped service, so it may use the request's services), for a host whose
    /// jobs run elsewhere. Jobs registered with <see cref="AddJob{T}"/> still run, but are no longer listed.
    /// </summary>
    /// <typeparam name="T">The job manager implementation type.</typeparam>
    /// <param name="builder">The CLI builder instance.</param>
    /// <returns>The builder for chaining.</returns>
    public static QdBuilder SetJobManager<T>(this QdBuilder builder) where T : class, IQdJobManager
    {
        EnsureJobInfrastructure(builder);
        RemoveService(builder.Services, typeof(IQdJobManager));
        builder.Services.AddScoped<IQdJobManager, T>();
        return builder;
    }

    /// <summary>
    /// Jobs from files (<c>*.job.yaml</c>, <c>*.job.yml</c>, <c>*.job.json</c>) by path or glob (<c>*</c>, <c>**</c>), relative to the host's content root: each becomes a read-only
    /// job (<c>origin: file</c>) that follows its file. A broken file keeps the last good job; at startup it stops the server unless <paramref name="options"/> has
    /// <see cref="JobFilesOptions.FailOnError"/> false.
    /// </summary>
    public static QdBuilder AddJobFiles(this QdBuilder builder, IEnumerable<string> patterns, JobFilesOptions? options = null)
    {
        EnsureJobInfrastructure(builder);
        var list = patterns.ToList();
        GetState(builder).FileSources.Add(root => JobDefinitionSources.FromFiles(list, (options ?? new()) with { BaseDir = options?.BaseDir ?? root }));
        return builder;
    }

    /// <summary>Every job file of a directory (relative to the host's content root; its sub-directories with <see cref="JobFilesOptions.Recursive"/>), watched. See <see cref="AddJobFiles"/>.</summary>
    public static QdBuilder AddJobDirectory(this QdBuilder builder, string directory, JobFilesOptions? options = null)
    {
        EnsureJobInfrastructure(builder);
        GetState(builder).FileSources.Add(root => JobDefinitionSources.FromDirectory(Path.GetFullPath(directory, options?.BaseDir ?? root), (options ?? new()) with { BaseDir = options?.BaseDir ?? root }));
        return builder;
    }

    /// <summary>Any other source of job files (see <see cref="JobDefinitionSources"/>).</summary>
    public static QdBuilder AddJobSource(this QdBuilder builder, IDefinitionSource<FileItem> source)
    {
        EnsureJobInfrastructure(builder);
        GetState(builder).FileSources.Add(_ => source);
        return builder;
    }

    /// <summary>Keeps the definitions of jobs defined at runtime in <paramref name="store"/> (<c>AddEfCoreJobStorage</c> sets a database one).</summary>
    public static QdBuilder SetJobDefinitionStore(this QdBuilder builder, IQdJobDefinitionStore store)
    {
        EnsureJobInfrastructure(builder);
        RemoveService(builder.Services, typeof(IQdJobDefinitionStore));
        builder.Services.AddSingleton(store);
        return builder;
    }

    /// <summary>The sources the plugin settings describe (set by the plugin entry).</summary>
    internal static QdBuilder SetJobSettingsSources(this QdBuilder builder, JobDefinitionSettings settings)
    {
        EnsureJobInfrastructure(builder);
        GetState(builder).SettingsSources = settings;
        return builder;
    }

    private static void EnsureJobInfrastructure(QdBuilder builder)
    {
        // Check if already initialized by looking for the state marker
        var descriptor = builder.Services.FirstOrDefault(d =>
            d.ServiceType == typeof(JobsPluginState));
        if (descriptor != null) return;

        var state = new JobsPluginState();
        builder.Services.AddSingleton(state);
        // Announced in /capabilities (jobs.filters): stats and executions apply search, status, tag and group themselves
        builder.Services.AddSingleton(QdJobsCapabilities.Default);
        builder.AddInstalledPlugin(typeof(QdJobsController).Assembly);
        builder.AddEventsOnce(JobsEvents.Source, JobsEvents.Declare);
        // Writing a definition is jobs:edit; the service checks it (and jobs:manage for a test), the route gate only needs jobs:read: reading the YAML needs nothing more
        builder.AddPermissionsOnce("jobs", p => p.Group("Jobs").Add(JobsPermissions.Edit, "Create, edit and delete jobs defined at runtime"));
        builder.AddRoutePermission(JobDefinitionsController.Prefix, JobsPermissions.Read, JobsPermissions.Read);

        // Register the jobs plugin controller assembly
        builder.AddApplicationPart(typeof(QdJobsController).Assembly);

        // The Console's Jobs page and Overview cards, when the package carries its build
        builder.AddConsoleModule(QdConsoleModules.Jobs, typeof(QdJobsController).Assembly);

        // Default in-memory storage (can be overridden by SetJobStorageProvider); kept out when a provider
        // such as AddEfCoreJobStorage was registered before the first job
        builder.Services.TryAddSingleton<IQdJobStorageProvider>(new InMemoryJobStorageProvider());

        // Register the scheduler factory — captures the registrations list by reference
        // so all AddJob calls that happen after this will still be included
        var registrations = state.Registrations;
        // The plugin's options: the Jobs configuration section, then the ConfigureJobs callbacks
        builder.Services.AddSingleton(sp =>
        {
            var jobsOptions = new QdJobsOptions();
            sp.GetService<IConfiguration>()?.GetSection(QdJobsOptions.SectionName).Bind(jobsOptions);
            foreach (var configure in state.Configure)
                configure(jobsOptions);
            return jobsOptions;
        });
        builder.Services.AddSingleton<QdJobScheduler>(sp =>
        {
            var storage = sp.GetRequiredService<IQdJobStorageProvider>();
            var events = sp.GetRequiredService<IQdEventBus>();
            var logger = sp.GetRequiredService<ILogger<QdJobScheduler>>();
            var scheduler = new QdJobScheduler(storage, events, logger, sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetService<TimeProvider>());

            var jobsOptions = sp.GetRequiredService<QdJobsOptions>();

            foreach (var (job, jobType, options) in registrations)
            {
                IQdJob resolvedJob;
                if (job != null)
                {
                    resolvedJob = job;
                }
                else
                {
                    resolvedJob = (IQdJob)sp.GetRequiredService(jobType!);
                }
                scheduler.Register(resolvedJob, options);
            }
            scheduler.ConfigureHistory(jobsOptions.History);

            return scheduler;
        });

        builder.Services.AddSingleton<IQdJobScheduler>(sp => sp.GetRequiredService<QdJobScheduler>());
        // Other plugins schedule their own jobs on it at runtime (the admin plugin's update check)
        builder.Services.AddSingleton<IQdJobRegistry>(sp => sp.GetRequiredService<QdJobScheduler>());
        builder.Services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<QdJobScheduler>());
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Events.IQdCopyRuns>(sp => new JobsCopyRuns(sp.GetRequiredService<QdJobScheduler>()));

        // The flow step jobs.trigger, collected by the flows plugin when it is mounted (this plugin does not reference it)
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Flows.IFlowStepProvider>(sp =>
            new JobsFlowSteps(sp.GetRequiredService<IQdJobScheduler>(), sp.GetRequiredService<IQdJobStorageProvider>(), sp.GetService<TimeProvider>()));

        // The jobs of the server by id (what the jobs.trigger step takes), the name as label; for who may read jobs
        builder.AddChoiceProvider("jobs", request =>
        {
            if (builder.RuntimeServices?.GetService<QdJobScheduler>() is not { } scheduler) return [];
            return scheduler.Jobs.Values.OrderBy(j => (j.Options.Name ?? j.Id).ToLowerInvariant(), StringComparer.Ordinal)
                .Select(j => new Qodalis.Server.Abstractions.Config.QdConfigChoice { Value = j.Id, Label = j.Options.Name ?? j.Id, Description = j.Id }).ToList();
        }, new Qodalis.Server.Abstractions.Config.QdChoiceProviderOptions { Permission = [Qodalis.Server.Security.QdRoutePolicy.JobsRead], Replace = true });

        // The reports plugin, when mounted, adds the jobs reports
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Reports.IQdReportContributor, JobsReports>();

        // What the API, MCP tools and Console work on (replaceable with SetJobManager)
        builder.Services.AddScoped<IQdJobManager, SchedulerJobManager>();

        // Failing jobs in "needs attention" (GET /api/v1/qd/attention)
        builder.Services.AddSingleton<Qodalis.Server.Abstractions.Health.IQdAttentionProvider, JobsAttentionProvider>();

        // MCP tools (jobs_*), listed when the MCP endpoint is enabled
        builder.Services.AddMcpToolProvider<JobsMcpToolProvider>();
        builder.Services.AddMcpToolProvider<JobDefinitionsMcpToolProvider>();

        // Jobs defined at runtime: the definitions' store (memory, the data directory's JSON file, or the database of AddEfCoreJobStorage), the service, the job files
        builder.Services.TryAddSingleton<IQdJobDefinitionStore>(sp =>
            sp.GetRequiredService<QdJobsOptions>().DataDir is { Length: > 0 } dir ? new JsonJobDefinitionStore(dir) : new InMemoryJobDefinitionStore());
        builder.Services.AddSingleton(sp =>
        {
            var jobsOptions = sp.GetRequiredService<QdJobsOptions>();
            var audit = sp.GetService<IAuditStore>();
            return new JobDefinitionsService(new JobDefinitionsOptions
            {
                Scheduler = sp.GetRequiredService<QdJobScheduler>(),
                Store = sp.GetRequiredService<IQdJobDefinitionStore>(),
                Deps = new RuntimeJobDeps
                {
                    Executor = () => sp.GetService<ICliPluginCommandExecutor>(),
                    Flows = () => sp.GetService<IRunActionHost>(),
                    Notifications = () => sp.GetService<IQdNotifications>(),
                    HttpAllowedHosts = jobsOptions.HttpAllowedHosts ?? (() => []),
                    Http = jobsOptions.HttpAction,
                },
                EventBus = sp.GetService<IQdEventBus>(),
                SecretUse = (caller, name) => sp.GetService<Qodalis.Server.Abstractions.Secrets.IQdSecretUseCheck>()?.MayUse(caller, name) ?? true,
                Catalog = () => sp.GetService<IQdEventCatalog>(),
                Audit = audit == null ? null : (entry, _) => audit.LogAsync(entry),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Jobs"),
                TimeProvider = sp.GetService<TimeProvider>(),
            });
        });
        builder.Services.AddSingleton(sp =>
        {
            var jobsOptions = sp.GetRequiredService<QdJobsOptions>();
            var sources = new JobFileSources(new JobFileSourcesOptions
            {
                Service = sp.GetRequiredService<JobDefinitionsService>(),
                Notifications = () => sp.GetService<IQdNotifications>(),
                EventBus = sp.GetService<IQdEventBus>(),
                Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Jobs"),
                TimeProvider = sp.GetService<TimeProvider>(),
                WatchDebounce = jobsOptions.SourceDebounce,
            });
            var root = sp.GetService<IHostEnvironment>()?.ContentRootPath ?? Directory.GetCurrentDirectory();
            foreach (var create in state.FileSources) sources.Add(create(root));
            if (state.SettingsSources != null) sources.UseSettingsSources(state.SettingsSources);
            return sources;
        });
        builder.Services.AddSingleton<IHostedService>(sp => new JobDefinitionsHost(sp.GetRequiredService<JobDefinitionsService>(), sp.GetRequiredService<JobFileSources>(), sp.GetRequiredService<IQdEventBus>(), sp.GetService<IQdEventSubscribers>()));
        builder.Services.AddSingleton<IQdAttentionProvider, JobSourcesAttentionProvider>();
        // The `jobs` command: list, trigger, definitions ... (as the calling principal)
        builder.AddProcessor<JobsCommands>();

        // The jobs config provider: history retention defaults, changeable at runtime
        builder.AddConfigProvider(sp => JobsConfigProvider.Create(sp.GetRequiredService<QdJobScheduler>())
            .SetStore(sp.GetRequiredService<QdJobsOptions>().ConfigStore));
    }

    private static List<(IQdJob? Job, Type? JobType, QdJobOptions Options)> GetRegistrations(QdBuilder builder) =>
        GetState(builder).Registrations;

    private static JobsPluginState GetState(QdBuilder builder)
    {
        var descriptor = builder.Services.FirstOrDefault(d =>
            d.ServiceType == typeof(JobsPluginState));
        return (JobsPluginState)descriptor!.ImplementationInstance!;
    }

    private static void RemoveService(IServiceCollection services, Type serviceType)
    {
        var descriptors = services.Where(d => d.ServiceType == serviceType).ToList();
        foreach (var d in descriptors)
            services.Remove(d);
    }
}

/// <summary>
/// Internal state holder for job registrations collected during service configuration.
/// </summary>
internal class JobsPluginState
{
    /// <summary>
    /// Gets the list of job registrations accumulated by <see cref="QdBuilderJobExtensions.AddJob{T}"/> calls.
    /// </summary>
    public List<(IQdJob? Job, Type? JobType, QdJobOptions Options)> Registrations { get; } = [];

    /// <summary>The <see cref="QdBuilderJobExtensions.ConfigureJobs"/> callbacks, applied in order.</summary>
    public List<Action<QdJobsOptions>> Configure { get; } = [];

    /// <summary>Creates the job file sources once the content root is known (<see cref="QdBuilderJobExtensions.AddJobFiles"/>).</summary>
    public List<Func<string, IDefinitionSource<FileItem>>> FileSources { get; } = [];

    /// <summary>The sources the plugin settings describe.</summary>
    public JobDefinitionSettings? SettingsSources { get; set; }
}
