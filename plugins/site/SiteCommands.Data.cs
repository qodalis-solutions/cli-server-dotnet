using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Site.SiteCtx;

namespace Qodalis.Server.Plugin.Site;

/// <summary><c>site data ...</c>: the collections a site may use, sample rows and the data sets.</summary>
internal sealed partial class SiteCommandBuilder
{
    private static readonly KeySpec[] DatasetKeys = [new("name", "name", KeyType.Text), new("source", "source", KeyType.Text), new("query", "query", KeyType.Text), new("key", "keyField", KeyType.Nullable)];

    /// <summary><c>--json</c>/<c>--file</c> of a data set: the data set, or a bare list of fields.</summary>
    private static async Task<JsonObject> DatasetInput(SiteCtx c)
    {
        var given = await c.Structured();
        return given switch
        {
            null => new JsonObject(),
            JsonArray fields => new JsonObject { ["fields"] = fields },
            JsonObject set => set,
            _ => throw new SiteException("the value must be a JSON object or a list of fields", 400, "json"),
        };
    }

    private static string Cell(JsonNode? value) => value == null ? "" : Str(value);

    public ICliCommandProcessor DataGroup()
    {
        var collections = Cmd("collections", "Lists the collections the server offers a site, and whether the site may use them", "site data collections <site> [--page n --size n] [--json]", "site data collections shop", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site data collections <site>"));
            return c.List(await S.ListCollectionsAsync(Str(site["id"]), c.Query(), c.Caller), "No collections.", [Col.Code("Collection"), Col.Text("Label"), Col.Text("Key"), Col.Text("Fields"), Col.Text("Allowed")],
                x => [Str(x["id"]), Str(x["label"]), Str(x["keyField"]), string.Join(", ", Objects(x["fields"]).Select(f => Str(f["name"]))), IsTrue(x["allowed"]) ? "yes" : "no"]);
        }, false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var rows = Cmd("rows", "Shows sample rows of a collection the site may use", "site data rows <site> <collection> [--limit n] [--json]", "site data rows shop content/articles --limit 5", SitePermissions.Read, async c =>
        {
            var site = await c.ResolveSite(c.Need(0, "site data rows <site> <collection>"));
            var collection = c.Need(1, "site data rows <site> <collection>");
            var body = new JsonObject { ["collection"] = collection };
            if (c.Arg("limit") is { } limit) body["limit"] = int.TryParse(limit, out var n) ? n : null;
            var result = await S.SampleRowsAsync(Str(site["id"]), body, c.Caller);
            if (c.WantsJson)
            {
                c.PrintJson(result);
                return 0;
            }
            var sample = Objects(result["rows"]).ToList();
            if (sample.Count == 0)
            {
                c.Out.Info("No rows.");
                return 0;
            }
            var names = Objects(result["fields"]).Select(f => Str(f["name"])).ToList();
            c.Out.Table(sample.Select(r => (object)names.Select(name => (object?)Cell(r[name])).ToArray()).ToList(), [.. names.Select(name => Col.Text(name))]);
            return 0;
        }, false, [Param("limit", "How many rows (default 20)", CommandParameterType.Number), SiteParams.JsonOut]);
        var list = Cmd("list", "Lists the data sets (collections made of a query of the data explorer; needs site:admin)", "site data sets list [--page n --size n] [--json]", "site data sets list", SitePermissions.Admin, async c =>
            c.List(await S.ListDatasetsAsync(c.Query(), c.Caller), "No data sets.", [Col.Code("Id"), Col.Text("Name"), Col.Text("Source"), Col.Text("Key"), Col.Text("Fields")],
                d => [Str(d["id"]), Str(d["name"]), Str(d["source"]), Str(d["keyField"]), ((d["fields"] as JsonArray)?.Count ?? 0).ToString()], r => $"site data sets show {r[0]}"), false, [SiteParams.JsonOut, .. SiteParams.Paging]);
        var show = Act("show", "Shows a data set; with --json what `sets set --json` accepts", "site data sets show <id> [--json]", "site data sets show orders --json", SitePermissions.Admin, async c =>
        {
            var d = await S.GetDatasetAsync(c.Need(0, "site data sets show <id>"), c.Caller);
            if (c.WantsJson)
            {
                c.PrintJson(d);
                return;
            }
            c.Out.KeyValue(Kv(("Id", Str(d["id"])), ("Name", Str(d["name"])), ("Source", Str(d["source"])), ("Key", Str(d["keyField"]) is { Length: > 0 } key ? key : "-"), ("Collection", Str(d["collection"])), ("Query", Str(d["query"]))));
            c.Out.Table(Objects(d["fields"]).Select(f => (object)new object?[] { Str(f["name"]), Str(f["label"]), Str(f["type"]) }).ToList(), [Col.Code("Field"), Col.Text("Label"), Col.Text("Type")]);
        }, false, SiteParams.JsonOut);
        var create = Act("create", $"Creates a data set (needs site:admin and the right to query the source); {KeysHelp(DatasetKeys)}; the fields come from --json/--file (a list of {{ name, label, type }})", "site data sets create <id> name=<name> source=<source> query=<select> --json <fields> | --file <path>", "site data sets create orders name=Orders source=main query=\"select id, total from orders\" --file /data/fields.json", SitePermissions.Admin, async c =>
        {
            var body = await DatasetInput(c);
            foreach (var (key, value) in await c.ReadPairs(DatasetKeys)) body[key] = value?.DeepClone();
            body["id"] = c.Need(0, "site data sets create <id> name=... source=... query=... --json <fields>");
            var d = await S.CreateDatasetAsync(body, c.Caller);
            c.Out.Success($"Data set \"{Str(d["name"])}\" created: collection {Str(d["collection"])}.");
        }, true);
        var set = Act("set", $"Changes a data set (needs site:admin); {KeysHelp(DatasetKeys)}; or --json/--file (what show --json prints)", "site data sets set <id> [key=value...] [--json <text> | --file <path>]", "site data sets set orders query=\"select id from orders\"", SitePermissions.Admin, async c =>
        {
            var id = c.Need(0, "site data sets set <id> key=value...");
            var current = await S.GetDatasetAsync(id, c.Caller);
            var body = await DatasetInput(c);
            foreach (var (key, value) in await c.ReadPairs(DatasetKeys)) body[key] = value?.DeepClone();
            if (body.Count == 0) throw new SiteException($"nothing to change: give key=value words ({string.Join(", ", DatasetKeys.Select(k => k.Key))}) or --json", 400, null, "usage");
            if (Unchanged(body, current, ["name", "source", "query", "keyField", "fields"]))
            {
                c.Out.Info("No change.");
                return;
            }
            var d = await S.UpdateDatasetAsync(id, body, c.Caller);
            c.Out.Success($"Data set \"{Str(d["name"])}\" saved.");
        }, true);
        var rm = Cmd("rm", "Deletes a data set (needs site:admin)", "site data sets rm <id> --yes", "site data sets rm orders --yes", SitePermissions.Admin, async c =>
        {
            var id = c.Need(0, "site data sets rm <id> --yes");
            var d = await S.GetDatasetAsync(id, c.Caller);
            if (!c.Confirmed($"delete the data set \"{Str(d["name"])}\"; sites that show {Str(d["collection"])} lose it")) return 1;
            await S.DeleteDatasetAsync(id, c.Caller);
            c.Out.Success($"Data set \"{Str(d["name"])}\" deleted.");
            return 0;
        }, false, SiteParams.Yes);
        var test = Act("test", "Runs a query on a source and shows the columns and the first rows, to choose the fields of a data set (needs site:admin)", "site data sets test source=<source> query=<select> [--json]", "site data sets test source=main query=\"select id, total from orders\"", SitePermissions.Admin, async c =>
        {
            var body = await c.ReadPairs([DatasetKeys[1], DatasetKeys[2]]);
            var result = await S.TestDatasetAsync(body, c.Caller);
            if (c.WantsJson)
            {
                c.PrintJson(result);
                return;
            }
            var columns = (result["columns"] as JsonArray)?.Select(Str).ToList() ?? [];
            c.Out.Table(Objects(result["rows"]).Select(r => (object)columns.Select(name => (object?)Cell(r[name])).ToArray()).ToList(), [.. columns.Select(name => Col.Text(name))]);
        }, false, SiteParams.JsonOut);
        var sets = Group("sets", "Data sets: list, show, create, set, rm, test", [list, show, create, set, rm, test], list, "site data sets list");
        return Group("data", "Dynamic data: collections of a site, data sets, sample rows", [collections, sets, rows], collections, "site data collections shop");
    }
}
