using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Abstractions.Tasks;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Mcp;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Users.Stores;

namespace Qodalis.Server.Plugin.Tasks
{
    /// <summary>The options of the tasks plugin in code (<c>qd.AddTasks(t =&gt; ...)</c>), the twin of the Node <c>QdTasksBuilder</c>.</summary>
    public sealed class QdTasksBuilder
    {
        internal ITasksStore? Store { get; private set; }
        internal Type? StoreType { get; private set; }
        internal Func<TasksSettings>? SettingsFn { get; private set; }
        internal Func<ITasksDirectory?>? DirectoryFn { get; private set; }
        internal Func<AuditEntry, CancellationToken, Task>? AuditFn { get; private set; }
        internal Func<DateTimeOffset>? ClockFn { get; private set; }
        internal TimeProvider? TimeFn { get; private set; }
        internal bool BackgroundWork { get; private set; } = true;
        internal bool ConsolePage { get; private set; } = true;
        internal int MyWorkTimeout { get; private set; } = 2000;
        internal string? Zone { get; private set; }

        /// <summary>Keeps projects and tasks in the given store (the EF Core plugin does this for a database).</summary>
        public QdTasksBuilder UseStore(ITasksStore store)
        {
            Store = store;
            StoreType = null;
            return this;
        }

        internal QdTasksBuilder UseStore(Type type)
        {
            StoreType = type;
            Store = null;
            return this;
        }

        /// <summary>The settings, read when they are used (the plugin entry passes the live settings).</summary>
        public QdTasksBuilder SetSettings(Func<TasksSettings> settings)
        {
            SettingsFn = settings;
            return this;
        }

        /// <summary>Who the accounts are (the users plugin's directory by default).</summary>
        public QdTasksBuilder SetDirectory(Func<ITasksDirectory?> directory)
        {
            DirectoryFn = directory;
            return this;
        }

        public QdTasksBuilder SetAudit(Func<AuditEntry, CancellationToken, Task> audit)
        {
            AuditFn = audit;
            return this;
        }

        /// <summary>The tasks time zone (IANA): the calendar day for overdue, the due filters, My work and the reminders, whose job is registered with it (default: the server's).</summary>
        /// <exception cref="ArgumentException">A name the platform does not know as a time zone (a mistake in code is not turned into UTC silently).</exception>
        public QdTasksBuilder SetTimeZone(string? timeZone)
        {
            if (!string.IsNullOrWhiteSpace(timeZone) && !TasksWhen.IsTimeZone(timeZone)) throw new ArgumentException($"{timeZone} is not a time zone the platform knows", nameof(timeZone));
            Zone = string.IsNullOrWhiteSpace(timeZone) ? null : timeZone.Trim();
            return this;
        }

        public QdTasksBuilder SetClock(Func<DateTimeOffset> clock)
        {
            ClockFn = clock;
            return this;
        }

        /// <summary>The timers the service waits with (tests give a fake provider).</summary>
        public QdTasksBuilder SetTimeProvider(TimeProvider time)
        {
            TimeFn = time;
            return this;
        }

        /// <summary><c>false</c>: no job or timer removes deleted tasks or sends reminders (tests call the service).</summary>
        public QdTasksBuilder Background(bool on)
        {
            BackgroundWork = on;
            return this;
        }

        /// <summary>How long a My work provider may take before it is left out (default 2000 ms).</summary>
        public QdTasksBuilder SetMyWorkTimeout(int milliseconds)
        {
            MyWorkTimeout = milliseconds;
            return this;
        }

        /// <summary><c>false</c> leaves the Console page out.</summary>
        public QdTasksBuilder SetConsolePage(bool on)
        {
            ConsolePage = on;
            return this;
        }
    }

    /// <summary>The tasks job ids and schedules.</summary>
    public static class TasksJobs
    {
        /// <summary>The job that removes the tasks deleted more than <c>deletedTaskDays</c> ago.</summary>
        public const string CleanupId = "tasks.cleanup";

        /// <summary>The job that tells people their tasks are due tomorrow or overdue (needs the jobs plugin; without it there are no reminders).</summary>
        public const string RemindersId = "tasks.reminders";

        /// <summary>08:00 every day, in the tasks time zone.</summary>
        public const string RemindersSchedule = "0 8 * * *";

        public const string CleanupSchedule = "30 3 * * *";
    }

    /// <summary>The Console's Tasks page (<c>@qodalis/console-module-tasks</c>), in the Operations group.</summary>
    public static class TasksConsolePage
    {
        public static readonly Qodalis.Server.Models.QdConsoleModule Module = new()
        {
            Id = "tasks",
            Title = "Tasks",
            Titles = new Dictionary<string, string>
            {
                ["es"] = "Tareas", ["fr"] = "Tâches", ["de"] = "Aufgaben", ["pt"] = "Tarefas", ["it"] = "Attività",
                ["ja"] = "タスク", ["ko"] = "작업", ["zh"] = "任务", ["ru"] = "Задачи", ["ro"] = "Sarcini",
            },
            Icon = "✅",
            Group = "operations",
            Order = 25,
            Permission = TasksNames.Use,
            Widgets = ["menu"],
            Search = "/list?q=",
        };
    }

    /// <summary>Tells the Needs attention list that tasks are lost on a restart (the memory store).</summary>
    internal sealed class TasksAttentionProvider(IServiceProvider services) : IQdAttentionProvider
    {
        public string Source => "tasks";

        public Task<IReadOnlyList<QdAttentionItem>> GetAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<QdAttentionItem> items = (services.GetService(typeof(ITasksStore)) as ITasksStore)?.Kind == "memory"
                ?
                [
                    new QdAttentionItem
                    {
                        Id = "tasks.memory", Level = QdAttentionLevels.Warning, Source = "tasks", Title = "Tasks are kept in memory and are lost on restart",
                        Detail = "Add the tasks-efcore plugin (or a store) to keep projects and tasks.",
                    },
                ]
                : [];
            return Task.FromResult(items);
        }
    }

    /// <summary>
    /// Starts what the plugin does while the host runs: the cached answers go when a task event arrives (on every copy), the cached user directory when the users plugin
    /// says an account or a group changed, the daily jobs are registered, and the notifications of the last writes are sent before the host stops.
    /// </summary>
    internal sealed class TasksHost(TasksService service, ITasksStore store, IQdEventBus bus, IQdCache? cache, IQdJobRegistry? jobs, bool background, ILogger? logger) : IHostedService
    {
        private readonly List<IDisposable> _subscriptions = [];
        private readonly List<string> _jobs = [];
        private CancellationTokenSource? _stop;
        private Task? _loop;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            service.SetEventBus(bus);
            // The service's own cache is the private namespace `tasks` (set when it was built); the invalidations are registered on the same one, so a tag names its entries only
            var own = service.Cache ?? cache;
            if (own != null)
            {
                service.Cache ??= cache;
                service.WatchProviders();
                // The cached user directory goes when the users plugin publishes that an account or a group changed
                foreach (var pattern in new[] { "user:*", "group:*" })
                    _subscriptions.Add(own.Local.InvalidateOn(pattern, _ => [TasksService.DirectoryTag], "Drops the cached user directory of the tasks plugin"));
                // The cached boards and lists go when a task event arrives, on every copy: the tags are the project's and the cross-project lists'
                _subscriptions.Add(own.InvalidateOn("task:*", e =>
                {
                    // Local events carry plain values, ones from another copy JSON: read both the same way
                    var data = System.Text.Json.JsonSerializer.SerializeToNode(e.Data) as System.Text.Json.Nodes.JsonObject;
                    var projectId = data?["projectId"]?.ToString() ?? "";
                    // A person's reading of mentions drops their counts and the cross-project lists; a project's events, its boards and lists and every cross-project list
                    return e.Type == "task:mentions-read" ? ["lists", $"mywork:{data?["actor"]?["id"]}"] : [$"project:{projectId}", "lists"];
                }, "Drops the cached boards and task lists of the project"));
            }
            try
            {
                await store.ReadyAsync();
            }
            catch (Exception err)
            {
                logger?.LogWarning("tasks: the storage is not ready: {Message}", err.Message);
                return;
            }
            // Flows that were deleted while nobody listened leave the projects once the flows plugin is ready (nothing happens without it)
            service.StartPruneInBackground();
            if (!background) return;
            if (jobs != null)
            {
                Register(new TasksJob(async ctx =>
                    {
                        var (removed, pruned) = await service.DailyCleanupAsync();
                        ctx.Properties["removed"] = removed;
                        ctx.Properties["prunedFlowMemberships"] = pruned.Memberships;
                    }),
                    new QdJobOptions { Id = TasksJobs.CleanupId, Name = "Tasks: remove deleted tasks", Description = "Removes for good the tasks deleted more than the retention ago, and the memberships of flows that no longer exist", Group = "tasks", Tags = ["tasks"], Schedule = TasksJobs.CleanupSchedule });
                Register(new TasksJob(async ctx =>
                    {
                        var r = await service.SendDueRemindersAsync();
                        ctx.Properties["checked"] = r.Checked;
                        ctx.Properties["due"] = r.Due;
                        ctx.Properties["overdue"] = r.Overdue;
                        ctx.Properties["notified"] = r.Notified;
                        ctx.Properties["skipped"] = r.Skipped;
                    }),
                    new QdJobOptions { Id = TasksJobs.RemindersId, Name = "Tasks: due and overdue reminders", Description = "Tells the assignees of the tasks due tomorrow and of those that became overdue", Group = "tasks", Tags = ["tasks"], Schedule = TasksJobs.RemindersSchedule, TimeZone = TasksWhen.JobZone(service.TimeZone) });
            }
            else
            {
                _stop = new CancellationTokenSource();
                _loop = Task.Run(() => LoopAsync(_stop.Token));
            }
        }

        private void Register(IQdJob job, QdJobOptions options)
        {
            try
            {
                options.MaxRetries = 0;
                options.OverlapPolicy = JobOverlapPolicy.Skip;
                options.Enabled = true;
                if (jobs!.IsRegistered(options.Id)) return;
                jobs.Register(job, options);
                _jobs.Add(options.Id);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                logger?.LogWarning("tasks: the job {Id} was not registered: {Message}", options.Id, ex.Message);
            }
        }

        /// <summary>Without the jobs plugin only the removal of deleted tasks runs, on a timer.</summary>
        private async Task LoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromDays(1), ct);
                    try
                    {
                        await service.DailyCleanupAsync(ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger?.LogWarning("tasks: removing deleted tasks: {Message}", ex.Message);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            _stop?.Cancel();
            if (_loop != null) await _loop;
            try
            {
                // Bounded by the host's patience: a notification stuck on a slow directory must not hang the shutdown
                await service.WhenNotifiedAsync().WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                logger?.LogWarning("tasks: the host stopped before every notification was sent; the rest is dropped");
            }
            // Copies: the jobs registry may call back while it unregisters (and the host stops services at the same time as the jobs plugin)
            var registered = _jobs.ToArray();
            _jobs.Clear();
            foreach (var id in registered)
            {
                try
                {
                    jobs?.Unregister(id);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    logger?.LogDebug("tasks: the job {Id} was already gone: {Message}", id, ex.Message);
                }
            }
            var subscriptions = _subscriptions.ToArray();
            _subscriptions.Clear();
            foreach (var s in subscriptions) s.Dispose();
            service.Dispose();
        }
    }

    internal sealed class TasksJob(Func<IQdJobExecutionContext, Task> run) : IQdJob
    {
        public Task ExecuteAsync(IQdJobExecutionContext context, CancellationToken cancellationToken) => run(context);
    }
}

namespace Qodalis.Server.Extensions
{
    /// <summary>Registers the tasks plugin.</summary>
    public static class TasksBuilderExtensions
    {
        /// <summary>
        /// Adds the tasks plugin: projects with a board and a list, tasks with a status, people, comments and a history, and one inbox per person (My work). The
        /// API (<c>/api/v1/qd/tasks</c>: any signed-in caller reaches it, and the service answers 403 without <c>tasks:use</c> or <c>tasks:admin</c> and checks the project roles), the <c>task:*</c> events, the <c>todo</c> commands, the
        /// <c>tasks_*</c> MCP tools, the daily cleanup and reminders jobs (the jobs plugin) and the Console's Tasks page when the package carries its build. Kept in memory
        /// (with a notice in "Needs attention") unless <c>AddTasksEfCore</c> sets a database store, in either order. Once per builder.
        /// </summary>
        public static QdBuilder AddTasks(this QdBuilder builder, Action<QdTasksBuilder>? configure = null)
        {
            if (builder.Services.Any(d => d.ServiceType == typeof(TasksService))) return builder;
            var options = new QdTasksBuilder();
            configure?.Invoke(options);
            var assembly = typeof(TasksService).Assembly;

            builder.AddInstalledPlugin(assembly);
            TasksChoices.Add(builder);
            builder.AddEventsOnce(TasksEvents.Source, TasksEvents.Declare);
            builder.AddPermissionsOnce("tasks", p => p.Group("Tasks")
                .Add(TasksNames.Use, "See the projects you are a member of and work on their tasks (what you may do depends on your role in each project)")
                .Add(TasksNames.Admin, "Every project and task, whatever the membership; delete projects"));
            // No route permission: an account with only tasks:admin must reach the API too (admin counts as use), and the service answers 403 with its own body; a signed-in caller is all the gate needs
            builder.Services.AddSingleton(sp => options.SettingsFn ?? (() => TasksSettings.Default));
            if (options.Store != null)
            {
                builder.Services.RemoveAll<ITasksStore>();
                builder.Services.AddSingleton(options.Store);
            }
            else if (options.StoreType != null)
            {
                builder.Services.RemoveAll<ITasksStore>();
                builder.Services.AddSingleton(typeof(ITasksStore), options.StoreType);
            }
            else builder.Services.TryAddSingleton<ITasksStore, InMemoryTasksStore>();
            builder.Services.AddSingleton(sp =>
            {
                var settings = sp.GetRequiredService<Func<TasksSettings>>();
                IQdNotifications? notifications() => sp.GetService<IQdNotifications>();
                ITasksDirectory? directory() => options.DirectoryFn != null ? options.DirectoryFn() : sp.GetService<ITasksDirectory>() ?? UsersDirectory(sp);
                var audit = options.AuditFn ?? ((entry, _) => sp.GetService<IAuditStore>()?.LogAsync(entry) ?? Task.CompletedTask);
                var service = new TasksService(new TasksServiceOptions
                {
                    Store = sp.GetRequiredService<ITasksStore>(),
                    Directory = directory,
                    Settings = settings,
                    Clock = options.ClockFn,
                    Time = options.TimeFn,
                    Logger = sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Tasks"),
                    Audit = entry => audit(entry, CancellationToken.None),
                    MyWorkTimeoutMs = options.MyWorkTimeout,
                    Notifications = notifications,
                    TimeZone = options.Zone,
                    // The flows plugin's names of flows, when it is in the container (either order: the container is built after every plugin was added)
                    Flows = () => sp.GetService<IFlowsNames>(),
                });
                service.SetEventBus(sp.GetService<IQdEventBus>());
                // The cached lists and boards hold titles of private projects: the Cache page shows their keys and sizes, never their values
                service.Cache = sp.GetService<IQdCache>()?.Namespace("tasks", new QdCacheNamespaceOptions { Private = true });
                return service;
            });
            builder.Services.AddSingleton(sp => new TasksActions(sp.GetRequiredService<TasksService>(), options.ClockFn));
            // What the flows plugin finds here without referencing it: the My work registry, the guards of run data and publishing, the steps and the trigger
            builder.Services.AddSingleton<ITasksMyWork>(sp => sp.GetRequiredService<TasksService>().MyWork);
            builder.Services.AddSingleton<ITasksMembers>(sp => new TasksMembersAdapter(sp.GetRequiredService<TasksService>()));
            builder.Services.AddSingleton<IFlowGuards>(sp => sp.GetRequiredService<TasksService>().FlowGuards);
            builder.Services.AddSingleton<IFlowStepProvider>(sp => new TasksFlowStepProvider(sp.GetRequiredService<TasksService>(), sp.GetRequiredService<TasksActions>()));
            builder.Services.AddSingleton<IQdAttentionProvider, TasksAttentionProvider>();
            builder.Services.AddHostedService(sp => new TasksHost(sp.GetRequiredService<TasksService>(), sp.GetRequiredService<ITasksStore>(), sp.GetRequiredService<IQdEventBus>(),
                sp.GetService<IQdCache>()?.Namespace("tasks", new QdCacheNamespaceOptions { Private = true }), sp.GetService<IQdJobRegistry>(), options.BackgroundWork,
                sp.GetService<ILoggerFactory>()?.CreateLogger("Qodalis.Server.Plugin.Tasks")));
            builder.AddProcessor<TasksCommands>();
            builder.Services.AddMcpToolProvider<TasksMcpToolProvider>();
            builder.AddApplicationPart(assembly);
            if (options.ConsolePage) builder.AddConsoleModule(TasksConsolePage.Module, assembly);
            return builder;
        }

        private static ITasksDirectory? UsersDirectory(IServiceProvider sp) =>
            sp.GetService<IUserStore>() is { } users && sp.GetService<IGroupStore>() is { } groups ? new UsersTasksDirectory(users, groups) : null;
    }
}
