using System.Text.Json;
using System.Text.Json.Nodes;
using Cronos;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Plugin.Messaging;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>The job of a schedule (<c>reports:schedule:&lt;id&gt;</c>): runs it; a failed run (not a partial one) or a failed delivery fails the job.</summary>
internal sealed class ReportScheduleJob(ReportsService service, string scheduleId) : ICliJob
{
    public async Task ExecuteAsync(ICliJobExecutionContext context, CancellationToken cancellationToken)
    {
        var run = await service.RunScheduleAsync(scheduleId, service.TakeHandedRun(scheduleId), cancellationToken);
        context.Properties["runId"] = run.Id;
        context.Properties["status"] = run.Status;
        context.Logger.Info($"Report {run.ReportId} ran: {run.Status}");
    }
}

public sealed partial class ReportsService
{
    public const string SchedulesChangedEvent = "reports.schedules.changed";
    public const string DeliveryTemplate = "reports.run.delivered";

    private readonly Dictionary<string, string> _jobs = [];
    private readonly object _jobsGate = new();
    private ICliMessaging? _templatesFor;

    public static string ScheduleJobId(string scheduleId) => $"reports:schedule:{scheduleId}";

    private ICliJobRegistry? Registry => _services.GetService(typeof(ICliJobRegistry)) as ICliJobRegistry;
    private ICliMessaging? Messaging() => _services.GetService(typeof(ICliMessaging)) as ICliMessaging;

    public bool HasScheduler => Registry != null;

    private ICliJobRegistry RequireJobs() => Registry ?? throw ReportException.Of("jobs_unavailable", "schedules need the jobs plugin");

    private static ReportException BadField(string message, string field) => ReportException.Of("invalid_definition", message, ("path", field));

    private async Task<ReportSchedule> ValidateScheduleAsync(ReportDefinition def, JsonObject body, ReportSchedule? current)
    {
        var name = ((string?)body["name"] ?? current?.Name ?? "").Trim();
        if (name == "" || name.Length > 200) throw BadField("name is required (up to 200 characters)", "name");
        var cron = ((string?)body["cron"] ?? current?.Cron ?? "").Trim();
        if (cron.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length != 5) throw BadField("cron needs five fields (minute hour day month weekday)", "cron");
        try
        {
            CronExpression.Parse(cron, CronFormat.Standard);
        }
        catch (CronFormatException)
        {
            throw BadField("cron is not a valid expression", "cron");
        }
        var timeZone = (string?)body["timeZone"] ?? current?.TimeZone ?? "UTC";
        if (!ReportsTime.IsValidTimeZone(timeZone)) throw BadField($"unknown time zone \"{timeZone}\"", "timeZone");
        Dictionary<string, object?> parameters;
        if (body["params"] != null)
        {
            if (body["params"] is not JsonObject) throw BadField("params must be an object", "params");
            parameters = ParamsOf(body["params"]);
        }
        else parameters = current?.Params ?? [];
        ReportsParameters.Resolve(def.Parameters, parameters, timeZone, Now.ToUnixTimeMilliseconds());
        List<string> formats;
        if (body["formats"] != null)
        {
            if (body["formats"] is not JsonArray fa || fa.Count == 0 || fa.Any(f => f is not JsonValue v || !v.TryGetValue<string>(out _))) throw BadField("formats must be a list of format names", "formats");
            formats = fa.Select(f => (string)f!).ToList();
        }
        else formats = current?.Formats ?? ["html"];
        // A format only a worker has is allowed: the worker makes the schedule's files
        var workers = formats.Any(f => !_exporters.ContainsKey(f)) ? await LiveWorkerFormatsAsync() : [];
        foreach (var f in formats)
            if (!_exporters.ContainsKey(f) && !workers.Contains(f)) throw ReportException.Of("format_unavailable", HasScheduler ? NoWorker(f) : $"the format \"{f}\" is not available", ("format", f));
        ScheduleDelivery? delivery = null;
        var hasDelivery = body.ContainsKey("delivery");
        var raw = hasDelivery ? body["delivery"] : null;
        if (!hasDelivery) delivery = current?.Delivery;
        else if (raw != null)
        {
            var kind = (string?)raw["kind"];
            if (kind == "hook") delivery = new ScheduleDelivery { Kind = "hook" };
            else if (kind == "messaging")
            {
                var channel = (string?)raw["channel"];
                if (channel is not ("email" or "sms" or "push" or "chat")) throw BadField("channel is email, sms, push or chat", "delivery.channel");
                if (raw["to"] is not JsonArray to || to.Count is 0 or > 100 || to.Any(t => t is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s)))
                    throw BadField("to needs one to 100 recipients (addresses or user:<id>)", "delivery.to");
                delivery = new ScheduleDelivery { Kind = "messaging", Channel = channel, To = to.Select(t => ((string)t!).Trim()).ToList(), Attach = raw["attach"] is JsonValue a && a.TryGetValue<bool>(out var ab) && ab };
            }
            else throw BadField("delivery.kind is messaging or hook", "delivery.kind");
        }
        var enabled = body["enabled"] == null ? current?.Enabled ?? true : body["enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var eb) && eb;
        return new ReportSchedule { Name = name, Cron = cron, TimeZone = timeZone, Params = parameters, Formats = formats, Delivery = delivery, Enabled = enabled };
    }

    public async Task<List<ReportSchedule>> ListSchedulesAsync(string reportId, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Schedule);
        RequireJobs();
        return [.. await Store.ListSchedulesAsync(reportId, ct)];
    }

    public async Task<ReportSchedule> CreateScheduleAsync(string reportId, JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Schedule);
        RequireJobs();
        var schedule = await ValidateScheduleAsync(def, body as JsonObject ?? [], null);
        var now = Iso(Now);
        schedule.Id = Guid.NewGuid().ToString();
        schedule.ReportId = reportId;
        schedule.CreatedAt = now;
        schedule.UpdatedAt = now;
        await Store.SaveScheduleAsync(schedule, ct);
        SyncJob(schedule);
        await AuditAsync("reports.schedule.create", caller, $"reports:schedule/{schedule.Id}", $"Schedule created: {schedule.Name}", new() { ["reportId"] = reportId, ["cron"] = schedule.Cron });
        await PublishChangedAsync();
        return schedule;
    }

    public async Task<ReportSchedule> UpdateScheduleAsync(string reportId, string scheduleId, JsonNode? body, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Schedule);
        RequireJobs();
        var current = await RequireScheduleAsync(reportId, scheduleId, ct);
        var fields = await ValidateScheduleAsync(def, body as JsonObject ?? [], current);
        var schedule = new ReportSchedule
        {
            Id = current.Id, ReportId = current.ReportId, Name = fields.Name, Cron = fields.Cron, TimeZone = fields.TimeZone, Params = fields.Params, Formats = fields.Formats,
            Delivery = fields.Delivery, Enabled = fields.Enabled, LastRunAt = current.LastRunAt, LastRunId = current.LastRunId, LastStatus = current.LastStatus, CreatedAt = current.CreatedAt, UpdatedAt = Iso(Now),
        };
        await Store.SaveScheduleAsync(schedule, ct);
        SyncJob(schedule);
        await AuditAsync("reports.schedule.update", caller, $"reports:schedule/{scheduleId}", $"Schedule updated: {schedule.Name}", new() { ["reportId"] = reportId });
        await PublishChangedAsync();
        return schedule;
    }

    public async Task DeleteScheduleAsync(string reportId, string scheduleId, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Schedule);
        RequireJobs();
        var current = await RequireScheduleAsync(reportId, scheduleId, ct);
        await Store.DeleteScheduleAsync(scheduleId, ct);
        UnregisterJob(scheduleId);
        await AuditAsync("reports.schedule.delete", caller, $"reports:schedule/{scheduleId}", $"Schedule deleted: {current.Name}", new() { ["reportId"] = reportId });
        await PublishChangedAsync();
    }

    /// <summary>
    /// Runs a schedule now. A process that does not run the background work, or lacks a format of the schedule that a live worker has, hands the
    /// run to the worker (a <c>queued</c> run, contract section 18) and answers the queued run.
    /// </summary>
    public async Task<ScheduleRunOutcome> RunScheduleNowAsync(string reportId, string scheduleId, ReportsCaller caller, CancellationToken ct = default)
    {
        var def = await RequireDefinitionAsync(reportId, ct);
        RequireAccess(def, caller, ReportsPermissions.Schedule);
        RequireJobs();
        var schedule = await RequireScheduleAsync(reportId, scheduleId, ct);
        var missing = schedule.Formats.Where(f => !_exporters.ContainsKey(f)).ToList();
        var handOff = !_options.Background;
        if (!handOff && missing.Count > 0)
        {
            var workers = await LiveWorkerFormatsAsync(ct);
            var lacking = missing.Where(f => !workers.Contains(f)).ToList();
            if (lacking.Count > 0) throw ReportException.Of("format_unavailable", NoWorker(lacking[0]), ("format", lacking[0]));
            handOff = true;
        }
        await AuditAsync("reports.schedule.run", caller, $"reports:schedule/{scheduleId}", handOff ? "Schedule run now (handed to the worker)" : "Schedule run now", handOff ? new() { ["reportId"] = reportId, ["queued"] = true } : new() { ["reportId"] = reportId });
        if (!handOff) return new ScheduleRunOutcome(await RunScheduleAsync(scheduleId, ct), null);
        var queued = await QueueRunAsync(def, "schedule", new ReportWork { Kind = "schedule", ScheduleId = scheduleId, Params = new Dictionary<string, object?>(schedule.Params), TimeZone = schedule.TimeZone }, caller, ct);
        queued.Job = ScheduleJobId(scheduleId);
        return new ScheduleRunOutcome(null, queued);
    }

    private async Task<ReportSchedule> RequireScheduleAsync(string reportId, string scheduleId, CancellationToken ct)
    {
        var s = await Store.GetScheduleAsync(scheduleId, ct);
        return s == null || s.ReportId != reportId ? throw ReportException.Of("not_found", $"the schedule \"{scheduleId}\" does not exist") : s;
    }

    /// <summary>Runs a schedule: the report with the schedule's parameters (presets resolved now in its time zone), its files, then the delivery.</summary>
    public Task<ReportRun> RunScheduleAsync(string scheduleId, CancellationToken ct = default) => RunScheduleAsync(scheduleId, null, ct);

    /// <summary>Runs a schedule; with <paramref name="handedRunId"/> the run is the one handed to this worker (it ends that row, and a failure ends it <c>failed</c>).</summary>
    public async Task<ReportRun> RunScheduleAsync(string scheduleId, string? handedRunId, CancellationToken ct)
    {
        try
        {
            return await RunScheduleCoreAsync(scheduleId, handedRunId, ct);
        }
        catch (Exception ex) when (handedRunId != null && ex is not OperationCanceledException)
        {
            await FailWorkAsync(handedRunId, ex);
            throw;
        }
    }

    private async Task<ReportRun> RunScheduleCoreAsync(string scheduleId, string? handedRunId, CancellationToken ct)
    {
        var s = await Store.GetScheduleAsync(scheduleId, ct) ?? throw ReportException.Of("not_found", $"the schedule \"{scheduleId}\" does not exist");
        var def = await FindDefinitionAsync(s.ReportId, ct);
        async Task Finish(ReportRun? run, string status)
        {
            // the schedule as it is now: it may have been edited while the run took its time
            var latest = await Store.GetScheduleAsync(scheduleId, ct) ?? s;
            latest.LastRunAt = run?.StartedAt ?? Iso(Now);
            latest.LastRunId = run?.Id;
            latest.LastStatus = status;
            await Store.SaveScheduleAsync(latest, ct);
        }
        if (def == null)
        {
            await Finish(null, "failed");
            throw ReportException.Of("not_found", $"the report \"{s.ReportId}\" of the schedule does not exist");
        }
        var caller = ReportsCaller.System($"schedule:{s.Name}");
        var run = await ExecuteAsync(def, s.Params, s.TimeZone, caller, new ExecuteOptions("schedule", true, true, null, handedRunId, handedRunId != null), ct);
        if (run.Status == "failed")
        {
            await Finish(run, "failed");
            throw new ReportException(500, "run_failed", $"the run failed: {run.Datasets.Values.FirstOrDefault(d => d.Error != null)?.Error?.Message ?? "no dataset ran"}");
        }
        var files = new List<DeliveredFile>();
        foreach (var format in s.Formats)
        {
            var file = await MakeFileAsync(run, def, format, new ReportExportOptions(), true, ct);
            var token = MakeToken(run.Id, format, Now.ToUnixTimeMilliseconds() / 1000 + Settings.RunRetentionDays * 86400L);
            files.Add(new DeliveredFile { Format = format, Name = file.Name, Size = file.Bytes.Length, ContentType = file.ContentType, Bytes = file.Bytes, Url = LinkUrl(token) });
        }
        try
        {
            await DeliverAsync(run, files, s, def, ct);
        }
        catch (Exception ex)
        {
            await Finish(run, "delivery_failed");
            throw new ReportException(502, "delivery_failed", $"the run was stored but its delivery failed: {ex.Message}");
        }
        await Finish(run, run.Status);
        return run;
    }

    private async Task DeliverAsync(ReportRun run, List<DeliveredFile> files, ReportSchedule schedule, ReportDefinition def, CancellationToken ct)
    {
        var d = schedule.Delivery;
        if (d == null) return;
        if (d.Kind == "hook")
        {
            if (_delivery == null) throw new InvalidOperationException("no delivery hook is registered (UseDelivery)");
            await _delivery.DeliverAsync(run, files, schedule, ct);
            return;
        }
        var messaging = Messaging() ?? throw new InvalidOperationException("the messaging plugin is not loaded");
        EnsureTemplates(messaging);
        var attach = d.Attach == true && messaging.SupportsAttachments(d.Channel!);
        // Without a request, links need PublicBaseUrl: files are attached when possible, else the text has no links
        var linkable = CanLink;
        if (!attach && !linkable) WarnOnce("links", "scheduled deliveries need PublicBaseUrl to link files: the messages are sent without download links");
        var stats = new JsonArray();
        foreach (var b in def.Blocks.Where(b => b.Type == "stat"))
        {
            run.Stats.TryGetValue(b.Id, out var st);
            // formatted with the column's format and currency (a currency stat shows its currency), in the run's time zone
            var column = b.Dataset != null && run.Datasets.TryGetValue(b.Dataset, out var ds) ? ds.Columns.FirstOrDefault(c => c.Key == b.Value) : null;
            stats.Add(new JsonObject { ["label"] = b.Label ?? b.Title ?? b.Id, ["value"] = ReportsFormat.Stat(st?.Value, b, b.Dataset != null ? run.Datasets.GetValueOrDefault(b.Dataset) : null, column, run.TimeZone) });
        }
        var data = new JsonObject
        {
            ["report"] = new JsonObject { ["id"] = def.Id, ["title"] = def.Title },
            ["run"] = new JsonObject { ["id"] = run.Id, ["date"] = ReportsTime.FileStamp(DateTimeOffset.Parse(run.StartedAt, null, System.Globalization.DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds(), run.TimeZone)[..10], ["startedAt"] = run.StartedAt, ["status"] = run.Status, ["timeZone"] = run.TimeZone },
            ["stats"] = stats,
            ["files"] = new JsonArray(files.Select(f => (JsonNode)new JsonObject { ["format"] = f.Format, ["name"] = f.Name, ["size"] = f.Size, ["url"] = attach || !linkable ? "" : f.Url }).ToArray()),
            ["attached"] = attach,
        };
        var attachments = attach ? files.Select(f => new AttachmentInput { Name = f.Name, ContentType = f.ContentType.Split(';')[0], Content = f.Bytes }).ToList() : null;
        SendInput Make() => new() { Channel = d.Channel, Template = DeliveryTemplate, Data = (JsonObject)data.DeepClone(), Attachments = attachments, TimeZone = run.TimeZone };
        var addresses = (d.To ?? []).Where(t => !t.StartsWith("user:", StringComparison.Ordinal)).ToList();
        var users = (d.To ?? []).Where(t => t.StartsWith("user:", StringComparison.Ordinal)).Select(t => t[5..]).ToList();
        if (addresses.Count > 0)
        {
            var m = Make();
            m.To = addresses;
            await messaging.SendAsync(m, MessagingCaller.System, ct);
        }
        foreach (var userId in users)
        {
            var m = Make();
            m.UserId = userId;
            await messaging.SendAsync(m, MessagingCaller.System, ct);
        }
    }

    /// <summary>The default templates of <c>reports.run.delivered</c> (an admin's override wins), added once per messaging service.</summary>
    private void EnsureTemplates(ICliMessaging messaging)
    {
        if (ReferenceEquals(_templatesFor, messaging)) return;
        const string list = "{{#each stats}}- {{ this.label }}: {{ this.value }}\n{{/each}}";
        const string files = "{{#each files}}- {{ this.name }}{{#if this.url}}: {{ this.url }}{{/if}}\n{{/each}}";
        var text = $"{{{{ report.title }}}} — {{{{ run.date }}}}\n\n{list}\n{files}";
        messaging.RegisterTemplate(new TemplateDefault(DeliveryTemplate, "email", text, "en", "{{ report.title }} — {{ run.date }}",
            "<h2>{{ report.title }}</h2><p>{{ run.date }}</p><ul>{{#each stats}}<li>{{ this.label }}: <b>{{ this.value }}</b></li>{{/each}}</ul><ul>{{#each files}}<li>{{ this.name }}{{#if this.url}}: {{ this.url }}{{/if}}</li>{{/each}}</ul>"));
        messaging.RegisterTemplate(new TemplateDefault(DeliveryTemplate, "chat", text));
        _templatesFor = messaging;
    }

    // ------------------------------------------------------------ schedule jobs

    private void SyncJob(ReportSchedule s)
    {
        var registry = Registry;
        if (registry == null || !_options.Background) return;
        var id = ScheduleJobId(s.Id);
        string? known;
        lock (_jobsGate) known = _jobs.GetValueOrDefault(s.Id);
        var state = $"{s.Cron}|{s.Enabled}|{s.TimeZone}";
        if (known == state) return;
        try
        {
            if (known == null)
            {
                if (registry.IsRegistered(id)) registry.Unregister(id);
                registry.Register(new ReportScheduleJob(this, s.Id), new CliJobOptions
                {
                    Id = id, Name = $"Reports: {s.Name}", Description = $"Runs the report {s.ReportId} ({s.Cron})", Group = "reports", Tags = ["reports", $"report:{s.ReportId}"],
                    Schedule = s.Cron, TimeZone = s.TimeZone, MaxRetries = 0, OverlapPolicy = JobOverlapPolicy.Skip, Enabled = s.Enabled,
                });
            }
            else
            {
                var old = known.Split('|');
                var manager = _services.GetService(typeof(ICliJobManager)) as ICliJobManager;
                if (old[0] != s.Cron || old[2] != s.TimeZone)
                {
                    // the job's options change in place; a manager that cannot is given a new job
                    try
                    {
                        manager?.UpdateAsync(id, o =>
                        {
                            o.Schedule = s.Cron;
                            o.TimeZone = s.TimeZone;
                        }, CancellationToken.None).GetAwaiter().GetResult();
                    }
                    catch (NotSupportedException)
                    {
                        registry.Unregister(id);
                        registry.Register(new ReportScheduleJob(this, s.Id), new CliJobOptions { Id = id, Name = $"Reports: {s.Name}", Group = "reports", Tags = ["reports", $"report:{s.ReportId}"], Schedule = s.Cron, TimeZone = s.TimeZone, MaxRetries = 0, OverlapPolicy = JobOverlapPolicy.Skip, Enabled = s.Enabled });
                    }
                }
                if (old[1] != s.Enabled.ToString() && manager != null)
                {
                    try
                    {
                        if (s.Enabled) manager.ResumeAsync(id, CancellationToken.None).GetAwaiter().GetResult();
                        else manager.PauseAsync(id, CancellationToken.None).GetAwaiter().GetResult();
                    }
                    catch (InvalidOperationException)
                    {
                        // already in that state
                    }
                }
            }
            lock (_jobsGate) _jobs[s.Id] = state;
        }
        catch (Exception ex)
        {
            Warn($"registering job {id}", ex);
        }
    }

    private void UnregisterJob(string scheduleId)
    {
        bool had;
        lock (_jobsGate) had = _jobs.Remove(scheduleId);
        if (had) Registry?.Unregister(ScheduleJobId(scheduleId));
    }

    /// <summary>Registers the jobs of the stored schedules and removes those of schedules that are gone (start, every 5 minutes, on <c>reports.schedules.changed</c>).</summary>
    public async Task SyncJobsAsync(CancellationToken ct = default)
    {
        if (Registry == null || !_options.Background) return;
        var schedules = await Store.ListSchedulesAsync(null, ct);
        var ids = schedules.Select(s => s.Id).ToHashSet();
        string[] known;
        lock (_jobsGate) known = [.. _jobs.Keys];
        foreach (var id in known.Where(id => !ids.Contains(id))) UnregisterJob(id);
        foreach (var s in schedules) SyncJob(s);
    }

    private async Task PublishChangedAsync()
    {
        if ((_services.GetService(typeof(ICliEventBus)) as ICliEventBus).ForSource(ReportsEvents.Source) is not { } bus) return;
        try
        {
            await bus.PublishAsync(SchedulesChangedEvent, new Dictionary<string, object?>());
        }
        catch (Exception ex)
        {
            Warn("publishing the schedules change failed", ex);
        }
    }

    // ------------------------------------------------------------ lifecycle

    /// <summary>Deletes the runs (and their files) older than the retention.</summary>
    public async Task<int> CleanupAsync(CancellationToken ct = default)
    {
        var cutoff = Iso(Now.AddDays(-Settings.RunRetentionDays));
        var ids = await Store.DeleteRunsAsync(cutoff, null, ct);
        RemoveRunFiles(ids);
        return ids.Count;
    }

    internal IDisposable? SubscribeSchedules(ICliEventBus bus) =>
        Registry == null || !_options.Background ? null : bus.ForSource(ReportsEvents.Source)!.Subscribe(SchedulesChangedEvent, async (_, ct) =>
        {
            try
            {
                await SyncJobsAsync(ct);
            }
            catch (Exception ex)
            {
                Warn("reloading schedules failed", ex);
            }
        }, new CliEventSubscribeOptions { Title = "Reloads the report schedules", System = true });

    internal void LogWarning(string message, Exception? ex) => Warn(message, ex);
}
