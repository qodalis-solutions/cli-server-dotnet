using System.Text.Json;
using MongoDB.Bson;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mongo;

/// <summary>The access report of the MongoDB provider: what <c>connectionStatus</c> says, shaped into the summary, roles, per-collection actions and grants.</summary>
internal static class MongoAccess
{
    /// <summary>Actions that read documents, and actions that change them (MongoDB's own names).</summary>
    private static readonly string[] ReadActions = ["find"];
    private static readonly string[] WriteActions = ["insert", "update", "remove"];
    private static readonly string[] DdlActions = ["createCollection", "dropCollection", "createIndex", "dropIndex", "collMod", "dropDatabase", "renameCollectionSameDB"];
    private static readonly string[] AdminActions = ["createUser", "dropUser", "grantRole", "revokeRole", "createRole", "dropRole", "shutdown", "anyAction"];

    /// <summary>The most privilege documents kept as <c>Grants</c>.</summary>
    private const int MaxGrantDocuments = 200;

    private sealed record Privilege(BsonDocument Resource, List<string> Actions, BsonDocument Document);

    private static bool Is(BsonDocument resource, string key) => resource.TryGetValue(key, out var v) && v.IsBoolean && v.AsBoolean;

    private static string Str(BsonDocument document, string key) => document.TryGetValue(key, out var v) && !v.IsBsonNull ? v.IsString ? v.AsString : v.ToString() ?? string.Empty : string.Empty;

    /// <summary>Whether a privilege's resource covers a collection of the database (<c>{db: "", collection: ""}</c> is any, <c>{db, collection: ""}</c> the whole database).</summary>
    private static bool Covers(BsonDocument resource, string database, string? collection)
    {
        if (Is(resource, "anyResource")) return true;
        if (Is(resource, "cluster")) return false;
        var db = Str(resource, "db");
        var coll = Str(resource, "collection");
        if (db != string.Empty && db != database) return false;
        return collection == null ? coll == string.Empty : coll == string.Empty || coll == collection;
    }

    private static string Json(BsonValue value) => JsonSerializer.Serialize(MongoSupport.ToPlainValue(value));

    /// <summary>
    /// The access answer from <c>connectionStatus</c>. How the summary is decided:
    /// <list type="bullet">
    /// <item><description>no authenticated user: the connection is anonymous and (the server answered it) the server asks for no sign-in, so everything is allowed: read <c>all</c>, write <c>all</c>, ddl <c>yes</c>, admin <c>yes</c>, account <c>(no authentication)</c>.</description></item>
    /// <item><description>read: the action <c>find</c> on the collection (from a privilege on that collection, on the whole database or on any resource), all, some or none of the listed collections; write: <c>insert</c>, <c>update</c> and <c>remove</c> (all of them: <c>all</c>, any: <c>some</c>); ddl: <c>createCollection</c>, <c>createIndex</c>, <c>dropCollection</c>, <c>dropIndex</c>, <c>collMod</c> or <c>dropDatabase</c> on the database; admin: a cluster or any-resource privilege with <c>createUser</c>, <c>grantRole</c>, <c>shutdown</c>, <c>anyAction</c>.</description></item>
    /// <item><description>superuser: the role <c>root</c>, or <c>anyAction</c> on any resource.</description></item>
    /// </list>
    /// Collection actions are reported as MongoDB spells them (<c>find</c>, <c>insert</c>, <c>update</c>, <c>remove</c>, <c>createIndex</c>, ...).
    /// </summary>
    /// <param name="status">The answer of <c>connectionStatus</c> with <c>showPrivileges</c>, or <c>null</c> when the call failed.</param>
    /// <param name="version">The server's version, when known.</param>
    /// <param name="database">The source's database.</param>
    /// <param name="objects">The collections the source lists.</param>
    /// <param name="notes">The notes so far.</param>
    public static DataExplorerAccessResult AccessOf(BsonDocument? status, string? version, string database, IReadOnlyList<DataExplorerObject> objects, List<string> notes)
    {
        var server = new DataExplorerAccessServer { Product = "MongoDB", Version = version ?? string.Empty };
        if (status == null)
        {
            return new DataExplorerAccessResult
            {
                Account = new DataExplorerAccessAccount { Name = "(unknown)", Database = database },
                Server = server,
                Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.Unknown, Write = DataExplorerAccessLevel.Unknown, Ddl = DataExplorerAccessFlag.Unknown, Admin = DataExplorerAccessFlag.Unknown },
                Notes = notes,
            };
        }
        var info = status.TryGetValue("authInfo", out var infoValue) && infoValue.IsBsonDocument ? infoValue.AsBsonDocument : null;
        List<BsonDocument> Docs(string key) => info != null && info.TryGetValue(key, out var v) && v.IsBsonArray ? v.AsBsonArray.Where(x => x.IsBsonDocument).Select(x => x.AsBsonDocument).ToList() : [];
        var users = Docs("authenticatedUsers");
        if (users.Count == 0)
        {
            return new DataExplorerAccessResult
            {
                Account = new DataExplorerAccessAccount { Name = "(no authentication)", Database = database, Superuser = true },
                Server = server,
                Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.All, Write = DataExplorerAccessLevel.All, Ddl = DataExplorerAccessFlag.Yes, Admin = DataExplorerAccessFlag.Yes },
                Objects = objects.Select(o => new DataExplorerAccessObject { Object = o.Name, Privileges = [.. ReadActions, .. WriteActions, .. DdlActions] }).ToList(),
                Notes = [.. notes, "The connection is not authenticated: the server does not ask for a sign-in, so it may do everything."],
            };
        }
        var privileges = Docs("authenticatedUserPrivileges")
            .Select(p => new Privilege(
                p.TryGetValue("resource", out var r) && r.IsBsonDocument ? r.AsBsonDocument : [],
                p.TryGetValue("actions", out var a) && a.IsBsonArray ? a.AsBsonArray.Select(x => x.ToString() ?? string.Empty).ToList() : [],
                p))
            .ToList();
        var roleDocs = Docs("authenticatedUserRoles");
        var roles = roleDocs.Select(r => $"{Str(r, "role")}@{Str(r, "db")}").ToList();
        HashSet<string> ActionsOn(string? collection) => privileges.Where(p => Covers(p.Resource, database, collection)).SelectMany(p => p.Actions).ToHashSet(StringComparer.Ordinal);
        var databaseActions = ActionsOn(null);
        var accessObjects = objects.Select(o => new DataExplorerAccessObject { Object = o.Name, Privileges = ActionsOn(o.Name).ToList() }).ToList();
        // The summary reasons with select/insert/update/delete: find reads, remove deletes
        var canonical = accessObjects.Select(o => new DataExplorerAccessObject
        {
            Object = o.Object,
            Privileges = o.Privileges.Select(a => a == "find" ? "select" : a == "remove" ? "delete" : a).ToList(),
        }).ToList();
        var anyAction = privileges.Any(p => Is(p.Resource, "anyResource") && p.Actions.Contains("anyAction"));
        var superuser = anyAction || roleDocs.Any(r => Str(r, "role") == "root");
        var (read, write) = DataExplorerAccessHelpers.AccessLevelsOf(canonical, superuser ? DataExplorerAccessLevel.All : DataExplorerAccessLevel.Unknown, superuser ? DataExplorerAccessLevel.All : DataExplorerAccessLevel.Unknown);
        var clusterActions = privileges.Where(p => Is(p.Resource, "cluster") || Is(p.Resource, "anyResource")).SelectMany(p => p.Actions).ToHashSet(StringComparer.Ordinal);
        var ddl = superuser || DdlActions.Any(databaseActions.Contains) ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No;
        var admin = superuser || AdminActions.Any(clusterActions.Contains) ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No;
        var grants = users.Select(u => JsonSerializer.Serialize(new OrderedDictionary<string, object?> { ["user"] = Str(u, "user"), ["db"] = Str(u, "db") }))
            .Concat(privileges.Take(MaxGrantDocuments).Select(p => Json(p.Document)))
            .ToList();
        return new DataExplorerAccessResult
        {
            Account = new DataExplorerAccessAccount { Name = string.Join(", ", users.Select(u => Str(u, "user"))), Database = database, Superuser = superuser },
            Roles = roles,
            Server = server,
            Summary = new DataExplorerAccessSummary { Read = read, Write = write, Ddl = ddl, Admin = admin },
            Objects = accessObjects,
            Grants = grants,
            Notes = notes,
        };
    }
}
