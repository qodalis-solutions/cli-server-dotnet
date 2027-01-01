using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Extensions;
using Qodalis.Server.Http;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Extensions;

namespace Qodalis.Server.Tests;

/// <summary>Brotli and gzip for the Console's static files (<see cref="QdStaticCompression"/>): negotiation, headers, ETags, the cache, and the Console's and a module's own files.</summary>
public sealed class StaticCompressionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"qd-compress-{Guid.NewGuid():N}");
    private static readonly string BigJs = string.Concat(Enumerable.Range(0, 400).Select(i => $"export const value{i} = 'the Console\\'s entry script, line {i}';\n"));

    public StaticCompressionTests() => Directory.CreateDirectory(Path.Combine(_dir, "assets"));

    public void Dispose() => Directory.Delete(_dir, true);

    private string Write(string relative, string content)
    {
        var path = Path.Combine(_dir, relative);
        File.WriteAllText(path, content);
        return path;
    }

    private static async Task<IHost> Host(Action<IApplicationBuilder> configure, Action<IServiceCollection>? services = null) =>
        await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => { services?.Invoke(s); });
            web.Configure(configure);
        }).StartAsyncOrDispose();

    private Task<IHost> PlainHost(QdCompressionCache cache, string prefix = "/files") => Host(app =>
    {
        var files = new PhysicalFileProvider(_dir);
        app.UseQdStaticCompression(prefix, files, "test", (http, _) => http.Response.Headers.CacheControl = "no-cache", cache);
        app.UseStaticFiles(new StaticFileOptions { FileProvider = files, RequestPath = prefix, OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
    });

    private static Task<HttpResponseMessage> Send(HttpClient client, string url, string? acceptEncoding = null, HttpMethod? method = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, url);
        if (acceptEncoding != null) request.Headers.TryAddWithoutValidation("Accept-Encoding", acceptEncoding);
        configure?.Invoke(request);
        return client.SendAsync(request);
    }

    private static string Decode(byte[] bytes, string encoding)
    {
        using var input = new MemoryStream(bytes);
        using Stream stream = encoding == "br" ? new BrotliStream(input, CompressionMode.Decompress) : new GZipStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    [Theory]
    [InlineData("br, gzip", "br")]
    [InlineData("gzip, br", "br")]
    [InlineData("gzip", "gzip")]
    [InlineData("gzip, deflate, br;q=0", "gzip")]
    [InlineData("br;q=0, gzip;q=0.5", "gzip")]
    [InlineData("*", "br")]
    [InlineData("*, br;q=0", "gzip")]
    [InlineData("gzip, br;q=0.1", "br")]
    public async Task Negotiation_PicksBrotliThenGzip(string accept, string expected)
    {
        Write("app.js", BigJs);
        using var host = await PlainHost(new QdCompressionCache());
        var response = await Send(host.GetTestClient(), "/files/app.js", accept);
        Assert.Equal(expected, Assert.Single(response.Content.Headers.ContentEncoding));
        Assert.Equal(BigJs, Decode(await response.Content.ReadAsByteArrayAsync(), expected));
        Assert.Equal("Accept-Encoding", Assert.Single(response.Headers.Vary));
        Assert.Equal("no-cache", response.Headers.CacheControl?.ToString());
        Assert.Equal((await response.Content.ReadAsByteArrayAsync()).Length, response.Content.Headers.ContentLength);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("identity")]
    [InlineData("br;q=0, gzip;q=0")]
    [InlineData("deflate")]
    [InlineData("*;q=0")]
    public async Task NoAcceptedEncoding_SendsTheFileAsBefore_WithVary(string? accept)
    {
        Write("app.js", BigJs);
        using var host = await PlainHost(new QdCompressionCache());
        var response = await Send(host.GetTestClient(), "/files/app.js", accept);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(BigJs, await response.Content.ReadAsStringAsync());
        Assert.Equal("Accept-Encoding", Assert.Single(response.Headers.Vary));
    }

    [Fact]
    public async Task Brotli_AndGzip_HaveTheirOwnETag_AndAnswer304ToIt()
    {
        Write("app.js", BigJs);
        using var host = await PlainHost(new QdCompressionCache());
        var client = host.GetTestClient();
        var plain = (await Send(client, "/files/app.js")).Headers.ETag!.Tag;
        var br = (await Send(client, "/files/app.js", "br")).Headers.ETag!.Tag;
        var gz = (await Send(client, "/files/app.js", "gzip")).Headers.ETag!.Tag;
        Assert.Equal(plain[..^1] + "-br\"", br);
        Assert.Equal(plain[..^1] + "-gz\"", gz);

        var again = await Send(client, "/files/app.js", "br", configure: r => r.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(br)));
        Assert.Equal(HttpStatusCode.NotModified, again.StatusCode);
        Assert.Equal(0, (await again.Content.ReadAsByteArrayAsync()).Length);
        Assert.Equal(br, again.Headers.ETag!.Tag);
        Assert.Equal("no-cache", again.Headers.CacheControl?.ToString());
        Assert.Equal("Accept-Encoding", Assert.Single(again.Headers.Vary));

        // The brotli ETag does not match a gzip answer, nor the plain file
        Assert.Equal(HttpStatusCode.OK, (await Send(client, "/files/app.js", "gzip", configure: r => r.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(br)))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send(client, "/files/app.js", "br", configure: r => r.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(plain)))).StatusCode);
    }

    [Fact]
    public async Task ARangeRequest_IsServedUncompressed_AsToday()
    {
        Write("app.js", BigJs);
        using var host = await PlainHost(new QdCompressionCache());
        var response = await Send(host.GetTestClient(), "/files/app.js", "br, gzip", configure: r => r.Headers.Range = new RangeHeaderValue(0, 9));
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(BigJs[..10], await response.Content.ReadAsStringAsync());
        Assert.Equal("Accept-Encoding", Assert.Single(response.Headers.Vary));
    }

    [Fact]
    public async Task SmallFiles_AndOtherTypes_AreLeftAlone()
    {
        Write("small.js", "console.log(1)");
        Write("big.png", new string('x', 5000));
        Write("big.bin", new string('x', 5000));
        Write("edge.css", new string('a', 1023));
        Write("edge2.css", new string('a', 1024));
        using var host = await PlainHost(new QdCompressionCache());
        var client = host.GetTestClient();
        foreach (var url in new[] { "small.js", "big.png", "big.bin", "edge.css" })
        {
            var response = await Send(client, $"/files/{url}", "br, gzip");
            Assert.Empty(response.Content.Headers.ContentEncoding);
            Assert.Empty(response.Headers.Vary);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        Assert.Equal("br", Assert.Single((await Send(client, "/files/edge2.css", "br")).Content.Headers.ContentEncoding));
    }

    [Fact]
    public async Task HeadAnswersTheHeaders_WithoutABody()
    {
        Write("app.js", BigJs);
        using var host = await PlainHost(new QdCompressionCache());
        var client = host.GetTestClient();
        var get = await Send(client, "/files/app.js", "br");
        var head = await Send(client, "/files/app.js", "br", HttpMethod.Head);
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal("br", Assert.Single(head.Content.Headers.ContentEncoding));
        Assert.Equal(get.Headers.ETag, head.Headers.ETag);
        Assert.Equal(get.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
        Assert.Equal(0, (await head.Content.ReadAsByteArrayAsync()).Length);
    }

    [Fact]
    public async Task Cache_ReusesTheBytes_AndRecompressesWhenTheFileChanges()
    {
        var path = Write("app.js", BigJs);
        var cache = new QdCompressionCache();
        using var host = await PlainHost(cache);
        var client = host.GetTestClient();
        var first = await Send(client, "/files/app.js", "br");
        var etag = first.Headers.ETag!.Tag;
        await Send(client, "/files/app.js", "br");
        await Send(client, "/files/app.js", "br", HttpMethod.Head);
        Assert.Equal(1, cache.Compressions);
        await Send(client, "/files/app.js", "gzip");
        Assert.Equal(2, cache.Compressions);

        var changed = BigJs + "export const more = 1;\n";
        File.WriteAllText(path, changed);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));
        var second = await Send(client, "/files/app.js", "br");
        Assert.Equal(changed, Decode(await second.Content.ReadAsByteArrayAsync(), "br"));
        Assert.NotEqual(etag, second.Headers.ETag!.Tag);
        Assert.Equal(3, cache.Compressions);
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public async Task Cache_CompressesOnce_UnderConcurrentRequests()
    {
        Write("app.js", BigJs);
        var cache = new QdCompressionCache();
        using var host = await PlainHost(cache);
        var client = host.GetTestClient();
        var responses = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Send(client, "/files/app.js", "br")));
        Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(1, cache.Compressions);
    }

    [Fact]
    public void Cache_IsBounded_AndEvictsTheLeastRecentlyUsed()
    {
        var cache = new QdCompressionCache(1000);
        var modified = DateTimeOffset.UtcNow;
        byte[] Blob() => new byte[400];
        cache.GetOrAdd("a", "br", 1, modified, Blob);
        cache.GetOrAdd("b", "br", 1, modified, Blob);
        cache.GetOrAdd("a", "br", 1, modified, Blob); // a is now newer than b
        cache.GetOrAdd("c", "br", 1, modified, Blob); // 1200 > 1000: b goes
        Assert.Equal(800, cache.TotalBytes);
        Assert.Equal(2, cache.Count);
        var before = cache.Compressions;
        cache.GetOrAdd("a", "br", 1, modified, Blob);
        cache.GetOrAdd("c", "br", 1, modified, Blob);
        Assert.Equal(before, cache.Compressions);
        cache.GetOrAdd("b", "br", 1, modified, Blob);
        Assert.Equal(before + 1, cache.Compressions);

        // One entry over the bound is not kept at all
        cache.GetOrAdd("huge", "br", 1, modified, () => new byte[2000]);
        Assert.True(cache.TotalBytes <= 1000);
    }

    [Fact]
    public async Task ContentOverTheLimit_IsNotCompressed()
    {
        Write("huge.js", new string('a', QdStaticCompression.MaxLength + 1));
        using var host = await PlainHost(new QdCompressionCache());
        var response = await Send(host.GetTestClient(), "/files/huge.js", "br");
        Assert.Empty(response.Content.Headers.ContentEncoding);
        Assert.Equal(QdStaticCompression.MaxLength + 1, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [Fact]
    public async Task PathTraversal_AndMissingFiles_BehaveAsBefore()
    {
        Write("app.js", BigJs);
        using var host = await PlainHost(new QdCompressionCache());
        var client = host.GetTestClient();
        Assert.Equal(HttpStatusCode.NotFound, (await Send(client, "/files/missing.js", "br")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(client, "/files/../app.js", "br")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send(client, "/files/%2e%2e/app.js", "br")).StatusCode);
    }

    [Fact]
    public async Task TheConsole_IsServedCompressed_AssetsAndTheEntryPage_WithTheirHeaders()
    {
        var index = "<html><body>" + string.Concat(Enumerable.Repeat("console ", 400)) + "</body></html>";
        Write("index.html", index);
        Write(Path.Combine("assets", "index-abc123.js"), BigJs);
        using var host = await Host(app =>
        {
            app.UseRouting();
            app.UseQodalisAdmin();
            app.UseEndpoints(e => e.MapControllers());
        }, services => services.AddControllers().AddQd(qd => qd.AddAdmin(o =>
        {
            o.ConsolePath = _dir;
            o.JwtSecret = "static-compression-test-secret-long-enough";
        })));
        var client = host.GetTestClient();

        var asset = await Send(client, "/qd/admin/assets/index-abc123.js", "br, gzip");
        Assert.Equal("br", Assert.Single(asset.Content.Headers.ContentEncoding));
        Assert.Equal("public, max-age=31536000, immutable", asset.Headers.CacheControl?.ToString());
        Assert.Equal(BigJs, Decode(await asset.Content.ReadAsByteArrayAsync(), "br"));
        Assert.True(asset.Content.Headers.ContentLength < BigJs.Length / 4);

        var page = await Send(client, "/qd/admin/index.html", "gzip");
        Assert.Equal("gzip", Assert.Single(page.Content.Headers.ContentEncoding));
        Assert.Equal("no-cache", page.Headers.CacheControl?.ToString());
        Assert.Equal(index, Decode(await page.Content.ReadAsByteArrayAsync(), "gzip"));

        // The SPA fallback
        var route = await Send(client, "/qd/admin/some/page", "br");
        Assert.Equal("br", Assert.Single(route.Content.Headers.ContentEncoding));
        Assert.Equal("no-cache", route.Headers.CacheControl?.ToString());
        Assert.Equal(index, Decode(await route.Content.ReadAsByteArrayAsync(), "br"));
        Assert.Equal("Accept-Encoding", Assert.Single(route.Headers.Vary));

        // Without Accept-Encoding: as before
        var plain = await Send(client, "/qd/admin/assets/index-abc123.js");
        Assert.Empty(plain.Content.Headers.ContentEncoding);
        Assert.Equal(BigJs, await plain.Content.ReadAsStringAsync());
        Assert.Equal("public, max-age=31536000, immutable", plain.Headers.CacheControl?.ToString());
        var plainRoute = await Send(client, "/qd/admin/some/page");
        Assert.Equal(index, await plainRoute.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task AModulesExtension_IsServedCompressed_KeepingItsCacheRule()
    {
        var module = Path.Combine(_dir, "billing");
        Directory.CreateDirectory(module);
        File.WriteAllText(Path.Combine(module, "extension.js"), BigJs);
        File.WriteAllText(Path.Combine(module, "extension.css"), ".x{color:red}");
        var provider = new PhysicalFileProvider(module);
        var extension = QdBuilder.ConsoleModuleExtension(new QdConsoleModule { Id = "billing", Title = "Billing" }, provider);
        using var host = await Host(app => { },
            services => services.AddControllers().AddQd(qd => qd.AddConsoleModule(new QdConsoleModule { Id = "billing", Title = "Billing" }, provider)));
        var client = host.GetTestClient();

        var js = await Send(client, extension.Entry!, "br");
        Assert.Equal("br", Assert.Single(js.Content.Headers.ContentEncoding));
        Assert.Equal("public, max-age=31536000, immutable", js.Headers.CacheControl?.ToString());
        Assert.Equal(BigJs, Decode(await js.Content.ReadAsByteArrayAsync(), "br"));
        Assert.Equal("Accept-Encoding", Assert.Single(js.Headers.Vary));

        // A stale v is not immutable, compressed or not
        var stale = await Send(client, "/qd/modules/billing/extension.js?v=000000000000", "gzip");
        Assert.Equal("no-cache", stale.Headers.CacheControl?.ToString());
        Assert.Equal("gzip", Assert.Single(stale.Content.Headers.ContentEncoding));

        // The small stylesheet is sent as it is
        var css = await Send(client, "/qd/modules/billing/extension.css", "br");
        Assert.Empty(css.Content.Headers.ContentEncoding);
        Assert.Equal(".x{color:red}", await css.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task HeldContent_IsServedCompressed_WithItsOwnETag_AsInstalledConsolePluginsDo()
    {
        var cache = new QdCompressionCache();
        using var host = await Host(app => app.Run(async context =>
        {
            context.Response.Headers.CacheControl = "no-cache";
            if (!await QdStaticCompression.TryServeAsync(context, "extension.js", Encoding.UTF8.GetBytes(BigJs), "plugin:x@1:extension.js:sha", "\"sha\"", "text/javascript; charset=utf-8", cache: cache))
                await context.Response.WriteAsync("plain");
        }));
        var client = host.GetTestClient();
        var br = await Send(client, "/x", "br");
        Assert.Equal("\"sha-br\"", br.Headers.ETag!.Tag);
        Assert.Equal("text/javascript; charset=utf-8", br.Content.Headers.ContentType?.ToString());
        Assert.Equal(BigJs, Decode(await br.Content.ReadAsByteArrayAsync(), "br"));
        Assert.Equal(HttpStatusCode.NotModified, (await Send(client, "/x", "br", configure: r => r.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"sha-br\"")))).StatusCode);
        var plain = await Send(client, "/x");
        Assert.Equal("plain", await plain.Content.ReadAsStringAsync());
        Assert.Equal("Accept-Encoding", Assert.Single(plain.Headers.Vary));
    }
}
