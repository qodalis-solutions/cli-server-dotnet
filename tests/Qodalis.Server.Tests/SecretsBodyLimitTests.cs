using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests;

/// <summary>Body limits: 1 MB everywhere, 2 MB on an import and its preview, 3 MB on a restore and its preview, so the routes' own limits can be reached (as Node).</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsBodyLimitTests
{
    private static string Text(int n) => new('a', n);

    private static async Task<(int Status, JsonElement Body)> Send(SecretsApiHost h, HttpMethod method, string path, string json, string? token = null)
    {
        var req = new HttpRequestMessage(method, $"{SecretsApiHost.V1}/secrets{path}") { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? h.Admin);
        var res = await h.Host.Client.SendAsync(req);
        return ((int)res.StatusCode, await UsersTestHost.ReadJsonAsync(res));
    }

    private static string Restore(int file) => JsonSerializer.Serialize(new { file = Text(file), passphrase = "a-long-passphrase-123" });

    private static void AssertParserRefused((int Status, JsonElement Body) r, string url)
    {
        Assert.True(r.Status == 413, $"{url}: {r.Status}");
        Assert.Equal("request body too large", r.Body.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("/restore")]
    [InlineData("/restore/preview")]
    public async Task ARestoreFileOf1_5Mb_IsAnsweredByTheRoute_NotTheParser(string url)
    {
        await using var h = await SecretsApiHost.StartAsync();
        var r = await Send(h, HttpMethod.Post, url, Restore(1_500_000));
        Assert.Equal(400, r.Status);
        Assert.False(r.Body.TryGetProperty("fields", out var f) && f.TryGetProperty("file", out _));
        Assert.NotEqual("request body too large", r.Body.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("/restore")]
    [InlineData("/restore/preview")]
    public async Task ARestoreFileOver2000000Characters_IsRefusedByTheRouteWithItsField(string url)
    {
        await using var h = await SecretsApiHost.StartAsync();
        var r = await Send(h, HttpMethod.Post, url, Restore(2_100_000));
        Assert.Equal(400, r.Status);
        Assert.Equal("is too large", r.Body.GetProperty("fields").GetProperty("file").GetString());
        Assert.Single(r.Body.GetProperty("fields").EnumerateObject());
    }

    [Theory]
    [InlineData("/import")]
    [InlineData("/import/preview")]
    public async Task AnImportContentOver1000000Characters_IsRefusedByTheRouteWithItsField(string url)
    {
        await using var h = await SecretsApiHost.StartAsync();
        var r = await Send(h, HttpMethod.Post, url, JsonSerializer.Serialize(new { format = "env", content = Text(1_200_000) }));
        Assert.Equal(400, r.Status);
        Assert.Equal("is too large", r.Body.GetProperty("fields").GetProperty("content").GetString());
        Assert.Single(r.Body.GetProperty("fields").EnumerateObject());
    }

    [Fact]
    public async Task AnImportBodyOf2_5Mb_Is413_AndSoIsARestoreBodyOf3_5Mb()
    {
        await using var h = await SecretsApiHost.StartAsync();
        foreach (var url in new[] { "/import", "/import/preview" })
            AssertParserRefused(await Send(h, HttpMethod.Post, url, JsonSerializer.Serialize(new { format = "env", content = Text(2_500_000) })), url);
        foreach (var url in new[] { "/restore", "/restore/preview" })
            AssertParserRefused(await Send(h, HttpMethod.Post, url, Restore(3_500_000)), url);
        // an import does not get the restore's 3 MB
        AssertParserRefused(await Send(h, HttpMethod.Post, "/import", Restore(2_500_000)), "/import");
    }

    [Fact]
    public async Task EverywhereElse_OneMegabyteStaysTheLimit()
    {
        await using var h = await SecretsApiHost.StartAsync();
        AssertParserRefused(await Send(h, HttpMethod.Put, "/x", JsonSerializer.Serialize(new { value = Text(1_500_000) })), "PUT /x");
        AssertParserRefused(await Send(h, HttpMethod.Post, "/folders", JsonSerializer.Serialize(new { name = Text(1_500_000) })), "/folders");
    }

    [Fact]
    public async Task TheDuplicateKeyCheck_StillRunsOnAnImportBody()
    {
        await using var h = await SecretsApiHost.StartAsync();
        var r = await Send(h, HttpMethod.Post, "/import/preview", "{\"format\":\"env\",\"content\":\"A=1\",\"content\":\"B=2\"}");
        Assert.Equal(400, r.Status);
        Assert.Equal("given twice", r.Body.GetProperty("fields").GetProperty("content").GetString());
    }
}
