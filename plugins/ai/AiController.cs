using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>
/// The HTTP API of the assistant (<c>/api/v1/qd/ai</c>, spec sections 4.6, 6.3 and 6.4): thin over the store, the turn runner and the completion service. Every route takes its caller from the request (a server that protects
/// nothing: the anonymous administrator); a conversation is its owner's, and <c>ai:audit</c> reads another person's without writing to it. What is stored as the identity of a conversation is never sent back.
/// </summary>
[ApiController]
[Route(AiConstants.Prefix)]
[AiApiErrors]
public sealed class AiController(AiService service, AiStreams streams, QdServerOptions options, ILogger<AiController> logger) : ControllerBase
{
    public const int MaxAttachments = 4;
    public const int MaxAttachmentBytes = 5 * 1024 * 1024;
    public const int MaxContextBytes = 2048;
    private const int MaxText = 100_000;
    private const int MaxTitle = 200;
    private static readonly string[] ImageTypes = ["image/png", "image/jpeg", "image/webp", "image/gif"];

    // Before the plugin started (the host is still starting) a route answers not_configured, as when there is no runner
    private IAiStore Store => service.Started ? service.Store : throw new AiError("not_configured", AiSentences.NotConfigured, 503);

    private bool Can(string permission) => AiApi.Can(HttpContext, options, permission);

    private AiCaller Caller => AiApi.CallerOf(HttpContext, options);

    private AiTurnRunner Runner => service.Runner ?? throw new AiError("not_configured", AiSentences.NotConfigured, 503);

    private static AiError NotFound() => new("not_found", "Conversation not found.", 404);

    /// <summary>The conversation as a client sees it: never the stored identity, nor which copy of the server owns it; the provider type and model id only with <c>ai:admin</c>.</summary>
    internal static JsonObject View(AiConversation conversation, bool admin)
    {
        var view = AiJson.ToObject(conversation);
        view.Remove("auth");
        view.Remove("ownerId");
        view.Remove("leaseUntil");
        if (!admin)
        {
            view.Remove("providerType");
            view.Remove("model");
        }
        return view;
    }

    /// <summary>A stored message as a client sees it (the provider's own data stays on the server).</summary>
    internal static JsonObject View(AiStoredMessage message)
    {
        var view = AiJson.ToObject(message);
        view.Remove("providerData");
        return view;
    }

    private static string? Text(JsonObject body, string name, int max, bool required = false)
    {
        if (!body.TryGetPropertyValue(name, out var value) || value is null)
        {
            if (required) throw AiApi.Bad($"{name} is required", name);
            return null;
        }
        if (value is not JsonValue v || !v.TryGetValue<string>(out var text)) throw AiApi.Bad($"{name} must be text", name);
        if (text.Length > max) throw AiApi.Bad($"{name} is longer than {max} characters", name);
        return text;
    }

    private static string? Text(JsonNode? node, string name, int max, bool required = false) => Text(new JsonObject { [name] = node?.DeepClone() }, name, max, required);

    /// <summary>The language the person reads the Console in: the header the Console sends, else the browser's first language.</summary>
    private string? Language()
    {
        var raw = (Request.Headers["X-Qd-Language"].FirstOrDefault() ?? Request.Headers.AcceptLanguage.FirstOrDefault() ?? "").Split(',')[0].Split(';')[0].Trim();
        return raw.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(raw, "^[A-Za-z]{2,3}(-[A-Za-z0-9]{1,8})*$") ? raw : null;
    }

    /// <summary>The page context of a message: at most 2 KiB as sent, with only the keys of the spec kept.</summary>
    private static JsonObject? ContextOf(JsonObject body)
    {
        if (!body.TryGetPropertyValue("context", out var raw) || raw is null) return null;
        if (raw is not JsonObject o) throw AiApi.Bad("context must be an object", "context");
        if (Encoding.UTF8.GetByteCount(AiJson.Text(o)) > MaxContextBytes) throw AiApi.Bad("The page context is over 2 KiB.", "context");
        var context = new JsonObject();
        if (o.TryGetPropertyValue("route", out var route) && route is not null) context["route"] = Text(o, "route", 512, true);
        if (o.TryGetPropertyValue("page", out var pageNode) && pageNode is not null)
        {
            if (pageNode is not JsonObject page) throw AiApi.Bad("context.page must be an object", "context");
            var kept = new JsonObject { ["plugin"] = Text(page, "plugin", 100, true) };
            foreach (var (key, max) in new[] { ("kind", 100), ("id", 200), ("title", 300) })
                if (page.TryGetPropertyValue(key, out var value) && value is not null) kept[key] = Text(page, key, max);
            context["page"] = kept;
        }
        return context;
    }

    private static bool IsBase64(string data)
    {
        var end = data.Length;
        var padding = 0;
        while (end > 0 && data[end - 1] == '=' && padding < 3)
        {
            end--;
            padding++;
        }
        if (padding > 2) return false;
        for (var i = 0; i < end; i++)
        {
            var c = data[i];
            if (!(char.IsAsciiLetterOrDigit(c) || c == '+' || c == '/')) return false;
        }
        return true;
    }

    /// <summary>The attachments of a message as parts: checked for number, kind, type and size, and against what the model takes.</summary>
    private async Task<List<JsonObject>> AttachmentsOfAsync(JsonObject body)
    {
        if (!body.TryGetPropertyValue("attachments", out var raw) || raw is null) return [];
        if (raw is not JsonArray list) throw AiApi.Bad("attachments must be a list", "attachments");
        if (list.Count > MaxAttachments) throw AiApi.Bad($"At most {MaxAttachments} attachments.", "attachments");
        if (list.Count == 0) return [];
        var parsed = new List<(string Kind, string Name, string MediaType, string Data)>();
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not JsonObject item) throw AiApi.Bad($"attachments[{i}] must be an object", "attachments");
            string? Str(string key) => item[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var kind = Str("kind");
            var mediaType = (Str("mediaType") ?? "").ToLowerInvariant().Split(';')[0].Trim();
            var name = Str("name") is { } n && n.Trim().Length > 0 ? n.Trim()[..Math.Min(n.Trim().Length, 200)] : $"attachment-{i + 1}";
            if (kind is not ("image" or "file")) throw new AiError("attachment_refused", $"attachments[{i}]: kind must be image or file", 400);
            var data = Str("data");
            if (data is null || !IsBase64(data)) throw new AiError("attachment_refused", $"{name}: the data must be base64", 400);
            var bytes = (long)Math.Floor(data.Length * 3d / 4) - (data.EndsWith("==", StringComparison.Ordinal) ? 2 : data.EndsWith('=') ? 1 : 0);
            if (bytes > MaxAttachmentBytes) throw new AiError("attachment_refused", $"{name} is over 5 MiB.", 400);
            var accepted = kind == "image" ? ImageTypes.Contains(mediaType) : mediaType == "application/pdf" || mediaType.StartsWith("text/", StringComparison.Ordinal);
            if (!accepted) throw new AiError("attachment_refused", $"{name}: {(mediaType.Length > 0 ? mediaType : "this type")} is not accepted (images: PNG, JPEG, WebP, GIF; files: PDF and text).", 400);
            parsed.Add((kind, name, mediaType, data));
        }
        var completion = service.Completion ?? throw new AiError("not_configured", AiSentences.NotConfigured, 503);
        var capabilities = (await completion.TargetAsync(AiCompletion.Assistant)).Capabilities ?? AiCompletion.UnknownCapabilities();
        var parts = new List<JsonObject>();
        foreach (var a in parsed)
        {
            if (a.Kind == "image")
            {
                if (!capabilities.Images) throw new AiError("capability_missing", "The model of the assistant cannot read images.", 400, new { capability = "images" });
                parts.Add(new JsonObject { ["kind"] = "image", ["mediaType"] = a.MediaType, ["data"] = a.Data });
            }
            else if (capabilities.Files) parts.Add(new JsonObject { ["kind"] = "file", ["name"] = a.Name, ["mediaType"] = a.MediaType, ["data"] = a.Data });
            // A text file goes as text for a model that takes no files; a PDF cannot
            else if (a.MediaType.StartsWith("text/", StringComparison.Ordinal)) parts.Add(new JsonObject { ["kind"] = "text", ["text"] = $"Attachment {a.Name}:\n{AiApi.Utf8Text(a.Data)}" });
            else throw new AiError("capability_missing", "The model of the assistant cannot read files.", 400, new { capability = "files" });
        }
        return parts;
    }

    /// <summary>A conversation of the caller's; with <paramref name="audit"/> an auditor reads others' as well. Anything else is "not found".</summary>
    private async Task<AiConversation> FindAsync(string id, bool audit = false)
    {
        var caller = Caller;
        var conversation = await Store.Conversations.GetAsync(id);
        if (conversation is null) throw NotFound();
        if (conversation.UserId != caller.UserId && !(audit && Can("ai:audit"))) throw NotFound();
        return conversation;
    }

    // ---- status and models -------------------------------------------------------------------------------------------------------------------------

    [HttpGet("status")]
    public async Task<IActionResult> Status()
    {
        var caller = Caller;
        var admin = Can("ai:admin");
        AiModelTarget? target = null;
        try
        {
            target = service.Completion is null ? null : await service.Completion.TargetAsync(AiCompletion.Assistant);
        }
        catch (Exception)
        {
            // not configured
        }
        if (target is null) return AiApi.Json(new JsonObject { ["configured"] = false, ["canAdmin"] = admin });
        var settings = service.Settings;
        var body = new JsonObject
        {
            ["configured"] = true,
            ["assistant"] = new JsonObject { ["capabilities"] = AiJson.ToObject(target.Capabilities ?? AiCompletion.UnknownCapabilities()) },
            ["shell"] = settings.Shell,
            ["budget"] = new JsonObject { ["usedToday"] = await service.Completion!.UsedTodayAsync(caller.UserId), ["dailyLimit"] = settings.DailyTokensPerUser },
            ["canAdmin"] = admin,
        };
        if (admin)
        {
            body["providerType"] = target.Provider.Type;
            body["model"] = settings.Model.Trim();
            body["smallModel"] = settings.SmallModel.Trim().Length > 0 ? settings.SmallModel.Trim() : settings.Model.Trim();
        }
        return AiApi.Json(body);
    }

    [HttpGet("models")]
    public async Task<IActionResult> Models()
    {
        if (!Can("ai:admin")) throw new AiError("forbidden", "This needs the permission ai:admin.", 403);
        var (_, _, paging) = AiApi.Paging(Request.Query);
        var settings = service.Settings;
        var connection = service.Connection();
        IReadOnlyList<AiModelInfo> models = settings.Models;
        if (connection is not null)
        {
            try
            {
                models = await service.Providers.ModelsAsync(connection, settings.Models);
            }
            catch (Exception)
            {
                models = settings.Models;
            }
        }
        return AiApi.Json(AiApi.PageOf(models, paging));
    }

    // ---- conversations -----------------------------------------------------------------------------------------------------------------------------

    [HttpGet("conversations")]
    public async Task<IActionResult> List([FromQuery] string? user = null, [FromQuery] string? q = null)
    {
        var caller = Caller;
        var (_, _, paging) = AiApi.Paging(Request.Query);
        var userId = caller.UserId;
        if (!string.IsNullOrEmpty(user) && user != caller.UserId)
        {
            if (!Can("ai:audit")) throw new AiError("forbidden", "This needs the permission ai:audit.", 403);
            userId = user;
        }
        var query = q is { } text && text.Trim().Length > 0 ? text.Trim() : null;
        var page = await Store.Conversations.ListAsync(userId, new QdPageRequest(paging.Skip, paging.Take), query);
        var admin = Can("ai:admin");
        return AiApi.Json(new JsonObject { ["items"] = new JsonArray([.. page.Items.Select(c => (JsonNode?)View(c, admin))]), ["total"] = page.Total });
    }

    [HttpPost("conversations")]
    public async Task<IActionResult> Create()
    {
        var caller = Caller;
        var body = await AiApi.BodyAsync(Request, AiApi.SmallBodyLimit);
        var title = Text(body, "title", MaxTitle)?.Trim() ?? "";
        var target = await (service.Completion ?? throw new AiError("not_configured", AiSentences.NotConfigured, 503)).TargetAsync(AiCompletion.Assistant);
        var now = AiBudget.Iso(service.Clock());
        var conversation = new AiConversation
        {
            Id = Guid.NewGuid().ToString(), UserId = caller.UserId, UserName = caller.UserName, Title = title, Status = "idle",
            Auth = (service.Identity ?? throw new AiError("not_configured", AiSentences.NotConfigured, 503)).Capture(caller.Open ? null : caller),
            ProviderType = target.Provider.Type, Model = target.Id, CreatedAt = now, UpdatedAt = now,
        };
        await Store.Conversations.CreateAsync(conversation);
        service.Announce(conversation.UserId, conversation.Id);
        return AiApi.Json(View(conversation, Can("ai:admin")), 201);
    }

    [HttpGet("conversations/{id}")]
    public async Task<IActionResult> Get(string id)
    {
        var conversation = await FindAsync(id, audit: true);
        var view = View(conversation, Can("ai:admin"));
        var alwaysAsk = service.Settings.AlwaysAsk;
        view["approvals"] = new JsonArray([.. (await Store.Approvals.PendingAsync(conversation.Id)).Select(a => (JsonNode?)AiApprovals.View(a, AiApprovals.CanGrant(a.Tool, a.Class, alwaysAsk)))]);
        return AiApi.Json(view);
    }

    [HttpGet("conversations/{id}/messages")]
    public async Task<IActionResult> Messages(string id)
    {
        var conversation = await FindAsync(id, audit: true);
        var (_, _, paging) = AiApi.Paging(Request.Query);
        var page = await Store.Messages.ListAsync(conversation.Id, new QdPageRequest(paging.Skip, paging.Take));
        return AiApi.Json(new JsonObject { ["items"] = new JsonArray([.. page.Items.Select(m => (JsonNode?)View(m))]), ["total"] = page.Total });
    }

    [HttpPatch("conversations/{id}")]
    public async Task<IActionResult> Rename(string id)
    {
        var body = await AiApi.BodyAsync(Request, AiApi.SmallBodyLimit);
        var conversation = await FindAsync(id);
        var title = Text(body, "title", MaxTitle, required: true)!.Trim();
        if (title.Length == 0) throw AiApi.Bad("title is required", "title");
        await Store.Conversations.UpdateAsync(conversation.Id, new AiConversationPatch { Title = title, UpdatedAt = AiBudget.Iso(service.Clock()) });
        service.Announce(conversation.UserId, conversation.Id);
        var current = await Store.Conversations.GetAsync(conversation.Id) ?? conversation;
        return AiApi.Json(View(current, Can("ai:admin")));
    }

    [HttpDelete("conversations/{id}")]
    public async Task<IActionResult> Delete(string id)
    {
        var caller = Caller;
        var conversation = await FindAsync(id);
        if (conversation.Status is "running" or "restarting") throw new AiError("turn_running", "The conversation is running a turn. Stop it first.", 409);
        await Store.Conversations.DeleteAsync(conversation.Id);
        service.WriteAudit(new AuditEntry
        {
            Event = "ai.conversation.deleted", Username = caller.UserName, Actor = caller.UserName, ActorId = caller.UserId, Target = conversation.Id,
        });
        service.Announce(conversation.UserId, conversation.Id);
        return NoContent();
    }

    // ---- the turn ----------------------------------------------------------------------------------------------------------------------------------

    [HttpPost("conversations/{id}/messages")]
    [RequestSizeLimit(AiApi.BigBodyLimit + 1024)]
    public async Task<IActionResult> Send(string id)
    {
        var body = await AiApi.BodyAsync(Request, AiApi.BigBodyLimit);
        var conversation = await FindAsync(id);
        var caller = Caller;
        var message = Text(body, "text", MaxText) ?? "";
        var attachments = await AttachmentsOfAsync(body);
        var context = ContextOf(body);
        var started = await Runner.SendAsync(conversation.Id, caller, new AiSendMessage { Text = message, Attachments = attachments.Count > 0 ? attachments : null, Context = context, Language = Language() });
        service.Announce(conversation.UserId, conversation.Id);
        return AiApi.Json(new JsonObject { ["turnId"] = started.TurnId, ["seq"] = started.Seq }, 202);
    }

    [HttpGet("conversations/{id}/events")]
    public async Task Events(string id)
    {
        AiConversation conversation;
        var after = 0;
        try
        {
            conversation = await FindAsync(id, audit: true);
            var raw = Request.Query.TryGetValue("after", out var q) && q.Count > 0 ? q[0] : Request.Headers["Last-Event-ID"].FirstOrDefault();
            if (!string.IsNullOrEmpty(raw))
            {
                if (raw.Length > 15 || !raw.All(char.IsAsciiDigit) || !long.TryParse(raw, out var asked)) throw AiApi.Bad("after must be a sequence number (0 or more)", "after");
                after = (int)Math.Min(asked, int.MaxValue);
            }
        }
        catch (AiError e)
        {
            await WriteErrorAsync(e);
            return;
        }
        await streams.ServeAsync(HttpContext, conversation.Id, after);
    }

    private async Task WriteErrorAsync(AiError e)
    {
        var result = AiApi.Json(AiApiErrorsAttribute.BodyOf(e), e.Status);
        Response.StatusCode = e.Status;
        Response.ContentType = result.ContentType;
        await Response.WriteAsync(result.Content!);
    }

    [HttpPost("conversations/{id}/approvals/{approvalId}")]
    public async Task<IActionResult> Decide(string id, string approvalId)
    {
        var body = await AiApi.BodyAsync(Request, AiApi.SmallBodyLimit);
        var conversation = await FindAsync(id);
        var caller = Caller;
        var decision = body["decision"] is JsonValue d && d.TryGetValue<string>(out var dt) ? dt : null;
        if (decision is not ("approve" or "deny")) throw AiApi.Bad("decision must be 'approve' or 'deny'", "decision");
        string? scope = null;
        if (body.TryGetPropertyValue("scope", out var s))
        {
            scope = s is JsonValue sv && sv.TryGetValue<string>(out var st) ? st : null;
            if (scope is not ("once" or "conversation")) throw AiApi.Bad("scope must be 'once' or 'conversation'", "scope");
        }
        var hasArgs = body.TryGetPropertyValue("args", out var args);
        if (hasArgs && args is not JsonObject) throw AiApi.Bad("args must be an object", "args");
        var reason = Text(body, "reason", 1000);
        await Runner.DecideAsync(conversation.Id, approvalId, caller, new AiDecideRequest
        {
            Decision = decision, Scope = scope, HasArgs = hasArgs, Args = args?.DeepClone(), Reason = reason is { Length: > 0 } ? reason : null,
        });
        service.Announce(conversation.UserId, conversation.Id);
        return AiApi.Json(new JsonObject(), 202);
    }

    [HttpPost("conversations/{id}/stop")]
    public async Task<IActionResult> Stop(string id)
    {
        var conversation = await FindAsync(id);
        var runner = Runner;
        // The owner is checked above: the turn ends on its own; the stream says when
        _ = Task.Run(async () =>
        {
            try
            {
                await runner.StopAsync(conversation.Id);
            }
            catch (Exception e)
            {
                logger.LogError("ai: stopping conversation {Id} failed: {Message}", conversation.Id, AiResults.RedactText(e.Message));
            }
        });
        return AiApi.Json(new JsonObject(), 202);
    }

    [HttpPost("conversations/{id}/continue")]
    public async Task<IActionResult> Continue(string id)
    {
        var conversation = await FindAsync(id);
        var started = await Runner.ContinueAsync(conversation.Id, Caller);
        service.Announce(conversation.UserId, conversation.Id);
        return AiApi.Json(new JsonObject { ["turnId"] = started.TurnId, ["seq"] = started.Seq }, 202);
    }

    // ---- usage -------------------------------------------------------------------------------------------------------------------------------------

    private static DateTimeOffset InstantOf(string? raw, string name, DateTimeOffset fallback)
    {
        if (string.IsNullOrEmpty(raw)) return fallback;
        if (!System.Text.RegularExpressions.Regex.IsMatch(raw, @"^\d{4}-\d{2}-\d{2}(T[\d:.]+Z?)?$")
            || !DateTimeOffset.TryParse(raw.Length == 10 ? $"{raw}T00:00:00.000Z" : raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var at))
            throw new AiFieldError($"{name} must be a date (2026-12-30)", name);
        return at;
    }

    /// <summary>The window of a usage query: the last 30 days, or what <c>from</c> and <c>to</c> name.</summary>
    private (string From, string To) Window()
    {
        var today = AiBudget.UtcDayRange(service.Clock());
        var to = InstantOf(Request.Query["to"].FirstOrDefault(), "to", today.To);
        var from = InstantOf(Request.Query["from"].FirstOrDefault(), "from", today.To.AddDays(-30));
        if (from >= to) throw new AiFieldError("from must be before to", "from");
        return (AiBudget.Iso(from), AiBudget.Iso(to));
    }

    private static JsonObject Totals(string key, string value, AiUsageTotals t) => new()
    {
        [key] = value, ["input"] = t.Input, ["output"] = t.Output, ["cacheRead"] = t.CacheRead, ["cacheWrite"] = t.CacheWrite, ["billable"] = t.Billable, ["cost"] = t.Cost,
    };

    private static void SumInto(Dictionary<string, JsonObject> map, string key, string label, string value, AiUsageTotals row)
    {
        if (!map.TryGetValue(key, out var t)) map[key] = t = Totals(label, value, new AiUsageTotals());
        foreach (var (k, v) in new[] { ("input", row.Input), ("output", row.Output), ("cacheRead", row.CacheRead), ("cacheWrite", row.CacheWrite), ("billable", row.Billable) })
            t[k] = t[k]!.GetValue<long>() + v;
        if (row.Cost is { } cost) t["cost"] = (t["cost"]?.GetValue<double>() ?? 0) + cost;
    }

    [HttpGet("usage")]
    public async Task<IActionResult> Usage()
    {
        var caller = Caller;
        var (_, _, paging) = AiApi.Paging(Request.Query);
        var (from, to) = Window();
        var rows = await Store.Usage.ByDayModelAsync(caller.UserId, from, to);
        if (Can("ai:admin"))
            return AiApi.Json(AiApi.PageOf([.. rows.Select(r => Totals("day", r.Day, r).WithModel(r.Model))], paging));
        // A model id is for ai:admin only: the rows of a day are one
        var byDay = new Dictionary<string, JsonObject>();
        foreach (var row in rows) SumInto(byDay, row.Day, "day", row.Day, row);
        return AiApi.Json(AiApi.PageOf([.. byDay.Values], paging));
    }

    [HttpGet("usage/all")]
    public async Task<IActionResult> UsageAll()
    {
        if (!Can("ai:audit")) throw new AiError("forbidden", "This needs the permission ai:audit.", 403);
        var (_, _, paging) = AiApi.Paging(Request.Query);
        var (from, to) = Window();
        var people = await Store.Usage.ByUserAsync(from, to, new QdPageRequest(paging.Skip, paging.Take));
        var rows = await Store.Usage.ByDayModelAsync(null, from, to);
        var byModel = new Dictionary<string, JsonObject>();
        var byDay = new Dictionary<string, JsonObject>();
        foreach (var row in rows)
        {
            SumInto(byModel, row.Model, "model", row.Model, row);
            SumInto(byDay, row.Day, "day", row.Day, row);
        }
        var names = await Store.Conversations.LatestUserNamesAsync([.. people.Items.Select(p => p.UserId)]);
        var items = people.Items.Select(p =>
        {
            var row = Totals("userId", p.UserId, p);
            // userId, userName (omitted when unknown), then the sums
            var ordered = new JsonObject { ["userId"] = p.UserId };
            if (names.TryGetValue(p.UserId, out var name)) ordered["userName"] = name;
            foreach (var (k, v) in row.ToList()) { if (k != "userId") { row.Remove(k); ordered[k] = v; } }
            return (JsonNode?)ordered;
        });
        var body = new JsonObject { ["items"] = new JsonArray([.. items]), ["total"] = people.Total };
        // The totals by model (and so the model ids) only with ai:admin as well
        if (Can("ai:admin")) body["byModel"] = new JsonArray([.. byModel.Values]);
        body["byDay"] = new JsonArray([.. byDay.Values]);
        return AiApi.Json(body);
    }
}

internal static class AiJsonObjectExtensions
{
    public static JsonObject WithModel(this JsonObject row, string model)
    {
        row["model"] = model;
        return row;
    }
}
