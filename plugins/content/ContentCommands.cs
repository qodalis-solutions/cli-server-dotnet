using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Content;

/// <summary>
/// The <c>content</c> terminal commands (output v2): <c>content articles list|show|publish|hide|rm</c>,
/// <c>content sources list|fetch</c>, <c>content comments queue|approve|spam|rm</c> and <c>content stats</c>. They call
/// <see cref="ContentService"/>, so the permissions and the audit are the API's (a missing permission is an <c>Error:</c> line).
/// </summary>
public sealed class ContentCommands : ContentProcessor
{
    public ContentCommands(ContentService service, IServiceProvider services) : base(service, services, "content", "Articles, news links, feed sources and comments")
    {
        Module = "content";
        Icon = "📰";
        RequiredPermissions = [ContentPermissions.Read];
        Documentation = "Manages the content plugin from the terminal: articles and news links, the feed importer sources and the comment moderation queue. " +
                        "The same permissions as the API: content:read, content:write, content:publish, content:sources, comments:moderate, content:admin.";
        Processors = [new ArticlesProcessor(service, services), new SourcesProcessor(service, services), new CommentsProcessor(service, services), new StatsProcessor(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct) =>
        Task.FromResult(WriteSubCommands(output, "content", "Content", Processors!));

    internal static int WriteSubCommands(ICliOutput output, string path, string title, IEnumerable<ICliCommandProcessor> processors)
    {
        var list = processors.ToList();
        output.Heading(title, icon: "file-text");
        output.Table(list.Select(p => new object?[] { p.Command, p.Description }).ToList(), [Col.Code("Command"), Col.Text("Description")],
            new CliTableOptions { RowCommand = row => list.First(p => p.Command == (string)((object?[])row)[0]!).ValueRequired == true ? null : $"{path} {((object?[])row)[0]}" });
        return 0;
    }
}

/// <summary>The base of the content processors: the caller from the request, then the body; any error is one <c>Error:</c> line.</summary>
public abstract class ContentProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    protected static readonly Dictionary<string, string> StatusTones = new()
    {
        [ContentStatuses.Published] = CliTones.Success, [ContentStatuses.Scheduled] = CliTones.Info, [ContentStatuses.Draft] = CliTones.Warning,
        [ContentStatuses.Hidden] = CliTones.Muted, [ContentStatuses.Archived] = CliTones.Muted,
        [ContentCommentStatuses.Approved] = CliTones.Success, [ContentCommentStatuses.Pending] = CliTones.Warning, [ContentCommentStatuses.Spam] = CliTones.Error,
        [ContentCommentStatuses.Deleted] = CliTones.Muted,
    };

    private readonly IServiceProvider _services;

    protected ContentProcessor(ContentService service, IServiceProvider services, string command, string description)
    {
        Service = service;
        _services = services;
        Command = command;
        Description = description;
    }

    protected ContentService Service { get; }

    public override string Command { get; set; }
    public override string Description { get; set; }

    protected abstract Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct);

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var principal = _services.GetService<IHttpContextAccessor>().GetQdPrincipal();
            return await RunAsync(command, output, ContentActor.Of(principal), cancellationToken);
        }
        catch (Exception ex) when (ex is ContentException or ArgumentException or InvalidOperationException)
        {
            output.Error($"Error: {ex.Message}");
            return 1;
        }
    }

    protected static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) && v switch { bool b => b, string s => s == "true", JsonElement { ValueKind: JsonValueKind.True } => true, _ => false };

    protected static string? Text(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) ? v switch { string s => s, JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(), _ => null } : null;

    protected static IReadOnlyList<string> Positionals(CliProcessCommand command) => QdValueHelpers.GetPositionals(command);

    protected static CliCommandParameterDescriptor Param(string name, string description, CommandParameterType type = CommandParameterType.String) =>
        new() { Name = name, Description = description, Type = type };

    protected static int Json(ICliOutput output, object value)
    {
        output.Text(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }

    /// <summary>A command that takes ids or slugs as its values.</summary>
    protected void TakesValue()
    {
        AcceptsRawInput = true;
        ValueRequired = true;
    }
}

internal sealed class ArticlesProcessor : ContentProcessor
{
    public ArticlesProcessor(ContentService service, IServiceProvider services) : base(service, services, "articles", "List, show, publish, hide and delete articles")
    {
        Processors = [new ListArticles(service, services), new ShowArticle(service, services), new StatusArticles(service, services, "publish", "publish", "Publishes articles or links (content:publish)"),
            new StatusArticles(service, services, "hide", "hide", "Hides articles or links: tombstones for the importers (content:write)"), new RemoveArticles(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct) =>
        Task.FromResult(ContentCommands.WriteSubCommands(output, "content articles", Description, Processors!));
}

internal sealed class ListArticles : ContentProcessor
{
    public ListArticles(ContentService service, IServiceProvider services) : base(service, services, "list", "Lists articles and links, newest change first")
    {
        Parameters =
        [
            Param("status", "draft, scheduled, published, hidden or archived"), Param("source", "Only what this importer source added"), Param("q", "Search the title, excerpt and body"),
            Param("json", "Print the result as JSON", CommandParameterType.Boolean), .. QdPaging.Parameters(),
        ];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var result = await Service.ListArticlesAsync(new ContentArticleQuery
        {
            Status = Text(command, "status"), SourceId = Text(command, "source"), Q = Text(command, "q"), Sort = "-updatedAt",
            Page = page.Skip / Math.Max(page.Take, 1) + 1, Size = Math.Min(page.Take, 100),
        }, actor, ct);
        if (Flag(command, "json")) return Json(output, new { items = result.Items.Select(a => ContentViews.Summary(a)), total = result.Total });
        output.Table(result.Items.Select(a => new object?[] { a.Id, a.Title, a.Kind, a.Status, a.Language ?? "", a.PublishedAt, a.CommentCount }).ToList(),
            [Col.Code("Id"), Col.Text("Title"), Col.Text("Kind"), Col.Status("Status", StatusTones), Col.Text("Language"), Col.DateTime("Published"), Col.Number("Comments")],
            new CliTableOptions { Total = result.Total, Page = page });
        return 0;
    }
}

internal sealed class ShowArticle : ContentProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public ShowArticle(ContentService service, IServiceProvider services) : base(service, services, "show", "Shows an article by id or slug")
    {
        TakesValue();
        Parameters = [Param("json", "Print the article as JSON", CommandParameterType.Boolean)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("an id or slug is required");
        var (article, from) = await Service.GetArticleAsync(id, actor, ct);
        if (Flag(command, "json")) return Json(output, ContentViews.Article(article, from));
        output.Heading(article.Title);
        output.KeyValue(new List<KeyValuePair<string, object?>>
        {
            new("Id", article.Id), new("Slug", article.Slug), new("Kind", article.Kind), new("Status", article.Status), new("Language", article.Language),
            new("Published", article.PublishedAt?.ToString("u")), new("Publish at", article.PublishAt?.ToString("u")), new("Source", article.SourceUrl),
            new("Categories", string.Join(", ", article.Categories)), new("Tags", string.Join(", ", article.Tags)), new("Comments", $"{article.CommentCount} ({article.CommentsMode})"),
            new("Revision", article.Revision),
        });
        if (!string.IsNullOrEmpty(article.Excerpt)) output.Text(article.Excerpt);
        return 0;
    }
}

internal sealed class StatusArticles : ContentProcessor
{
    private readonly string _action;

    public StatusArticles(ContentService service, IServiceProvider services, string command, string action, string description) : base(service, services, command, description)
    {
        _action = action;
        TakesValue();
        RequiredPermissions = [action == "publish" ? ContentPermissions.Publish : ContentPermissions.Write];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct)
    {
        var ids = Positionals(command);
        if (ids.Count == 0) throw new ArgumentException("one or more ids are required");
        var resolved = new List<string>();
        foreach (var id in ids) resolved.Add((await Service.FindAsync(id, ct)).Article?.Id ?? id);
        var updated = await Service.BulkArticlesAsync(resolved, _action, actor, ct);
        output.Success($"{updated} of {ids.Count} article(s) changed ({_action})");
        return 0;
    }
}

internal sealed class RemoveArticles : ContentProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public RemoveArticles(ContentService service, IServiceProvider services) : base(service, services, "rm", "Deletes articles for good: an importer may add them again (content:admin). Prefer hide")
    {
        TakesValue();
        RequiredPermissions = [ContentPermissions.Admin];
        Parameters = [Param("yes", "Do not ask for confirmation", CommandParameterType.Boolean)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct)
    {
        var ids = Positionals(command);
        if (ids.Count == 0) throw new ArgumentException("one or more ids are required");
        if (!Flag(command, "yes") && !await output.ConfirmAsync($"Delete {ids.Count} article(s) and their comments?", flag: "yes")) return 1;
        var resolved = new List<string>();
        foreach (var id in ids) resolved.Add((await Service.FindAsync(id, ct)).Article?.Id ?? id);
        var updated = await Service.BulkArticlesAsync(resolved, "delete", actor, ct);
        output.Success($"{updated} of {ids.Count} article(s) deleted");
        return 0;
    }
}

internal sealed class SourcesProcessor : ContentProcessor
{
    public SourcesProcessor(ContentService service, IServiceProvider services) : base(service, services, "sources", "List the feed sources and fetch them now")
    {
        Processors = [new ListSources(service, services), new FetchSource(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct) =>
        Task.FromResult(ContentCommands.WriteSubCommands(output, "content sources", Description, Processors!));
}

internal sealed class ListSources : ContentProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public ListSources(ContentService service, IServiceProvider services) : base(service, services, "list", "Lists the feed sources")
    {
        Parameters = [Param("json", "Print the result as JSON", CommandParameterType.Boolean), .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var all = (await Service.ListSourcesAsync(actor, ct)).OrderBy(s => s.Name, StringComparer.Ordinal).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
        var sources = all.Skip(page.Skip).Take(Math.Min(page.Take, 100)).ToList();
        if (Flag(command, "json")) return Json(output, new { items = sources.Select(ContentViews.Source), total = all.Count });
        output.Table(sources.Select(s => new object?[] { s.Id, s.Name, s.Enabled ? "enabled" : "disabled", s.IntervalMinutes, s.LastFetchedAt, s.LastError ?? "" }).ToList(),
            [Col.Code("Id"), Col.Text("Name"), Col.Status("State", new() { ["enabled"] = CliTones.Success, ["disabled"] = CliTones.Muted }), Col.Number("Every (min)"), Col.DateTime("Last fetch"), Col.Text("Last error")],
            new CliTableOptions { Total = all.Count, Page = page });
        return 0;
    }
}

internal sealed class FetchSource : ContentProcessor
{
    public FetchSource(ContentService service, IServiceProvider services) : base(service, services, "fetch", "Fetches a source's feed now (content:sources)")
    {
        TakesValue();
        RequiredPermissions = [ContentPermissions.Sources];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct)
    {
        var id = Positionals(command).FirstOrDefault() ?? throw new ArgumentException("a source id is required");
        var result = await Service.FetchSourceAsync(id, actor, ct);
        if (result.Error != null)
        {
            output.Error($"Error: {result.Error}");
            return 1;
        }
        output.Success($"fetched {result.Fetched}, added {result.Added}, skipped {result.Skipped}");
        return 0;
    }
}

internal sealed class CommentsProcessor : ContentProcessor
{
    public CommentsProcessor(ContentService service, IServiceProvider services) : base(service, services, "comments", "The comment moderation queue")
    {
        RequiredPermissions = [ContentPermissions.ModerateComments];
        Processors = [new CommentQueue(service, services), new ModerateComments(service, services, "approve", "approve", "Approves comments"),
            new ModerateComments(service, services, "spam", "spam", "Marks comments as spam"), new ModerateComments(service, services, "rm", "delete", "Deletes comments")];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct) =>
        Task.FromResult(ContentCommands.WriteSubCommands(output, "content comments", Description, Processors!));
}

internal sealed class CommentQueue : ContentProcessor
{
    public CommentQueue(ContentService service, IServiceProvider services) : base(service, services, "queue", "Lists the comments waiting for moderation")
    {
        Parameters = [Param("json", "Print the result as JSON", CommandParameterType.Boolean), .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct)
    {
        var page = QdPaging.From(command);
        var (items, total) = await Service.ListCommentsAsync(new ContentCommentQuery
        {
            Status = ContentCommentStatuses.Pending, Page = page.Skip / Math.Max(page.Take, 1) + 1, Size = Math.Min(page.Take, 100),
        }, actor, ct);
        if (Flag(command, "json")) return Json(output, new { items, total });
        output.Table(items.Select(c => new object?[] { c.Id, c.AuthorName, c.ArticleTitle ?? "", c.Body.Length > 80 ? c.Body[..80] + "…" : c.Body, c.ReportCount, c.CreatedAt }).ToList(),
            [Col.Code("Id"), Col.Text("Author"), Col.Text("Article"), Col.Text("Comment"), Col.Number("Reports"), Col.DateTime("Created")],
            new CliTableOptions { Total = total, Page = page });
        return 0;
    }
}

internal sealed class ModerateComments : ContentProcessor
{
    private readonly string _action;

    public ModerateComments(ContentService service, IServiceProvider services, string command, string action, string description) : base(service, services, command, description)
    {
        _action = action;
        // Approving and marking as spam can be undone by moderating again; deleting cannot
        Destructive = action == "delete" ? true : null;
        TakesValue();
        RequiredPermissions = [ContentPermissions.ModerateComments];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct)
    {
        var ids = Positionals(command);
        if (ids.Count == 0) throw new ArgumentException("one or more comment ids are required");
        var updated = await Service.ModerateCommentsAsync(ids, _action, actor, ct);
        output.Success($"{updated} of {ids.Count} comment(s) changed ({_action})");
        return 0;
    }
}

internal sealed class StatsProcessor : ContentProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public StatsProcessor(ContentService service, IServiceProvider services) : base(service, services, "stats", "Articles per status, comments waiting, sources and the last import")
    {
        Parameters = [Param("json", "Print the result as JSON", CommandParameterType.Boolean)];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, ContentActor actor, CancellationToken ct)
    {
        var stats = await Service.StatsAsync(actor, ct);
        if (Flag(command, "json")) return Json(output, stats);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(stats, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var root = doc.RootElement;
        var rows = root.GetProperty("articles").EnumerateObject().Select(p => new KeyValuePair<string, object?>($"Articles ({p.Name})", p.Value.GetInt32())).ToList();
        rows.Add(new("Comments waiting", root.GetProperty("pendingComments").GetInt32()));
        rows.Add(new("Sources", root.GetProperty("sources").GetInt32()));
        rows.Add(new("Last import", root.GetProperty("lastImport").ValueKind == JsonValueKind.Null ? "never" : root.GetProperty("lastImport").GetString()));
        output.KeyValue(rows);
        return 0;
    }
}
