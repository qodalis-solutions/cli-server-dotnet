using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Abstractions.Events;

/// <summary>A problem found in an event's data against its declared schema.</summary>
public sealed record CliEventDataIssue(string Field, string Message);

/// <summary>
/// The rules of contract section 3A.1, shared by the bus, the sockets, the history and the automation checks: who may receive an
/// event, which fields leave the server, whether a type may start automation and what a flow or job needs for it.
/// </summary>
public static class CliEventPolicy
{
    /// <summary>Most events one chain may carry before the bus drops the next.</summary>
    public const int MaxHops = 16;

    /// <summary>Data on the wire is at most this many bytes of JSON; a larger one is sent as <c>{ "truncated": true }</c>.</summary>
    public const int MaxWireDataBytes = 16 * 1024;

    /// <summary>JSON as the wire carries it (no escaping of non-ASCII or HTML characters, like <c>JSON.stringify</c>).</summary>
    /// <summary>Limits the bus checks before a transport sees an event (contract 21.3).</summary>
    public const int MaxTypeChars = 200, MaxIdChars = 64, MaxSourceChars = 100, MaxDataBytes = 256 * 1024;

    /// <summary>Why an event is beyond the limits (null when it is within them). The bus refuses such an event; the route and the command answer 400 <c>invalid_event</c>.</summary>
    public static string? LimitProblem(string type, JsonObject? data, string? id = null, string? source = null)
    {
        if (type.Length > MaxTypeChars) return $"the event type is longer than {MaxTypeChars} characters";
        // A type is printed in terminals and tables: no control characters (contract 30)
        foreach (var c in type)
            if (c <= '\u001f' || (c >= '\u007f' && c <= '\u009f')) return "the event type contains control characters";
        if (id != null && id.Length > MaxIdChars) return $"the event id is longer than {MaxIdChars} characters";
        if (source != null && source.Length > MaxSourceChars) return $"the event source is longer than {MaxSourceChars} characters";
        try
        {
            if (Encoding.UTF8.GetByteCount((data ?? []).ToJsonString(WireJson)) > MaxDataBytes) return $"the event data is larger than {MaxDataBytes / 1024} KB";
        }
        catch (Exception)
        {
            return "the event data cannot be written as JSON";
        }
        return null;
    }

    public static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A schema naming these top-level fields (the ones of the data that leave the server).</summary>
    /// <summary>The JSON Schema type of the field names the server's events share; any other field is a <c>string</c> unless written <c>name:type</c>.</summary>
    private static readonly Dictionary<string, string> KnownFieldTypes = new(StringComparer.Ordinal)
    {
        ["durationMs"] = "number", ["delayMs"] = "number", ["duration"] = "number", ["count"] = "number", ["attempt"] = "number", ["maxRetries"] = "number",
        ["version"] = "number", ["revision"] = "number", ["unreadCount"] = "number", ["progress"] = "number",
        ["success"] = "boolean", ["requiresRestart"] = "boolean", ["startup"] = "boolean",
        ["keys"] = "array", ["pending"] = "array", ["actors"] = "array", ["tags"] = "array", ["prefixes"] = "array",
        ["item"] = "object", ["properties"] = "object", ["metadata"] = "object", ["data"] = "object", ["result"] = "object", ["detail"] = "object",
    };

    /// <summary>A schema naming the top-level fields of an event's data, each with its JSON Schema type: <c>"name"</c> (a known name keeps its type, else <c>string</c>) or <c>"name:type"</c>.</summary>
    public static JsonObject Fields(params string[] names)
    {
        var properties = new JsonObject();
        foreach (var entry in names)
        {
            var colon = entry.IndexOf(':');
            var name = colon < 0 ? entry : entry[..colon];
            properties[name] = new JsonObject { ["type"] = colon >= 0 ? entry[(colon + 1)..] : KnownFieldTypes.GetValueOrDefault(name, "string") };
        }
        return new JsonObject { ["type"] = "object", ["properties"] = properties };
    }

    public static IReadOnlyList<string> SchemaProperties(JsonObject? schema) =>
        schema?["properties"] is JsonObject properties ? [.. properties.Select(p => p.Key)] : [];

    /// <summary>A schema naming the top-level keys of a sample (what a declaration without a schema gets).</summary>
    /// <summary><paramref name="schema"/> with a <c>type</c> on every property that has none, taken from the same field of the sample (a field the sample lacks stays untyped).</summary>
    public static JsonObject TypedSchema(JsonObject schema, JsonObject? sample)
    {
        if (schema["properties"] is not JsonObject properties || sample == null) return schema;
        var copy = (JsonObject)schema.DeepClone();
        foreach (var (key, def) in (JsonObject)copy["properties"]!)
            if (def is JsonObject o && o["type"] == null && sample[key] is { } value || def is JsonObject { } o2 && o2["type"] == null && sample.ContainsKey(key))
                ((JsonObject)def!)["type"] = JsonTypeOf(sample[key]);
        return copy;
    }

    private static string JsonTypeOf(JsonNode? value) => value switch
    {
        JsonArray => "array",
        JsonObject => "object",
        null => "null",
        JsonValue v when v.TryGetValue<bool>(out _) => "boolean",
        JsonValue v when v.TryGetValue<string>(out _) => "string",
        _ => "number",
    };

    public static JsonObject SchemaFromSample(JsonObject? sample)
    {
        var properties = new JsonObject();
        foreach (var (key, value) in sample ?? [])
        {
            var type = value switch
            {
                JsonArray => "array",
                JsonObject => "object",
                null => "null",
                JsonValue v when v.TryGetValue<bool>(out _) => "boolean",
                JsonValue v when v.TryGetValue<string>(out _) => "string",
                _ => "number",
            };
            properties[key] = new JsonObject { ["type"] = type };
        }
        return new JsonObject { ["type"] = "object", ["properties"] = properties };
    }

    /// <summary>
    /// The data that may leave the server (sockets, history for people without <c>events:admin</c>): only the top-level properties the
    /// schema names; over 16 KB the result is <c>{ "truncated": true }</c>. Without a schema nothing leaves.
    /// </summary>
    public static JsonObject LimitWireData(JsonObject? schema, JsonObject data)
    {
        var allowed = SchemaProperties(schema).ToHashSet(StringComparer.Ordinal);
        var kept = new JsonObject();
        foreach (var (key, value) in data)
            if (allowed.Contains(key)) kept[key] = value?.DeepClone();
        return Encoding.UTF8.GetByteCount(kept.ToJsonString(WireJson)) > MaxWireDataBytes ? new JsonObject { ["truncated"] = true } : kept;
    }

    /// <summary>The audience of a declaration: <c>Audience</c>, else the old <c>Permission</c>, else internal (<c>Deprecated</c> for the last two).</summary>
    public static (CliEventAudienceSpec Audience, bool Deprecated) Normalize(CliEventDeclaration declaration)
    {
        if (declaration.Audience != null) return (declaration.Audience, false);
        if (!string.IsNullOrEmpty(declaration.Permission)) return (CliEventAudienceSpec.WithPermission(declaration.Permission), true);
        return (CliEventAudienceSpec.Internal, true);
    }

    /// <summary>The audience a bus puts on an event: from the declaration, narrowed by the publisher's audience (which can never widen it).</summary>
    public static CliEventAudience Resolve(CliEventAudienceSpec? spec, CliEventAudience? published)
    {
        if (spec == null || spec.Kind == CliEventAudienceKind.Internal) return new CliEventAudience(Internal: true);
        // A narrowing that is present but empty (an empty id, an empty list) narrows to nobody; it never widens
        var narrows = published != null && (published.UserId != null || published.UserIds != null);
        var named = published?.AllUserIds().Where(id => id.Length > 0).ToList() ?? [];
        var rule = spec.Kind == CliEventAudienceKind.Rule;
        // For { user: true } the publisher's users say who receives it; otherwise they narrow what the declaration allows
        var narrowUsers = rule && spec.User ? [] : named;
        var narrowsUsers = narrows && !(rule && spec.User);
        // A permission the declaration already requires narrows nothing
        var narrowPermission = !string.IsNullOrEmpty(published?.Permission) && !(rule && spec.Permission == published!.Permission) ? published!.Permission : null;
        var narrow = narrowsUsers || narrowPermission != null ? new CliEventNarrowing(narrowsUsers ? narrowUsers : null, narrowPermission) : null;
        if (spec.Kind == CliEventAudienceKind.Authenticated) return new CliEventAudience(Authenticated: true, Narrow: narrow);
        var users = spec.User ? named : [];
        // { user: true } without a user (and no permission) admits nobody
        if (spec.Permission == null && users.Count == 0) return new CliEventAudience(Internal: true);
        return new CliEventAudience(
            Permission: spec.Permission,
            UserId: users.Count == 1 ? users[0] : null,
            UserIds: users.Count > 1 ? users : null,
            Narrow: narrow);
    }

    /// <summary>
    /// Whether a principal may receive an event with this audience. <paramref name="signInRequired"/> is false on a server without any auth
    /// provider (a development server: the connection is the local administrator and receives everything that is not internal).
    /// </summary>
    /// <summary>
    /// The audience a copy that <em>delivers</em> an event applies (contract 21.1): from its own catalog's declaration, with only what travelled with the
    /// event, the publisher's narrowing (and, for <c>{ user: true }</c>, the user it named). So a type changed or deleted here takes effect here.
    /// </summary>
    public static CliEventAudience ResolveCarried(CliEventAudienceSpec? spec, CliEventAudience carried)
    {
        IReadOnlyList<string>? users = spec is { User: true } ? [.. carried.AllUserIds()] : carried.Narrow?.UserIds;
        return Resolve(spec, new CliEventAudience(Permission: carried.Narrow?.Permission, UserIds: users));
    }

    public static bool Allows(CliEventAudience audience, CliPrincipal? principal, bool signInRequired = true)
    {
        if (audience.Internal) return false;
        if (!signInRequired && principal == null) return true;
        if (principal == null) return false;
        var narrow = audience.Narrow;
        // Narrowed by the publisher: the person must also be one of those users or hold that permission
        if (narrow != null && !((narrow.UserIds?.Contains(principal.UserId) ?? false) || (narrow.Permission != null && principal.Can(narrow.Permission)))) return false;
        if (audience.Authenticated) return true;
        if (audience.AllUserIds().Contains(principal.UserId)) return true;
        return audience.Permission != null && principal.Can(audience.Permission);
    }

    /// <summary>Whether the type may start or resume automation (flows triggers, <c>wait_for_event</c>, <c>on_event</c> jobs).</summary>
    public static bool Triggers(CliEventCatalogEntry? declaration) => declaration == null || declaration.Triggers;

    /// <summary>
    /// The permission a flow or job needs to be triggered by this type (<c>Ok</c>, with <c>Permission</c> when one is needed), or why it never
    /// may be: <c>authenticated</c> and undeclared types are free, a permission audience needs that permission, an internal declared type
    /// needs <c>events:admin</c>, and an audience of only a user never triggers.
    /// </summary>
    public static (bool Ok, string? Permission, string? Reason) TriggerRequirement(CliEventCatalogEntry? declaration)
    {
        if (declaration == null) return (true, null, null);
        var a = declaration.Audience;
        if (a.Kind == CliEventAudienceKind.Authenticated) return (true, null, null);
        if (a.Kind == CliEventAudienceKind.Internal) return (true, "events:admin", null);
        if (a.Permission != null) return (true, a.Permission, null);
        return (false, null, "its audience is a single user");
    }

    /// <summary>Why a type may not start or resume a flow or job whose permissions are <paramref name="holds"/>, or null when it may.</summary>
    public static (string Code, string Message)? CheckTrigger(CliEventCatalogEntry? declaration, Func<string, bool> holds)
    {
        if (declaration == null) return null;
        if (!Triggers(declaration)) return ("event_not_triggerable", $"{declaration.Type} never starts or resumes automation");
        var need = TriggerRequirement(declaration);
        if (!need.Ok) return ("event_not_triggerable", $"{declaration.Type} never starts or resumes automation: {need.Reason}");
        if (need.Permission != null && !holds(need.Permission))
            return ("event_permission", $"{declaration.Type} carries data only {need.Permission} may read: add {need.Permission} to the permissions");
        return null;
    }

    /// <summary>
    /// Checks <paramref name="data"/> against the top-level properties of a declared schema: each named property that is present has the
    /// declared <c>type</c> and every name in <c>required</c> is present. A schema without properties checks nothing.
    /// </summary>
    public static IReadOnlyList<CliEventDataIssue> ValidateData(JsonObject? schema, JsonObject data)
    {
        var issues = new List<CliEventDataIssue>();
        if (schema?["properties"] is JsonObject properties)
        {
            foreach (var (name, spec) in properties)
            {
                var value = data[name];
                if (value == null) continue;
                var type = spec is JsonObject o && o["type"] is JsonValue t && t.TryGetValue<string>(out var text) ? text : null;
                if (type == null) continue;
                var ok = type switch
                {
                    "string" => value is JsonValue s && s.TryGetValue<string>(out _),
                    "number" => value is JsonValue n && IsNumber(n),
                    "integer" => value is JsonValue i && IsNumber(i) && i.GetValue<JsonElement>() is { } e && (e.TryGetInt64(out _) || e.GetDouble() == Math.Floor(e.GetDouble())),
                    "boolean" => value is JsonValue b && b.TryGetValue<bool>(out _),
                    "array" => value is JsonArray,
                    "object" => value is JsonObject,
                    _ => true,
                };
                if (!ok) issues.Add(new CliEventDataIssue(name, $"{name} must be {(type is "array" or "object" or "integer" ? "an" : "a")} {type}"));
            }
        }
        if (schema?["required"] is JsonArray required)
            foreach (var r in required)
                if (r is JsonValue rv && rv.TryGetValue<string>(out var name) && data[name] == null) issues.Add(new CliEventDataIssue(name, $"{name} is required"));
        return issues;
    }

    private static bool IsNumber(JsonValue value) => value.GetValueKind() == JsonValueKind.Number;
}
