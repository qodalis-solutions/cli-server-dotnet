using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Abstractions.Jobs;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>The answer of an export or run-now handed to a worker (HTTP 202; contract section 18).</summary>
public sealed class QueuedWork
{
    public string RunId { get; set; } = "";
    public string ReportId { get; set; } = "";
    public string Status { get; set; } = "queued";
    public string? Format { get; set; }

    /// <summary>Run now: the schedule's job the worker triggers.</summary>
    public string? Job { get; set; }
}

/// <summary>An export: the file, or (a format only a worker makes) the run handed to the worker.</summary>
public sealed record ExportOutcome(ExportedFile? File, QueuedWork? Queued);

/// <summary>A run now: the run, or (handed to the worker) the queued run.</summary>
public sealed record ScheduleRunOutcome(ReportRun? Run, QueuedWork? Queued);

/// <summary><c>GET /reports/runs/{runId}</c>: how a run handed to a worker is going.</summary>
public sealed class RunStatusView
{
    public string RunId { get; set; } = "";
    public string ReportId { get; set; } = "";
    /// <summary><c>export</c>, <c>schedule</c> or <c>run</c>.</summary>
    public string Kind { get; set; } = "run";
    /// <summary><c>queued</c>, <c>running</c>, <c>done</c> or <c>failed</c>.</summary>
    public string Status { get; set; } = "queued";
    public string? Format { get; set; }
    public string QueuedAt { get; set; } = "";
    public ReportWorkError? Error { get; set; }
    public RunStatusFile? File { get; set; }
}

public sealed class RunStatusFile
{
    public string Format { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string Url { get; set; } = "";
    public string ExpiresAt { get; set; } = "";
}

public sealed partial class ReportsService
{
    /// <summary>Fired when a handed-off export is ready / failed (audience: the user who asked).</summary>
    public const string ExportReadyEvent = "reports:export-ready";
    public const string ExportFailedEvent = "reports:export-failed";

    /// <summary>A worker's heartbeat younger than this is alive.</summary>
    internal static readonly TimeSpan WorkerAlive = TimeSpan.FromSeconds(180);
    internal static readonly TimeSpan HeartbeatEvery = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan WorkersRefreshEvery = TimeSpan.FromSeconds(30);
    /// <summary>A run handed to a worker that nobody took in this time failed.</summary>
    private static readonly TimeSpan QueueTimeout = TimeSpan.FromMinutes(10);

    private static string NoWorker(string format) => $"the format \"{format}\" is not available here and no worker that can make it is running";

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _handedRuns = new();
    private readonly SemaphoreSlim _processing = new(1, 1);
    private volatile HashSet<string> _workerFormats = [];
    private volatile bool _heartbeated;

    /// <summary>This process's id in the workers' heartbeat (<c>ReportsOptions.WorkerId</c>, else random).</summary>
    public string WorkerId { get; }

    /// <summary>Whether this process takes the work handed over: it runs the background work and has the jobs plugin.</summary>
    public bool IsWorker => HasScheduler && _options.Background;

    internal int WaitPollMilliseconds => _options.WaitPollMilliseconds;

    /// <summary>How long a caller waits for an export handed to a worker: the run's time limit and 30 seconds for the pick-up and the file.</summary>
    public TimeSpan HandoffWait => TimeSpan.FromSeconds(Settings.TimeoutSeconds + 30);

    /// <summary>Reads the heartbeats: the formats of the live workers other than this process (also kept for <c>capabilities</c>).</summary>
    public async Task<HashSet<string>> LiveWorkerFormatsAsync(CancellationToken ct = default)
    {
        if (!HasScheduler) return [];
        var alive = Now - WorkerAlive;
        var formats = new HashSet<string>();
        foreach (var w in await Store.ListWorkersAsync(ct))
        {
            if (w.Id == WorkerId || !DateTimeOffset.TryParse(w.At, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) || at < alive) continue;
            foreach (var f in w.Formats) formats.Add(f);
        }
        _workerFormats = formats;
        return formats;
    }

    /// <summary>Writes this process's heartbeat (its exporter formats and the time) when it is a worker.</summary>
    public async Task HeartbeatAsync(CancellationToken ct = default)
    {
        if (!IsWorker) return;
        await Store.SaveWorkerAsync(new ReportWorker { Id = WorkerId, Formats = [.. _exporters.Keys], At = Iso(Now) }, ct);
        _heartbeated = true;
    }

    /// <summary>Takes this worker's row out of the store (at stop).</summary>
    internal async Task LeaveAsync()
    {
        if (!_heartbeated) return;
        try
        {
            await Store.DeleteWorkerAsync(WorkerId);
        }
        catch (Exception ex)
        {
            Warn("leaving the workers failed", ex);
        }
    }

    // ------------------------------------------------------------ queueing

    private async Task<QueuedWork> QueueRunAsync(ReportDefinition def, string trigger, ReportWork work, ReportsCaller caller, CancellationToken ct)
    {
        ReportsParameters.Resolve(def.Parameters, work.Params, work.TimeZone, Now.ToUnixTimeMilliseconds());
        var id = Guid.NewGuid().ToString();
        var queuedAt = Iso(Now);
        work.QueuedAt = queuedAt;
        work.User = caller.Name;
        work.UserId = caller.UserId;
        await Store.SaveRunAsync(new StoredRun
        {
            Id = id, ReportId = def.Id, ReportVersion = def.Version, Status = "queued", Trigger = trigger, User = caller.Name, Params = work.Params, TimeZone = work.TimeZone,
            StartedAt = queuedAt, Duration = 0, Summary = new RunSummary { ReportTitle = def.Title, Work = work }, Data = null, Files = [],
        }, ct);
        return new QueuedWork { RunId = id, ReportId = def.Id, Status = "queued", Format = work.Format };
    }

    private async Task<QueuedWork> QueueExportAsync(ReportDefinition def, string format, IReadOnlyDictionary<string, object?> parameters, string timeZone, ReportExportOptions options, string? sourceRunId, ReportsCaller caller, CancellationToken ct)
    {
        ReportException Unavailable(string message) => ReportException.Of("format_unavailable", message, ("format", format));
        if (!HasScheduler) throw Unavailable($"the format \"{format}\" is not available");
        if (!(await LiveWorkerFormatsAsync(ct)).Contains(format)) throw Unavailable(NoWorker(format));
        var work = new ReportWork
        {
            Kind = "export", Format = format, Params = new Dictionary<string, object?>(parameters), TimeZone = timeZone, Dataset = options.Dataset, Block = options.Block,
            Separator = string.IsNullOrEmpty(options.Separator) ? null : options.Separator, SourceRunId = sourceRunId,
        };
        var queued = await QueueRunAsync(def, "export", work, caller, ct);
        await AuditAsync("reports.export", caller, $"reports:report/{def.Id}", $"Report export handed to the worker as {format}", new() { ["format"] = format, ["runId"] = queued.RunId, ["queued"] = true });
        return queued;
    }

    /// <summary><c>GET|POST /reports/{id}/export</c>: the file, or, when this process lacks the format and a live worker has it, the run handed to the worker (HTTP 202).</summary>
    public async Task<ExportOutcome> ExportReportOrQueueAsync(string id, string? format, IReadOnlyDictionary<string, object?> parameters, string? timeZone, ReportExportOptions options, ReportsCaller caller, CancellationToken ct = default)
    {
        format ??= "";
        if (!_exporters.ContainsKey(format))
        {
            var def = await RequireDefinitionAsync(id, ct);
            RequireAccess(def, caller, ReportsPermissions.Run);
            return new ExportOutcome(null, await QueueExportAsync(def, format, parameters, timeZone ?? "UTC", options, null, caller, ct));
        }
        return new ExportOutcome(await ExportReportAsync(id, format, parameters, timeZone, options, caller, ct), null);
    }

    /// <summary><c>GET /reports/{id}/runs/{runId}/export</c>: the file, or the export handed to a worker (the stored run's rows are reused).</summary>
    public async Task<ExportOutcome> ExportStoredRunOrQueueAsync(string reportId, string runId, string? format, ReportExportOptions options, ReportsCaller caller, CancellationToken ct = default)
    {
        format ??= "";
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Run);
        var stored = await RequireStoredRunAsync(reportId, runId, ct);
        if (!_exporters.ContainsKey(format) && CachedFileOf(stored, format, options) == null)
        {
            if (stored.Data == null) throw ReportException.Of("not_found", "the rows of this run were not kept, so it cannot be exported; run the report again");
            var parameters = stored.Params.ToDictionary(p => p.Key, p => Js.Plain(p.Value));
            return new ExportOutcome(null, await QueueExportAsync(def, format, parameters, stored.TimeZone, options, runId, caller, ct));
        }
        return new ExportOutcome(await ExportStoredRunAsync(reportId, runId, format, options, caller, ct), null);
    }

    /// <summary>The file of a stored run in <paramref name="format"/> that is already made (a worker may have made it in a format this process lacks).</summary>
    private static ReportFile? CachedFileOf(StoredRun stored, string format, ReportExportOptions options) =>
        options.Dataset != null || options.Block != null ? null : stored.Files.FirstOrDefault(f => f.Format == format);

    // ------------------------------------------------------------ failing and processing

    private async Task PublishAsync(string type, object data, string? userId)
    {
        if ((_services.GetService(typeof(IQdEventBus)) as IQdEventBus).ForSource(ReportsEvents.Source) is not { } bus) return;
        try
        {
            await bus.PublishAsync(type, data, userId == null ? null : QdEventAudience.User(userId));
        }
        catch (Exception ex)
        {
            Warn($"publishing {type} failed", ex);
        }
    }

    /// <summary>Ends a handed-off run as <c>failed</c> with the reason (the row keeps what it has) and tells the user.</summary>
    private async Task FailWorkAsync(string runId, Exception err)
    {
        try
        {
            var stored = await Store.GetRunAsync(runId);
            if (stored == null) return;
            var code = err is ReportException re ? re.Code : "run_failed";
            var work = stored.Summary.Work ?? new ReportWork { Kind = "export", Params = stored.Params, TimeZone = stored.TimeZone, QueuedAt = stored.StartedAt };
            work.Error = new ReportWorkError { Code = code, Message = err.Message };
            stored.Status = "failed";
            stored.Summary.Work = work;
            await Store.ReplaceRunAsync(stored);
            if (work.Kind == "export") await PublishAsync(ExportFailedEvent, new { runId, reportId = stored.ReportId, format = work.Format, user = work.User, error = err.Message }, work.UserId);
        }
        catch (Exception e)
        {
            Warn($"marking run {runId} failed", e);
        }
    }

    /// <summary>
    /// One look at the work handed to this process: takes the queued runs it can do (one at a time), and ends the ones nobody can finish
    /// (<c>running</c> of a worker that stopped, <c>queued</c> for too long). Returns how many it did. The poll loop calls it.
    /// </summary>
    public async Task<int> ProcessWorkAsync(CancellationToken ct = default)
    {
        if (!IsWorker || !await _processing.WaitAsync(0, ct)) return 0;
        var done = 0;
        try
        {
            var now = Now;
            var staleRunning = TimeSpan.FromSeconds(Settings.TimeoutSeconds + 60);
            foreach (var item in await Store.ListWorkAsync(["queued", "running"], 50, ct))
            {
                var work = item.Summary.Work;
                if (work == null) continue;
                var age = now - DateTimeOffset.Parse(item.StartedAt, null, System.Globalization.DateTimeStyles.AssumeUniversal);
                if (item.Status == "running")
                {
                    if (age > staleRunning + QueueTimeout) await FailWorkAsync(item.Id, ReportException.Of("interrupted", "the worker stopped before the run finished"));
                    continue;
                }
                if (age > QueueTimeout)
                {
                    await FailWorkAsync(item.Id, ReportException.Of("no_worker", "no worker took the run in time"));
                    continue;
                }
                if (!await CanDoAsync(work, ct)) continue;
                if (!await Store.ClaimRunAsync(item.Id, WorkerId, ct)) continue;
                try
                {
                    await RunWorkAsync(item.Id, work, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Warn($"run {item.Id} handed to the worker", ex);
                }
                done++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Warn("looking for handed-off work failed", ex);
        }
        finally
        {
            _processing.Release();
        }
        return done;
    }

    private async Task<bool> CanDoAsync(ReportWork work, CancellationToken ct)
    {
        if (work.Kind == "export") return !string.IsNullOrEmpty(work.Format) && _exporters.ContainsKey(work.Format);
        var schedule = work.ScheduleId == null ? null : await Store.GetScheduleAsync(work.ScheduleId, ct);
        return schedule == null || schedule.Formats.All(_exporters.ContainsKey);
    }

    private async Task RunWorkAsync(string runId, ReportWork work, CancellationToken ct)
    {
        try
        {
            if (work.Kind == "schedule")
            {
                await RunHandedScheduleAsync(runId, work, ct);
                return;
            }
            var stored = (await Store.GetRunAsync(runId, ct))!;
            var def = await FindDefinitionAsync(stored.ReportId, ct) ?? throw ReportException.Of("not_found", $"the report \"{stored.ReportId}\" does not exist");
            var format = work.Format!;
            var caller = ReportsCaller.System(work.User);
            ReportRun run;
            if (work.SourceRunId != null)
            {
                // An export of a stored run: its rows, not another query
                var source = await Store.GetRunAsync(work.SourceRunId, ct);
                if (source == null || source.Data == null) throw ReportException.Of("not_found", "the rows of the run to export were not kept");
                run = source.ToRun();
                run.Id = runId;
                run.Trigger = "export";
                run.Files = [];
                await ReplaceWithWorkAsync(run, work, "running", ct);
            }
            else
            {
                var parameters = work.Params.ToDictionary(p => p.Key, p => Js.Plain(p.Value));
                run = await ExecuteAsync(def, parameters, work.TimeZone, caller, new ExecuteOptions("export", false, true, null, runId), ct);
                // Stays running until the file exists: a poll must not see done without its file
                await ReplaceWithWorkAsync(run, work, run.Status == "failed" ? run.Status : "running", ct);
                if (run.Status == "failed") throw new ReportException(500, "run_failed", $"the run failed: {run.Datasets.Values.FirstOrDefault(d => d.Error != null)?.Error?.Message ?? "no dataset ran"}");
            }
            var file = await MakeFileAsync(run, def, format, ReportsHttp.Options(work.Dataset, work.Block, work.Separator), true, ct);
            // The file exists: now the run takes its final status (completed/partial) with the file
            await ReplaceWithWorkAsync(run, work, run.Status, ct);
            await AuditAsync("reports.export", caller, $"reports:report/{def.Id}", $"Report exported as {format} by the worker", new() { ["format"] = format, ["runId"] = runId });
            await PublishAsync(ExportReadyEvent, new { runId, reportId = def.Id, format, user = work.User, name = file.Name }, work.UserId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await FailWorkAsync(runId, ex);
        }
    }

    private async Task ReplaceWithWorkAsync(ReportRun run, ReportWork work, string status, CancellationToken ct)
    {
        var stored = StoredRun.From(run, true);
        stored.Status = status;
        stored.Summary.Work = work;
        await Store.ReplaceRunAsync(stored, ct);
    }

    /// <summary>Triggers the schedule's job so its history and logs are the job's; the job takes the handed run id.</summary>
    private async Task RunHandedScheduleAsync(string runId, ReportWork work, CancellationToken ct)
    {
        var scheduleId = work.ScheduleId!;
        var jobId = ScheduleJobId(scheduleId);
        bool known;
        lock (_jobsGate) known = _jobs.ContainsKey(scheduleId);
        if (known && _services.GetService(typeof(IQdJobManager)) is IQdJobManager manager)
        {
            _handedRuns[scheduleId] = runId;
            try
            {
                await manager.TriggerAsync(jobId, ct);
                return;
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("already running", StringComparison.OrdinalIgnoreCase))
            {
                _handedRuns.TryRemove(scheduleId, out _);
                throw ReportException.Of("schedule_running", "the schedule is already running");
            }
            catch (KeyNotFoundException)
            {
                _handedRuns.TryRemove(scheduleId, out _);
            }
            catch
            {
                _handedRuns.TryRemove(scheduleId, out _);
                throw;
            }
        }
        // No job here (the schedule is new and not loaded yet): run it inline with the handed run id
        await RunScheduleAsync(scheduleId, runId, ct);
    }

    /// <summary>The run id handed to this schedule's job, taken once when the job starts.</summary>
    internal string? TakeHandedRun(string scheduleId) => _handedRuns.TryRemove(scheduleId, out var id) ? id : null;

    // ------------------------------------------------------------ the status of a handed-off run

    private static RunStatusView StatusOf(StoredRun stored)
    {
        var work = stored.Summary.Work;
        var view = new RunStatusView { RunId = stored.Id, ReportId = stored.ReportId, Kind = work?.Kind ?? "run", Format = string.IsNullOrEmpty(work?.Format) ? null : work.Format, QueuedAt = work?.QueuedAt is { Length: > 0 } q ? q : stored.StartedAt };
        switch (stored.Status)
        {
            case "queued":
                view.Status = "queued";
                break;
            case "running":
                view.Status = "running";
                break;
            case "failed":
                view.Status = "failed";
                view.Error = work?.Error ?? new ReportWorkError { Code = "run_failed", Message = $"the run failed: {stored.Summary.Datasets.Values.FirstOrDefault(d => d.Error != null)?.Error?.Message ?? "no dataset ran"}" };
                break;
            default:
                view.Status = "done";
                break;
        }
        return view;
    }

    /// <summary><c>GET /reports/runs/{runId}</c>: a run's progress; a finished export carries its signed link once the file is in this process's files directory.</summary>
    public async Task<RunStatusView> RunStatusAsync(string runId, ReportsCaller caller, CancellationToken ct = default)
    {
        var stored = SafeId.IsMatch(runId) ? await Store.GetRunAsync(runId, ct) : null;
        var def = stored != null ? await FindDefinitionAsync(stored.ReportId, ct) : null;
        if (stored == null || def == null) throw ReportException.Of("not_found", $"the run \"{runId}\" does not exist");
        RequireAccess(def, caller, ReportsPermissions.Read);
        return await WithFileAsync(StatusOf(stored), stored, ct);
    }

    private async Task<RunStatusView> WithFileAsync(RunStatusView view, StoredRun stored, CancellationToken ct)
    {
        if (view.Status != "done" || view.Kind != "export" || view.Format == null) return view;
        var made = stored.Files.FirstOrDefault(f => f.Format == view.Format);
        if (made == null || await ReadFileAsync(stored.Id, made.Name, ct) == null)
        {
            view.Status = "failed";
            view.Error = new ReportWorkError { Code = "file_unavailable", Message = "the worker made the file, but it is not in this server's files directory (the API and the worker must share the same filesDir)" };
            return view;
        }
        var hours = Math.Min(24, Settings.RunRetentionDays * 24);
        var expiry = (long)Math.Floor(Now.ToUnixTimeMilliseconds() / 1000.0 + hours * 3600);
        view.File = new RunStatusFile { Format = view.Format, Name = made.Name, Size = made.Size, Url = LinkUrl(MakeToken(stored.Id, view.Format, expiry)), ExpiresAt = Js.IsoDate(expiry * 1000) };
        return view;
    }

    /// <summary>Waits for a run handed to a worker to end (polling its row), up to <paramref name="timeout"/>; the last status when it did not end. <paramref name="onTick"/> sees every look.</summary>
    public async Task<RunStatusView> WaitForRunAsync(string runId, ReportsCaller caller, TimeSpan timeout, Action<RunStatusView>? onTick = null, CancellationToken ct = default)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        for (; ; )
        {
            var view = await RunStatusAsync(runId, caller, ct);
            onTick?.Invoke(view);
            if (view.Status is "done" or "failed" || DateTimeOffset.UtcNow >= until) return view;
            await Task.Delay(Math.Max(1, _options.WaitPollMilliseconds), ct);
        }
    }
}
