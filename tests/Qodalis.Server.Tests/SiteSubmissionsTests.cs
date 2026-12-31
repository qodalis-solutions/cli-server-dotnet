using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// Form moderation, fields set by a flow (<c>setByFlow</c>), the six statuses, <c>PUT /submissions/{id}/values</c>, the bulk status route and the event
/// <c>site:submission-status-changed</c> (port of the Node <c>site-flows-submissions.test.ts</c>, minus the flow steps, which are a later step), on both stores.
/// </summary>
public abstract class SiteSubmissionsTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string Fields = """
        [
          { "name": "who", "label": "Name", "type": "text", "required": true },
          { "name": "message", "label": "Message", "type": "textarea" },
          { "name": "estimate", "label": "Estimate", "type": "number", "setByFlow": true },
          { "name": "note", "label": "Note", "type": "text", "setByFlow": true }
        ]
        """;

    private string _siteId = "";

    private async Task Begin()
    {
        await Start();
        _siteId = Id(await A.Site("""{ "pathPrefix": "/p" }"""));
    }

    private async Task<JsonNode> NewForm(string name = "Guestbook", string publicFields = "[\"who\", \"message\"]", string extra = "{}")
    {
        var body = new JsonObject { ["name"] = name, ["fields"] = JsonNode.Parse(Fields), ["publicFields"] = JsonNode.Parse(publicFields) }.MergeWith(extra);
        var res = await A.Post($"/sites/{_siteId}/forms", body);
        Assert.Equal(201, res.Status);
        return res.Body!;
    }

    private async Task Visit(string formId, string who, string? estimate = null, string? website = null)
    {
        var fields = new Dictionary<string, string> { ["who"] = who, ["message"] = $"hello from {who}" };
        if (estimate != null) fields["estimate"] = estimate;
        if (website != null) fields["website"] = website;
        Assert.True((await A.PostForm(formId, fields)).Status < 400);
    }

    private async Task<JsonNode> SubmissionOf(string formId, string who) =>
        (await A.Get($"/forms/{formId}/submissions?size=50")).Items.First(s => s!["data"]!["who"]!.GetValue<string>() == who)!;

    private async Task<string[]> RowsOf(string formId)
    {
        var res = await A.Post($"/sites/{_siteId}/data/rows", new { collection = $"forms/{formId.ToLowerInvariant()}" });
        Assert.Equal(200, res.Status);
        return res["rows"]!.AsArray().Select(r => r!["who"]!.GetValue<string>()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
    }

    private async Task Allow(string formId) => Assert.Equal(200, (await A.Put($"/sites/{_siteId}", new { dataCollections = new[] { $"forms/{formId.ToLowerInvariant()}" } })).Status);

    [Fact]
    public async Task Moderation_on_the_default_a_public_list_shows_approved_ones_only_off_everything_but_spam_and_rejected()
    {
        await Begin();
        var form = await NewForm();
        var formId = Id(form);
        Assert.True(form["moderation"]!.GetValue<bool>());
        await Allow(formId);
        foreach (var who in new[] { "Ada", "Bob", "Eve" }) await Visit(formId, who);
        Assert.Equal(200, (await A.Patch($"/submissions/{Id(await SubmissionOf(formId, "Ada"))}", new { status = "approved" })).Status);
        Assert.Equal(200, (await A.Patch($"/submissions/{Id(await SubmissionOf(formId, "Bob"))}", new { status = "rejected" })).Status);
        Assert.Equal(["Ada"], await RowsOf(formId));
        var off = await A.Put($"/forms/{formId}", new { moderation = false });
        Assert.False(off["moderation"].GetValue<bool>());
        Assert.Equal(["Ada", "Eve"], await RowsOf(formId));
        // a status change that hides one refreshes the list; done and read show, spam and rejected do not
        var eve = Id(await SubmissionOf(formId, "Eve"));
        await A.Patch($"/submissions/{eve}", new { status = "spam" });
        Assert.Equal(["Ada"], await RowsOf(formId));
        await A.Patch($"/submissions/{eve}", new { status = "done" });
        Assert.Equal(["Ada", "Eve"], await RowsOf(formId));
        await A.Patch($"/submissions/{eve}", new { status = "read" });
        Assert.Equal(["Ada", "Eve"], await RowsOf(formId));
        // moderation back on: the form answers it, and only approved ones show
        Assert.True((await A.Put($"/forms/{formId}", new { moderation = true }))["moderation"].GetValue<bool>());
        Assert.Equal(["Ada"], await RowsOf(formId));
        Assert.Equal(400, (await A.Put($"/forms/{formId}", new { moderation = "yes" })).Status);
        Assert.Equal(400, (await A.Patch($"/submissions/{eve}", new { status = "bogus" })).Status);
    }

    [Fact]
    public async Task An_item_page_of_a_form_without_moderation_answers_every_submission_a_list_shows()
    {
        await Begin();
        var formId = Id(await NewForm(extra: """{ "moderation": false }"""));
        await Visit(formId, "Ada");
        await Visit(formId, "Bob");
        await A.Patch($"/submissions/{Id(await SubmissionOf(formId, "Bob"))}", new { status = "rejected" });
        var site = (await H.Service.Store.GetSiteAsync(_siteId))!;
        var collection = $"forms/{formId.ToLowerInvariant()}";
        Assert.Equal("Ada", (await H.Service.Data.RowAsync(site, collection, Id(await SubmissionOf(formId, "Ada"))))!["who"]);
        Assert.Null(await H.Service.Data.RowAsync(site, collection, Id(await SubmissionOf(formId, "Bob"))));
    }

    [Fact]
    public async Task A_field_set_by_a_flow_is_never_required_is_not_on_the_public_form_and_is_not_taken_from_a_visitor()
    {
        await Begin();
        var form = await NewForm(publicFields: "[\"who\", \"estimate\"]");
        var formId = Id(form);
        form["fields"]![2].AssertHolds("""{ "name": "estimate", "setByFlow": true, "required": false }""");
        // a field that asks for it is not required when a flow sets it
        var strict = await A.Post($"/sites/{_siteId}/forms", """{ "name": "S", "fields": [{ "name": "q", "label": "Q", "type": "text", "required": true, "setByFlow": true }] }""");
        Assert.Equal(201, strict.Status);
        strict["fields"]![0].AssertHolds("""{ "setByFlow": true, "required": false }""");
        var bundle = (await A.Post($"/sites/{_siteId}/bundle", new { draft = true })).Body!["bundle"]!;
        var inBundle = bundle["forms"]!.AsArray().First(f => f!["id"]!.GetValue<string>() == formId)!["fields"]!.AsArray();
        Assert.Equal(["who", "message"], inBundle.Select(f => f!["name"]!.GetValue<string>()));
        Assert.All(inBundle, f => Assert.False(f!.AsObject().ContainsKey("setByFlow")));
        // a visitor's value is dropped, a spam post's too
        await Visit(formId, "Ada", estimate: "999");
        await Visit(formId, "Bot", estimate: "1", website: "x");
        (await SubmissionOf(formId, "Ada"))["data"].AssertHolds("""{ "who": "Ada" }""");
        Assert.False((await SubmissionOf(formId, "Ada"))["data"]!.AsObject().ContainsKey("estimate"));
        Assert.False((await SubmissionOf(formId, "Bot"))["data"]!.AsObject().ContainsKey("estimate"));
    }

    [Fact]
    public async Task Put_values_writes_only_the_fields_a_flow_sets_checked_like_a_visitors_and_audits()
    {
        await Begin();
        var formId = Id(await NewForm(publicFields: "[\"who\", \"estimate\", \"note\"]"));
        await Allow(formId);
        await Visit(formId, "Ada");
        var id = Id(await SubmissionOf(formId, "Ada"));
        await A.Patch($"/submissions/{id}", new { status = "approved" });
        var ok = await A.Put($"/submissions/{id}/values", new { values = new { estimate = 290 } });
        Assert.Equal(200, ok.Status);
        ok.Body.AssertHolds($$"""{ "id": "{{id}}", "data": { "who": "Ada", "estimate": "290" } }""");
        (await SubmissionOf(formId, "Ada"))["data"].AssertHolds("""{ "who": "Ada", "estimate": "290" }""");
        // a public field set by a flow shows in the approved list at once (a number is stored as text, so a number field reads null in the list, as in the Node plugin)
        Assert.Equal(200, (await A.Put($"/submissions/{id}/values", new { values = new { note = "quoted" } })).Status);
        var rows = (await A.Post($"/sites/{_siteId}/data/rows", new { collection = $"forms/{formId.ToLowerInvariant()}" }))["rows"]!.AsArray();
        Assert.Equal("quoted", rows[0]!["note"]!.GetValue<string>());
        Assert.Null(rows[0]!["estimate"]);
        var again = await A.Put($"/submissions/{id}/values", new { values = new { estimate = 300.5 } });
        again["data"].AssertHolds("""{ "estimate": "300.5" }""");
        // an empty value removes it; a field of the visitor is not the flow's
        Assert.False((await A.Put($"/submissions/{id}/values", new { values = new { estimate = "" } }))["data"]!.AsObject().ContainsKey("estimate"));
        Assert.Equal((400, "not_flow_field", "values"), (await A.Put($"/submissions/{id}/values", new { values = new { who = "Mallory" } })).Error);
        Assert.Equal((400, "not_flow_field", "values"), (await A.Put($"/submissions/{id}/values", new { values = new { nothing = "x" } })).Error);
        Assert.Equal(400, (await A.Put($"/submissions/{id}/values", new { values = new { estimate = "lots" } })).Status);
        Assert.Equal(400, (await A.Put($"/submissions/{id}/values", new { values = new { estimate = new[] { 1 } } })).Status);
        Assert.Equal(400, (await A.Put($"/submissions/{id}/values", new { values = "x" })).Status);
        Assert.Equal(400, (await A.Put($"/submissions/{id}/values", new { })).Status);
        Assert.Equal(404, (await A.Put($"/submissions/NOPE/values", new { values = new { estimate = 1 } })).Status);
        (await SubmissionOf(formId, "Ada"))["data"].AssertHolds("""{ "who": "Ada", "note": "quoted" }""");
        Assert.Contains("site.submission.update", await H.AuditEventsAsync());
    }

    [Fact]
    public async Task A_status_change_audits_raises_the_event_and_a_change_to_the_same_status_does_nothing()
    {
        await Begin();
        var seen = new List<IReadOnlyDictionary<string, object?>>();
        using var _ = H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe(SiteConstants.SubmissionStatusChangedEvent, (e, _) =>
        {
            lock (seen) seen.Add(e.Data);
            return Task.CompletedTask;
        });
        var formId = Id(await NewForm());
        await Visit(formId, "Ada");
        var id = Id(await SubmissionOf(formId, "Ada"));
        foreach (var status in new[] { "read", "approved", "rejected", "spam", "done", "new" })
        {
            var res = await A.Patch($"/submissions/{id}", new { status });
            Assert.Equal((200, status), (res.Status, res["status"].GetValue<string>()));
        }
        var before = seen.Count;
        Assert.Equal("new", (await A.Patch($"/submissions/{id}", new { status = "new" }))["status"].GetValue<string>());
        await Task.Delay(100);
        lock (seen)
        {
            Assert.Equal(6, before);
            Assert.Equal(before, seen.Count);
            Assert.Equal(("read", "new", id, formId, "Guestbook"), ((string?)seen[0]["status"], (string?)seen[0]["previousStatus"], (string?)seen[0]["submissionId"], (string?)seen[0]["formId"], (string?)seen[0]["formName"]));
            Assert.Equal(_siteId, (string?)seen[0]["siteId"]);
            Assert.Equal(("new", "done"), ((string?)seen[5]["status"], (string?)seen[5]["previousStatus"]));
        }
        var audit = await H.AuditEventsAsync();
        Assert.Equal(6, audit.Count(e => e == "site.submission.status"));
        Assert.Equal(1, audit.Count(e => e == "site.submission.approve"));
        Assert.Equal(1, audit.Count(e => e == "site.submission.unapprove"));
    }

    [Fact]
    public async Task A_bulk_status_change_sets_many_of_one_form_and_lists_the_others_with_a_code()
    {
        await Begin();
        var formId = Id(await NewForm());
        var otherId = Id(await NewForm("Other"));
        foreach (var who in new[] { "Ada", "Bob", "Cy" }) await Visit(formId, who);
        await Visit(otherId, "Zed");
        var ids = (await A.Get($"/forms/{formId}/submissions?size=10")).Items.Select(s => Id(s!)).ToArray();
        var foreign = Id((await A.Get($"/forms/{otherId}/submissions")).Items[0]!);
        var url = $"/sites/{_siteId}/forms/{formId}/submissions/status";
        var res = await A.Post(url, new { ids = ids.Concat([foreign, "nope", ids[0]]).ToArray(), status = "approved" });
        Assert.Equal(200, res.Status);
        res.Body.AssertHolds($$"""{ "changed": 3, "failed": [{ "id": "{{foreign}}", "code": "not_found" }, { "id": "nope", "code": "not_found" }] }""");
        Assert.All((await A.Get($"/forms/{formId}/submissions?size=10")).Items, s => Assert.Equal("approved", s!["status"]!.GetValue<string>()));
        Assert.Equal("new", (await A.Get($"/forms/{otherId}/submissions")).Items[0]!["status"]!.GetValue<string>());
        // the same status again changes nothing; bad bodies are 400; a form of another site is 404
        Assert.Equal(0, (await A.Post(url, new { ids, status = "approved" }))["changed"].GetValue<int>());
        Assert.Equal(400, (await A.Post(url, new { ids = Array.Empty<string>(), status = "approved" })).Status);
        Assert.Equal(400, (await A.Post(url, new { ids = Enumerable.Repeat("x", 201).ToArray(), status = "approved" })).Status);
        Assert.Equal(400, (await A.Post(url, new { ids = new object[] { 1 }, status = "approved" })).Status);
        Assert.Equal(400, (await A.Post(url, new { ids, status = "bogus" })).Status);
        Assert.Equal(400, (await A.Post(url, new { ids })).Status);
        var other = Id(await A.Site("""{ "name": "Other site", "pathPrefix": "/o" }"""));
        Assert.Equal(404, (await A.Post($"/sites/{other}/forms/{formId}/submissions/status", new { ids, status = "new" })).Status);
        Assert.Equal(404, (await A.Post($"/sites/{_siteId}/forms/NOPE/submissions/status", new { ids, status = "new" })).Status);
    }

    [Fact]
    public async Task The_list_filters_by_every_status_and_deleting_a_shown_submission_refreshes_the_list()
    {
        await Begin();
        var formId = Id(await NewForm(extra: """{ "moderation": false }"""));
        await Allow(formId);
        await Visit(formId, "Ada");
        await Visit(formId, "Bob");
        var bob = Id(await SubmissionOf(formId, "Bob"));
        await A.Patch($"/submissions/{bob}", new { status = "done" });
        Assert.Equal(1, (await A.Get($"/forms/{formId}/submissions?status=done")).Body!["total"]!.GetValue<int>());
        Assert.Equal(1, (await A.Get($"/forms/{formId}/submissions?status=new")).Body!["total"]!.GetValue<int>());
        Assert.Equal(0, (await A.Get($"/forms/{formId}/submissions?status=rejected")).Body!["total"]!.GetValue<int>());
        Assert.Equal(["Ada", "Bob"], await RowsOf(formId));
        Assert.Equal(204, (await A.Delete($"/submissions/{bob}")).Status);
        Assert.Equal(["Ada"], await RowsOf(formId));
    }
}

public sealed class SiteSubmissionsMemoryTests() : SiteSubmissionsTests(SiteStoreKind.Memory);

public sealed class SiteSubmissionsSqliteTests() : SiteSubmissionsTests(SiteStoreKind.Sqlite);
