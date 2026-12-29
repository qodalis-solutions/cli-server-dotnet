using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>A clock a test moves.</summary>
internal sealed class MovableTime : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 27, 10, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>The fixes of the final review that the executor and the policy answer (ports of Node's <c>data-explorer-final-fixes.test.ts</c>).</summary>
public class DataExplorerFinalFixesTests
{
    private static readonly DataExplorerCaller Alice = new() { UserId = "alice", UserName = "Alice", HasPermission = _ => true };
    private static readonly DataExplorerCaller Bob = new() { UserId = "bob", UserName = "Bob", HasPermission = _ => true };
    private const string Delete = "DELETE FROM users WHERE id = 1";

    private static (DataExplorerExecutorService Executor, DataExplorerRegistry Registry) Harness(
        IDataExplorerProvider provider, Action<DataExplorerProviderOptions>? configure = null, TimeProvider? time = null, string? secret = null, string name = "db")
    {
        var options = new DataExplorerProviderOptions { Name = name, Description = "Test db", ReadOnly = false };
        configure?.Invoke(options);
        var registry = new DataExplorerRegistry();
        registry.Register(provider, options);
        var services = new ServiceCollection();
        if (secret != null) services.AddSingleton(new DataExplorerConfirmationSecret { Secret = () => secret });
        return (new DataExplorerExecutorService(registry, NullLogger<DataExplorerExecutorService>.Instance, services.BuildServiceProvider(), null, time), registry);
    }

    private static DataExplorerExecuteRequest Q(string query, Action<DataExplorerExecuteRequest>? configure = null)
    {
        var r = new DataExplorerExecuteRequest { Source = "db", Query = query };
        configure?.Invoke(r);
        return r;
    }

    // ── write confirmation is enforced ──────────────────────────────────

    [Fact]
    public async Task AWriteWithoutATokenIsNotRun_AndTheAnswerHasTheDetailsAndAToken()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider);
        var result = await executor.ExecuteAsync(Q(Delete), Alice);
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, result.ErrorCode);
        Assert.Matches(@"^v1\.[0-9a-z]+\.[0-9a-f]{24}\.[0-9a-f]{64}$", result.Confirmation!.Token);
        Assert.Equal("delete", result.Confirmation.Statements[0].Kind);
        // Only the count ran
        Assert.All(provider.Executed, text => Assert.StartsWith("SELECT COUNT(*)", text, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task TheTokenOfThePreviewRunsTheWriteOnce()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider);
        var token = (await executor.ExecuteAsync(Q(Delete), Alice)).Confirmation!.Token;
        Assert.True((await executor.ExecuteAsync(Q(Delete, r => r.ConfirmationToken = token), Alice)).Success);
        Assert.Contains(Delete, provider.Executed);
        var again = await executor.ExecuteAsync(Q(Delete, r => r.ConfirmationToken = token), Alice);
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, again.ErrorCode);
        Assert.NotEqual(token, again.Confirmation!.Token);
    }

    [Fact]
    public async Task ConfirmedTrueAndConfirmWritesAloneDoNotRunAWrite_AndAGarbageTokenIsRefused()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider);
        foreach (var configure in new Action<DataExplorerExecuteRequest>[]
        {
            r => r.Confirmed = true,
            r => r.ConfirmWrites = true,
            r => { r.Confirmed = true; r.ConfirmWrites = true; },
            r => r.ConfirmationToken = "nonsense",
            r => r.ConfirmationToken = "v1.zz.000000000000000000000000.0000000000000000000000000000000000000000000000000000000000000000",
        })
        {
            Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, (await executor.ExecuteAsync(Q(Delete, configure), Alice)).ErrorCode);
        }
        Assert.DoesNotContain(Delete, provider.Executed);
    }

    [Fact]
    public async Task ATokenIsBoundToTheTextTheParametersTheSourceAndTheCaller()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, registry) = Harness(provider);
        registry.Register(provider, new DataExplorerProviderOptions { Name = "other", Description = "o", ReadOnly = false });
        async Task<string?> Preview(string text, Action<DataExplorerExecuteRequest>? configure = null, DataExplorerCaller? caller = null) =>
            (await executor.ExecuteAsync(Q(text, configure), caller ?? Alice)).Confirmation!.Token;

        var cases = new (string Name, Func<Task<DataExplorerResult>> Run)[]
        {
            ("another text", async () => { var t = await Preview(Delete); return await executor.ExecuteAsync(Q("DELETE FROM users WHERE id = 2", r => r.ConfirmationToken = t), Alice); }),
            ("other parameters", async () =>
            {
                var t = await Preview("DELETE FROM users WHERE id = @id", r => r.Parameters = new() { ["id"] = 1 });
                return await executor.ExecuteAsync(Q("DELETE FROM users WHERE id = @id", r => { r.Parameters = new() { ["id"] = 2 }; r.ConfirmationToken = t; }), Alice);
            }),
            ("another source", async () => { var t = await Preview(Delete); var r = Q(Delete, x => x.ConfirmationToken = t); r.Source = "other"; return await executor.ExecuteAsync(r, Alice); }),
            ("another caller", async () => { var t = await Preview(Delete); return await executor.ExecuteAsync(Q(Delete, r => r.ConfirmationToken = t), Bob); }),
            ("another parameter type", async () =>
            {
                var t = await Preview("DELETE FROM users WHERE id = @id", r => r.Parameters = new() { ["id"] = "1" });
                return await executor.ExecuteAsync(Q("DELETE FROM users WHERE id = @id", r => { r.Parameters = new() { ["id"] = "1" }; r.ParameterTypes = new() { ["id"] = "integer" }; r.ConfirmationToken = t; }), Alice);
            }),
        };
        foreach (var (name, run) in cases)
        {
            var refused = await run();
            Assert.True(refused.ErrorCode == DataExplorerErrorCodes.ConfirmationRequired, name);
        }
        Assert.DoesNotContain(provider.Executed, text => text.StartsWith("DELETE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ATokenOfAnApiTokenCallerIsNotTheUsersToken()
    {
        var (executor, _) = Harness(new FullDataExplorerProvider());
        var viaToken = new DataExplorerCaller { UserId = "alice", UserName = "Alice", TokenId = "t1", HasPermission = _ => true };
        var token = (await executor.ExecuteAsync(Q(Delete), Alice)).Confirmation!.Token;
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, (await executor.ExecuteAsync(Q(Delete, r => r.ConfirmationToken = token), viaToken)).ErrorCode);
    }

    [Fact]
    public async Task ATokenExpiresAfterFiveMinutes()
    {
        var clock = new MovableTime();
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider, time: clock);
        var token = (await executor.ExecuteAsync(Q(Delete), Alice)).Confirmation!.Token;
        clock.Now += TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1);
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, (await executor.ExecuteAsync(Q(Delete, r => r.ConfirmationToken = token), Alice)).ErrorCode);
        Assert.DoesNotContain(Delete, provider.Executed);
        var fresh = (await executor.ExecuteAsync(Q(Delete), Alice)).Confirmation!.Token;
        clock.Now += TimeSpan.FromMinutes(4);
        Assert.True((await executor.ExecuteAsync(Q(Delete, r => r.ConfirmationToken = fresh), Alice)).Success);
    }

    [Fact]
    public async Task OneTokenCoversAWholeScript_AndAChangedStatementIsRefused()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider);
        const string script = "SELECT 1; DELETE FROM users WHERE id = 1; INSERT INTO users VALUES (1)";
        var token = (await executor.ExecuteAsync(Q(script), Alice)).Confirmation!.Token;
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired,
            (await executor.ExecuteAsync(Q("SELECT 1; DELETE FROM users WHERE id = 2; INSERT INTO users VALUES (1)", r => r.ConfirmationToken = token), Alice)).ErrorCode);
        Assert.Empty(provider.Batches);
        var good = (await executor.ExecuteAsync(Q(script), Alice)).Confirmation!.Token;
        Assert.True((await executor.ExecuteAsync(Q(script, r => r.ConfirmationToken = good), Alice)).Success);
        Assert.Single(provider.Batches);
    }

    [Fact]
    public async Task TheStatementARunChoosesIsPartOfTheBinding()
    {
        var (executor, _) = Harness(new FullDataExplorerProvider());
        const string script = "DELETE FROM a WHERE x = 1; DELETE FROM b WHERE x = 1";
        var token = (await executor.ExecuteAsync(Q(script, r => r.Statement = JsonSerializer.SerializeToElement(0)), Alice)).Confirmation!.Token;
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired,
            (await executor.ExecuteAsync(Q(script, r => { r.Statement = JsonSerializer.SerializeToElement(1); r.ConfirmationToken = token; }), Alice)).ErrorCode);
    }

    [Fact]
    public async Task ReadsAndATrustedRunAreNeverAsked()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider);
        Assert.True((await executor.ExecuteAsync(Q("SELECT 1"), Alice)).Success);
        var trusted = await executor.ExecuteAsync(Q(Delete), null, new DataExplorerRunOptions { Trusted = true });
        // A trusted run is read-only by the service it goes through; the executor itself never asks it
        Assert.NotEqual(DataExplorerErrorCodes.ConfirmationRequired, trusted.ErrorCode);
    }

    [Fact]
    public async Task InstancesThatShareTheSecretAcceptEachOthersTokens_AndAnotherSecretDoesNot()
    {
        var provider = new FullDataExplorerProvider();
        var (one, _) = Harness(provider, secret: "shared");
        var (two, _) = Harness(provider, secret: "shared");
        var (other, _) = Harness(provider, secret: "different");
        var (alone, _) = Harness(provider);
        var token = (await one.ExecuteAsync(Q(Delete), Alice)).Confirmation!.Token;
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, (await other.ExecuteAsync(Q(Delete, r => r.ConfirmationToken = token), Alice)).ErrorCode);
        Assert.Equal(DataExplorerErrorCodes.ConfirmationRequired, (await alone.ExecuteAsync(Q(Delete, r => r.ConfirmationToken = token), Alice)).ErrorCode);
        Assert.True((await two.ExecuteAsync(Q(Delete, r => r.ConfirmationToken = token), Alice)).Success);
    }

    [Fact]
    public void CanonicalJson_FollowsTheSharedVectors()
    {
        foreach (var v in DataExplorerVectors.Section("canonicalJson"))
        {
            var actual = CanonicalJson.Write(v!["input"]!.DeepClone());
            Assert.Equal(v["expected"]!.GetValue<string>(), actual);
        }
        Assert.Equal("{\"a\":\"12345678901234567890123\",\"b\":null}", CanonicalJson.Write(new Dictionary<string, object?> { ["b"] = double.NaN, ["a"] = System.Numerics.BigInteger.Parse("12345678901234567890123") }));
    }

    // ── the credential scrubber ─────────────────────────────────────────

    [Theory]
    [InlineData("connect ECONNREFUSED http://elastic:s3cr3t@es.local:9200", "s3cr3t")]
    [InlineData("getaddrinfo failed for redis://:hunter2@cache:6379", "hunter2")]
    [InlineData("Login failed. Server=db;User Id=sa;Password=P@ss w0rd!;Database=x", "w0rd!")]
    [InlineData("bad conn postgres://user:pa%40ss@host/db?sslmode=require&password=abc123", "abc123")]
    [InlineData("bad conn postgres://user:pa%40ss@host/db", "pa%40ss")]
    [InlineData("401 {\"headers\":{\"authorization\":\"Bearer eyJhbGciOi.abc.def\"}}", "eyJhbGciOi")]
    [InlineData("request failed Authorization: Basic dXNlcjpwYXNz", "dXNlcjpwYXNz")]
    [InlineData("ApiKey VGhpc0lzQUtleQ== rejected", "VGhpc0lzQUtleQ")]
    [InlineData("pwd='my secret' invalid", "my secret")]
    public void TheScrubberRemovesTheSecret(string text, string secret)
    {
        var scrubbed = DataExplorerSecrets.Scrub(text);
        Assert.DoesNotContain(secret, scrubbed);
        Assert.Contains("***", scrubbed);
    }

    [Fact]
    public void TheScrubberLeavesOrdinaryTextAlone()
    {
        const string text = "connect ECONNREFUSED 127.0.0.1:5432 (password authentication is required)";
        Assert.Equal(text, DataExplorerSecrets.Scrub(text));
        Assert.Equal("relation \"orders\" does not exist", DataExplorerSecrets.Scrub("relation \"orders\" does not exist"));
    }

    [Fact]
    public void TheScrubberKeepsTheHostOfAUrlWithCredentials()
    {
        Assert.Equal("http://***@es.local:9200/x", DataExplorerSecrets.Scrub("http://u:p@es.local:9200/x"));
    }

    [Fact]
    public void TheScrubberRemovesAPasswordThatHoldsAnAt()
    {
        Assert.Equal("bad postgres://***@db.local:5432/x", DataExplorerSecrets.Scrub("bad postgres://admin:p@ssw0rd@db.local:5432/x"));
        Assert.Equal("see http://h/x then mail a@b.c", DataExplorerSecrets.Scrub("see http://h/x then mail a@b.c"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheExecutorScrubsAFailureAProviderThrowsOrAnswers(bool throws)
    {
        var provider = new FullDataExplorerProvider
        {
            OnExecute = (c, _) => throws
                ? throw new InvalidOperationException("connect failed postgres://app:topsecret@db/x")
                : Task.FromResult(new DataExplorerResult { Success = false, Source = "db", Rows = [], Error = "connect failed Password=topsecret;" }),
        };
        var (executor, _) = Harness(provider);
        var result = await executor.ExecuteAsync(Q("SELECT 1"), Alice);
        Assert.False(result.Success);
        Assert.DoesNotContain("topsecret", result.Error);
    }

    // ── the Redis reader and allow-list ─────────────────────────────────

    [Fact]
    public void RedisQuoting_FollowsTheSharedVectors()
    {
        foreach (var v in DataExplorerVectors.Section("redisQuoting"))
        {
            var expected = ((JsonArray)v!["words"]!).Select(w => w!.GetValue<string>()).ToList();
            Assert.True(expected.SequenceEqual(RedisWords.Of(v["input"]!.GetValue<string>())), v["name"]!.GetValue<string>());
            Assert.True(expected.SequenceEqual(Qodalis.Server.Services.DataExplorerPolicyParts.RedisPolicy.Words(v["input"]!.GetValue<string>())), v["name"]!.GetValue<string>());
        }
    }

    [Fact]
    public void TheRedisReadAndWriteSetsAreThoseOfTheVectors()
    {
        var spec = DataExplorerVectors.Object("redisCommands");
        var writes = ((JsonArray)spec["writes"]!).Select(w => w!.GetValue<string>()).ToHashSet();
        Assert.True(writes.SetEquals(Qodalis.Server.Services.DataExplorerPolicyParts.RedisPolicy.Write));
        foreach (var command in ((JsonArray)spec["refusedOnEverySource"]!).Select(w => w!.GetValue<string>()))
            Assert.NotNull(Qodalis.Server.Plugin.DataExplorer.Redis.RedisSupport.CommandRefusal(command, []));
    }

    // ── numeric parameters ──────────────────────────────────────────────

    [Fact]
    public void ExactNumerics_AreMadeForTheDialects_AndSQLiteGetsALongOrText()
    {
        var parameters = new Dictionary<string, object> { ["i"] = "9007199254740993", ["d"] = "12345678901234567890.123", ["n"] = 5, ["t"] = "keep" };
        var types = new Dictionary<string, string> { ["i"] = "integer", ["d"] = "decimal", ["n"] = "integer", ["t"] = "text" };
        var postgres = DataExplorerParameterTypes.ExactNumericParameters(parameters, types, DataExplorerDialect.Postgres);
        Assert.IsType<ExactNumeric>(postgres["i"]);
        Assert.Equal(5, postgres["n"]);
        Assert.Equal("keep", postgres["t"]);
        var sqlite = DataExplorerParameterTypes.ExactNumericParameters(parameters, types, DataExplorerDialect.Sqlite);
        Assert.Equal(9007199254740993L, sqlite["i"]);
        Assert.Equal("12345678901234567890.123", sqlite["d"]);
        Assert.Same(parameters, DataExplorerParameterTypes.ExactNumericParameters(parameters, null, DataExplorerDialect.Postgres));
    }

    [Theory]
    [InlineData("1e5", "integer")]
    [InlineData("12.5", "integer")]
    [InlineData("abc", "decimal")]
    [InlineData("", "number")]
    [InlineData("1,5", "decimal")]
    public void AnInvalidLiteralIsRefusedNamingTheParameter(string value, string type)
    {
        var error = Assert.Throws<InvalidParameterException>(() => DataExplorerParameterTypes.ExactNumericParameters(
            new() { ["p"] = value }, new Dictionary<string, string> { ["p"] = type }, DataExplorerDialect.Postgres));
        Assert.Equal(DataExplorerErrorCodes.InvalidParameter, error.Code);
        Assert.StartsWith("Invalid parameter @p:", error.Message);
    }

    [Fact]
    public void ValuesTheDatabaseCannotHoldAreRefused()
    {
        InvalidParameterException Refused(string value, DataExplorerDialect dialect) => Assert.Throws<InvalidParameterException>(() =>
            DataExplorerParameterTypes.ExactNumericParameters(new() { ["p"] = value }, new Dictionary<string, string> { ["p"] = "decimal" }, dialect));
        Refused(new string('9', 39), DataExplorerDialect.Mssql);
        Refused(new string('9', 66), DataExplorerDialect.Mysql);
        Refused("9223372036854775808", DataExplorerDialect.Sqlite);
    }

    [Fact]
    public async Task TheExecutorRefusesABadLiteralBeforeAnythingRuns_AndTypedValuesReachTheProviderAsCasts()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider, o => { o.Dialect = DataExplorerDialect.Postgres; o.ReadOnly = true; });
        var bad = await executor.ExecuteAsync(Q("SELECT @n", r => { r.Parameters = new() { ["n"] = "1e5" }; r.ParameterTypes = new() { ["n"] = "integer" }; }), Alice);
        Assert.Equal(DataExplorerErrorCodes.InvalidParameter, bad.ErrorCode);
        Assert.Empty(provider.Executed);

        var bound = DataExplorerParameterBinder.Bind("SELECT @a, @b", new Dictionary<string, object?> { ["a"] = new ExactNumeric("9007199254740993", true), ["b"] = new ExactNumeric("1.50", false) }, SqlParameterStyle.Dollar);
        Assert.Equal("SELECT $1::int8, $2::numeric", bound.Sql);
        Assert.Equal(["9007199254740993", "1.50"], bound.Values);
        var mysql = DataExplorerParameterBinder.Bind("SELECT @a, @b", new Dictionary<string, object?> { ["a"] = new ExactNumeric("9007199254740993", true), ["b"] = new ExactNumeric("1.50", false) }, SqlParameterStyle.Question);
        Assert.Equal("SELECT CAST(? AS SIGNED), CAST(? AS DECIMAL(65,2))", mysql.Sql);
        var mssql = DataExplorerParameterBinder.Bind("SELECT @a, @b", new Dictionary<string, object?> { ["a"] = new ExactNumeric("9007199254740993", true), ["b"] = new ExactNumeric("1.50", false) }, SqlParameterStyle.Named);
        Assert.Equal("SELECT CAST(@a AS bigint), CAST(@b AS decimal(38,2))", mssql.Sql);
        Assert.Equal("1.50", mssql.NamedValues["b"]);
    }

    // ── masked sort, not-run statements, caps ───────────────────────────

    [Fact]
    public async Task ABrowseSortedByAMaskedFieldIsRefused_AndAnotherFieldWorks()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider, o => o.MaskColumns = ["email"]);
        var refused = await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", Sort = new DataExplorerBrowseSort { Field = "email" } }, Alice);
        Assert.Equal(DataExplorerErrorCodes.MaskedColumn, refused.ErrorCode);
        Assert.Null(provider.LastBrowse);
        var ok = await executor.BrowseObjectAsync("db", new DataExplorerBrowseCall { Object = "users", Sort = new DataExplorerBrowseSort { Field = "id" } }, Alice);
        Assert.True(ok.Success);
    }

    [Fact]
    public async Task AScriptThatStopsReportsEveryStatementThatDidNotRun()
    {
        var provider = new FullDataExplorerProvider();
        var (executor, _) = Harness(provider, o => o.ReadOnly = true);
        var result = await executor.ExecuteAsync(Q("SELECT 1; SELECT 2; SELECT 'FAIL'; SELECT 4"), Alice);
        Assert.False(result.Success);
        Assert.Equal(4, result.Results!.Count);
        Assert.Equal("boom", result.Results[2].Error);
        Assert.Equal("Not run: an earlier statement failed", result.Results[3].Error);
        Assert.Null(result.Results[0].Error);
    }

    [Fact]
    public async Task ATrustedRunIsNotCappedAtThousandRowsWhenTheSourceSetsNone_ButALimitStillCuts()
    {
        var rows = Enumerable.Range(0, 2500).Select(i => (object)new object?[] { i }).ToList();
        var provider = new FullDataExplorerProvider
        {
            OnExecute = (c, _) => Task.FromResult(new DataExplorerResult { Success = true, Source = "db", Columns = ["n"], Rows = rows.Take(c.MaxRows + 1 > rows.Count ? rows.Count : c.MaxRows + 1).ToList(), RowCount = rows.Count }),
        };
        var (executor, _) = Harness(provider, o => o.ReadOnly = true);
        var service = new DataExplorerService(null!, executor);
        Assert.False(new DataExplorerProviderOptions { Name = "x", Description = "x" }.HasMaxRows);
        var whole = await service.ExecuteAsync(new QdDataExplorerRequest { Source = "db", Query = "SELECT n FROM t" });
        Assert.Equal(2500, whole.RowCount);
        Assert.False(whole.Truncated);
        var cut = await service.ExecuteAsync(new QdDataExplorerRequest { Source = "db", Query = "SELECT n FROM t", MaxRows = 100 });
        Assert.Equal(100, cut.RowCount);
        Assert.True(cut.Truncated);
        var api = await executor.ExecuteAsync(Q("SELECT n FROM t"), Alice);
        Assert.Equal(1000, api.RowCount);
        Assert.True(api.Truncated);
    }

    [Fact]
    public async Task AProviderThatWrapsOneWithoutAListingFallsBackToTheSchema()
    {
        var (executor, _) = Harness(new WrappingProvider(), o => o.ReadOnly = true);
        var page = await executor.ListObjectsAsync("db", new DataExplorerObjectsRequest(), Alice);
        Assert.True(page.Success);
        Assert.Equal(["users"], page.Value!.Items.Select(i => i.Name));
    }

    private sealed class WrappingProvider : IDataExplorerProvider
    {
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataExplorerResult { Success = true, Source = "db", Rows = [] });

        // Has the members, as a decorator does, and answers null: the inner provider has none
        public Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<DataExplorerObjectListing?>(null);

        public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default) =>
            Task.FromResult<DataExplorerSchemaResult?>(new DataExplorerSchemaResult { Source = "db", Tables = [new DataExplorerSchemaTable { Name = "users", Type = "table" }] });
    }

    // ── the SET rule (follow-up of the Node fix) ────────────────────────

    [Theory]
    [InlineData("SET @x := 2", "read")]
    [InlineData("SET @x := 2; SELECT @x + 1", "read")]
    [InlineData("SET @x := 2; DELETE FROM t", "delete")]
    [InlineData("SET GLOBAL x = 1", "other-write")]
    [InlineData("SELECT 1; SET GLOBAL x = 1", "other-write")]
    [InlineData("SET @x = 1 SET GLOBAL y = 2", "other-write")]
    public void VariableStatementsAreReads_EverythingElseSetIsAWrite(string text, string kind) =>
        Assert.Equal(kind, DataExplorerPolicy.StatementKind(DataExplorerLanguage.Sql, text).ToWireName());

    // ── the Mongo projection ────────────────────────────────────────────

    [Fact]
    public void AProjectionNeverHoldsAPathAndOneOfItsAncestors()
    {
        var projection = Qodalis.Server.Plugin.DataExplorer.Mongo.MongoSupport.ProjectionOf(["a", "a.b", "a.d.e", "x.y", "x", "secret.z"]);
        Assert.Equal(["a", "x", "secret.z", "_id"], projection.Names.ToArray());
        Assert.Equal(0, projection["_id"].AsInt32);
    }
}

/// <summary>The routes' answers to what no route test could reach before: an unexpected failure, a big body, a repeated key, a whole-number index.</summary>
[Collection(DataExplorerTimingCollection.Name)]
public sealed class DataExplorerFinalFixesRoutesTests : IAsyncLifetime
{
    private const string De = "/api/qd/data-explorer";
    private UsersTestHost _h = null!;
    private string _token = null!;

    private sealed class ThrowingSchema : IDataExplorerProvider
    {
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataExplorerResult { Success = true, Source = context.Options.Name, Columns = ["n"], Rows = [new object?[] { 1 }!], RowCount = 1 });

        public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("catalog unavailable (password=hunter2)");
    }

    public async Task InitializeAsync()
    {
        _h = await UsersTestHost.StartAsync(kestrel: false, configureQd: qd =>
        {
            qd.AddMcp();
            qd.AddDataExplorerProvider(new ThrowingSchema(), o => { o.Name = "thrower"; o.Description = "t"; });
        });
        var root = await _h.RootTokenAsync();
        _token = await _h.UserWithPermissionsAsync(root, "querier", "data:query", "commands:execute");
    }

    public Task DisposeAsync() => _h.DisposeAsync().AsTask();

    private async Task<(HttpStatusCode Status, string Text)> Send(HttpMethod method, string url, string? body)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _token);
        if (body != null) req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        var res = await _h.Client.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AnUnexpectedFailureIs500WithTheErrorShape_NoStackAndNoSecret()
    {
        var (status, text) = await Send(HttpMethod.Get, $"{De}/schema?source=thrower", null);
        Assert.Equal(HttpStatusCode.InternalServerError, status);
        var body = JsonSerializer.Deserialize<JsonElement>(text);
        Assert.Equal(["error", "errorCode"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("internal_error", body.GetProperty("errorCode").GetString());
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain(" at Qodalis", text);
    }

    [Fact]
    public async Task ABodyOverOneMegabyteIs413_OnTheRoutesAndOnMcp()
    {
        var big = "{\"source\":\"thrower\",\"query\":\"" + new string('a', 1024 * 1024 + 10) + "\"}";
        var (status, text) = await Send(HttpMethod.Post, $"{De}/execute", big);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
        Assert.Contains("request body too large", text);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Send(HttpMethod.Post, "/api/qd/mcp", big)).Status);
    }

    [Fact]
    public async Task ARepeatedKeyIs400NotAServerError()
    {
        var (status, text) = await Send(HttpMethod.Post, $"{De}/execute", "{\"source\":\"thrower\",\"source\":\"x\",\"query\":\"select 1\"}");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("error", text);
    }

    [Theory]
    [InlineData("1.0", HttpStatusCode.OK)]
    [InlineData("0", HttpStatusCode.OK)]
    [InlineData("1e0", HttpStatusCode.OK)]
    [InlineData("1.5", HttpStatusCode.BadRequest)]
    [InlineData("-1", HttpStatusCode.BadRequest)]
    [InlineData("\"x\"", HttpStatusCode.BadRequest)]
    [InlineData("1e400", HttpStatusCode.BadRequest)]
    public async Task TheStatementIndexAcceptsWholeNumbersInAnyForm(string statement, HttpStatusCode expected)
    {
        var (status, _) = await Send(HttpMethod.Post, $"{De}/execute", "{\"source\":\"thrower\",\"query\":\"select 1; select 2\",\"statement\":" + statement + "}");
        Assert.Equal(expected, status);
    }

    [Fact]
    public async Task AnUnknownParameterTypeIs400()
    {
        var (status, text) = await Send(HttpMethod.Post, $"{De}/execute", "{\"source\":\"thrower\",\"query\":\"select 1\",\"parameterTypes\":{\"a\":\"bignum\"}}");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("parameterTypes.a", text);
    }
}
