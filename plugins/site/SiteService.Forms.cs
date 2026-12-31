using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Notifications;

namespace Qodalis.Server.Plugin.Site;

public sealed partial class SiteService
{
    private static readonly Regex BlockIdPattern = new(@"^[A-Za-z0-9_-]{1,32}\z", RegexOptions.Compiled, SiteRegex.Timeout);
    private static readonly Regex EmailPattern = new($"^[^{SiteValidation.JsWhitespaceClass}@]+@[^{SiteValidation.JsWhitespaceClass}@]+\\.[^{SiteValidation.JsWhitespaceClass}@]+\\z", RegexOptions.Compiled, SiteRegex.Timeout);
    private static readonly Regex TelPattern = new($"^[0-9+()\\-.{SiteValidation.JsWhitespaceClass}]{{3,40}}\\z", RegexOptions.Compiled, SiteRegex.Timeout);
    private static readonly Regex DatePattern = new(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}\z", RegexOptions.Compiled, SiteRegex.Timeout);
    private static readonly Regex RadixNumber = new(@"^(0[xX][0-9a-fA-F]+|0[bB][01]+|0[oO][0-7]+)\z", RegexOptions.Compiled, SiteRegex.Timeout);
    private static readonly string[] TrueWords = ["on", "true", "1", "yes"];

    // ---------------------------------------------------------------- submissions

    private static JsonObject SubmissionJson(SubmissionRecord s) => new()
    {
        ["id"] = s.Id, ["formId"] = s.FormId, ["createdAt"] = s.CreatedAt, ["data"] = Clone(s.Data), ["pagePath"] = s.PagePath, ["status"] = s.Status,
    };

    public async Task<JsonObject> ListSubmissionsAsync(string formId, IReadOnlyDictionary<string, string?>? query, SiteCaller caller)
    {
        Require(caller, SitePermissions.Forms);
        await RequireFormAsync(formId);
        var status = SiteValidation.QueryString(query, "status");
        if (status != null && !SiteConstants.SubmissionStatuses.Contains(status)) throw new SiteException($"status must be one of: {string.Join(", ", SiteConstants.SubmissionStatuses)}", 400, "status");
        var (_, size, skip) = SiteValidation.PageParams(query);
        var result = await Store.ListSubmissionsAsync(formId, status, skip, size);
        return new JsonObject { ["items"] = Arr(result.Items.Select(s => (JsonNode?)SubmissionJson(s))), ["total"] = result.Total };
    }

    private async Task<SubmissionRecord> RequireSubmissionAsync(string id)
    {
        var s = ValidId(id) ? await Store.GetSubmissionAsync(id) : null;
        return s ?? throw new SiteException("submission not found", 404);
    }

    /// <summary>Whether a public list of the form shows a submission of this status: approved (moderation on, the default); anything but spam and rejected (off).</summary>
    private static bool ShownInList(FormRecord? form, string status) => form is { Moderation: false } ? SiteConstants.PublicUnmoderated.Contains(status) : status == "approved";

    public async Task<JsonObject> UpdateSubmissionAsync(string id, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Forms);
        var s = await RequireSubmissionAsync(id);
        var status = SiteValidation.OneOf(body, "status", SiteConstants.SubmissionStatuses) ?? throw new SiteException("status is required", 400, "status");
        if (status == s.Status) return SubmissionJson(s);
        var form = await Store.GetFormAsync(s.FormId);
        await Store.SetSubmissionStatusAsync(id, status);
        // what a public list shows may have changed
        if (ShownInList(form, status) != ShownInList(form, s.Status)) await DataChangedAsync(SiteData.FormsSource);
        if ((status == "approved") != (s.Status == "approved"))
            await AuditAsync($"site.submission.{(status == "approved" ? "approve" : "unapprove")}", caller, $"submission:{id}", status == "approved" ? "Submission approved" : "Submission no longer approved",
                new() { ["siteId"] = s.SiteId, ["formId"] = s.FormId });
        await AuditAsync("site.submission.status", caller, $"submission:{id}", $"Submission {s.Status} -> {status}", new() { ["siteId"] = s.SiteId, ["formId"] = s.FormId, ["from"] = s.Status, ["to"] = status });
        var site = await Store.GetSiteAsync(s.SiteId);
        if (site != null)
            await EmitAsync(SiteConstants.SubmissionStatusChangedEvent, site, new JsonObject
            {
                ["formId"] = s.FormId, ["formName"] = form?.Name ?? "", ["submissionId"] = id, ["status"] = status, ["previousStatus"] = s.Status,
            });
        return SubmissionJson(s with { Status = status });
    }

    /// <summary><c>POST /sites/{id}/forms/{formId}/submissions/status { ids (1 to 200), status }</c>: sets the status of many submissions of one form; the ones that could not be changed are listed with a code.</summary>
    public async Task<JsonObject> SetSubmissionsStatusAsync(string siteId, string formId, JsonNode? bodyNode, SiteCaller caller)
    {
        Require(caller, SitePermissions.Forms);
        var body = Body(bodyNode);
        var form = await RequireFormAsync(formId);
        if (form.SiteId != siteId) throw new SiteException("form not found", 404);
        var status = SiteValidation.OneOf(body, "status", SiteConstants.SubmissionStatuses) ?? throw new SiteException("status is required", 400, "status");
        if (body["ids"] is not JsonArray ids || ids.Count < 1 || ids.Count > 200 || ids.Any(i => SiteValidation.AsString(i) == null))
            throw new SiteException("ids must be a list of 1 to 200 submission ids", 400, "ids");
        var changed = 0;
        var failed = new JsonArray();
        foreach (var id in ids.Select(i => SiteValidation.AsString(i)!).Distinct(StringComparer.Ordinal))
        {
            try
            {
                var s = await Store.GetSubmissionAsync(id);
                if (s == null || s.FormId != formId)
                {
                    failed.Add(new JsonObject { ["id"] = id, ["code"] = "not_found" });
                    continue;
                }
                if (s.Status != status)
                {
                    await UpdateSubmissionAsync(id, new JsonObject { ["status"] = status }, caller);
                    changed++;
                }
            }
            catch (SiteException ex)
            {
                failed.Add(new JsonObject { ["id"] = id, ["code"] = ex.Code });
            }
            catch (Exception)
            {
                failed.Add(new JsonObject { ["id"] = id, ["code"] = "failed" });
            }
        }
        return new JsonObject { ["changed"] = changed, ["failed"] = failed };
    }

    /// <summary>One submission (<c>site:forms</c>); 404 for an id that is not one.</summary>
    public async Task<JsonObject> GetSubmissionAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Forms);
        return SubmissionJson(await RequireSubmissionAsync(id));
    }

    /// <summary>
    /// <c>PUT /submissions/{id}/values</c> <c>{ values: { field: text|number|boolean } }</c>: sets fields the form declares "set by a flow" (<c>setByFlow</c>); any other field is 400 <c>not_flow_field</c>.
    /// Values are checked like a visitor's (type, length), numbers and booleans written as text. Needs <c>site:forms</c>.
    /// </summary>
    public async Task<JsonObject> UpdateSubmissionValuesAsync(string id, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Forms);
        var s = await RequireSubmissionAsync(id);
        var form = await RequireFormAsync(s.FormId);
        if (body["values"] is not JsonObject values) throw new SiteException("values must be an object of field names and values", 400, "values");
        var fields = FieldsOf(form);
        var data = (JsonObject)s.Data.DeepClone();
        foreach (var (name, raw) in values)
        {
            var field = fields.FirstOrDefault(f => f.Name == name);
            if (field is not { SetByFlow: true }) throw new SiteException($"\"{name}\" is not a field the form lets a flow set", 400, "values", "not_flow_field");
            var text = raw is JsonValue v ? (SiteValidation.AsString(v) ?? (SiteValidation.AsBool(v) is { } b ? (b ? "true" : "false") : SiteValidation.AsNumber(v) != null ? v.ToJsonString() : null)) : null;
            if (text == null) throw new SiteException($"the value of \"{name}\" must be text, a number or a boolean", 400, "values");
            var value = ReadSubmitted(field with { Required = false }, true, text);
            if (value == null) data.Remove(name);
            else data[name] = value;
        }
        await Store.SetSubmissionDataAsync(id, data);
        var names = values.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        if (form.PublicFields.Any(names.Contains) && ShownInList(form, s.Status)) await DataChangedAsync(SiteData.FormsSource);
        await AuditAsync("site.submission.update", caller, $"submission:{id}", "Submission values set by a flow", new() { ["siteId"] = s.SiteId, ["formId"] = s.FormId, ["fields"] = new JsonArray(names.Select(n => (JsonNode?)n).ToArray()) });
        return SubmissionJson(s with { Data = data });
    }

    public async Task DeleteSubmissionAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Forms);
        var s = await RequireSubmissionAsync(id);
        await Store.DeleteSubmissionAsync(id);
        if (s.Status == "approved" || SiteConstants.PublicUnmoderated.Contains(s.Status)) await DataChangedAsync(SiteData.FormsSource);
        await AuditAsync("site.submission.delete", caller, $"submission:{id}", "Submission deleted", new() { ["siteId"] = s.SiteId, ["formId"] = s.FormId });
    }

    /// <summary>The submissions of a form as CSV: id, createdAt, status, pagePath, one column per field, and <c>_consent</c> when the form asks for consent. Cells that start like a formula are prefixed with a quote.</summary>
    public async Task<string> ExportSubmissionsAsync(string formId, SiteCaller caller)
    {
        Require(caller, SitePermissions.Forms);
        var form = await RequireFormAsync(formId);
        var rows = await Store.AllSubmissionsAsync(formId);
        var names = form.Fields.Select(f => SiteValidation.AsString((f as JsonObject)?["name"]) ?? "").ToList();
        if (!string.IsNullOrEmpty(form.ConsentLabel)) names.Add("_consent");
        static string Cell(string? value)
        {
            var text = value ?? "";
            if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r') text = "'" + text;
            return text.IndexOfAny(['"', ',', '\r', '\n']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
        }
        static string? Text(JsonNode? node) => node == null ? null : SiteValidation.AsString(node) ?? (SiteValidation.AsBool(node) is { } b ? (b ? "true" : "false") : node.ToJsonString());
        var lines = new List<string> { string.Join(",", new[] { "id", "createdAt", "status", "pagePath" }.Concat(names).Select(n => Cell(n))) };
        foreach (var s in rows)
            lines.Add(string.Join(",", new[] { s.Id, s.CreatedAt, s.Status, s.PagePath }.Concat(names.Select(n => Text(s.Data[n]) ?? "")).Select(c => Cell(c))));
        return string.Join("\r\n", lines) + "\r\n";
    }

    // ---------------------------------------------------------------- public form posts

    private static string HashIp(string? ip) =>
        string.IsNullOrEmpty(ip) ? "" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(IpHashPrefix + ip)))[..32];

    private sealed record FormField(string Name, string Label, string Type, bool Required, int? MaxLength, List<string> Options, bool SetByFlow = false);

    private static List<FormField> FieldsOf(FormRecord form) => form.Fields.OfType<JsonObject>().Select(f => new FormField(
        SiteValidation.AsString(f["name"]) ?? "", SiteValidation.AsString(f["label"]) ?? "", SiteValidation.AsString(f["type"]) ?? "text", SiteValidation.AsBool(f["required"]) == true,
        SiteValidation.AsNumber(f["maxLength"]) is { } m ? (int)m : null,
        f["options"] is JsonArray o ? o.Select(x => SiteValidation.AsString(x) ?? "").ToList() : [], SiteValidation.AsBool(f["setByFlow"]) == true)).ToList();

    private static bool IsTruthyWord(JsonNode? raw) =>
        SiteValidation.AsBool(raw) == true || (SiteValidation.AsString(raw) is { } s && TrueWords.Contains(s.ToLowerInvariant()));

    private static bool IsJsNumber(string value)
    {
        if (RadixNumber.IsMatch(value)) return true;
        return double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) && !value.Contains(',');
    }

    private static bool IsRealDate(string value)
    {
        if (!DatePattern.IsMatch(value)) return false;
        var year = int.Parse(value[..4], CultureInfo.InvariantCulture);
        var month = int.Parse(value[5..7], CultureInfo.InvariantCulture);
        var day = int.Parse(value[8..10], CultureInfo.InvariantCulture);
        // a real calendar date, as the Node plugin's isCalendarDate (leap years included)
        return year >= 1 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month);
    }

    /// <summary>One field's value from a form post: the text, a boolean for a checkbox, or null for an optional empty field (400 naming the field otherwise).</summary>
    private static JsonNode? ReadSubmitted(FormField field, bool present, JsonNode? raw)
    {
        if (field.Type == "checkbox")
        {
            var checkedBox = IsTruthyWord(raw);
            if (field.Required && !checkedBox) throw new SiteException($"{field.Label} is required", 400, field.Name, "required");
            return checkedBox;
        }
        if (present && raw != null && SiteValidation.AsString(raw) == null) throw new SiteException($"{field.Name} must be one value", 400, field.Name);
        var value = SiteValidation.JsTrim(SiteValidation.StripNul(SiteValidation.AsString(raw) ?? ""));
        if (value == "")
        {
            if (field.Required) throw new SiteException($"{field.Label} is required", 400, field.Name, "required");
            return null;
        }
        var max = field.MaxLength ?? (field.Type == "textarea" ? 5000 : 2000);
        if (SiteValidation.CodePoints(value) > max) throw new SiteException($"{field.Label} is longer than {max} characters", 400, field.Name);
        SiteException Bad(string what) => new($"{field.Label} must be {what}", 400, field.Name);
        switch (field.Type)
        {
            case "email":
                if (!EmailPattern.IsMatch(value) || value.Length > 320) throw Bad("an email address");
                break;
            case "tel":
                if (!TelPattern.IsMatch(value)) throw Bad("a phone number");
                break;
            case "url":
                if (!SiteValidation.IsAbsoluteHttpUrl(value)) throw Bad("an http or https address");
                break;
            case "number":
                if (!IsJsNumber(value)) throw Bad("a number");
                break;
            case "date":
                if (!IsRealDate(value)) throw Bad("a date (YYYY-MM-DD)");
                break;
            case "select":
                if (!field.Options.Contains(value)) throw Bad("one of the options");
                break;
        }
        return value;
    }

    /// <summary>A form post of a browser (<c>application/x-www-form-urlencoded</c> or multipart) as a JSON body: a field sent once is its text, a repeated one a list (refused as "one value").</summary>
    public static JsonObject FormBody(IEnumerable<KeyValuePair<string, string[]>> fields)
    {
        var body = new JsonObject();
        foreach (var (name, values) in fields)
            body[name] = values.Length == 1 ? values[0] : new JsonArray(values.Select(v => (JsonNode?)v).ToArray());
        return body;
    }

    public Task<SiteFormResult> SubmitFormAsync(string formId, IReadOnlyDictionary<string, string[]> fields, string? ip, CancellationToken ct = default) =>
        SubmitFormAsync(formId, FormBody(fields), ip, ct);

    /// <summary>
    /// A visitor's form post. Returns where to send the visitor (the site-relative page and the block's fragment base) and whether it was stored;
    /// throws <see cref="SiteException"/> 400 (a field), 404 (no such form) or 429 (too many from this address).
    /// </summary>
    public async Task<SiteFormResult> SubmitFormAsync(string formId, JsonObject body, string? ip, CancellationToken ct = default)
    {
        var form = (ValidId(formId) ? await Store.GetFormAsync(formId, ct) : null) ?? throw new SiteException("form not found", 404);
        var site = await RequireSiteAsync(form.SiteId);
        string? One(string name) => SiteValidation.AsString(body[name]);
        var block = One("_block");
        var blockId = block != null && block != "" && BlockIdPattern.IsMatch(block) ? block : null;
        var page = One("_page") ?? "";
        // `_page` is stored when it looks like a path; it is only a redirect target when it is a path of the active version
        var pagePath = page.StartsWith('/') && !page.StartsWith("//", StringComparison.Ordinal) && page.Length <= SiteLimits.MaxPathLength && BuildPath.IsMatch(page) ? page : "";
        var ipHash = HashIp(SitePressLimiter.IpKey(ip));
        var wideKey = SitePressLimiter.IpWideKey(ip);
        var wideHash = wideKey != null ? HashIp(wideKey) : "";
        var spam = One("website") is { } website && SiteValidation.JsTrim(website) != "";
        var now = Now;
        SubmissionRecord submission = null!;
        var fieldList = FieldsOf(form);
        // The count and the save are one step per form and address, so a burst cannot all pass the count
        await LockedAsync($"form:{form.Id}:{ipHash}", async () =>
        {
            if (ipHash != "")
            {
                var since = SiteIds.Iso(now.AddHours(-1));
                if (await Store.CountSubmissionsByIpAsync(form.Id, ipHash, since, ct) >= _options.SubmissionsPerHour)
                    throw new SiteException("too many submissions from this address; try again later", 429, null, "too_many_requests");
            }
            // in memory, per process: asked before the body is read (a refusal counts nothing) and counted only when the post is valid and about to be stored (an invalid post uses no budget)
            long nowMs = now.ToUnixTimeMilliseconds();
            string? visitor = ipHash != "" ? ipHash : null, wide = wideHash != "" ? wideHash : null;
            void Refuse(string counted)
            {
                if (counted == "ok") return;
                throw new SiteException(counted == "limit_site" ? "this form gets too many submissions; try again later" : "too many submissions from this address; try again later", 429, null, "too_many_requests");
            }
            Refuse(_formLimiter.Hit(site.Id, form.Id, visitor, wide, _options.SubmissionsPerHour, _options.SubmissionsPerFormPerHour, nowMs, false));
            var data = new JsonObject();
            if (spam)
            {
                foreach (var f in fieldList.Where(f => !f.SetByFlow))
                    if (One(f.Name) is { } text)
                    {
                        var clean = SiteValidation.StripNul(text);
                        data[f.Name] = clean.Length > 2000 ? clean[..2000] : clean;
                    }
            }
            else
            {
                foreach (var f in fieldList)
                {
                    // a field a flow sets is not the visitor's to send
                    if (f.SetByFlow) continue;
                    var value = ReadSubmitted(f, body.ContainsKey(f.Name), body[f.Name]);
                    if (value != null) data[f.Name] = value;
                }
                if (form.ConsentLabel != null)
                {
                    if (!IsTruthyWord(body["_consent"])) throw new SiteException("consent is required", 400, "_consent", "required");
                    data["_consent"] = true;
                }
            }
            Refuse(_formLimiter.Hit(site.Id, form.Id, visitor, wide, _options.SubmissionsPerHour, _options.SubmissionsPerFormPerHour, nowMs));
            submission = new SubmissionRecord { Id = NewId(), FormId = form.Id, SiteId = site.Id, CreatedAt = SiteIds.Iso(now), Data = data, PagePath = pagePath, IpHash = ipHash, Status = spam ? "spam" : "new" };
            await Store.SaveSubmissionAsync(submission, ct);
            return 0;
        });
        if (!spam)
        {
            await EmitAsync(SiteConstants.FormSubmittedEvent, site, new JsonObject
            {
                ["formId"] = form.Id, ["formName"] = form.Name, ["submissionId"] = submission.Id, ["data"] = submission.Data.DeepClone(), ["pagePath"] = pagePath,
            });
            if (form.Notify) NotifySubmission(site, form, submission);
        }
        return new SiteFormResult(form, site, pagePath, blockId, spam);
    }

    private void NotifySubmission(SiteRecord site, FormRecord form, SubmissionRecord submission)
    {
        var notifications = _options.Notifications?.Invoke();
        if (notifications == null) return;
        try
        {
            var message = $"\"{form.Name}\" on {site.Name}{(submission.PagePath != "" ? $" ({submission.PagePath})" : "")}";
            notifications.Notify(new QdNotificationInput
            {
                Key = $"site.form.submission:{submission.Id}", Kind = "site.form.submission", Severity = QdNotificationSeverities.Info, Title = "New form submission",
                Message = message.Length > 2000 ? message[..2000] : message, Link = "/modules/site", RequiredPermission = SitePermissions.Forms,
                Data = new JsonObject { ["siteId"] = site.Id, ["formId"] = form.Id, ["submissionId"] = submission.Id },
            });
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("site: notification failed: {Message}", ex.Message);
        }
    }

    /// <summary>Where a form post sends the visitor: the site's prefix + the page (when it is a path of the active version, else <c>/</c>) + the fragment of the block.</summary>
    public async Task<string> RedirectAfterFormAsync(SiteRecord site, string pagePath, string? blockId, bool ok, CancellationToken ct = default)
    {
        var page = "/";
        if (pagePath != "" && site.ActiveVersionId != null)
        {
            var version = await Store.GetVersionAsync(site.ActiveVersionId, ct);
            if (version != null && version.Routes.Any(r => r.Path == pagePath)) page = pagePath;
        }
        var baseUrl = site.PathPrefix + (page == "/" && site.PathPrefix != "" ? "" : page);
        return $"{(baseUrl == "" ? "/" : baseUrl)}{(blockId != null ? $"#{blockId}-{(ok ? "sent" : "error")}" : "")}";
    }

    /// <summary>The job <c>site-purge-submissions</c>: removes the submissions older than their form's retention. Returns how many.</summary>
    public async Task<int> PurgeSubmissionsAsync(CancellationToken ct = default)
    {
        var removed = 0;
        var now = Now;
        foreach (var site in await Store.ListSitesAsync(ct))
            foreach (var form in await Store.ListFormsAsync(site.Id, ct))
                if (form.RetentionDays > 0) removed += await Store.PurgeSubmissionsAsync(form.Id, SiteIds.Iso(now.AddDays(-form.RetentionDays)), ct);
        // the accepted presses of the action buttons are kept 90 days (their counters stay)
        await Store.PurgePressesAsync(SiteIds.Iso(now.AddDays(-PressKeepDays)), ct);
        return removed;
    }
}
