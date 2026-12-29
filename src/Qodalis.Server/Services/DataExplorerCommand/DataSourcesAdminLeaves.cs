using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Models;
using Qodalis.Server.DataSources;
using Qodalis.Server.Security;
using static Qodalis.Server.Services.DataCommandArgs;
using static Qodalis.Server.Services.DataCommandOutput;

namespace Qodalis.Server.Services;

/// <summary>
/// <c>data sources list|types|add|set|rm</c>: the administration of the stored data sources from the command line (port of the Node <c>sourcesAdminLeaves</c>). Every one needs
/// <c>data:admin</c> (the rule of the routes: a signed-in caller needs the permission, an anonymous one the host's opt-in); the answer of <c>--json</c> is the route's own.
/// </summary>
internal static class DataSourcesAdminLeaves
{
    private static CliCommandParameterDescriptor Param(string name, string description, CommandParameterType type = CommandParameterType.String) =>
        new() { Name = name, Description = description, Type = type };

    private static readonly CliCommandParameterDescriptor[] SourceOptions =
    [
        Param("connection", "The connection the source reads (a name from `connections list`)"),
        Param("type", "The source type (`data sources types`); optional when the connection fits one"),
        Param("description", "Shown next to the name"),
        Param("read-write", "Queries may change data (the default is read-only)", CommandParameterType.Boolean),
        Param("read-only", "Queries may only read", CommandParameterType.Boolean),
        Param("max-rows", "At most this many rows per query", CommandParameterType.Number),
        Param("timeout", "Query timeout in milliseconds", CommandParameterType.Number),
    ];

    private static int Fail(DataEnv env, string message, string code, IReadOnlyDictionary<string, string>? fields = null)
    {
        if (env.Json)
        {
            var o = new JsonObject { ["error"] = message, ["code"] = code };
            if (fields != null) o["fields"] = new JsonObject(fields.Select(f => KeyValuePair.Create(f.Key, (JsonNode?)f.Value)));
            env.Output.Text(DataCommandText.Json(o));
        }
        else env.Output.Error(DataCommandText.Safe(DataExplorerSecrets.Scrub(message)));
        return DataCommandExit.Failed;
    }

    /// <summary>Runs one administration call: needs <c>data:admin</c>; a refusal of the manager is its message (and the fields it names), exit code 1.</summary>
    private static async Task<int> Admin(DataEnv env, Func<DataExplorerSourceManager, Task<JsonNode>> run, Action<JsonNode> render)
    {
        var api = env.Sources;
        if (api == null || !api.Can(QdRoutePolicy.DataAdmin)) return Fail(env, $"forbidden: missing permission {QdRoutePolicy.DataAdmin}", "forbidden");
        var manager = api.Manager;
        if (manager == null) return Fail(env, "The data sources are not available on this server.", "not_ready");
        try
        {
            var data = await run(manager);
            if (env.Json) env.Output.Text(DataCommandText.Json(data));
            else render(data);
            return DataCommandExit.Ok;
        }
        catch (DataExplorerSourceException e)
        {
            var fields = e.Fields is { Count: > 0 } f ? f.Select(x => $"{x.Key}: {x.Value}") : [];
            return Fail(env, string.Join('\n', new[] { e.Message }.Concat(fields)), e.Code, e.Fields);
        }
    }

    private static string Cell(JsonNode? node) => DataCommandText.Cell(node?.ToString() ?? "");

    private static object?[] StateRow(JsonObject s) =>
    [
        CellOf(s["name"]), CellOf(s["type"]), CellOf(s["origin"]), CellOf(s["state"]),
        s["connection"] is JsonValue c && c.TryGetValue<string>(out var connection) && connection.Length > 0 ? connection : null,
        s["readOnly"] is JsonValue ro && ro.TryGetValue<bool>(out var readOnly) ? readOnly : true,
        CellOf(s["maxRows"]), CellOf(s["message"]),
    ];

    /// <summary>The options a source is made or changed with, as the input the admin API takes.</summary>
    private static JsonObject InputOf(DataEnv env)
    {
        var input = new JsonObject();
        var connection = Text(env.Command, "connection");
        if (connection != null) input["connection"] = connection;
        var type = Text(env.Command, "type");
        if (type != null) input["type"] = type;
        var description = Text(env.Command, "description");
        if (description != null) input["description"] = description;
        var write = Bool(env.Command, "read-write", "readWrite");
        var read = Bool(env.Command, "read-only", "readOnly");
        if (write && read) throw new DataUsageException("Give --read-write or --read-only, not both.");
        if (write) input["readOnly"] = false;
        if (read) input["readOnly"] = true;
        if (Whole(env.Command, "max-rows", "maxRows") is { } maxRows) input["maxRows"] = maxRows;
        if (Whole(env.Command, "timeout", "timeoutMs") is { } timeout) input["timeoutMs"] = timeout;
        return input;
    }

    public static IEnumerable<ICliCommandProcessor> Make(Func<DataLeafSpec, string, DataLeaf> make)
    {
        const string prefix = "sources ";

        yield return make(new DataLeafSpec("list", "List every data source with its type, origin and state (needs data:admin)", "[--q <text>] [--page <n>] [--size <n>] [--json]", env =>
            Admin(env,
                manager =>
                {
                    var (items, total) = manager.List(Whole(env.Command, "page") is { } p ? (int)p.GetValue<double>() : null, Whole(env.Command, "size") is { } s ? (int)s.GetValue<double>() : null, Text(env.Command, "q"));
                    return Task.FromResult<JsonNode>(new JsonObject { ["items"] = new JsonArray([.. items.Select(i => (JsonNode?)i.ToJson())]), ["total"] = total });
                },
                data =>
                {
                    var items = (data["items"] as JsonArray ?? []).OfType<JsonObject>().ToList();
                    if (items.Count == 0) { env.Output.Info("No data sources."); return; }
                    WriteTable(env.Output, ["Name", "Type", "Origin", "State", "Connection", "Read-only", "Row cap", "Message"], [.. items.Select(StateRow)],
                        [CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Bool, CliColumnTypes.Number, CliColumnTypes.Text]);
                }))
        {
            Parameters = [Param("q", "Only sources whose name, description, type or connection contains this text"), Param("page", "The page, from 1", CommandParameterType.Number), Param("size", "Sources per page", CommandParameterType.Number)],
            Examples = [new("data sources list", "Every source, with the broken ones marked error")],
        }, prefix);

        yield return make(new DataLeafSpec("types", "The source types this server can open (needs data:admin)", "[--json]", env =>
            Admin(env,
                manager => Task.FromResult<JsonNode>(new JsonArray([.. manager.Types().Select(t => (JsonNode?)DataExplorerSourcesApi.TypeData(t))])),
                data =>
                {
                    var rows = (data as JsonArray ?? []).OfType<JsonObject>().ToList();
                    if (rows.Count == 0) { env.Output.Info("No source types: install a data explorer provider plugin."); return; }
                    WriteTable(env.Output, ["Type", "Title", "Connection types", "Language"],
                        [.. rows.Select(t => new object?[]
                        {
                            CellOf(t["type"]), CellOf(t["title"]),
                            (t["connectionTypes"] as JsonArray)?.Select(x => x?.ToString() ?? "").ToArray() ?? [],
                            t["dialect"] != null ? $"{t["language"]} ({t["dialect"]})" : CellOf(t["language"]),
                        })],
                        [CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Tags, CliColumnTypes.Text]);
                }))
        {
            Examples = [new("data sources types", "The types and the connection types they read")],
        }, prefix);

        yield return make(new DataLeafSpec("add", "Create a stored data source on a connection (needs data:admin)",
            "<name> --connection <name> [--type <type>] [--description <text>] [--read-write] [--max-rows <n>] [--timeout <ms>] [--json]", env =>
        {
            var name = env.Need("name")[0];
            var input = InputOf(env);
            if (input["connection"] == null) throw new DataUsageException("Give --connection <name>.");
            input["name"] = name;
            return Admin(env, async manager => (await manager.CreateAsync(input)).ToJson().Also(created => env.Sources!.Audit("data_source_created", name)),
                data => env.Output.Success($"Created data source {Cell(data["name"])} ({Cell(data["state"])}).{(data["message"] != null ? " " + Cell(data["message"]) : "")}"));
        })
        {
            Documentation = "A source holds no credential: it names a connection (`connections add`). It is read-only unless you give --read-write.",
            Parameters = SourceOptions,
            Examples = [new("data sources add main --connection app --max-rows 500", "A read-only source on the connection app")],
        }, prefix);

        yield return make(new DataLeafSpec("set", "Change a stored data source: only the options you give change (needs data:admin)",
            "<name> [--connection <name>] [--type <type>] [--description <text>] [--read-write | --read-only] [--max-rows <n>] [--timeout <ms>] [--json]", env =>
        {
            var name = env.Need("name")[0];
            var input = InputOf(env);
            if (input.Count == 0) throw new DataUsageException("Give at least one option to change.");
            return Admin(env,
                async manager =>
                {
                    var current = manager.Get(name) ?? throw new DataExplorerSourceException("not_found", $"no data source named {name}");
                    var merged = current.ToJson();
                    foreach (var key in new[] { "state", "message", "origin", "createdAt", "updatedAt", "version" }) merged.Remove(key);
                    foreach (var (key, value) in input) merged[key] = value?.DeepClone();
                    merged["name"] = name;
                    var updated = await manager.UpdateAsync(name, merged, current.Version);
                    env.Sources!.Audit("data_source_updated", name);
                    return updated.ToJson();
                },
                data => env.Output.Success($"Updated data source {Cell(data["name"])} (version {Cell(data["version"])})."));
        })
        {
            Parameters = SourceOptions,
            Examples = [new("data sources set main --read-write", "Lets queries change data")],
        }, prefix);

        yield return make(new DataLeafSpec("rm", "Delete a stored data source (needs data:admin)", "<name> [--json]", env =>
        {
            var name = env.Need("name")[0];
            return Admin(env,
                async manager =>
                {
                    if (!await manager.DeleteAsync(name)) throw new DataExplorerSourceException("not_found", $"no data source named {name}");
                    env.Sources!.Audit("data_source_deleted", name);
                    return new JsonObject { ["deleted"] = true };
                },
                _ => env.Output.Success($"Deleted data source {DataCommandText.Cell(name)}."));
        })
        {
            Aliases = ["remove", "delete"],
            Examples = [new("data sources rm main", "Removes the source (its connection stays)")],
        }, prefix);
    }

    private static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
