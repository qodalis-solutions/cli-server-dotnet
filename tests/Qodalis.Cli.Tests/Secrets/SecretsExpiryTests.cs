using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>Expiry and rotation on the service (spec 1b.3; Node <c>secrets-expiry.test.ts</c>, the service blocks) and the use counters of the vault (Node <c>secrets-usage.test.ts</c>, second block).</summary>
public sealed class SecretsExpiryTests : IDisposable
{
    private const long Day = 86_400_000;
    private readonly SecretsTempDir _dir = new();
    private readonly List<CliSecrets> _started = [];
    private long _clock = DateTimeOffset.Parse("2026-12-28T12:00:00.000Z").ToUnixTimeMilliseconds();

    public void Dispose()
    {
        foreach (var s in _started) s.Stop();
        _dir.Dispose();
    }

    private string Iso(long ms) => CliSecretExpiry.Iso(ms);

    private async Task<CliSecrets> Make(CliSecretUsageStore? usage = null, ICliSecretRandom? random = null)
    {
        var s = new CliSecrets(new CliSecretsOptions
        {
            Store = new JsonFileSecretStore(_dir.File("secrets.json")), Keys = KeysOf(1), Logger = new SecretsTestLogger(),
            Clock = () => _clock, DueSoonDays = () => 14, Usage = usage, Random = random,
        });
        _started.Add(s);
        await s.StartAsync();
        return s;
    }

    private static CliSecretPut Text(string value, CliSecretDates? dates = null, string? comment = null, string? by = null) => new() { Value = value, Dates = dates, Comment = comment, By = by };

    private static CliSecretDates Dates(string? expiresAt = null, bool setExpires = false, double? every = null, bool setEvery = false, string? onExpiry = null) =>
        new() { ExpiresAt = expiresAt, ExpiresAtSet = setExpires || expiresAt != null, RotateEveryDays = every, RotateEveryDaysSet = setEvery || every != null, OnExpiry = onExpiry };

    [Fact]
    public async Task Expiry_IsSetDerivedAndClearedWithNull_AChangeOfDatesMakesNoVersion()
    {
        var s = await Make();
        var created = await s.PutAsync("a/b", Text("value-one-1", Dates(Iso(_clock + 5 * Day), every: 30, onExpiry: "block")));
        Assert.Equal((Iso(_clock + 5 * Day), 30, "block", "due_soon", 1L), (created.ExpiresAt, created.RotateEveryDays, created.OnExpiry, created.Status, created.Version));
        Assert.Equal(Iso(CliSecretExpiry.ParseMs(created.RotatedAt)!.Value + 30 * Day), created.RotationDueAt);
        var moved = await s.PutAsync("a/b", new CliSecretPut { Dates = Dates(Iso(_clock + 90 * Day)) });
        Assert.Equal(("ok", 1L, "block"), (moved.Status, moved.Version, moved.OnExpiry));
        var cleared = await s.PutAsync("a/b", new CliSecretPut { Dates = Dates(setExpires: true, setEvery: true, onExpiry: "warn") });
        Assert.Null(cleared.ExpiresAt);
        Assert.Null(cleared.RotateEveryDays);
        Assert.Null(cleared.RotationDueAt);
        Assert.Equal(("warn", "ok", 1L), (cleared.OnExpiry, cleared.Status, cleared.Version));
    }

    [Fact]
    public async Task ABadDate_ARotationPeriodOutside1To3650_AndAnUnknownOnExpiry_AreRefusedNamingTheField()
    {
        var s = await Make();
        async Task<CliSecretFieldsException> Bad(CliSecretDates dates) => await Assert.ThrowsAsync<CliSecretFieldsException>(() => s.PutAsync("x", Text("abcd-efgh", dates)));
        Assert.Contains("expiresAt", (await Bad(Dates("tomorrow"))).Fields.Keys);
        Assert.NotNull(await Bad(Dates(every: 0)));
        Assert.Contains("rotateEveryDays", (await Bad(Dates(every: 3651))).Fields.Keys);
        Assert.NotNull(await Bad(Dates(every: 1.5)));
        Assert.Contains("onExpiry", (await Bad(Dates(onExpiry: "ignore"))).Fields.Keys);
        Assert.Null(await s.DescribeAsync("x"));
    }

    [Fact]
    public async Task ADateWithoutAZoneIsUtc_AndTheFormsOfTheDocumentationParse()
    {
        var s = await Make();
        Assert.Equal("2027-01-31T00:00:00.000Z", (await s.PutAsync("d1", Text("abcd-efgh", Dates("2027-01-31")))).ExpiresAt);
        Assert.Equal("2027-01-31T12:00:00.000Z", (await s.PutAsync("d2", Text("abcd-efgh", Dates("2027-01-31T12:00:00Z")))).ExpiresAt);
        Assert.Equal("2027-01-31T12:30:00.000Z", (await s.PutAsync("d3", Text("abcd-efgh", Dates("2027-01-31 12:30")))).ExpiresAt);
        Assert.Equal("2027-01-31T11:00:00.000Z", (await s.PutAsync("d4", Text("abcd-efgh", Dates("2027-01-31T12:00:00+01:00")))).ExpiresAt);
    }

    [Fact]
    public async Task AnExpiredSecretStillResolvesWithWarn_AndIsUnresolvedWithBlock_OverdueNeverBlocks()
    {
        var s = await Make();
        await s.PutAsync("w", Text("warn-value-1", Dates(Iso(_clock + Day))));
        await s.PutAsync("b", Text("block-value-1", Dates(Iso(_clock + Day), onExpiry: "block")));
        await s.PutAsync("o", Text("overdue-val-1", Dates(every: 1, onExpiry: "block")));
        Assert.Equal("block-value-1", s.Get("b"));
        _clock += 2 * Day;
        Assert.Equal("expired", (await s.DescribeAsync("w"))!.Status);
        Assert.Equal("warn-value-1", s.Get("w"));
        Assert.Null(s.Get("b"));
        Assert.Null(s.Resolve("secret://b"));
        var b = (await s.DescribeAsync("b"))!;
        Assert.Equal(("expired", true), (b.Status, b.Readable));
        Assert.Equal("overdue", (await s.DescribeAsync("o"))!.Status);
        Assert.Equal("overdue-val-1", s.Get("o"));
    }

    [Fact]
    public async Task ACertificateExpiresAtItsNotAfterUnlessItHasItsOwnDate()
    {
        var s = await Make();
        var old = Section("secretFields").GetProperty("certificates").GetProperty("expired").GetProperty("certificate").GetString()!;
        var info = await s.PutAsync("tls/old", new CliSecretPut { Type = "certificate", Fields = new JsonObject { ["certificate"] = old } });
        Assert.Equal("expired", info.Status);
        Assert.Equal(info.Certificate!.NotAfter, info.ExpiresAt);
        var own = await s.PutAsync("tls/old2", new CliSecretPut { Type = "certificate", Fields = new JsonObject { ["certificate"] = old }, Dates = Dates(Iso(_clock + 400 * Day)) });
        Assert.Equal("ok", own.Status);
    }

    [Fact]
    public async Task List_FiltersByStatusAndSortsByExpiresAt_TheSecretsWithNoDateLast()
    {
        var s = await Make();
        await s.PutAsync("far", Text("far-value-xx", Dates(Iso(_clock + 300 * Day))));
        await s.PutAsync("soon", Text("soon-value-x", Dates(Iso(_clock + 3 * Day))));
        await s.PutAsync("none", Text("none-value-x"));
        await s.PutAsync("gone", Text("gone-value-x", Dates(Iso(_clock - Day))));
        static IEnumerable<string> Names(CliSecretPage p) => p.Items.Select(i => i.Name);
        Assert.Equal(["soon"], Names(await s.ListAsync(new CliSecretFilter { Status = "due_soon" })));
        Assert.Equal(["gone"], Names(await s.ListAsync(new CliSecretFilter { Status = "expired" })));
        Assert.Equal(["gone", "soon", "far", "none"], Names(await s.ListAsync(new CliSecretFilter { Sort = "expiresAt" })));
        Assert.Equal(["far", "soon", "gone", "none"], Names(await s.ListAsync(new CliSecretFilter { Sort = "expiresAt", Dir = "desc" })));
    }

    [Fact]
    public async Task Rotate_AGeneratedValueIsANewVersionWithTheComment_AndNoValueIsReturned()
    {
        var s = await Make();
        await s.PutAsync("t", Text("old-value-123"));
        var info = await s.RotateAsync("t", new CliSecretRotate { Generate = new JsonObject { ["kind"] = "token" }, Comment = "quarterly", By = "ann" });
        Assert.Equal(2, info.Version);
        Assert.DoesNotContain(s.Get("t")!, System.Text.Json.JsonSerializer.Serialize(info));
        Assert.Matches("^[A-Za-z0-9_-]{43}$", s.Get("t")!);
        var first = (await s.VersionsAsync("t")).Items[0];
        Assert.Equal((2L, "ann", "quarterly", true), (first.Version, first.CreatedBy, first.Comment, first.Current));
        Assert.Equal("old-value-123", await s.RevealVersionAsync("t", 1));
    }

    [Fact]
    public async Task Rotate_ALoginRotatesItsPasswordByDefault_AKeyvalueNeedsTheField_AGivenValueIsUsed_ACertificateOrFileCannotRotate()
    {
        var s = await Make();
        await s.PutAsync("l", new CliSecretPut { Type = "login", Fields = new JsonObject { ["username"] = "ann", ["password"] = "pw-original-1" } });
        await s.RotateAsync("l", new CliSecretRotate { Generate = new JsonObject { ["kind"] = "password", ["length"] = 20 } });
        Assert.Equal("ann", s.Get("l", "username"));
        Assert.Equal(20, s.Get("l")!.Length);
        await s.PutAsync("kv", new CliSecretPut { Type = "keyvalue", Fields = new JsonObject { ["A"] = "one-111", ["B"] = "two-222" } });
        await Assert.ThrowsAsync<CliSecretFieldsException>(() => s.RotateAsync("kv", new CliSecretRotate { Generate = new JsonObject { ["kind"] = "hex" } }));
        await s.RotateAsync("kv", new CliSecretRotate { Generate = new JsonObject { ["kind"] = "hex", ["length"] = 4 }, Field = "B" });
        Assert.Equal("one-111", s.Get("kv", "A"));
        Assert.Matches("^[0-9a-f]{8}$", s.Get("kv", "B")!);
        await s.RotateAsync("l", new CliSecretRotate { Value = "given-by-hand-1", Comment = "by hand" });
        Assert.Equal("given-by-hand-1", s.Get("l"));
        await Assert.ThrowsAsync<CliSecretFieldsException>(() => s.RotateAsync("l", new CliSecretRotate()));
        await Assert.ThrowsAsync<CliSecretFieldsException>(() => s.RotateAsync("l", new CliSecretRotate { Value = "x", Generate = new JsonObject { ["kind"] = "hex" } }));
        await s.PutAsync("c", new CliSecretPut { Type = "certificate", Fields = new JsonObject { ["certificate"] = Section("secretFields").GetProperty("certificates").GetProperty("a").GetProperty("certificate").GetString() } });
        await Assert.ThrowsAsync<CliSecretFieldsException>(() => s.RotateAsync("c", new CliSecretRotate { Generate = new JsonObject { ["kind"] = "hex" }, Field = "certificate" }));
        await Assert.ThrowsAsync<CliSecretNotFoundException>(() => s.RotateAsync("nope", new CliSecretRotate { Value = "x" }));
    }

    [Fact]
    public async Task Rotation_SetsRotatedAt_WhichMovesTheRotationDueDate()
    {
        var s = await Make();
        await s.PutAsync("r", Text("rot-value-1", Dates(every: 30)));
        _clock += 40 * Day;
        Assert.Equal("overdue", (await s.DescribeAsync("r"))!.Status);
        await s.RotateAsync("r", new CliSecretRotate { Generate = new JsonObject { ["kind"] = "hex" } });
        var info = (await s.DescribeAsync("r"))!;
        Assert.Equal(("ok", Iso(_clock)), (info.Status, info.RotatedAt));
    }

    [Fact]
    public async Task TheDatesSurviveAWriteOfTheValue_AndAreStoredInTheRecord()
    {
        var s = await Make();
        await s.PutAsync("k", Text("value-one-1", Dates(Iso(_clock + 50 * Day), every: 20, onExpiry: "block")));
        await s.PutAsync("k", Text("value-two-2"));
        var item = JsonNode.Parse(File.ReadAllText(_dir.File("secrets.json")))!["items"]![0]!;
        Assert.Equal(Iso(_clock + 50 * Day), item["expiresAt"]!.GetValue<string>());
        Assert.Equal(20, item["rotateEveryDays"]!.GetValue<int>());
        Assert.Equal("block", item["onExpiry"]!.GetValue<string>());
        var warn = await s.PutAsync("k", new CliSecretPut { Dates = Dates(onExpiry: "warn") });
        Assert.Equal("warn", warn.OnExpiry);
        Assert.Null(JsonNode.Parse(File.ReadAllText(_dir.File("secrets.json")))!["items"]![0]!["onExpiry"]);
    }

    // ---- use counters of the vault

    [Fact]
    public async Task AConsumerViewCountsEachSuccessfulRead_APluginViewCountsAsPluginId_APlainReadCountsNothing()
    {
        var usage = new CliSecretUsageStore(null, () => _clock);
        var s = await Make(usage);
        await s.SetAsync("shared", "shared-value-1");
        await s.PutAsync("p", new CliSecretPut { Type = "login", Fields = new JsonObject { ["password"] = "pw-value-1111", ["username"] = "ann" } });
        s.Get("shared");
        Assert.Empty(usage.Consumers("shared"));
        var flow = s.Use("flow:nightly");
        Assert.Equal("shared-value-1", flow.Get("shared"));
        Assert.Equal("ann", flow.Resolve("secret://p#username"));
        Assert.Null(flow.Get("missing"));
        Assert.Equal("plain text", flow.Resolve("plain text"));
        Assert.Single(usage.Consumers("shared"));
        var row = usage.Consumers("p")[0];
        Assert.Equal(("flow:nightly", 1), (row.Consumer, row.Count));
        Assert.Empty(usage.Consumers("missing"));
        var plugin = s.Scoped("weather");
        Assert.Equal("shared-value-1", plugin.Get("shared"));
        Assert.Equal(["flow:nightly", "plugin:weather"], usage.Consumers("shared").Select(r => r.Consumer).Order());
    }

    [Fact]
    public async Task LastUsedAtIsInTheInfo_NeverUsedFilters_LastUsedAtSortsNeverUsedLast_AndDeleteForgetsTheCounters()
    {
        var usage = new CliSecretUsageStore(null, () => _clock);
        var s = await Make(usage);
        foreach (var n in new[] { "a", "b", "c" }) await s.SetAsync(n, $"{n}-value-1111");
        s.Use("x").Get("b");
        _clock += Day;
        s.Use("x").Get("a");
        Assert.Equal(Iso(_clock), (await s.DescribeAsync("a"))!.LastUsedAt);
        Assert.Null((await s.DescribeAsync("c"))!.LastUsedAt);
        static IEnumerable<string> Names(CliSecretPage p) => p.Items.Select(i => i.Name);
        Assert.Equal(["c"], Names(await s.ListAsync(new CliSecretFilter { NeverUsed = true })));
        Assert.Equal(["a", "b", "c"], Names(await s.ListAsync(new CliSecretFilter { Sort = "lastUsedAt", Dir = "desc" })));
        Assert.Equal(["b", "a", "c"], Names(await s.ListAsync(new CliSecretFilter { Sort = "lastUsedAt" })));
        _clock += 100 * Day;
        Assert.Equal(["a", "b", "c"], Names(await s.ListAsync(new CliSecretFilter { NeverUsed = true })));
        await s.DeleteAsync("a");
        Assert.Empty(usage.Consumers("a"));
    }

    [Fact]
    public async Task TheOverviewCountsTheUnmanagedSecretsByTypeAndStatus()
    {
        var usage = new CliSecretUsageStore(null, () => _clock);
        var s = await Make(usage);
        await s.PutAsync("a", Text("a-value-1111", Dates(Iso(_clock - Day))));
        await s.PutAsync("b", new CliSecretPut { Type = "login", Fields = new JsonObject { ["password"] = "pw-value-1111" } });
        await s.PutAsync("config:p:s:k", new CliSecretPut { Value = "managed-val-1", Managed = true });
        s.Use("x").Get("b");
        var o = s.Overview();
        Assert.Equal((2, 1, 1, 0, 1), (o.Total, o.ByType["text"], o.ByType["login"], o.Unreadable, o.NeverUsed));
        Assert.Equal((1, 1, 0, 0), (o.ByStatus["expired"], o.ByStatus["ok"], o.ByStatus["due_soon"], o.ByStatus["overdue"]));
        Assert.Equal(0, o.NeedsRekey);
        Assert.Equal(3, s.ListSync().Count);
    }
}
