namespace Qodalis.Cli.Abstractions;

/// <summary>
/// Permissions renamed with the product they name, and the old names that stay equivalent: the resource
/// <c>dashboard</c> is now <c>console</c> (the Qodalis Console), so <c>dashboard:install</c> = <c>console:install</c>
/// and <c>dashboard:*</c> = <c>console:*</c>. Every permission check compares canonical names
/// (<see cref="Qodalis.Cli.Abstractions.Config.CliConfigContext.PermissionMatches"/> and the server's
/// <c>CliPermissionMatcher</c>), so a grant of either name (users' groups, API tokens, a host's principal) passes a
/// check for either.
/// </summary>
public static class CliPermissionAliases
{
    // Old resource -> new resource; any action
    private static readonly IReadOnlyDictionary<string, string> Resources = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["dashboard"] = "console",
    };

    /// <summary>
    /// The canonical form of a permission: trimmed, lower case, an old resource replaced by its new name
    /// (<c> Dashboard:Install </c> → <c>console:install</c>).
    /// </summary>
    public static string Canonical(string permission)
    {
        var p = (permission ?? string.Empty).Trim().ToLowerInvariant();
        var colon = p.IndexOf(':');
        var resource = colon < 0 ? p : p[..colon];
        return Resources.TryGetValue(resource, out var renamed) ? renamed + p[resource.Length..] : p;
    }

    /// <summary>
    /// Every name of a permission, the given one first (<c>console:install</c> → <c>console:install</c>,
    /// <c>dashboard:install</c>; <c>jobs:read</c> → <c>jobs:read</c>).
    /// </summary>
    public static IReadOnlyList<string> Equivalent(string permission)
    {
        var given = (permission ?? string.Empty).Trim();
        var result = new List<string> { given };
        var canonical = Canonical(given);
        var colon = canonical.IndexOf(':');
        var resource = colon < 0 ? canonical : canonical[..colon];
        var rest = canonical[resource.Length..];
        if (!string.Equals(canonical, given, StringComparison.OrdinalIgnoreCase)) result.Add(canonical);
        foreach (var (old, renamed) in Resources)
        {
            if (renamed != resource) continue;
            var alias = old + rest;
            if (!result.Contains(alias, StringComparer.OrdinalIgnoreCase)) result.Add(alias);
        }
        return result;
    }

    /// <summary>
    /// The list with the canonical name of every old-named entry appended, once (<c>dashboard:install</c> adds
    /// <c>console:install</c>, <c>dashboard:*</c> adds <c>console:*</c>): what a session or token lists, so the Console
    /// sees <c>console:install</c> for holders of either name.
    /// </summary>
    public static List<string> WithAliases(IEnumerable<string>? permissions)
    {
        var result = new List<string>();
        if (permissions == null) return result;
        var list = permissions.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        result.AddRange(list);
        foreach (var p in list)
        {
            var canonical = Canonical(p);
            if (!string.Equals(canonical, p.Trim(), StringComparison.OrdinalIgnoreCase)
                && !result.Contains(canonical, StringComparer.OrdinalIgnoreCase))
                result.Add(canonical);
        }
        return result;
    }
}
