using System.Net;
using System.Text;

namespace Qodalis.Server.Tests;

/// <summary>The upload limits and part rules of the dotnet port review (M2, L3): the number and size of text fields, the size counted while a chunked body is read, other part names, <c>relativePath</c> in the query.</summary>
public class FsUploadReviewTests
{
    /// <summary>A body whose length is not known up front, so the request has no <c>Content-Length</c> (it goes chunked).</summary>
    private sealed class UnknownLength(byte[] bytes, string contentType) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(bytes).AsTask();
        protected override bool TryComputeLength(out long length) { length = -1; return false; }
        public override string ToString() => contentType;
    }

    private static async Task<FsResponse> PostAsync(FsHarness h, MultipartFormDataContent content, string query = "")
    {
        var bytes = await content.ReadAsByteArrayAsync();
        var body = new UnknownLength(bytes, "multipart");
        body.Headers.ContentType = content.Headers.ContentType;
        return await FsResponse.OfAsync(await h.Client.PostAsync("/api/qd/fs/upload" + query, body));
    }

    [Fact]
    public async Task TheNumberOfTextFieldsStaysAtTwiceTheFilesPlusTen()
    {
        await using var h = await FsHarness.StartAsync("in-memory", o => o.MaxUploadFiles = 2);
        // 2 * 2 + 10 = 14 fields are accepted (`path` is one of them); the 15th is refused
        MultipartFormDataContent Body(int fields)
        {
            var content = new MultipartFormDataContent();
            content.Add(new StringContent("/ok.txt"), "path");
            for (var i = 1; i < fields; i++) content.Add(new StringContent("x"), $"junk{i}");
            content.Add(new ByteArrayContent([1]), "file", "ok.txt");
            return content;
        }
        var fine = await h.Client.PostAsync("/api/qd/fs/upload", Body(14));
        Assert.Equal(HttpStatusCode.OK, fine.StatusCode);
        var many = await FsResponse.OfAsync(await h.Client.PostAsync("/api/qd/fs/upload", Body(15)));
        Assert.Equal(400, many.Code);
        Assert.Equal("invalid_request", many.ErrorCode);
        // also when the body is chunked
        Assert.Equal("invalid_request", (await PostAsync(h, Body(15))).ErrorCode);
    }

    [Fact]
    public async Task ATextFieldIsMeasuredInBytes()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        MultipartFormDataContent Body(int chars)
        {
            var content = new MultipartFormDataContent();
            content.Add(new StringContent("/f.txt"), "path");
            content.Add(new StringContent(new string('é', chars)), "other");
            content.Add(new ByteArrayContent([1]), "file", "f.txt");
            return content;
        }
        // 2048 chars of two bytes are 4096 bytes: fine; 2049 are 4098: refused although 2049 chars are far under 4096
        Assert.Equal(200, (await FsResponse.OfAsync(await h.Client.PostAsync("/api/qd/fs/upload", Body(2048)))).Code);
        var tooLong = await FsResponse.OfAsync(await h.Client.PostAsync("/api/qd/fs/upload", Body(2049)));
        Assert.Equal(400, tooLong.Code);
        Assert.Equal("invalid_request", tooLong.ErrorCode);
    }

    [Fact]
    public async Task AChunkedBodyIsCountedWhileItIsRead()
    {
        await using var h = await FsHarness.StartAsync("in-memory", o => { o.MaxUploadFiles = 1000; o.MaxUploadTotalBytes = 1000; });
        var content = new MultipartFormDataContent();
        content.Add(new StringContent("/f.txt"), "path");
        // text fields only: no file byte is ever counted, no Content-Length is sent; 1900 fields of 4000 bytes are 7.6 MB, far over the 1000 bytes and the 1 MiB of headroom
        for (var i = 0; i < 1900; i++) content.Add(new StringContent(new string('a', 4000)), $"f{i}");
        var res = await PostAsync(h, content);
        Assert.Equal(413, res.Code);
        Assert.Equal("too_large", res.ErrorCode);
    }

    [Fact]
    public async Task AFilePartWithAnotherNameIsRefused()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        var content = new MultipartFormDataContent();
        content.Add(new StringContent("/f.txt"), "path");
        content.Add(new ByteArrayContent([1]), "file", "f.txt");
        content.Add(new ByteArrayContent([2]), "attachment", "g.txt");
        var res = await FsResponse.OfAsync(await h.Client.PostAsync("/api/qd/fs/upload", content));
        Assert.Equal(400, res.Code);
        Assert.Equal("invalid_request", res.ErrorCode);
        Assert.False(await h.Provider.ExistsAsync("/f.txt"));
    }

    [Fact]
    public async Task RelativePathIsAlsoTakenFromTheQuery()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        await h.Provider.MkdirAsync("/dest");
        var content = new MultipartFormDataContent();
        content.Add(new StringContent("/dest"), "path");
        content.Add(new ByteArrayContent([1]), "file", "f.txt");
        var res = await FsResponse.OfAsync(await h.Client.PostAsync("/api/qd/fs/upload?relativePath=sub/q/f.txt", content));
        Assert.Equal(200, res.Code);
        Assert.True(await h.Provider.ExistsAsync("/dest/sub/q/f.txt"));
    }

    [Fact]
    public async Task AnUnparsablePartHeaderIsRefusedNotSkipped()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        var boundary = "b0undary";
        var body = $"--{boundary}\r\nContent-Disposition: form-data; name=\"path\"\r\n\r\n/f.txt\r\n--{boundary}\r\nContent-Type: text/plain\r\n\r\njunk\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"f.txt\"\r\n\r\nx\r\n--{boundary}--\r\n";
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
        var res = await FsResponse.OfAsync(await h.Client.PostAsync("/api/qd/fs/upload", content));
        Assert.Equal(400, res.Code);
        Assert.Equal("invalid_request", res.ErrorCode);
        Assert.False(await h.Provider.ExistsAsync("/f.txt"));
    }

    [Fact]
    public async Task TheAuditActorOfAnUnprotectedServerIsAnonymous()
    {
        await using var h = await FsHarness.StartAsync("in-memory");
        Assert.Equal(200, (await h.PostAsync("/api/qd/fs/mkdir", new { path = "/audited" })).Code);
        var entry = h.Audit.Entries.Single(e => e.Event == "fs.mkdir");
        Assert.Equal("anonymous", entry.Username);
        Assert.Equal("anonymous", entry.Actor);
    }
}
