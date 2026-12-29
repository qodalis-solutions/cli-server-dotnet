using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Tasks;

/// <summary>Answers a <see cref="TasksException"/> with its status and <c>{ error, message, field?, ...details }</c>.</summary>
internal sealed class TasksErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not TasksException ex) return;
        context.Result = new ContentResult { Content = ex.ToBody().ToJsonString(), ContentType = "application/json", StatusCode = ex.Status };
        context.ExceptionHandled = true;
    }
}

/// <summary>
/// The tasks API (<c>/api/v1/qd/tasks</c>): thin over <see cref="TasksService"/>, which makes every decision (permissions, limits, errors). A caller without a
/// sign-in (a server without authentication) is the system, who may do everything. Answers are written from the JSON nodes the service builds, so their shape is the
/// same whatever JSON options the host configured.
/// </summary>
[ApiController]
[Route(TasksNames.Prefix)]
[TasksErrors]
public sealed class TasksController(TasksService tasks) : ControllerBase
{
    /// <summary>The most a body takes (2 MB).</summary>
    public const int BodyLimit = 2 * 1024 * 1024;

    private TasksCaller Caller => TasksCaller.Of(HttpContext.GetQdPrincipal());

    private IReadOnlyDictionary<string, string?> Query()
    {
        var query = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (key, value) in Request.Query) query[key] = Single(key, value);
        return query;
    }

    private string? Q(string name) => Request.Query.TryGetValue(name, out var v) ? Single(name, v) : null;

    /// <summary>A parameter given twice (<c>?status=a&amp;status=b</c>) is not text: 400, as in the other servers (the first value is not picked silently).</summary>
    private static string? Single(string name, Microsoft.Extensions.Primitives.StringValues values) =>
        values.Count > 1 ? throw TasksException.InvalidField(name, $"{name} must be text") : values.FirstOrDefault();

    private ContentResult Json(JsonNode value, int status = 200) => new() { Content = value.ToJsonString(), ContentType = "application/json", StatusCode = status };

    /// <summary>The JSON of the body (a body that is not JSON is 400, one over the limit 413); anything but an object reads as <c>null</c>.</summary>
    private async Task<JsonNode?> BodyAsync(CancellationToken ct)
    {
        if (!Request.HasJsonContentType()) return null;
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > BodyLimit) throw TasksException.TooLarge();
            buffer.Write(chunk, 0, read);
        }
        if (buffer.Length == 0) return null;
        try
        {
            return JsonNode.Parse(buffer.GetBuffer().AsMemory(0, (int)buffer.Length).Span);
        }
        catch (JsonException)
        {
            throw TasksException.InvalidJson();
        }
    }

    // ---- projects

    [HttpGet("projects")]
    public async Task<IActionResult> Projects() => Json(await tasks.ListProjectsAsync(Caller, Query()));

    [HttpPost("projects")]
    public async Task<IActionResult> CreateProject(CancellationToken ct) => Json(await tasks.CreateProjectAsync(Caller, await BodyAsync(ct)), 201);

    [HttpGet("projects/{key}")]
    public async Task<IActionResult> GetProject(string key) => Json(await tasks.GetProjectAsync(Caller, key));

    [HttpPut("projects/{key}")]
    public async Task<IActionResult> UpdateProject(string key, CancellationToken ct) => Json(await tasks.UpdateProjectAsync(Caller, key, await BodyAsync(ct)));

    [HttpDelete("projects/{key}")]
    public async Task<IActionResult> DeleteProject(string key)
    {
        await tasks.DeleteProjectAsync(Caller, key, Q("confirm"));
        return NoContent();
    }

    [HttpPost("projects/{key}/archive")]
    public async Task<IActionResult> Archive(string key) => Json(await tasks.ArchiveAsync(Caller, key, true));

    [HttpPost("projects/{key}/unarchive")]
    public async Task<IActionResult> Unarchive(string key) => Json(await tasks.ArchiveAsync(Caller, key, false));

    [HttpGet("projects/{key}/members")]
    public async Task<IActionResult> Members(string key) => Json(await tasks.GetMembersAsync(Caller, key));

    [HttpPut("projects/{key}/members")]
    public async Task<IActionResult> SetMembers(string key, CancellationToken ct) => Json(await tasks.SetMembersAsync(Caller, key, await BodyAsync(ct)));

    // ---- the workflow and the labels

    [HttpGet("projects/{key}/statuses")]
    public async Task<IActionResult> Statuses(string key) => Json(await tasks.ListStatusesAsync(Caller, key));

    [HttpPost("projects/{key}/statuses")]
    public async Task<IActionResult> AddStatus(string key, CancellationToken ct) => Json(await tasks.AddStatusAsync(Caller, key, await BodyAsync(ct)), 201);

    [HttpPut("projects/{key}/statuses/order")]
    public async Task<IActionResult> OrderStatuses(string key, CancellationToken ct) => Json(await tasks.OrderStatusesAsync(Caller, key, await BodyAsync(ct)));

    [HttpPut("projects/{key}/statuses/{id}")]
    public async Task<IActionResult> UpdateStatus(string key, string id, CancellationToken ct) => Json(await tasks.UpdateStatusAsync(Caller, key, id, await BodyAsync(ct)));

    [HttpDelete("projects/{key}/statuses/{id}")]
    public async Task<IActionResult> DeleteStatus(string key, string id)
    {
        await tasks.DeleteStatusAsync(Caller, key, id, Q("moveTo"));
        return NoContent();
    }

    [HttpGet("projects/{key}/labels")]
    public async Task<IActionResult> Labels(string key) => Json(await tasks.ListLabelsAsync(Caller, key));

    [HttpPost("projects/{key}/labels")]
    public async Task<IActionResult> AddLabel(string key, CancellationToken ct) => Json(await tasks.AddLabelAsync(Caller, key, await BodyAsync(ct)), 201);

    [HttpPut("projects/{key}/labels/{id}")]
    public async Task<IActionResult> UpdateLabel(string key, string id, CancellationToken ct) => Json(await tasks.UpdateLabelAsync(Caller, key, id, await BodyAsync(ct)));

    [HttpDelete("projects/{key}/labels/{id}")]
    public async Task<IActionResult> DeleteLabel(string key, string id)
    {
        await tasks.DeleteLabelAsync(Caller, key, id);
        return NoContent();
    }

    // ---- the board

    [HttpGet("projects/{key}/board")]
    public async Task<IActionResult> Board(string key) => Json(await tasks.BoardAsync(Caller, key));

    [HttpGet("projects/{key}/board/{statusId}")]
    public async Task<IActionResult> BoardPage(string key, string statusId) => Json(await tasks.BoardPageAsync(Caller, key, statusId, Query()));

    // ---- tasks

    [HttpGet("tasks")]
    public async Task<IActionResult> List() => Json(await tasks.ListTasksAsync(Caller, Query()));

    [HttpPost("tasks")]
    public async Task<IActionResult> Create(CancellationToken ct) => Json(await tasks.CreateTaskAsync(Caller, await BodyAsync(ct)), 201);

    [HttpPost("tasks/bulk")]
    public async Task<IActionResult> Bulk(CancellationToken ct) => Json(await tasks.BulkAsync(Caller, await BodyAsync(ct)));

    [HttpGet("tasks/{reference}")]
    public async Task<IActionResult> Get(string reference) => Json(await tasks.GetTaskAsync(Caller, reference));

    [HttpPut("tasks/{reference}")]
    public async Task<IActionResult> Update(string reference, CancellationToken ct) => Json(await tasks.UpdateTaskAsync(Caller, reference, await BodyAsync(ct)));

    [HttpDelete("tasks/{reference}")]
    public async Task<IActionResult> Delete(string reference, CancellationToken ct)
    {
        var fromQuery = Q("expectedVersion");
        JsonNode? version = fromQuery != null ? JsonValue.Create(fromQuery) : (await BodyAsync(ct) as JsonObject)?["expectedVersion"]?.DeepClone();
        await tasks.DeleteTaskAsync(Caller, reference, version);
        return NoContent();
    }

    [HttpPost("tasks/{reference}/move")]
    public async Task<IActionResult> Move(string reference, CancellationToken ct) => Json(await tasks.MoveTaskAsync(Caller, reference, await BodyAsync(ct)));

    [HttpGet("tasks/{reference}/comments")]
    public async Task<IActionResult> Comments(string reference) => Json(await tasks.ListCommentsAsync(Caller, reference, Query()));

    [HttpPost("tasks/{reference}/comments")]
    public async Task<IActionResult> AddComment(string reference, CancellationToken ct) => Json(await tasks.AddCommentAsync(Caller, reference, await BodyAsync(ct)), 201);

    [HttpPut("tasks/{reference}/comments/{id}")]
    public async Task<IActionResult> EditComment(string reference, string id, CancellationToken ct) => Json(await tasks.EditCommentAsync(Caller, reference, id, await BodyAsync(ct)));

    [HttpDelete("tasks/{reference}/comments/{id}")]
    public async Task<IActionResult> DeleteComment(string reference, string id)
    {
        await tasks.DeleteCommentAsync(Caller, reference, id);
        return NoContent();
    }

    [HttpGet("tasks/{reference}/activity")]
    public async Task<IActionResult> Activity(string reference) => Json(await tasks.ListActivityAsync(Caller, reference, Query()));

    [HttpPut("tasks/{reference}/watch")]
    public async Task<IActionResult> Watch(string reference) => Json(await tasks.WatchAsync(Caller, reference, true));

    [HttpDelete("tasks/{reference}/watch")]
    public async Task<IActionResult> Unwatch(string reference) => Json(await tasks.WatchAsync(Caller, reference, false));

    // ---- one inbox, and who can be named

    [HttpGet("my-work")]
    public async Task<IActionResult> MyWork() => Json(await tasks.MyWorkListAsync(Caller, Query()));

    [HttpGet("my-work/count")]
    public async Task<IActionResult> MyWorkCount() => Json(await tasks.MyWorkCountAsync(Caller));

    [HttpPost("my-work/mentions/read")]
    public async Task<IActionResult> ReadMentions(CancellationToken ct) => Json(await tasks.MarkMentionsReadAsync(Caller, await BodyAsync(ct)));

    [HttpGet("people")]
    public async Task<IActionResult> People() => Json(await tasks.PeopleListAsync(Caller, Query()));
}
