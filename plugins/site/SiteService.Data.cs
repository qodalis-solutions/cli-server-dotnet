using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Site;

namespace Qodalis.Server.Plugin.Site;

public sealed partial class SiteService
{
    /// <summary>A data set's id: at most 32 characters (the column of the id is 32 wide on every database; a collection id may be longer, which is why a data set's id is the shorter).</summary>
    private static readonly Regex DatasetIdPattern = new(@"^[a-z0-9][a-z0-9-]{0,31}\z", RegexOptions.Compiled, SiteRegex.Timeout);

    /// <summary>
    /// A data set's query is one statement: one trailing <c>;</c> is cut, any other <c>;</c> is refused (400, field <c>query</c>), also inside a string literal (the rule is textual,
    /// so the three servers agree).
    /// </summary>
    public static string SingleStatement(string query)
    {
        var text = SiteValidation.JsTrim(query);
        text = TrailingSemicolon().Replace(text, "");
        if (text.Contains(';')) throw new SiteException("a data set query is one statement: no semicolons (not even inside a text)", 400, "query");
        if (text == "") throw new SiteException("query is required", 400, "query");
        return text;
    }

    /// <summary>One <c>;</c> and what follows it when that is only whitespace as JavaScript's <c>\s</c> knows it (not .NET's: it has U+0085 and JavaScript does not), so the three servers agree.</summary>
    [GeneratedRegex(";[" + SiteValidation.JsWhitespaceClass + "]*\\z", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex TrailingSemicolon();

    private static JsonObject FieldJson(SiteCollectionField f) => new() { ["name"] = f.Name, ["label"] = f.Label, ["type"] = SiteFieldTypes.Name(f.Type) };

    internal static JsonNode? RowJson(SiteRow row)
    {
        var json = new JsonObject();
        foreach (var (k, v) in row)
            json[k] = v switch
            {
                null => null,
                string s => s,
                bool b => b,
                double d => JsonValue.Create(d),
                IEnumerable<string> list => new JsonArray(list.Select(x => (JsonNode?)x).ToArray()),
                _ => null,
            };
        return json;
    }

    // ---------------------------------------------------------------- collections

    /// <summary><c>GET /sites/{id}/data/collections</c>: what the server offers this site, with whether the site may use it (<c>allowed</c>).</summary>
    public async Task<JsonObject> ListCollectionsAsync(string siteId, IReadOnlyDictionary<string, string?>? query, SiteCaller caller)
    {
        Require(caller, SitePermissions.Read);
        var site = await RequireSiteAsync(siteId);
        var (_, size, skip) = SiteValidation.PageParams(query);
        var offered = await Data.OfferedAsync(site.Id);
        var allowed = await Data.AllowedAsync(site);
        var items = offered.OrderBy(c => c.Id, StringComparer.Ordinal).Select(c => (JsonNode?)new JsonObject
        {
            ["id"] = c.Id, ["source"] = c.Source, ["collection"] = c.Collection, ["label"] = c.Label, ["keyField"] = c.KeyField,
            ["fields"] = Arr(c.Fields.Select(f => (JsonNode?)FieldJson(f))), ["allowed"] = allowed.ContainsKey(c.Id),
        }).ToList();
        return new JsonObject { ["items"] = Arr(items.Skip(skip).Take(size)), ["total"] = items.Count };
    }

    /// <summary><c>POST /sites/{id}/data/rows</c> <c>{ collection, limit }</c>: sample rows of a collection the site may use (the Console's preview).</summary>
    public async Task<JsonObject> SampleRowsAsync(string siteId, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Read);
        var site = await RequireSiteAsync(siteId);
        var id = SiteValidation.Text(body, "collection", 100, required: true)!;
        var limit = SiteValidation.Integer(body, "limit", 1, SiteLimits.MaxPreviewRows) ?? 20;
        (IReadOnlyList<SiteRow> Rows, OfferedCollection Collection) result;
        try
        {
            result = await Data.RowsAsync(site, id, limit);
        }
        catch (SiteSourceUnavailableException)
        {
            var allowed = await Data.AllowedAsync(site);
            if (!allowed.ContainsKey(id)) throw new SiteException($"the site may not use the collection {id}", 400, "collection", "collection_not_allowed");
            throw new SiteException($"the collection {id} is not available now", 503, "collection", "source_unavailable");
        }
        return new JsonObject
        {
            ["collection"] = id, ["keyField"] = result.Collection.KeyField, ["fields"] = Arr(result.Collection.Fields.Select(f => (JsonNode?)FieldJson(f))),
            ["rows"] = Arr(result.Rows.Select(RowJson)),
        };
    }

    // ---------------------------------------------------------------- data sets

    private IQdDataExplorerService RequireExplorer() =>
        _options.Explorer?.Invoke() ?? throw new SiteException("the data explorer is not loaded: data sets need it", 409, null, "no_data_explorer");

    private static JsonObject DatasetJson(DatasetRecord d) => new()
    {
        ["id"] = d.Id, ["name"] = d.Name, ["source"] = d.Source, ["query"] = d.Query, ["keyField"] = d.KeyField,
        ["fields"] = Arr(d.Fields.Select(f => (JsonNode?)new JsonObject { ["name"] = f.Name, ["label"] = f.Label, ["type"] = SiteFieldTypes.Name(f.Type) })),
        ["collection"] = $"{SiteData.DatasetsSource}/{d.Id}", ["createdAt"] = d.CreatedAt, ["updatedAt"] = d.UpdatedAt,
    };

    private async Task<DatasetRecord> RequireDatasetAsync(string id)
    {
        var d = DatasetIdPattern.IsMatch(id) ? await Store.GetDatasetAsync(id) : null;
        return d ?? throw new SiteException("data set not found", 404);
    }

    public async Task<JsonObject> ListDatasetsAsync(IReadOnlyDictionary<string, string?>? query, SiteCaller caller)
    {
        Require(caller, SitePermissions.Admin);
        RequireExplorer();
        var (_, size, skip) = SiteValidation.PageParams(query);
        var page = await Store.ListDatasetsAsync(skip, size);
        return new JsonObject { ["items"] = Arr(page.Items.Select(d => (JsonNode?)DatasetJson(d))), ["total"] = page.Total };
    }

    public async Task<JsonObject> GetDatasetAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Admin);
        RequireExplorer();
        return DatasetJson(await RequireDatasetAsync(id));
    }

    /// <summary>The source exists (400 <c>unknown_source</c>) and this caller may query it, as the data explorer says (403 <c>source_forbidden</c>, the code of the reports plugin).</summary>
    private static void RequireSourceRight(IQdDataExplorerService explorer, string source, SiteCaller caller)
    {
        if (!explorer.Sources().Any(s => s.Name == source)) throw new SiteException($"the data explorer has no source {source}", 400, "source", "unknown_source");
        if (!explorer.CanQuery(caller.Explorer ?? new DataExplorerCaller(), source)) throw new SiteException($"you may not use the source \"{source}\"", 403, "source", "source_forbidden");
    }

    private DatasetRecord ReadDataset(JsonObject body, string id, SiteCaller caller, DatasetRecord? current = null)
    {
        var explorer = RequireExplorer();
        var sourceText = SiteValidation.Text(body, "source", 100, required: current == null || body["source"] != null);
        var source = string.IsNullOrEmpty(sourceText) ? current!.Source : sourceText;
        RequireSourceRight(explorer, source, caller);
        var fieldsRaw = body["fields"] == null && !body.ContainsKey("fields") ? (JsonNode?)(current == null ? null : new JsonArray(current.Fields.Select(f => (JsonNode?)new JsonObject { ["name"] = f.Name, ["label"] = f.Label, ["type"] = SiteFieldTypes.Name(f.Type) }).ToArray())) : body["fields"];
        if (fieldsRaw is not JsonArray list || list.Count < 1 || list.Count > SiteLimits.MaxDatasetFields)
            throw new SiteException($"fields must be a list of 1 to {SiteLimits.MaxDatasetFields} fields", 400, "fields");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var fields = new List<DatasetField>();
        for (var i = 0; i < list.Count; i++)
        {
            var at = $"fields[{i}]";
            if (list[i] is not JsonObject f) throw new SiteException($"{at} must be an object", 400, at);
            var name = SiteValidation.AsString(f["name"]) ?? "";
            if (!SiteDataConstants.FieldNamePattern.IsMatch(name) || !names.Add(name))
                throw new SiteException($"{at}.name must be a column name of letters, digits and _ starting with a letter (at most 64), not repeated", 400, $"{at}.name");
            if (SiteValidation.AsString(f["type"]) is not { } typeName || !SiteFieldTypes.TryParse(typeName, out var type))
                throw new SiteException($"{at}.type must be one of: {string.Join(", ", SiteFieldTypes.Names)}", 400, $"{at}.type");
            var labelNode = f["label"];
            var label = labelNode == null || SiteValidation.AsString(labelNode) == "" ? name : JsString(labelNode);
            if (label.Length > 100) label = label[..100];
            fields.Add(new DatasetField(name, label, type));
        }
        var keyField = current?.KeyField;
        if (body.ContainsKey("keyField"))
        {
            var raw = body["keyField"];
            if (raw != null && SiteValidation.AsString(raw) == null) throw new SiteException("keyField must be a field name or null", 400, "keyField");
            var text = SiteValidation.AsString(raw);
            keyField = string.IsNullOrEmpty(text) ? null : text;
        }
        if (keyField != null && !names.Contains(keyField)) throw new SiteException("keyField must be one of the fields", 400, "keyField");
        var nameText = SiteValidation.Text(body, "name", 100, required: current == null || body["name"] != null);
        var queryText = SiteValidation.Text(body, "query", 20000, required: current == null || body["query"] != null, keepWhitespace: true);
        var query = string.IsNullOrEmpty(queryText) ? null : SiteValidation.JsTrim(queryText);
        var now = Iso();
        return new DatasetRecord
        {
            Id = id, Name = string.IsNullOrEmpty(nameText) ? current!.Name : nameText, Source = source, Query = SingleStatement(string.IsNullOrEmpty(query) ? current!.Query : query),
            KeyField = keyField, Fields = fields, CreatedAt = current?.CreatedAt ?? now, UpdatedAt = now,
        };
    }

    /// <summary>A value as JavaScript's <c>String(value)</c> would write it (a label is a text; anything else is written out).</summary>
    private static string JsString(JsonNode? node) => SiteValidation.AsString(node) ?? node?.ToJsonString() ?? "";

    public async Task<JsonObject> CreateDatasetAsync(JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Admin);
        RequireExplorer();
        var id = SiteValidation.Text(body, "id", 64, required: true)!;
        if (!DatasetIdPattern.IsMatch(id)) throw new SiteException("id must be 1 to 32 characters from a-z, 0-9 and hyphens, starting with a letter or digit", 400, "id");
        var dataset = ReadDataset(body, id, caller);
        try
        {
            await Store.SaveDatasetAsync(dataset, true);
        }
        catch (SiteStoreConflictException)
        {
            throw new SiteException("a data set with this id exists already", 409, "id", "conflict");
        }
        await DataChangedAsync(SiteData.DatasetsSource, id);
        await AuditAsync("site.dataset.create", caller, $"dataset:{id}", $"Data set \"{dataset.Name}\" created", new());
        return DatasetJson(dataset);
    }

    public async Task<JsonObject> UpdateDatasetAsync(string id, JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Admin);
        RequireExplorer();
        var current = await RequireDatasetAsync(id);
        var dataset = ReadDataset(body, id, caller, current);
        await Store.SaveDatasetAsync(dataset, false);
        await DataChangedAsync(SiteData.DatasetsSource, id);
        await AuditAsync("site.dataset.update", caller, $"dataset:{id}", $"Data set \"{dataset.Name}\" changed", new());
        return DatasetJson(dataset);
    }

    public async Task DeleteDatasetAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Admin);
        RequireExplorer();
        var current = await RequireDatasetAsync(id);
        await Store.DeleteDatasetAsync(id);
        await DataChangedAsync(SiteData.DatasetsSource, id);
        await AuditAsync("site.dataset.delete", caller, $"dataset:{id}", $"Data set \"{current.Name}\" deleted", new());
    }

    /// <summary><c>POST /datasets/test</c> <c>{ source, query }</c>: the columns and the first 20 rows, to pick the fields of a data set.</summary>
    public async Task<JsonObject> TestDatasetAsync(JsonNode? bodyNode, SiteCaller caller)
    {
        var body = Body(bodyNode);
        Require(caller, SitePermissions.Admin);
        var explorer = RequireExplorer();
        var source = SiteValidation.Text(body, "source", 100, required: true)!;
        var query = SiteValidation.JsTrim(SiteValidation.Text(body, "query", 20000, required: true, keepWhitespace: true)!);
        if (query == "") throw new SiteException("query is required", 400, "query");
        RequireSourceRight(explorer, source, caller);
        try
        {
            var (columns, rows) = await Data.TestQueryAsync(source, SingleStatement(query), 20, default, caller.Explorer);
            return new JsonObject
            {
                ["columns"] = Arr(columns),
                ["rows"] = Arr(rows.Select(r =>
                {
                    var json = new JsonObject();
                    foreach (var (k, v) in r) json[k] = v switch { null => null, string s => s, bool b => b, double d => JsonValue.Create(d), int i => i, long l => l, _ => JsonValue.Create(v.ToString()) };
                    return (JsonNode?)json;
                })),
            };
        }
        catch (SiteSourceUnavailableException ex)
        {
            throw new SiteException(ex.Message, 400, "query", "query_failed");
        }
    }
}
