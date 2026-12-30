using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The <c>site</c> terminal commands (output v2): <c>site sites list</c>, <c>site pages list|publish|unpublish|rm</c>, <c>site publish</c>, <c>site versions list|activate</c>,
/// <c>site redirects list|add|rm</c>, <c>site parts list|show|rm</c>, <c>site forms list|submissions</c>, <c>site media list|rm</c> and <c>site export</c>. They call <see cref="SiteService"/>, so the permissions and the
/// audit are the API's (a missing permission is an <c>Error:</c> line). <c>site</c> alone lists the sites.
/// </summary>
public sealed class SiteCommands : SiteProcessor
{
    private readonly SitesProcessor _sites;

    public SiteCommands(SiteService service, IServiceProvider services) : base(service, services, "site", "Site builder: sites, pages, publishing, versions, redirects, forms and uploads")
    {
        Module = "site";
        Icon = "🌐";
        RequiredPermissions = [SitePermissions.Read];
        Documentation = "Manages the site plugin from the terminal: sites, pages, versions, redirects, forms and uploads. The same permissions as the API: site:read, site:edit, site:publish, site:design, site:forms, site:admin. " +
                        "This server does not render sites: publish from the Console or with `site-engine publish`.";
        _sites = new SitesProcessor(service, services);
        Processors =
        [
            _sites, new PagesProcessor(service, services), new PublishProcessor(service, services), new VersionsProcessor(service, services), new RedirectsProcessor(service, services),
            new PartsProcessor(service, services), new FormsProcessor(service, services), new MediaProcessor(service, services), new DataProcessor(service, services), new ExportProcessor(service, services),
        ];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => _sites.RunDefaultAsync(command, output, caller, ct);
}

/// <summary>The base of the site processors: the caller from the request, then the body; any error is one <c>Error:</c> line.</summary>
public abstract class SiteProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    protected const string ClientRender = "this server does not render sites: publish from the Console or with `site-engine publish`";

    protected static readonly Dictionary<string, string> StatusTones = new()
    {
        ["published"] = CliTones.Success, ["changed"] = CliTones.Info, ["draft"] = CliTones.Warning, ["new"] = CliTones.Warning, ["read"] = CliTones.Muted, ["spam"] = CliTones.Error, ["approved"] = CliTones.Success,
    };

    private readonly IServiceProvider _services;

    protected SiteProcessor(SiteService service, IServiceProvider services, string command, string description)
    {
        Service = service;
        _services = services;
        Command = command;
        Description = description;
    }

    protected SiteService Service { get; }

    public override string Command { get; set; }
    public override string Description { get; set; }

    protected abstract Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct);

    /// <summary>What a command group runs when no sub-command is named.</summary>
    internal Task<int> RunDefaultAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => RunAsync(command, output, caller, ct);

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            return await RunAsync(command, output, SiteHttp.CallerOf(_services.GetService<IHttpContextAccessor>().GetQdPrincipal()), cancellationToken);
        }
        catch (Exception ex) when (ex is SiteException or ArgumentException or InvalidOperationException)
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

    protected static CliCommandParameterDescriptor JsonParam => Param("json", "Print the result as JSON", CommandParameterType.Boolean);

    /// <summary>A command that takes ids as its values.</summary>
    protected void TakesValue()
    {
        AcceptsRawInput = true;
        ValueRequired = true;
    }

    protected static string One(CliProcessCommand command, string usage) => Positionals(command).FirstOrDefault() ?? throw new SiteException(usage);

    /// <summary>The service's query of the page the command asks for (and the page it shows).</summary>
    protected static (QdPageRequest Page, Dictionary<string, string?> Query) Paging(CliProcessCommand command)
    {
        var page = QdPaging.From(command);
        var size = Math.Min(page.Take, 100);
        return (page, new Dictionary<string, string?> { ["page"] = (page.Skip / Math.Max(size, 1) + 1).ToString(CultureInfo.InvariantCulture), ["size"] = size.ToString(CultureInfo.InvariantCulture) });
    }

    protected static int Json(ICliOutput output, JsonObject result)
    {
        output.Text(new JsonObject { ["items"] = result["items"]?.DeepClone(), ["total"] = result["total"]?.DeepClone() }.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return 0;
    }

    protected static IEnumerable<JsonObject> Items(JsonObject result) => result["items"] is JsonArray a ? a.OfType<JsonObject>() : [];
    protected static int Total(JsonObject result) => result["total"]?.GetValue<int>() ?? 0;
    protected static string S(JsonNode? node) => node is JsonValue ? node.ToString() : node == null ? "" : node.ToJsonString();
    protected static long N(JsonNode? node) => node is JsonValue && long.TryParse(node.ToString(), CultureInfo.InvariantCulture, out var n) ? n : 0;

    /// <summary>The table of a list, or <paramref name="empty"/> when there is none.</summary>
    protected static int Table(ICliOutput output, JsonObject result, string empty, IReadOnlyList<CliColumn> columns, Func<JsonObject, object?[]> row, QdPageRequest page, Func<object?[], string?>? rowCommand = null)
    {
        var items = Items(result).ToList();
        if (items.Count == 0)
        {
            output.Info(empty);
            return 0;
        }
        output.Table(items.Select(row).ToList(), columns, new CliTableOptions { Total = Total(result), Page = page, RowCommand = rowCommand == null ? null : r => rowCommand((object?[])r) });
        return 0;
    }
}

internal sealed class SitesProcessor : SiteProcessor
{
    public SitesProcessor(SiteService service, IServiceProvider services) : base(service, services, "sites", "Sites: list")
    {
        Processors = [new SitesList(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => ((SiteProcessor)Processors!.First()).RunDefaultAsync(command, output, caller, ct);
}

internal sealed class SitesList : SiteProcessor
{
    public SitesList(SiteService service, IServiceProvider services) : base(service, services, "list", "Lists the sites: address, pages and whether a version is live")
    {
        RequiredPermissions = [SitePermissions.Read];
        Parameters = [JsonParam, .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var (page, query) = Paging(command);
        var result = await Service.ListSitesAsync(query);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No sites.", [Col.Code("Id"), Col.Text("Name"), Col.Text("Address"), Col.Text("Hosts"), Col.Number("Pages"), Col.Text("State")],
            s => [S(s["id"]), S(s["name"]), S(s["url"]), string.Join(", ", (s["hosts"] as JsonArray ?? []).Select(S)), N(s["pageCount"]), s["activeVersionId"] != null ? "live" : "not published"],
            page, r => $"site pages list {r[0]}");
    }
}

internal sealed class PagesProcessor : SiteProcessor
{
    public PagesProcessor(SiteService service, IServiceProvider services) : base(service, services, "pages", "Pages: list, publish, unpublish, rm")
    {
        Processors = [new PagesList(service, services), new PagesPublish(service, services, "publish", "Publishes pages at their current revision (the whole site is built again)"),
            new PagesPublish(service, services, "unpublish", "Takes pages off the site (they become drafts)"), new PagesRm(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => ((PagesList)Processors!.First()).RunDefaultAsync(command, output, caller, ct);
}

internal sealed class PagesList : SiteProcessor
{
    public PagesList(SiteService service, IServiceProvider services) : base(service, services, "list", "Lists the pages of a site in tree order: path, state and layout")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Read];
        Parameters = [Param("state", "draft, published or changed"), JsonParam, .. QdPaging.Parameters()];
        Examples = [new CliCommandExample("site pages list 01H... --state changed", "Pages with unpublished changes")];
    }


    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var siteId = One(command, "name the site: site pages list <site>");
        var (page, query) = Paging(command);
        if (Text(command, "state") is { Length: > 0 } state) query["state"] = state;
        var result = await Service.ListPagesAsync(siteId, query);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No pages.", [Col.Code("Id"), Col.Code("Path"), Col.Text("Title"), Col.Text("Layout"), Col.Status("State", StatusTones), Col.DateTime("Updated")],
            p => [S(p["id"]), S(p["path"]), S(p["title"]), S(p["layout"]), S(p["state"]), S(p["updatedAt"])], page);
    }
}

/// <summary><c>site pages publish|unpublish &lt;page&gt;...</c>: this server cannot render, so it answers how to publish.</summary>
internal sealed class PagesPublish : SiteProcessor
{
    public PagesPublish(SiteService service, IServiceProvider services, string command, string description) : base(service, services, command, description)
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Publish];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        if (Positionals(command).Count == 0) throw new SiteException($"name the pages: site pages {Command} <page>...");
        throw new SiteException(ClientRender);
    }
}

internal sealed class PagesRm : SiteProcessor
{
    public PagesRm(SiteService service, IServiceProvider services) : base(service, services, "rm", "Deletes pages (a published page must be unpublished first)")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Edit];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var ids = Positionals(command);
        if (ids.Count == 0) throw new SiteException("name the pages: site pages rm <page>...");
        foreach (var id in ids) await Service.DeletePageAsync(id, caller);
        output.Success($"Deleted {ids.Count} page(s).");
        return 0;
    }
}

internal sealed class PublishProcessor : SiteProcessor
{
    public PublishProcessor(SiteService service, IServiceProvider services) : base(service, services, "publish", "Publishes the site again (a new version with the current menus, theme and uploads)")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Publish];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        One(command, "name the site: site publish <site>");
        throw new SiteException(ClientRender);
    }
}

internal sealed class VersionsProcessor : SiteProcessor
{
    public VersionsProcessor(SiteService service, IServiceProvider services) : base(service, services, "versions", "Site versions: list, activate")
    {
        Processors = [new VersionsList(service, services), new VersionsActivate(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => ((VersionsList)Processors!.First()).RunDefaultAsync(command, output, caller, ct);
}

internal sealed class VersionsList : SiteProcessor
{
    public VersionsList(SiteService service, IServiceProvider services) : base(service, services, "list", "Lists the versions of a site, newest first; the live one is marked")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Read];
        Parameters = [JsonParam, .. QdPaging.Parameters()];
    }


    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var siteId = One(command, "name the site: site versions list <site>");
        var (page, query) = Paging(command);
        var result = await Service.ListVersionsAsync(siteId, query);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No versions.", [Col.Code("Id"), Col.Number("Number"), Col.Text("Live"), Col.Number("Files"), Col.DateTime("Created"), Col.Text("Note")],
            v => [S(v["id"]), N(v["number"]), v["active"]?.GetValue<bool>() == true ? "live" : "", N(v["fileCount"]), S(v["createdAt"]), S(v["note"])], page);
    }
}

internal sealed class VersionsActivate : SiteProcessor
{
    public VersionsActivate(SiteService service, IServiceProvider services) : base(service, services, "activate", "Makes a version the live one (a rollback)")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Publish];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var version = await Service.ActivateVersionAsync(One(command, "name the version: site versions activate <version>"), caller);
        output.Success($"Version {S(version["number"])} is live.");
        return 0;
    }
}

internal sealed class RedirectsProcessor : SiteProcessor
{
    public RedirectsProcessor(SiteService service, IServiceProvider services) : base(service, services, "redirects", "Redirects: list, add, rm")
    {
        Processors = [new RedirectsList(service, services), new RedirectsAdd(service, services), new RedirectsRm(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => ((RedirectsList)Processors!.First()).RunDefaultAsync(command, output, caller, ct);
}

internal sealed class RedirectsList : SiteProcessor
{
    public RedirectsList(SiteService service, IServiceProvider services) : base(service, services, "list", "Lists the redirects of a site")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Read];
        Parameters = [JsonParam, .. QdPaging.Parameters()];
    }


    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var siteId = One(command, "name the site: site redirects list <site>");
        var (page, query) = Paging(command);
        var result = await Service.ListRedirectsAsync(siteId, query);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No redirects.", [Col.Code("Id"), Col.Code("From"), Col.Code("To"), Col.Text("Kind")],
            r => [S(r["id"]), S(r["fromPath"]), S(r["toPath"]), r["auto"]?.GetValue<bool>() == true ? "automatic" : "manual"], page);
    }
}

internal sealed class RedirectsAdd : SiteProcessor
{
    public RedirectsAdd(SiteService service, IServiceProvider services) : base(service, services, "add", "Adds a redirect: site redirects add <site> <from> <to>")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Publish];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var args = Positionals(command);
        if (args.Count < 3 || args[0] == "" || args[1] == "" || args[2] == "") throw new SiteException("usage: site redirects add <site> <from> <to>");
        var r = await Service.CreateRedirectAsync(args[0], new JsonObject { ["fromPath"] = args[1], ["toPath"] = args[2] }, caller);
        output.Success($"Redirect {S(r["fromPath"])} -> {S(r["toPath"])} added ({S(r["id"])}).");
        return 0;
    }
}

internal sealed class RedirectsRm : SiteProcessor
{
    public RedirectsRm(SiteService service, IServiceProvider services) : base(service, services, "rm", "Deletes a redirect")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Publish];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        await Service.DeleteRedirectAsync(One(command, "name the redirect: site redirects rm <id>"), caller);
        output.Success("Redirect deleted.");
        return 0;
    }
}

internal sealed class PartsProcessor : SiteProcessor
{
    public PartsProcessor(SiteService service, IServiceProvider services) : base(service, services, "parts", "Parts (headers, footers, shared sections, snippets, templates): list, show, rm")
    {
        Processors = [new PartsList(service, services), new PartsShow(service, services), new PartsRm(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => ((PartsList)Processors!.First()).RunDefaultAsync(command, output, caller, ct);
}

internal sealed class PartsList : SiteProcessor
{
    public PartsList(SiteService service, IServiceProvider services) : base(service, services, "list", "Lists the parts of a site: headers, footers, shared sections, snippets and templates")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Read];
        Parameters = [Param("kind", "header, footer, shared, snippet or template"), Param("q", "Part of the name"), JsonParam, .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var siteId = One(command, "name the site: site parts list <site>");
        var (page, query) = Paging(command);
        if (Text(command, "kind") is { Length: > 0 } kind) query["kind"] = kind;
        if (Text(command, "q") is { Length: > 0 } q) query["q"] = q;
        var result = await Service.ListPartsAsync(siteId, query);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No parts.", [Col.Code("Id"), Col.Text("Kind"), Col.Text("Name"), Col.Number("Revision"), Col.DateTime("Updated")],
            p => [S(p["id"]), S(p["kind"]), S(p["name"]), N(p["revision"]), S(p["updatedAt"])], page, r => $"site parts show {r[0]}");
    }
}

internal sealed class PartsShow : SiteProcessor
{
    public PartsShow(SiteService service, IServiceProvider services) : base(service, services, "show", "Shows a part with its document and where it is used")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Read];
        Parameters = [JsonParam];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var id = One(command, "name the part: site parts show <part>");
        var part = await Service.GetPartAsync(id);
        var usage = await Service.PartUsageAsync(id);
        if (Flag(command, "json"))
        {
            part["usage"] = usage;
            output.Text(part.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return 0;
        }
        output.Text($"{S(part["name"])} ({S(part["kind"])}), revision {S(part["revision"])}, {S(part["updatedAt"])}");
        var used = ((usage["siteFields"] as JsonArray) ?? []).Select(f => $"site {S(f)}")
            .Concat(((usage["pages"] as JsonArray) ?? []).OfType<JsonObject>().Select(p => $"page {S(p["path"])} ({string.Join(", ", ((p["uses"] as JsonArray) ?? []).Select(S))})"))
            .Concat(((usage["parts"] as JsonArray) ?? []).OfType<JsonObject>().Select(p => $"part {S(p["name"])}")).ToList();
        output.Text($"Used by: {(used.Count == 0 ? "nothing" : string.Join("; ", used))}");
        output.Text(part["document"]?.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) ?? "");
        return 0;
    }
}

internal sealed class PartsRm : SiteProcessor
{
    public PartsRm(SiteService service, IServiceProvider services) : base(service, services, "rm", "Deletes parts (a part that is used cannot be deleted)")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Edit];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var ids = Positionals(command);
        if (ids.Count == 0) throw new SiteException("name the parts: site parts rm <part>...");
        foreach (var id in ids) await Service.DeletePartAsync(id, caller);
        output.Success($"Deleted {ids.Count} part(s).");
        return 0;
    }
}

internal sealed class FormsProcessor : SiteProcessor
{
    public FormsProcessor(SiteService service, IServiceProvider services) : base(service, services, "forms", "Forms: list, submissions")
    {
        Processors = [new FormsList(service, services), new FormsSubmissions(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => ((FormsList)Processors!.First()).RunDefaultAsync(command, output, caller, ct);
}

internal sealed class FormsList : SiteProcessor
{
    public FormsList(SiteService service, IServiceProvider services) : base(service, services, "list", "Lists the forms of a site with their submission counts")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Read];
        Parameters = [JsonParam, .. QdPaging.Parameters()];
    }


    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var siteId = One(command, "name the site: site forms list <site>");
        var (page, query) = Paging(command);
        var result = await Service.ListFormsAsync(siteId, query);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No forms.", [Col.Code("Id"), Col.Text("Name"), Col.Number("Fields"), Col.Number("Submissions"), Col.Number("New")],
            f => [S(f["id"]), S(f["name"]), (f["fields"] as JsonArray)?.Count ?? 0, N(f["submissionCount"]), N(f["newCount"])], page, r => $"site forms submissions {r[0]}");
    }
}

internal sealed class FormsSubmissions : SiteProcessor
{
    public FormsSubmissions(SiteService service, IServiceProvider services) : base(service, services, "submissions", "Lists the submissions of a form, newest first")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Forms];
        Parameters = [Param("status", "new, read, spam or approved"), JsonParam, .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var formId = One(command, "name the form: site forms submissions <form>");
        var (page, query) = Paging(command);
        if (Text(command, "status") is { Length: > 0 } status) query["status"] = status;
        var result = await Service.ListSubmissionsAsync(formId, query, caller);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No submissions.", [Col.Code("Id"), Col.DateTime("Received"), Col.Status("Status", StatusTones), Col.Code("Page"), Col.Text("Data")],
            s =>
            {
                var data = string.Join("; ", (s["data"] as JsonObject ?? []).Select(p => $"{p.Key}={S(p.Value)}"));
                return [S(s["id"]), S(s["createdAt"]), S(s["status"]), S(s["pagePath"]), data.Length > 120 ? data[..120] : data];
            }, page);
    }
}

internal sealed class DataProcessor : SiteProcessor
{
    public DataProcessor(SiteService service, IServiceProvider services) : base(service, services, "data", "Dynamic data: collections of a site, data sets")
    {
        Processors = [new DataCollectionsList(service, services), new DataSetsList(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => ((DataCollectionsList)Processors!.First()).RunDefaultAsync(command, output, caller, ct);
}

internal sealed class DataCollectionsList : SiteProcessor
{
    public DataCollectionsList(SiteService service, IServiceProvider services) : base(service, services, "collections", "Lists the collections the server offers a site, and whether the site may use them: site data collections <site>")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Read];
        Parameters = [JsonParam, .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var siteId = One(command, "name the site: site data collections <site>");
        var (page, query) = Paging(command);
        var result = await Service.ListCollectionsAsync(siteId, query, caller);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No collections.", [Col.Code("Collection"), Col.Text("Label"), Col.Text("Key"), Col.Text("Fields"), Col.Text("Allowed")],
            c => [S(c["id"]), S(c["label"]), S(c["keyField"]), string.Join(", ", (c["fields"] as JsonArray ?? []).Select(f => S(f?["name"]))), c["allowed"]?.GetValue<bool>() == true ? "yes" : "no"], page);
    }
}

internal sealed class DataSetsList : SiteProcessor
{
    public DataSetsList(SiteService service, IServiceProvider services) : base(service, services, "sets", "Lists the data sets (collections made of a query of the data explorer): site data sets")
    {
        RequiredPermissions = [SitePermissions.Admin];
        Parameters = [JsonParam, .. QdPaging.Parameters()];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var (page, query) = Paging(command);
        var result = await Service.ListDatasetsAsync(query, caller);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No data sets.", [Col.Code("Id"), Col.Text("Name"), Col.Text("Source"), Col.Text("Key"), Col.Text("Fields")],
            d => [S(d["id"]), S(d["name"]), S(d["source"]), S(d["keyField"]), (d["fields"] as JsonArray)?.Count.ToString() ?? "0"], page);
    }
}

internal sealed class MediaProcessor : SiteProcessor
{
    public MediaProcessor(SiteService service, IServiceProvider services) : base(service, services, "media", "Files of Files linked to a site: list, rm")
    {
        Processors = [new MediaList(service, services), new MediaRm(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct) => ((MediaList)Processors!.First()).RunDefaultAsync(command, output, caller, ct);
}

internal sealed class MediaList : SiteProcessor
{
    public MediaList(SiteService service, IServiceProvider services) : base(service, services, "list", "Lists the files of Files linked to a site")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Read];
        Parameters = [Param("q", "Text in the file name or the alt text"), JsonParam, .. QdPaging.Parameters()];
    }


    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var siteId = One(command, "name the site: site media list <site>");
        var (page, query) = Paging(command);
        if (Text(command, "q") is { Length: > 0 } q) query["q"] = q;
        var result = await Service.ListMediaAsync(siteId, query);
        if (Flag(command, "json")) return Json(output, result);
        return Table(output, result, "No files linked.", [Col.Code("Id"), Col.Text("Path"), Col.Text("Type"), Col.Number("Bytes"), Col.Text("Status"), Col.Text("Alt")],
            m => [S(m["id"]), S(m["path"]), S(m["mime"]), N(m["size"]), S(m["status"]), S(m["alt"])], page);
    }
}

internal sealed class MediaRm : SiteProcessor
{
    public MediaRm(SiteService service, IServiceProvider services) : base(service, services, "rm", "Unlinks files from a site (the files stay in Files; refused while a page or the site uses them)")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Edit];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var ids = Positionals(command);
        if (ids.Count == 0) throw new SiteException("name the files: site media rm <id>...");
        foreach (var id in ids) await Service.DeleteMediaAsync(id, caller);
        output.Success($"Unlinked {ids.Count} file(s).");
        return 0;
    }
}

internal sealed class ExportProcessor : SiteProcessor
{
    public ExportProcessor(SiteService service, IServiceProvider services) : base(service, services, "export", "Prints the address that downloads the live version of a site as a zip")
    {
        TakesValue();
        RequiredPermissions = [SitePermissions.Admin];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, SiteCaller caller, CancellationToken ct)
    {
        var site = await Service.GetSiteAsync(One(command, "name the site: site export <site>"));
        if (site["activeVersionId"] is not { } active) throw new SiteException("the site has no live version yet");
        output.Text($"{SiteConstants.AdminPrefix}/versions/{S(active)}/export");
        return 0;
    }
}
