using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>What a put would do (see <see cref="CliSecrets.PreviewPutAsync"/>); never a value.</summary>
public sealed record CliSecretPutPreview(string Action, string Type, IReadOnlyList<string> Fields);

/// <summary>One record of an export file, with its plain value (it exists only between the vault and the sealing of the file).</summary>
public sealed class CliSecretExportItem
{
    public required string Name { get; init; }
    public string? Environment { get; init; }
    public required string Type { get; init; }
    public required JsonObject Fields { get; init; }

    /// <summary>Set when the record of the file is not well formed (a description or owner that is not text): its row is invalid.</summary>
    public string? Problem { get; init; }
    public string? Description { get; init; }
    public string? Owner { get; init; }
    public string? ExpiresAt { get; init; }
    public int? RotateEveryDays { get; init; }
    public string? OnExpiry { get; init; }
    public long Version { get; init; }
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
    public string RotatedAt { get; init; } = "";
    public JsonArray? History { get; init; }

    /// <summary>The item as the file holds it (the order of the keys is the one every server writes).</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["name"] = Name };
        if (Environment != null) o["environment"] = Environment;
        o["type"] = Type;
        o["fields"] = Fields.DeepClone();
        if (!string.IsNullOrEmpty(Description)) o["description"] = Description;
        o["owner"] = Owner;
        if (ExpiresAt != null) o["expiresAt"] = ExpiresAt;
        if (RotateEveryDays != null) o["rotateEveryDays"] = RotateEveryDays;
        if (OnExpiry != null) o["onExpiry"] = OnExpiry;
        o["version"] = Version;
        o["createdAt"] = CreatedAt;
        o["updatedAt"] = UpdatedAt;
        o["rotatedAt"] = RotatedAt;
        if (History != null) o["history"] = History.DeepClone();
        return o;
    }

    /// <summary>A record of an export file; null when it is not one (no name).</summary>
    public static CliSecretExportItem? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o || o["name"] is not JsonValue name || !name.TryGetValue<string>(out var n)) return null;
        string? Text(string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return new CliSecretExportItem
        {
            Name = n,
            // An empty environment is no environment (a base record), as in Node
            Environment = Text("environment") is { Length: > 0 } environment ? environment : null,
            Type = Text("type") ?? CliSecretTypes.Text,
            Fields = o["fields"] as JsonObject ?? [],
            Description = Text("description"),
            Owner = Text("owner"),
            ExpiresAt = Text("expiresAt"),
            RotateEveryDays = o["rotateEveryDays"] is JsonValue r && r.TryGetValue<int>(out var days) ? days : null,
            OnExpiry = Text("onExpiry"),
            Problem = Odd("description") ?? Odd("owner"),
        };
        // A file is a document anyone can edit: what is not text where text belongs is a row that cannot be written, never a crash
        string? Odd(string key) => o[key] is { } v && !(v is JsonValue jv && jv.TryGetValue<string>(out _)) ? $"{key} must be text" : null;
    }
}

public sealed partial class CliSecrets
{
    /// <summary>
    /// What a put would do, without doing it: <c>create</c>, <c>update</c> (a new version or a changed date) or <c>same</c>, with the type and the field names; throws what the
    /// put would throw. Never carries a value.
    /// </summary>
    public Task<CliSecretPutPreview> PreviewPutAsync(string key, CliSecretPut input) => Write(() =>
    {
        var splitName = CliSecretRuleKinds.SplitKey(key).Name;
        if (CliSecretConstants.IsValidName(splitName) && _mountHost?.MountAt(splitName) is { } mountId) return Task.FromResult(PreviewMounted(mountId, key, input));
        var plan = PreparePut(key, input);
        var (name, _) = CliSecretRuleKinds.SplitKey(key);
        if (plan.Existing?.Managed == true) throw new CliSecretValueException($"{name} is managed by the server", "managed");
        var dates = DatesOf(input.Dates, plan.Existing);
        var existing = plan.Existing;
        var metaSame = existing != null
            && (plan.BaseRecord != null || input.Description == null || input.Description == (existing.Description ?? ""))
            && dates.ExpiresAt == existing.ExpiresAt && dates.RotateEveryDays == existing.RotateEveryDays && dates.OnExpiry == existing.OnExpiry;
        var action = existing == null ? "create" : plan.Changed || !metaSame ? "update" : "same";
        return Task.FromResult(new CliSecretPutPreview(action, plan.Type, plan.Content?.FieldNames ?? existing?.Fields ?? []));
    });

    /// <summary>
    /// Several puts as one: in order (a base before the environment values that need it); when one fails, the ones before it are put back as they were (records, values and the
    /// store) and the error is thrown.
    /// </summary>
    public Task<IReadOnlyList<CliSecretInfo>> PutManyAsync(IReadOnlyList<(string Key, CliSecretPut Input)> items) => Write<IReadOnlyList<CliSecretInfo>>(async () =>
    {
        // An import never writes to a mount: the backend cannot be put back as it was when a later row fails
        foreach (var (key, _) in items)
        {
            var itemName = CliSecretRuleKinds.SplitKey(key).Name;
            if (_mountHost?.MountAt(itemName) is { } mountId) throw new CliSecretException("mounted", $"{itemName} is in the mount {mountId}: import into a folder of the vault, or change it in the backend");
        }
        var done = new List<(string Key, CliSecretRecord? Before, string? BeforeValue)>();
        var infos = new List<CliSecretInfo>();
        try
        {
            foreach (var (key, input) in items)
            {
                var before = _records.GetValueOrDefault(key);
                var beforeValue = _values.GetValueOrDefault(key);
                infos.Add((await PutNowAsync(key, input)).Info);
                done.Add((key, before, beforeValue));
            }
        }
        catch
        {
            done.Reverse();
            foreach (var d in done)
            {
                try { await UndoPutAsync(d.Key, d.Before, d.BeforeValue); }
                catch (Exception e) { Warn($"secrets: could not undo the write of {d.Key}: {e.Message}"); }
            }
            throw;
        }
        return infos;
    });

    /// <summary>Puts a record back as it was before a write that is being undone (a new one is deleted).</summary>
    private async Task UndoPutAsync(string key, CliSecretRecord? before, string? beforeValue)
    {
        var (name, _) = CliSecretRuleKinds.SplitKey(key);
        var now = _records.GetValueOrDefault(key);
        if (before == null)
        {
            await _options.Store.DeleteAsync(key);
            _records.TryRemove(key, out _);
            _values.TryRemove(key, out _);
        }
        else
        {
            await _options.Store.PutAsync(before, now?.Version ?? 0);
            _records[key] = before;
            if (beforeValue != null) _values[key] = beforeValue;
        }
        Reindex();
        Emit(name, before != null ? CliSecretChange.Set : CliSecretChange.Deleted, before?.Owner ?? now?.Owner, before?.Managed ?? now?.Managed ?? false);
        _options.Publish?.Invoke(name, before != null ? CliSecretChange.Set : CliSecretChange.Deleted);
    }

    /// <summary>
    /// The records an export holds, with their values (the caller seals them at once and keeps nothing): managed secrets are left out, <paramref name="paths"/> keep a secret that is
    /// one of them or below one, <paramref name="visible"/> the ones a caller may read; a record this server cannot open is counted in <c>Skipped</c>.
    /// </summary>
    public (List<CliSecretExportItem> Items, int Skipped) ExportItems(IReadOnlyList<string>? paths = null, bool history = false, Func<CliSecretRecord, bool>? visible = null)
    {
        var wanted = (paths ?? []).Select(p => p.Trim('/')).Where(p => p.Length > 0).ToList();
        bool Wanted(string name) => wanted.Count == 0 || wanted.Any(p => name == p || name.StartsWith(p + "/", StringComparison.Ordinal));
        var items = new List<CliSecretExportItem>();
        var skipped = 0;
        var records = _records.Values.Where(r => !r.Managed && r.Mount == null && Wanted(r.Name) && (visible?.Invoke(r) ?? true))
            .OrderBy(r => r.Name, StringComparer.Ordinal).ThenBy(r => r.Environment ?? "", StringComparer.Ordinal).ToList();
        foreach (var record in records)
        {
            var key = CliSecretRuleKinds.KeyOf(record.Name, record.Environment);
            var type = record.Type ?? CliSecretTypes.Text;
            var fields = _values.TryGetValue(key, out var sealedText) ? CliSecretTypeContent.FieldsOfSealed(type, sealedText) : null;
            if (fields == null) { skipped++; continue; }
            JsonArray? past = null;
            if (history && record.History is { Count: > 0 })
            {
                past = [];
                foreach (var h in record.History)
                {
                    var old = TryOpen(key, h);
                    var oldFields = old == null ? null : CliSecretTypeContent.FieldsOfSealed(type, old);
                    if (oldFields == null) continue;
                    var entry = new JsonObject { ["version"] = h.Version, ["fields"] = oldFields, ["createdAt"] = h.CreatedAt };
                    if (!string.IsNullOrEmpty(h.CreatedBy)) entry["createdBy"] = h.CreatedBy;
                    if (!string.IsNullOrEmpty(h.Comment)) entry["comment"] = h.Comment;
                    past.Add(entry);
                }
                if (past.Count == 0) past = null;
            }
            items.Add(new CliSecretExportItem
            {
                Name = record.Name, Environment = record.Environment, Type = type, Fields = fields,
                Description = string.IsNullOrEmpty(record.Description) ? null : record.Description, Owner = record.Owner,
                ExpiresAt = record.ExpiresAt, RotateEveryDays = record.RotateEveryDays, OnExpiry = record.OnExpiry,
                Version = record.Version, CreatedAt = record.CreatedAt, UpdatedAt = record.UpdatedAt, RotatedAt = record.RotatedAt, History = past,
            });
        }
        return (items, skipped);
    }
}
