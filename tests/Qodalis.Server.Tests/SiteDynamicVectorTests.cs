using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Plugin.Site;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The site engine's shared vectors of the dynamic data (<c>site-vectors/data/*</c>, <c>markdown-lite.json</c>, <c>template/*</c>, copied by
/// <c>scripts/sync-site-engine.sh</c>, never edited here): every case runs against the C# ports (<see cref="SiteDynamicData"/>,
/// <see cref="SiteFormat"/>, <see cref="SiteMarkdownLite"/>, <see cref="SiteTemplate"/>).
/// <c>render/*.json</c> (hashes of whole built sites) cannot be reproduced here: the plugin never runs the engine and the vectors do not carry
/// the files, only their hashes; the test only checks they are there and well formed.
/// </summary>
public class SiteDynamicVectorTests
{
    // ---------------------------------------------------------------- loading

    private static readonly Regex SurrogateEscape = new(@"\\u([dD][89abAB][0-9a-fA-F]{2})\\u([dD][c-fC-F][0-9a-fA-F]{2})|\\u([dD][89a-fA-F][0-9a-fA-F]{2})", RegexOptions.CultureInvariant);

    /// <summary>
    /// Reads a vector file. A JSON escape of a lone surrogate (<c>\ud800</c>) cannot be read as a string from a parsed document in .NET, so each one is
    /// swapped for a private-use pair (U+F0000 + offset) before parsing and swapped back in every string afterwards.
    /// </summary>
    private static JsonArray Load(string resource)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"site-vectors.{resource}.json")
            ?? throw new InvalidOperationException($"missing vector file {resource}");
        using var reader = new StreamReader(stream);
        var text = SurrogateEscape.Replace(reader.ReadToEnd(), m =>
            m.Groups[3].Success ? char.ConvertFromUtf32(0xF0000 + (Convert.ToInt32(m.Groups[3].Value, 16) - 0xD800)) : m.Value);
        return (JsonArray)Restore(SiteDocuments.Parse(text))!;
    }

    private static string RestoreText(string s)
    {
        if (!s.Any(char.IsHighSurrogate)) return s;
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                var cp = char.ConvertToUtf32(s[i], s[i + 1]);
                if (cp is >= 0xF0000 and < 0xF0000 + 0x800) { sb.Append((char)(0xD800 + (cp - 0xF0000))); i++; continue; }
            }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }

    private static JsonNode? Restore(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
            {
                var copy = new JsonObject();
                foreach (var (key, value) in o) copy[key] = Restore(value);
                return copy;
            }
            case JsonArray a:
                return new JsonArray(a.Select(Restore).ToArray());
            case JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String:
                return JsonValue.Create(RestoreText(v.GetValue<string>()));
            default:
                return n?.DeepClone();
        }
    }

    public static IEnumerable<object[]> Cases(string resource) =>
        Load(resource).Select((c, i) => new object[] { resource, i, ((JsonObject)c!)["name"]!.GetValue<string>() });

    public static IEnumerable<object[]> QueryCases() => Cases("data.query");
    public static IEnumerable<object[]> NumberCases() => Cases("data.numbers");
    public static IEnumerable<object[]> DateCases() => Cases("data.dates");
    public static IEnumerable<object[]> SegmentCases() => Cases("data.segments");
    public static IEnumerable<object[]> MarkdownCases() => Cases("markdown-lite");
    public static IEnumerable<object[]> TemplateCases() =>
        new[] { "regions", "tokens", "pager", "item", "security" }.SelectMany(f => Cases($"template.{f}"));

    private static JsonObject CaseOf(string resource, int index) => (JsonObject)Load(resource)[index]!;

    private static double Dbl(JsonNode n) => double.Parse(n.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>A comparable text of a JSON tree: numbers as <see cref="SiteFormat.FormatNumber"/>, strings as they are (a lone surrogate cannot be serialized).</summary>
    private static string Canon(JsonNode? n) => n switch
    {
        null => "null",
        JsonObject o => "{" + string.Join(",", o.Select(kv => $"\"{kv.Key}\":{Canon(kv.Value)}")) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canon)) + "]",
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.Number => SiteFormat.FormatNumber(Dbl(v)),
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => "\"" + v.GetValue<string>() + "\"",
        _ => n.ToJsonString(),
    };

    // ---------------------------------------------------------------- counts

    [Theory]
    [InlineData("data.query", 90)]
    [InlineData("data.numbers", 34)]
    [InlineData("data.dates", 63)]
    [InlineData("data.segments", 19)]
    [InlineData("markdown-lite", 143)]
    [InlineData("template.regions", 40)]
    [InlineData("template.tokens", 94)]
    [InlineData("template.pager", 33)]
    [InlineData("template.item", 16)]
    [InlineData("template.security", 22)]
    public void The_vector_files_are_all_there(string resource, int count) => Assert.Equal(count, Load(resource).Count);

    // ---------------------------------------------------------------- data

    private static SiteQueryOptions Options(JsonObject o) => new()
    {
        Filters = o["filters"] is JsonArray fa
            ? fa.Select(f => new SiteDataFilter(f!["field"]!.GetValue<string>(), f["op"]!.GetValue<string>(), f["value"]?.GetValue<string>())).ToList()
            : null,
        Sort = o["sort"] is JsonObject s ? new SiteDataSort(s["field"]!.GetValue<string>(), s["dir"]!.GetValue<string>()) : null,
        Skip = o["skip"] is { } sk ? Dbl(sk) : null,
        Take = o["take"] is { } tk ? Dbl(tk) : null,
        Fields = o["fields"] is JsonArray fl ? fl.Select(x => x!.GetValue<string>()).ToList() : null,
    };

    [Theory]
    [MemberData(nameof(QueryCases))]
    public void QueryRows_vector(string resource, int index, string name)
    {
        var c = CaseOf(resource, index);
        var rows = ((JsonArray)c["rows"]!).Select(r => r as JsonObject).ToList();
        var result = SiteDynamicData.QueryRows(rows, Options((JsonObject)c["options"]!));
        Assert.Equal((int)Dbl(c["total"]!), result.Total);
        Assert.Equal(Canon(c["items"]), "[" + string.Join(",", result.Items.Select(i => Canon(i))) + "]");
    }

    [Fact]
    public void QueryRows_does_not_change_its_input()
    {
        var rows = new List<JsonObject?> { new() { ["a"] = 2 }, new() { ["a"] = 1 } };
        var before = Canon(new JsonArray(rows.Select(r => (JsonNode?)r!.DeepClone()).ToArray()));
        SiteDynamicData.QueryRows(rows, new SiteQueryOptions
        {
            Sort = new SiteDataSort("a", "asc"),
            Filters = [new SiteDataFilter("a", "gt", "0")],
            Fields = ["a"],
        });
        Assert.Equal(before, Canon(new JsonArray(rows.Select(r => (JsonNode?)r!.DeepClone()).ToArray())));
    }

    [Theory]
    [MemberData(nameof(NumberCases))]
    public void FormatNumber_vector(string resource, int index, string name)
    {
        var c = CaseOf(resource, index);
        var text = c["text"]!.GetValue<string>();
        Assert.Equal(text, SiteFormat.FormatNumber(Dbl(c["value"]!)));
        if (c["json"] is { } json) Assert.Equal(text, SiteFormat.FormatNumber(double.Parse(json.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void FormatNumber_of_a_number_that_is_not_finite_is_empty()
    {
        Assert.Equal("", SiteFormat.FormatNumber(double.PositiveInfinity));
        Assert.Equal("", SiteFormat.FormatNumber(double.NaN));
        Assert.Equal("0", SiteFormat.FormatNumber(-0.0));
    }

    [Theory]
    [MemberData(nameof(DateCases))]
    public void FormatDate_vector(string resource, int index, string name)
    {
        var c = CaseOf(resource, index);
        // A months list with an entry that is not text is not 12 names (English): a typed list cannot hold it, so the harness passes none.
        var months = c["months"] is JsonArray m && m.All(x => x is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String)
            ? m.Select(x => x!.GetValue<string>()).ToList()
            : null;
        Assert.Equal(c["text"]?.GetValue<string>(), SiteFormat.FormatDate(c["value"]!.GetValue<string>(), months));
    }

    [Theory]
    [MemberData(nameof(SegmentCases))]
    public void EncodeSegment_vector(string resource, int index, string name)
    {
        var c = CaseOf(resource, index);
        Assert.Equal(c["text"]!.GetValue<string>(), SiteFormat.EncodeSegment(c["value"]!.GetValue<string>()));
    }

    // ---------------------------------------------------------------- markdown-lite and templates

    [Theory]
    [MemberData(nameof(MarkdownCases))]
    public void RenderMarkdownLite_vector(string resource, int index, string name)
    {
        var c = CaseOf(resource, index);
        Assert.Equal(c["html"]!.GetValue<string>(), SiteMarkdownLite.Render(c["markdown"]!.GetValue<string>()));
    }

    [Theory]
    [MemberData(nameof(TemplateCases))]
    public void FillTemplate_vector(string resource, int index, string name)
    {
        var c = CaseOf(resource, index);
        var context = (JsonObject)c["context"]!;
        var collections = context["collections"] as JsonObject;
        var fill = new SiteFillContext
        {
            Rows = id =>
            {
                if (collections == null || !collections.TryGetPropertyValue(id, out var set) || set is not JsonObject so) return null;
                return new SiteRowSet(
                    ((JsonArray)so["rows"]!).Select(r => r as JsonObject).ToList(),
                    ((JsonArray)so["fields"]!).Select(f => f!.GetValue<string>()).ToList());
            },
            Row = context["row"] as JsonObject,
            Page = context["page"] is { } p ? Dbl(p) : 1,
            Url = context["url"]?.GetValue<string>(),
        };
        Assert.Equal(c["output"]!.GetValue<string>(), SiteTemplate.Fill(c["html"]!.GetValue<string>(), fill));
    }

    [Fact]
    public void FillTemplate_without_a_context_leaves_a_file_without_regions_as_it_is() =>
        Assert.Equal("<p>{{title}}</p>", SiteTemplate.Fill("<p>{{title}}</p>"));

    // ---------------------------------------------------------------- linear time

    [Theory]
    [InlineData("[")]
    [InlineData("![")]
    [InlineData("[a](")]
    [InlineData("a    b")]
    [InlineData("`")]
    [InlineData("*")]
    [InlineData("**x")]
    [InlineData("\n")]
    public void A_megabyte_of_hostile_text_is_rendered_in_linear_time(string unit)
    {
        var text = string.Concat(Enumerable.Repeat(unit.Replace("\\n", "\n"), 1_000_000 / unit.Length));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        SiteMarkdownLite.Render(text);
        SiteTemplate.PlainTextHtml(text);
        var row = new System.Text.Json.Nodes.JsonObject { ["v"] = text };
        SiteTemplate.Fill("<!--qs:item {}-->{{v|md}}{{v|text}}", new SiteFillContext { Row = row });
        Assert.True(watch.ElapsedMilliseconds < 3000, $"took {watch.ElapsedMilliseconds} ms");
    }

    // ---------------------------------------------------------------- render vectors (not reproducible here)

    [Theory]
    [InlineData("minimal")]
    [InlineData("all-blocks")]
    [InlineData("prefixed")]
    [InlineData("non-indexable")]
    [InlineData("dynamic")]
    [InlineData("dynamic-root")]
    [InlineData("parts")]
    [InlineData("designs")]
    public void Render_vectors_are_there_and_well_formed(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"site-vectors.render.{name}.json")!;
        using var reader = new StreamReader(stream);
        var vector = (JsonObject)SiteDocuments.Parse(reader.ReadToEnd())!;
        Assert.NotNull(vector["bundle"]);
        var files = (JsonObject)vector["files"]!;
        Assert.NotEmpty(files);
        foreach (var (path, hash) in files)
        {
            Assert.StartsWith("/", path);
            Assert.Matches("^[0-9a-f]{64}$", hash!.GetValue<string>());
        }
    }
}
