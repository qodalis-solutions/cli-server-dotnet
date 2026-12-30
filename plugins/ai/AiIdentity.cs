using System.Text.Json.Nodes;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>
/// The person a turn runs as: the context the conversation stores (<c>userId</c>, <c>userName</c>, <c>permissions</c>, <c>groups?</c>, <c>sessionId?</c>, <c>tokenId?</c>, <c>serverAccess?</c>; the same JSON the Node
/// server stores, so each reads the other's conversations). <see cref="Open"/>: the caller of a turn on a server that protects nothing: no person is behind it, the tools are called with no caller.
/// </summary>
public sealed class AiCaller
{
    public required string UserId { get; init; }
    public required string UserName { get; init; }
    public IReadOnlyList<string> Permissions { get; init; } = [];
    public IReadOnlyList<string>? Groups { get; init; }
    public string? SessionId { get; init; }
    public string? TokenId { get; init; }
    public bool? ServerAccess { get; init; }
    public bool Open { get; init; }

    /// <summary>The caller as the tool service takes it; null on a server that protects nothing (every check applies its anonymous rule).</summary>
    public QdPrincipal? ToPrincipal() => Open ? null : new QdPrincipal(UserId, UserName, Permissions, SessionId, TokenId);

    public AiCaller AsOpen() => new() { UserId = UserId, UserName = UserName, Permissions = Permissions, Groups = Groups, SessionId = SessionId, TokenId = TokenId, ServerAccess = ServerAccess, Open = true };

    public static AiCaller From(QdPrincipal p) => new() { UserId = p.UserId, UserName = p.UserName, Permissions = [.. p.Permissions], SessionId = p.SessionId, TokenId = p.TokenId };

    public JsonObject ToContext()
    {
        var o = new JsonObject { ["userId"] = UserId, ["userName"] = UserName, ["permissions"] = new JsonArray([.. Permissions.Select(p => (JsonNode?)p)]) };
        if (Groups is not null) o["groups"] = new JsonArray([.. Groups.Select(g => (JsonNode?)g)]);
        if (SessionId is not null) o["sessionId"] = SessionId;
        if (TokenId is not null) o["tokenId"] = TokenId;
        if (ServerAccess is not null) o["serverAccess"] = ServerAccess;
        return o;
    }

    public static AiCaller FromContext(JsonObject o)
    {
        static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        static List<string> L(JsonNode? n) => n is JsonArray a ? [.. a.Select(S).OfType<string>()] : [];
        return new AiCaller
        {
            UserId = S(o["userId"]) ?? "", UserName = S(o["userName"]) ?? "", Permissions = L(o["permissions"]), Groups = o["groups"] is JsonArray ? L(o["groups"]) : null,
            SessionId = S(o["sessionId"]), TokenId = S(o["tokenId"]), ServerAccess = o["serverAccess"] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null,
        };
    }
}

/// <summary>Who a turn runs as (spec section 4.3): what the conversation stores of the person's last request, and the person as they are now.</summary>
public class AiIdentity(Func<AiCaller> anonymous, Func<DateTimeOffset> now)
{
    protected readonly Func<DateTimeOffset> Now = now;
    protected readonly Func<AiCaller> Anonymous = anonymous;

    /// <summary>The identity to store for a request: its context, or the anonymous administrator's on a server without an auth provider.</summary>
    public virtual JsonObject Capture(AiCaller? caller) => new() { ["context"] = (caller ?? Anonymous()).ToContext(), ["at"] = AiBudget.Iso(Now()) };

    /// <summary>True when <paramref name="value"/> (a conversation's <c>auth</c>) is a stored identity.</summary>
    public static bool IsStored(JsonNode? value) => value is JsonObject o && o["at"] is JsonValue at && at.TryGetValue<string>(out _) && o["context"] is JsonObject;

    /// <summary>The person as they are now, or null when the identity ended (the turn then stops with <c>identity_ended</c>). Nothing here is a request.</summary>
    public virtual Task<AiCaller?> CurrentAsync(JsonObject stored) => Task.FromResult<AiCaller?>(AiCaller.FromContext((JsonObject)stored["context"]!));
}
