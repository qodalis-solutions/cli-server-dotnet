using System.Text.Json.Nodes;
using Qodalis.Server.Definitions;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>A kind a job may run on this server (<c>GET /definitions/schema</c>'s <c>kinds</c>).</summary>
/// <param name="Group">The step type's group; null for the built-in kinds.</param>
/// <param name="RequiredPermissions">What a job of this kind must be allowed to do: the Console adds it to the job's permissions when the kind is chosen.</param>
/// <param name="ConfigSchema">The JSON Schema subset of the kind's settings; property names are the keys of <c>run</c> (of <c>run.with</c> for a flows step type).</param>
public sealed record JobKindInfo(string Type, string Title, string? Group, IReadOnlyList<string> RequiredPermissions, JsonObject ConfigSchema, bool Available, bool Secrets = false)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["type"] = Type, ["title"] = Title };
        if (Group != null) o["group"] = Group;
        o["requiredPermissions"] = new JsonArray([.. RequiredPermissions.Select(p => (JsonNode?)JsonValue.Create(p))]);
        o["configSchema"] = ConfigSchema.DeepClone();
        o["available"] = Available;
        // The kind's settings may read {{ secrets.NAME }} (the Console then offers the server's secrets); only with the flows plugin
        if (Secrets) o["secrets"] = true;
        return o;
    }
}

/// <summary>The kinds of a job and the JSON Schema of a job document as YAML.</summary>
public static class JobKinds
{
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static readonly JobKindInfo Command = new("command", "Command", null, [], J("""
        {"type":"object","required":["commands"],"properties":{
          "commands":{"type":"array","items":{"type":"string","format":"command"},"title":"Commands","description":"Command lines, run one after the other"},
          "continueOnError":{"type":"boolean","title":"Continue when a command fails"}}}
        """), true);

    private static readonly JobKindInfo Http = new("http", "HTTP request", null, ["http:request"], J("""
        {"type":"object","required":["url"],"properties":{
          "method":{"type":"string","enum":["GET","POST","PUT","PATCH","DELETE","HEAD"],"default":"GET","title":"Method"},
          "url":{"type":"string","title":"URL"},
          "headers":{"type":"object","additionalProperties":{"type":"string"},"title":"Headers"},
          "body":{"type":"string","format":"multiline","title":"Body"},
          "expectStatus":{"type":"array","items":{"type":"string"},"title":"Expected status","description":"Statuses or classes such as 200 or 2xx (default 2xx)"}}}
        """), true);

    private static JobKindInfo FlowKind(bool available) => new("flow", "Flow", null, ["flows:run"], J("""
        {"type":"object","required":["flow"],"properties":{
          "flow":{"type":"string","title":"Flow","description":"The name of a flow"},
          "input":{"type":"object","title":"Input"},
          "wait":{"type":"boolean","default":true,"title":"Wait for the run to end"}}}
        """), available);

    /// <summary>
    /// The kinds a job may run on this server: command, http, flow (<c>Available</c> only with the flows plugin) and, with it, every available step type of its
    /// registry that is an action: the port <c>out</c> (and <c>error</c>), never a trigger or control step, and not <c>action.command</c> or <c>action.http</c>.
    /// </summary>
    public static List<JobKindInfo> Of(bool flowsInstalled, IReadOnlyList<RunActionCatalogEntry>? steps = null)
    {
        // The two kinds that send a value out of the process read `secrets` once the flows plugin is there
        var kinds = new List<JobKindInfo> { Command with { Secrets = flowsInstalled }, Http with { Secrets = flowsInstalled }, FlowKind(flowsInstalled) };
        if (flowsInstalled)
            foreach (var step in steps ?? [])
            {
                if (!step.Available || !JobDefinitionModel.IsActionKind(step.Type, step.Ports)) continue;
                kinds.Add(new JobKindInfo(step.Type, step.Title, step.Group, step.RequiredPermissions, step.ConfigSchema, true, step.Secrets));
            }
        return kinds;
    }

    private static JsonObject SnakeProps(JsonObject schema)
    {
        var o = new JsonObject();
        if (schema["properties"] is JsonObject props)
            foreach (var (k, v) in props) o[Qodalis.Server.Definitions.YamlNames.CamelToSnake(k)] = v?.DeepClone();
        return o;
    }

    private static JsonArray StringList(params string[] items) => new([.. items.Select(i => (JsonNode?)JsonValue.Create(i))]);

    /// <summary>The JSON Schema (draft 2020-12) of one job document as YAML (snake_case keys): one <c>run</c> shape per kind.</summary>
    public static JsonObject YamlSchema(IReadOnlyList<JobKindInfo> kinds)
    {
        var runs = new JsonArray();
        foreach (var k in kinds.Where(k => k.Available))
        {
            var builtIn = k.Type is "command" or "http" or "flow";
            var requiredKeys = (k.ConfigSchema["required"] as JsonArray)?.Select(r => r!.GetValue<string>()).ToList() ?? [];
            var properties = new JsonObject { ["type"] = new JsonObject { ["const"] = k.Type } };
            if (builtIn) foreach (var (key, v) in SnakeProps(k.ConfigSchema)) properties[key] = v?.DeepClone();
            else
            {
                var with = new JsonObject { ["type"] = "object", ["properties"] = (k.ConfigSchema["properties"] as JsonObject ?? new JsonObject()).DeepClone() };
                if (requiredKeys.Count > 0) with["required"] = StringList([.. requiredKeys]);
                with["additionalProperties"] = false;
                properties["with"] = with;
            }
            runs.Add(new JsonObject
            {
                ["title"] = k.Title, ["type"] = "object", ["properties"] = properties,
                ["required"] = StringList(["type", .. (builtIn ? requiredKeys.Select(Qodalis.Server.Definitions.YamlNames.CamelToSnake) : [])]),
                ["additionalProperties"] = false,
            });
        }
        return J("""
            {"$schema":"https://json-schema.org/draft/2020-12/schema","title":"Qodalis job","description":"A job defined at runtime: when it runs, what it runs and as whom",
             "type":"object","required":["name","run"],"additionalProperties":false,"properties":{
              "name":{"type":"string","pattern":"^[a-z][a-z0-9-]{0,59}$","description":"Unique among runtime jobs"},
              "title":{"type":"string","maxLength":200},
              "description":{"type":"string","maxLength":2000},
              "enabled":{"type":"boolean","default":true},
              "schedule":{"type":"string","format":"cron","description":"A 5-field cron expression"},
              "time_zone":{"type":"string","description":"An IANA time zone, with schedule"},
              "interval":{"type":"string","description":"A duration of at least 10s, such as 15m"},
              "on_event":{"type":"string","description":"An event type, or a namespace such as user:*"},
              "filter":{"type":"string","format":"expression","description":"An expression over the event; needs the flows plugin"},
              "permissions":{"type":"array","items":{"type":"string"},"description":"What the job may do: it runs as job:<name>"},
              "params":{"type":"array","maxItems":30,"description":"What a trigger or test may give the job; every text of run is a template that reads them as params.<name>",
                "items":{"type":"object","required":["name","type"],"additionalProperties":false,"properties":{
                  "name":{"type":"string","pattern":"^[a-z][a-zA-Z0-9_]{0,39}$"},"title":{"type":"string"},"description":{"type":"string"},
                  "type":{"type":"string","enum":["string","text","number","boolean","select","json"]},"required":{"type":"boolean"},"default":{},
                  "options":{"type":"array","items":{"type":"string"}}}}},
              "retry":{"type":"object","additionalProperties":false,"properties":{"times":{"type":"integer","minimum":0,"maximum":10},"delay":{"type":"string"},"strategy":{"type":"string","enum":["fixed","linear","exponential"]}}},
              "timeout":{"type":"string","default":"5m","description":"At most 24h"},
              "overlap":{"type":"string","enum":["skip","queue","cancel"],"default":"skip"},
              "notify_on_failure":{"type":"boolean","default":false},
              "group":{"type":"string","maxLength":64},
              "tags":{"type":"array","items":{"type":"string"}}}}
            """).Also(o => ((JsonObject)o["properties"]!).Insert(IndexOf((JsonObject)o["properties"]!, "retry"), "run", new JsonObject { ["oneOf"] = runs }));
    }

    private static int IndexOf(JsonObject o, string key)
    {
        var i = 0;
        foreach (var (k, _) in o)
        {
            if (k == key) return i;
            i++;
        }
        return i;
    }

    private static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }
}
