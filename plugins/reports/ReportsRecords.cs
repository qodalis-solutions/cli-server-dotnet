using System.Text.Json;
using System.Text.Json.Serialization;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.Reports;

public static class ReportsPermissions
{
    public const string Read = "reports:read";
    public const string Run = "reports:run";
    public const string Write = "reports:write";
    public const string Schedule = "reports:schedule";
    public const string Admin = "reports:admin";
}

/// <summary>Who acts: the signed-in user with their permissions, or (a server without sign-in, a job) code that may do everything.</summary>
public sealed class ReportsCaller
{
    public string? Name { get; init; }
    public string? UserId { get; init; }
    public bool SignedIn { get; init; }
    public Func<string, bool> Can { get; init; } = _ => true;
    public string? Ip { get; init; }

    /// <summary>The caller as the data explorer service knows them (<c>CanQuery</c>).</summary>
    public DataExplorerCaller Explorer => new() { UserId = UserId, UserName = Name, RemoteAddress = Ip, HasPermission = SignedIn ? Can : null };

    public static ReportsCaller System(string? name = null) => new() { Name = name };

    public static ReportsCaller Of(Qodalis.Server.Security.QdPrincipal? principal, string? ip = null) =>
        principal == null ? new ReportsCaller { Ip = ip } : new ReportsCaller { Name = principal.UserName, UserId = principal.UserId, SignedIn = true, Can = principal.Can, Ip = ip };
}

/// <summary>Where a scheduled run goes: the host's hook, or a messaging channel; null: stored only.</summary>
public sealed class ScheduleDelivery
{
    /// <summary><c>hook</c> or <c>messaging</c>.</summary>
    public string Kind { get; set; } = "";
    /// <summary>messaging: <c>email</c>, <c>sms</c>, <c>push</c> or <c>chat</c>.</summary>
    public string? Channel { get; set; }
    /// <summary>messaging: addresses or <c>user:&lt;id&gt;</c>.</summary>
    public List<string>? To { get; set; }
    public bool? Attach { get; set; }
}

public sealed class ReportSchedule
{
    public string Id { get; set; } = "";
    public string ReportId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Five fields.</summary>
    public string Cron { get; set; } = "";
    public string TimeZone { get; set; } = "UTC";
    /// <summary>Parameter values as the run takes them (presets are resolved at run time in <see cref="TimeZone"/>).</summary>
    public Dictionary<string, object?> Params { get; set; } = [];
    public List<string> Formats { get; set; } = [];
    public ScheduleDelivery? Delivery { get; set; }
    public bool Enabled { get; set; } = true;
    public string? LastRunAt { get; set; }
    public string? LastRunId { get; set; }
    public string? LastStatus { get; set; }
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>A file made by a scheduled run, as the delivery hook gets it.</summary>
public sealed class DeliveredFile
{
    public string Format { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string ContentType { get; set; } = "";
    public byte[] Bytes { get; set; } = [];
    /// <summary>A signed link to the stored file (empty without a public base URL).</summary>
    public string Url { get; set; } = "";
}

/// <summary>The host's own delivery of a scheduled run (<c>delivery: { kind: 'hook' }</c>).</summary>
public interface IQdReportDelivery
{
    Task DeliverAsync(ReportRun run, IReadOnlyList<DeliveredFile> files, ReportSchedule schedule, CancellationToken cancellationToken);
}

/// <summary>The request of a run handed to a worker (contract section 18), kept in <c>summary.work</c>.</summary>
public sealed class ReportWork
{
    /// <summary><c>export</c> or <c>schedule</c>.</summary>
    public string Kind { get; set; } = "export";
    public string? Format { get; set; }
    public Dictionary<string, object?> Params { get; set; } = [];
    public string TimeZone { get; set; } = "UTC";
    public string? Dataset { get; set; }
    public string? Block { get; set; }
    public string? Separator { get; set; }
    /// <summary>An export of a stored run reuses its rows.</summary>
    public string? SourceRunId { get; set; }
    public string? ScheduleId { get; set; }
    public string? User { get; set; }
    public string? UserId { get; set; }
    public string QueuedAt { get; set; } = "";
    public ReportWorkError? Error { get; set; }
}

public sealed class ReportWorkError
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

/// <summary>A worker process alive in the shared store: the formats it can export, refreshed every minute.</summary>
public sealed class ReportWorker
{
    public string Id { get; set; } = "";
    public List<string> Formats { get; set; } = [];
    public string At { get; set; } = "";
}

/// <summary>What a stored run keeps besides its columns: counts, errors, stats, charts and texts (section 6: no rows).</summary>
public sealed class RunSummary
{
    public string ReportTitle { get; set; } = "";
    public Dictionary<string, ReportDatasetResult> Datasets { get; set; } = [];
    public Dictionary<string, ReportStat> Stats { get; set; } = [];
    public Dictionary<string, ReportChartData> Charts { get; set; } = [];
    public Dictionary<string, string> Texts { get; set; } = [];
    /// <summary>Set while a run is handed to a worker, and kept to say how it ended.</summary>
    public ReportWork? Work { get; set; }
}

/// <summary>A run as stored: <see cref="Data"/> (rows by dataset, as JSON text) only when it was exported or scheduled.</summary>
public sealed class StoredRun
{
    public string Id { get; set; } = "";
    public string ReportId { get; set; } = "";
    public int ReportVersion { get; set; }
    public string Status { get; set; } = "";
    public string Trigger { get; set; } = "";
    public string? User { get; set; }
    public Dictionary<string, object?> Params { get; set; } = [];
    public string TimeZone { get; set; } = "UTC";
    public string StartedAt { get; set; } = "";
    public long Duration { get; set; }
    public RunSummary Summary { get; set; } = new();
    /// <summary>Rows by dataset id, or null when they were not kept.</summary>
    public Dictionary<string, List<object?[]>>? Data { get; set; }
    public List<ReportFile> Files { get; set; } = [];

    public static StoredRun From(ReportRun run, bool keepRows)
    {
        var summary = new RunSummary { ReportTitle = run.ReportTitle, Stats = run.Stats, Charts = run.Charts, Texts = run.Texts };
        foreach (var (id, d) in run.Datasets)
            summary.Datasets[id] = new ReportDatasetResult { Columns = d.Columns, RowCount = d.RowCount, Truncated = d.Truncated, Error = d.Error };
        return new StoredRun
        {
            Id = run.Id, ReportId = run.ReportId, ReportVersion = run.ReportVersion, Status = run.Status, Trigger = run.Trigger, User = run.User,
            Params = run.Params, TimeZone = run.TimeZone, StartedAt = run.StartedAt, Duration = run.Duration, Summary = summary,
            Data = keepRows ? run.Datasets.ToDictionary(d => d.Key, d => d.Value.Rows) : null, Files = run.Files,
        };
    }

    /// <summary>The run back from its stored form; without rows <c>RowsKept</c> is false and the datasets have no rows.</summary>
    public ReportRun ToRun()
    {
        var datasets = new Dictionary<string, ReportDatasetResult>();
        foreach (var (id, d) in Summary.Datasets)
            datasets[id] = new ReportDatasetResult { Columns = d.Columns, RowCount = d.RowCount, Truncated = d.Truncated, Error = d.Error, Rows = Data != null && Data.TryGetValue(id, out var rows) ? rows.Select(r => r.Select(Js.Plain).ToArray()).ToList() : [] };
        return new ReportRun
        {
            Id = Id, ReportId = ReportId, ReportVersion = ReportVersion, ReportTitle = Summary.ReportTitle, Params = Params.ToDictionary(p => p.Key, p => Js.Plain(p.Value)), TimeZone = TimeZone, Status = Status,
            StartedAt = StartedAt, Duration = Duration, User = string.IsNullOrEmpty(User) ? null : User, Trigger = Trigger, Datasets = datasets, Charts = Summary.Charts,
            Stats = Summary.Stats, Texts = Summary.Texts, Files = Files, RowsKept = Data != null,
        };
    }
}

/// <summary>The settings of the reports plugin that the service reads at run time.</summary>
public sealed class ReportsSettings
{
    public int MaxRows { get; set; } = 50_000;
    public int TimeoutSeconds { get; set; } = 60;
    public int RunRetentionDays { get; set; } = 30;

    /// <summary>Patterns of definition files (relative paths are under the server's data directory).</summary>
    public List<string> DefinitionFiles { get; set; } = [];
    public string? DefinitionDirectory { get; set; }
    public List<string> DefinitionUrls { get; set; } = [];
    public string? DefinitionUrlToken { get; set; }
    /// <summary><c>code</c> or <c>seed</c>: the mode of the sources the settings make.</summary>
    public string DefinitionMode { get; set; } = "code";
}

/// <summary>An export made for a download: the file and the run it came from.</summary>
public sealed record ExportedFile(string Name, string ContentType, byte[] Bytes, ReportRun Run);

/// <summary>An item of the report list: no datasets, no queries.</summary>
public sealed class ReportListItem
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? Category { get; set; }
    public string? Icon { get; set; }
    public string Origin { get; set; } = "ui";
    public string? OriginSource { get; set; }
    public string? OriginTitle { get; set; }
    public string? OriginDetail { get; set; }
    public int Version { get; set; }
    public string? RequiredPermission { get; set; }
    public string? UpdatedAt { get; set; }
    public bool Favorite { get; set; }
    public int Parameters { get; set; }
    public int Datasets { get; set; }
    public int Blocks { get; set; }
}
