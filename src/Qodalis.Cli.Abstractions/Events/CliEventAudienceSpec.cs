using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Qodalis.Cli.Abstractions.Events;

/// <summary>What a declared event type may reach outside the server's own code (contract 3A.1).</summary>
public enum CliEventAudienceKind
{
    /// <summary>Nobody: in-process subscribers and groups only.</summary>
    Internal,

    /// <summary>Every signed-in user.</summary>
    Authenticated,

    /// <summary>Holders of <see cref="CliEventAudienceSpec.Permission"/> and/or the user the publisher names.</summary>
    Rule,
}

/// <summary>
/// Who may receive a declared event type: <c>internal</c>, <c>authenticated</c>, <c>{ permission }</c>, <c>{ user: true }</c> or
/// <c>{ permission, user: true }</c>. The declaration is the outer limit; the audience of a publish can only narrow it.
/// </summary>
[JsonConverter(typeof(CliEventAudienceSpecJsonConverter))]
public sealed record CliEventAudienceSpec
{
    private CliEventAudienceSpec(CliEventAudienceKind kind, string? permission, bool user)
    {
        Kind = kind;
        Permission = permission;
        User = user;
    }

    public CliEventAudienceKind Kind { get; }

    /// <summary>The permission whose holders receive the event.</summary>
    public string? Permission { get; }

    /// <summary>Whether the user the publisher names receives it.</summary>
    public bool User { get; }

    public static CliEventAudienceSpec Internal { get; } = new(CliEventAudienceKind.Internal, null, false);

    public static CliEventAudienceSpec Authenticated { get; } = new(CliEventAudienceKind.Authenticated, null, false);

    /// <summary>Holders of <paramref name="permission"/>.</summary>
    public static CliEventAudienceSpec WithPermission(string permission) =>
        string.IsNullOrWhiteSpace(permission) ? throw new ArgumentException("a permission is required", nameof(permission)) : new(CliEventAudienceKind.Rule, permission, false);

    /// <summary>Only the user the publisher names (<c>audience.UserId</c>); nobody without one.</summary>
    public static CliEventAudienceSpec UserOnly { get; } = new(CliEventAudienceKind.Rule, null, true);

    /// <summary>The user the publisher names, or a holder of <paramref name="permission"/>.</summary>
    public static CliEventAudienceSpec PermissionOrUser(string permission) =>
        string.IsNullOrWhiteSpace(permission) ? throw new ArgumentException("a permission is required", nameof(permission)) : new(CliEventAudienceKind.Rule, permission, true);

    /// <summary>The spec as JSON: <c>"internal"</c>, <c>"authenticated"</c> or <c>{ permission?, user? }</c>.</summary>
    public JsonNode ToJson()
    {
        if (Kind == CliEventAudienceKind.Internal) return JsonValue.Create("internal");
        if (Kind == CliEventAudienceKind.Authenticated) return JsonValue.Create("authenticated");
        var json = new JsonObject();
        if (Permission != null) json["permission"] = Permission;
        if (User) json["user"] = true;
        return json;
    }

    /// <summary>A well-formed spec from JSON, or null.</summary>
    public static CliEventAudienceSpec? FromJson(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<string>(out var text))
            return text switch { "internal" => Internal, "authenticated" => Authenticated, _ => null };
        if (node is not JsonObject obj) return null;
        if (obj.Any(p => p.Key is not ("permission" or "user"))) return null;
        string? permission = null;
        if (obj["permission"] != null)
        {
            if (obj["permission"] is not JsonValue pv || !pv.TryGetValue<string>(out permission) || permission.Length == 0) return null;
        }
        var user = false;
        if (obj["user"] != null)
        {
            if (obj["user"] is not JsonValue uv || !uv.TryGetValue<bool>(out user)) return null;
        }
        if (permission == null && !user) return null;
        return new(CliEventAudienceKind.Rule, permission, user);
    }
}

internal sealed class CliEventAudienceSpecJsonConverter : JsonConverter<CliEventAudienceSpec>
{
    public override CliEventAudienceSpec? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        CliEventAudienceSpec.FromJson(JsonNode.Parse(ref reader));

    public override void Write(Utf8JsonWriter writer, CliEventAudienceSpec value, JsonSerializerOptions options) =>
        value.ToJson().WriteTo(writer);
}
