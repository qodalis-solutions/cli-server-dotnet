using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Output;
using Qodalis.Server.Models;

namespace Qodalis.Server.Tests;

/// <summary>
/// Server output v2: the shared vectors (web-cli <c>docs/superpowers/specs/2026-12-03-server-output-v2-vectors.json</c>,
/// copied to <c>fixtures/output-v2/vectors.json</c>) that the Node and Python servers run too.
/// </summary>
public class OutputV2VectorTests
{
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowOutOfOrderMetadataProperties = true,
    };

    private static readonly JsonElement Vectors = LoadVectors();

    private static JsonElement LoadVectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "output-v2", "vectors.json");
        return JsonDocument.Parse(File.ReadAllText(path)).RootElement.Clone();
    }

    public static IEnumerable<object[]> Cells() =>
        Vectors.GetProperty("cells").EnumerateArray().Select((c, i) => new object[] { i, c.GetProperty("type").GetString()! });

    public static IEnumerable<object[]> Downgrades() =>
        Vectors.GetProperty("downgrade").EnumerateArray().Select(c => new object[] { c.GetProperty("name").GetString()! });

    internal static string Serialize(IEnumerable<CliServerOutput> blocks) =>
        JsonSerializer.Serialize(blocks.ToList(), Json);

    internal static void AssertJsonEqual(JsonNode? expected, string actualJson)
    {
        var actual = JsonNode.Parse(actualJson);
        Assert.True(JsonNode.DeepEquals(expected, actual),
            $"Expected:\n{expected?.ToJsonString()}\nActual:\n{actual?.ToJsonString()}");
    }

    [Fact]
    public void VectorsCopy_MatchesTheSpec_WhenWebCliIsCheckedOut()
    {
        // tests/Qodalis.Server.Tests/bin/<config>/<tfm>/ -> the workspace root holds web-cli next to server-dotnet
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Qodalis.Server.sln"))) dir = dir.Parent;
        var spec = dir?.Parent == null
            ? null
            : Path.Combine(dir.Parent.FullName, "web-cli", "docs", "superpowers", "specs", "2026-12-03-server-output-v2-vectors.json");
        if (spec == null || !File.Exists(spec)) return; // CI checks out this repo alone

        var copy = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "output-v2", "vectors.json")));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(spec)), copy),
            "tests/Qodalis.Server.Tests/fixtures/output-v2/vectors.json differs from web-cli's vectors: copy it again");
    }

    [Theory]
    [MemberData(nameof(Cells))]
    public void FormatCell_MatchesTheVectors(int index, string type)
    {
        var cell = Vectors.GetProperty("cells")[index];
        Assert.Equal(cell.GetProperty("plain").GetString(), CliOutputFormat.FormatCell(type, cell.GetProperty("value")));
    }

    [Theory]
    [MemberData(nameof(Cells))]
    public void FormatCell_GivesTheSameText_ForClrValues(int index, string type)
    {
        var cell = Vectors.GetProperty("cells")[index];
        var clr = CliOutputFormat.Normalize(cell.GetProperty("value"));
        Assert.Equal(cell.GetProperty("plain").GetString(), CliOutputFormat.FormatCell(type, clr));
    }

    [Theory]
    [InlineData(42, "42")]
    [InlineData(42.0, "42")]
    [InlineData(1234.5, "1234.5")]
    [InlineData(0.000001, "0.000001")]
    [InlineData(1e-7, "1e-7")]
    [InlineData(1e21, "1e+21")]
    [InlineData(123456789012345680000.0, "123456789012345680000")]
    [InlineData(-2.5, "-2.5")]
    public void Numbers_AreWrittenLikeJson(double value, string plain) =>
        Assert.Equal(plain, CliOutputFormat.FormatCell(CliColumnTypes.Number, value));

    [Fact]
    public void Numbers_OfEveryClrType_AreWrittenLikeJson()
    {
        Assert.Equal("42", CliOutputFormat.FormatCell("number", 42));
        Assert.Equal("42", CliOutputFormat.FormatCell("number", 42L));
        Assert.Equal("42", CliOutputFormat.FormatCell("number", 42.0m));
        Assert.Equal("1234.5", CliOutputFormat.FormatCell("number", 1234.50m));
        Assert.Equal("1.5", CliOutputFormat.FormatCell("number", 1.5f));
        Assert.Equal("1.0 KB", CliOutputFormat.FormatCell("bytes", 1024L));
        Assert.Equal("1.9 KB", CliOutputFormat.FormatCell("bytes", 2047)); // 1.999 truncated, not rounded
        Assert.Equal("59.9 s", CliOutputFormat.FormatCell("duration", 59999)); // truncated, not rounded
        Assert.Equal("250 ms", CliOutputFormat.FormatCell("duration", 250.9)); // floored
    }

    [Fact]
    public void Numbers_SerializeWithoutADecimalPoint()
    {
        var output = new CliCollectingOutput();
        output.Table(new object?[][] { [42, 42.0, 42.0m, 1.5, TimeSpan.FromSeconds(2)] },
            [Col.Number("A"), Col.Number("B"), Col.Number("C"), Col.Number("D"), Col.Duration("E")]);
        output.KeyValue([new KeyValuePair<string, object?>("Size", CliTyped.Bytes(1024)), new KeyValuePair<string, object?>("N", CliTyped.Number(7.0))]);

        var json = Serialize(output.Blocks);
        Assert.Contains("\"rows\":[[42,42,42,1.5,2000]]", json);
        Assert.Contains("{\"key\":\"Size\",\"value\":1024,\"type\":\"bytes\"}", json);
        Assert.Contains("{\"key\":\"N\",\"value\":7,\"type\":\"number\"}", json);
        Assert.DoesNotContain("null", json);
    }

    [Theory]
    [MemberData(nameof(Downgrades))]
    public void Downgrade_MatchesTheVectors(string name)
    {
        var vector = Vectors.GetProperty("downgrade").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);
        var block = vector.GetProperty("block").Deserialize<CliServerOutput>(Json)!;

        var v1 = CliOutputDowngrade.DowngradeOutput(block);

        AssertJsonEqual(JsonNode.Parse(vector.GetProperty("v1").GetRawText()), Serialize(v1));
    }

    [Theory]
    [MemberData(nameof(Downgrades))]
    public void Blocks_RoundTrip_AsSent(string name)
    {
        // Raw cell values (ints, nulls, arrays, objects) and omitted optional fields come back as they were sent
        var vector = Vectors.GetProperty("downgrade").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);
        var block = vector.GetProperty("block").Deserialize<CliServerOutput>(Json)!;

        AssertJsonEqual(JsonNode.Parse(vector.GetProperty("block").GetRawText()), JsonSerializer.Serialize(block, Json));
        Assert.DoesNotMatch(@"\d\.0[,\]}]", JsonSerializer.Serialize(block, Json));
    }

    [Fact]
    public void Sequence_V1Client_GetsTheFirstVersionOfAnId_AndProgressWhenDone()
    {
        foreach (var vector in Vectors.GetProperty("sequence").EnumerateArray())
        {
            var blocks = vector.GetProperty("blocks").EnumerateArray().Select(b => b.Deserialize<CliServerOutput>(Json)!).ToList();

            var v1 = new CliCollectingOutput(1);
            foreach (var block in blocks) v1.Emit(block);
            AssertJsonEqual(JsonNode.Parse(vector.GetProperty("v1").GetRawText()), Serialize(v1.Blocks));

            var v2 = new CliCollectingOutput(2);
            foreach (var block in blocks) v2.Emit(block);
            AssertJsonEqual(JsonNode.Parse(vector.GetProperty("collectedV2").GetRawText()), Serialize(v2.Blocks));
        }
    }

    [Fact]
    public void Col_KeyIsTheTitleInCamelCase()
    {
        Assert.Equal("lastRun", Col.Text("Last run").Key);
        Assert.Equal("name", Col.Text("Name").Key);
        Assert.Equal("id", Col.Text("ID").Key);
        Assert.Equal("cpuUsage", Col.Number("CPU usage").Key);
        Assert.Equal("custom", Col.Text("Whatever", "custom").Key);
    }

    [Fact]
    public void Table_ReadsObjectRowsByKey_AndArraysByPosition()
    {
        var output = new CliCollectingOutput();
        var started = new DateTime(2026, 12, 3, 10, 15, 0, DateTimeKind.Utc);
        output.Table(
            new[] { new { Name = "backup", LastRun = (DateTime?)started, On = true }, new { Name = "prune", LastRun = (DateTime?)null, On = false } },
            [Col.Text("Name"), Col.DateTime("Last run"), Col.Bool("On")],
            new CliTableOptions { RowCommand = row => "jobs show " + row.GetType().GetProperty("Name")!.GetValue(row) });

        var table = Assert.IsType<TableOutput>(Assert.Single(output.Blocks));
        Assert.Equal(["Name", "Last run", "On"], table.Headers);
        Assert.Equal(["backup", "2026-12-03T10:15:00.000Z", true], table.Rows[0]);
        Assert.Equal(["prune", null, false], table.Rows[1]);
        Assert.Equal(["jobs show backup", "jobs show prune"], table.RowCommands!);
    }

    [Fact]
    public void Panel_AndProgress_ForAV1Client()
    {
        var output = new CliCollectingOutput(1);
        output.Panel("Server", inner => inner.Text("x"));
        var progress = output.Progress("Copying", total: 2);
        progress.Update(1);
        progress.Done("Copied");
        output.Progress("Again").Fail("Broke");

        AssertJsonEqual(JsonNode.Parse("""
            [
              { "type": "text", "value": "Server" },
              { "type": "text", "value": "x" },
              { "type": "text", "value": "Copied", "style": "success" },
              { "type": "text", "value": "Broke", "style": "error" }
            ]
            """), Serialize(output.Blocks));
    }

    [Fact]
    public async Task Prompts_WithoutAnInteractiveClient_UseTheFlag_ThenTheDefault_ElseThrow()
    {
        var withFlag = new CliCollectingOutput(2, new CliProcessCommand { Args = new() { ["yes"] = true } });
        Assert.True(await withFlag.ConfirmAsync("Delete?", @default: false));

        var withDefault = new CliCollectingOutput(2, new CliProcessCommand());
        Assert.False(await withDefault.ConfirmAsync("Delete?", @default: false));
        Assert.Equal("stg", await withDefault.SelectAsync("Where?", [new CliPromptOption("Staging", "stg")], "stg"));

        var none = await Assert.ThrowsAsync<CliPromptUnavailableException>(() => withDefault.ConfirmAsync("Delete 14 runs?"));
        Assert.Equal("This command needs an answer (Delete 14 runs?). Run it in an interactive terminal, or pass --yes", none.Message);
        var input = await Assert.ThrowsAsync<CliPromptUnavailableException>(() => withDefault.InputAsync("Name?"));
        Assert.Equal("This command needs an answer (Name?). Run it in an interactive terminal", input.Message);
        await Assert.ThrowsAsync<CliPromptUnavailableException>(() => withDefault.PasswordAsync("Password?"));
    }

    [Fact]
    public void Limits_CutUnpagedTypedTables_BeforeTheDowngrade()
    {
        var output = new CliCollectingOutput(1, maxTableRows: 2);
        output.Table(new object?[][] { [1024], [2048], [4096] }, [Col.Bytes("Size")],
            new CliTableOptions { RowCommand = _ => "x" });

        var table = Assert.IsType<TableOutput>(Assert.Single(output.Blocks));
        Assert.Equal(2, table.Rows.Length);
        Assert.Equal("1.0 KB", table.Rows[0][0]);
        Assert.True(table.Page!.Truncated);
        Assert.Null(table.Columns);
        Assert.Null(table.RowCommands);
    }
}
