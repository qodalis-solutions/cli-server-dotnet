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

    /// <summary>The caller of a request on a server that protects nothing: the anonymous administrator, with no person behind it.</summary>
    public static AiCaller AnonymousAdministrator() => new() { UserId = "anonymous", UserName = "Anonymous administrator", Permissions = ["*"], Open = true };

    /// <summary>Server access held whatever the permissions say (a member of the group <c>admin</c>): what the tools and the shell check beside the permission.</summary>
    public bool ServerAccessGranted { get; init; }

    /// <summary>The caller as the tool service takes it; null on a server that protects nothing (every check applies its anonymous rule).</summary>
    public QdPrincipal? ToPrincipal() => Open ? null : new QdPrincipal(UserId, UserName, Permissions, SessionId, TokenId) { ServerAccessGranted = ServerAccessGranted, Groups = Groups };

    public AiCaller AsOpen() => new() { UserId = UserId, UserName = UserName, Permissions = Permissions, Groups = Groups, SessionId = SessionId, TokenId = TokenId, ServerAccess = ServerAccess, ServerAccessGranted = ServerAccessGranted, Open = true };

    public static AiCaller From(QdPrincipal p) => new()
    {
        UserId = p.UserId, UserName = p.UserName, Permissions = [.. p.Permissions], Groups = p.Groups is null ? null : [.. p.Groups], SessionId = p.SessionId, TokenId = p.TokenId, ServerAccessGranted = p.ServerAccessGranted,
    };

    public JsonObject ToContext()
    {
        var o = new JsonObject { ["userId"] = UserId, ["userName"] = UserName, ["permissions"] = new JsonArray([.. Permissions.Select(p => (JsonNode?)p)]) };
        if (Groups is not null) o["groups"] = new JsonArray([.. Groups.Select(g => (JsonNode?)g)]);
        if (SessionId is not null) o["sessionId"] = SessionId;
        if (TokenId is not null) o["tokenId"] = TokenId;
        if (ServerAccess is not null) o["serverAccess"] = ServerAccess;
        if (ServerAccessGranted) o["serverAccessGranted"] = true;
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
            ServerAccessGranted = o["serverAccessGranted"] is JsonValue g && g.TryGetValue<bool>(out var granted) && granted,
        };
    }
}

/// <summary>
/// Who a turn runs as (spec section 4.3): what the conversation stores of the person's last request, and the person as they are now. A turn outlives the request that started it, so every model call and tool call asks
/// <see cref="CurrentAsync"/>: the permissions of today, or nothing when the identity ended (the session, the token or the access is gone).
/// </summary>
public class AiIdentity(Func<AiCaller> anonymous, Func<DateTimeOffset> now, Func<IQdAuthBridge?>? bridge = null, Func<bool>? protectServer = null)
{
    /// <summary>How long the stored context of an identity that cannot be revalidated without a request is used after the person's last request.</summary>
    public static readonly TimeSpan Unrevalidated = TimeSpan.FromMinutes(15);

    protected Func<DateTimeOffset> Now { get; } = now;

    /// <summary>The identity to store for a request: its context, or the anonymous administrator's on a server without an auth provider.</summary>
    public virtual JsonObject Capture(AiCaller? caller) => new() { ["context"] = (caller ?? anonymous()).ToContext(), ["at"] = AiBudget.Iso(Now()) };

    /// <summary>True when <paramref name="value"/> (a conversation's <c>auth</c>) is a stored identity.</summary>
    public static bool IsStored(JsonNode? value) => value is JsonObject o && o["at"] is JsonValue at && at.TryGetValue<string>(out _) && o["context"] is JsonObject;

    /// <summary>The person as they are now, or null when the identity ended (the turn then stops with <c>identity_ended</c>). Nothing here is a request.</summary>
    public virtual async Task<AiCaller?> CurrentAsync(JsonObject stored)
    {
        var context = AiCaller.FromContext((JsonObject)stored["context"]!);
        var auth = bridge?.Invoke();
        var protect = protectServer?.Invoke() ?? auth is not null;
        var real = context.SessionId is not null || context.TokenId is not null;
        // No auth provider, or one that protects nothing: open to whoever reaches the server, nothing is checked and no person is behind the turn, so it does not end.
        // A context with a session or a token is a real person even there: asked again
        if (!protect && !real) return context.AsOpen();
        if (auth is null) return context;
        // A host adapter's identity (no session, no token) cannot be asked again without its request
        if (!real) return Now() - ParseAt(stored) <= Unrevalidated ? context : null;
        var fresh = await auth.RevalidateAsync(new QdPrincipal(context.UserId, context.UserName, context.Permissions, context.SessionId, context.TokenId), false);
        // An account the server turns away is not a person it serves any more, whatever else its permissions allow
        if (fresh is null || (auth.ServerAccessPermission is { } access && !QdServerAccess.Holds(fresh, access))) return null;
        return AiCaller.From(fresh);
    }

    private static DateTimeOffset ParseAt(JsonObject stored) =>
        DateTimeOffset.TryParse(stored["at"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MinValue;
}
