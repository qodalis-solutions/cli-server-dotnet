using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Qodalis.Server.Tests.Connections;
using Qodalis.Server.Tests.DataSources;
using Qodalis.Server.Tests.Helpers;
using Qodalis.Server.Tests.Secrets;

namespace Qodalis.Server.Tests;

/// <summary>
/// The bodies of the secrets, connections and data source routes are read up to 1 MB (Node's <c>express.json({ limit: '1mb' })</c>), in one buffer, and only when the
/// content type is JSON: a body over it is 413 <c>{ error: "request body too large" }</c> whoever sends it, an unauthenticated caller costs nothing.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class RequestBodyLimitTests
{
    private static string Big(int bytes) => "{\"value\":\"" + new string('a', bytes) + "\"}";

    private static async Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string path, string? token, string body, string contentType = "application/json", bool chunked = false)
    {
        var req = new HttpRequestMessage(method, path);
        if (token != null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = chunked ? new ChunkedContent(body, contentType) : new StringContent(body, Encoding.UTF8, contentType);
        return await client.SendAsync(req);
    }

    /// <summary>A body sent without a length (chunked).</summary>
    private sealed class ChunkedContent : HttpContent
    {
        private readonly byte[] _bytes;

        public ChunkedContent(string text, string contentType)
        {
            _bytes = Encoding.UTF8.GetBytes(text);
            Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            for (var i = 0; i < _bytes.Length; i += 8192) await stream.WriteAsync(_bytes.AsMemory(i, Math.Min(8192, _bytes.Length - i)));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    private static async Task AssertTooLarge(HttpResponseMessage res)
    {
        Assert.Equal(413, (int)res.StatusCode);
        Assert.Equal("request body too large", (await UsersTestHost.ReadJsonAsync(res)).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("PUT", "secrets/big")]
    [InlineData("POST", "secrets/folders")]
    [InlineData("POST", "secrets/-/mounts")]
    [InlineData("POST", "secrets/big/reveal")]
    public async Task Secrets_ABodyOverOneMegabyte_Is413_WhoeverSendsItAndHoweverItIsSent(string method, string path)
    {
        await using var h = await SecretsApiHost.StartAsync();
        var http = new HttpMethod(method);
        var url = $"{SecretsApiHost.V1}/{path}";
        await AssertTooLarge(await Send(h.Host.Client, http, url, h.Admin, Big(2 * 1024 * 1024)));
        await AssertTooLarge(await Send(h.Host.Client, http, url, h.Admin, Big(2 * 1024 * 1024), chunked: true));
        // a caller who may not use the route is refused (403) by the route policy before the body is read
        Assert.Equal(403, (int)(await Send(h.Host.Client, http, url, h.Nobody, Big(5 * 1024 * 1024))).StatusCode);
    }

    [Theory]
    [InlineData("secrets/import", 4 * 1024 * 1024)]
    [InlineData("secrets/import/preview", 4 * 1024 * 1024)]
    [InlineData("secrets/restore", 4 * 1024 * 1024)]
    [InlineData("secrets/restore/preview", 4 * 1024 * 1024)]
    public async Task Secrets_ImportAndRestore_AreCappedAtTheirOwnLimit_HoweverTheBodyIsSent(string path, int bytes)
    {
        await using var h = await SecretsApiHost.StartAsync();
        var url = $"{SecretsApiHost.V1}/{path}";
        await AssertTooLarge(await Send(h.Host.Client, HttpMethod.Post, url, h.Admin, Big(bytes)));
        await AssertTooLarge(await Send(h.Host.Client, HttpMethod.Post, url, h.Admin, Big(bytes), chunked: true));
        Assert.Equal(403, (int)(await Send(h.Host.Client, HttpMethod.Post, url, h.Nobody, Big(5 * 1024 * 1024))).StatusCode);
    }

    [Fact]
    public async Task Secrets_AnUnauthenticatedBody_IsRefusedBeforeItIsRead()
    {
        await using var h = await SecretsApiHost.StartAsync();
        var res = await Send(h.Host.Client, HttpMethod.Put, $"{SecretsApiHost.V1}/secrets/big", null, Big(5 * 1024 * 1024));
        Assert.Equal(401, (int)res.StatusCode);
    }

    [Fact]
    public async Task Secrets_ABodyThatIsNotJson_IsNotReadByTheDuplicateCheck()
    {
        await using var h = await SecretsApiHost.StartAsync();
        // as Node: only JSON content types are parsed, so a repeated key of plain text is not looked at
        var res = await Send(h.Host.Client, HttpMethod.Put, $"{SecretsApiHost.V1}/secrets/plain", h.Writer, "{\"value\":\"a\",\"value\":\"b\"}", "text/plain");
        var text = await res.Content.ReadAsStringAsync();
        Assert.DoesNotContain("given twice", text);
        // and a big one is not buffered or refused for its size
        Assert.NotEqual(413, (int)(await Send(h.Host.Client, HttpMethod.Put, $"{SecretsApiHost.V1}/secrets/plain", h.Writer, Big(2 * 1024 * 1024), "text/plain")).StatusCode);
    }

    [Fact]
    public async Task Secrets_OrdinaryAndJustUnderTheLimitBodies_AreUnchanged()
    {
        await using var h = await SecretsApiHost.StartAsync();
        Assert.Equal(201, (int)(await h.Put("small", new { value = "v" })).StatusCode);
        var twice = await Send(h.Host.Client, HttpMethod.Put, $"{SecretsApiHost.V1}/secrets/dup", h.Writer, "{\"value\":\"a\",\"value\":\"b\"}");
        Assert.Equal(400, (int)twice.StatusCode);
        Assert.Equal("invalid", (await UsersTestHost.ReadJsonAsync(twice)).GetProperty("code").GetString());
        // just under the cap is read (the vault then says what it thinks of the value, which is not the body cap)
        var under = await Send(h.Host.Client, HttpMethod.Put, $"{SecretsApiHost.V1}/secrets/under", h.Writer, Big(1024 * 1024 - 64));
        Assert.NotEqual("request body too large", (await UsersTestHost.ReadJsonAsync(under)).GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("POST", "connections")]
    [InlineData("PUT", "connections/big")]
    [InlineData("POST", "connections/test")]
    public async Task Connections_ABodyOverOneMegabyte_Is413(string method, string path)
    {
        await using var h = await ConnectionsApiHost.StartAsync();
        var url = $"{SecretsApiHost.V1}/{path}";
        await AssertTooLarge(await Send(h.Host.Client, new HttpMethod(method), url, h.Writer, Big(2 * 1024 * 1024)));
        Assert.Equal(401, (int)(await Send(h.Host.Client, new HttpMethod(method), url, null, Big(5 * 1024 * 1024))).StatusCode);
    }

    [Theory]
    [InlineData("POST", "admin/sources")]
    [InlineData("POST", "admin/sources/test")]
    [InlineData("PUT", "admin/sources/big")]
    public async Task Sources_ABodyOverOneMegabyte_Is413(string method, string path)
    {
        await using var h = await DataSourcesHost.StartAsync();
        var url = $"{DataSourcesHost.DE}/{path}";
        await AssertTooLarge(await Send(h.Host.Client, new HttpMethod(method), url, h.Admin, Big(2 * 1024 * 1024)));
        await AssertTooLarge(await Send(h.Host.Client, new HttpMethod(method), url, h.Admin, Big(2 * 1024 * 1024), chunked: true));
        Assert.Equal(401, (int)(await Send(h.Host.Client, new HttpMethod(method), url, null, Big(5 * 1024 * 1024))).StatusCode);
    }
}
