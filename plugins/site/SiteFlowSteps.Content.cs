using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The other steps of the site plugin: submissions (<c>site.submission.get|set_status|update|delete</c>), pages (<c>site.page.create|update|duplicate|delete</c>), blocks (<c>site.block.set</c>), menus
/// (<c>site.menu.set_item</c>), media (<c>site.media.add</c>), site texts (<c>site.setting.set</c>) and maintenance (<c>site.maintenance.set</c>). Every one keeps a flow scoped to a site inside that site
/// (<c>out_of_scope</c>), runs as the flow through the same service checks as the routes, and what it raises is one hop deeper than the run.
/// <para>
/// <c>site.setting.set</c> saves the text and answers <c>rebuilt: false</c>: this server never renders, so a live site shows the new value after the next build (by the Console or <c>site-engine publish</c>).
/// </para>
/// </summary>
public sealed partial class SiteFlowSteps
{
    private static readonly string[] Statuses = [.. SiteConstants.SubmissionStatuses];

    private static JsonObject SubmissionProperty => Prop("Submission", "The id of the submission (the event site:form-submitted has it as submissionId)");

    private static JsonObject Obj(params (string Key, string Type)[] fields) =>
        new() { ["type"] = "object", ["properties"] = new JsonObject([.. fields.Select(f => KeyValuePair.Create<string, JsonNode?>(f.Key, new JsonObject { ["type"] = f.Type }))]) };

    private static JsonObject Config(JsonObject properties, params string[] required) => new() { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray([.. required.Select(r => (JsonNode?)r)]) };

    private string SubmissionOf(FlowStepContext ctx)
    {
        var id = Text(ctx.Config["submission"]).Trim();
        return id == "" ? throw new FlowStepException("config_error", "the submission is required") : id;
    }

    private IEnumerable<FlowStepType> SubmissionSteps => [SubmissionGet, SubmissionSetStatus, SubmissionUpdate, SubmissionDelete];

    private FlowStepType SubmissionGet => new()
    {
        Type = "site.submission.get", Title = "Read a form submission", Group = "Site", Icon = "🌐",
        Description = "Reads one submission of a form: its values, status and page.",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject { ["submission"] = SubmissionProperty }, "submission"),
        OutputSchema = Obj(("id", "string"), ("formId", "string"), ("status", "string"), ("data", "object"), ("pagePath", "string"), ("createdAt", "string")),
        RequiredPermissions = [SitePermissions.Forms],
        Execute = async (ctx, _) =>
        {
            var id = SubmissionOf(ctx);
            return await Run(async () =>
            {
                await InScope(ctx, await service().SubmissionSiteIdAsync(id));
                return FlowStepResult.Next("out", await service().GetSubmissionAsync(id, CallerOf(ctx)));
            });
        },
    };

    private FlowStepType SubmissionSetStatus => new()
    {
        Type = "site.submission.set_status", Title = "Set the status of a form submission", Group = "Site", Icon = "🌐",
        Description = "new, read, approved, rejected, spam or done. Only approved ones show in a public list of a form with moderation on; the event site:submission-status-changed follows.",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject { ["submission"] = SubmissionProperty, ["status"] = Prop("Status", "", ("enum", new JsonArray([.. Statuses.Select(x => (JsonNode?)x)])), ("default", "approved")) }, "submission", "status"),
        OutputSchema = Obj(("submissionId", "string"), ("status", "string")),
        RequiredPermissions = [SitePermissions.Forms],
        Execute = async (ctx, _) =>
        {
            var id = SubmissionOf(ctx);
            var status = Text(ctx.Config["status"]);
            if (!Statuses.Contains(status)) throw new FlowStepException("config_error", $"status must be one of: {string.Join(", ", Statuses)}");
            return await Run(async () =>
            {
                await InScope(ctx, await service().SubmissionSiteIdAsync(id));
                await service().UpdateSubmissionAsync(id, new JsonObject { ["status"] = status }, CallerOf(ctx));
                return FlowStepResult.Next("out", new JsonObject { ["submissionId"] = id, ["status"] = status });
            });
        },
    };

    private FlowStepType SubmissionUpdate => new()
    {
        Type = "site.submission.update", Title = "Set values of a form submission", Group = "Site", Icon = "🌐",
        Description = "Writes values into fields the form declares \"set by a flow\" (an estimate, a reply). Other fields cannot be written.",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject { ["submission"] = SubmissionProperty, ["values"] = new JsonObject { ["type"] = "object", ["title"] = "Values", ["description"] = "Field name to value (text, number or boolean)" } }, "submission", "values"),
        OutputSchema = Obj(("id", "string"), ("data", "object")),
        RequiredPermissions = [SitePermissions.Forms],
        Execute = async (ctx, _) =>
        {
            var id = SubmissionOf(ctx);
            return await Run(async () =>
            {
                await InScope(ctx, await service().SubmissionSiteIdAsync(id));
                return FlowStepResult.Next("out", await service().UpdateSubmissionValuesAsync(id, new JsonObject { ["values"] = ctx.Config["values"]?.DeepClone() }, CallerOf(ctx)));
            });
        },
    };

    private FlowStepType SubmissionDelete => new()
    {
        Type = "site.submission.delete", Title = "Delete a form submission", Group = "Site", Icon = "🌐",
        Description = "Removes one submission for good.",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject { ["submission"] = SubmissionProperty }, "submission"),
        OutputSchema = Obj(("submissionId", "string")),
        RequiredPermissions = [SitePermissions.Forms],
        Execute = async (ctx, _) =>
        {
            var id = SubmissionOf(ctx);
            return await Run(async () =>
            {
                await InScope(ctx, await service().SubmissionSiteIdAsync(id));
                await service().DeleteSubmissionAsync(id, CallerOf(ctx));
                return FlowStepResult.Next("out", new JsonObject { ["submissionId"] = id });
            });
        },
    };

    // ---------------------------------------------------------------- pages and blocks

    private static JsonObject PageProperty => Prop("Page", "The id of the page, or its path such as /about (then the site is needed)");

    private static JsonObject SiteIfPath => Prop("Site", "Needed when the page is given by its path");

    /// <summary>The id of the page a step names, after the site it is in was checked against the flow's scope.</summary>
    private async Task<string> PageIdOf(FlowStepContext ctx)
    {
        var reference = Text(ctx.Config["page"]).Trim();
        if (reference == "") throw new FlowStepException("config_error", "the page is required");
        var id = reference;
        if (reference.StartsWith('/'))
        {
            var site = await SiteOf(ctx);
            id = (await service().FindPageAsync(site.Id, reference))?.Id ?? throw new FlowStepException("config_error", $"the site has no page {reference}");
        }
        await InScope(ctx, await Run(() => service().OwnerSiteIdAsync("page", id)));
        return id;
    }

    private static JsonObject? BlocksOf(JsonNode? value)
    {
        if (value == null || (value is JsonValue v && v.TryGetValue<string>(out var s) && s == "")) return null;
        if (value is not JsonObject o || o.Any(p => p.Value is not JsonObject)) throw new FlowStepException("config_error", "blocks must be { <block id>: { <field>: <value> } }");
        return o;
    }

    private IEnumerable<FlowStepType> PageSteps => [PageCreate, PageUpdate, PageDuplicate, PageDelete, BlockSet];

    private FlowStepType PageCreate => new()
    {
        Type = "site.page.create", Title = "Create a page", Group = "Site", Icon = "🌐",
        Description = "Creates a page of a site as a draft (publish it with Publish a site). Without a document it is empty.",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject
        {
            ["site"] = SiteProperty, ["title"] = Prop("Title", ""),
            ["slug"] = Prop("Address", "The last part of the address; made from the title when empty"),
            ["parent"] = Prop("Under the page", "The id of the parent page; empty: at the top"),
            ["document"] = new JsonObject { ["type"] = "object", ["title"] = "Content", ["description"] = "A page document: { version: 1, blocks: [...] }" },
        }, "site", "title"),
        OutputSchema = Obj(("id", "string"), ("title", "string"), ("slug", "string"), ("path", "string")),
        RequiredPermissions = [SitePermissions.Edit],
        Execute = async (ctx, _) =>
        {
            var site = await SiteOf(ctx);
            await InScope(ctx, site.Id);
            var c = ctx.Config;
            return await Run(async () =>
            {
                var body = new JsonObject { ["title"] = c["title"]?.DeepClone() };
                if (Text(c["slug"]) != "") body["slug"] = c["slug"]!.DeepClone();
                if (Text(c["parent"]) != "") body["parentId"] = c["parent"]!.DeepClone();
                if (c["document"] != null && Text(c["document"]) != "") body["document"] = c["document"]!.DeepClone();
                var page = await service().CreatePageAsync(site.Id, body, CallerOf(ctx));
                var path = (await service().FindPageAsync(site.Id, Text(page["id"])))?.Path;
                return FlowStepResult.Next("out", new JsonObject { ["id"] = page["id"]?.DeepClone(), ["title"] = page["title"]?.DeepClone(), ["slug"] = page["slug"]?.DeepClone(), ["path"] = path });
            });
        },
    };

    private FlowStepType PageUpdate => new()
    {
        Type = "site.page.update", Title = "Change a page", Group = "Site", Icon = "🌐",
        Description = "Changes the title, address or search text of a page, and fields of its blocks by block id (a draft until published).",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject
        {
            ["site"] = SiteIfPath, ["page"] = PageProperty, ["title"] = Prop("Title", ""), ["slug"] = Prop("Address", ""),
            ["seoTitle"] = Prop("Search title", ""), ["seoDescription"] = Prop("Search description", ""),
            ["blocks"] = new JsonObject { ["type"] = "object", ["title"] = "Blocks", ["description"] = "{ \"<block id>\": { \"<field>\": \"<value>\" } }: the fields of those blocks are set" },
        }, "page"),
        OutputSchema = Obj(("id", "string"), ("revision", "integer")),
        RequiredPermissions = [SitePermissions.Edit],
        Execute = async (ctx, _) =>
        {
            var id = await PageIdOf(ctx);
            var c = ctx.Config;
            var blocks = BlocksOf(c["blocks"]);
            return await Run(async () =>
            {
                var seo = new JsonObject();
                if (Text(c["seoTitle"]) != "") seo["title"] = Text(c["seoTitle"]);
                if (Text(c["seoDescription"]) != "") seo["description"] = Text(c["seoDescription"]);
                var body = new JsonObject { ["revision"] = Num((await service().GetPageAsync(id))["revision"]) };
                if (Text(c["title"]) != "") body["title"] = Text(c["title"]);
                if (Text(c["slug"]) != "") body["slug"] = Text(c["slug"]);
                if (seo.Count > 0) body["seo"] = seo;
                var page = await service().UpdatePageAsync(id, body, CallerOf(ctx));
                if (blocks != null) page = await service().EditBlocksAsync(id, null, blocks, CallerOf(ctx));
                return FlowStepResult.Next("out", new JsonObject { ["id"] = id, ["revision"] = page["revision"]?.DeepClone() });
            });
        },
    };

    private static int Num(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    private FlowStepType PageDuplicate => new()
    {
        Type = "site.page.duplicate", Title = "Duplicate a page", Group = "Site", Icon = "🌐",
        Description = "Makes a copy of a page (a draft next to it).",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject { ["site"] = SiteIfPath, ["page"] = PageProperty }, "page"),
        OutputSchema = Obj(("id", "string"), ("title", "string")),
        RequiredPermissions = [SitePermissions.Edit],
        Execute = async (ctx, _) =>
        {
            var id = await PageIdOf(ctx);
            return await Run(async () =>
            {
                var copy = await service().DuplicatePageAsync(id, CallerOf(ctx));
                return FlowStepResult.Next("out", new JsonObject { ["id"] = copy["id"]?.DeepClone(), ["title"] = copy["title"]?.DeepClone() });
            });
        },
    };

    private FlowStepType PageDelete => new()
    {
        Type = "site.page.delete", Title = "Delete a page", Group = "Site", Icon = "🌐",
        Description = "Deletes a draft page (a published page must be taken offline first; the home page cannot be deleted).",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject { ["site"] = SiteIfPath, ["page"] = PageProperty }, "page"),
        OutputSchema = Obj(("id", "string")),
        RequiredPermissions = [SitePermissions.Edit],
        Execute = async (ctx, _) =>
        {
            var id = await PageIdOf(ctx);
            return await Run(async () =>
            {
                await service().DeletePageAsync(id, CallerOf(ctx));
                return FlowStepResult.Next("out", new JsonObject { ["id"] = id });
            });
        },
    };

    private FlowStepType BlockSet => new()
    {
        Type = "site.block.set", Title = "Set fields of a block", Group = "Site", Icon = "🌐",
        Description = "Sets fields of one block of a page or of a shared part (an announcement bar text, a banner link). The page is a draft until published.",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject
        {
            ["site"] = SiteIfPath,
            ["page"] = Prop("Page", "The page that has the block; or leave it and name a part"),
            ["part"] = Prop("Part", "The id of a shared, header or footer part that has the block"),
            ["block"] = Prop("Block id", ""),
            ["fields"] = new JsonObject { ["type"] = "object", ["title"] = "Fields", ["description"] = "{ \"text\": \"Closed on Monday\" }" },
        }, "block", "fields"),
        OutputSchema = Obj(("block", "string")),
        RequiredPermissions = [SitePermissions.Edit],
        Execute = async (ctx, _) =>
        {
            var block = Text(ctx.Config["block"]).Trim();
            if (block == "") throw new FlowStepException("config_error", "the block is required");
            if (ctx.Config["fields"] is not JsonObject fields) throw new FlowStepException("config_error", "fields must be an object");
            var part = Text(ctx.Config["part"]).Trim();
            if (part == "" && Text(ctx.Config["page"]).Trim() == "") throw new FlowStepException("config_error", "name the page or the part that has the block");
            string? pageId = null;
            if (part != "") await InScope(ctx, await Run(() => service().OwnerSiteIdAsync("part", part)));
            else pageId = await PageIdOf(ctx);
            return await Run(async () =>
            {
                await service().EditBlocksAsync(pageId, part == "" ? null : part, new JsonObject { [block] = fields.DeepClone() }, CallerOf(ctx));
                return FlowStepResult.Next("out", new JsonObject { ["block"] = block });
            });
        },
    };

    // ---------------------------------------------------------------- menus, media, texts, maintenance

    private IEnumerable<FlowStepType> ContentSteps => [MenuSetItem, MediaAdd, SettingSet, MaintenanceSet];

    private FlowStepType MenuSetItem => new()
    {
        Type = "site.menu.set_item", Title = "Change a menu item", Group = "Site", Icon = "🌐",
        Description = "Adds, changes or removes an item of a menu (found by its label, at the top level). The site shows it after the next publish.",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject
        {
            ["site"] = SiteProperty, ["menu"] = Prop("Menu", "The name or id of a menu of the site"),
            ["op"] = Prop("Do", "", ("enum", new JsonArray("add", "set", "remove")), ("default", "add")),
            ["label"] = Prop("Item label", ""), ["newLabel"] = Prop("New label", "For set"),
            ["url"] = Prop("Address", "An address or a path of a page such as /about"),
            ["position"] = new JsonObject { ["type"] = "integer", ["title"] = "Position", ["description"] = "For add: 0 is first; default last" },
        }, "site", "menu", "label"),
        OutputSchema = Obj(("menuId", "string")),
        RequiredPermissions = [SitePermissions.Edit],
        Execute = async (ctx, _) =>
        {
            var site = await SiteOf(ctx);
            await InScope(ctx, site.Id);
            var c = ctx.Config;
            var op = Text(c["op"]) is { Length: > 0 } given ? given : "add";
            if (op is not ("add" or "set" or "remove")) throw new FlowStepException("config_error", "op must be add, set or remove");
            var menu = await service().FindMenuAsync(site.Id, Text(c["menu"])) ?? throw new FlowStepException("config_error", $"the site has no menu \"{Text(c["menu"])}\"");
            var address = Text(c["url"]).Trim();
            JsonObject? link = address == "" ? null : address.StartsWith('/') ? new JsonObject { ["type"] = "page", ["pageId"] = address } : new JsonObject { ["type"] = "url", ["url"] = address };
            if (op == "add" && link == null) throw new FlowStepException("config_error", "an item to add needs an address");
            int? position = Text(c["position"]) is { Length: > 0 } p && int.TryParse(p, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : null;
            return await Run(async () =>
            {
                await service().SetMenuItemAsync(menu.Id, op, Text(c["label"]), Text(c["newLabel"]) is { Length: > 0 } nl ? nl : null, link, position, CallerOf(ctx));
                return FlowStepResult.Next("out", new JsonObject { ["menuId"] = menu.Id });
            });
        },
    };

    private FlowStepType MediaAdd => new()
    {
        Type = "site.media.add", Title = "Add a file to the media of a site", Group = "Site", Icon = "🌐",
        Description = "Links a file of Files to the site's media (a picture a flow got from somewhere). A picture needs a description, or \"decorative\".",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject
        {
            ["site"] = SiteProperty, ["path"] = Prop("File", "An absolute path in Files, like /data/photos/team.jpg"),
            ["alt"] = Prop("Description (alt text)", ""), ["decorative"] = new JsonObject { ["type"] = "boolean", ["title"] = "Decorative picture" },
        }, "site", "path"),
        OutputSchema = Obj(("id", "string"), ("path", "string"), ("url", "string"), ("created", "boolean")),
        RequiredPermissions = [SitePermissions.Edit, "files:read"],
        Execute = async (ctx, _) =>
        {
            var site = await SiteOf(ctx);
            await InScope(ctx, site.Id);
            var c = ctx.Config;
            return await Run(async () =>
            {
                var body = new JsonObject { ["path"] = c["path"]?.DeepClone() };
                if (Text(c["alt"]) != "") body["alt"] = c["alt"]!.DeepClone();
                if (c["decorative"] is JsonValue d && d.TryGetValue<bool>(out var decorative) && decorative) body["decorative"] = true;
                var (item, created) = await service().LinkMediaAsync(site.Id, body, CallerOf(ctx));
                var output = (JsonObject)item.DeepClone();
                output["created"] = created;
                return FlowStepResult.Next("out", output);
            });
        },
    };

    private FlowStepType SettingSet => new()
    {
        Type = "site.setting.set", Title = "Set a site text", Group = "Site", Icon = "🌐",
        Description = "Sets a named text of the site (an announcement, the opening hours) that blocks show through a binding. This server does not render: the pages that use the text show the new value after the next build (rebuilt is false).",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject
        {
            ["site"] = SiteProperty, ["name"] = Prop("Text name", "a-z, 0-9 and _, starting with a letter (at most 40)"), ["value"] = Prop("Value", "At most 2000 characters"),
        }, "site", "name", "value"),
        OutputSchema = Obj(("name", "string"), ("value", "string"), ("changed", "boolean"), ("rebuilt", "boolean")),
        RequiredPermissions = [SitePermissions.Edit],
        Execute = async (ctx, _) =>
        {
            var site = await SiteOf(ctx);
            await InScope(ctx, site.Id);
            var name = Text(ctx.Config["name"]).Trim();
            if (name == "") throw new FlowStepException("config_error", "the text name is required");
            return await Run(async () => FlowStepResult.Next("out", await service().SetTextAsync(site.Id, name, new JsonObject { ["value"] = Text(ctx.Config["value"]) }, CallerOf(ctx))));
        },
    };

    private FlowStepType MaintenanceSet => new()
    {
        Type = "site.maintenance.set", Title = "Put a site in maintenance", Group = "Site", Icon = "🌐",
        Description = "Turns the maintenance page of one site on or off: while on, every address of the site answers 503 with the message.",
        Ports = ["out"],
        ConfigSchema = Config(new JsonObject
        {
            ["site"] = SiteProperty, ["on"] = new JsonObject { ["type"] = "boolean", ["title"] = "On", ["default"] = true },
            ["message"] = Prop("Message", "Shown to visitors (at most 300 characters)"),
        }, "site", "on"),
        OutputSchema = Obj(("maintenance", "boolean")),
        RequiredPermissions = [SitePermissions.Admin],
        Execute = async (ctx, _) =>
        {
            var site = await SiteOf(ctx);
            await InScope(ctx, site.Id);
            var on = ctx.Config["on"] is JsonValue v && ((v.TryGetValue<bool>(out var b) && b) || (v.TryGetValue<string>(out var t) && t == "true"));
            var body = new JsonObject { ["on"] = on };
            if (ctx.Config["message"] is { } message) body["message"] = message.DeepClone();
            return await Run(async () => FlowStepResult.Next("out", await service().SetMaintenanceAsync(site.Id, body, CallerOf(ctx))));
        },
    };
}
