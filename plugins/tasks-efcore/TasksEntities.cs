namespace Qodalis.Cli.Plugin.Tasks.EfCore;

// Dates are ISO 8601 UTC text (2026-12-26T10:00:00.000Z) on every provider, so text order is time order and the conditional updates compare text.

/// <summary>A row of <c>QcliTasksProjects</c>.</summary>
public class TasksProjectEntity
{
    public string Id { get; set; } = "";
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public bool Private { get; set; }
    public string? ArchivedAt { get; set; }
    public int NextNumber { get; set; } = 1;
    public int Version { get; set; } = 1;
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>A row of <c>QcliTasksMembers</c>.</summary>
public class TasksMemberEntity
{
    public string ProjectId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string SubjectId { get; set; } = "";
    public string Role { get; set; } = "";
}

/// <summary>A row of <c>QcliTasksStatuses</c>.</summary>
public class TasksStatusEntity
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public int Position { get; set; }
    public string? Color { get; set; }
}

/// <summary>A row of <c>QcliTasksLabels</c>.</summary>
public class TasksLabelEntity
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Color { get; set; }
}

/// <summary>A row of <c>QcliTasksTasks</c>; <see cref="Rank"/> is compared by code unit (a binary collation on every provider that has collations).</summary>
public class TasksTaskEntity
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public int Number { get; set; }
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string StatusId { get; set; } = "";
    public string Priority { get; set; } = "none";
    public string? ReporterId { get; set; }
    public string? ParentId { get; set; }
    public string? DueAt { get; set; }
    public string? StartAt { get; set; }
    public string Rank { get; set; } = "";
    public string? CompletedAt { get; set; }
    public int Version { get; set; } = 1;
    public string? Source { get; set; }
    public string? SourceRef { get; set; }
    public string? DeletedAt { get; set; }
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";
}

/// <summary>A row of <c>QcliTasksAssignees</c>.</summary>
public class TasksAssigneeEntity
{
    public string TaskId { get; set; } = "";
    public string UserId { get; set; } = "";
}

/// <summary>A row of <c>QcliTasksTaskLabels</c>.</summary>
public class TasksTaskLabelEntity
{
    public string TaskId { get; set; } = "";
    public string LabelId { get; set; } = "";
}

/// <summary>A row of <c>QcliTasksComments</c>.</summary>
public class TasksCommentEntity
{
    public string Id { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string AuthorId { get; set; } = "";
    public string Body { get; set; } = "";
    public string? EditedAt { get; set; }
    public string? DeletedAt { get; set; }
    public string CreatedAt { get; set; } = "";
    public string UpdatedAt { get; set; } = "";

    /// <summary>A comment a step of a flow wrote: the step's key (<c>&lt;runId&gt;:&lt;nodeId&gt;:&lt;visit&gt;</c>), so a retried step writes it once.</summary>
    public string? SourceRef { get; set; }
}

/// <summary>A row of <c>QcliTasksActivity</c> (the columns <c>From</c> and <c>To</c> hold JSON text).</summary>
public class TasksActivityEntity
{
    public string Id { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string At { get; set; } = "";
    public string Kind { get; set; } = "";
    public string? Field { get; set; }
    public string? FromJson { get; set; }
    public string? ToJson { get; set; }
}

/// <summary>A row of <c>QcliTasksWatchers</c>.</summary>
public class TasksWatcherEntity
{
    public string TaskId { get; set; } = "";
    public string UserId { get; set; } = "";
}

/// <summary>A row of <c>QcliTasksMentions</c>.</summary>
public class TasksMentionEntity
{
    public string Id { get; set; } = "";
    public string TaskId { get; set; } = "";
    public string? CommentId { get; set; }
    public string UserId { get; set; } = "";
    public string ById { get; set; } = "";
    public string At { get; set; } = "";
    public string? ReadAt { get; set; }
}

/// <summary>A row of <c>QcliTasksReminderRuns</c>: one per day the daily reminders ran; the copy of the server whose insert succeeds sends them.</summary>
public class TasksReminderRunEntity
{
    public string Day { get; set; } = "";
    public string StartedAt { get; set; } = "";
}
