using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Qodalis.Server.Abstractions.Events;

/// <summary>What a declared event type may reach outside the server's own code (contract 3A.1).</summary>
public enum QdEventAudienceKind
{
    /// <summary>Nobody: in-process subscribers and groups only.</summary>
    Internal,

    /// <summary>Every signed-in user.</summary>
    Authenticated,

    /// <summary>Holders of <see cref="QdEventAudienceSpec.Permission"/> and/or the user the publisher names.</summary>
    Rule,
}

/// <summary>
/// Who may receive a declared event type: <c>internal</c>, <c>authenticated</c>, <c>{ permission }</c>, <c>{ user: true }</c> or
/// <c>{ permission, user: true }</c>. The declaration is the outer limit; the audience of a publish can only narrow it.
/// </summary>
[JsonConverter(typeof(QdEventAudienceSpecJsonConverter))]
public sealed record QdEventAudienceSpec
{
    private QdEventAudienceSpec(QdEventAudienceKind kind, string? permission, bool user)
    {
        Kind = kind;
        Permission = permission;
        User = user;
    }

    public QdEventAudienceKind Kind { get; }

    /// <summary>The permission whose holders receive the event.</summary>
    public string? Permission { get; }

    /// <summary>Whether the user the publisher names receives it.</summary>
    public bool User { get; }

    public static QdEventAudienceSpec Internal { get; } = new(QdEventAudienceKind.Internal, null, false);

    public static QdEventAudienceSpec Authenticated { get; } = new(QdEventAudienceKind.Authenticated, null, false);

    /// <summary>Holders of <paramref name="permission"/>.</summary>
    public static QdEventAudienceSpec WithPermission(string permission) =>
        string.IsNullOrWhiteSpace(permission) ? throw new ArgumentException("a permission is required", nameof(permission)) : new(QdEventAudienceKind.Rule, permission, false);

    /// <summary>Only the user the publisher names (<c>audience.UserId</c>); nobody without one.</summary>
    public static QdEventAudienceSpec UserOnly { get; } = new(QdEventAudienceKind.Rule, null, true);

    /// <summary>The user the publisher names, or a holder of <paramref name="permission"/>.</summary>
    public static QdEventAudienceSpec PermissionOrUser(string permission) =>
        string.IsNullOrWhiteSpace(permission) ? throw new ArgumentException("a permission is required", nameof(permission)) : new(QdEventAudienceKind.Rule, permission, true);

    /// <summary>The spec as JSON: <c>"internal"</c>, <c>"authenticated"</c> or <c>{ permission?, user? }</c>.</summary>
    public JsonNode ToJson()
    {
        if (Kind == QdEventAudienceKind.Internal) return JsonValue.Create("internal");
        if (Kind == QdEventAudienceKind.Authenticated) return JsonValue.Create("authenticated");
        var json = new JsonObject();
        if (Permission != null) json["permission"] = Permission;
        if (User) json["user"] = true;
        return json;
    }

    /// <summary>A well-formed spec from JSON, or null.</summary>
    public static QdEventAudienceSpec? FromJson(JsonNode? node)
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
        return new(QdEventAudienceKind.Rule, permission, user);
    }
}

internal sealed class QdEventAudienceSpecJsonConverter : JsonConverter<QdEventAudienceSpec>
{
    public override QdEventAudienceSpec? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        QdEventAudienceSpec.FromJson(JsonNode.Parse(ref reader));

    public override void Write(Utf8JsonWriter writer, QdEventAudienceSpec value, JsonSerializerOptions options) =>
        value.ToJson().WriteTo(writer);
}
