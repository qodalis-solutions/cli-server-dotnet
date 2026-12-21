namespace Qodalis.Cli.Plugin.Reports.EfCore;

/// <summary>A row of <c>QcliReports</c>: a report defined in the Console (the whole definition is the JSON text).</summary>
public class ReportEntity
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Category { get; set; }

    /// <summary>The definition as JSON text.</summary>
    public string Definition { get; set; } = "{}";

    public int Version { get; set; }

    /// <summary>ISO 8601 UTC text (<c>2026-12-19T10:30:00.000Z</c>), so text order is time order on every provider.</summary>
    public string CreatedAt { get; set; } = "";

    public string UpdatedAt { get; set; } = "";
    public string? UpdatedBy { get; set; }
}

/// <summary>A row of <c>QcliReportRuns</c>.</summary>
public class ReportRunEntity
{
    public string Id { get; set; } = "";
    public string ReportId { get; set; } = "";
    public int ReportVersion { get; set; }
    public string Status { get; set; } = "";
    public string Trigger { get; set; } = "";
    public string? User { get; set; }

    /// <summary>JSON object.</summary>
    public string Params { get; set; } = "{}";

    public string TimeZone { get; set; } = "UTC";

    /// <summary>ISO 8601 UTC text.</summary>
    public string StartedAt { get; set; } = "";

    public long Duration { get; set; }

    /// <summary>JSON: dataset row counts and errors, stats, charts, texts.</summary>
    public string Summary { get; set; } = "{}";

    /// <summary>JSON rows by dataset; null when the rows were not kept.</summary>
    public string? Data { get; set; }

    /// <summary>JSON array of files.</summary>
    public string Files { get; set; } = "[]";

    /// <summary>The process that claimed the run handed to a worker (contract section 18); null for every other run.</summary>
    public string? Worker { get; set; }
}

/// <summary>A row of <c>QcliReportSchedules</c>.</summary>
public class ReportScheduleEntity
{
    public string Id { get; set; } = "";
    public string ReportId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Cron { get; set; } = "";
    public string TimeZone { get; set; } = "UTC";

    /// <summary>JSON object.</summary>
    public string Params { get; set; } = "{}";

    /// <summary>JSON array of strings.</summary>
    public string Formats { get; set; } = "[]";

    /// <summary>JSON object; null: the run is only stored.</summary>
    public string? Delivery { get; set; }

    public bool Enabled { get; set; }
    public string? LastRunAt { get; set; }
    public string? LastRunId { get; set; }
    public string? LastStatus { get; set; }
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>A row of <c>QcliReportFavorites</c>.</summary>
public class ReportFavoriteEntity
{
    public string UserId { get; set; } = "";
    public string ReportId { get; set; } = "";
}

/// <summary>A row of <c>QcliReportWorkers</c>: a process that runs the background work, its exporter formats and its last heartbeat.</summary>
public class ReportWorkerEntity
{
    public string Id { get; set; } = "";

    /// <summary>JSON array of format names.</summary>
    public string Formats { get; set; } = "[]";

    /// <summary>ISO 8601 UTC text.</summary>
    public string At { get; set; } = "";
}

/// <summary>A row of <c>QcliReportSettings</c>: a value shared by every process on the database (the signed links' secret, key <c>reports.linkSecret</c>).</summary>
public class ReportSettingEntity
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
}
