using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Controllers;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Insights;
using Qodalis.Cli.Abstractions.Jobs;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Jobs;

/// <summary>
/// REST API controller for managing jobs (list, trigger, pause, resume, stop, cancel, update, history, deleting runs), through the
/// registered <see cref="ICliJobManager"/>.
/// </summary>
[ApiController]
[Route("api/v1/qcli/jobs")]
public class CliJobsController : ControllerBase
{
    private readonly ICliJobManager _jobs;
    private readonly ICliEventBus? _eventBus;

    /// <summary>
    /// Initializes a new instance of the <see cref="CliJobsController"/> class.
    /// </summary>
    /// <param name="jobs">The job manager (by default the in-process scheduler).</param>
    /// <param name="eventBus">Publishes <c>job:triggered</c>, <c>job:updated</c> and <c>job:runs-deleted</c>.</param>
    public CliJobsController(ICliJobManager jobs, ICliEventBus? eventBus = null)
    {
        _jobs = jobs;
        _eventBus = eventBus.ForSource(JobsEvents.Source);
    }

    private JobEvents Events => new(_eventBus, HttpContext?.GetCliPrincipal()?.UserName);

    /// <summary>
    /// Lists the jobs with their current status and configuration; with <paramref name="tag"/> (repeated or
    /// comma-separated) only those that have every tag, ignoring case.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> ListJobs([FromQuery] string[]? tag = null, [FromQuery] string? q = null, [FromQuery] string? search = null,
        [FromQuery] string? status = null, [FromQuery] string? group = null, CancellationToken ct = default)
    {
        var paged = CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        var tags = CliJobTags.FromQuery(tag);
        var jobs = await _jobs.GetJobsAsync(ct);
        if (!paged) return Ok(jobs.Where(j => CliJobTags.HasAll(j.Tags, tags.ToList())).Select(MapJobDto));
        // paged: the same filters as the executions (`q` or `search`, `status` as a job state, `tag`, `group`); by name
        if (!string.IsNullOrEmpty(status) && !CliJobFilter.IsJobState(status))
            return BadRequest(new { error = "status must be one of: all, active, running, paused, stopped, failing", code = "INVALID_QUERY" });
        var filter = CliJobFilter.From(string.IsNullOrEmpty(q) ? search : q, string.IsNullOrEmpty(status) ? null : status, group, tags.ToList());
        var found = jobs.Where(j => CliJobTags.HasAll(j.Tags, tags.ToList()) && (!filter.Any || filter.Matches(j)))
            .OrderBy(j => CliListPage.Key(j.Name ?? j.Id), StringComparer.Ordinal).ThenBy(j => j.Id, StringComparer.Ordinal).ToList();
        var result = CliListPage.Of(found, page, size);
        return Ok(new { items = result.Items.Select(MapJobDto), total = result.Total });
    }

    private static bool TryReadTime(string? raw, out DateTime? time)
    {
        time = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (!DateTimeOffset.TryParse(raw.Trim(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)) return false;
        time = parsed.UtcDateTime;
        return true;
    }

    /// <summary>A run status as it is written on the wire in <c>byStatus</c> and <c>runStatus</c>: <c>timed_out</c> for <c>TimedOut</c>, the lower-cased name otherwise.</summary>
    private static string RunStatusName(string name) => Enum.Parse<JobExecutionStatus>(name).ToWire();

    /// <summary>
    /// Counts for the filters of the jobs page, so no page loads every job: <c>{ total, byStatus, tags, groups }</c>. It takes the filters of the list
    /// (<c>q</c> or <c>search</c>, <c>status</c>, <c>tag</c>, <c>group</c>); each count ignores the filter it counts (the status counts ignore <c>status</c>,
    /// the tags ignore <c>tag</c>, the groups ignore <c>group</c>), and <c>total</c> honours all of them.
    /// </summary>
    [HttpGet("facets")]
    public async Task<IActionResult> GetFacets([FromQuery] string[]? tag = null, [FromQuery] string? q = null, [FromQuery] string? search = null,
        [FromQuery] string? status = null, [FromQuery] string? group = null, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(status) && !CliJobFilter.IsJobState(status))
            return BadRequest(new { error = "status must be one of: all, active, running, paused, stopped, failing", code = "INVALID_QUERY" });
        var tags = CliJobTags.FromQuery(tag).ToList();
        var text = string.IsNullOrEmpty(q) ? search : q;
        var jobs = await _jobs.GetJobsAsync(ct);
        List<CliJobInfo> With(string? st, string? gr, IReadOnlyList<string> tg)
        {
            var filter = CliJobFilter.From(text, st, gr, tg);
            return [.. jobs.Where(j => !filter.Any || filter.Matches(j))];
        }

        var byStatus = new Dictionary<string, int>();
        foreach (var state in new[] { "active", "running", "paused", "stopped", "failing" }) byStatus[state] = With(state, group, tags).Count;
        var tagCounts = With(status, group, []).SelectMany(j => (j.Tags ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(t => t, StringComparer.OrdinalIgnoreCase).Select(g => new { tag = g.Key, count = g.Count() })
            .OrderBy(t => CliListPage.Key(t.tag), StringComparer.Ordinal).ThenBy(t => t.tag, StringComparer.Ordinal).ToList();
        var groupCounts = With(status, null, tags).Where(j => !string.IsNullOrWhiteSpace(j.Group))
            .GroupBy(j => j.Group!, StringComparer.OrdinalIgnoreCase).Select(g => new { group = g.Key, count = g.Count() })
            .OrderBy(g => CliListPage.Key(g.group), StringComparer.Ordinal).ThenBy(g => g.group, StringComparer.Ordinal).ToList();
        return Ok(new { total = With(status, group, tags).Count, byStatus, tags = tagCounts, groups = groupCounts });
    }

    /// <summary>
    /// Gets details of a specific job by ID.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpGet("{id}")]
    public async Task<IActionResult> GetJob(string id, CancellationToken ct = default)
    {
        var job = await _jobs.GetJobAsync(id, ct);
        return job == null ? JobNotFound() : Ok(MapJobDto(job));
    }

    /// <summary>
    /// Manually triggers a job for immediate execution.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpPost("{id}/trigger")]
    public Task<IActionResult> TriggerJob(string id, CancellationToken ct) =>
        RunAsync(async () =>
        {
            var paramValues = await ReadParamsAsync(ct);
            var queued = await _jobs.TriggerWithOutcomeAsync(id, paramValues, ct) == CliJobTriggerOutcome.Queued;
            await Events.TriggeredAsync(id);
            return new { message = queued ? "Job queued" : "Job triggered", queued };
        }, "JOB_ALREADY_RUNNING");

    /// <summary>The <c>params</c> of a trigger's body (<c>{ "params": { ... } }</c>); null when there is none. Anything but an object is refused with the field.</summary>
    private async Task<System.Text.Json.Nodes.JsonObject?> ReadParamsAsync(CancellationToken ct)
    {
        var request = HttpContext?.Request;
        if (request?.Body == null || request.ContentLength == 0) return null;
        System.Text.Json.Nodes.JsonNode? body;
        try
        {
            body = await System.Text.Json.Nodes.JsonNode.ParseAsync(request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            // an empty or unreadable body is a trigger without values
            return null;
        }
        if (body is not System.Text.Json.Nodes.JsonObject o || !o.ContainsKey("params")) return null;
        if (o["params"] is not System.Text.Json.Nodes.JsonObject values) throw new Qodalis.Cli.Parameters.ParameterValuesException("params", "params must be an object");
        return values;
    }

    /// <summary>
    /// Pauses a job, preventing further scheduled executions.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpPost("{id}/pause")]
    public Task<IActionResult> PauseJob(string id, CancellationToken ct) =>
        RunAsync(() => _jobs.PauseAsync(id, ct), "Job paused", "JOB_ALREADY_PAUSED");

    /// <summary>
    /// Resumes a previously paused job.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpPost("{id}/resume")]
    public Task<IActionResult> ResumeJob(string id, CancellationToken ct) =>
        RunAsync(() => _jobs.ResumeAsync(id, ct), "Job resumed", "JOB_NOT_PAUSED");

    /// <summary>
    /// Stops a job entirely, cancelling any running execution.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpPost("{id}/stop")]
    public Task<IActionResult> StopJob(string id, CancellationToken ct) =>
        RunAsync(() => _jobs.StopAsync(id, ct), "Job stopped", "JOB_CONFLICT");

    /// <summary>
    /// Cancels every running execution of a job and drops a queued run.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpPost("{id}/cancel")]
    public Task<IActionResult> CancelJob(string id, CancellationToken ct) =>
        RunAsync(() => _jobs.CancelAsync(id, ct), "Execution cancelled", "JOB_NOT_RUNNING");

    /// <summary>
    /// Updates the configuration of a job (schedule, retries, timeout, etc.).
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="request">The update request body.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpPut("{id}")]
    public async Task<IActionResult> UpdateJob(string id, [FromBody] UpdateJobRequest request, CancellationToken ct)
    {
        if (request.Schedule != null && request.Interval != null)
            return BadRequest(new { error = "Cannot provide both schedule and interval", code = "SCHEDULE_CONFLICT" });
        if (request.MaxConcurrentRuns is < 1)
            return BadRequest(new { error = "maxConcurrentRuns must be an integer of at least 1", code = "INVALID_VALUE" });
        if (request.TimeZone.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) &&
            (request.TimeZone.ValueKind != JsonValueKind.String || !CliJobScheduler.IsValidTimeZone(request.TimeZone.GetString())))
            return BadRequest(new { error = "Invalid time zone (an IANA name such as Europe/Chisinau)", code = "INVALID_TIME_ZONE" });
        IReadOnlyList<string>? tags = null;
        if (request.Tags.ValueKind != JsonValueKind.Undefined)
        {
            try
            {
                tags = ParseTags(request.Tags);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new { error = ex.Message, code = "INVALID_VALUE" });
            }
        }

        try
        {
            return await RunAsync(async () =>
            {
                await _jobs.UpdateAsync(id, options =>
                {
                    if (request.Description != null) options.Description = request.Description;
                    if (request.Group != null) options.Group = request.Group;
                    if (tags != null) options.Tags = tags;
                    if (request.TimeZone.ValueKind == JsonValueKind.Null) options.TimeZone = null;
                    else if (request.TimeZone.ValueKind == JsonValueKind.String) options.TimeZone = request.TimeZone.GetString();
                    if (request.Schedule != null) { options.Schedule = request.Schedule; options.Interval = null; }
                    if (request.Interval != null) { options.Interval = IntervalParser.Parse(request.Interval); options.Schedule = null; }
                    if (request.MaxRetries.HasValue) options.MaxRetries = request.MaxRetries.Value;
                    if (request.RetryDelay != null) options.RetryDelay = IntervalParser.Parse(request.RetryDelay);
                    if (request.RetryStrategy != null && Enum.TryParse<JobRetryStrategy>(request.RetryStrategy, true, out var strategy))
                        options.RetryStrategy = strategy;
                    if (request.Timeout != null) options.Timeout = IntervalParser.Parse(request.Timeout);
                    if (request.OverlapPolicy != null && Enum.TryParse<JobOverlapPolicy>(request.OverlapPolicy, true, out var policy))
                        options.OverlapPolicy = policy;
                    if (request.MaxConcurrentRuns.HasValue) options.MaxConcurrentRuns = request.MaxConcurrentRuns.Value;
                }, ct);
                await Events.UpdatedAsync(id);
            }, "Job updated", "JOB_CONFLICT");
        }
        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == nameof(CliJobOptions.MaxConcurrentRuns))
        {
            return BadRequest(new { error = "maxConcurrentRuns must be an integer of at least 1", code = "INVALID_VALUE" });
        }
        catch (ArgumentException ex) when (ex.ParamName == nameof(CliJobOptions.TimeZone))
        {
            return BadRequest(new { error = "Invalid time zone (an IANA name such as Europe/Chisinau)", code = "INVALID_TIME_ZONE" });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message, code = "INVALID_SCHEDULE" });
        }
    }

    /// <summary>
    /// Retrieves paginated execution history for a job, optionally filtered by status.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="limit">Maximum number of entries to return (capped at 100).</param>
    /// <param name="offset">Number of entries to skip for pagination.</param>
    /// <param name="status">Optional status filter (e.g., "completed", "failed").</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpGet("{id}/history")]
    public async Task<IActionResult> GetHistory(
        string id,
        [FromQuery] int limit = 20,
        [FromQuery] int offset = 0,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        if (await _jobs.GetJobAsync(id, ct) == null)
            return JobNotFound();

        limit = Math.Clamp(limit, 1, 100);
        offset = Math.Max(offset, 0);
        var (items, total) = await _jobs.GetExecutionsAsync(id, limit, offset, status, ct);

        return Ok(new
        {
            items = items.Select(e => new
            {
                id = e.Id,
                jobId = e.JobId,
                jobName = e.JobName,
                status = e.Status.ToWire(),
                startedAt = e.StartedAt,
                completedAt = e.CompletedAt,
                duration = e.Duration,
                error = e.Error,
                retryAttempt = e.RetryAttempt,
                logCount = e.LogEntryCount,
                properties = e.Properties,
            }),
            total,
            limit,
            offset,
        });
    }

    /// <summary>
    /// Lists executions across jobs, newest first: every job, the jobs named in <paramref name="job"/> (repeat it or
    /// separate ids with commas), or the jobs of a <paramref name="group"/> and/or with every <paramref name="tag"/>; optionally only those started
    /// <paramref name="since"/> a time (ISO 8601; without an offset it is UTC).
    /// </summary>
    [HttpGet("executions")]
    public async Task<IActionResult> GetExecutions(
        [FromQuery] string[]? job = null,
        [FromQuery] string? group = null,
        [FromQuery] string[]? tag = null,
        [FromQuery] int limit = 20,
        [FromQuery] int offset = 0,
        [FromQuery] string? status = null,
        [FromQuery] string? since = null,
        [FromQuery] string? search = null,
        [FromQuery] string? q = null,
        [FromQuery] string? until = null,
        [FromQuery] string[]? runStatus = null,
        [FromQuery] string? jobState = null,
        CancellationToken ct = default)
    {
        // a time that is not ISO 8601 is refused, not ignored
        if (!TryReadTime(since, out var sinceTime)) return BadRequest(new { error = "since must be an ISO 8601 date", code = "INVALID_QUERY", field = "since" });
        if (!TryReadTime(until, out var untilTime)) return BadRequest(new { error = "until must be an ISO 8601 date", code = "INVALID_QUERY", field = "until" });
        // paged (`page`, `size`): { items, total } newest first; without `page`, `limit` and `offset` as before
        var paged = CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        if (paged)
        {
            limit = size;
            offset = (page - 1) * size;
        }
        search = string.IsNullOrEmpty(q) ? search : q;
        // `runStatus` (repeatable or comma-separated) are run statuses, on the wire `running`, `completed`, `failed`, `cancelled` and `timed_out` (`timedout` is accepted too)
        var runStatuses = new List<string>();
        foreach (var raw in (runStatus ?? []).SelectMany(r => r.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        {
            string? known = JobExecutionStatusNames.TryParse(raw, out var parsed) ? parsed.ToString() : null;
            if (known == null)
                return BadRequest(new { error = $"runStatus must be one of: {string.Join(", ", Enum.GetNames<JobExecutionStatus>().Select(RunStatusName))}", code = "INVALID_QUERY", field = "runStatus" });
            runStatuses.Add(known);
        }
        // `status` is the run's status; the words that only name a job state (all, active, paused, stopped, failing; `running` stays a run status) select jobs instead
        // `jobState` is always the job's state (never a run status); when it is present `status` is read only as a run status
        var statusState = string.IsNullOrEmpty(jobState) && CliJobFilter.IsExclusiveJobState(status) ? status : null;
        if (!string.IsNullOrEmpty(jobState) && !CliJobFilter.IsJobState(jobState))
            return BadRequest(new { error = "jobState must be one of: all, active, running, paused, stopped, failing", code = "INVALID_QUERY", field = "jobState" });
        var jobIds = await ResolveJobIdsAsync(job, group, tag, search, string.IsNullOrEmpty(jobState) ? statusState : jobState, ct);
        var query = new JobExecutionQuery
        {
            JobIds = jobIds,
            Status = statusState == null ? status : null,
            Statuses = runStatuses.Count > 0 ? runStatuses : null,
            Since = sinceTime is { } s ? JobExecutionQuery.AsUtc(s) : null,
            Until = untilTime is { } u ? JobExecutionQuery.AsUtc(u) : null,
            Limit = Math.Clamp(limit, 1, 100),
            Offset = Math.Max(offset, 0),
        };
        IReadOnlyList<JobExecution> items;
        int total;
        try
        {
            (items, total) = query.JobIds is { Count: 0 } ? ([], 0) : await _jobs.QueryExecutionsAsync(query, ct);
        }
        catch (NotSupportedException ex)
        {
            return StatusCode(501, new { error = ex.Message, code = "NOT_SUPPORTED" });
        }

        var rows = items.Select(e => new
            {
                id = e.Id,
                jobId = e.JobId,
                jobName = e.JobName,
                status = e.Status.ToWire(),
                startedAt = e.StartedAt,
                completedAt = e.CompletedAt,
                duration = e.Duration,
                error = e.Error,
                retryAttempt = e.RetryAttempt,
                logCount = e.LogEntryCount,
                properties = e.Properties,
            }).ToList();
        if (paged)
        {
            // how many runs each status has under the same filters except `runStatus` (and a run status given as `status`); a job state still applies
            var byStatus = new Dictionary<string, int>();
            foreach (var name in Enum.GetNames<JobExecutionStatus>())
            {
                var counted = query.JobIds is { Count: 0 } ? 0 : (await _jobs.QueryExecutionsAsync(new JobExecutionQuery { JobIds = query.JobIds, Status = name, Since = query.Since, Until = query.Until, Limit = 1 }, ct)).Total;
                byStatus[RunStatusName(name)] = counted;
            }
            return Ok(new { items = rows, total, byStatus });
        }
        return Ok(new { items = rows, total, limit = query.Limit, offset = query.Offset });
    }

    /// <summary>
    /// Statistics of the runs started in <c>[since, until)</c> (ISO 8601; default the last 24 hours): outcomes per
    /// column (<paramref name="buckets"/>, default 24, 1..200), totals and per-job figures. <paramref name="job"/> and
    /// <paramref name="group"/> narrow the jobs as in <see cref="GetExecutions"/>. Reads every run in the range through
    /// <see cref="ICliJobManager.QueryExecutionsAsync"/>, so it works with any job store.
    /// </summary>
    [HttpGet("stats")]
    public async Task<IActionResult> GetStats(
        [FromQuery] string? since = null,
        [FromQuery] string? until = null,
        [FromQuery] string? buckets = null,
        [FromQuery] string[]? job = null,
        [FromQuery] string? group = null,
        [FromQuery] string[]? tag = null,
        [FromQuery] string? search = null,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        if (!TimeBuckets.TryParse(since, until, buckets, out var range, out var error))
            return BadRequest(new { error });

        if (!string.IsNullOrEmpty(status) && !CliJobFilter.IsJobState(status))
            return BadRequest(new { error = "status must be one of: all, active, running, paused, stopped, failing", code = "INVALID_QUERY" });

        List<JobExecution> runs;
        try
        {
            runs = await JobStatistics.CollectAsync(_jobs, await ResolveJobIdsAsync(job, group, tag, search, status, ct), range!, ct);
        }
        catch (NotSupportedException ex)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { error = ex.Message, code = "NOT_SUPPORTED" });
        }

        return Ok(JobStatistics.Compute(runs, range!));
    }

    /// <summary>
    /// The jobs named in <paramref name="job"/> (repeated or comma-separated) that match the filters: in
    /// <paramref name="group"/> (case-insensitive), with every <paramref name="tag"/> (repeated or comma-separated,
    /// case-insensitive), containing <paramref name="search"/> in the id, name, description or group, and in the job
    /// state <paramref name="jobState"/> (the Console's status filter). Null for every job, empty when the filters match none.
    /// </summary>
    private async Task<List<string>?> ResolveJobIdsAsync(string[]? job, string? group, string[]? tag, string? search, string? jobState, CancellationToken ct)
    {
        var jobIds = job?.SelectMany(j => j.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();
        var tags = CliJobTags.FromQuery(tag).ToList();
        var filter = CliJobFilter.From(search, jobState, group, tags);
        if (filter.Any)
        {
            var matching = (await _jobs.GetJobsAsync(ct)).Where(filter.Matches).Select(j => j.Id);
            jobIds = jobIds is { Count: > 0 } ? jobIds.Intersect(matching).ToList() : matching.ToList();
        }

        return jobIds is { Count: > 0 } || filter.Any ? jobIds : null;
    }

    /// <summary>
    /// Retrieves details of a specific job execution, including logs.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="execId">The execution identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpGet("{id}/history/{execId}")]
    public async Task<IActionResult> GetExecution(string id, string execId, CancellationToken ct)
    {
        var execution = await _jobs.GetExecutionAsync(id, execId, ct);
        if (execution == null || execution.JobId != id)
            return NotFound(new { error = "Execution not found", code = "EXECUTION_NOT_FOUND" });

        var paged = CliListPage.TryRead(CliListPage.QueryOf(this), out var page, out var size, out var bad);
        if (bad != null) return bad;
        if (paged)
        {
            // paged: the log lines of the run, oldest first, optionally of one `level`
            var level = CliListPage.QueryOf(this)["level"].ToString();
            var lines = execution.Logs.Where(l => string.IsNullOrEmpty(level) || string.Equals(l.Level.ToString(), level, StringComparison.OrdinalIgnoreCase))
                .Select(l => new { l.Timestamp, l.Level, l.Message }).ToList();
            return Ok(CliListPage.Of(lines, page, size));
        }

        return Ok(new
        {
            id = execution.Id,
            jobId = execution.JobId,
            jobName = execution.JobName,
            status = execution.Status.ToWire(),
            startedAt = execution.StartedAt,
            completedAt = execution.CompletedAt,
            duration = execution.Duration,
            error = execution.Error,
            retryAttempt = execution.RetryAttempt,
            properties = execution.Properties,
            logs = execution.Logs.Select(l => new { l.Timestamp, l.Level, l.Message }),
        });
    }

    /// <summary>
    /// Deletes a finished run of a job and its logs: 404 for an unknown job or run, 409 while it runs, 501 when the
    /// manager or its store does not delete runs.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="execId">The execution identifier.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpDelete("{id}/history/{execId}")]
    public async Task<IActionResult> DeleteExecution(string id, string execId, CancellationToken ct)
    {
        if (await _jobs.GetJobAsync(id, ct) == null)
            return JobNotFound();

        try
        {
            await _jobs.DeleteExecutionAsync(id, execId, ct);
            await Events.RunDeletedAsync(id, execId);
            return Ok(new { message = "Run deleted" });
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { error = "Execution not found", code = "EXECUTION_NOT_FOUND" });
        }
        catch (NotSupportedException ex)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { error = ex.Message, code = "NOT_SUPPORTED" });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message, code = "EXECUTION_RUNNING" });
        }
    }

    /// <summary>
    /// Deletes the job's finished runs, or only those with <paramref name="status"/> (e.g. <c>failed</c>); running
    /// runs are kept. Answers <c>{ deleted }</c>.
    /// </summary>
    /// <param name="id">The job identifier.</param>
    /// <param name="status">Optional status of the runs to delete.</param>
    /// <param name="ct">A cancellation token.</param>
    [HttpDelete("{id}/history")]
    public async Task<IActionResult> DeleteHistory(string id, [FromQuery] string? status = null, CancellationToken ct = default)
    {
        if (await _jobs.GetJobAsync(id, ct) == null)
            return JobNotFound();

        // an unreadable status is refused, never read as "every run"
        if (CliListPage.QueryOf(this)["status"].Count > 1 || (!string.IsNullOrWhiteSpace(status) && !JobExecutionStatusNames.TryParse(status, out _)))
            return BadRequest(new { error = $"status must be a single run status: {string.Join(", ", Enum.GetNames<JobExecutionStatus>().Select(RunStatusName))}", code = "INVALID_QUERY", field = "status" });
        try
        {
            var deleted = await _jobs.DeleteExecutionsAsync(id, string.IsNullOrWhiteSpace(status) ? null : status, ct);
            await Events.RunsDeletedAsync(id, deleted);
            return Ok(new { deleted });
        }
        catch (KeyNotFoundException)
        {
            return JobNotFound();
        }
        catch (NotSupportedException ex)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { error = ex.Message, code = "NOT_SUPPORTED" });
        }
    }

    /// <summary>
    /// Runs a job action and maps the manager's exceptions: unknown job 404, refused by the job's state 409,
    /// not offered by the manager 501.
    /// </summary>
    private Task<IActionResult> RunAsync(Func<Task> action, string done, string conflictCode) =>
        RunAsync(async () =>
        {
            await action();
            return new { message = done };
        }, conflictCode);

    /// <summary>Runs a job action whose answer is the action's result, mapping the manager's exceptions.</summary>
    private async Task<IActionResult> RunAsync(Func<Task<object>> action, string conflictCode)
    {
        try
        {
            return Ok(await action());
        }
        catch (KeyNotFoundException)
        {
            return JobNotFound();
        }
        catch (NotSupportedException ex)
        {
            return StatusCode(StatusCodes.Status501NotImplemented, new { error = ex.Message, code = "NOT_SUPPORTED" });
        }
        catch (Qodalis.Cli.Parameters.ParameterValuesException ex)
        {
            return BadRequest(new { error = ex.Message, code = "invalid_input", field = ex.Field });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message, code = conflictCode });
        }
    }

    /// <summary>The <c>tags</c> of an update: an array of strings (normalized), or <c>null</c> for none.</summary>
    /// <exception cref="ArgumentException">Not an array of strings, or a tag breaks the rules of <see cref="CliJobTags"/>.</exception>
    private static IReadOnlyList<string> ParseTags(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return [];
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(e => e.ValueKind != JsonValueKind.String))
            throw new ArgumentException("tags must be an array of strings");
        return CliJobTags.Normalize(value.EnumerateArray().Select(e => e.GetString()));
    }

    private NotFoundObjectResult JobNotFound() => NotFound(new { error = "Job not found", code = "JOB_NOT_FOUND" });

    private static readonly JsonElement NullJson = JsonDocument.Parse("null").RootElement.Clone();

    internal static object MapJobDto(CliJobInfo j) => new
    {
        id = j.Id,
        name = j.Name,
        description = j.Description,
        group = j.Group,
        tags = j.Tags,
        status = j.Status.ToString().ToLowerInvariant(),
        schedule = j.Schedule,
        timeZone = j.TimeZone,
        interval = (long?)j.Interval?.TotalMilliseconds,
        enabled = j.Status != JobStatus.Stopped,
        maxRetries = j.MaxRetries,
        retryDelay = (long)j.RetryDelay.TotalMilliseconds,
        retryStrategy = j.RetryStrategy.ToString().ToLowerInvariant(),
        timeout = (long?)j.Timeout?.TotalMilliseconds,
        overlapPolicy = j.OverlapPolicy.ToString().ToLowerInvariant(),
        maxConcurrentRuns = j.MaxConcurrentRuns,
        currentExecutionId = j.CurrentExecutionId,
        runningExecutionIds = j.RunningExecutionIds.Count == 0 && j.CurrentExecutionId != null
            ? [j.CurrentExecutionId]
            : j.RunningExecutionIds,
        activeRuns = Math.Max(j.ActiveRuns, j.RunningExecutionIds.Count == 0 && j.CurrentExecutionId != null ? 1 : j.RunningExecutionIds.Count),
        queued = j.Queued,
        nextRunAt = j.NextRunAt,
        lastRunAt = j.LastRunAt,
        lastRunStatus = j.LastRunStatus,
        lastRunDuration = j.LastRunDuration,
        actions = j.Actions,
        // null when no limit applies, and written as null whatever the host's serializer does with nulls: the Console tells "no limits" (null) from "an older server" (absent)
        historyRetention = j.HistoryRetention is { } h ? (object)new HistoryRetentionDto(h) : NullJson,
        @params = j.Params,
        origin = j.Origin,
        kind = j.Kind,
        definitionVersion = j.DefinitionVersion,
    };
}

/// <summary>
/// <c>historyRetention</c> in job info: every limit is written, <c>null</c> when unset, whatever the host's
/// serializer does with nulls (the same keys on every server).
/// </summary>
internal sealed class HistoryRetentionDto(CliJobHistoryRetentionInfo h)
{
    /// <summary>Age limit in milliseconds.</summary>
    [JsonPropertyName("maxAge"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? MaxAge { get; } = (long?)h.MaxAge?.TotalMilliseconds;

    /// <summary>Count limit.</summary>
    [JsonPropertyName("maxRunsPerJob"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? MaxRunsPerJob { get; } = h.MaxRunsPerJob;

    /// <summary>Age limit of failed runs in milliseconds.</summary>
    [JsonPropertyName("failedMaxAge"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? FailedMaxAge { get; } = (long?)h.FailedMaxAge?.TotalMilliseconds;

    /// <summary>Count limit of failed runs.</summary>
    [JsonPropertyName("failedMaxRunsPerJob"), JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public int? FailedMaxRunsPerJob { get; } = h.FailedMaxRunsPerJob;

    /// <summary>Whether the job sets limits of its own.</summary>
    [JsonPropertyName("overridden")]
    public bool Overridden { get; } = h.Overridden;

    /// <summary>Whether the job keeps its whole history.</summary>
    [JsonPropertyName("keepAll")]
    public bool KeepAll { get; } = h.KeepAll;
}

/// <summary>
/// Request body for updating a job's configuration.
/// </summary>
public class UpdateJobRequest
{
    /// <summary>Human-readable description of the job.</summary>
    public string? Description { get; set; }
    /// <summary>Logical group name for organizing jobs.</summary>
    public string? Group { get; set; }
    /// <summary>
    /// The job's new tags (an array of strings), <c>null</c> to clear them; left out, they are kept. Invalid tags are
    /// 400 <c>INVALID_VALUE</c> (rules in <see cref="CliJobTags"/>).
    /// </summary>
    public JsonElement Tags { get; set; }
    /// <summary>Cron expression for scheduling (mutually exclusive with <see cref="Interval"/>).</summary>
    public string? Schedule { get; set; }
    /// <summary>
    /// The IANA time zone the cron <see cref="Schedule"/> runs in (<c>"Europe/Chisinau"</c>), <c>null</c> to go back to UTC; left out, it is kept.
    /// An unknown zone is 400 <c>INVALID_TIME_ZONE</c>.
    /// </summary>
    public JsonElement TimeZone { get; set; }
    /// <summary>Interval string (e.g., "30s", "5m") for periodic execution (mutually exclusive with <see cref="Schedule"/>).</summary>
    public string? Interval { get; set; }
    /// <summary>Maximum number of retry attempts on failure.</summary>
    public int? MaxRetries { get; set; }
    /// <summary>Delay between retries as an interval string (e.g., "10s").</summary>
    public string? RetryDelay { get; set; }
    /// <summary>Retry strategy: "fixed", "linear", or "exponential".</summary>
    public string? RetryStrategy { get; set; }
    /// <summary>Execution timeout as an interval string (e.g., "5m").</summary>
    public string? Timeout { get; set; }
    /// <summary>Overlap policy: "skip", "cancel", or "queue".</summary>
    public string? OverlapPolicy { get; set; }
    /// <summary>How many runs of the job may go at the same time (an integer, at least 1).</summary>
    public int? MaxConcurrentRuns { get; set; }
}
