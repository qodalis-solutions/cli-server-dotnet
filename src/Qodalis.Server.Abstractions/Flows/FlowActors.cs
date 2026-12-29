using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Qodalis.Server.Security;

namespace Qodalis.Server.Abstractions.Flows;

/// <summary>
/// Who may act (flows contract section 7c): <see cref="Users"/> (ids or names), <see cref="Groups"/> (the roles of the users plugin) and <see cref="Permission"/> (anyone who
/// holds it), in any combination. Used for the actors of a task and the runners of a flow.
/// </summary>
public sealed record FlowActors
{
    [JsonPropertyName("users")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Users { get; init; }

    [JsonPropertyName("groups")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Groups { get; init; }

    [JsonPropertyName("permission")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Permission { get; init; }

    /// <summary>True when the actors name nobody at all.</summary>
    [JsonIgnore]
    public bool IsEmpty => Users is not { Count: > 0 } && Groups is not { Count: > 0 } && string.IsNullOrEmpty(Permission);

    /// <summary>The actors of a JSON object (members that are not lists of text or text are ignored); null for anything but an object.</summary>
    public static FlowActors? FromJson(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        static List<string>? List(JsonNode? n) => n is JsonArray a ? [.. a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : null;
        var users = List(o["users"]);
        var groups = List(o["groups"]);
        return new FlowActors
        {
            Users = users is { Count: > 0 } ? users : null,
            Groups = groups is { Count: > 0 } ? groups : null,
            Permission = o["permission"] is JsonValue p && p.TryGetValue<string>(out var permission) && permission != "" ? permission : null,
        };
    }

    /// <summary>The actors as the JSON object the definition holds (members left out when empty).</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        if (Users is { Count: > 0 }) o["users"] = new JsonArray([.. Users.Select(u => (JsonNode?)JsonValue.Create(u))]);
        if (Groups is { Count: > 0 }) o["groups"] = new JsonArray([.. Groups.Select(g => (JsonNode?)JsonValue.Create(g))]);
        if (!string.IsNullOrEmpty(Permission)) o["permission"] = Permission;
        return o;
    }
}

/// <summary>Who is asking: the account, the groups it is in (the users plugin knows them) and the permissions it holds.</summary>
public sealed record FlowActorCandidate(string? UserId, string? UserName, IReadOnlyList<string>? Groups, IReadOnlyList<string>? Permissions);

/// <summary>A problem of an actors value.</summary>
public sealed record FlowActorIssue(string Code, string Field, string Message);

/// <summary>One index key of an actor: <c>user</c>, <c>group</c> or <c>permission</c> and its (lower-cased, for the first two) value.</summary>
public readonly record struct FlowActorKey(string Kind, string Value);

/// <summary>The rules of <see cref="FlowActors"/>: matching, index keys and validation. Dependency-free; the permission matcher is the server's.</summary>
public static class FlowActorRules
{
    private static readonly Regex PermissionPattern = new(@"^[A-Za-z0-9_.:*-]{1,100}\z", RegexOptions.CultureInvariant);

    private static string Lower(string text) => text.Trim().ToLowerInvariant();

    /// <summary>Does the candidate match the actors? Users and groups compare without case; an empty actor list matches nobody.</summary>
    public static bool Match(FlowActors? actors, FlowActorCandidate who)
    {
        if (actors == null) return false;
        var names = new[] { who.UserId, who.UserName }.Where(n => !string.IsNullOrEmpty(n)).Select(n => Lower(n!)).ToList();
        if (actors.Users?.Any(u => names.Contains(Lower(u))) == true) return true;
        var groups = (who.Groups ?? []).Select(Lower).ToList();
        if (actors.Groups?.Any(g => groups.Contains(Lower(g))) == true) return true;
        return !string.IsNullOrEmpty(actors.Permission) && QdPermissionMatcher.HasPermission(who.Permissions, actors.Permission);
    }

    /// <summary>The keys the actors are indexed by (<c>user</c>, <c>group</c>, <c>permission</c> and the lower-cased value), once each.</summary>
    public static IReadOnlyList<FlowActorKey> Keys(FlowActors actors)
    {
        var keys = new List<FlowActorKey>();
        foreach (var u in actors.Users ?? []) keys.Add(new("user", Lower(u)));
        foreach (var g in actors.Groups ?? []) keys.Add(new("group", Lower(g)));
        if (!string.IsNullOrEmpty(actors.Permission)) keys.Add(new("permission", actors.Permission.Trim()));
        return [.. keys.Distinct()];
    }

    private static bool IsText(JsonNode? n, out string text)
    {
        text = "";
        if (n is JsonValue v && v.TryGetValue<string>(out var s))
        {
            text = s;
            return true;
        }
        return false;
    }

    /// <summary>The problems of an actors value (templates are texts here: they are checked once rendered). A value that is not there is not checked: call it only when the member is present (null is then wrong).</summary>
    public static List<FlowActorIssue> Validate(JsonNode? actors, string field = "actors")
    {
        var output = new List<FlowActorIssue>();
        FlowActorIssue Issue(string at, string message) => new("invalid_field", at, message);
        if (actors is not JsonObject a)
        {
            output.Add(Issue(field, $"{field} must be an object {{ users, groups, permission }}"));
            return output;
        }
        foreach (var (key, _) in a)
            if (key is not ("users" or "groups" or "permission")) output.Add(Issue($"{field}.{key}", $"{key} is not part of actors (users, groups, permission)"));
        foreach (var key in new[] { "users", "groups" })
        {
            if (a[key] is not { } list) continue;
            if (list is not JsonArray items || items.Count > 100 || items.Any(x => !IsText(x, out var t) || t.Trim() == "" || t.Length > 200))
                output.Add(Issue($"{field}.{key}", $"{key} must be a list of at most 100 names"));
        }
        if (a["permission"] is { } p && !(IsText(p, out var permission) && (permission.Contains("{{", StringComparison.Ordinal) || PermissionPattern.IsMatch(permission))))
            output.Add(Issue($"{field}.permission", "permission must be a permission name"));
        return output;
    }

    /// <summary>The actors with the empty members left out (their JSON, in the order users, groups, permission).</summary>
    public static JsonObject Canonical(JsonObject actors) => (FlowActors.FromJson(actors) ?? new FlowActors()).ToJson();
}
