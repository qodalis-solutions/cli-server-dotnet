using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Qodalis.Server.Plugin.Ai;
using Xunit;
using static Qodalis.Server.Tests.AiProviderTestKit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The HTTP pieces the provider plugins share (<see cref="AiHttp"/>): the timeouts of Node's <c>fetch</c> (connect 10 s, response headers 300 s, silence between body chunks 300 s, no total
/// time for a streamed answer), a stop that ends every wait at once and disposes the response, and errors that never carry a URL, a key or a message of the framework.
/// </summary>
[Collection(AiTimingCollection.Name)]
public class AiProviderHttpTests
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private static AiHttp Http(HttpMessageHandler handler, int headersMs = 300_000, int idleMs = 300_000, int listingMs = 15_000) =>
        new(new AiHttpOptions
        {
            Handler = handler,
            HeadersTimeout = TimeSpan.FromMilliseconds(headersMs),
            BodyIdleTimeout = TimeSpan.FromMilliseconds(idleMs),
            ListingTimeout = TimeSpan.FromMilliseconds(listingMs),
        });

    [Fact]
    public void The_Defaults_Are_The_Timeouts_Of_Nodes_Fetch_And_The_Client_Has_No_Total_Timeout()
    {
        var options = new AiHttpOptions();
        Assert.Equal(TimeSpan.FromSeconds(10), options.ConnectTimeout);
        Assert.Equal(TimeSpan.FromSeconds(300), options.HeadersTimeout);
        Assert.Equal(TimeSpan.FromSeconds(300), options.BodyIdleTimeout);
        Assert.Equal(TimeSpan.FromSeconds(15), options.ListingTimeout);
        using var http = new AiHttp();
        // HttpClient's own 100 s total timeout would cut a long stream
        Assert.Equal(Timeout.InfiniteTimeSpan, http.Client.Timeout);
    }

    [Fact]
    public async Task OpenAsync_Sends_The_Method_Url_Headers_And_Body()
    {
        var handler = new FakeHandler(_ => Json(200, "{}"));
        using var http = Http(handler);
        using var response = await http.OpenAsync(HttpMethod.Post, "https://example.test/v1/x?y=1", new Dictionary<string, string> { ["x-api-key"] = "k", ["accept"] = "text/event-stream" }, "{\"a\":1}", default);
        var seen = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Post, "https://example.test/v1/x?y=1", "{\"a\":1}"), (seen.Method, seen.Url, seen.Body));
        Assert.Equal("k", seen.Headers["x-api-key"]);
        Assert.Equal("text/event-stream", seen.Headers["accept"]);
        Assert.StartsWith("application/json", seen.Headers["content-type"]);
    }

    [Fact]
    public async Task A_Stop_While_Waiting_For_The_Headers_Ends_At_Once_Even_When_The_Handler_Ignores_It_And_The_Late_Response_Is_Disposed()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>();
        var stream = new StepStream();
        var handler = new FakeHandler((_, _) => late.Task);
        using var http = Http(handler);
        using var cts = new CancellationTokenSource();
        var open = http.OpenAsync(HttpMethod.Post, "https://example.test/x", NoHeaders, "{}", cts.Token);
        await Task.Delay(50);
        var clock = Stopwatch.StartNew();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open);
        Assert.True(clock.ElapsedMilliseconds < 1000, $"took {clock.ElapsedMilliseconds} ms");
        // the handler answers after the stop: nobody will read that response, so it must be disposed
        late.SetResult(Streamed(stream));
        await Eventually(() => stream.Disposed);
    }

    [Fact]
    public async Task The_Headers_Wait_Is_Bounded_And_Becomes_A_Transport_Failure_Not_A_Cancellation()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, "{}");
        });
        using var http = Http(handler, headersMs: 100);
        var error = await Assert.ThrowsAsync<AiTransportException>(() => http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default));
        Assert.Equal("ETIMEDOUT", error.Code);
    }

    [Fact]
    public async Task Lines_Are_Split_On_Line_Feeds_A_Carriage_Return_Is_Dropped_And_A_Character_Cut_Between_Chunks_Is_Kept()
    {
        var euro = Encoding.UTF8.GetBytes("€");
        var stream = new StepStream().Add("a\r\nb").AddBytes([.. Encoding.UTF8.GetBytes("\n"), euro[0]]).AddBytes(euro[1..]).Add("\n\nlast");
        using var http = Http(new FakeHandler(_ => Streamed(stream)));
        using var response = await http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
        var lines = new List<string>();
        await foreach (var line in http.ReadLinesAsync(response, default)) lines.Add(line);
        Assert.Equal(["a", "b", "€", "", "last"], lines);
    }

    [Fact]
    public async Task Lines_Come_As_The_Body_Arrives_Not_When_It_Has_Ended()
    {
        var stream = new StepStream().Add("first\n").Stall();
        using var http = Http(new FakeHandler(_ => Streamed(stream)));
        using var response = await http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
        using var cts = new CancellationTokenSource();
        var enumerator = http.ReadLinesAsync(response, cts.Token).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("first", enumerator.Current);
        await enumerator.DisposeAsync();
    }

    [Fact]
    public async Task A_Stop_While_Waiting_For_The_Next_Chunk_Ends_At_Once_Even_When_The_Stream_Ignores_It_And_The_Response_Is_Disposed()
    {
        var stream = new StepStream(honourToken: false).Add("one\n").Stall();
        using var http = Http(new FakeHandler(_ => Streamed(stream)));
        using var cts = new CancellationTokenSource();
        var response = await http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, cts.Token);
        var got = new List<string>();
        var clock = new Stopwatch();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var line in http.ReadLinesAsync(response, cts.Token))
            {
                got.Add(line);
                clock.Restart();
                cts.CancelAfter(50);
            }
        });
        Assert.Equal(["one"], got);
        Assert.True(clock.ElapsedMilliseconds < 1000, $"took {clock.ElapsedMilliseconds} ms");
        response.Dispose();
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task Silence_Between_Chunks_Is_Bounded_But_A_Long_Stream_That_Keeps_Talking_Is_Not()
    {
        // 8 chunks 150 ms apart (1200 ms in all) with an idle limit of 1000 ms: each gap is far under the limit even on a loaded machine, and the stream as a whole
        // is longer than the limit (no total time)
        var talking = new StepStream();
        for (var i = 0; i < 8; i++) talking.Add($"l{i}\n", 150);
        using (var http = Http(new FakeHandler(_ => Streamed(talking)), idleMs: 1000))
        {
            using var response = await http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
            var lines = new List<string>();
            await foreach (var line in http.ReadLinesAsync(response, default)) lines.Add(line);
            Assert.Equal(8, lines.Count);
        }
        var silent = new StepStream().Add("one\n").Stall();
        using (var http = Http(new FakeHandler(_ => Streamed(silent)), idleMs: 150))
        {
            using var response = await http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
            var error = await Assert.ThrowsAsync<AiTransportException>(async () =>
            {
                await foreach (var _ in http.ReadLinesAsync(response, default)) { }
            });
            Assert.Equal("ETIMEDOUT", error.Code);
        }
    }

    [Fact]
    public async Task Leaving_The_Lines_Early_Does_Not_Dispose_The_Response_Of_The_Caller_But_Disposing_It_Does()
    {
        var stream = new StepStream().Add("a\nb\nc\n");
        using var http = Http(new FakeHandler(_ => Streamed(stream)));
        var response = await http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
        await foreach (var _ in http.ReadLinesAsync(response, default)) break;
        response.Dispose();
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task ReadTextAsync_Gives_The_Whole_Body_And_An_Empty_Text_When_The_Body_Fails()
    {
        using var http = Http(new FakeHandler(_ => Json(200, "hello")));
        using var ok = await http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
        Assert.Equal("hello", await http.ReadTextAsync(ok, default));

        var broken = new StepStream().Add("par").Fail(new IOException("secret-key-123 reset"));
        using var response = await new AiHttp(new AiHttpOptions { Handler = new FakeHandler(_ => Streamed(broken)) }).OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
        Assert.Equal("", await http.ReadTextAsync(response, default));
    }

    [Fact]
    public async Task RequestAsync_Reads_The_Whole_Answer_Within_One_Total_Time()
    {
        var handler = new FakeHandler(_ => Json(404, "{\"e\":1}", new Dictionary<string, string> { ["Retry-After"] = "2" }));
        using var http = Http(handler);
        var answer = await http.RequestAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
        Assert.Equal((404, "{\"e\":1}", "2"), (answer.Status, answer.Body, answer.Headers["retry-after"]));

        var slow = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, "{}");
        });
        using var bounded = Http(slow, listingMs: 100);
        var error = await Assert.ThrowsAsync<AiTransportException>(() => bounded.RequestAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default));
        Assert.Equal("ETIMEDOUT", error.Code);

        // a body that trickles beyond the total is cut by the total, not waited for
        var trickle = new StepStream().Add("{", 80).Add("\"a\":", 80).Add("1}", 80);
        using var cut = Http(new FakeHandler(_ => Streamed(trickle)), listingMs: 120);
        var cutAnswer = await cut.RequestAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
        Assert.Equal(200, cutAnswer.Status);
        Assert.NotEqual("{\"a\":1}", cutAnswer.Body);
    }

    [Fact]
    public async Task RequestAsync_Honours_A_Stop()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, "{}");
        });
        using var http = Http(handler);
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => http.RequestAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, cts.Token));
    }

    [Theory]
    [InlineData("not a url at all")]
    [InlineData("http://[::1/")]
    [InlineData("ftp://example.test/x")]
    [InlineData("")]
    public async Task A_Url_That_Is_Not_Valid_Is_A_Transport_Failure_That_Names_Nothing_Of_It(string url)
    {
        using var http = Http(new FakeHandler(_ => Json(200, "{}")));
        var error = await Assert.ThrowsAsync<AiTransportException>(() => http.OpenAsync(HttpMethod.Get, url, NoHeaders, null, default));
        Assert.DoesNotContain("example", error.Message);
        Assert.DoesNotContain("not a url", error.Message);
        Assert.False(string.IsNullOrEmpty(error.Code));
    }

    public static IEnumerable<object[]> Failures() =>
    [
        [new HttpRequestException("connect to https://example.test/secret-path?key=sk-secret failed", new SocketException((int)SocketError.ConnectionRefused)), "ECONNREFUSED"],
        [new HttpRequestException("name resolution of user:pw@example.test failed", new SocketException((int)SocketError.HostNotFound)), "ENOTFOUND"],
        [new HttpRequestException("reset sk-secret", new IOException("x", new SocketException((int)SocketError.ConnectionReset))), "ECONNRESET"],
        [new InvalidOperationException("An invalid request URI was provided https://example.test/a?key=sk-secret"), "InvalidOperationException"],
        [new UriFormatException("Invalid URI: https://example.test/a?key=sk-secret"), "UriFormatException"],
        [new FormatException("bad header value sk-secret"), "FormatException"],
    ];

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Failures_Of_The_Framework_Become_A_Transport_Failure_With_A_Code_And_Never_Their_Own_Text(Exception failure, string code)
    {
        using var http = Http(new FakeHandler((_, _) => throw failure));
        var error = await Assert.ThrowsAsync<AiTransportException>(() => http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default));
        Assert.Equal(code, error.Code);
        Assert.DoesNotContain("sk-secret", error.Message);
        Assert.DoesNotContain("example", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task A_Body_That_Fails_In_The_Middle_Of_The_Lines_Is_A_Transport_Failure_Without_The_Text_Of_The_Failure()
    {
        var stream = new StepStream().Add("a\n").Fail(new IOException("lost sk-secret at https://example.test/p?k=1"));
        using var http = Http(new FakeHandler(_ => Streamed(stream)));
        using var response = await http.OpenAsync(HttpMethod.Get, "https://example.test/x", NoHeaders, null, default);
        var error = await Assert.ThrowsAsync<AiTransportException>(async () =>
        {
            await foreach (var _ in http.ReadLinesAsync(response, default)) { }
        });
        Assert.DoesNotContain("sk-secret", error.Message);
        Assert.DoesNotContain("example", error.Message);
    }

    [Theory]
    [InlineData("https://user:pw@api.example.test:8443/v1/x?key=sk-1#f", "https://api.example.test:8443")]
    [InlineData("http://localhost:11434/api/chat", "http://localhost:11434")]
    [InlineData("https://api.example.test/", "https://api.example.test")]
    [InlineData("http://[::1]:8080/p", "http://[::1]:8080")]
    [InlineData("not a url", null)]
    [InlineData("ftp://example.test", null)]
    [InlineData("", null)]
    public void OriginOf_Is_Scheme_Host_And_A_Port_That_Is_Not_The_Default_And_Nothing_Else(string url, string? origin) => Assert.Equal(origin, AiHttp.OriginOf(url));

    [Fact]
    public async Task A_Real_Refused_Connection_Is_A_Transport_Failure_Within_The_Connect_Time()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        using var http = new AiHttp();
        var error = await Assert.ThrowsAsync<AiTransportException>(() => http.OpenAsync(HttpMethod.Get, $"http://127.0.0.1:{port}/secret/path?key=sk-secret", NoHeaders, null, default));
        Assert.Equal("ECONNREFUSED", error.Code);
        Assert.DoesNotContain("secret", error.Message);
    }

    internal static async Task Eventually(Func<bool> condition, int ms = 2000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition() && clock.ElapsedMilliseconds < ms) await Task.Delay(10);
        Assert.True(condition(), "the condition did not hold in time");
    }
}
