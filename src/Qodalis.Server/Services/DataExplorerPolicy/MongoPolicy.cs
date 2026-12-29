using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>The collections a Mongo query touches, or the error text of a shape the policy cannot read.</summary>
/// <param name="Collections">The collection names (the query's own first), or <c>null</c> with <paramref name="Error"/>.</param>
/// <param name="Error">The error text.</param>
internal sealed record MongoCollections(List<string>? Collections, string? Error);

/// <summary>The MongoDB checks: read-only, objects, masked fields, write estimates.</summary>
internal static class MongoPolicy
{
    internal const string ReadOnlyMessage =
        "Read-only source: only find, findOne, countDocuments, estimatedDocumentCount, distinct and aggregate are allowed";

    /// <summary>Whether a parsed value has a key <c>$out</c> or <c>$merge</c> at any depth.</summary>
    internal static bool HasWriteStage(JsonNode? value)
    {
        switch (value)
        {
            case JsonArray array:
                foreach (var item in array) if (HasWriteStage(item)) return true;
                return false;
            case JsonObject obj:
                foreach (var (key, v) in obj) if (key == "$out" || key == "$merge" || HasWriteStage(v)) return true;
                return false;
            default:
                return false;
        }
    }

    internal static bool HasWriteStage(IReadOnlyList<JsonNode?> args)
    {
        foreach (var item in args) if (HasWriteStage(item)) return true;
        return false;
    }

    /// <summary>
    /// Operators that run JavaScript on the server (<c>$where</c>, <c>$function</c>, <c>$accumulator</c>). They can burn CPU until
    /// <c>maxTimeMS</c>, and code a policy cannot read decides what they touch, so a source that only reads, or that limits the
    /// objects or columns it shows, refuses them.
    /// </summary>
    internal static readonly string[] ServerScriptOperators = ["$where", "$function", "$accumulator"];

    /// <summary>The first server-side JavaScript operator used as a key anywhere in a parsed value.</summary>
    internal static string? FindServerScript(JsonNode? value)
    {
        switch (value)
        {
            case JsonArray array:
                foreach (var item in array)
                {
                    var found = FindServerScript(item);
                    if (found is not null) return found;
                }
                return null;
            case JsonObject obj:
                foreach (var (key, v) in obj)
                {
                    if (ServerScriptOperators.Contains(key)) return key;
                    var found = FindServerScript(v);
                    if (found is not null) return found;
                }
                return null;
            default:
                return null;
        }
    }

    internal static string? FindServerScript(IReadOnlyList<JsonNode?> args)
    {
        foreach (var item in args)
        {
            var found = FindServerScript(item);
            if (found is not null) return found;
        }
        return null;
    }

    internal static string? ReadOnlyError(string query)
    {
        var parsed = MongoQueryParser.Parse(query);
        if (parsed.IsError) return parsed.Error;
        if (parsed.Query is MongoShowQuery) return null;
        var call = (MongoCallQuery)parsed.Query!;
        if (!MongoQueryParser.ReadOperations.Contains(call.Operation)) return ReadOnlyMessage;
        if (call.Operation == "aggregate" && HasWriteStage(call.Args)) return "Read-only source: $out and $merge are not allowed";
        var script = FindServerScript(call.Args);
        if (script is not null) return $"Read-only source: server-side JavaScript ({script}) is not allowed";
        return null;
    }

    /// <summary>Why a Mongo text reaches outside the read: it writes a collection (<c>$out</c>, <c>$merge</c>) or runs server-side JavaScript.</summary>
    internal static string? OutsideError(string query)
    {
        var parsed = MongoQueryParser.Parse(query);
        if (parsed.IsError || parsed.Query is not MongoCallQuery call) return null;
        if (call.Operation == "aggregate" && HasWriteStage(call.Args)) return "Read-only source: $out and $merge are not allowed";
        var script = FindServerScript(call.Args);
        return script is not null ? $"Read-only source: server-side JavaScript ({script}) is not allowed" : null;
    }

    /// <summary>The collection a stage value names: a string, or a document whose <paramref name="key"/> is one (<c>db</c> is another database: refused).</summary>
    internal static string? StageCollection(string stage, JsonNode? value, string key, List<string> output, bool optional)
    {
        if (value is JsonValue v && v.TryGetValue<string>(out var text))
        {
            output.Add(text);
            return null;
        }
        if (value is not JsonObject obj) return $"{stage} takes a collection name or a document";
        if (obj.ContainsKey("db")) return $"{stage} of another database is not allowed";
        var has = obj.TryGetPropertyValue(key, out var name);
        if (!has && optional) return null;
        if (name is JsonValue nv && nv.TryGetValue<string>(out var nameText))
        {
            output.Add(nameText);
            return null;
        }
        return $"{stage} needs a collection name as a string";
    }

    /// <summary>Walks a pipeline (an array of stages), collecting the collections its stages read or write; an error text for a shape it cannot read.</summary>
    internal static string? PipelineCollections(JsonNode? pipeline, List<string> output)
    {
        if (pipeline is not JsonArray stages) return "A pipeline is an array of stages";
        foreach (var stage in stages)
        {
            if (stage is not JsonObject doc) return "A pipeline stage is a document";
            if (doc.Count != 1) return "A pipeline stage has exactly one operator";
            var (name, value) = doc.First();
            string? error = null;
            switch (name)
            {
                case "$lookup":
                case "$graphLookup":
                    {
                        if (value is not JsonObject lookup) return $"{name} takes a document";
                        if (lookup.TryGetPropertyValue("from", out var from))
                        {
                            if (from is JsonValue fv && fv.TryGetValue<string>(out var fromName)) output.Add(fromName);
                            else return $"{name} needs 'from' as a string";
                        }
                        else if (name == "$graphLookup")
                        {
                            return $"{name} needs 'from'";
                        }
                        if (lookup.TryGetPropertyValue("pipeline", out var inner)) error = PipelineCollections(inner, output);
                        break;
                    }
                case "$unionWith":
                    {
                        error = StageCollection(name, value, "coll", output, true);
                        if (error is null && value is JsonObject union && union.TryGetPropertyValue("pipeline", out var inner)) error = PipelineCollections(inner, output);
                        break;
                    }
                case "$merge":
                    error = value is JsonObject merge && merge.TryGetPropertyValue("into", out var into)
                        ? StageCollection(name, into, "coll", output, false)
                        : StageCollection(name, value, "into", output, false);
                    break;
                case "$out":
                    error = StageCollection(name, value, "coll", output, false);
                    break;
                case "$facet":
                    {
                        if (value is not JsonObject facet) return $"{name} takes a document of pipelines";
                        foreach (var (_, branch) in facet)
                        {
                            error = PipelineCollections(branch, output);
                            if (error is not null) break;
                        }
                        break;
                    }
            }
            if (error is not null) return error;
        }
        return null;
    }

    /// <summary>
    /// The collections a parsed Mongo query touches: its own, and for <c>aggregate</c> every collection a stage reads or writes,
    /// found by walking the parsed pipeline (stages, <c>$lookup</c>/<c>$unionWith</c> pipelines and <c>$facet</c> branches at any depth):
    /// <c>$lookup.from</c>, <c>$graphLookup.from</c>, <c>$unionWith</c> (a string or <c>.coll</c>), <c>$merge.into</c> (a string or
    /// <c>.coll</c>) and <c>$out</c> (a string or <c>.coll</c>). Never read from the text, so a string that looks like a stage cannot
    /// hide one. An error when a stage has a shape the policy cannot read, a <c>from</c> that is not a string, or names another
    /// database (<c>db</c>).
    /// </summary>
    internal static MongoCollections QueryCollections(MongoQuery query)
    {
        if (query is not MongoCallQuery call) return new MongoCollections([], null);
        var collections = new List<string> { call.Collection };
        if (call.Operation == "aggregate")
        {
            var error = PipelineCollections(call.Args.Count > 0 ? call.Args[0] : null, collections);
            if (error is not null) return new MongoCollections(null, error);
        }
        return new MongoCollections(collections, null);
    }

    /// <summary>The collections of a Mongo text, or an error text; null when the text is not a query the reader accepts.</summary>
    internal static MongoCollections? ObjectsOrError(string query)
    {
        var parsed = MongoQueryParser.Parse(query);
        return parsed.IsError ? null : QueryCollections(parsed.Query!);
    }

    /// <summary>Why a Mongo text is refused on a source with <c>AllowedObjects</c>, <c>MaskColumns</c> or <c>DropColumns</c>: server-side JavaScript.</summary>
    internal static string? RestrictedError(string query)
    {
        var parsed = MongoQueryParser.Parse(query);
        if (parsed.IsError || parsed.Query is not MongoCallQuery call) return null;
        var script = FindServerScript(call.Args);
        return script is not null ? $"This source restricts objects or columns: server-side JavaScript ({script}) is not allowed" : null;
    }

    // ── Masked fields renamed (Mongo, Elasticsearch) ────────────────

    /// <summary>Operators that return the whole document, its fields under other names, or a field by a name built at run time, so a masked field leaves under a new key or by a name no text check can read.</summary>
    internal static readonly HashSet<string> RenamingOperators = new(StringComparer.Ordinal) { "$objectToArray", "$replaceRoot", "$replaceWith", "$getField", "$setField", "$unsetField" };

    /// <summary>Variables that hold the whole document.</summary>
    internal static readonly HashSet<string> RootVariables = new(StringComparer.Ordinal) { "ROOT", "CURRENT" };

    /// <summary>Document keys whose string value is a plain field name (no <c>$</c>).</summary>
    internal static readonly HashSet<string> FieldNameKeys = new(StringComparer.Ordinal) { "localField", "foreignField", "connectFromField", "connectToField", "field" };

    /// <summary>Operators that take a field name as a plain string.</summary>
    internal static readonly HashSet<string> FieldNameOperators = new(StringComparer.Ordinal) { "$unset" };

    /// <summary>Stages whose document keys name the fields they output or group by (a masked key there renames or reads it).</summary>
    internal static readonly HashSet<string> KeyedStages = new(StringComparer.Ordinal)
    {
        "$sort", "$group", "$project", "$addFields", "$set", "$bucket", "$bucketAuto", "$sortByCount", "$setWindowFields", "$fill", "$densify",
    };

    /// <summary><c>$field.path</c>, <c>$$ROOT.path</c>, <c>$$var.path</c> as the field path it reads; the root flag for the bare whole-document variables; neither for a string that is no path.</summary>
    internal static (string? Path, bool Root) PathOf(string text)
    {
        if (!text.StartsWith('$')) return (null, false);
        if (!text.StartsWith("$$", StringComparison.Ordinal)) return (text[1..], false);
        var dot = text.IndexOf('.');
        var variable = dot < 0 ? text[2..] : text[2..dot];
        if (RootVariables.Contains(variable)) return dot < 0 ? (null, true) : (text[(dot + 1)..], false);
        return dot < 0 ? (null, false) : (text[(dot + 1)..], false);
    }

    /// <summary>Walks a parsed Mongo value for strings that read a masked field (<c>'$email'</c>, <c>'$$ROOT'</c>, a plain field name where one is expected) and for the renaming operators.</summary>
    internal static string? FieldWalk(JsonNode? value, PatternSet patterns, int depth, bool plainName = false)
    {
        if (depth > Limits.MaxMaskWalkDepth) return Limits.MaskedRefusal("a query nested this deeply");
        switch (value)
        {
            case JsonValue v when v.TryGetValue<string>(out var text):
                {
                    if (plainName) return Patterns.FieldPathError(text.StartsWith('$') ? text[1..] : text, patterns);
                    var (path, root) = PathOf(text);
                    if (root) return Limits.MaskedRefusal($"{text} (it holds every field)");
                    if (path is null) return null;
                    return Patterns.FieldPathError(path, patterns);
                }
            case JsonArray array:
                foreach (var item in array)
                {
                    var error = FieldWalk(item, patterns, depth + 1, plainName);
                    if (error is not null) return error;
                }
                return null;
            case JsonObject obj:
                foreach (var (key, v) in obj)
                {
                    if (RenamingOperators.Contains(key)) return Limits.MaskedRefusal(key);
                    // `{$literal: '$email'}` is the text, not the field
                    if (key == "$literal") continue;
                    var isTextOrList = v is JsonArray || (v is JsonValue sv && sv.TryGetValue<string>(out _));
                    var error = FieldWalk(v, patterns, depth + 1, isTextOrList && (FieldNameKeys.Contains(key) || FieldNameOperators.Contains(key)));
                    if (error is not null) return error;
                }
                return null;
            default:
                return null;
        }
    }

    /// <summary>A key of a stage document that names a masked field (<c>{$group: {_id: null, email: {...}}}</c>), at any depth, keys that are operators left out.</summary>
    internal static string? MaskedKey(JsonNode? value, PatternSet patterns, int depth, bool plainPick)
    {
        if (depth > Limits.MaxMaskWalkDepth) return Limits.MaskedRefusal("a query nested this deeply");
        if (value is JsonArray array)
        {
            foreach (var item in array)
            {
                var error = MaskedKey(item, patterns, depth + 1, false);
                if (error is not null) return error;
            }
            return null;
        }
        if (value is not JsonObject obj) return null;
        foreach (var (key, v) in obj)
        {
            if (!key.StartsWith('$'))
            {
                // `$project: {email: 1}` only keeps the field under its own name: masked in the result like `SELECT email`
                var pick = plainPick && v is JsonValue pv && (pv.TryGetValue<double>(out _) || pv.TryGetValue<bool>(out _));
                var refused = Patterns.FieldPathError(key, patterns);
                if (refused is not null && !(pick && !Patterns.FieldPathTooLong(key))) return refused;
            }
            var inner = MaskedKey(v, patterns, depth + 1, false);
            if (inner is not null) return inner;
        }
        return null;
    }

    /// <summary>The stages of a pipeline, and of the pipelines inside <c>$facet</c>, <c>$lookup</c> and <c>$unionWith</c>: each checked for keys that name a masked field.</summary>
    internal static string? PipelineMask(JsonNode? pipeline, PatternSet patterns, int depth)
    {
        if (depth > Limits.MaxMaskWalkDepth) return Limits.MaskedRefusal("a query nested this deeply");
        if (pipeline is not JsonArray stages) return null;
        foreach (var stage in stages)
        {
            if (stage is not JsonObject doc) continue;
            foreach (var (name, v) in doc)
            {
                if (KeyedStages.Contains(name))
                {
                    var error = MaskedKey(v, patterns, depth + 1, name == "$project");
                    if (error is not null) return error;
                }
                else if (name == "$facet" && v is JsonObject facet)
                {
                    foreach (var (_, branch) in facet)
                    {
                        var error = PipelineMask(branch, patterns, depth + 1);
                        if (error is not null) return error;
                    }
                }
                else if ((name == "$lookup" || name == "$unionWith") && v is JsonObject inner)
                {
                    inner.TryGetPropertyValue("pipeline", out var innerPipeline);
                    var error = PipelineMask(innerPipeline, patterns, depth + 1);
                    if (error is not null) return error;
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Why a Mongo text is refused on a source with <c>MaskColumns</c> or <c>DropColumns</c>: it reads a masked field under another
    /// name than its own, which the mask by result key would not see. Read from the parsed query: <c>distinct</c> of a masked
    /// field; a string <c>$path</c>, <c>$$ROOT.path</c> or a plain field name (<c>localField</c>, <c>$getField</c>) that is or goes through a
    /// masked field; <c>$$ROOT</c>, <c>$$CURRENT</c>, <c>$objectToArray</c>, <c>$replaceRoot</c>, <c>$replaceWith</c>, which carry every field
    /// under a new name, and <c>$getField</c>, <c>$setField</c>, <c>$unsetField</c>, which take a field by a name that can be built at run
    /// time; a key naming a masked field in <c>$group</c>, <c>$project</c>, <c>$addFields</c>, <c>$set</c>, <c>$bucket</c>, <c>$bucketAuto</c>,
    /// <c>$sortByCount</c>, <c>$sort</c>, <c>$setWindowFields</c>, <c>$fill</c> and <c>$densify</c>, and a masked field in <c>.sort()</c> (also
    /// inside <c>$facet</c>, <c>$lookup</c> and <c>$unionWith</c> pipelines). Keys in a filter and a plain <c>{email: 1}</c> pick in
    /// <c>$project</c> or a find projection are left alone.
    /// </summary>
    internal static string? MaskError(DataExplorerProviderOptions options, string query)
    {
        var patterns = Patterns.ColumnPatternsOf(options).All;
        if (patterns.Size == 0) return null;
        var parsed = MongoQueryParser.Parse(query);
        // A text the reader cannot read is no query the policy can check
        if (parsed.IsError) return Limits.MaskedRefusal($"a query that cannot be read ({parsed.Error})");
        if (parsed.Query is not MongoCallQuery call) return null;
        if (call.Operation == "distinct")
        {
            var field = call.Args.Count > 0 ? call.Args[0] : null;
            if (!(field is JsonValue fv && fv.TryGetValue<string>(out var fieldName))) return Limits.MaskedRefusal("distinct of anything but a field name");
            var refused = Patterns.FieldPathError(fieldName, patterns);
            if (refused is not null) return refused;
        }
        // Ordering by a masked field tells its order (`ORDER BY email` is refused for SQL too)
        if (call.Sort is not null)
        {
            foreach (var (key, _) in call.Sort)
            {
                var refused = Patterns.FieldPathError(key, patterns);
                if (refused is not null) return refused;
            }
        }
        foreach (var arg in call.Args)
        {
            var error = FieldWalk(arg, patterns, 1);
            if (error is not null) return error;
        }
        return call.Operation == "aggregate" ? PipelineMask(call.Args.Count > 0 ? call.Args[0] : null, patterns, 0) : null;
    }

    internal static readonly HashSet<string> EstimatedOperations = new(StringComparer.Ordinal) { "updateOne", "updateMany", "deleteOne", "deleteMany" };

    private static bool IsPlainCollectionName(string name)
    {
        if (name.Length == 0 || !(JsText.IsAsciiLetter(name[0]) || name[0] == '_')) return false;
        foreach (var c in name) if (!JsText.IsWordChar(c)) return false;
        return true;
    }

    internal static DataExplorerWriteEstimate? WriteEstimate(string statement)
    {
        var parsed = MongoQueryParser.Parse(statement);
        if (parsed.IsError || parsed.Query is not MongoCallQuery call || !EstimatedOperations.Contains(call.Operation)) return null;
        var filter = (call.Args.Count > 0 ? call.Args[0] : null) ?? new JsonObject();
        if (filter is not JsonObject) return null;
        // An update that inserts when nothing matches touches a document the count does not show
        var options = call.Args.Count > 2 ? call.Args[2] : null;
        if (call.Operation.StartsWith("update", StringComparison.Ordinal) && options is JsonObject opts
            && opts.TryGetPropertyValue("upsert", out var upsert) && upsert is JsonValue uv && uv.TryGetValue<bool>(out var upsertValue) && upsertValue)
        {
            return null;
        }
        var collection = IsPlainCollectionName(call.Collection) ? $"db.{call.Collection}" : $"db.getCollection('{call.Collection}')";
        return new DataExplorerWriteEstimate(call.Collection, $"{collection}.countDocuments({RelaxedJson.Stringify(filter)})");
    }
}
