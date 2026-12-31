using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary><c>site media ...</c> and <c>site forms ...</c>. A terminal cannot upload: <c>media link</c> links a file that is in Files already.</summary>
internal sealed partial class SiteCommandBuilder
{
    private static readonly KeySpec AltKey = new("alt", "alt", KeyType.Text);

    private Task<JsonObject> MediaTarget(SiteCtx c, string reference) =>
        c.ResolveNamed(reference, "file", (id, q) => S.ListMediaAsync(id, q), id => S.GetMediaAsync(id), m => $"{Str(m["path"])} ({Str(m["id"])})");

    public ICliCommandProcessor MediaGroup()
    {
        var list = Cmd("list", "Lists the files of Files linked to a site", "site media list <site> [--q <text>] [--page n --size n] [--json]", "site media list shop --q logo", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site media list <site>"));
            return c.List(await S.ListMediaAsync(Str(site["id"]), c.Query("q")), "No files linked.", [Col.Code("Id"), Col.Text("Path"), Col.Text("Type"), Col.Number("Bytes"), Col.Text("Status"), Col.Text("Alt")],
                m => [Str(m["id"]), Str(m["path"]), Str(m["mime"]), Num(m["size"]), Str(m["status"]), Str(m["alt"])], r => $"site media show {r[0]}");
        }, false, [SiteParams.Q("the file name or the alt text"), SiteParams.JsonOut, .. SiteParams.Paging]);
        var show = Act("show", "Shows a linked file (id, or <site>:<path in Files> or file name)", "site media show <file> [--json]", "site media show shop:/data/site-media/logo.png", SitePermissions.Read, async c =>
        {
            var media = await MediaTarget(c, c.Need(0, "site media show <file>"));
            if (c.WantsJson)
            {
                c.PrintJson(media);
                return;
            }
            var dimensions = Num(media["width"]) > 0 ? $"{Str(media["width"])}x{Str(media["height"])}" : "-";
            c.Out.KeyValue(Kv(("Id", Str(media["id"])), ("Path", Str(media["path"])), ("Type", Str(media["mime"])), ("Bytes", Str(media["size"])), ("Size", dimensions), ("Alt", Str(media["alt"]) is { Length: > 0 } alt ? alt : "-"),
                ("Status", Str(media["status"])), ("Address", Str(media["url"]))));
        }, false, SiteParams.JsonOut);
        var link = Act("link", "Links a file of Files to a site (needs site:edit and files:read); a terminal cannot upload: put the file in Files first; an image needs alt=", "site media link <site> <path in Files> [alt=<text>] [width=n] [height=n]", "site media link shop /data/site-media/logo.png alt=\"Shop logo\"", SitePermissions.Edit, async c =>
        {
            const string usageText = "site media link <site> <path in Files>";
            var site = await c.ResolveSite(c.Need(0, usageText));
            var path = c.Need(1, usageText);
            var body = await c.ReadPairs([AltKey, new("width", "width", KeyType.Int), new("height", "height", KeyType.Int)]);
            body["path"] = path;
            var (item, created) = await S.LinkMediaAsync(Str(site["id"]), body, c.Caller);
            c.Out.Success($"{(created ? "Linked" : "Already linked")}: {Str(item["path"])} ({Str(item["id"])}).");
        });
        var set = Act("set", "Changes the alt text of a linked file (needs site:edit)", "site media set <file> alt=<text>", "site media set shop:/data/site-media/logo.png alt=\"New alt text\"", SitePermissions.Edit, async c =>
        {
            var media = await MediaTarget(c, c.Need(0, "site media set <file> alt=<text>"));
            var body = await c.ReadPairs([AltKey]);
            if (!body.ContainsKey("alt")) throw new SiteException("nothing to change: give alt=<text> (the keys are: alt)", 400, null, "usage");
            if (Str(body["alt"]) == Str(media["alt"]))
            {
                c.Out.Info("No change.");
                return;
            }
            var saved = await S.UpdateMediaAsync(Str(media["id"]), body, c.Caller);
            c.Out.Success($"Alt text of {Str(saved["path"])} saved.");
        });
        var usage = Act("usage", "Shows the pages, parts and site fields that use a linked file", "site media usage <file> [--json]", "site media usage shop:/data/site-media/logo.png", SitePermissions.Read, async c =>
        {
            var media = await MediaTarget(c, c.Need(0, "site media usage <file>"));
            var u = await S.MediaUsageAsync(Str(media["id"]));
            if (c.WantsJson) c.PrintJson(u);
            else c.Out.Text($"{Str(media["path"])} is used by: {UsageText(u, false)}");
        }, false, SiteParams.JsonOut);
        var rm = Cmd("rm", "Unlinks files from a site (the files stay in Files; refused while a page or the site uses them)", "site media rm <file>... --yes", "site media rm shop:/data/site-media/old.png --yes", SitePermissions.Edit, async c =>
        {
            if (c.Plain.Count == 0) throw SiteCtx.Usage("site media rm <file>... --yes");
            var files = new List<JsonObject>();
            foreach (var reference in c.Plain) files.Add(await MediaTarget(c, reference));
            if (!c.Confirmed($"unlink {files.Count} file(s) from their sites: {string.Join(", ", files.Select(f => Str(f["path"])))}")) return 1;
            foreach (var f in files) await S.DeleteMediaAsync(Str(f["id"]), c.Caller);
            c.Out.Success($"Unlinked {files.Count} file(s).");
            return 0;
        }, false, SiteParams.Yes);
        return Group("media", "Files of Files linked to a site: list, show, link, set, usage, rm", [list, show, link, set, usage, rm], list, "site media list shop");
    }

    private static readonly KeySpec[] FormKeys =
    [
        new("name", "name", KeyType.Text), new("submit-label", "submitLabel", KeyType.Text), new("success-message", "successMessage", KeyType.Text), new("error-message", "errorMessage", KeyType.Text),
        new("consent-label", "consentLabel", KeyType.Text), new("notify", "notify", KeyType.Bool), new("moderation", "moderation", KeyType.Bool), new("retention-days", "retentionDays", KeyType.Int), new("public-fields", "publicFields", KeyType.List),
    ];

    private static readonly string[] FormBodyKeys = ["name", "fields", "submitLabel", "successMessage", "errorMessage", "consentLabel", "notify", "moderation", "retentionDays", "publicFields"];

    private Task<JsonObject> FormTarget(SiteCtx c, string reference) => c.ResolveNamed(reference, "form", (id, q) => S.ListFormsAsync(id, q), id => S.GetFormAsync(id));

    /// <summary><c>--json</c>/<c>--file</c> of a form: the form object, or a bare list of fields.</summary>
    private static async Task<JsonObject> FormInput(SiteCtx c)
    {
        var given = await c.Structured();
        return given switch
        {
            null => new JsonObject(),
            JsonArray fields => new JsonObject { ["fields"] = fields },
            JsonObject form => form,
            _ => throw new SiteException("the value must be a JSON object or a list of fields", 400, "json"),
        };
    }

    public ICliCommandProcessor FormsGroup()
    {
        var list = Cmd("list", "Lists the forms of a site with their submission counts", "site forms list <site> [--page n --size n] [--json]", "site forms list shop", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site forms list <site>"));
            return c.List(await S.ListFormsAsync(Str(site["id"]), c.Query()), "No forms.", [Col.Code("Id"), Col.Text("Name"), Col.Number("Fields"), Col.Number("Submissions"), Col.Number("New")],
                f => [Str(f["id"]), Str(f["name"]), (f["fields"] as JsonArray)?.Count ?? 0, Num(f["submissionCount"]), Num(f["newCount"])], r => $"site forms submissions {r[0]}");
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var show = Act("show", "Shows a form (id or <site>:<name>); with --json what `forms set --json` accepts", "site forms show <form> [--json]", "site forms show shop:Contact --json", SitePermissions.Read, async c =>
        {
            var form = await FormTarget(c, c.Need(0, "site forms show <form>"));
            if (c.WantsJson)
            {
                c.PrintJson(form);
                return;
            }
            c.Out.KeyValue(Kv(("Id", Str(form["id"])), ("Name", Str(form["name"])), ("Submit label", Str(form["submitLabel"])), ("Notify", Str(form["notify"])), ("Retention (days)", Num(form["retentionDays"]) > 0 ? Str(form["retentionDays"]) : "forever"),
                ("Public fields", string.Join(", ", (form["publicFields"] as JsonArray)?.Select(Str) ?? []) is { Length: > 0 } pf ? pf : "-"), ("Submissions", $"{Str(form["submissionCount"])} ({Str(form["newCount"])} new)")));
            c.Out.Table(Objects(form["fields"]).Select(f => (object)new object?[] { Str(f["name"]), Str(f["label"]), Str(f["type"]), Str(f["required"]), string.Join(", ", (f["options"] as JsonArray)?.Select(Str) ?? []) }).ToList(),
                [Col.Code("Field"), Col.Text("Label"), Col.Text("Type"), Col.Text("Required"), Col.Text("Options")]);
        }, false, SiteParams.JsonOut);
        var create = Act("create", $"Creates a form (needs site:edit); the fields come from --json/--file (a list of fields, or the form); {KeysHelp(FormKeys)}", "site forms create <site> <name> --json <fields> | --file <path> [key=value...]", "site forms create shop Contact --json '[{\"name\":\"email\",\"label\":\"Email\",\"type\":\"email\",\"required\":true}]'", SitePermissions.Edit, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site forms create <site> <name> --json <fields>"));
            var body = await FormInput(c);
            foreach (var (key, value) in await c.ReadPairs(FormKeys)) body[key] = value?.DeepClone();
            if (c.Plain.Count > 1 && !body.ContainsKey("name")) body["name"] = c.Plain[1];
            var form = await S.CreateFormAsync(Str(site["id"]), body, c.Caller);
            c.Out.Success($"Form \"{Str(form["name"])}\" created ({Str(form["id"])}) with {(form["fields"] as JsonArray)?.Count ?? 0} field(s).");
        }, true);
        var set = Act("set", $"Changes a form (needs site:edit); {KeysHelp(FormKeys)}; or --json/--file (what show --json prints)", "site forms set <form> [key=value...] [--json <text> | --file <path>]", "site forms set shop:Contact submit-label=Send notify=true", SitePermissions.Edit, async c =>
        {
            var form = await FormTarget(c, c.Need(0, "site forms set <form> key=value..."));
            var body = await FormInput(c);
            foreach (var (key, value) in await c.ReadPairs(FormKeys)) body[key] = value?.DeepClone();
            if (body.Count == 0) throw new SiteException($"nothing to change: give key=value words ({string.Join(", ", FormKeys.Select(k => k.Key))}) or --json", 400, null, "usage");
            if (Unchanged(body, form, FormBodyKeys))
            {
                c.Out.Info("No change.");
                return;
            }
            var saved = await S.UpdateFormAsync(Str(form["id"]), body, c.Caller);
            c.Out.Success($"Form \"{Str(saved["name"])}\" saved.");
        }, true);
        var rm = Cmd("rm", "Deletes a form with its submissions (refused while a page or part shows it)", "site forms rm <form> --yes", "site forms rm shop:Contact --yes", SitePermissions.Edit, async c =>
        {
            var form = await FormTarget(c, c.Need(0, "site forms rm <form> --yes"));
            if (!c.Confirmed($"delete the form \"{Str(form["name"])}\" with its {Str(form["submissionCount"])} submission(s)")) return 1;
            await S.DeleteFormAsync(Str(form["id"]), c.Caller);
            c.Out.Success($"Form \"{Str(form["name"])}\" deleted.");
            return 0;
        }, false, SiteParams.Yes);
        var submissions = Cmd("submissions", "Lists the submissions of a form, newest first (needs site:forms)", "site forms submissions <form> [--status new|read|approved|rejected|spam|done] [--page n --size n] [--json]", "site forms submissions shop:Contact --status new", SitePermissions.Forms, async c =>
        {
            var form = await FormTarget(c, c.Need(0, "site forms submissions <form>"));
            var result = await S.ListSubmissionsAsync(Str(form["id"]), c.Query("status"), c.Caller);
            return c.List(result, "No submissions.", [Col.Code("Id"), Col.DateTime("Received"), Col.Status("Status", StatusTones), Col.Code("Page"), Col.Text("Data")],
                s =>
                {
                    var data = string.Join("; ", At(s, "data").Select(p => $"{p.Key}={Str(p.Value)}"));
                    return [Str(s["id"]), Str(s["createdAt"]), Str(s["status"]), Str(s["pagePath"]), data.Length > 120 ? data[..120] : data];
                }, r => $"site forms submission show {Str(form["id"])} {r[0]}");
        }, false, [Param("status", "new, read, approved, rejected, spam or done"), SiteParams.JsonOut, .. SiteParams.Paging]);
        var subShow = Act("show", "Shows one submission of a form (needs site:forms)", "site forms submission show <form> <submission> [--json]", "site forms submission show shop:Contact 01H...", SitePermissions.Forms, async c =>
        {
            var form = await FormTarget(c, c.Need(0, "site forms submission show <form> <submission>"));
            var id = c.Need(1, "site forms submission show <form> <submission>");
            var all = await SiteCtx.AllPages(q => S.ListSubmissionsAsync(Str(form["id"]), q, c.Caller));
            var found = all.FirstOrDefault(s => Str(s["id"]) == id) ?? throw new SiteException($"submission not found: {id}", 404);
            if (c.WantsJson)
            {
                c.PrintJson(found);
                return;
            }
            var entries = Kv(("Id", Str(found["id"])), ("Received", Str(found["createdAt"])), ("Status", Str(found["status"])), ("Page", Str(found["pagePath"])));
            entries.AddRange(At(found, "data").Select(p => new KeyValuePair<string, object?>(p.Key, Str(p.Value))));
            c.Out.KeyValue(entries);
        }, false, SiteParams.JsonOut);
        var subMark = Act("mark", "Sets the status of submissions: new, read, approved, rejected, spam or done (approved ones are shown by a form with moderation; needs site:forms)", "site forms submission mark <status> <submission>...", "site forms submission mark read 01H...", SitePermissions.Forms, async c =>
        {
            var status = c.Need(0, "site forms submission mark <status> <submission>...");
            var ids = c.Plain.Skip(1).ToList();
            if (ids.Count == 0) throw SiteCtx.Usage("site forms submission mark <status> <submission>...");
            foreach (var id in ids) await S.UpdateSubmissionAsync(id, new JsonObject { ["status"] = status }, c.Caller);
            c.Out.Success($"{ids.Count} submission(s) marked {status}.");
        });
        ICliCommandProcessor Bulk(string name, string status, string text) => Act(name, $"{text} (needs site:forms)", $"site forms submission {name} <submission>...", $"site forms submission {name} 01H...", SitePermissions.Forms, async c =>
        {
            if (c.Plain.Count == 0) throw SiteCtx.Usage($"site forms submission {name} <submission>...");
            foreach (var id in c.Plain) await S.UpdateSubmissionAsync(id, new JsonObject { ["status"] = status }, c.Caller);
            c.Out.Success($"{c.Plain.Count} submission(s) {status}.");
        });
        var subApprove = Bulk("approve", "approved", "Approves submissions: a form with moderation then shows them in its public lists");
        var subReject = Bulk("reject", "rejected", "Rejects submissions: they are never shown");
        var subRm = Cmd("rm", "Deletes submissions (needs site:forms)", "site forms submission rm <submission>... --yes", "site forms submission rm 01H... --yes", SitePermissions.Forms, async c =>
        {
            if (c.Plain.Count == 0) throw SiteCtx.Usage("site forms submission rm <submission>... --yes");
            if (!c.Confirmed($"delete {c.Plain.Count} submission(s)")) return 1;
            foreach (var id in c.Plain) await S.DeleteSubmissionAsync(id, c.Caller);
            c.Out.Success($"Deleted {c.Plain.Count} submission(s).");
            return 0;
        }, false, SiteParams.Yes);
        var export = Act("export", "Prints the submissions of a form as CSV (needs site:forms)", "site forms export <form>", "site forms export shop:Contact", SitePermissions.Forms, async c =>
        {
            var form = await FormTarget(c, c.Need(0, "site forms export <form>"));
            c.Out.Text(await S.ExportSubmissionsAsync(Str(form["id"]), c.Caller));
        });
        var subs = new[] { list, show, create, set, rm, submissions, Group("submission", "One submission: show, mark, approve, reject, values, rm", [subShow, subMark, subApprove, subReject, SubmissionValues(), subRm]), export };
        return Group("forms", "Forms: list, show, create, set, rm, submissions, submission, export", subs, list, "site forms list shop");
    }
}
