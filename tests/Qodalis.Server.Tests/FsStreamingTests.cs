using System.Net;
using System.Net.Http.Headers;
using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.Tests;

/// <summary>A storage that records how it was written: streams are counted, buffers are not allowed.</summary>
internal sealed class SpyProvider(IFileStorageProvider inner) : IFileStorageProvider
{
    public List<string> Streamed { get; } = [];
    public List<string> Buffered { get; } = [];
    public string Name => inner.Name;
    public Task<List<FileEntry>> ListAsync(string path, CancellationToken ct = default) => inner.ListAsync(path, ct);
    public Task<string> ReadFileAsync(string path, CancellationToken ct = default) => inner.ReadFileAsync(path, ct);
    public Task WriteFileAsync(string path, string content, CancellationToken ct = default) { Buffered.Add(path); return inner.WriteFileAsync(path, content, ct); }
    public Task WriteFileAsync(string path, byte[] content, CancellationToken ct = default) { Buffered.Add(path); return inner.WriteFileAsync(path, content, ct); }
    public Task<FileStat> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);
    public Task MkdirAsync(string path, bool recursive = false, CancellationToken ct = default) => inner.MkdirAsync(path, recursive, ct);
    public Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default) => inner.RemoveAsync(path, recursive, ct);
    public Task CopyAsync(string src, string dest, CancellationToken ct = default) => inner.CopyAsync(src, dest, ct);
    public Task MoveAsync(string src, string dest, CancellationToken ct = default) => inner.MoveAsync(src, dest, ct);
    public Task<bool> ExistsAsync(string path, CancellationToken ct = default) => inner.ExistsAsync(path, ct);
    public Task<Stream> GetDownloadStreamAsync(string path, CancellationToken ct = default) => inner.GetDownloadStreamAsync(path, ct);
    public Task UploadFileAsync(string path, byte[] content, CancellationToken ct = default) { Buffered.Add(path); return inner.UploadFileAsync(path, content, ct); }

    public async Task WriteStreamAsync(string path, Stream content, long size, CancellationToken ct = default)
    {
        Streamed.Add(path);
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        Assert.Equal(size, buffer.Length);
        await inner.UploadFileAsync(path, buffer.ToArray(), ct);
    }
}

/// <summary>The upload tests count the temp folder: they run alone (the temp folder is process-wide).</summary>
[CollectionDefinition("FsTempFolder", DisableParallelization = true)]
public sealed class FsTempFolderCollection;

/// <summary>Uploads are spooled to temp files and streamed to the storage: limits on the stream, no leftovers (cases stream-1 to stream-9 of the Node CONTRACT.md).</summary>
[Collection("FsTempFolder")]
public sealed class FsStreamingTests : IDisposable
{
    private const string Fs = "/api/qd/fs";
    private readonly string _tmp;
    private readonly string? _oldTmp;

    public FsStreamingTests()
    {
        _tmp = Path.Combine(Path.GetTempPath(), $"qd-stream-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tmp);
        _oldTmp = Environment.GetEnvironmentVariable("TMPDIR");
        Environment.SetEnvironmentVariable("TMPDIR", _tmp + "/");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("TMPDIR", _oldTmp);
        try { Directory.Delete(_tmp, true); } catch (IOException) { }
    }

    private List<string> Leftovers() => Directory.Exists(Path.Combine(_tmp, "qd-fs-uploads")) ? [.. Directory.GetFileSystemEntries(Path.Combine(_tmp, "qd-fs-uploads"))] : [];

    private static byte[] Big(int n) => Enumerable.Repeat((byte)7, n).ToArray();

    private static async Task<(FsHarness H, SpyProvider Spy)> StartAsync(Action<FileSystemOptions>? limits = null)
    {
        SpyProvider? spy = null;
        var h = await FsHarness.StartAsync("in-memory", limits, wrap: p => spy = new SpyProvider(p));
        return (h, spy!);
    }

    [Fact]
    public async Task Stream1_AMultiFileUpload_ReachesTheStorageAsStreams_AndTheTempFolderIsEmpty()
    {
        var (h, spy) = await StartAsync();
        await using var _ = h;
        await h.Provider.MkdirAsync("/d", true);
        var res = await h.UploadAsync([("path", "/d")], [("a.bin", Big(300_000)), ("b.txt", "hi"u8.ToArray())]);
        Assert.Equal(200, res.Code);
        Assert.Equal([300_000L, 2L], res.Json.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("size").GetInt64()));
        Assert.Equal(["/d/a.bin", "/d/b.txt"], spy.Streamed);
        Assert.Empty(spy.Buffered);
        Assert.Equal(300_000, (await h.Provider.StatAsync("/d/a.bin")).Size);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task Stream2_TheLegacySingleFileForm_IsStreamedToo()
    {
        var (h, spy) = await StartAsync();
        await using var _ = h;
        var res = await h.UploadAsync([("path", "/one.bin")], [("x.bin", Big(1000))]);
        Assert.Equal(200, res.Code);
        Assert.Equal("/one.bin", res.Json.GetProperty("path").GetString());
        Assert.Equal(1000, res.Json.GetProperty("size").GetInt64());
        Assert.Equal(["/one.bin"], spy.Streamed);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task Stream3_ThePerFileLimit_StopsTheStream()
    {
        var (h, spy) = await StartAsync(o => o.MaxUploadBytes = 1000);
        await using var _ = h;
        var res = await h.UploadAsync([("path", "/d")], [("a.bin", Big(5000))]);
        Assert.Equal(413, res.Code);
        Assert.Equal("too_large", res.ErrorCode);
        Assert.Empty(spy.Streamed);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task Stream4_TheTotalLimit_IsEnforcedOnTheStream()
    {
        var (h, spy) = await StartAsync(o => { o.MaxUploadBytes = 100_000; o.MaxUploadTotalBytes = 150_000; });
        await using var _ = h;
        await h.Provider.MkdirAsync("/d", true);
        var res = await h.UploadAsync([("path", "/d")], [("a.bin", Big(90_000)), ("b.bin", Big(90_000))]);
        Assert.Equal(413, res.Code);
        Assert.Equal("too_large", res.ErrorCode);
        Assert.Empty(spy.Streamed);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task Stream4b_TheTotalPassesOnTheThirdFile_NothingIsStored_AtTheLimitItWorks()
    {
        var (h, _) = await StartAsync(o => { o.MaxUploadBytes = 100_000; o.MaxUploadTotalBytes = 200_000; });
        await using var _ = h;
        await h.Provider.MkdirAsync("/d", true);
        var res = await h.UploadAsync([("path", "/d"), ("conflict", "replace")], [("a.bin", Big(80_000)), ("b.bin", Big(80_000)), ("c.bin", Big(80_000))]);
        Assert.Equal(413, res.Code);
        Assert.Equal("too_large", res.ErrorCode);
        Assert.Equal(200_000, res.Json.GetProperty("limit").GetInt64());
        Assert.Empty(await h.Provider.ListAsync("/d"));
        Assert.Empty(Leftovers());
        var ok = await h.UploadAsync([("path", "/d")], [("a.bin", Big(100_000)), ("b.bin", Big(100_000))]);
        Assert.Equal(200, ok.Code);
        Assert.Equal(["a.bin", "b.bin"], (await h.Provider.ListAsync("/d")).Select(e => e.Name).Order());
    }

    /// <summary>A multipart body that sends a part of its file and then fails, as a client that goes away does.</summary>
    private sealed class AbortingContent(string boundary) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            var head = $"--{boundary}\r\nContent-Disposition: form-data; name=\"path\"\r\n\r\n/d\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.bin\"\r\nContent-Type: application/octet-stream\r\n\r\n";
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(head));
            await stream.WriteAsync(Big(200_000));
            await stream.FlushAsync(ct);
            await Task.Delay(Timeout.Infinite, ct); // the client stalls until it is cancelled (it goes away)
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    [Fact]
    public async Task Stream5_AClientThatAbortsInTheMiddleOfAnUpload_LeavesNoTempFile()
    {
        var (h, spy) = await StartAsync();
        await using var _ = h;
        const string boundary = "xBOUNDARYx";
        using var content = new AbortingContent(boundary);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try { await h.Client.PostAsync($"{Fs}/upload", content, cts.Token); } catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException) { }
        await Task.Delay(400);
        Assert.Empty(Leftovers());
        Assert.Empty(spy.Streamed);
    }

    [Fact]
    public async Task Stream6_ABigPutWrite_IsStreamedUnderTheLock_TheConditionStillApplies()
    {
        var (h, spy) = await StartAsync(o => o.MaxUploadBytes = 20 * 1024 * 1024);
        await using var _ = h;
        var body = Big(9 * 1024 * 1024);
        var created = await h.WriteRawAsync("big.bin", body, ("If-None-Match", "*"));
        Assert.Equal(200, created.Code);
        Assert.Equal(body.Length, created.Json.GetProperty("size").GetInt64());
        Assert.Equal(["/big.bin"], spy.Streamed);
        Assert.Equal(409, (await h.WriteRawAsync("big.bin", body, ("If-None-Match", "*"))).Code);
        var stale = await h.WriteRawAsync("big.bin", body, ("If-Match", "\"nope\""));
        Assert.Equal(412, stale.Code);
        Assert.Equal(created.Json.GetProperty("etag").GetString(), stale.Json.GetProperty("etag").GetString());
        var ok = await h.WriteRawAsync("big.bin", Big(9 * 1024 * 1024 + 1), ("If-Match", $"\"{created.Json.GetProperty("etag").GetString()}\""));
        Assert.Equal(200, ok.Code);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task Stream7_APutOverTheLimit_Is413WhileStreaming_WithoutAConditionItIs428BeforeTheBody()
    {
        var (h, _) = await StartAsync(o => o.MaxUploadBytes = 1000);
        await using var _ = h;
        var over = await h.WriteRawAsync("a.bin", Big(5000), ("If-None-Match", "*"));
        Assert.Equal(413, over.Code);
        Assert.Equal(1000, over.Json.GetProperty("limit").GetInt64());
        Assert.Equal(428, (await h.WriteRawAsync("a.bin", Big(10))).Code);
        Assert.False(await h.Provider.ExistsAsync("/a.bin"));
        Assert.Empty(Leftovers());
    }

    private sealed class FailingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new InvalidOperationException("boom");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => throw new InvalidOperationException("boom");
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => throw new InvalidOperationException("boom");
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [SkippableOnWindowsFact]
    public async Task Stream8_TheOsStorage_StreamsIntoATempFileBesideTheTarget_AFailingStreamLeavesTheOldFileAndNothingElse()
    {
        var root = Directory.CreateDirectory(Path.Combine(_tmp, "root")).FullName;
        var provider = new OsFileStorageProvider(new OsProviderOptions { AllowedPaths = [root] });
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        var target = Path.Combine(root, "sub", "f.bin");
        await provider.WriteStreamAsync(target, new MemoryStream("abcdef"u8.ToArray()), 6);
        Assert.Equal("abcdef", await File.ReadAllTextAsync(target));
        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.WriteStreamAsync(target, new FailingStream(), 6));
        Assert.Equal("abcdef", await File.ReadAllTextAsync(target));
        Assert.Equal(["f.bin"], Directory.GetFileSystemEntries(Path.Combine(root, "sub")).Select(Path.GetFileName));
        await Assert.ThrowsAsync<FileStorageIsADirectoryError>(() => provider.WriteStreamAsync(Path.Combine(root, "sub"), new MemoryStream([1]), 1));
    }

    [Fact]
    public async Task Stream9_AStorageWithOnlyTheOriginalMembers_StillGetsTheUpload()
    {
        SpyProvider? spy = null;
        await using var h = await FsHarness.StartAsync("in-memory", wrap: p => new MinimalProvider(spy = new SpyProvider(p)));
        var res = await h.UploadAsync([("path", "/m.bin")], [("m.bin", Big(4000))]);
        Assert.Equal(200, res.Code);
        Assert.Equal(["/m.bin"], spy!.Buffered);
        Assert.Empty(spy.Streamed);
        Assert.Empty(Leftovers());
    }
}
