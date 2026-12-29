using System.Text.Json;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>Environments on the routes (spec 1b.6): <c>?env=</c> on every secret route, the list of environments, resolved lists, 409 when the base is missing.</summary>
public sealed class SecretsEnvironmentsApiTests : IAsyncLifetime
{
    private SecretsApiHost _h = null!;

    public async Task InitializeAsync() => _h = await SecretsApiHost.StartAsync();

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private static Task<JsonElement> Json(HttpResponseMessage res) => UsersTestHost.ReadJsonAsync(res);

    private static int Status(HttpResponseMessage res) => (int)res.StatusCode;

    private Task<HttpResponseMessage> Call(HttpMethod method, string url, object? body = null) => _h.Host.SendAsync(method, $"secrets{url}", _h.Admin, body);

    [Fact]
    public async Task EnvOnTheRoutes_Put_Get_Versions_Reveal_Restore_Rotate_Activity_List_Delete_UnknownOrMalformedAre400_AMissingBaseIs409()
    {
        Assert.Equal(201, Status(await Call(HttpMethod.Put, "/prod/db", new { value = "base-value-1111" })));
        Assert.Equal(201, Status(await Call(HttpMethod.Put, "/prod/db?env=prod", new { value = "prod-value-1111" })));
        Assert.Equal(200, Status(await Call(HttpMethod.Put, "/prod/db?env=prod", new { value = "prod-value-2222" })));
        var unknown = await Call(HttpMethod.Put, "/prod/db?env=nope", new { value = "x-value-123456" });
        Assert.Equal(400, Status(unknown));
        var unknownBody = await Json(unknown);
        Assert.Equal("invalid", unknownBody.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.String, unknownBody.GetProperty("fields").GetProperty("env").ValueKind);
        Assert.Equal(400, Status(await Call(HttpMethod.Put, "/prod/db?env=Bad", new { value = "x-value-123456" })));
        var noBase = await Call(HttpMethod.Put, "/other?env=prod", new { value = "x-value-123456" });
        Assert.Equal(409, Status(noBase));
        Assert.Equal("no_base", (await Json(noBase)).GetProperty("code").GetString());
        var one = await Json(await Call(HttpMethod.Get, "/prod/db?env=prod"));
        Assert.Equal("prod/db", one.GetProperty("name").GetString());
        Assert.Equal("prod", one.GetProperty("environment").GetString());
        Assert.Equal(2, one.GetProperty("version").GetInt32());
        var baseItem = await Json(await Call(HttpMethod.Get, "/prod/db"));
        Assert.Equal(1, baseItem.GetProperty("version").GetInt32());
        Assert.Equal(["prod"], baseItem.GetProperty("environments").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(404, Status(await Call(HttpMethod.Get, "/prod/db?env=staging")));
        Assert.Equal([2, 1], (await Json(await Call(HttpMethod.Get, "/prod/db/-/versions?env=prod"))).GetProperty("items").EnumerateArray().Select(v => v.GetProperty("version").GetInt32()));
        Assert.Equal("prod-value-2222", (await Json(await Call(HttpMethod.Post, "/prod/db/-/reveal?env=prod", new { reason = "testing" }))).GetProperty("value").GetString());
        Assert.Equal("base-value-1111", (await Json(await Call(HttpMethod.Post, "/prod/db/-/reveal", new { reason = "testing" }))).GetProperty("value").GetString());
        Assert.Equal("prod-value-1111", (await Json(await Call(HttpMethod.Post, "/prod/db/-/versions/1/reveal?env=prod", new { }))).GetProperty("value").GetString());
        Assert.Equal(200, Status(await Call(HttpMethod.Post, "/prod/db/-/versions/1/restore?env=prod", new { })));
        Assert.Equal("prod-value-1111", (await Json(await Call(HttpMethod.Post, "/prod/db/-/reveal?env=prod", new { reason = "testing" }))).GetProperty("value").GetString());
        var rotated = await Call(HttpMethod.Post, "/prod/db/-/rotate?env=prod", new { generate = new { kind = "token" } });
        Assert.Equal(200, Status(rotated));
        var rotatedBody = await Json(rotated);
        Assert.Equal("prod", rotatedBody.GetProperty("environment").GetString());
        Assert.Equal(4, rotatedBody.GetProperty("version").GetInt32());
        Assert.Equal(1, (await Json(await Call(HttpMethod.Get, "/prod/db"))).GetProperty("version").GetInt32());
        await _h.AuditAsync(8);
        var activity = await Json(await Call(HttpMethod.Get, "/prod/db/-/activity?env=prod&kind=audit"));
        Assert.True(activity.GetProperty("items").GetArrayLength() > 0);
        Assert.All(activity.GetProperty("items").EnumerateArray(), i => Assert.StartsWith("prod/db@prod", i.GetProperty("details").GetString()));
        var listed = await Json(await Call(HttpMethod.Get, "?env=prod"));
        Assert.Equal([("prod/db", "prod")], listed.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("name").GetString()!, i.GetProperty("environment").GetString()!)));
        var first = (await Json(await Call(HttpMethod.Get, ""))).GetProperty("items")[0];
        Assert.Equal("prod/db", first.GetProperty("name").GetString());
        Assert.Equal(["prod"], first.GetProperty("environments").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(200, Status(await Call(HttpMethod.Delete, "/prod/db?env=prod")));
        Assert.Equal(0, (await Json(await Call(HttpMethod.Get, "/prod/db"))).GetProperty("environments").GetArrayLength());
        var overview = await Json(await Call(HttpMethod.Get, "/overview"));
        Assert.Equal(JsonValueKind.Null, overview.GetProperty("environment").ValueKind);
        Assert.Equal(["dev", "staging", "prod"], overview.GetProperty("environments").EnumerateArray().Select(e => e.GetString()));
        Assert.DoesNotContain("value-", string.Join("", (await _h.AuditAsync(0)).Select(e => e.Details)));
    }

    [Fact]
    public async Task EnvironmentsAnswersCurrentAndKnown_AndAResolvedListShowsWhatAnEnvironmentResolves_WithPaging()
    {
        var envs = await Json(await Call(HttpMethod.Get, "/environments"));
        Assert.Equal(JsonValueKind.Null, envs.GetProperty("current").ValueKind);
        Assert.Equal(["dev", "staging", "prod"], envs.GetProperty("known").EnumerateArray().Select(e => e.GetString()));
        await Call(HttpMethod.Put, "/a", new { value = "a-base-value-1" });
        await Call(HttpMethod.Put, "/b", new { value = "b-base-value-1" });
        await Call(HttpMethod.Put, "/b?env=prod", new { value = "b-prod-value-1" });
        await Call(HttpMethod.Put, "/c?env=prod", new { value = "c-prod-value-1" }); // no base: not listed as a secret
        var own = await Json(await Call(HttpMethod.Get, "/?env=prod"));
        Assert.Equal(["b"], own.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        var all = await Json(await Call(HttpMethod.Get, "/?env=prod&resolved=true"));
        Assert.Equal(2, all.GetProperty("total").GetInt32());
        var items = all.GetProperty("items");
        Assert.Equal("a", items[0].GetProperty("name").GetString());
        Assert.True(items[0].GetProperty("fallback").GetBoolean());
        Assert.Equal("b", items[1].GetProperty("name").GetString());
        Assert.Equal("prod", items[1].GetProperty("environment").GetString());
        Assert.False(items[1].TryGetProperty("fallback", out _));
        var page = await Json(await Call(HttpMethod.Get, "/?env=prod&resolved=true&size=1&page=2"));
        Assert.Equal(2, page.GetProperty("total").GetInt32());
        Assert.Equal(["b"], page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString()));
        Assert.Equal(404, Status(await Call(HttpMethod.Get, "/a?env=prod")));
        var fallback = await Json(await Call(HttpMethod.Get, "/a?env=prod&resolved=true"));
        Assert.Equal("a", fallback.GetProperty("name").GetString());
        Assert.True(fallback.GetProperty("fallback").GetBoolean());
        var own2 = await Json(await Call(HttpMethod.Get, "/b?env=prod&resolved=true"));
        Assert.Equal("prod", own2.GetProperty("environment").GetString());
    }
}
