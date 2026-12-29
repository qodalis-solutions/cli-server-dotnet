using System.Text.Json.Nodes;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Tests;

/// <summary>The YAML core of the abstractions, used directly (the flows readers and writers are covered by the YAML vectors).</summary>
public class YamlCoreTests
{
    /// <summary>The smallest reader of a document kind: every document is read as JSON.</summary>
    private sealed class JsonReader : YamlTreeReader
    {
        public (List<JsonNode?> Values, List<YamlProblem> Errors) Run(string text, int maxBytes = 256 * 1024)
        {
            var values = ReadDocuments<Holder>(text, maxBytes, root => new Holder(ToJson(root)));
            return ([.. values.Select(v => v.Value)], DistinctErrors());
        }

        private sealed record Holder(JsonNode? Value);
    }

    private static (List<JsonNode?> Values, List<YamlProblem> Errors) Read(string text, int maxBytes = 256 * 1024) => new JsonReader().Run(text, maxBytes);

    private static List<string> Codes(string text) => [.. Read(text).Errors.Select(e => $"{e.Code}@{e.Line}:{e.Column}")];

    [Fact]
    public void TheSharedYamlCore_IsTheOneTheFlowsReaderUses()
    {
        var hex = YamlScalars.ResolvePlain("0x1F");
        Assert.Equal(PlainKind.Number, hex.Kind);
        Assert.Equal(31, (long)hex.Value!);
        Assert.False(YamlScalars.NeedsQuotes("2xx"));
        Assert.False(YamlScalars.NeedsQuotes("0 3 * * *"));
        Assert.True(YamlScalars.NeedsQuotes("* * * * *"));
    }

    [Fact]
    public void Reader_ReadsScalarsMapsAndListsByTheCoreRule()
    {
        var (values, errors) = Read("a: 1\nb: [x, true, null, 2.5]\nc:\n  d: \"1\"\n");
        Assert.Empty(errors);
        Assert.True(FlowExpression.DeepEqual(JsonNode.Parse("""{"a":1,"b":["x",true,null,2.5],"c":{"d":"1"}}"""), values.Single()));
    }

    [Fact]
    public void Reader_SeveralDocuments_AFaultInOneLeavesTheOthers()
    {
        var (values, errors) = Read("a: 1\n---\nb: &x 2\n---\nc: 3\n");
        Assert.Equal(2, values.Count);
        Assert.Equal(["yaml_unsupported@3:4"], errors.Select(e => $"{e.Code}@{e.Line}:{e.Column}"));
    }

    [Fact]
    public void Reader_RefusesAnchorsAliasesTagsMergeKeysAndDuplicateKeys_AtTheirPosition()
    {
        Assert.Equal(["yaml_unsupported@1:4"], Codes("a: &x 1\n"));
        Assert.Equal(["yaml_unsupported@2:4", "yaml_unsupported@1:4"], Codes("a: &x 1\nb: *x\n").OrderByDescending(c => c.Contains("@2")).ToList());
        Assert.Equal(["yaml_unsupported@1:4"], Codes("a: !!str 1\n"));
        Assert.Equal(["yaml_unsupported@2:1"], Codes("a: 1\n<<: {b: 2}\n"));
        Assert.Equal(["yaml_duplicate_key@2:1"], Codes("a: 1\na: 2\n"));
    }

    [Fact]
    public void Reader_AnAnchorOnAValueOfAFlowMap_IsReportedNotASyntaxError()
    {
        Assert.Equal(["yaml_unsupported@1:5"], Codes("{a: &x 1, b: 2}\n"));
    }

    [Fact]
    public void Reader_InfAndNanAreInvalidType_AndATabIsASyntaxError()
    {
        Assert.Equal(["invalid_type@1:4"], Codes("a: .inf\n"));
        Assert.Equal(["yaml_syntax"], Read("a:\n\t- 1\n").Errors.Select(e => e.Code));
    }

    [Fact]
    public void Reader_ATextOverTheLimitIsTooLarge_AtOneOne()
    {
        var (values, errors) = Read(new string('a', 2049), 2048);
        Assert.Empty(values);
        var error = Assert.Single(errors);
        Assert.Equal(("too_large", 1, 1, "a text is at most 2 KB"), (error.Code, error.Line, error.Column, error.Message));
    }

    [Fact]
    public void Reader_AByteOrderMarkIsSkipped_AndAnEmptyDocumentIsNothing()
    {
        var (values, errors) = Read("\ufeffa: 1\n---\n---\nb: 2\n");
        Assert.Empty(errors);
        Assert.Equal(2, values.Count);
    }

    [Fact]
    public void Writer_WritesKeysInTheOrderGiven_ScalarsQuotedWhereNeeded_ListsInFlowStyle_AndTextBlocks()
    {
        var doc = new YamlOrdered();
        doc.Set("name", "daily");
        doc.Set("when", "* * * * *");
        doc.Set("flag", "yes");
        doc.Set("n", 3);
        doc.Set("tags", JsonNode.Parse("""["a","b c","d,e"]"""));
        doc.Set("empty", new JsonObject());
        doc.Set("text", "line 1\nline 2\n");
        var run = new YamlOrdered();
        run.Set("type", "http");
        run.Set("headers", JsonNode.Parse("""{"x-a":"1"}"""));
        doc.Set("run", run);
        doc.Set("list", JsonNode.Parse("""[{"a":1,"b":[1]},{}]"""));
        const string expected =
            "name: daily\n" +
            "when: \"* * * * *\"\n" +
            "flag: \"yes\"\n" +
            "n: 3\n" +
            "tags: [a, b c, \"d,e\"]\n" +
            "empty: {}\n" +
            "text: |\n" +
            "  line 1\n" +
            "  line 2\n" +
            "run:\n" +
            "  type: http\n" +
            "  headers:\n" +
            "    x-a: \"1\"\n" +
            "list:\n" +
            "  - a: 1\n" +
            "    b: [1]\n" +
            "  - {}\n";
        Assert.Equal(expected, YamlWriterCore.WriteDocuments([doc]));
    }

    [Fact]
    public void Writer_SeveralDocumentsAreSeparatedByThreeDashes_AndEveryWriteReadsBack()
    {
        var a = new YamlOrdered();
        a.Set("name", "a");
        a.Set("s", "tab\there \"q\" \\");
        var b = new YamlOrdered();
        b.Set("name", "b");
        b.Set("s", "0x1F");
        var text = YamlWriterCore.WriteDocuments([a, b]);
        Assert.Contains("\n---\n", text);
        var (values, errors) = Read(text);
        Assert.Empty(errors);
        Assert.Equal("tab\there \"q\" \\", (string)values[0]!["s"]!);
        Assert.Equal("0x1F", (string)values[1]!["s"]!);
    }
}
