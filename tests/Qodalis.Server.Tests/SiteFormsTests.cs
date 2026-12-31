using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Abstractions.Events;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>Forms and submissions: definitions, the public post (honeypot, rate limit, validation, 303 targets, JSON mode), moderation, CSV, retention, notifications (port of the Node <c>site-forms.test.ts</c>).</summary>
public abstract class SiteFormsTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string Fields = """
        [
          { "name": "name", "label": "Name", "type": "text", "required": true },
          { "name": "email", "label": "Email", "type": "email", "required": true },
          { "name": "topic", "label": "Topic", "type": "select", "required": false, "options": ["Sales", "Support"] },
          { "name": "message", "label": "Message", "type": "textarea", "required": false },
          { "name": "news", "label": "Newsletter", "type": "checkbox", "required": false }
        ]
        """;

    private string _siteId = "";
    private string _formId = "";
    private string _contactId = "";
    private JsonNode _site = null!;
    private JsonNode _form = null!;

    private static Dictionary<string, string> Valid(params (string Key, string Value)[] more)
    {
        var d = new Dictionary<string, string> { ["name"] = "Ana", ["email"] = "ana@example.com", ["_page"] = "/contact", ["_block"] = "contact-form" };
        foreach (var (k, v) in more) d[k] = v;
        return d;
    }

    private async Task StartForm(Action<SiteOptions>? options = null, string formExtra = """{ "notify": true }""", Action<QdBuilder>? qd = null)
    {
        await Start(options, qd);
        _site = await A.Site();
        _siteId = Id(_site);
        var created = await A.Post($"/sites/{_siteId}/forms", new JsonObject { ["name"] = "Contact", ["fields"] = JsonNode.Parse(Fields) }.MergeWith(formExtra));
        Assert.Equal(201, created.Status);
        _form = created.Body!;
        _formId = Id(_form);
        var contact = await A.Page(_siteId, $$"""{ "title": "Contact", "slug": "contact", "document": {{DocOf(FormBlock("contact-form", _formId))}} }""");
        _contactId = Id(contact);
        await A.Publish(_siteId, [Id(_site, "homePageId"), _contactId]);
    }

    private Task<Res> Post(Dictionary<string, string> body, string? accept = null) => A.PostForm(_formId, body, accept);

    [SkippableFact]
    public async Task Creates_a_form_with_its_defaults_and_the_counts_the_list_is_paged()
    {
        await StartForm();
        _form.AssertHolds("""{ "name": "Contact", "submitLabel": "Send", "consentLabel": null, "notify": true, "retentionDays": 0, "submissionCount": 0, "newCount": 0 }""");
        Assert.False(string.IsNullOrEmpty(_form["successMessage"]!.GetValue<string>()));
        Assert.Equal(5, _form["fields"]!.AsArray().Count);
        (await A.Get($"/sites/{_siteId}/forms")).Body.AssertHolds($$"""{ "total": 1, "items": [{ "id": "{{_formId}}" }] }""");
        Assert.Equal(400, (await A.Get($"/sites/{_siteId}/forms?page=0")).Status);
    }

    public static IEnumerable<object[]> BadForms() =>
    [
        ["no fields", """{ "fields": [] }""", "fields"],
        ["31 fields", $$"""{ "fields": [{{string.Join(",", Enumerable.Range(0, 31).Select(i => $$"""{ "name": "f{{i}}", "label": "F", "type": "text" }"""))}}] }""", "fields"],
        ["a reserved name", """{ "fields": [{ "name": "website", "label": "W", "type": "text" }] }""", "fields[0].name"],
        ["_consent as a name", """{ "fields": [{ "name": "_consent", "label": "W", "type": "text" }] }""", "fields[0].name"],
        ["a name with a capital", """{ "fields": [{ "name": "Name", "label": "W", "type": "text" }] }""", "fields[0].name"],
        ["a name that starts with a digit", """{ "fields": [{ "name": "1a", "label": "W", "type": "text" }] }""", "fields[0].name"],
        ["a name twice", """{ "fields": [{ "name": "a", "label": "A", "type": "text" }, { "name": "a", "label": "B", "type": "text" }] }""", "fields[1].name"],
        ["an unknown type", """{ "fields": [{ "name": "a", "label": "A", "type": "file" }] }""", "fields[0].type"],
        ["a select without options", """{ "fields": [{ "name": "a", "label": "A", "type": "select" }] }""", "fields[0].options"],
        ["51 options", $$"""{ "fields": [{ "name": "a", "label": "A", "type": "select", "options": {{Json(Enumerable.Range(0, 51).Select(i => $"o{i}").ToArray())}} }] }""", "fields[0].options"],
        ["a missing label", """{ "fields": [{ "name": "a", "type": "text" }] }""", "label"],
    ];

    [SkippableTheory]
    [MemberData(nameof(BadForms))]
    public async Task Refuses_a_bad_form_400(string label, string body, string field)
    {
        await StartForm();
        var res = await A.Post($"/sites/{_siteId}/forms", new JsonObject { ["name"] = "Bad" }.MergeWith(body));
        Assert.Equal((label, 400, field), (label, res.Status, res.Field));
    }

    [SkippableFact]
    public async Task Updates_a_form_and_deletes_it_a_form_used_by_a_page_is_409_in_use_with_the_usage()
    {
        await StartForm();
        var updated = await A.Put($"/forms/{_formId}", """{ "submitLabel": "Go", "retentionDays": 30 }""");
        updated.Body.AssertHolds("""{ "submitLabel": "Go", "retentionDays": 30 }""");
        Assert.True(updated["fields"].Same(_form["fields"]!.ToJsonString()));
        var inUse = await A.Delete($"/forms/{_formId}");
        Assert.Equal((409, "in_use"), (inUse.Status, inUse.Code));
        Assert.True(inUse["usage"]!["pages"].Same($$"""[{ "id": "{{_contactId}}", "title": "Contact", "path": "/contact" }]"""));
        var free = await A.Form(_siteId, null, "Free");
        Assert.Equal(204, (await A.Delete($"/forms/{Id(free)}")).Status);
        Assert.Equal(404, (await A.Get($"/forms/{Id(free)}")).Status);
    }

    [SkippableFact]
    public async Task A_page_that_references_a_form_of_another_site_is_an_invalid_document()
    {
        await StartForm();
        var other = await A.Site("""{ "name": "Other", "pathPrefix": "/other" }""");
        var res = await A.Post($"/sites/{Id(other)}/pages", $$"""{ "title": "X", "document": {{DocOf(FormBlock("f", _formId))}} }""");
        Assert.Equal((400, "invalid_document"), (res.Status, res.Code));
    }

    [SkippableFact]
    public async Task A_valid_post_is_stored_answered_303_to_the_page_with_block_sent_data_holds_the_values()
    {
        await StartForm();
        var res = await Post(Valid(("topic", "Sales"), ("news", "on")));
        Assert.Equal((303, "/demo/contact#contact-form-sent"), (res.Status, res.Location));
        Assert.Equal("no-store", res.Header("Cache-Control"));
        var list = (await A.Get($"/forms/{_formId}/submissions")).Body!;
        Assert.Equal(1, list["total"]!.GetValue<int>());
        var first = list["items"]![0]!;
        first.AssertHolds("""{ "status": "new", "pagePath": "/contact", "data": { "name": "Ana", "email": "ana@example.com", "topic": "Sales", "news": true } }""");
        Assert.Null(first["data"]!["message"]);
        Assert.Null(first["ipHash"]);
        (await A.Get($"/forms/{_formId}")).Body.AssertHolds("""{ "submissionCount": 1, "newCount": 1 }""");
        Assert.Equal(1, (await A.Get("/stats")).Body!["newSubmissions"]!.GetValue<int>());
    }

    [SkippableFact]
    public async Task A_checkbox_that_is_absent_is_false()
    {
        await StartForm();
        await Post(Valid());
        Assert.False((await A.Get($"/forms/{_formId}/submissions")).Items[0]!["data"]!["news"]!.GetValue<bool>());
    }

    [SkippableFact]
    public async Task Unknown_fields_are_dropped()
    {
        await StartForm();
        await Post(Valid(("evil", "x"), ("__proto__x", "y")));
        var data = (await A.Get($"/forms/{_formId}/submissions")).Items[0]!["data"]!;
        Assert.Equal(["email", "name", "news"], data.SortedKeys());
    }

    [SkippableFact]
    public async Task Page_that_is_not_a_path_of_the_active_version_sends_the_visitor_to_the_site_root_a_bad_block_gives_no_fragment()
    {
        await StartForm();
        var res = await Post(Valid(("_page", "/nowhere"), ("_block", "bad block!")));
        Assert.Equal((303, "/demo"), (res.Status, res.Location));
        var home = await Post(Valid(("_page", "/"), ("_block", "hero-1")));
        Assert.Equal("/demo#hero-1-sent", home.Location);
        var external = Valid(("_page", "//evil.example.com/x"));
        Assert.Equal("/demo#contact-form-sent", (await Post(external)).Location);
    }

    [SkippableFact]
    public async Task A_site_at_the_root_redirects_to_slash_and_to_its_pages()
    {
        await Start();
        var site = await A.Site("""{ "pathPrefix": "" }""");
        var form = await A.Form(Id(site));
        var page = await A.Page(Id(site), $$"""{ "title": "Hi", "slug": "hi", "document": {{DocOf(FormBlock("b1", Id(form)))}} }""");
        await A.Publish(Id(site), [Id(site, "homePageId"), Id(page)]);
        var res = await A.PostForm(Id(form), new() { ["a"] = "x", ["_page"] = "/hi", ["_block"] = "b1" });
        Assert.Equal("/hi#b1-sent", res.Location);
        var home = await A.PostForm(Id(form), new() { ["a"] = "x", ["_page"] = "/" });
        Assert.Equal("/", home.Location);
    }

    [SkippableFact]
    public async Task A_filled_honeypot_is_stored_as_spam_and_answered_as_a_success_no_event_no_notification()
    {
        await StartForm();
        var res = await Post(Valid(("website", "http://spam.example")));
        Assert.Equal((303, "/demo/contact#contact-form-sent"), (res.Status, res.Location));
        Assert.Equal(1, (await A.Get($"/forms/{_formId}/submissions?status=spam")).Body!["total"]!.GetValue<int>());
        Assert.Equal(0, (await A.Get($"/forms/{_formId}/submissions?status=new")).Body!["total"]!.GetValue<int>());
        Assert.Empty(H.Notes.Inputs);
        // spam is answered as a success in JSON mode too, and an invalid spam post is not an error
        var json = await Post(new() { ["website"] = "x" }, "application/json");
        Assert.Equal(201, json.Status);
        Assert.True(json.Body.Same("""{ "ok": true }"""));
    }

    [SkippableFact]
    public async Task Validates_required_email_select_option_length_in_code_points_number_date_url_tel_the_browser_path_goes_back_with_block_error()
    {
        await StartForm();
        var missing = await Post(new() { ["_page"] = "/contact", ["_block"] = "contact-form" });
        Assert.Equal((303, "/demo/contact#contact-form-error"), (missing.Status, missing.Location));
        var json = await Post(new() { ["name"] = "Ana" }, "application/json");
        Assert.Equal(Res.Err(400, "required", "email"), json.Error);
        Assert.Equal("email", (await Post(Valid(("email", "nope")), "application/json")).Field);
        Assert.Equal("topic", (await Post(Valid(("topic", "Other")), "application/json")).Field);
        Assert.Equal("message", (await Post(Valid(("message", new string('x', 5001))), "application/json")).Field);
        Assert.Equal("name", (await Post(Valid(("name", new string('x', 2001))), "application/json")).Field);
        // 2000 code points of an astral character are fine (counted as code points, not UTF-16 units)
        Assert.Equal(201, (await Post(Valid(("name", string.Concat(Enumerable.Repeat("😀", 2000)))), "application/json")).Status);
        var typed = (await A.Post($"/sites/{_siteId}/forms", """{ "name": "Typed", "fields": [{ "name": "n", "label": "N", "type": "number" }, { "name": "d", "label": "D", "type": "date" }, { "name": "u", "label": "U", "type": "url" }, { "name": "t", "label": "T", "type": "tel" }, { "name": "c", "label": "C", "type": "text", "maxLength": 3 }] }""")).Body!;
        Task<Res> Send(Dictionary<string, string> body) => A.PostFormJson(Id(typed), body);
        foreach (var (key, value, field) in new[] { ("n", "abc", "n"), ("d", "2026-13-45", "d"), ("d", "30/12/2026", "d"), ("u", "ftp://x", "u"), ("t", "call me", "t"), ("c", "abcd", "c") })
        {
            var res = await Send(new() { [key] = value });
            Assert.Equal(($"{key}={value}", 400, field), ($"{key}={value}", res.Status, res.Field));
        }
        Assert.Equal(201, (await Send(new() { ["n"] = "12.5", ["d"] = "2026-12-30", ["u"] = "https://example.com", ["t"] = "+40 721 000 000", ["c"] = "abc" })).Status);
    }

    [SkippableFact]
    public async Task A_form_with_a_consent_label_needs_consent_data_then_holds_consent_true()
    {
        await StartForm(formExtra: """{ "notify": true, "consentLabel": "I agree to be contacted" }""");
        var refused = await Post(Valid(), "application/json");
        Assert.Equal(Res.Err(400, "required", "_consent"), refused.Error);
        Assert.Equal(201, (await Post(Valid(("_consent", "on")), "application/json")).Status);
        Assert.True((await A.Get($"/forms/{_formId}/submissions")).Items[0]!["data"]!["_consent"]!.GetValue<bool>());
    }

    [SkippableFact]
    public async Task Rate_limit_more_than_submissionsPerHour_from_one_address_is_429_too_many_requests_another_hour_is_another_count()
    {
        await StartForm(o => o.SubmissionsPerHour = 2);
        Assert.Equal(201, (await Post(Valid(), "application/json")).Status);
        Assert.Equal(201, (await Post(Valid(), "application/json")).Status);
        var third = await Post(Valid(), "application/json");
        Assert.Equal((429, "too_many_requests"), (third.Status, third.Code));
        var browser = await Post(Valid());
        Assert.Equal((303, "/demo/contact#contact-form-error"), (browser.Status, browser.Location));
        // an hour later
        H.Time.Advance(TimeSpan.FromMilliseconds(3_700_000));
        Assert.Equal(201, (await Post(Valid(), "application/json")).Status);
        Assert.Equal(3, (await A.Get($"/forms/{_formId}/submissions")).Body!["total"]!.GetValue<int>());
    }

    [SkippableFact]
    public async Task No_such_form_is_404_for_the_browser_too_a_body_over_64_KB_is_refused()
    {
        await StartForm();
        var res = await A.PostForm("01ARZ3NDEKTSV4RRFFQ69G5FAV", new() { ["a"] = "x" });
        Assert.Equal((404, "not_found"), (res.Status, res.Code));
        var big = await Post(Valid(("message", new string('x', 70 * 1024))), "application/json");
        Assert.Equal(413, big.Status);
    }

    [SkippableFact]
    public async Task The_lock_of_a_form_and_address_is_dropped_when_its_last_holder_is_done_many_addresses_leave_none_behind()
    {
        await StartForm(o => { o.SubmissionsPerHour = 5; o.SubmissionsPerFormPerHour = 1000; });
        var fields = new Dictionary<string, string[]> { ["name"] = ["Ana"], ["email"] = ["ana@example.com"] };
        var tasks = Enumerable.Range(0, 300).Select(i => Task.Run(() => H.Service.SubmitFormAsync(_formId, fields, $"10.1.{i / 250}.{i % 250 + 1}")));
        await Task.WhenAll(tasks);
        // the same address many times at once: one lock shared, all dropped at the end
        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
        {
            try { await H.Service.SubmitFormAsync(_formId, fields, "10.9.9.9"); }
            catch (SiteException ex) when (ex.Status == 429) { }
        })));
        Assert.Equal(0, H.Service.LiveLockCount);
        Assert.Equal(300 + 5, (await A.Get($"/forms/{_formId}/submissions")).Body!["total"]!.GetValue<int>());
    }

    [SkippableFact]
    public async Task More_than_200_urlencoded_parameters_or_a_body_over_64_KB_is_413_too_large_never_a_500()
    {
        await StartForm();
        async Task<Res> Raw(string body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"{SiteTestHost.Public}/forms/{_formId}") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded") };
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            var response = await H.Client.SendAsync(request);
            return new Res(response, await response.Content.ReadAsByteArrayAsync());
        }
        var base_ = "name=Ana&email=ana%40example.com";
        // 200 parameters are fine, 201 are not, whatever their names (repeated names count too)
        var fine = await Raw(base_ + string.Concat(Enumerable.Range(0, 198).Select(i => $"&x{i}=1")));
        Assert.Equal(201, fine.Status);
        foreach (var many in new[] { base_ + string.Concat(Enumerable.Range(0, 199).Select(i => $"&x{i}=1")), base_ + string.Concat(Enumerable.Repeat("&x=1", 199)) })
        {
            var res = await Raw(many);
            Assert.Equal((413, "too_large"), (res.Status, res.Code));
        }
        var big = await Raw(base_ + "&message=" + new string('x', 65 * 1024));
        Assert.Equal((413, "too_large"), (big.Status, big.Code));
        // the browser form gets the same answer, not a redirect
        var browser = await H.Client.PostAsync($"{SiteTestHost.Public}/forms/{_formId}", new StringContent(base_ + string.Concat(Enumerable.Range(0, 300).Select(i => $"&x{i}=1")), System.Text.Encoding.UTF8, "application/x-www-form-urlencoded"));
        Assert.Equal(413, (int)browser.StatusCode);
        // only the post with 200 parameters was stored
        Assert.Equal(1, (await A.Get($"/forms/{_formId}/submissions")).Body!["total"]!.GetValue<int>());
    }

    /// <summary>A body whose length is not known up front: sent chunked, without Content-Length.</summary>
    private sealed class UnsizedContent(byte[] bytes, string contentType) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(bytes, 0, bytes.Length);
        protected override bool TryComputeLength(out long length) { length = -1; return false; }
    }

    [SkippableFact]
    public async Task A_chunked_multipart_body_without_Content_Length_over_64_KB_is_413_before_it_is_parsed()
    {
        await StartForm();
        var boundary = "----qsboundary";
        var text = $"--{boundary}\r\nContent-Disposition: form-data; name=\"name\"\r\n\r\nAna\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"message\"\r\n\r\n{new string('x', 70 * 1024)}\r\n--{boundary}--\r\n";
        var content = new UnsizedContent(System.Text.Encoding.UTF8.GetBytes(text), "");
        content.Headers.TryAddWithoutValidation("Content-Type", $"multipart/form-data; boundary={boundary}");
        var request = new HttpRequestMessage(HttpMethod.Post, $"{SiteTestHost.Public}/forms/{_formId}") { Content = content };
        request.Headers.TransferEncodingChunked = true;
        request.Headers.TryAddWithoutValidation("Accept", "application/json");
        var response = await H.Client.SendAsync(request);
        Assert.Null(content.Headers.ContentLength);
        Assert.Equal(413, (int)response.StatusCode);
        Assert.Equal(0, (await A.Get($"/forms/{_formId}/submissions")).Body!["total"]!.GetValue<int>());
    }

    [SkippableFact]
    public async Task Json_mode_201_ok_true()
    {
        await StartForm();
        var res = await Post(Valid(), "application/json");
        Assert.Equal(201, res.Status);
        Assert.True(res.Body.Same("""{ "ok": true }"""));
    }

    [SkippableFact]
    public async Task Publishes_site_form_submitted_and_notifies_the_holders_of_site_forms_when_the_form_has_notify()
    {
        await StartForm();
        var events = new List<QdEvent>();
        H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("site:form-submitted", (e, _) =>
        {
            lock (events) events.Add(e);
            return Task.CompletedTask;
        });
        await Post(Valid());
        for (var i = 0; i < 100 && events.Count == 0; i++) await Task.Delay(20);
        Assert.Single(events);
        var data = events[0].Data.ToDictionary(p => p.Key, p => p.Value?.ToString());
        Assert.Equal(_siteId, data["siteId"]);
        Assert.Equal(_formId, data["formId"]);
        Assert.False(string.IsNullOrEmpty(data["submissionId"]));
        var note = Assert.Single(H.Notes.Inputs);
        Assert.Equal(("site.form.submission", "site:forms"), (note.Kind, note.RequiredPermission));
    }

    [SkippableFact]
    public async Task No_notification_when_the_form_has_no_notify()
    {
        await StartForm(formExtra: """{ "notify": false }""");
        await Post(Valid());
        Assert.Empty(H.Notes.Inputs);
    }

    [SkippableFact]
    public async Task Moderation_mark_read_or_spam_filter_by_status_delete_bad_status_is_400_missing_is_404()
    {
        await StartForm();
        await Post(Valid());
        await Post(Valid(("name", "Bo")));
        var items = (await A.Get($"/forms/{_formId}/submissions")).Items;
        var first = items[0]!;
        var second = items[1]!;
        Assert.Equal("Bo", first["data"]!["name"]!.GetValue<string>()); // newest first
        var read = await A.Patch($"/submissions/{Id(first)}", """{ "status": "read" }""");
        Assert.Equal((200, "read"), (read.Status, read["status"].GetValue<string>()));
        Assert.Equal(1, (await A.Get($"/forms/{_formId}/submissions?status=new")).Body!["total"]!.GetValue<int>());
        (await A.Get($"/forms/{_formId}")).Body.AssertHolds("""{ "submissionCount": 2, "newCount": 1 }""");
        Assert.Equal(400, (await A.Patch($"/submissions/{Id(first)}", """{ "status": "bogus" }""")).Status);
        Assert.Equal(400, (await A.Patch($"/submissions/{Id(first)}", "{}")).Status);
        Assert.Equal(400, (await A.Get($"/forms/{_formId}/submissions?status=bogus")).Status);
        Assert.Equal(204, (await A.Delete($"/submissions/{Id(second)}")).Status);
        Assert.Equal(404, (await A.Delete($"/submissions/{Id(second)}")).Status);
        var audit = await H.AuditEventsAsync();
        Assert.Contains("site.form.create", audit);
        Assert.Contains("site.submission.delete", audit);
    }

    [SkippableFact]
    public async Task Exports_a_csv_the_field_columns_formulas_neutralised_quotes_escaped()
    {
        await StartForm();
        await Post(Valid(("name", "=SUM(1,2)"), ("message", "say \"hi\", ok")));
        var res = await A.Get($"/forms/{_formId}/submissions/export");
        Assert.Equal(200, res.Status);
        Assert.Contains("text/csv", res.Header("Content-Type"));
        Assert.Matches("attachment; filename=\".*\\.csv\"", res.Header("Content-Disposition"));
        var lines = res.Text.Trim().Split(["\r\n", "\n"], StringSplitOptions.None);
        Assert.Contains("name", lines[0]);
        Assert.Contains("email", lines[0]);
        Assert.Contains("\"'=SUM(1,2)\"", lines[1]);
        Assert.Contains("\"say \"\"hi\"\", ok\"", lines[1]);
    }

    [SkippableFact]
    public async Task The_job_removes_submissions_older_than_the_forms_retention_0_keeps_them()
    {
        await StartForm(formExtra: """{ "notify": true, "retentionDays": 30 }""");
        var keep = (await A.Post($"/sites/{_siteId}/forms", """{ "name": "Keep", "fields": [{ "name": "a", "label": "A", "type": "text" }], "retentionDays": 0 }""")).Body!;
        await Post(Valid());
        await A.PostForm(Id(keep), new() { ["a"] = "x" });
        H.Time.Advance(TimeSpan.FromDays(31));
        Assert.Equal(1, await H.Service.PurgeSubmissionsAsync());
        Assert.Equal(0, (await A.Get($"/forms/{_formId}/submissions")).Body!["total"]!.GetValue<int>());
        Assert.Equal(1, (await A.Get($"/forms/{Id(keep)}/submissions")).Body!["total"]!.GetValue<int>());
    }

    [SkippableFact]
    public async Task Deleting_a_form_deletes_its_submissions_deleting_the_site_does_too()
    {
        await StartForm();
        var free = await A.Form(_siteId, null, "Free");
        await A.PostForm(Id(free), new() { ["a"] = "x" });
        var before = (await A.Get("/stats")).Body!["newSubmissions"]!.GetValue<int>();
        await A.Delete($"/forms/{Id(free)}");
        Assert.Equal(before - 1, (await A.Get("/stats")).Body!["newSubmissions"]!.GetValue<int>());
        await Post(Valid());
        await A.Delete($"/sites/{_siteId}");
        Assert.Equal(0, (await A.Get("/stats")).Body!["newSubmissions"]!.GetValue<int>());
    }

    // ---- the client address of the rate limit: what the host's forwarded headers give

    private Task<SiteFormResult> Submit(string ip, string name = "Ana") =>
        H.Service.SubmitFormAsync(_formId, new Dictionary<string, string[]> { ["name"] = [name], ["email"] = ["ana@example.com"] }, ip);

    private async Task<int> Status(string ip, string name = "Ana")
    {
        try { await Submit(ip, name); return 201; }
        catch (SiteException ex) { return ex.Status; }
    }

    [SkippableFact]
    public async Task Rate_limit_an_IPv6_address_counts_by_its_56_all_addresses_of_one_56_share_the_budget_another_56_has_its_own()
    {
        await StartForm(o => o.SubmissionsPerHour = 2);
        Assert.Equal(201, await Status("2001:db8:1:100::1"));
        Assert.Equal(201, await Status("2001:db8:1:1ff:aaaa:bbbb:cccc:dddd"));
        // the third address is inside the same /56 (2001:db8:1:1xx), a fresh /64 does not help
        Assert.Equal(429, await Status("2001:db8:1:142:1::9"));
        // a different /56 of the same /48 has its own count
        Assert.Equal(201, await Status("2001:db8:1:200::1"));
    }

    [SkippableFact]
    public async Task Rate_limit_the_48_bucket_of_an_IPv6_address_holds_ten_times_the_limit_across_its_56s()
    {
        await StartForm(o => o.SubmissionsPerHour = 1);
        // ten different /56 of one /48: one post each is fine (1 per /56), the 11th is over the /48 bucket (10 x 1)
        for (var i = 0; i < 10; i++) Assert.Equal(201, await Status($"2001:db8:7:{i:x}00::1"));
        Assert.Equal(429, await Status("2001:db8:7:a00::1"));
        // another /48 is not touched
        Assert.Equal(201, await Status("2001:db8:8::1"));
    }

    [SkippableFact]
    public async Task Rate_limit_a_form_takes_submissionsPerFormPerHour_valid_posts_an_hour_from_everyone_then_nothing_is_stored_and_no_event_is_sent()
    {
        await StartForm(o => { o.SubmissionsPerHour = 100; o.SubmissionsPerFormPerHour = 3; });
        var events = new List<string>();
        H.Host.Services.GetRequiredService<IQdEventBus>().Subscribe("site:form-submitted", (e, _) => { lock (events) events.Add("e"); return Task.CompletedTask; });
        for (var i = 0; i < 3; i++) Assert.Equal(201, await Status($"203.0.113.{i + 1}"));
        await Task.Delay(100);
        var before = events.Count;
        var refused = await Post(Valid(), "application/json");
        Assert.Equal((429, "too_many_requests"), (refused.Status, refused.Code));
        Assert.Equal(429, await Status("203.0.113.99"));
        await Task.Delay(100);
        Assert.Equal(3, (await A.Get($"/forms/{_formId}/submissions")).Body!["total"]!.GetValue<int>());
        Assert.Equal(before, events.Count);
        // an hour later the budget is back
        H.Time.Advance(TimeSpan.FromMilliseconds(3_700_000));
        Assert.Equal(201, await Status("203.0.113.1"));
    }

    [SkippableFact]
    public async Task Rate_limit_posts_refused_for_validation_do_not_use_the_form_budget()
    {
        await StartForm(o => { o.SubmissionsPerHour = 100; o.SubmissionsPerFormPerHour = 2; });
        for (var i = 0; i < 5; i++) Assert.Equal(400, (await Post(new() { ["email"] = "ana@example.com" }, "application/json")).Status);
        // stored posts (a robot-trap post is stored as spam) count
        Assert.Equal(201, await Status("198.51.100.1"));
        Assert.Equal(201, await Status("198.51.100.2"));
        Assert.Equal(429, await Status("198.51.100.3"));
    }

    [SkippableFact]
    public async Task The_rate_limit_counts_by_the_address_the_host_resolves_behind_a_proxy_forwarded_headers_of_the_host_are_used()
    {
        await Start(o => o.SubmissionsPerHour = 2, beforeRouting: app => app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedFor }));
        var site = await A.Site();
        var form = await A.Form(Id(site));
        Task<Res> From(string ip) => A.PostFormWithHeader(Id(form), new() { ["a"] = "x" }, "X-Forwarded-For", ip);
        Assert.Equal(201, (await From("203.0.113.1")).Status);
        Assert.Equal(201, (await From("203.0.113.1")).Status);
        Assert.Equal(429, (await From("203.0.113.1")).Status);
        // another visitor behind the same proxy has its own count
        Assert.Equal(201, (await From("203.0.113.2")).Status);
    }

    [SkippableFact]
    public async Task Without_forwarded_headers_configured_by_the_host_a_forged_header_does_not_get_around_the_rate_limit()
    {
        await Start(o => o.SubmissionsPerHour = 2);
        var site = await A.Site();
        var form = await A.Form(Id(site));
        Task<Res> From(string ip) => A.PostFormWithHeader(Id(form), new() { ["a"] = "x" }, "X-Forwarded-For", ip);
        Assert.Equal(201, (await From("203.0.113.1")).Status);
        Assert.Equal(201, (await From("203.0.113.2")).Status);
        Assert.Equal(429, (await From("203.0.113.3")).Status);
    }
}

public sealed class SiteFormsMemoryTests() : SiteFormsTests(SiteStoreKind.Memory);

public sealed class SiteFormsSqliteTests() : SiteFormsTests(SiteStoreKind.Sqlite);
