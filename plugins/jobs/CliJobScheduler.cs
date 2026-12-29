using System.Text.Json.Nodes;
using Cronos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Services;
using ParameterList = Qodalis.Cli.Parameters.Parameters;
using Qodalis.Cli.Secrets;

namespace Qodalis.Cli.Plugin.Jobs;

/// <summary>
/// Hosted service that schedules and executes registered jobs using cron expressions or intervals.
/// Supports pause, resume, stop, manual trigger, cancellation, configurable retry policies and up to
/// <see cref="CliJobOptions.MaxConcurrentRuns"/> runs of a job at a time.
/// </summary>
public class CliJobScheduler : ICliJobScheduler, ICliJobRegistry, IHostedService, IDisposable
{
    private readonly Dictionary<string, JobRegistration> _jobs = new();
    private readonly ICliJobStorageProvider _storage;
    private readonly ICliEventBus _events;
    private readonly ILogger<CliJobScheduler> _logger;
    private readonly IServiceScopeFactory? _scopes;
    private readonly TimeProvider _time;
    private volatile bool _stopping;
    private volatile bool _running;

    /// <summary>Whether this copy runs the scheduler now (started and not stopping): what its heartbeat says (contract 29.1).</summary>
    public bool IsRunning => _running && !_stopping;

    /// <summary>The error of a run a previous process left running (finished as cancelled on start).</summary>
    internal const string InterruptedError = "Interrupted: the server stopped during the run";

    /// <summary>
    /// Initializes a new instance of the <see cref="CliJobScheduler"/> class whose runs get a service scope each.
    /// </summary>
    /// <param name="storage">The storage provider for persisting job state and execution history.</param>
    /// <param name="events">The event bus the job events (<c>job:*</c>, audience <c>jobs:read</c>) are published on.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="scopes">Creates a service scope per run (<see cref="ICliJobExecutionContext.Services"/>); null for none.</param>
    public CliJobScheduler(
        ICliJobStorageProvider storage,
        ICliEventBus events,
        ILogger<CliJobScheduler> logger,
        IServiceScopeFactory? scopes = null)
        : this(storage, events, logger, scopes, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CliJobScheduler"/> class with its own clock: due times, cron
    /// occurrences, retry delays and run times come from <paramref name="time"/> (tests pass a controllable one).
    /// </summary>
    /// <param name="storage">The storage provider for persisting job state and execution history.</param>
    /// <param name="events">The event bus the job events (<c>job:*</c>, audience <c>jobs:read</c>) are published on.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="scopes">Creates a service scope per run (<see cref="ICliJobExecutionContext.Services"/>); null for none.</param>
    /// <param name="time">The clock and timers; null for <see cref="TimeProvider.System"/>.</param>
    public CliJobScheduler(
        ICliJobStorageProvider storage,
        ICliEventBus events,
        ILogger<CliJobScheduler> logger,
        IServiceScopeFactory? scopes,
        TimeProvider? time)
    {
        _storage = storage;
        _events = events.ForSource(JobsEvents.Source);
        _logger = logger;
        _scopes = scopes;
        _time = time ?? TimeProvider.System;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// Initializes a new instance of the <see cref="CliJobScheduler"/> class that broadcasts its events to every socket
    /// of <paramref name="eventSocket"/> (no audience). Kept for compatibility: prefer the <see cref="ICliEventBus"/> overload.
    /// </summary>
    /// <param name="storage">The storage provider for persisting job state and execution history.</param>
    /// <param name="eventSocket">The WebSocket manager for broadcasting job events.</param>
    /// <param name="logger">The logger instance.</param>
    public CliJobScheduler(
        ICliJobStorageProvider storage,
        ICliEventSocketManager eventSocket,
        ILogger<CliJobScheduler> logger)
        : this(storage, eventSocket, logger, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CliJobScheduler"/> class whose runs get a service scope each and
    /// that broadcasts its events to every socket of <paramref name="eventSocket"/> (no audience). Kept for
    /// compatibility: prefer the <see cref="ICliEventBus"/> overload.
    /// </summary>
    /// <param name="storage">The storage provider for persisting job state and execution history.</param>
    /// <param name="eventSocket">The WebSocket manager for broadcasting job events.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="scopes">Creates a service scope per run (<see cref="ICliJobExecutionContext.Services"/>); null for none.</param>
    public CliJobScheduler(
        ICliJobStorageProvider storage,
        ICliEventSocketManager eventSocket,
        ILogger<CliJobScheduler> logger,
        IServiceScopeFactory? scopes)
        : this(storage, BroadcastingBus(eventSocket), logger, scopes)
    {
    }

    private static CliEventBus BroadcastingBus(ICliEventSocketManager eventSocket)
    {
        var bus = new CliEventBus();
        bus.Subscribe("*", (e, _) => eventSocket.BroadcastMessageAsync(CliEventBus.Serialize(e)));
        return bus;
    }

    /// <summary>
    /// Gets all registered job registrations keyed by job ID.
    /// </summary>
    public IReadOnlyDictionary<string, JobRegistration> Jobs => _jobs;

    /// <summary>The global history retention (<see cref="CliJobsOptions.History"/>); no limits by default.</summary>
    public CliJobsHistoryOptions History { get; private set; } = new();

    /// <summary>
    /// Sets the global history retention and, when a limit is set globally or on a job, registers the system job
    /// <c>jobs:prune-history</c> (group <c>system</c>, every <see cref="CliJobsHistoryOptions.PruneInterval"/>).
    /// Call it once, after the jobs are registered and before the scheduler starts.
    /// </summary>
    internal void ConfigureHistory(CliJobsHistoryOptions history)
    {
        history.Validate("Jobs");
        if (history.PruneInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(history), history.PruneInterval,
                "Jobs: History.PruneInterval must be positive");
        History = history;
        EnsurePruneHistoryJob();
    }

    /// <summary>Registers <c>jobs:prune-history</c> when a limit is set globally or on a job and it is not registered yet.</summary>
    private bool EnsurePruneHistoryJob()
    {
        if (_jobs.ContainsKey(PruneHistoryJob.JobId)) return false;
        if (!History.HasLimits && !_jobs.Values.Any(r => r.Options.History.HasLimits && !r.Options.History.KeepAll))
            return false;

        Register(new PruneHistoryJob(this), new CliJobOptions
        {
            Id = PruneHistoryJob.JobId,
            Name = PruneHistoryJob.JobId,
            Description = "Deletes the job runs past the history retention",
            Group = "system",
            Tags = ["system"],
            Interval = History.PruneInterval,
            RunOnStart = true,
        });
        return true;
    }

    /// <summary>
    /// Replaces the global history limits at runtime (the <c>jobs</c> config provider): the next prune applies them.
    /// Registers (and, while the scheduler runs, starts) <c>jobs:prune-history</c> when it was not needed before. The
    /// prune interval stays. Throws <see cref="ArgumentOutOfRangeException"/> on an invalid limit.
    /// </summary>
    public void SetHistoryDefaults(JobHistoryRetention limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        var next = new CliJobsHistoryOptions
        {
            MaxAge = limits.MaxAge,
            MaxRunsPerJob = limits.MaxRunsPerJob,
            FailedMaxAge = limits.FailedMaxAge,
            FailedMaxRunsPerJob = limits.FailedMaxRunsPerJob,
            PruneInterval = History.PruneInterval,
        };
        next.Validate("Jobs");
        lock (_jobs)
        {
            History = next;
            if (EnsurePruneHistoryJob() && _running && !_stopping
                && _jobs.TryGetValue(PruneHistoryJob.JobId, out var reg) && reg.Status == JobStatus.Active)
                StartTimer(reg);
        }
    }

    /// <summary>The history retention in effect for the job, or null when no limits apply to it.</summary>
    public CliJobHistoryRetentionInfo? GetHistoryRetention(JobRegistration reg) =>
        reg.Options.History.Resolve(History);

    /// <summary>
    /// Deletes the runs that break the history retention of every registered job, and with global limits those of the
    /// jobs no longer registered that the store knows of (running runs and each job's newest run stay); returns how
    /// many were deleted.
    /// </summary>
    internal async Task<int> PruneHistoryAsync(CancellationToken cancellationToken)
    {
        var deleted = 0;
        var now = _time.GetUtcNow();
        foreach (var reg in _jobs.Values.ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (GetHistoryRetention(reg) is not { KeepAll: false } retention) continue;
            deleted += await _storage.PruneAsync(reg.Id, retention, now, cancellationToken);
        }

        if (History.HasLimits)
        {
            foreach (var orphan in await _storage.GetExecutionJobIdsAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_jobs.ContainsKey(orphan)) continue;
                deleted += await _storage.PruneAsync(orphan, History, now, cancellationToken);
            }
        }
        return deleted;
    }

    /// <summary>True for an IANA time zone name the runtime knows.</summary>
    public static bool IsValidTimeZone(string? timeZone) =>
        !string.IsNullOrWhiteSpace(timeZone) && TimeZoneInfo.TryFindSystemTimeZoneById(timeZone.Trim(), out _);

    /// <summary>The zone a cron job's schedule is evaluated in: its <see cref="CliJobOptions.TimeZone"/>, UTC without one.</summary>
    private static TimeZoneInfo ZoneOf(CliJobOptions options) =>
        options.TimeZone is { Length: > 0 } id && TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out var zone) ? zone : TimeZoneInfo.Utc;

    internal JobRegistration Register(ICliJob job, CliJobOptions options)
    {
        var name = options.Name ?? job.GetType().Name;
        options.Name ??= name;
        options.Description ??= name;
        if (options.TimeZone != null && !IsValidTimeZone(options.TimeZone))
            throw new ArgumentException($"Job '{name}': TimeZone must be an IANA time zone such as Europe/Chisinau", nameof(options));
        if (options.MaxConcurrentRuns < 1)
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxConcurrentRuns,
                $"Job '{name}': MaxConcurrentRuns must be at least 1");
        try
        {
            options.Tags = CliJobTags.Normalize(options.Tags);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Job '{name}': {ex.Message}", nameof(options));
        }
        options.History ??= new();
        options.History.Validate($"Job '{name}'");

        string id;
        if (options.Id != null)
        {
            if (string.IsNullOrWhiteSpace(options.Id) || options.Id.IndexOfAny(['/', '\\', '?', '#']) >= 0)
                throw new ArgumentException($"Job id '{options.Id}' must be non-empty and may not contain '/', '\\', '?' or '#' (it is part of the jobs API's URLs)", nameof(options));
            if (_jobs.ContainsKey(options.Id))
                throw new InvalidOperationException($"A job with id '{options.Id}' is already registered");
            id = options.Id;
        }
        else
        {
            // Stable across restarts, so saved state and history find the job again; URL-safe for the jobs API
            var baseId = string.Concat(name.Select(c => c is '/' or '\\' or '?' or '#' ? '-' : c));
            id = baseId;
            for (var n = 2; _jobs.ContainsKey(id); n++)
                id = $"{baseId}-{n}";
        }
        var registration = new JobRegistration
        {
            Id = id,
            Job = job,
            Options = options,
            Status = options.Enabled ? JobStatus.Active : JobStatus.Stopped,
        };
        _jobs[id] = registration;
        return registration;
    }

    /// <inheritdoc />
    public bool IsRegistered(string id)
    {
        lock (_jobs) return _jobs.ContainsKey(id);
    }

    /// <summary>
    /// Registers a job at runtime (<see cref="ICliJobRegistry"/>): before the scheduler started it is scheduled by
    /// <see cref="StartAsync"/> with the others; registered after (a plugin that starts once the server runs, such as the
    /// admin plugin's update check), it is scheduled at once.
    /// </summary>
    string ICliJobRegistry.Register(ICliJob job, CliJobOptions options)
    {
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(options);
        lock (_jobs)
        {
            var reg = Register(job, options);
            // Registered after start: StartAsync will not see it, so it is scheduled here
            // (an interval job with RunOnStart that never ran is due now, as in StartAsync)
            if (_running && !_stopping && reg.Status == JobStatus.Active)
                StartTimer(reg, runNow: reg.Options.Schedule == null && reg.Options.Interval != null && reg.Options.RunOnStart && reg.LastRunAt == null);
            return reg.Id;
        }
    }

    /// <inheritdoc />
    public bool Unregister(string id)
    {
        JobRegistration? reg;
        lock (_jobs)
        {
            if (!_jobs.Remove(id, out reg)) return false;
            reg.Status = JobStatus.Stopped;
            StopTimer(reg);
            CancelRuns(reg);
        }
        _ = PublishAsync("job:unregistered", new { jobId = id });
        return true;
    }

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _stopping = false;
        var states = await _storage.GetAllJobStatesAsync(cancellationToken);
        await FinishInterruptedRunsAsync(cancellationToken);
        var now = Now;

        // Under the lock with _running set, so a job registered meanwhile (ICliJobRegistry) is scheduled either here or there
        lock (_jobs)
        {
            foreach (var (id, reg) in _jobs)
            {
                // Restore the saved state: the last run, and a pause or stop made at run time. A job the code disables
                // (Enabled = false) stays stopped whatever was saved.
                if (states.TryGetValue(id, out var state))
                {
                    reg.LastRunAt = state.LastRunAt is { } last ? JobExecutionQuery.AsUtc(last) : null;
                    if (reg.Options.Enabled)
                        reg.Status = state.Status;
                }

                if (reg.Status != JobStatus.Active) continue;

                // An interval job runs on start through its timer (due now), so the two never overlap. One that ran
                // before is due one interval after its last run anyway: the timer keeps that rhythm.
                var isInterval = reg.Options.Schedule == null && reg.Options.Interval != null;
                StartTimer(reg, runNow: isInterval && reg.Options.RunOnStart && reg.LastRunAt == null);

                if (!isInterval && reg.Options.RunOnStart && IsDueOnStart(reg, now))
                    RunDue(reg);
            }

            _running = true;
        }
        _logger.LogInformation("Job scheduler started with {Count} jobs", _jobs.Count);
    }

    /// <summary>
    /// Whether a cron or manual job with <see cref="CliJobOptions.RunOnStart"/> runs on start: a manual job always, a
    /// cron job when it never ran or missed an occurrence since its last run.
    /// </summary>
    private static bool IsDueOnStart(JobRegistration reg, DateTime now)
    {
        if (reg.Options.Schedule == null || reg.LastRunAt is not { } last) return true;
        var missed = CronExpression.Parse(reg.Options.Schedule).GetNextOccurrence(JobExecutionQuery.AsUtc(last), ZoneOf(reg.Options));
        return missed != null && missed.Value <= now;
    }

    /// <summary>
    /// Finishes the runs of the registered jobs that the store still has as running: a previous process stopped during
    /// them. They become cancelled, completed at their last log entry when that is later than their start, else at
    /// their start (the stop time is unknown). No events: no client is connected yet.
    /// </summary>
    private async Task FinishInterruptedRunsAsync(CancellationToken cancellationToken)
    {
        const int pageSize = 100;
        foreach (var id in _jobs.Keys)
        {
            try
            {
                var seen = new HashSet<string>();
                while (true)
                {
                    // Finished runs leave the filter, so every page starts at 0; a run the store did not update is
                    // seen again and ends the loop.
                    // With logs: the last entry tells when the run stopped
                    var (items, _) = await _storage.QueryExecutionsAsync(new JobExecutionQuery
                    {
                        JobIds = [id],
                        Status = nameof(JobExecutionStatus.Running),
                        Limit = pageSize,
                        IncludeLogs = true,
                    }, cancellationToken);
                    var interrupted = items.Where(e => e.Status == JobExecutionStatus.Running && seen.Add(e.Id)).ToList();
                    foreach (var execution in interrupted)
                    {
                        execution.Status = JobExecutionStatus.Cancelled;
                        execution.Error = InterruptedError;
                        var startedAt = JobExecutionQuery.AsUtc(execution.StartedAt);
                        var lastLog = execution.Logs.Count == 0
                            ? startedAt
                            : execution.Logs.Max(l => JobExecutionQuery.AsUtc(l.Timestamp));
                        execution.CompletedAt = lastLog > startedAt ? lastLog : startedAt;
                        execution.Duration = (long)(execution.CompletedAt.Value - startedAt).TotalMilliseconds;
                        await _storage.SaveExecutionAsync(execution, cancellationToken);
                    }

                    if (interrupted.Count == 0 || items.Count < pageSize) break;
                }

                if (seen.Count > 0)
                    _logger.LogWarning("Finished {Count} interrupted run(s) of job {JobId} as cancelled", seen.Count, id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError("Finishing the interrupted runs of job {JobId} failed: {Failure}", id, CliLogSafe.Failure(ex));
            }
        }
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        _running = false;
        foreach (var reg in _jobs.Values)
        {
            StopTimer(reg);
            CancelRuns(reg);

            await _storage.SaveJobStateAsync(reg.Id, new JobState
            {
                Status = reg.Status,
                LastRunAt = reg.LastRunAt,
                UpdatedAt = Now,
            }, cancellationToken);
        }

        _logger.LogInformation("Job scheduler stopped");
    }

    /// <summary>
    /// Manually triggers immediate execution of the specified job. When <see cref="CliJobOptions.MaxConcurrentRuns"/>
    /// runs are going, the overlap policy decides: <c>Skip</c> throws <see cref="InvalidOperationException"/>,
    /// <c>Queue</c> queues the run, <c>Cancel</c> cancels the oldest run and starts this one once it ended (queued
    /// meanwhile).
    /// </summary>
    /// <param name="jobId">The unique identifier of the job to trigger.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public Task TriggerAsync(string jobId, CancellationToken cancellationToken = default) =>
        TriggerWithOutcomeAsync(jobId, cancellationToken);

    /// <inheritdoc />
    public Task<CliJobTriggerOutcome> TriggerWithOutcomeAsync(string jobId, CancellationToken cancellationToken = default) =>
        TriggerWithOutcomeAsync(jobId, null, cancellationToken);

    /// <inheritdoc />
    public Task<CliJobTriggerOutcome> TriggerWithOutcomeAsync(string jobId, JsonObject? paramValues, CancellationToken cancellationToken = default)
    {
        var reg = GetRegistration(jobId);
        if (_stopping)
            throw new InvalidOperationException("The job scheduler is stopping");
        // The values are checked here, so a wrong one is refused before anything starts (ParameterValuesException names the field)
        var values = paramValues == null ? null : ParameterList.Check(reg.Job.Params, paramValues);
        return RunDue(reg, values) switch
        {
            DueOutcome.Started => Task.FromResult(CliJobTriggerOutcome.Started),
            DueOutcome.Queued => Task.FromResult(CliJobTriggerOutcome.Queued),
            _ => throw new InvalidOperationException("Job is already running"),
        };
    }

    /// <summary>
    /// Pauses the specified job, stopping its scheduled timer.
    /// </summary>
    /// <param name="jobId">The unique identifier of the job to pause.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task PauseAsync(string jobId, CancellationToken cancellationToken = default)
    {
        var reg = GetRegistration(jobId);
        if (reg.Status == JobStatus.Paused)
            throw new InvalidOperationException("Job is already paused");

        reg.Status = JobStatus.Paused;
        StopTimer(reg);

        await PersistState(reg, cancellationToken);
        await PublishAsync("job:paused", new { jobId, status = "paused" });
    }

    /// <summary>
    /// Resumes a previously paused job and restarts its scheduled timer.
    /// </summary>
    /// <param name="jobId">The unique identifier of the job to resume.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task ResumeAsync(string jobId, CancellationToken cancellationToken = default)
    {
        var reg = GetRegistration(jobId);
        if (reg.Status != JobStatus.Paused)
            throw new InvalidOperationException("Job is not paused");

        reg.Status = JobStatus.Active;
        StartTimer(reg);

        await PersistState(reg, cancellationToken);
        await PublishAsync("job:resumed", new { jobId, status = "active" });
    }

    /// <summary>
    /// Stops the specified job: cancels every running run, drops a queued one and disposes its timer.
    /// </summary>
    /// <param name="jobId">The unique identifier of the job to stop.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public async Task StopJobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        var reg = GetRegistration(jobId);
        reg.Status = JobStatus.Stopped;
        StopTimer(reg);
        CancelRuns(reg);

        await PersistState(reg, cancellationToken);
        await PublishAsync("job:stopped", new { jobId, status = "stopped" });
    }

    /// <summary>
    /// Cancels every running run of the specified job and drops a queued one.
    /// </summary>
    /// <param name="jobId">The unique identifier of the job whose runs to cancel.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    public Task CancelCurrentAsync(string jobId, CancellationToken cancellationToken = default)
    {
        var reg = GetRegistration(jobId);
        if (!CancelRuns(reg))
            throw new InvalidOperationException("Job is not currently running");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Updates the options for the specified job and restarts its timer if the schedule changed. A raised
    /// <see cref="CliJobOptions.MaxConcurrentRuns"/> starts a queued run; a lowered one cancels nothing.
    /// </summary>
    /// <param name="jobId">The unique identifier of the job to update.</param>
    /// <param name="update">A callback that mutates the job options.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <exception cref="ArgumentOutOfRangeException"><see cref="CliJobOptions.MaxConcurrentRuns"/> below 1 (not applied).</exception>
    /// <exception cref="ArgumentException">Invalid <see cref="CliJobOptions.Tags"/> (not applied; see <see cref="CliJobTags"/>).</exception>
    public Task UpdateOptionsAsync(string jobId, Action<CliJobOptions> update, CancellationToken cancellationToken = default)
    {
        var reg = GetRegistration(jobId);
        var maxConcurrentRuns = reg.Options.MaxConcurrentRuns;
        var tags = reg.Options.Tags;
        var timeZone = reg.Options.TimeZone;
        update(reg.Options);
        if (reg.Options.TimeZone != null && !IsValidTimeZone(reg.Options.TimeZone))
        {
            var invalid = reg.Options.TimeZone;
            reg.Options.TimeZone = timeZone;
            throw new ArgumentException($"Invalid time zone '{invalid}' (an IANA name such as Europe/Chisinau)", nameof(CliJobOptions.TimeZone));
        }
        try
        {
            reg.Options.Tags = CliJobTags.Normalize(reg.Options.Tags);
        }
        catch (ArgumentException)
        {
            reg.Options.Tags = tags;
            throw;
        }
        if (reg.Options.MaxConcurrentRuns < 1)
        {
            var invalid = reg.Options.MaxConcurrentRuns;
            reg.Options.MaxConcurrentRuns = maxConcurrentRuns;
            throw new ArgumentOutOfRangeException(nameof(CliJobOptions.MaxConcurrentRuns), invalid,
                "maxConcurrentRuns must be an integer of at least 1");
        }

        // Restart timer if schedule changed and job is active
        if (reg.Status == JobStatus.Active)
        {
            StopTimer(reg);
            StartTimer(reg);
        }

        lock (reg.Gate)
        {
            StartPendingLocked(reg);
        }

        return Task.CompletedTask;
    }

    private void StartTimer(JobRegistration reg, bool runNow = false)
    {
        var generation = reg.TimerGeneration;
        if (reg.Options.Schedule != null)
        {
            var cron = CronExpression.Parse(reg.Options.Schedule);
            ScheduleCron(reg, cron, Now, generation);
        }
        else if (reg.Options.Interval != null)
        {
            var interval = reg.Options.Interval.Value;
            var now = Now;
            // Keep the rhythm across restarts and pauses: due one interval after the last run
            var due = reg.LastRunAt is { } last ? last.Add(interval) : now.Add(interval);
            if (due < now || runNow) due = now;
            reg.NextRunAt = due;
            reg.Timer = _time.CreateTimer(
                _ =>
                {
                    if (generation != Volatile.Read(ref reg.TimerGeneration)) return;
                    reg.NextRunAt = Now.Add(interval);
                    OnTimerFired(reg);
                },
                null,
                due - now,
                interval);
        }
    }

    /// <summary>
    /// Arms the timer for the cron occurrence after <paramref name="after"/> (exclusive). When that is already past
    /// (the process was busy, the clock jumped) the next occurrence after now is used instead.
    /// </summary>
    private void ScheduleCron(JobRegistration reg, CronExpression cron, DateTime after, int generation)
    {
        var now = Now;
        var zone = ZoneOf(reg.Options);
        var next = cron.GetNextOccurrence(after, zone);
        if (next != null && next.Value <= now)
            next = cron.GetNextOccurrence(now, zone);
        if (next == null)
        {
            reg.NextRunAt = null;
            return;
        }

        reg.NextRunAt = next.Value;
        var delay = next.Value - now;
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;

        var occurrence = next.Value;
        reg.Timer = _time.CreateTimer(
            _ => OnCronFired(reg, cron, occurrence, generation),
            null,
            delay,
            Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// A cron timer fired for <paramref name="occurrence"/>: the next one is computed from it, not from now, so a tick
    /// that fires early never runs the same occurrence twice.
    /// </summary>
    internal void OnCronFired(JobRegistration reg, CronExpression cron, DateTime occurrence, int generation)
    {
        if (generation != Volatile.Read(ref reg.TimerGeneration)) return;
        reg.Timer?.Dispose();
        ScheduleCron(reg, cron, occurrence, generation);
        OnTimerFired(reg);
    }

    /// <summary>Disposes the job's timer; a callback of it already under way does nothing.</summary>
    private static void StopTimer(JobRegistration reg)
    {
        Interlocked.Increment(ref reg.TimerGeneration);
        reg.Timer?.Dispose();
        reg.Timer = null;
    }

    /// <summary>A scheduled run of the job is due.</summary>
    internal void OnTimerFired(JobRegistration reg)
    {
        if (reg.Status != JobStatus.Active) return;
        RunDue(reg);
    }

    internal enum DueOutcome
    {
        Started,
        Queued,
        Skipped,
    }

    /// <summary>
    /// A run of the job is due (timer, trigger, run on start): it takes a free slot, or the overlap policy decides
    /// when <see cref="CliJobOptions.MaxConcurrentRuns"/> runs are going. Atomic per job.
    /// </summary>
    internal DueOutcome RunDue(JobRegistration reg, JsonObject? paramValues = null)
    {
        JobRun? cancel = null;
        DueOutcome outcome;
        lock (reg.Gate)
        {
            if (_stopping)
                return DueOutcome.Skipped;

            if (reg.Runs.Count < reg.Options.MaxConcurrentRuns)
            {
                StartRunLocked(reg, paramValues);
                return DueOutcome.Started;
            }

            switch (reg.Options.OverlapPolicy)
            {
                case JobOverlapPolicy.Queue:
                    // At most one run waits: several due runs while full make one more run, not a backlog
                    reg.Pending = true;
                    reg.PendingParams = paramValues;
                    outcome = DueOutcome.Queued;
                    break;
                case JobOverlapPolicy.Cancel when reg.Runs.Count == reg.Options.MaxConcurrentRuns:
                    // The oldest run makes room; the new run waits until it ended, so the limit holds. A second due
                    // run meanwhile joins the waiting one instead of cancelling another run. Above a lowered limit
                    // nothing is cancelled: the due run is skipped (falls to the default).
                    if (!reg.Pending)
                    {
                        cancel = reg.Runs.FirstOrDefault(r => !r.CancelRequested);
                        if (cancel != null) cancel.CancelRequested = true;
                    }
                    reg.Pending = true;
                    reg.PendingParams = paramValues;
                    outcome = DueOutcome.Queued;
                    break;
                default:
                    outcome = DueOutcome.Skipped;
                    break;
            }
        }

        if (cancel != null)
            Cancel(cancel);
        else if (outcome == DueOutcome.Skipped)
            _logger.LogDebug("Job {JobId} is due but {Count} run(s) are going; skipped", reg.Id, reg.Options.MaxConcurrentRuns);
        return outcome;
    }

    /// <summary>
    /// The values a run starts with: the given (checked) ones with the defaults, or the defaults alone (a scheduled or event run); <c>null</c> for a job without parameters.
    /// </summary>
    private static JsonObject? ParamsOf(JobRegistration reg, JsonObject? given)
    {
        var list = reg.Job.Params;
        if (list == null) return null;
        try
        {
            return ParameterList.Check(list, given);
        }
        catch (Qodalis.Cli.Parameters.ParameterValuesException)
        {
            // A scheduled run of a parameter without a default (the save rule normally prevents it): the job sees what exists
            var values = new JsonObject();
            foreach (var p in Qodalis.Cli.Parameters.ParameterDefinition.ListFrom(list))
                if (p.Default != null) values[p.Name] = p.Default.DeepClone();
            return values;
        }
    }

    /// <summary>Takes a slot and starts a run in the background. Call with <see cref="JobRegistration.Gate"/> held.</summary>
    private void StartRunLocked(JobRegistration reg, JsonObject? paramValues = null)
    {
        var run = new JobRun { Params = ParamsOf(reg, paramValues) };
        reg.Runs.Add(run);
        // Off the caller's path (a timer callback, a request, the host's startup): the run may take a while
        run.Task = Task.Run(() => RunAsync(reg, run), CancellationToken.None);
    }

    /// <summary>Starts the waiting run when a slot is free. Call with <see cref="JobRegistration.Gate"/> held.</summary>
    private void StartPendingLocked(JobRegistration reg)
    {
        if (!reg.Pending || _stopping || reg.Runs.Count >= reg.Options.MaxConcurrentRuns) return;
        reg.Pending = false;
        var queuedParams = reg.PendingParams;
        reg.PendingParams = null;
        StartRunLocked(reg, queuedParams);
    }

    /// <summary>
    /// Completes once the job has no run holding a slot and none waiting for one: every run ended (retries and their
    /// delays included), was saved and released its slot. Tests await it instead of polling the store.
    /// </summary>
    internal async Task WhenIdleAsync(string jobId)
    {
        var reg = GetRegistration(jobId);
        while (true)
        {
            Task[] runs;
            lock (reg.Gate)
            {
                if (reg.Runs.Count == 0 && !reg.Pending) return;
                runs = [.. reg.Runs.Select(r => r.Task)];
            }
            // A run's task never faults (RunAsync observes everything); a queued run starts as one ends, so look again
            await Task.WhenAll(runs);
        }
    }

    /// <summary>Completes once no registered job has a run going or waiting (<see cref="WhenIdleAsync(string)"/>).</summary>
    internal async Task WhenIdleAsync()
    {
        foreach (var id in _jobs.Keys.ToList())
            await WhenIdleAsync(id);
    }

    /// <summary>Cancels every running run of the job and drops a waiting one; false when there was neither.</summary>
    private bool CancelRuns(JobRegistration reg)
    {
        List<JobRun> runs;
        lock (reg.Gate)
        {
            var any = reg.Runs.Count > 0 || reg.Pending;
            reg.Pending = false;
            runs = [.. reg.Runs];
            foreach (var run in runs) run.CancelRequested = true;
            if (!any) return false;
        }

        foreach (var run in runs) Cancel(run);
        return true;
    }

    private void Cancel(JobRun run)
    {
        try
        {
            run.Cancellation.Cancel();
        }
        catch (Exception ex)
        {
            // A job's cancellation callback threw; the run is cancelled all the same
            _logger.LogWarning("Cancelling run {ExecutionId} raised an error: {Failure}", run.ExecutionId, CliLogSafe.Failure(ex));
        }
    }

    /// <summary>
    /// Runs the job with its retries, holding its slot until the last attempt (and every delay before a retry) ended;
    /// nothing a run throws is left unobserved.
    /// </summary>
    private async Task RunAsync(JobRegistration reg, JobRun run)
    {
        ExecutedAttempt? last = null;
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var executed = await ExecuteOnceAsync(reg, run, attempt);
                var execution = executed.Execution;
                // The last attempt stays unsaved: its slot is released first, then it is saved and announced
                if (execution.Status != JobExecutionStatus.Failed || attempt >= reg.Options.MaxRetries
                    || run.Cancellation.IsCancellationRequested)
                {
                    last = executed;
                    break;
                }
                // Will be retried: the job has not finished, so it is announced at once with the slot held
                await FinishAttemptAsync(reg, executed);

                var delay = reg.Options.RetryStrategy switch
                {
                    JobRetryStrategy.Fixed => reg.Options.RetryDelay,
                    JobRetryStrategy.Linear => TimeSpan.FromTicks(reg.Options.RetryDelay.Ticks * (attempt + 1)),
                    JobRetryStrategy.Exponential => TimeSpan.FromTicks(reg.Options.RetryDelay.Ticks * (long)Math.Pow(2, attempt)),
                    _ => reg.Options.RetryDelay,
                };
                _logger.LogInformation("Retrying job {JobName} in {Delay} (attempt {Attempt}/{MaxRetries})",
                    reg.Options.Name, delay, attempt + 1, reg.Options.MaxRetries);
                await PublishAsync("job:retrying", new
                {
                    jobId = reg.Id,
                    executionId = execution.Id,
                    attempt = attempt + 1,
                    maxRetries = reg.Options.MaxRetries,
                    delayMs = (long)delay.TotalMilliseconds,
                });
                try
                {
                    await Task.Delay(delay, _time, run.Cancellation.Token);
                }
                catch (OperationCanceledException)
                {
                    // Cancelled while waiting for the retry: the run ends with its failed attempt
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("Running job {JobId} failed: {Failure}", reg.Id, CliLogSafe.Failure(ex));
        }
        finally
        {
            lock (reg.Gate)
            {
                reg.Runs.Remove(run);
                StartPendingLocked(reg);
            }
        }

        // The slot is free: whoever hears that the run ended (a handler of job:completed, a waiter) can trigger the job again
        if (last != null)
        {
            try
            {
                await FinishAttemptAsync(reg, last);
            }
            catch (Exception ex)
            {
                _logger.LogError("Finishing job {JobId} failed: {Failure}", reg.Id, CliLogSafe.Failure(ex));
            }
        }
    }

    /// <summary>One attempt that ran but is not saved or announced yet.</summary>
    private sealed record ExecutedAttempt(JobExecution Execution, bool Discarded, string FinishedEvent, object FinishedData);

    /// <summary>One attempt of a run, in its own service scope (disposed when the attempt ends, before any retry).</summary>
    private async Task<ExecutedAttempt> ExecuteOnceAsync(JobRegistration reg, JobRun run, int retryAttempt)
    {
        var execution = new JobExecution
        {
            JobId = reg.Id,
            JobName = reg.Options.Name!,
            RetryAttempt = retryAttempt,
            StartedAt = Now,
        };
        lock (reg.Gate)
        {
            run.ExecutionId = execution.Id;
        }

        // The attempt's timeout has its own source, so a timeout and a cancel by hand (cancel, stop, the Cancel
        // policy: the run's cancellation) are told apart
        using var timeout = new CancellationTokenSource();
        if (reg.Options.Timeout.HasValue)
        {
            timeout.CancelAfter(reg.Options.Timeout.Value);
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(run.Cancellation.Token, timeout.Token);

        var logger = new CliJobLogger();
        await using var scope = _scopes?.CreateAsyncScope();
        var context = new CliJobExecutionContext(logger, scope?.ServiceProvider ?? EmptyServices.Instance, execution.Id, retryAttempt, run.Params);
        if (run.Params is { Count: > 0 }) context.Properties["params"] = run.Params.DeepClone();

        await _storage.SaveExecutionAsync(execution);
        await PublishAsync("job:started", new { jobId = reg.Id, executionId = execution.Id });

        string finishedEvent;
        object? finishedData = null;
        try
        {
            await reg.Job.ExecuteAsync(context, cts.Token);

            execution.Status = JobExecutionStatus.Completed;
            finishedEvent = "job:completed";
        }
        catch (OperationCanceledException)
        {
            execution.Status = timeout.IsCancellationRequested && !run.Cancellation.IsCancellationRequested
                ? JobExecutionStatus.TimedOut
                : JobExecutionStatus.Cancelled;

            finishedEvent = execution.Status == JobExecutionStatus.TimedOut ? "job:timed_out" : "job:cancelled";
            finishedData = new { jobId = reg.Id, executionId = execution.Id };
        }
        catch (Exception ex)
        {
            execution.Status = JobExecutionStatus.Failed;
            execution.Error = ex.Message;
            finishedEvent = "job:failed";
            finishedData = new { jobId = reg.Id, executionId = execution.Id, error = ex.Message };
        }
        finally
        {
            // The attempt is no longer executing (before it is saved as finished); a retry delay keeps the slot
            // without an entry
            lock (reg.Gate)
            {
                run.ExecutionId = null;
            }
            execution.CompletedAt = Now;
            execution.Duration = (long)(execution.CompletedAt.Value - execution.StartedAt).TotalMilliseconds;
            execution.Logs = logger.Entries.ToList();
            execution.Properties = new Dictionary<string, object?>(context.Properties);
            reg.LastRunAt = execution.StartedAt;
            reg.LastRunStatus = execution.Status.ToWire();
            reg.LastRunDuration = execution.Duration;
        }

        finishedData ??= new { jobId = reg.Id, executionId = execution.Id, duration = execution.Duration };
        return new ExecutedAttempt(execution, context.Discarded, finishedEvent, finishedData);
    }

    /// <summary>Saves the finished attempt, persists the job's state and announces it (after the slot is released, for the last attempt of a run).</summary>
    private async Task FinishAttemptAsync(JobRegistration reg, ExecutedAttempt attempt)
    {
        await SaveFinishedAsync(attempt.Execution, attempt.Discarded);
        await TryPersistStateAsync(reg);
        // Published once the run is saved, so a client reloading on the event sees the finished run.
        await PublishAsync(attempt.FinishedEvent, attempt.FinishedData);
    }

    /// <summary>
    /// Saves the finished run (or deletes a discarded one). When the store refuses the run's properties (a value that
    /// does not serialize), the run is saved without them, so it never stays "running".
    /// </summary>
    private async Task SaveFinishedAsync(JobExecution execution, bool discard)
    {
        try
        {
            var discarded = discard && execution.Status == JobExecutionStatus.Completed
                && await _storage.DeleteExecutionAsync(execution.Id);
            if (!discarded)
                await _storage.SaveExecutionAsync(execution);
        }
        catch (Exception ex) when (execution.Properties is { Count: > 0 })
        {
            _logger.LogError("Saving execution {ExecutionId} of job {JobId} failed; saving it without its properties: {Failure}",
                execution.Id, execution.JobId, CliLogSafe.Failure(ex));
            execution.Properties = [];
            execution.Logs.Add(new JobLogEntry
            {
                Level = "error",
                Message = $"The run's properties could not be saved: {ex.Message}",
            });
            await _storage.SaveExecutionAsync(execution);
        }
    }

    private async Task TryPersistStateAsync(JobRegistration reg)
    {
        try
        {
            await PersistState(reg);
        }
        catch (Exception ex)
        {
            _logger.LogError("Saving the state of job {JobId} failed: {Failure}", reg.Id, CliLogSafe.Failure(ex));
        }
    }

    internal JobRegistration GetRegistration(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var reg))
            throw new KeyNotFoundException($"Job '{jobId}' not found");
        return reg;
    }

    private async Task PersistState(JobRegistration reg, CancellationToken ct = default)
    {
        await _storage.SaveJobStateAsync(reg.Id, new JobState
        {
            Status = reg.Status,
            LastRunAt = reg.LastRunAt,
            UpdatedAt = Now,
        }, ct);
    }

    /// <summary>Publishes a job event (audience <c>jobs:read</c>); never fails the scheduler.</summary>
    private async Task PublishAsync(string type, object data)
    {
        try
        {
            await _events.PublishAsync(type, data, JobEvents.Audience);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Failed to publish job event {Type}: {Failure}", type, CliLogSafe.Failure(ex));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var reg in _jobs.Values)
        {
            reg.Timer?.Dispose();
        }
        GC.SuppressFinalize(this);
    }
}

/// <summary>A service provider without services, for jobs run without a host.</summary>
internal sealed class EmptyServices : IServiceProvider
{
    public static readonly EmptyServices Instance = new();

    public object? GetService(Type serviceType) => null;
}

/// <summary>Tells the heartbeat whether this copy runs the jobs scheduler.</summary>
internal sealed class JobsCopyRuns(CliJobScheduler scheduler) : Qodalis.Cli.Abstractions.Events.ICliCopyRuns
{
    public bool? Jobs => scheduler.IsRunning;
}
