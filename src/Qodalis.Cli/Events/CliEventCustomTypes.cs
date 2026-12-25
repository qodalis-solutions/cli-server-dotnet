using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Events;

namespace Qodalis.Cli.Events;

/// <summary>One problem of a custom type's definition: the field and what is expected of it.</summary>
public sealed record CliCustomTypeIssue(string Field, string Message);

/// <summary>A refused change of a custom type: the HTTP status, the error code (<c>invalid_type</c>, <c>type_taken</c>, <c>not_found</c>) and the issues.</summary>
public sealed class CliCustomTypeException(int status, string code, string message, IReadOnlyList<CliCustomTypeIssue>? issues = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public IReadOnlyList<CliCustomTypeIssue> Issues { get; } = issues ?? [];
}

/// <summary>
/// Custom event types (contract 3A.2): declared at runtime by an administrator, kept in the config store (provider <c>events</c>, section
/// <c>types</c>) and listed in the catalog under the source <c>custom</c>, group "Custom". Always publishable.
/// </summary>
public sealed partial class CliEventCustomTypes(CliEventCatalog catalog, Func<ICliConfigStore> store, Action<string, string>? audit = null, Func<ICliEventBus?>? bus = null)
{
    /// <summary>At most this many custom types.</summary>
    public const int MaxTypes = 200;

    private const string Provider = "events";
    private const string Section = "types";

    [GeneratedRegex("^app:[a-z][a-z0-9-]*(\\.[a-z][a-z0-9-]*)*$", RegexOptions.CultureInvariant)]
    private static partial Regex TypePattern();

    [GeneratedRegex("^[a-z][a-z0-9_.*-]*:[a-z0-9_.*-]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PermissionPattern();

    /// <summary>The declaration a definition describes, or <c>null</c> with the issues (field names are sorted).</summary>
    public static CliEventDeclaration? Validate(JsonNode? input, List<CliCustomTypeIssue> issues)
    {
        var body = input as JsonObject ?? [];
        var before = issues.Count;
        string? Text(string name) => body[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        var type = Text("type");
        if (type == null || !TypePattern().IsMatch(type) || type.Length > 100)
            issues.Add(new("type", "type is app:name, lower-case letters, digits, \"-\" and dots (app:order.paid)"));
        var description = Text("description");
        if (description == null || string.IsNullOrWhiteSpace(description) || description.Length > 300)
            issues.Add(new("description", "description is 1 to 300 characters"));
        var audience = AudienceOf(body["audience"]);
        if (audience == null) issues.Add(new("audience", "audience is internal, authenticated, or a permission such as orders:read"));

        JsonObject? schema = null;
        if (body.ContainsKey("schema") && body["schema"] is not null)
        {
            if (body["schema"] is JsonObject s && s["properties"] is JsonObject props && props.Count <= 50) schema = s;
            else issues.Add(new("schema", "schema is { type: \"object\", properties: { name: { type, description } } } with at most 50 fields"));
        }
        JsonObject? sample = null;
        if (body.ContainsKey("sample") && body["sample"] is not null)
        {
            if (body["sample"] is JsonObject o) sample = o;
            else issues.Add(new("sample", "sample is an object"));
        }
        if (issues.Count > before)
        {
            var sorted = issues.Skip(before).OrderBy(i => i.Field, StringComparer.Ordinal).ToList();
            issues.RemoveRange(before, issues.Count - before);
            issues.AddRange(sorted);
            return null;
        }
        return new CliEventDeclaration(type!, description!.Trim(), "Custom", null, schema?.DeepClone() as JsonObject, sample?.DeepClone() as JsonObject, Publishable: true, Audience: audience);
    }

    private static CliEventAudienceSpec? AudienceOf(JsonNode? value)
    {
        if (value is JsonValue v && v.TryGetValue<string>(out var text))
        {
            if (text == "internal") return CliEventAudienceSpec.Internal;
            if (text == "authenticated") return CliEventAudienceSpec.Authenticated;
            return PermissionPattern().IsMatch(text) ? CliEventAudienceSpec.WithPermission(text) : null;
        }
        if (value is JsonObject o && o.Count == 1 && o["permission"] is JsonValue p && p.TryGetValue<string>(out var permission) && permission.Length > 0)
            return CliEventAudienceSpec.WithPermission(permission);
        return null;
    }

    /// <summary>
    /// Reads the stored declarations into the catalog (the store may not be ready when the server is built). The catalog's custom types become exactly the
    /// stored ones: another copy's change (an addition, a changed audience, a deletion) takes effect here (contract 21.1).
    /// </summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        var stored = await store().ReadAsync(Provider, Section, ct);
        var declarations = new List<CliEventDeclaration>();
        foreach (var value in stored.Values.Values)
            if (Validate(value, []) is { } declaration) declarations.Add(declaration);
        catalog.ReplaceSource(CliEventCatalog.CustomSource, declarations);
    }

    /// <summary>Tells every copy (the broadcast event <c>events:types-changed</c>, internal) that the stored types changed.</summary>
    private async Task AnnounceAsync()
    {
        try
        {
            if (bus?.Invoke() is { } events) await events.PublishAsync(TypesChangedEvent);
        }
        catch
        {
            // the one-minute reload catches up
        }
    }

    /// <summary>How often a copy reads the stored types again whatever it was told.</summary>
    public static readonly TimeSpan ReloadInterval = TimeSpan.FromMinutes(1);

    /// <summary>The event every copy reloads the custom types on.</summary>
    public const string TypesChangedEvent = "events:types-changed";

    /// <summary>The custom types, sorted by type.</summary>
    public IReadOnlyList<CliEventCatalogEntry> List() => [.. catalog.All().Where(e => e.Custom)];

    /// <summary>Declares a custom type.</summary>
    public async Task<CliEventCatalogEntry> CreateAsync(JsonNode? input, string actor, CancellationToken ct = default)
    {
        var issues = new List<CliCustomTypeIssue>();
        var declaration = Validate(input, issues) ?? throw new CliCustomTypeException(400, "invalid_type", "invalid event type", issues);
        if (catalog.Find(declaration.Type) != null) throw new CliCustomTypeException(409, "type_taken", $"{declaration.Type} is already declared");
        if (List().Count >= MaxTypes)
            throw new CliCustomTypeException(400, "invalid_type", $"at most {MaxTypes} custom types", [new("type", $"at most {MaxTypes} custom types")]);
        await store().WriteAsync(Provider, Section, new Dictionary<string, JsonNode?> { [declaration.Type] = Stored(declaration) }, null, ct);
        catalog.Add(CliEventCatalog.CustomSource, [declaration]);
        audit?.Invoke("events.type.created", $"{actor}: {declaration.Type}");
        await AnnounceAsync();
        return catalog.Find(declaration.Type)!;
    }

    /// <summary>Changes a custom type.</summary>
    public async Task<CliEventCatalogEntry> UpdateAsync(string type, JsonNode? input, string actor, CancellationToken ct = default)
    {
        if (catalog.Find(type) is not { Custom: true }) throw new CliCustomTypeException(404, "not_found", $"{type} is not a custom type");
        var body = input is JsonObject o ? (JsonObject)o.DeepClone() : [];
        body["type"] = type;
        var issues = new List<CliCustomTypeIssue>();
        var declaration = Validate(body, issues) ?? throw new CliCustomTypeException(400, "invalid_type", "invalid event type", issues);
        await store().WriteAsync(Provider, Section, new Dictionary<string, JsonNode?> { [type] = Stored(declaration) }, null, ct);
        catalog.RemoveType(type);
        catalog.Add(CliEventCatalog.CustomSource, [declaration]);
        audit?.Invoke("events.type.updated", $"{actor}: {type}");
        await AnnounceAsync();
        return catalog.Find(type)!;
    }

    /// <summary>Deletes a custom type.</summary>
    public async Task RemoveAsync(string type, string actor, CancellationToken ct = default)
    {
        if (catalog.Find(type) is not { Custom: true }) throw new CliCustomTypeException(404, "not_found", $"{type} is not a custom type");
        await store().WriteAsync(Provider, Section, new Dictionary<string, JsonNode?> { [type] = null }, null, ct);
        catalog.RemoveType(type);
        audit?.Invoke("events.type.deleted", $"{actor}: {type}");
        await AnnounceAsync();
    }

    private static JsonNode Stored(CliEventDeclaration d)
    {
        var json = new JsonObject
        {
            ["type"] = d.Type, ["description"] = d.Description,
            ["audience"] = d.Audience!.Kind == CliEventAudienceKind.Rule ? d.Audience.Permission : d.Audience.Kind == CliEventAudienceKind.Internal ? "internal" : "authenticated",
        };
        if (d.Schema != null) json["schema"] = d.Schema.DeepClone();
        if (d.Sample != null) json["sample"] = d.Sample.DeepClone();
        return json;
    }
}
