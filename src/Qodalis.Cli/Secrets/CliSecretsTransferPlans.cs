using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>A refusal of the request itself (not of a row): becomes a 400 with <c>fields</c>.</summary>
public sealed class CliSecretTransferRequestException(IReadOnlyDictionary<string, string> fields)
    : CliSecretValueException(string.Join("; ", fields.Select(f => $"{f.Key}: {f.Value}")))
{
    public IReadOnlyDictionary<string, string> Fields { get; } = fields;

    public CliSecretTransferRequestException(string field, string message) : this(new Dictionary<string, string> { [field] = message }) { }
}

/// <summary>One row of an import or restore preview: what the entry would do. Holds no value.</summary>
public sealed record CliSecretTransferRow(string Name, string? Environment, string Action, string? Reason, string Type, IReadOnlyList<string> Fields, string? OriginalName = null)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["name"] = Name };
        if (OriginalName != null) o["originalName"] = OriginalName;
        if (Environment != null) o["environment"] = Environment;
        o["action"] = Action;
        if (Reason != null) o["reason"] = Reason;
        o["type"] = Type;
        o["fields"] = new JsonArray([.. Fields.Select(f => (JsonNode?)JsonValue.Create(f))]);
        return o;
    }
}

public sealed record CliSecretTransferCounts(int Create, int Update, int Same, int Invalid)
{
    public JsonObject ToJson() => new() { ["create"] = Create, ["update"] = Update, ["same"] = Same, ["invalid"] = Invalid };
}

/// <summary>The rows and what is written for each one that is a create or an update (by the row's index).</summary>
public sealed class CliSecretTransferPlan
{
    public List<CliSecretTransferRow> Rows { get; } = [];
    public Dictionary<int, (string Key, CliSecretPut Input)> Writes { get; } = [];

    public CliSecretTransferCounts Counts() => new(Rows.Count(r => r.Action == "create"), Rows.Count(r => r.Action == "update"), Rows.Count(r => r.Action == "same"), Rows.Count(r => r.Action == "invalid"));
}

public sealed record CliSecretTransferResult(int Created, int Updated, int Same, int Total, IReadOnlyList<(string Name, string? Environment, string Action, string? OriginalName)> Items)
{
    public JsonObject ToJson() => new()
    {
        ["created"] = Created, ["updated"] = Updated, ["same"] = Same, ["total"] = Total,
        ["items"] = new JsonArray([.. Items.Select(i =>
        {
            var o = new JsonObject { ["name"] = i.Name };
            if (i.OriginalName != null) o["originalName"] = i.OriginalName;
            if (i.Environment != null) o["environment"] = i.Environment;
            o["action"] = i.Action;
            return (JsonNode?)o;
        })]),
    };
}

/// <summary>The body of an import request.</summary>
public sealed class CliSecretImportRequest
{
    public JsonNode? Format { get; init; }
    public JsonNode? Content { get; init; }
    public JsonNode? Folder { get; init; }
    public JsonNode? Env { get; init; }
    public JsonNode? Type { get; init; }
    public JsonNode? Name { get; init; }
    public JsonNode? KeepNames { get; init; }

    public static CliSecretImportRequest Of(JsonObject body) => new()
    {
        Format = body["format"], Content = body["content"], Folder = body["folder"], Env = body["env"], Type = body["type"], Name = body["name"], KeepNames = body["keepNames"],
    };
}

/// <summary>Import and restore: the preview rows and the chosen ones written (spec 1b.7). The answers hold no value.</summary>
public static class CliSecretsTransferPlans
{
    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The reason a write was refused, as a row says it: the vault's message, or one line for "not allowed or not there".</summary>
    private static string ReasonOf(CliSecretException e) => e switch
    {
        CliSecretNotFoundException or CliSecretForbiddenException => "you may not write here",
        CliSecretFieldsException f => string.Join("; ", f.Fields.Select(x => $"{x.Key}: {x.Value}")),
        _ => e.Message,
    };

    private static async Task<(string Action, string? Reason, string Type, IReadOnlyList<string> Fields)> Judge(CliSecretsView view, string key, CliSecretPut input)
    {
        try
        {
            var p = await view.PreviewPutAsync(key, input);
            return (p.Action, null, p.Type, p.Fields);
        }
        catch (CliSecretException e)
        {
            return ("invalid", ReasonOf(e), input.Type ?? CliSecretTypes.Text, [.. input.Fields?.Select(f => f.Key) ?? []]);
        }
    }

    private sealed record Checked(string Format, string Content, string? Folder, string? Env, string Type, string? Name, bool KeepNames);

    /// <summary>The import body, checked; throws <see cref="CliSecretTransferRequestException"/> naming the field.</summary>
    private static Checked CheckImportBody(CliSecretImportRequest body)
    {
        var problems = new Dictionary<string, string>();
        var format = Str(body.Format);
        if (format is not ("env" or "json")) problems["format"] = "must be env or json";
        var content = Str(body.Content);
        if (content == null) problems["content"] = "must be the text of the file";
        else if (content.Length > CliSecretTransfer.MaxChars) problems["content"] = "is too large";
        if (body.Folder != null && Str(body.Folder) == null) problems["folder"] = "must be a path";
        var env = Str(body.Env);
        if (body.Env != null && env != "" && (env == null || !CliSecretRuleKinds.IsValidEnvironment(env))) problems["env"] = "must be an environment name";
        var type = Str(body.Type);
        if (body.Type != null && type is not ("text" or "keyvalue")) problems["type"] = "must be text or keyvalue";
        if (body.Name != null && Str(body.Name) == null) problems["name"] = "must be text";
        if (problems.Count > 0) throw new CliSecretTransferRequestException(problems);
        return new Checked(format!, content!, Str(body.Folder) is { Length: > 0 } f ? f : null, env is { Length: > 0 } ? env : null, type ?? "text",
            Str(body.Name) is { Length: > 0 } n ? n : null, body.KeepNames is JsonValue k && k.GetValueKind() == JsonValueKind.True);
    }

    /// <summary>The rows an import file makes (and what writing each would put): one per entry, or one for the whole file with <c>type: keyvalue</c>.</summary>
    public static async Task<CliSecretTransferPlan> BuildImportAsync(CliSecretsView view, CliSecretImportRequest raw, string by, string? comment = null)
    {
        var body = CheckImportBody(raw);
        var parsed = body.Format == "env" ? CliSecretTransfer.ParseEnv(body.Content) : CliSecretTransfer.EntriesOfJson(body.Content);
        var plan = new CliSecretTransferPlan();
        void Add(CliSecretTransferRow row, (string Key, CliSecretPut Input)? write = null)
        {
            if (write != null && row.Action != "invalid") plan.Writes[plan.Rows.Count] = write.Value;
            plan.Rows.Add(row);
        }
        CliSecretPut Put(string type, string? value, JsonObject? fields) => new() { By = by, Comment = string.IsNullOrEmpty(comment) ? null : comment, Type = type, Value = value, Fields = fields };
        if (body.Type == "keyvalue")
        {
            foreach (var e in parsed.Errors) Add(new(e.Line > 0 ? $"(line {e.Line})" : "(file)", null, "invalid", e.Reason, "keyvalue", []));
            var name = body.Name != null ? CliSecretTransfer.ImportName(body.Name, body.Folder, true) : null;
            if (name == null) Add(new("(file)", null, "invalid", "a keyvalue import needs name: the name of the secret", "keyvalue", []));
            else if (parsed.Entries.Count == 0) Add(new(name, null, "invalid", "the file has no entries", "keyvalue", []));
            else
            {
                var key = CliSecretRuleKinds.KeyOf(name, body.Env);
                var fields = new JsonObject();
                foreach (var e in parsed.Entries) fields[e.Key] = e.Value;
                var input = Put("keyvalue", null, fields);
                var j = await Judge(view, key, input);
                Add(new(name, body.Env, j.Action, j.Reason, j.Type, j.Fields), (key, input));
            }
            return plan;
        }

        // Entries and the lines that are not entries (rows too, named by their line), in the order of the file
        var lines = parsed.Entries.Select(e => (e.Line, Entry: (CliSecretImportEntry?)e, Error: (CliSecretImportError?)null))
            .Concat(parsed.Errors.Select(e => (e.Line, Entry: (CliSecretImportEntry?)null, Error: (CliSecretImportError?)e))).OrderBy(l => l.Line).ToList();
        var seen = new HashSet<string>();
        foreach (var l in lines)
        {
            if (l.Error != null)
            {
                Add(new(l.Error.Line > 0 ? $"(line {l.Error.Line})" : "(file)", null, "invalid", l.Error.Reason, CliSecretTypes.Text, []));
                continue;
            }
            var e = l.Entry!;
            var name = CliSecretTransfer.ImportName(e.Key, body.Folder, body.KeepNames);
            var problem = CliSecretTransfer.ImportNameProblem(name) ?? (seen.Contains(name) ? "the same name as another row" : null);
            if (problem != null)
            {
                Add(new(name, null, "invalid", problem, CliSecretTypes.Text, []));
                continue;
            }
            seen.Add(name);
            var key = CliSecretRuleKinds.KeyOf(name, body.Env);
            var input = Put(CliSecretTypes.Text, e.Value, null);
            var j = await Judge(view, key, input);
            Add(new(name, body.Env, j.Action, j.Reason, j.Type, [], name[(name.LastIndexOf('/') + 1)..] != e.Key ? e.Key : null), (key, input));
        }
        return plan;
    }

    /// <summary>The rows of a restore file: what each record would do on this server.</summary>
    public static async Task<CliSecretTransferPlan> BuildRestoreAsync(CliSecretsView view, IReadOnlyList<CliSecretExportItem> items, string by, string? comment = null)
    {
        var plan = new CliSecretTransferPlan();
        // Bases are written before the values of their environments
        var ordered = items.OrderBy(i => i.Environment != null ? 1 : 0).ToList();
        var creating = new HashSet<string>();
        foreach (var item in ordered)
        {
            var key = CliSecretRuleKinds.KeyOf(item.Name, item.Environment);
            if (item.Problem != null)
            {
                plan.Rows.Add(new CliSecretTransferRow(item.Name, item.Environment, "invalid", item.Problem, CliSecretTypes.Text, []));
                continue;
            }
            var type = item.Type;
            var fields = item.Fields;
            var input = new CliSecretPut
            {
                By = by,
                Comment = string.IsNullOrEmpty(comment) ? null : comment,
                Type = type,
                Value = type == CliSecretTypes.Text ? fields["value"] is JsonValue v && v.TryGetValue<string>(out var text) ? text : null : null,
                Fields = type == CliSecretTypes.Text ? null : fields,
                Description = item.Environment != null ? null : item.Description ?? "",
                OwnerSet = item.Environment == null,
                Owner = item.Environment == null ? item.Owner : null,
                Dates = item.ExpiresAt != null || item.RotateEveryDays != null || item.OnExpiry != null
                    ? new CliSecretDates
                    {
                        ExpiresAtSet = item.ExpiresAt != null, ExpiresAt = item.ExpiresAt,
                        RotateEveryDaysSet = item.RotateEveryDays != null, RotateEveryDays = item.RotateEveryDays,
                        OnExpiry = item.OnExpiry,
                    }
                    : null,
            };
            (string Action, string? Reason, string Type, IReadOnlyList<string> Fields) j;
            if (item.Environment != null && creating.Contains(item.Name))
            {
                // The base comes with the file: its value for the environment is judged by its content alone
                j = ("create", null, type, type == CliSecretTypes.Text ? [] : [.. fields.Select(f => f.Key)]);
            }
            else j = await Judge(view, key, input);
            if (item.Environment == null && j.Action == "create") creating.Add(item.Name);
            var row = new CliSecretTransferRow(item.Name, item.Environment, j.Action, j.Reason, j.Type, type == CliSecretTypes.Text ? [] : j.Fields);
            if (j.Action != "invalid") plan.Writes[plan.Rows.Count] = (key, input);
            plan.Rows.Add(row);
        }
        return plan;
    }

    /// <summary>
    /// Writes the chosen rows (by name: a name takes its environments with it; none: every row) all together. A chosen row that is invalid stops everything: nothing is written.
    /// Throws <see cref="CliSecretTransferRequestException"/> for a name no row has.
    /// </summary>
    public static async Task<CliSecretTransferResult> ApplyAsync(CliSecretsView view, CliSecretTransferPlan plan, IReadOnlyList<string>? names)
    {
        if (names != null)
        {
            var known = plan.Rows.Select(r => r.Name).ToHashSet();
            var unknown = names.Where(n => !known.Contains(n)).ToList();
            if (unknown.Count > 0) throw new CliSecretTransferRequestException("names", $"no row named {string.Join(", ", unknown.Select(n => JsonSerializer.Serialize(n)))}");
        }
        var chosen = plan.Rows.Select((row, index) => (Row: row, Index: index)).Where(c => names == null || names.Contains(c.Row.Name)).ToList();
        var invalid = chosen.Where(c => c.Row.Action == "invalid").ToList();
        if (invalid.Count > 0) throw new CliSecretTransferRequestException("names", string.Join("; ", invalid.Select(c => $"{c.Row.Name}: {c.Row.Reason ?? "invalid"}")));
        var toWrite = chosen.Where(c => c.Row.Action is "create" or "update").Select(c => plan.Writes[c.Index]).ToList();
        await view.PutManyAsync(toWrite);
        int created = 0, updated = 0, same = 0;
        var items = new List<(string, string?, string, string?)>();
        foreach (var (row, _) in chosen)
        {
            if (row.Action == "create") created++;
            else if (row.Action == "update") updated++;
            else same++;
            items.Add((row.Name, row.Environment, row.Action, row.OriginalName));
        }
        return new CliSecretTransferResult(created, updated, same, chosen.Count, items);
    }

    /// <summary>The records of an export file's plain text, checked. Throws <see cref="CliSecretTransferRequestException"/> when it is not what an export holds.</summary>
    public static (List<CliSecretExportItem> Items, string? ExportedAt) ItemsOfExport(string plain)
    {
        JsonNode? doc;
        try { doc = JsonNode.Parse(plain); }
        catch (Exception e) when (e is JsonException or ArgumentException) { throw new CliSecretTransferRequestException("file", "does not hold secrets"); }
        if (doc is not JsonObject o || o["format"] is not JsonValue f || !f.TryGetValue<int>(out var format) || format != 1 || o["items"] is not JsonArray list)
            throw new CliSecretTransferRequestException("file", "does not hold secrets");
        var items = list.Select(CliSecretExportItem.FromJson).OfType<CliSecretExportItem>().ToList();
        return (items, Str(o["exportedAt"]));
    }
}
