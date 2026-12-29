using System.Text.Json;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// Expiry, rotate, generate, activity and the overview on the API (port of Node's <c>secrets-types-api.test.ts</c>, "second round, part two", and the activity blocks of
/// <c>secrets-consumers.test.ts</c>).
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsExpiryApiTests : IAsyncLifetime
{
    private const string Pw = "zx9-very-secret-password-zx9";
    private const long Day = 86_400_000;
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    private static int S(HttpResponseMessage res) => (int)res.StatusCode;

    private static string Iso(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static string[] Names(JsonElement body) => [.. body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()!)];

    [Fact]
    public async Task Overview_CountsThePageHeader_TotalByTypeByStatusUnreadableNeverUsedPlainTextMountsAndTheKey()
    {
        Assert.Equal(201, S(await _h.Put("prod/a", new { value = "value-aaa-111" })));
        Assert.Equal(201, S(await _h.Put("prod/b", new { type = "login", fields = new { password = "value-bbb-111" }, expiresAt = Iso(Now - Day) })));
        Assert.Equal(201, S(await _h.Put("prod/c", new { value = "value-ccc-111", expiresAt = Iso(Now + Day) })));
        _h.Vault.Use("flow:x").Get("prod/a");
        var res = await _h.Get("/overview", _h.Reader);
        Assert.Equal(200, S(res));
        var body = await Json(res);
        Assert.Equal(3, body.GetProperty("total").GetInt32());
        var byType = body.GetProperty("byType");
        Assert.Equal((2, 1, 0, 0, 0, 0), (byType.GetProperty("text").GetInt32(), byType.GetProperty("login").GetInt32(), byType.GetProperty("keyvalue").GetInt32(), byType.GetProperty("json").GetInt32(), byType.GetProperty("certificate").GetInt32(), byType.GetProperty("file").GetInt32()));
        var byStatus = body.GetProperty("byStatus");
        Assert.Equal((1, 1, 0, 1), (byStatus.GetProperty("ok").GetInt32(), byStatus.GetProperty("due_soon").GetInt32(), byStatus.GetProperty("overdue").GetInt32(), byStatus.GetProperty("expired").GetInt32()));
        Assert.Equal((0, 2), (body.GetProperty("unreadable").GetInt32(), body.GetProperty("neverUsed").GetInt32()));
        Assert.Equal(JsonValueKind.Number, body.GetProperty("plainTextSettings").ValueKind);
        Assert.Equal(0, body.GetProperty("mounts").GetArrayLength());
        Assert.Equal(0, body.GetProperty("key").GetProperty("needsRekey").GetInt32());
        Assert.Equal(JsonValueKind.String, body.GetProperty("key").GetProperty("keySource").ValueKind);
        Assert.Equal(["total", "byType", "byStatus", "unreadable", "neverUsed", "key", "environment", "environments", "plainTextSettings", "mounts"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal("no-store", (await _h.Get("/overview", _h.Reader)).Headers.CacheControl?.ToString());
        Assert.Equal(403, S(await _h.Get("/overview", _h.Nobody)));
    }

    [Fact]
    public async Task Put_TakesExpiresAtRotateEveryDaysAndOnExpiry_AnswersThemWithRotationDueAtAndStatus_NullClears_TheListFiltersByStatus()
    {
        var in3 = Iso(Now + 3 * Day);
        var put = await _h.Put("k/one", new { value = "value-one-1111", expiresAt = in3, rotateEveryDays = 30, onExpiry = "block" });
        Assert.Equal(201, S(put));
        var body = await Json(put);
        Assert.Equal(in3, body.GetProperty("expiresAt").GetString());
        Assert.Equal(30, body.GetProperty("rotateEveryDays").GetInt32());
        Assert.Equal("block", body.GetProperty("onExpiry").GetString());
        Assert.Equal("due_soon", body.GetProperty("status").GetString());
        Assert.Equal(1, body.GetProperty("version").GetInt32());
        Assert.Equal(JsonValueKind.String, body.GetProperty("rotationDueAt").ValueKind);
        // the record's own order: the dates sit before the version, then readable, onExpiry, status, rotationDueAt
        Assert.Equal(["name", "owner", "managed", "createdAt", "updatedAt", "type", "expiresAt", "rotateEveryDays", "version", "rotatedAt", "kid", "fields", "readable", "environments", "onExpiry", "status", "rotationDueAt", "usedBy"], body.EnumerateObject().Select(p => p.Name));
        var cleared = await Json(await _h.Put("k/one", new { expiresAt = (string?)null, rotateEveryDays = (int?)null }));
        Assert.Equal("ok", cleared.GetProperty("status").GetString());
        Assert.Equal(1, cleared.GetProperty("version").GetInt32());
        Assert.False(cleared.TryGetProperty("expiresAt", out _));
        var bad = await _h.Put("k/one", new { rotateEveryDays = 0 });
        Assert.Equal(400, S(bad));
        var badBody = await Json(bad);
        Assert.Equal("invalid", badBody.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.String, badBody.GetProperty("fields").GetProperty("rotateEveryDays").ValueKind);
        Assert.Equal(400, S(await _h.Put("k/one", new { expiresAt = 5 })));
        Assert.Equal(400, S(await _h.Put("k/one", new { onExpiry = "maybe" })));
        Assert.Equal(400, S(await _h.Put("k/one", new { rotateEveryDays = "30" })));
        Assert.Equal(201, S(await _h.Put("k/two", new { value = "value-two-1111", expiresAt = in3 })));
        Assert.Equal(["k/two"], Names(await Json(await _h.Get("?status=due_soon", _h.Reader))));
        Assert.Equal(400, S(await _h.Get("?status=nope", _h.Reader)));
        Assert.Equal(200, S(await _h.Get("?sort=expiresAt", _h.Reader)));
    }

    [Fact]
    public async Task Generate_AnswersValueAndEntropyBits_StoresAndLogsNothing_ABadOptionIs400WithTheField()
    {
        var res = await _h.Post("/generate", new { kind = "password", length = 20, symbols = false });
        Assert.Equal(200, S(res));
        var body = await Json(res);
        Assert.Matches("^[A-Za-z0-9]{20}$", body.GetProperty("value").GetString());
        Assert.True(body.GetProperty("entropyBits").GetInt32() > 100);
        Assert.Equal(["value", "entropyBits"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(4, (await Json(await _h.Post("/generate", new { kind = "passphrase", words = 4 }))).GetProperty("value").GetString()!.Split('-').Length);
        Assert.Equal(403, S(await _h.Post("/generate", new { kind = "hex" }, _h.Reader)));
        var bad = await _h.Post("/generate", new { kind = "password", length = 2 });
        Assert.Equal(400, S(bad));
        var badBody = await Json(bad);
        Assert.Equal("invalid", badBody.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.String, badBody.GetProperty("fields").GetProperty("length").ValueKind);
        Assert.Equal(JsonValueKind.String, (await Json(await _h.Post("/generate", new { kind = "bogus" }))).GetProperty("fields").GetProperty("kind").ValueKind);
        Assert.Equal(400, S(await _h.Post("/generate", new { })));
        Assert.Equal(400, S(await _h.Post("/generate", new[] { 1, 2 })));
        Assert.Empty(await _h.AuditAsync(0));
        Assert.Equal(0, (await Json(await _h.Get("", _h.Reader))).GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task Rotate_MakesANewVersionFromAGeneratedValue_NeverAnswered_AuditsIt_NeedsWrite_RefusesManagedAndUnknown()
    {
        await _h.Put("prod/db", new { type = "login", fields = new { username = "ann", password = Pw } });
        var res = await _h.Post("/prod/db/-/rotate", new { generate = new { kind = "token" }, comment = "quarterly" });
        Assert.Equal(200, S(res));
        var body = await Json(res);
        Assert.Equal(("prod/db", 2), (body.GetProperty("name").GetString(), body.GetProperty("version").GetInt32()));
        var now = _h.Vault.Get("prod/db")!;
        Assert.DoesNotContain(now, body.GetRawText());
        Assert.Matches("^[A-Za-z0-9_-]{43}$", now);
        Assert.Equal("ann", _h.Vault.Get("prod/db", "username"));
        var audit = await _h.AuditAsync(2);
        Assert.Equal("prod/db", audit.Single(a => a.Event == "secrets.rotate").Details);
        Assert.DoesNotContain(audit, a => (a.Details ?? "").Contains(now));
        Assert.Equal(403, S(await _h.Post("/prod/db/-/rotate", new { generate = new { kind = "token" } }, _h.Reader)));
        var none = await _h.Post("/prod/none/-/rotate", new { generate = new { kind = "token" } });
        Assert.Equal(404, S(none));
        Assert.Equal("not_found", (await Json(none)).GetProperty("code").GetString());
        var empty = await _h.Post("/prod/db/-/rotate", new { });
        Assert.Equal("invalid", (await Json(empty)).GetProperty("code").GetString());
        Assert.Equal(3, (await Json(await _h.Post("/prod/db/-/rotate", new { value = "by-hand-value-1", field = "username" }))).GetProperty("version").GetInt32());
        Assert.Equal("by-hand-value-1", _h.Vault.Get("prod/db", "username"));
        var versions = await Json(await _h.Get("/prod/db/-/versions", _h.Reader));
        var second = versions.GetProperty("items")[1];
        Assert.Equal((2, "quarterly"), (second.GetProperty("version").GetInt32(), second.GetProperty("comment").GetString()));
        Assert.Equal(400, S(await _h.Post("/prod/db/-/rotate", new { value = 5 })));
        Assert.Equal(400, S(await _h.Post("/prod/db/-/rotate", new { generate = "token" })));
        Assert.Equal(400, S(await _h.Post("/prod/db/-/rotate", new { value = "x-value-1111", comment = new string('c', 201) })));
    }

    [Fact]
    public async Task Activity_MergesTheAuditOfThatSecretWithItsUsagePerConsumer_NewestFirst_FilteredByKind_Paged_NoValue()
    {
        await _h.Put("prod/db", new { type = "login", fields = new { password = Pw } });
        await _h.Put("prod/other", new { value = "other-value-111" });
        Assert.Equal(200, S(await _h.Post("/prod/db/-/reveal", new { field = "password" }, _h.Revealer)));
        _h.Vault.Use("flow:nightly").Get("prod/db");
        _h.Vault.Use("flow:nightly").Get("prod/db");
        _h.Vault.Use("connection:main").Get("prod/db");
        await _h.AuditAsync(3);
        var res = await _h.Get("/prod/db/-/activity", _h.Reader);
        Assert.Equal(200, S(res));
        var body = await Json(res);
        var items = body.GetProperty("items").EnumerateArray().ToList();
        var usage = items.Where(i => i.GetProperty("kind").GetString() == "usage").ToList();
        Assert.Equal(["connection:main:1", "flow:nightly:2"], usage.Select(i => $"{i.GetProperty("consumer").GetString()}:{i.GetProperty("count").GetInt32()}").Order(StringComparer.Ordinal));
        Assert.Equal(["kind", "at", "consumer", "firstUsedAt", "lastUsedAt", "count"], usage[0].EnumerateObject().Select(p => p.Name));
        var audit = items.Where(i => i.GetProperty("kind").GetString() == "audit").ToList();
        Assert.Equal(["secrets.create", "secrets.reveal"], audit.Select(i => i.GetProperty("event").GetString()!).Order(StringComparer.Ordinal));
        Assert.Equal(["kind", "at", "event", "actor", "details"], audit[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal(4, body.GetProperty("total").GetInt32());
        var text = body.GetRawText();
        Assert.DoesNotContain(Pw, text);
        Assert.DoesNotContain("prod/other", text);
        // newest first
        var ats = items.Select(i => i.GetProperty("at").GetString()!).ToList();
        Assert.Equal(ats.OrderByDescending(a => a, StringComparer.Ordinal), ats);
        var onlyAudit = await Json(await _h.Get("/prod/db/-/activity?kind=audit&size=1&page=2", _h.Reader));
        Assert.Equal(1, onlyAudit.GetProperty("items").GetArrayLength());
        Assert.Equal(2, onlyAudit.GetProperty("total").GetInt32());
        Assert.Equal(400, S(await _h.Get("/prod/db/-/activity?kind=nope", _h.Reader)));
        Assert.Equal(404, S(await _h.Get("/prod/none/-/activity", _h.Reader)));
        Assert.Equal(403, S(await _h.Get("/prod/db/-/activity", _h.Nobody)));
    }

    [Fact]
    public async Task ListItemAndGetCarryLastUsedAtAfterAUse_NeverUsedLeavesTheUsedOneOut()
    {
        await _h.Put("u/used", new { value = "used-value-1111" });
        await _h.Put("u/idle", new { value = "idle-value-1111" });
        _h.Vault.Use("plugin:p").Get("u/used");
        Assert.Equal(["u/idle"], Names(await Json(await _h.Get("?neverUsed=true", _h.Reader))));
        Assert.Equal(JsonValueKind.String, (await Json(await _h.Get("/u/used", _h.Reader))).GetProperty("lastUsedAt").ValueKind);
        Assert.Equal(["u/used", "u/idle"], Names(await Json(await _h.Get("?sort=lastUsedAt&dir=desc", _h.Reader))));
    }

    [Fact]
    public async Task TheAuditPartOfTheActivityAsksTheStoreForThatSecretOnly_InBoundedPages_NeverTheWholeLog()
    {
        await _h.Put("prod/db", new { value = "db-value-12345" });
        await _h.AuditAsync(1);
        _h.Audit.Queries.Clear();
        Assert.Equal(200, S(await _h.Get("/prod/db/-/activity?kind=audit", _h.Reader)));
        List<AuditQueryOptions> queries;
        lock (_h.Audit.Queries) queries = [.. _h.Audit.Queries];
        Assert.NotEmpty(queries);
        foreach (var q in queries)
        {
            // the secret, and the folders above it (their rule changes are part of its activity)
            Assert.Contains(q.Q, new[] { "prod/db", "prod" });
            Assert.NotNull(q.Limit);
            Assert.True(q.Limit <= 500);
        }
    }
}
