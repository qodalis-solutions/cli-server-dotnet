using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The flow steps of the site plugin, shared with the flows plugin as an <see cref="IFlowStepProvider"/> (this plugin does not reference flows; nothing reads them without it):
/// <c>site.publish</c>, <c>site.page.unpublish</c>, <c>site.theme.apply</c>, <c>site.rebuild</c> and <c>site.submission.mark</c>. Each runs as the flow: the flow must grant the permission the step lists, and
/// the service checks it again for the run's identity (403 before 400, as for the routes). A missing site, page or submission, or a bad setting, is <c>config_error</c>; a 403 and anything
/// else is <c>step_error</c>.
/// <para>
/// This server never renders a site (the block engine is a JavaScript library), so the three steps that build a version, <c>site.publish</c>, <c>site.page.unpublish</c> and
/// <c>site.rebuild</c>, fail with the code <c>render_on_client</c> (as <c>POST /sites/{id}/publish</c> answers 409 <c>render_on_client</c>) after they checked the site, the pages and the permission:
/// a version is built by the Console or <c>site-engine publish</c> and uploaded. A flow that must publish on this server calls the upload with an <c>http</c> step, or runs on a server that renders.
/// </para>
/// </summary>
public sealed partial class SiteFlowSteps(Func<SiteService> service) : IFlowStepProvider
{
    /// <summary>The code of a step that would build a version.</summary>
    public const string RenderOnClient = "render_on_client";

    public string PluginId => "site";

    public IEnumerable<FlowStepType> Steps => [.. AllSteps.Select(WithFlow)];

    private IEnumerable<FlowStepType> AllSteps => [Publish, Unpublish, ApplyTheme, Rebuild, MarkSubmission, .. SubmissionSteps, .. PageSteps, .. ContentSteps];

    /// <summary>What a step raises goes one hop deeper than its run, with the run's correlation id (the flows plugin's loop guard).</summary>
    private FlowStepType WithFlow(FlowStepType step) => step with
    {
        Execute = (ctx, ct) => service().WithFlowAsync(ctx.Context.Run.Hops, ctx.Context.Run.CorrelationId, () =>
        {
            // what the step lists is checked before anything is looked up (403 before 404: a flow that may not do it learns nothing about what exists)
            foreach (var permission in step.RequiredPermissions)
                if (!ctx.Caller.Can(permission)) throw new FlowStepException("step_error", $"forbidden: missing permission {permission}");
            return step.Execute!(ctx, ct);
        }),
    };

    /// <summary>
    /// A flow scoped to a site (<c>scope: { plugin: "site", id }</c>) works on that site only: a step naming something of another site fails (<c>out_of_scope</c>). The scope is the one the running
    /// version declares; it is a guard against mistakes, not a permission (site permissions are global).
    /// </summary>
    private async Task InScope(FlowStepContext ctx, string siteId)
    {
        if (service().OpenFlowScopes() is not { } scopes) return;
        if (await scopes.ScopeOfAsync(ctx.Flow.Id, ctx.Flow.Version) is { Plugin: "site" } scope && scope.Id != siteId)
            throw new FlowStepException("out_of_scope", "this flow belongs to another site");
    }

    private static SiteCaller CallerOf(FlowStepContext ctx) => new() { Name = ctx.Caller.UserName, UserId = ctx.Caller.UserId, SignedIn = true, Can = ctx.Caller.Can };

    private static JsonObject Prop(string title, string description, params (string Key, JsonNode? Value)[] more)
    {
        var o = new JsonObject { ["type"] = "string", ["title"] = title, ["description"] = description };
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }

    private static JsonObject SiteProperty => Prop("Site", "The site (its id or exact name)");

    private static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var other => other.ToJsonString(),
    };

    /// <summary>A 4xx the config caused is <c>config_error</c> (the flow is wrong, retrying does not help); a 403, a 409 and the rest are <c>step_error</c>; the render answer keeps its own code.</summary>
    private static FlowStepException Failure(SiteException ex) => ex switch
    {
        { Code: RenderOnClient } => new FlowStepException(RenderOnClient, ex.Message),
        { Status: >= 400 and < 500 and not 403 and not 409 } => new FlowStepException("config_error", ex.Message),
        _ => new FlowStepException("step_error", ex.Message),
    };

    private async Task<T> Run<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (SiteException ex)
        {
            throw Failure(ex);
        }
    }

    private async Task<SiteRecord> SiteOf(FlowStepContext ctx)
    {
        var reference = Text(ctx.Config["site"]).Trim();
        if (reference == "") throw new FlowStepException("config_error", "the site is required");
        return await service().FindSiteAsync(reference) ?? throw new FlowStepException("config_error", $"unknown site: {reference}");
    }

    private async Task<string> PageOf(FlowStepContext ctx, SiteRecord site, string reference) =>
        (await service().FindPageAsync(site.Id, reference))?.Id ?? throw new FlowStepException("config_error", $"unknown page: {reference}");

    /// <summary>Asks the service to publish, which on this server checks the permission and the site and then answers 409 <c>render_on_client</c>.</summary>
    private Task<FlowStepResult> BuildAsync(FlowStepContext ctx, SiteRecord site, JsonObject body) => Run<FlowStepResult>(async () =>
    {
        await service().PublishAsync(site.Id, body, CallerOf(ctx));
        // PublishAsync only returns on a server that renders; a version built here would be answered as the step's output
        throw new FlowStepException("step_error", "the site was published without a version");
    });

    private FlowStepType Publish => new()
    {
        Type = "site.publish",
        Title = "Publish a site",
        Group = "Site",
        Icon = "🌐",
        Description = "Publishes a site: every draft and changed page, or the pages you choose. A new version goes live. This server does not render: the step fails with render_on_client.",
        Ports = ["out"],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["site"] = SiteProperty,
                ["pages"] = new JsonObject { ["type"] = "array", ["title"] = "Pages", ["description"] = "The pages to publish (ids or paths such as /about). Empty: every draft and changed page", ["items"] = new JsonObject { ["type"] = "string" } },
                ["note"] = Prop("Note", "Kept with the version (at most 500 characters)"),
            },
            ["required"] = new JsonArray("site"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["versionId"] = new JsonObject { ["type"] = "string" }, ["number"] = new JsonObject { ["type"] = "integer" }, ["pages"] = new JsonObject { ["type"] = "integer" } } },
        RequiredPermissions = [SitePermissions.Publish],
        Execute = async (ctx, _) =>
        {
            var site = await SiteOf(ctx);
            await InScope(ctx, site.Id);
            var wanted = ctx.Config["pages"] is JsonArray list ? list.Select(Text).Where(p => p != "").ToList() : [];
            var ids = new List<string>();
            foreach (var reference in wanted) ids.Add(await PageOf(ctx, site, reference));
            var publish = wanted.Count > 0 ? ids : [.. await service().PagesToPublishAsync(site.Id)];
            var body = new JsonObject { ["publish"] = new JsonArray([.. publish.Select(id => (JsonNode?)id)]) };
            if (ctx.Config["note"] is { } note && Text(note) is { Length: > 0 } text) body["note"] = text.Length > 500 ? text[..500] : text;
            return await BuildAsync(ctx, site, body);
        },
    };

    private FlowStepType Unpublish => new()
    {
        Type = "site.page.unpublish",
        Title = "Unpublish a page",
        Group = "Site",
        Icon = "🌐",
        Description = "Takes a page of a site offline (it stays as a draft). A new version goes live without it. This server does not render: the step fails with render_on_client.",
        Ports = ["out"],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["site"] = SiteProperty, ["page"] = Prop("Page", "The page (its id or path such as /about)") },
            ["required"] = new JsonArray("site", "page"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["versionId"] = new JsonObject { ["type"] = "string" }, ["number"] = new JsonObject { ["type"] = "integer" }, ["pageId"] = new JsonObject { ["type"] = "string" } } },
        RequiredPermissions = [SitePermissions.Publish],
        Execute = async (ctx, _) =>
        {
            var site = await SiteOf(ctx);
            await InScope(ctx, site.Id);
            var reference = Text(ctx.Config["page"]).Trim();
            var page = reference == "" ? null : await service().FindPageAsync(site.Id, reference);
            if (page == null) throw new FlowStepException("config_error", $"unknown page: {reference}");
            return await BuildAsync(ctx, site, new JsonObject { ["publish"] = new JsonArray(), ["unpublish"] = new JsonArray(page.Value.Id), ["note"] = $"Unpublished {page.Value.Path}" });
        },
    };

    private FlowStepType ApplyTheme => new()
    {
        Type = "site.theme.apply",
        Title = "Apply a theme to a site",
        Group = "Site",
        Icon = "🎨",
        Description = "Puts an installed theme on a site (its colours and fonts, and its header and footer unless you keep them). Nothing is published: add a Publish step to make it live.",
        Ports = ["out"],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["site"] = SiteProperty,
                ["theme"] = Prop("Theme", "The id of an installed theme (base is the built-in look)"),
                ["scheme"] = Prop("Colour scheme", "A colour scheme of the theme; empty: the theme's own colours"),
                ["tokens"] = Prop("Colours and fonts", "theme (default) takes the theme's, keep leaves the site's own", ("enum", new JsonArray("theme", "keep"))),
                ["chrome"] = Prop("Header and footer", "theme (default) adds the theme's, keep leaves the site's own", ("enum", new JsonArray("theme", "keep"))),
            },
            ["required"] = new JsonArray("site", "theme"),
        },
        OutputSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["themeId"] = new JsonObject { ["type"] = "string" }, ["themeVersion"] = new JsonObject { ["type"] = "string" },
                ["tokens"] = new JsonObject { ["type"] = "boolean" }, ["chrome"] = new JsonObject { ["type"] = "boolean" },
            },
        },
        RequiredPermissions = [SitePermissions.Design],
        Execute = async (ctx, _) =>
        {
            var site = await SiteOf(ctx);
            await InScope(ctx, site.Id);
            var theme = Text(ctx.Config["theme"]).Trim();
            if (theme == "") throw new FlowStepException("config_error", "the theme is required");
            return await Run(async () =>
            {
                var body = new JsonObject { ["themeId"] = theme };
                foreach (var key in new[] { "scheme", "tokens", "chrome" })
                    if (ctx.Config[key] is JsonValue v && v.TryGetValue<string>(out var value) && value != "") body[key] = value;
                var done = await service().ApplyThemeAsync(site.Id, body, CallerOf(ctx));
                var applied = done["site"]!.AsObject();
                return FlowStepResult.Next("out", new JsonObject
                {
                    ["themeId"] = Text(applied["themeId"]), ["themeVersion"] = Text(applied["themeVersion"]),
                    ["tokens"] = done["changes"]!["tokens"]!.GetValue<bool>(), ["chrome"] = done["changes"]!["chrome"]!.GetValue<bool>(),
                });
            });
        },
    };

    private FlowStepType Rebuild => new()
    {
        Type = "site.rebuild",
        Title = "Rebuild a site",
        Group = "Site",
        Icon = "🌐",
        Description = "Builds the live site again from the pages as they were published (to pick up a new look, menu or data) and makes the new version live. No draft goes live. This server does not render: the step fails with render_on_client.",
        Ports = ["out"],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject { ["site"] = SiteProperty, ["note"] = Prop("Note", "Kept with the version (at most 500 characters)") },
            ["required"] = new JsonArray("site"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["versionId"] = new JsonObject { ["type"] = "string" }, ["number"] = new JsonObject { ["type"] = "integer" } } },
        RequiredPermissions = [SitePermissions.Publish],
        Execute = async (ctx, _) =>
        {
            var site = await SiteOf(ctx);
            await InScope(ctx, site.Id);
            var note = Text(ctx.Config["note"]) is { Length: > 0 } text ? (text.Length > 500 ? text[..500] : text) : "Rebuilt";
            return await BuildAsync(ctx, site, new JsonObject { ["publish"] = new JsonArray(), ["unpublish"] = new JsonArray(), ["note"] = note });
        },
    };

    private FlowStepType MarkSubmission => new()
    {
        Type = "site.submission.mark",
        Title = "Mark a form submission",
        Group = "Site",
        Icon = "🌐",
        Description = "Marks a submission of a form of a site as read or as spam.",
        Ports = ["out"],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["submission"] = Prop("Submission", "The id of the submission (the event site:form-submitted has it as submissionId)"),
                ["status"] = Prop("Mark as", "", ("enum", new JsonArray("read", "spam", "approved")), ("default", "read")),
            },
            ["required"] = new JsonArray("submission", "status"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["submissionId"] = new JsonObject { ["type"] = "string" }, ["status"] = new JsonObject { ["type"] = "string" } } },
        RequiredPermissions = [SitePermissions.Forms],
        Execute = async (ctx, _) =>
        {
            var id = Text(ctx.Config["submission"]).Trim();
            var status = Text(ctx.Config["status"]);
            if (id == "") throw new FlowStepException("config_error", "the submission is required");
            if (status is not ("read" or "spam" or "approved")) throw new FlowStepException("config_error", "status must be read, spam or approved");
            return await Run(async () =>
            {
                await InScope(ctx, await service().SubmissionSiteIdAsync(id));
                await service().UpdateSubmissionAsync(id, new JsonObject { ["status"] = status }, CallerOf(ctx));
                return FlowStepResult.Next("out", new JsonObject { ["submissionId"] = id, ["status"] = status });
            });
        },
    };
}
