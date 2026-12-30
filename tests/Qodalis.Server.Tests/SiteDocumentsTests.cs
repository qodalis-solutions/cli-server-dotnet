using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>What the shared vectors cannot hold: the size limit, odd inputs, deep nesting, parsing.</summary>
public class SiteDocumentsTests
{
    private static readonly SiteCatalog Catalog = SiteCatalog.Load();

    private static List<(string, string)> Errors(JsonNode? doc) =>
        SiteDocuments.Validate(doc, Catalog).Select(e => (e.Path, e.Code)).ToList();

    private static JsonNode Doc(string json) => SiteDocuments.Parse(json)!;

    [Fact]
    public void The_embedded_catalogue_and_engine_version_load()
    {
        Assert.Equal(38, Catalog.Blocks.Count);
        Assert.Matches(@"^\d+\.\d+\.\d+", SiteCatalog.EngineVersion());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("7")]
    [InlineData("true")]
    public void A_document_that_is_not_an_object_is_invalid(string json) =>
        Assert.Equal([("", "invalid_document")], Errors(Doc(json)));

    [Fact]
    public void A_null_document_is_invalid() => Assert.Equal([("", "invalid_document")], Errors(null));

    [Fact]
    public void Normalize_returns_a_non_object_as_it_is() => Assert.Null(SiteDocuments.Normalize(null, Catalog));

    [Fact]
    public void Version_one_in_any_number_spelling_is_accepted()
    {
        Assert.Empty(Errors(Doc("{\"version\":1.0,\"blocks\":[]}")));
        Assert.Empty(Errors(Doc("{\"version\":1e0,\"blocks\":[]}")));
        Assert.Equal([("version", "invalid_document")], Errors(Doc("{\"version\":null,\"blocks\":[]}")));
    }

    [Fact]
    public void A_null_hideOn_or_children_is_present_and_has_the_wrong_type()
    {
        var doc = Doc("{\"version\":1,\"blocks\":[{\"id\":\"a\",\"type\":\"spacer\",\"settings\":{},\"hideOn\":null,\"children\":null}]}");
        Assert.Equal([("blocks[0].hideOn", "invalid_type"), ("blocks[0].children", "invalid_type")], Errors(doc));
    }

    private static string DocOfSize(int textLength)
    {
        // one richText block whose body is a markdown field (20000 max), so the size comes from many blocks of 10000 characters
        var blocks = new StringBuilder();
        var body = new string('a', textLength);
        var n = 0;
        // 19 blocks of 20000 characters stay below 500 blocks and each is valid
        for (var i = 0; i < 20; i++)
        {
            if (i > 0) blocks.Append(',');
            blocks.Append($"{{\"id\":\"b{i}\",\"type\":\"richText\",\"settings\":{{\"body\":\"{body}\"}}}}");
            n++;
        }
        return $"{{\"version\":1,\"blocks\":[{blocks}]}}";
    }

    [Fact]
    public void A_document_over_512_KB_is_too_long_at_the_root()
    {
        var doc = Doc(DocOfSize(20000));
        // 20 blocks of 20000 characters: about 400 KB, still fine
        Assert.Empty(Errors(doc));
        var big = (JsonObject)Doc(DocOfSize(20000));
        var blocks = (JsonArray)big["blocks"]!;
        for (var i = 20; i < 30; i++)
            blocks.Add(Doc($"{{\"id\":\"b{i}\",\"type\":\"richText\",\"settings\":{{\"body\":\"{new string('a', 20000)}\"}}}}"));
        Assert.True(Encoding.UTF8.GetByteCount(big.ToJsonString()) > 512 * 1024);
        Assert.Equal([("", "too_long")], Errors(big));
    }

    [Fact]
    public void The_size_is_measured_in_utf8_bytes_of_the_compact_relaxed_json_at_the_exact_limit()
    {
        // pad a spacer-less document's unknown key so the compact JSON is exactly the limit, then one byte more
        string Make(int pad) => $"{{\"version\":1,\"blocks\":[],\"x\":\"{new string('é', pad)}\"}}";
        var baseBytes = Encoding.UTF8.GetByteCount(Make(0));
        var pad = (512 * 1024 - baseBytes) / 2; // each é is 2 bytes
        var atLimit = Doc(Make(pad));
        Assert.Equal(512 * 1024, Encoding.UTF8.GetByteCount(atLimit.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })));
        Assert.Empty(Errors(atLimit));
        Assert.Equal([("", "too_long")], Errors(Doc(Make(pad + 1))));
    }

    [Fact]
    public void Compact_size_equals_the_serialized_size()
    {
        var doc = Doc("{\"version\":1,\"blocks\":[{\"id\":\"a\",\"type\":\"heading\",\"settings\":{\"text\":\"Tom & <Jerry> \\\"q\\\" \\n é 😀 \\u0001\"}}],\"n\":[1,2.5,-3e2,true,null,{}]}");
        var expected = Encoding.UTF8.GetByteCount(doc.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.Equal(expected, SiteDocuments.CompactSize(doc, long.MaxValue));
    }

    [Fact]
    public void Very_deep_block_nesting_is_stopped_by_too_deep_without_a_stack_overflow()
    {
        const int depth = 250;
        var json = new StringBuilder("{\"version\":1,\"blocks\":[");
        for (var i = 0; i < depth; i++) json.Append($"{{\"id\":\"s{i}\",\"type\":\"section\",\"settings\":{{}},\"children\":[");
        json.Append("{\"id\":\"leaf\",\"type\":\"spacer\",\"settings\":{}}");
        for (var i = 0; i < depth; i++) json.Append("]}");
        json.Append("]}");
        var doc = SiteDocuments.Parse(json.ToString(), maxDepth: 100_000)!;
        // sections inside sections are not allowed either; the first problems are reported and the walk ends at depth 6
        var errors = SiteDocuments.Validate(doc, Catalog);
        Assert.Contains(errors, e => e.Code == "too_deep" && e.Path == "blocks[0]" + string.Concat(Enumerable.Repeat(".children[0]", 5)) + ".children");
        Assert.True(errors.Count < 10);
        // normalization and the block count do not recurse either
        var normalized = SiteDocuments.Normalize(doc, Catalog);
        Assert.NotNull(normalized);
        Assert.Equal(depth + 1, CountDeep(normalized!));
    }

    private static int CountDeep(JsonNode doc)
    {
        var n = 0;
        var node = ((JsonArray)doc["blocks"]!)[0] as JsonObject;
        while (node != null) { n++; node = (node["children"] as JsonArray)?.FirstOrDefault() as JsonObject; }
        return n;
    }

    [Fact]
    public void A_thousand_nested_blocks_are_too_many_blocks_and_nothing_overflows()
    {
        const int depth = 3000;
        var json = new StringBuilder("{\"version\":1,\"blocks\":[");
        for (var i = 0; i < depth; i++) json.Append($"{{\"id\":\"s{i}\",\"type\":\"section\",\"settings\":{{}},\"children\":[");
        for (var i = 0; i < depth; i++) json.Append("]}");
        json.Append("]}");
        var doc = SiteDocuments.Parse(json.ToString(), maxDepth: 100_000)!;
        Assert.Equal([("blocks", "too_many_blocks")], Errors(doc));
        Assert.NotNull(SiteDocuments.Normalize(doc, Catalog));
    }

    [Fact]
    public void Very_deep_values_inside_settings_do_not_overflow()
    {
        var deep = new StringBuilder();
        for (var i = 0; i < 5000; i++) deep.Append('[');
        for (var i = 0; i < 5000; i++) deep.Append(']');
        var doc = SiteDocuments.Parse($"{{\"version\":1,\"blocks\":[{{\"id\":\"a\",\"type\":\"heading\",\"settings\":{{\"text\":\"Hi\",\"link\":{{\"type\":\"url\",\"url\":\"/\",\"junk\":{deep}}}}}}}]}}", 100_000)!;
        Assert.NotNull(SiteDocuments.Normalize(doc, Catalog));
        Assert.Empty(Errors(doc));
    }

    [Fact]
    public void Parse_refuses_nesting_beyond_its_max_depth()
    {
        var json = new string('[', 200) + new string(']', 200);
        Assert.ThrowsAny<JsonException>(() => SiteDocuments.Parse(json, maxDepth: 100));
        Assert.NotNull(SiteDocuments.Parse(json, maxDepth: 300));
    }

    [Fact]
    public void Parse_keeps_proto_as_an_ordinary_property_and_the_last_duplicate_key_wins()
    {
        var doc = (JsonObject)Doc("{\"__proto__\":{\"x\":1},\"a\":1,\"a\":2}")!;
        Assert.True(doc.ContainsKey("__proto__"));
        Assert.Equal(2, doc["a"]!.GetValue<int>());
        Assert.Equal(2, doc.Count);
        Assert.Equal(["__proto__", "a"], doc.Select(p => p.Key).ToArray());
    }

    [Fact]
    public void Numbers_beyond_a_double_are_not_finite_and_true_is_not_a_number()
    {
        var catalog = SiteCatalog.Parse("{\"version\":1,\"blocks\":[{\"type\":\"t\",\"title\":\"T\",\"category\":\"content\",\"fields\":[{\"name\":\"n\",\"label\":\"N\",\"type\":\"number\"}]}]}");
        List<(string, string)> Run(string value) => SiteDocuments.Validate(
            Doc($"{{\"version\":1,\"blocks\":[{{\"id\":\"a\",\"type\":\"t\",\"settings\":{{\"n\":{value}}}}}]}}"), catalog).Select(e => (e.Path, e.Code)).ToList();
        Assert.Equal([("blocks[0].settings.n", "invalid_type")], Run("1e999"));
        Assert.Equal([("blocks[0].settings.n", "invalid_type")], Run("true"));
        Assert.Empty(Run("-0.5"));
    }

    [Fact]
    public void Normalize_does_not_change_its_input()
    {
        var doc = Doc("{\"version\":1,\"blocks\":[{\"id\":\"a\",\"type\":\"spacer\",\"settings\":{\"size\":\"sma\\u0000ll\",\"extra\":1}}]}");
        var before = doc.ToJsonString();
        var normalized = SiteDocuments.Normalize(doc, Catalog)!;
        Assert.Equal(before, doc.ToJsonString());
        Assert.Equal("small", normalized["blocks"]![0]!["settings"]!["size"]!.GetValue<string>());
        Assert.Empty(Errors(normalized));
    }

    [Fact]
    public void Block_count_includes_nested_blocks_and_stops_the_check()
    {
        var kids = string.Join(",", Enumerable.Range(0, 500).Select(i => $"{{\"id\":\"k{i}\",\"type\":\"spacer\",\"settings\":{{}}}}"));
        var doc = Doc($"{{\"version\":1,\"blocks\":[{{\"id\":\"s\",\"type\":\"section\",\"settings\":{{}},\"children\":[{kids}]}}]}}");
        Assert.Equal([("blocks", "too_many_blocks")], Errors(doc));
    }
}
