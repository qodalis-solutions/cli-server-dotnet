using System.Collections;
using System.Data;
using System.Data.Common;
using System.Net;
using System.Text;
using Qodalis.Server.Plugin.DataExplorer.Elasticsearch;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Mcp;
using Qodalis.Server.Services;
using Qodalis.Server.Plugin.DataExplorer.Mssql;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>A reader over scripted recordsets: counts the rows it handed out and the values it was asked for.</summary>
internal sealed class FakeSetReader(params (string[] Columns, int Rows)[] sets) : DbDataReader
{
    private int _set;
    private int _row = -1;
    public int RowsRead { get; private set; }
    public int ValuesRead { get; private set; }
    public int SetsOpened { get; private set; } = 1;

    public override int FieldCount => sets[_set].Columns.Length;
    public override int Depth => 0;
    public override bool HasRows => sets[_set].Rows > 0;
    public override bool IsClosed => false;
    public override int RecordsAffected => 7;
    public override object this[int ordinal] => GetValue(ordinal);
    public override object this[string name] => GetValue(GetOrdinal(name));
    public override bool Read()
    {
        if (_row + 1 >= sets[_set].Rows) return false;
        _row++;
        RowsRead++;
        return true;
    }
    public override bool NextResult()
    {
        if (_set + 1 >= sets.Length) return false;
        _set++;
        _row = -1;
        SetsOpened++;
        return true;
    }
    public override string GetName(int ordinal) => sets[_set].Columns[ordinal];
    public override string GetDataTypeName(int ordinal) => "int";
    public override object GetValue(int ordinal)
    {
        ValuesRead++;
        return _row;
    }
    public override bool IsDBNull(int ordinal) => false;
    public override int GetOrdinal(string name) => Array.IndexOf(sets[_set].Columns, name);
    public override Type GetFieldType(int ordinal) => typeof(int);
    public override int GetValues(object[] values) => throw new NotSupportedException();
    public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
    public override byte GetByte(int ordinal) => throw new NotSupportedException();
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public override char GetChar(int ordinal) => throw new NotSupportedException();
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => throw new NotSupportedException();
    public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
    public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
    public override double GetDouble(int ordinal) => throw new NotSupportedException();
    public override float GetFloat(int ordinal) => throw new NotSupportedException();
    public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
    public override short GetInt16(int ordinal) => throw new NotSupportedException();
    public override int GetInt32(int ordinal) => throw new NotSupportedException();
    public override long GetInt64(int ordinal) => throw new NotSupportedException();
    public override string GetString(int ordinal) => throw new NotSupportedException();
    public override IEnumerator GetEnumerator() => throw new NotSupportedException();
}

/// <summary>The verification round of 2026-12-27: V5 (row cap and batches on SQL Server), V1, T3, V8 and the token set.</summary>
public class DataExplorerVerificationFixesTests
{
    // ── V5 ──────────────────────────────────────────────────────────

    [Fact]
    public async Task V5_ABatchPastTheCapReadsAndDropsTheRest_SoTheNextRecordsetIsReadAndNothingIsCancelled()
    {
        // One batch: a SELECT of 5000 rows, then a second recordset (a later SELECT of the same text)
        var reader = new FakeSetReader((["id"], 5000), (["n"], 3));
        var state = new MssqlDataExplorerProvider.ReadState();
        await MssqlDataExplorerProvider.ReadSetsAsync(reader, 11, cancelAtCap: false, null, state, default);
        Assert.False(state.Stopped);
        Assert.Equal(2, state.Sets.Count);
        Assert.Equal(11, state.Sets[0].Rows.Count);
        Assert.Equal(3, state.Sets[1].Rows.Count);
        // the rows past the cap were read by the reader and dropped, no value of them was built
        Assert.Equal(5003, reader.RowsRead);
        Assert.Equal(11 + 3, reader.ValuesRead);
    }

    [Fact]
    public async Task V5_ALoneSelectIsStoppedAtTheCap_AndTheCommandIsToBeCancelled()
    {
        var reader = new FakeSetReader((["id"], 5000));
        var state = new MssqlDataExplorerProvider.ReadState();
        await MssqlDataExplorerProvider.ReadSetsAsync(reader, 11, cancelAtCap: true, null, state, default);
        Assert.True(state.Stopped);
        Assert.Equal(11, state.Sets[0].Rows.Count);
        Assert.Equal(11, reader.RowsRead);
    }

    [Theory]
    [InlineData("SELECT * FROM big", true)]
    [InlineData("select a from t where x in (select 1 union select 2) order by a offset 5 rows fetch next 10 rows only;", true)]
    [InlineData("SELECT * FROM big\nUPDATE t SET x = 1", false)]
    [InlineData("SELECT * FROM big; UPDATE t SET x = 1", false)]
    [InlineData("SELECT 1 UNION SELECT 2", false)]
    [InlineData("WITH c AS (SELECT 1) SELECT * FROM c", false)]
    [InlineData("SELECT * FROM big\nDISABLE TRIGGER trg ON t", false)]
    [InlineData("UPDATE t SET x = 1", false)]
    [InlineData("INSERT INTO t SELECT 1", false)]
    [InlineData("1 SELECT 2", false)]
    [InlineData("", false)]
    public void V5_OnlyALoneSelectMayBeCancelledAtTheCap(string text, bool expected) =>
        Assert.Equal(expected, MssqlDataExplorerProvider.IsSingleSelect(text));

    // ── PostgreSQL: a capped read stays behind the cursor ───────────

    [Theory]
    [InlineData("SELECT 'into' AS x FROM t", false, true)]
    [InlineData("SELECT 1 -- into the woods", false, true)]
    [InlineData("SELECT \"into\" FROM t", false, true)]
    [InlineData("WITH a AS (SELECT 1) SELECT * FROM a", false, true)]
    [InlineData("SELECT * INTO copy FROM t", false, false)]
    [InlineData("WITH a AS (INSERT INTO t VALUES (1) RETURNING *) SELECT * FROM a", false, false)]
    [InlineData("WITH a AS (UPDATE t SET x = 1 RETURNING *) SELECT * FROM a", false, false)]
    [InlineData("SELECT * FROM t FOR UPDATE", false, false)]
    [InlineData("SELECT 'into' AS x", true, true)]
    public void PostgresACapturedReadIsOnTheCursorUnlessItChangesData(string text, bool readOnly, bool expected) =>
        Assert.Equal(expected, Qodalis.Server.Plugin.DataExplorer.Postgres.PostgresDataExplorerProvider.Cursorable(text, readOnly));

    // ── V1: mask and drop rules of every form in browse ─────────────

    private static readonly DataExplorerCaller Alice = new() { UserId = "alice", UserName = "Alice", HasPermission = _ => true };

    private static (DataExplorerExecutorService Executor, DataExplorerRegistry Registry) Harness(IDataExplorerProvider provider, Action<DataExplorerProviderOptions> configure)
    {
        var options = new DataExplorerProviderOptions { Name = "db", Description = "Test db", ReadOnly = true };
        configure(options);
        var registry = new DataExplorerRegistry();
        registry.Register(provider, options);
        return (new DataExplorerExecutorService(registry, NullLogger<DataExplorerExecutorService>.Instance, new ServiceCollection().BuildServiceProvider(), null, null), registry);
    }

    public static TheoryData<string> RuleForms => new() { "email", "EMAIL", "*mail", "users.email", "*.email", "u*.email", "us?rs.email" };

    [Theory]
    [MemberData(nameof(RuleForms))]
    public async Task V1_ABrowseSortedByAMaskedField_IsRefused_ForEveryFormOfTheRule(string rule)
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider, o => o.MaskColumns = [rule]);
        var refused = await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", Sort = new DataExplorerBrowseSort { Field = "email" } }, Alice);
        Assert.Equal(DataExplorerErrorCodes.MaskedColumn, refused.ErrorCode);
        Assert.Null(provider.LastBrowse);
        var other = await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", Sort = new DataExplorerBrowseSort { Field = "id" } }, Alice);
        Assert.True(other.Success);
        // the same rule masks the value of the rows
        Assert.Equal(["id", "email", "ssn"], other.Value!.Columns!);
        Assert.Equal("***", ((IList<object?>)(object)other.Value.Rows[0])[1]);
    }

    [Theory]
    [MemberData(nameof(RuleForms))]
    public async Task V1_ADroppedField_IsLeftOutOfDescribeAndOfTheBrowseFields_ForEveryFormOfTheRule(string rule)
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider, o => o.DropColumns = [rule]);
        var described = await executor.DescribeObjectAsync("db", "users", Alice);
        Assert.Equal(["id", "ssn"], described.Value!.Fields.Select(f => f.Name));
        var browsed = await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users" }, Alice);
        Assert.Equal(["id", "ssn"], provider.LastBrowseFields!);
        Assert.Equal(["id", "ssn"], browsed.Value!.Columns!);
        Assert.Equal(browsed.Value.Columns!.Count, browsed.Value.ColumnTypes!.Count);
    }

    [Theory]
    [MemberData(nameof(RuleForms))]
    public async Task V1_McpDataBrowse_FollowsTheSameRule(string rule)
    {
        var provider = new FullDataExplorerProvider();
        var (executor, registry) = Harness(provider, o => { o.MaskColumns = [rule]; o.DropColumns = [rule.Replace("email", "ssn", StringComparison.OrdinalIgnoreCase).Replace("mail", "ssn")]; });
        var mcp = new DataExplorerMcpToolProvider(registry, executor, executor, null);
        var context = new McpToolContext(null, new ServiceCollection().BuildServiceProvider());
        var browse = (await mcp.GetToolsAsync(context, default)).Single(t => t.Name == "data_browse");
        var sorted = await browse.CallAsync(new JsonObject { ["source"] = "db", ["object"] = "users", ["sort"] = new JsonObject { ["field"] = "email" } }, context, default);
        Assert.True(sorted.IsError);
        Assert.Equal("masked_column", sorted.Structured!["errorCode"]!.GetValue<string>());
        var ok = await browse.CallAsync(new JsonObject { ["source"] = "db", ["object"] = "users" }, context, default);
        Assert.False(ok.IsError, ok.Text);
        Assert.DoesNotContain("ssn", ok.Text);
        Assert.DoesNotContain("a@x.test", ok.Text);
    }

    // ── T3: the token covers the value as it is bound ───────────────

    private static object Num(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static async Task<bool> TokenOfFirstWorksForSecond(string first, string second)
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider, o => o.ReadOnly = false);
        DataExplorerExecuteRequest Request(string value, string? token = null) => new()
        {
            Source = "db", Query = "DELETE FROM users WHERE id = @id", Parameters = new() { ["id"] = Num(value) }, ConfirmationToken = token,
        };
        var preview = await executor.ExecuteAsync(Request(first), Alice);
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, preview.ErrorCode);
        var answer = await executor.ExecuteAsync(Request(second, preview.Confirmation!.Token), Alice);
        return answer.Success;
    }

    [Theory]
    [InlineData("0.1", "0.10000000000000001")]
    [InlineData("18446744073709551616", "18446744073709551617")]
    [InlineData("0.1", "0.2")]
    [InlineData("12345678901234567890", "12345678901234567891")]
    [InlineData("1e30", "1.0000000000000001e30")]
    [InlineData("9223372036854775807", "9223372036854775808")]
    public async Task T3_ATokenIsNotAcceptedForAnotherValueThatBindsDifferently(string first, string second)
    {
        Assert.False(await TokenOfFirstWorksForSecond(first, second));
    }

    [Theory]
    [InlineData("0.1")]
    [InlineData("0.10000000000000001")]
    [InlineData("18446744073709551616")]
    [InlineData("-3")]
    [InlineData("1e30")]
    [InlineData("2.50")]
    public async Task T3_ATokenWorksForTheSameValue_AndWhatIsSignedIsWhatIsBound(string value)
    {
        Assert.True(await TokenOfFirstWorksForSecond(value, value));
        // the canonical text is the bound value written exactly
        var bound = DataExplorerParameterBinder.Normalize(Num(value));
        var canonical = CanonicalJson.Write(Num(value));
        Assert.Equal(bound switch { long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture), decimal d => d.ToString(System.Globalization.CultureInfo.InvariantCulture), double x => x.ToString("R", System.Globalization.CultureInfo.InvariantCulture), _ => "?" }, canonical);
    }

    // ── V8: the CSV guard looks past blanks and reads full-width signs ──

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData(" =HYPERLINK(\"x\")", "' =HYPERLINK(\"x\")")]
    [InlineData("\n=1+1", "'\n=1+1")]
    [InlineData("\u00a0@SUM(A1)", "'\u00a0@SUM(A1)")]
    [InlineData("\uFF1D1+1", "'\uFF1D1+1")]
    [InlineData("\uFF0B1", "'\uFF0B1")]
    [InlineData("\uFF0D1", "'\uFF0D1")]
    [InlineData("\uFF20SUM(A1)", "'\uFF20SUM(A1)")]
    [InlineData("  \t-2+3", "'  \t-2+3")]
    [InlineData("-12.5", "-12.5")]
    [InlineData("+7", "+7")]
    [InlineData("plain =text", "plain =text")]
    [InlineData("  plain", "  plain")]
    [InlineData("   ", "   ")]
    [InlineData("", "")]
    public void V8_TheCsvGuardPrefixesEveryTextThatCouldRunAsAFormula(string text, string expected) =>
        Assert.Equal(expected, DataExplorerExportWriter.GuardCsvText(text));

    // ── Token set: when it is full, the oldest go ───────────────────

    private static DataExplorerConfirmationBinding Binding(string statement) => new("user:alice", "db", [statement], new Dictionary<string, object?>());

    [Fact]
    public void Token_AFullUsedSetForgetsTheOldestInsteadOfRefusingEveryWrite()
    {
        var time = new MovableTime();
        var tokens = new DataExplorerConfirmationTokens(() => "secret", time, 5);
        var spent = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            time.Now += (TimeSpan.FromSeconds(1));
            var token = tokens.Issue(Binding("DELETE " + i));
            Assert.True(tokens.Consume(token, Binding("DELETE " + i)));
            spent.Add(token);
        }
        // the set is full of live tokens: a new one is still accepted ...
        time.Now += (TimeSpan.FromSeconds(1));
        var next = tokens.Issue(Binding("DELETE next"));
        Assert.True(tokens.Consume(next, Binding("DELETE next")));
        // ... and is single use as before
        Assert.False(tokens.Consume(next, Binding("DELETE next")));
        // the newest spent tokens are still refused when replayed
        Assert.False(tokens.Consume(spent[4], Binding("DELETE 4")));
        Assert.False(tokens.Consume(spent[3], Binding("DELETE 3")));
    }

    [Fact]
    public void Token_ExpiredTokensAreSweptFirst()
    {
        var time = new MovableTime();
        var tokens = new DataExplorerConfirmationTokens(() => "secret", time, 3);
        var first = tokens.Issue(Binding("A"));
        Assert.True(tokens.Consume(first, Binding("A")));
        for (var i = 0; i < 2; i++)
        {
            var token = tokens.Issue(Binding("B" + i));
            Assert.True(tokens.Consume(token, Binding("B" + i)));
        }
        time.Now += (TimeSpan.FromMinutes(6));
        // everything has expired: the set is empty again and takes three more without evicting any
        var fresh = new List<(string, string)>();
        for (var i = 0; i < 3; i++)
        {
            var text = "C" + i;
            var token = tokens.Issue(Binding(text));
            Assert.True(tokens.Consume(token, Binding(text)));
            fresh.Add((token, text));
        }
        foreach (var (token, text) in fresh) Assert.False(tokens.Consume(token, Binding(text)));
    }

    // ── Elasticsearch: a size written as a decimal is lowered too ───

    private sealed class Cluster : HttpMessageHandler
    {
        public List<(string Url, string? Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Calls) Calls.Add((request.RequestUri!.ToString(), body));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"hits\":{\"hits\":[]}}", Encoding.UTF8, "application/json") };
        }
    }

    [Theory]
    [InlineData("POST /i/_search\n{\"size\":5000.0}", "\"size\":101")]
    [InlineData("POST /i/_search\n{\"size\":5e3}", "\"size\":101")]
    [InlineData("POST /i/_search\n{\"size\":5000}", "\"size\":101")]
    [InlineData("POST /i/_search?size=5000.0", "size=101")]
    public async Task ES_AnExplicitSizeOverTheCapIsLowered_HoweverItIsWritten(string query, string expected)
    {
        var cluster = new Cluster();
        var context = new DataExplorerExecutionContext
        {
            Query = query,
            MaxRows = 100,
            Options = new DataExplorerProviderOptions { Name = "es", Description = "es", Language = DataExplorerLanguage.Elasticsearch, Timeout = 5000, MaxRows = 100 },
        };
        await new ElasticsearchDataExplorerProvider("http://es:9200", cluster).ExecuteAsync(context);
        var call = Assert.Single(cluster.Calls);
        Assert.Contains(expected, call.Url + " " + call.Body);
    }
}
