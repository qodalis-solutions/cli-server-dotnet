using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Mcp;

namespace Qodalis.Server.Plugin.Content;

/// <summary>
/// The content MCP tools, results are the API's shapes as JSON: <c>content_articles_list</c>, <c>content_article_get</c>,
/// <c>content_comments_queue</c> (read-only) and <c>content_articles_update_status</c>, <c>content_comments_moderate</c>,
/// <c>content_sources_fetch</c> (they change data: no read-only hint, so a read-only client leaves them out). Every call goes
/// through <see cref="ContentService"/>: its permissions and audit apply.
/// </summary>
public sealed class ContentMcpToolProvider(ContentService content) : IMcpToolProvider
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public string? Feature => "content";

    private static McpToolResult Result(object value)
    {
        var structured = JsonSerializer.SerializeToNode(value, value.GetType(), Web) as JsonObject ?? [];
        return McpToolResult.Ok(JsonSerializer.Serialize(value, value.GetType(), new JsonSerializerOptions(Web) { WriteIndented = true }), structured);
    }

    private static Func<JsonObject, McpToolContext, CancellationToken, Task<McpToolResult>> Guarded(Func<JsonObject, ContentActor, CancellationToken, Task<McpToolResult>> fn) =>
        async (args, context, ct) =>
        {
            try
            {
                return await fn(args, ContentActor.Of(context.Principal), ct);
            }
            catch (Exception ex) when (ex is ContentException or ArgumentException or InvalidOperationException)
            {
                return McpToolResult.Error(ex.Message);
            }
        };

    private static List<string> Ids(JsonObject args) =>
        args["ids"] is JsonArray array ? [.. array.Select(n => n?.GetValue<string>() ?? "").Where(s => s.Length > 0)] : [];

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        // a JSON node has one parent: each tool gets its own
        static JsonObject IdsProperty() => new() { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "Ids" };
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "content_articles_list",
                Description = "Lists articles and news links (newest change first), filtered by status, kind, language, source or a search text",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["status"] = McpSchema.Property("string", "draft, scheduled, published, hidden or archived"), ["kind"] = McpSchema.Property("string", "article or link"),
                    ["language"] = McpSchema.Property("string", "A BCP-47 tag"), ["source"] = McpSchema.Property("string", "An importer source id"),
                    ["q"] = McpSchema.Property("string", "Search the title, excerpt and body"), ["page"] = McpSchema.Property("integer", "Page (default 1)"),
                    ["size"] = McpSchema.Property("integer", "Per page (default 20, at most 100)"),
                }),
                RequiredPermissions = [ContentPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, actor, ct) =>
                {
                    var result = await content.ListArticlesAsync(new ContentArticleQuery
                    {
                        Status = McpSchema.GetString(args, "status"), Kind = McpSchema.GetString(args, "kind"), Language = McpSchema.GetString(args, "language"),
                        SourceId = McpSchema.GetString(args, "source"), Q = McpSchema.GetString(args, "q"),
                        Page = (int)Math.Max(McpSchema.GetInt64(args, "page") ?? 1, 1), Size = (int)Math.Clamp(McpSchema.GetInt64(args, "size") ?? 20, 1, 100),
                    }, actor, ct);
                    return Result(new { items = result.Items.Select(a => ContentViews.Summary(a)), total = result.Total });
                }),
            },
            new()
            {
                Name = "content_article_get",
                Description = "One article or link by id or slug, with its body, SEO fields, revision and old slugs",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "An article id or slug") }, "id"),
                RequiredPermissions = [ContentPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, actor, ct) =>
                {
                    var (article, from) = await content.GetArticleAsync(McpSchema.GetString(args, "id") ?? "", actor, ct);
                    return Result(ContentViews.Article(article, from));
                }),
            },
            new()
            {
                Name = "content_articles_update_status",
                Description = "Changes the status of articles: publish, hide, archive or draft (publishing needs content:publish)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["ids"] = IdsProperty(), ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("publish", "hide", "archive", "draft"), ["description"] = "The new status" },
                }, "ids", "action"),
                RequiredPermissions = [ContentPermissions.Write],
                CallAsync = Guarded(async (args, actor, ct) =>
                    Result(new { updated = await content.BulkArticlesAsync(Ids(args), McpSchema.GetString(args, "action") ?? "", actor, ct) })),
            },
            new()
            {
                Name = "content_comments_queue",
                Description = "The comments waiting for moderation (pending), with their reports",
                InputSchema = McpSchema.Object(new JsonObject { ["page"] = McpSchema.Property("integer", "Page (default 1)"), ["size"] = McpSchema.Property("integer", "Per page (default 20)") }),
                RequiredPermissions = [ContentPermissions.ModerateComments],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = Guarded(async (args, actor, ct) =>
                {
                    var (items, total) = await content.ListCommentsAsync(new ContentCommentQuery
                    {
                        Status = ContentCommentStatuses.Pending, Page = (int)Math.Max(McpSchema.GetInt64(args, "page") ?? 1, 1), Size = (int)Math.Clamp(McpSchema.GetInt64(args, "size") ?? 20, 1, 100),
                    }, actor, ct);
                    return Result(new { items, total });
                }),
            },
            new()
            {
                Name = "content_comments_moderate",
                Description = "Approves, marks as spam, deletes or returns to pending the comments with these ids",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["ids"] = IdsProperty(), ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("approve", "spam", "delete", "pending"), ["description"] = "What to do" },
                }, "ids", "action"),
                RequiredPermissions = [ContentPermissions.ModerateComments],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = Guarded(async (args, actor, ct) =>
                    Result(new { updated = await content.ModerateCommentsAsync(Ids(args), McpSchema.GetString(args, "action") ?? "", actor, ct) })),
            },
            new()
            {
                Name = "content_sources_fetch",
                Description = "Fetches a feed source now and adds its new items; answers how many items were fetched, added and skipped",
                InputSchema = McpSchema.Object(new JsonObject { ["id"] = McpSchema.Property("string", "The source id") }, "id"),
                RequiredPermissions = [ContentPermissions.Sources],
                CallAsync = Guarded(async (args, actor, ct) => Result(await content.FetchSourceAsync(McpSchema.GetString(args, "id") ?? "", actor, ct))),
            },
        ];
        return Task.FromResult(tools);
    }
}
