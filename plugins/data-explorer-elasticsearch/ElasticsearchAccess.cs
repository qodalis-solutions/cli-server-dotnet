using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Elasticsearch;

/// <summary>The access report of the Elasticsearch provider: <c>_security/_authenticate</c> and <c>_security/user/_has_privileges</c> shaped into the summary and per-index verbs.</summary>
internal static class ElasticsearchAccess
{
    /// <summary>The index privileges <c>_has_privileges</c> is asked about.</summary>
    public static readonly string[] IndexPrivileges = ["read", "write", "create_index", "delete_index", "manage"];

    /// <summary>The cluster privileges <c>_has_privileges</c> is asked about.</summary>
    public static readonly string[] ClusterPrivileges = ["all", "manage", "manage_security", "monitor"];

    /// <summary>Whether an answer of <c>_security/_authenticate</c> says the cluster runs without security (status 400, 404 or 405: no such handler).</summary>
    public static bool SecurityDisabledStatus(int? status) => status is 400 or 404 or 405;

    private static bool Granted(JsonObject? privileges, string section, string? name, string privilege)
    {
        var node = privileges?[section];
        if (name != null) node = (node as JsonObject)?[name];
        return node is JsonObject o && o[privilege] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    }

    /// <summary>
    /// The access answer from <c>_security/_authenticate</c> and <c>_security/user/_has_privileges</c>. How the summary is decided:
    /// <list type="bullet">
    /// <item><description>security disabled (the authenticate endpoint does not exist): account <c>(security disabled)</c>, everything is allowed: read <c>all</c>, write <c>all</c>, ddl <c>yes</c>, admin <c>yes</c>.</description></item>
    /// <item><description>read: the index privilege <c>read</c> on every listed index (<c>all</c>), some (<c>some</c>) or none (<c>none</c>); write: <c>write</c> the same way; ddl: <c>create_index</c>, <c>delete_index</c> or <c>manage</c> on a listed index, or the cluster privilege <c>manage</c> or <c>all</c>; admin: the cluster privilege <c>all</c>, <c>manage</c> or <c>manage_security</c>.</description></item>
    /// <item><description>superuser: the role <c>superuser</c> or the cluster privilege <c>all</c>.</description></item>
    /// </list>
    /// Per index the verbs are the privileges the index has (<c>read</c>, <c>write</c>, <c>create_index</c>, <c>delete_index</c>, <c>manage</c>). With no listed index
    /// (or when <c>_has_privileges</c> failed) read and write are <c>all</c> for a superuser and <c>unknown</c> otherwise.
    /// </summary>
    /// <param name="user">The authenticated user's answer, or <c>null</c>.</param>
    /// <param name="securityDisabled">Whether the cluster answered that it has no security.</param>
    /// <param name="version">The cluster's version.</param>
    /// <param name="privileges">The answer of <c>_has_privileges</c>, or <c>null</c>.</param>
    /// <param name="indices">The names of the listed indices.</param>
    /// <param name="notes">The notes so far.</param>
    public static DataExplorerAccessResult AccessOf(JsonObject? user, bool securityDisabled, string? version, JsonObject? privileges, IReadOnlyList<string> indices, List<string> notes)
    {
        var server = new DataExplorerAccessServer { Product = "Elasticsearch", Version = version ?? string.Empty };
        if (securityDisabled)
        {
            return new DataExplorerAccessResult
            {
                Account = new DataExplorerAccessAccount { Name = "(security disabled)", Superuser = true },
                Server = server,
                Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.All, Write = DataExplorerAccessLevel.All, Ddl = DataExplorerAccessFlag.Yes, Admin = DataExplorerAccessFlag.Yes },
                Objects = indices.Select(i => new DataExplorerAccessObject { Object = i, Privileges = [.. IndexPrivileges] }).ToList(),
                Notes = [.. notes, "Security is not enabled on this cluster: every request is allowed."],
            };
        }
        var roles = (user?["roles"] as JsonArray)?.Select(r => r?.GetValue<string>() ?? string.Empty).ToList();
        var superuser = user != null && ((roles?.Contains("superuser") ?? false) || Granted(privileges, "cluster", null, "all"));
        var objects = privileges != null
            ? indices.Select(i => new DataExplorerAccessObject { Object = i, Privileges = IndexPrivileges.Where(p => Granted(privileges, "index", i, p)).ToList() }).ToList()
            : [];
        var canonical = objects.Select(o => new DataExplorerAccessObject
        {
            Object = o.Object,
            Privileges = [.. (o.Privileges.Contains("read") ? new[] { "select" } : []), .. (o.Privileges.Contains("write") ? new[] { "insert", "update", "delete" } : [])],
        }).ToList();
        var empty = superuser ? DataExplorerAccessLevel.All : DataExplorerAccessLevel.Unknown;
        var (read, write) = privileges != null ? DataExplorerAccessHelpers.AccessLevelsOf(canonical, empty, empty) : (DataExplorerAccessLevel.Unknown, DataExplorerAccessLevel.Unknown);
        var known = user != null && privileges != null;
        bool Cluster(string privilege) => Granted(privileges, "cluster", null, privilege);
        var ddl = !known ? DataExplorerAccessFlag.Unknown
            : superuser || Cluster("manage") || Cluster("all") || objects.Any(o => new[] { "create_index", "delete_index", "manage" }.Any(o.Privileges.Contains)) ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No;
        var admin = !known ? DataExplorerAccessFlag.Unknown
            : superuser || Cluster("all") || Cluster("manage") || Cluster("manage_security") ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No;
        List<string>? grants = null;
        if (user != null)
        {
            grants = [user.ToJsonString()];
            if (privileges != null) grants.Add(new JsonObject { ["cluster"] = privileges["cluster"]?.DeepClone() ?? new JsonObject() }.ToJsonString());
        }
        return new DataExplorerAccessResult
        {
            Account = new DataExplorerAccessAccount { Name = user?["username"]?.GetValue<string>() ?? "(unknown)", Superuser = user != null ? superuser : null },
            Roles = roles,
            Server = server,
            Summary = new DataExplorerAccessSummary { Read = read, Write = write, Ddl = ddl, Admin = admin },
            Objects = objects,
            Grants = grants,
            Notes = notes,
        };
    }
}
