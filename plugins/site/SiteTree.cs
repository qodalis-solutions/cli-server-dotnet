using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Site;

/// <summary>Walks parsed documents (pages, parts): structure, never the text of their JSON (a text that looks like JSON is never a block, a binding or a link).</summary>
public static class SiteTree
{
    /// <summary>Calls <paramref name="visit"/> for every block in the documents (any depth: the <c>blocks</c> and <c>children</c> lists of the trees).</summary>
    public static void ForEachBlock(JsonNode? documents, Action<JsonObject> visit)
    {
        void Walk(JsonNode? node, int depth)
        {
            if (depth > 200 || node == null) return;
            if (node is JsonArray list)
            {
                foreach (var item in list) Walk(item, depth + 1);
                return;
            }
            if (node is not JsonObject obj) return;
            foreach (var (key, value) in obj)
            {
                if ((key == "blocks" || key == "children") && value is JsonArray blocks)
                    foreach (var block in blocks.OfType<JsonObject>())
                        if (SiteValidation.AsString(block["type"]) != null) visit(block);
                Walk(value, depth + 1);
            }
        }
        Walk(documents, 0);
    }

    /// <summary>The types of the blocks in the documents.</summary>
    public static HashSet<string> BlockTypesOf(JsonNode? documents)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        ForEachBlock(documents, b => found.Add(SiteValidation.AsString(b["type"])!));
        return found;
    }

    /// <summary>Whether an object anywhere in the tree (never in a text) satisfies <paramref name="test"/>.</summary>
    public static bool TreeHas(JsonNode? node, Func<JsonObject, bool> test, int depth = 0)
    {
        if (depth > 200 || node == null) return false;
        if (node is JsonArray list) return list.Any(x => TreeHas(x, test, depth + 1));
        if (node is not JsonObject o) return false;
        return test(o) || o.Any(kv => TreeHas(kv.Value, test, depth + 1));
    }

    /// <summary>A binding to the text <paramref name="name"/> (<c>{ "bind": { "text": name } }</c>) anywhere in the tree.</summary>
    public static bool HasTextBinding(JsonNode? node, string name) =>
        TreeHas(node, o => o["bind"] is JsonObject b && SiteValidation.AsString(b["text"]) == name);
}
