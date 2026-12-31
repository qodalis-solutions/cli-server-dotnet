using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Anthropic;
using Qodalis.Server.Plugins;
using Xunit;
using static Qodalis.Server.Tests.AiProviderTestKit;

namespace Qodalis.Server.Tests;

/// <summary>
/// The Anthropic provider (port of Node's <c>ai-anthropic.test.ts</c>): the shared vectors <c>providers.anthropic</c> (no network), the HTTP side with a fake handler, the timeouts and the stop, what an error
/// may say, the models, the tester and the entry point.
/// </summary>
[Collection(AiTimingCollection.Name)]
public class AiAnthropicTests
{
    private const string Key = "sk-ant-api03-TEST-SECRET-KEY-0123456789";

    private static QdResolvedConnection Conn(JsonObject? extra = null)
    {
        var settings = new JsonObject { ["apiKey"] = Key };
        if (extra is not null) foreach (var (k, v) in extra) settings[k] = v?.DeepClone();
        return AiProviderTestKit.Connection("anthropic", settings);
    }

    private static AiChatRequest Req(Action<AiChatRequest>? change = null)
    {
        var r = new AiChatRequest
        {
            Model = "claude-opus-5-6", System = "sys", Tools = [], MaxOutputTokens = 100,
            Messages = [new AiMessage { Role = "user", Parts = [new JsonObject { ["kind"] = "text", ["text"] = "hi" }] }],
        };
        change?.Invoke(r);
        return r;
    }

    private static AnthropicProvider Provider(HttpMessageHandler handler, Action<AiHttpOptionsBuilder>? tune = null)
    {
        var b = new AiHttpOptionsBuilder { Handler = handler };
        tune?.Invoke(b);
        return new AnthropicProvider(b.Build());
    }

    /// <summary>The settings of the timeouts a test wants short.</summary>
    private sealed class AiHttpOptionsBuilder
    {
        public HttpMessageHandler? Handler { get; set; }
        public int HeadersMs { get; set; } = 300_000;
        public int IdleMs { get; set; } = 300_000;
        public int ListingMs { get; set; } = 15_000;

        public AiHttpOptions Build() => new()
        {
            Handler = Handler, HeadersTimeout = TimeSpan.FromMilliseconds(HeadersMs), BodyIdleTimeout = TimeSpan.FromMilliseconds(IdleMs), ListingTimeout = TimeSpan.FromMilliseconds(ListingMs),
        };
    }

    /// <summary>Runs a chat; the events that came and the error it ended with.</summary>
    private static async Task<(List<AiChatEvent> Events, Exception? Error)> Run(AnthropicProvider provider, AiChatRequest request, QdResolvedConnection? connection = null, CancellationToken ct = default)
    {
        var events = new List<AiChatEvent>();
        try
        {
            await foreach (var e in provider.ChatAsync(request, connection ?? Conn(), ct)) events.Add(e);
        }
        catch (Exception error)
        {
            return (events, error);
        }
        return (events, null);
    }

    private static HttpResponseMessage Sse(IEnumerable<string> lines) => Lines(lines);

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Vectors
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    public static IEnumerable<object[]> RequestCases() => Index("anthropic", "requestCases");
    public static IEnumerable<object[]> StreamCases() => Index("anthropic", "streamCases");
    public static IEnumerable<object[]> ErrorCases() => Index("anthropic", "errorCases");
    public static IEnumerable<object[]> RetryCases() => Index("anthropic", "retryCases");

    [Theory]
    [MemberData(nameof(RequestCases))]
    public void Vectors_The_Request_Body(int i, string name)
    {
        var c = Case("anthropic", "requestCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        AssertJson(c["body"], AnthropicProvider.ToBody(Request(c["request"])));
        Assert.NotNull(name);
    }

    [Fact]
    public void ToBody_Does_Not_Change_The_Request_It_Is_Given()
    {
        var c = Cases("anthropic", "requestCases").First(x => x["name"]!.GetValue<string>().StartsWith("a call id the core renamed"));
        var request = Request(c["request"]);
        var before = AiJson.Serialize(request);
        AnthropicProvider.ToBody(request);
        Assert.Equal(before, AiJson.Serialize(request));
    }

    [Fact]
    public void A_File_Type_It_Cannot_Send_Is_A_Capability_Error_Naming_Files()
    {
        var bad = Req(r => r.Messages = [new AiMessage { Role = "user", Parts = [new JsonObject { ["kind"] = "file", ["name"] = "a.zip", ["mediaType"] = "application/zip", ["data"] = "UEs=" }] }]);
        var error = Assert.Throws<AiCapabilityError>(() => AnthropicProvider.ToBody(bad));
        Assert.Equal("files", error.Capability);
    }

    [Theory]
    [MemberData(nameof(StreamCases))]
    public async Task Vectors_The_Stream(int i, string name)
    {
        var c = Case("anthropic", "streamCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        var events = new List<AiChatEvent>();
        Exception? error = null;
        try
        {
            await foreach (var e in AnthropicProvider.FromStreamAsync(AsLines(c["lines"]!.AsArray().Select(l => l!.GetValue<string>())))) events.Add(e);
        }
        catch (Exception e)
        {
            error = e;
        }
        AssertJson(c["events"], EventsJson(events));
        if (c["error"] is { } expected)
        {
            var failure = Assert.IsType<AiProviderError>(error);
            Assert.Equal(expected["code"]!.GetValue<string>(), failure.Code);
        }
        else Assert.Null(error);
        Assert.NotNull(name);
    }

    [Fact]
    public async Task The_Stream_Accepts_Data_Without_A_Space_And_Comment_Lines()
    {
        string[] lines =
        [
            "event: message_start", "data:{\"type\":\"message_start\",\"message\":{\"usage\":{\"input_tokens\":1,\"output_tokens\":1}}}", ": a comment", "",
            "event: message_delta", "data: {\"type\":\"message_delta\",\"delta\":{\"stop_reason\":\"end_turn\"},\"usage\":{\"output_tokens\":2}}", "", "data: {\"type\":\"message_stop\"}", "",
        ];
        var events = await Collect(AnthropicProvider.FromStreamAsync(AsLines(lines)));
        AssertJson(JsonNode.Parse("[{\"type\":\"usage\",\"input\":1,\"output\":2},{\"type\":\"end\",\"reason\":\"stop\"}]"), EventsJson(events));
    }

    [Theory]
    [MemberData(nameof(ErrorCases))]
    public async Task Vectors_Errors(int i, string name)
    {
        var c = Case("anthropic", "errorCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        var (events, error) = await Run(Provider(new FakeHandler(_ => FromCase(c))), Req());
        Assert.Empty(events);
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal(c["code"]!.GetValue<string>(), failure.Code);
        Assert.Equal(c["retryAfterMs"]?.GetValue<long>(), failure.RetryAfterMs);
        Assert.NotNull(name);
    }

    [Fact]
    public async Task Vectors_Network_The_Connection_Itself_Fails()
    {
        var c = Cases("anthropic", "networkCases").Single();
        var handler = new FakeHandler((_, _) => throw new HttpRequestException($"fetch failed: could not reach https://api.anthropic.com with {Key}", new SocketException((int)SocketError.ConnectionRefused)));
        var (_, error) = await Run(Provider(handler), Req());
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal(c["code"]!.GetValue<string>(), failure.Code);
        Assert.DoesNotContain(Key, failure.Message);
        Assert.Contains("https://api.anthropic.com", failure.Message);
        Assert.Contains("ECONNREFUSED", failure.Message);
    }

    [Theory]
    [MemberData(nameof(RetryCases))]
    public async Task Vectors_A_Rejected_Thinking_History(int i, string name)
    {
        var c = Case("anthropic", "retryCases", i);
        Assert.Equal("documentation", c["source"]!.GetValue<string>());
        var answers = new List<Func<HttpResponseMessage>> { () => FromCase(c["first"]!.AsObject()) };
        if (c["second"] is JsonObject second)
            answers.Add(() => second["lines"] is JsonArray ls ? Sse(ls.Select(l => l!.GetValue<string>())) : FromCase(second));
        var handler = Queue([.. answers]);
        var request = Request(c["request"]);
        var (events, error) = await Run(Provider(handler), request);
        var seen = handler.Requests;
        Assert.Equal(c["second"] is null ? 1 : 2, seen.Count);
        AssertJson(AnthropicProvider.ToBody(request), seen[0].Json);
        if (c["second"] is not null)
        {
            AssertJson(c["secondBody"], seen[1].Json);
            Assert.DoesNotMatch("\"(?:redacted_)?thinking\"\\s*:\\s*\"?[A-Za-z]", seen[1].Body);
        }
        if (c["events"] is { } expected)
        {
            Assert.Null(error);
            AssertJson(expected, EventsJson(events));
        }
        else
        {
            Assert.Empty(events);
            var failure = Assert.IsType<AiProviderError>(error);
            Assert.Equal(c["code"]!.GetValue<string>(), failure.Code);
            Assert.Equal(c["retryAfterMs"]?.GetValue<long>(), failure.RetryAfterMs);
            Assert.DoesNotContain(Key, failure.Message);
        }
        Assert.NotNull(name);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Errors and secrets
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_Key_Appears_In_No_Message_Even_When_The_Api_Echoes_It()
    {
        var body = "{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key " + Key + "\"}}";
        var (_, error) = await Run(Provider(new FakeHandler(_ => Json(401, body))), Req());
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.DoesNotContain(Key, failure.Message);
        Assert.DoesNotContain("TEST-SECRET", failure.Message);
        Assert.DoesNotContain(Key, failure.ToString());
    }

    [Fact]
    public async Task A_Key_In_A_Stream_Error_Event_Is_Scrubbed_Too()
    {
        string[] lines = ["event: error", "data: {\"type\":\"error\",\"error\":{\"type\":\"api_error\",\"message\":\"trouble with " + Key + "\"}}", ""];
        var (_, error) = await Run(Provider(new FakeHandler(_ => Sse(lines))), Req());
        var failure = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", failure.Code);
        Assert.DoesNotContain(Key, failure.Message);
    }

    [Fact]
    public async Task A_Connection_Without_A_Key_Is_An_Auth_Error_Before_Any_Request()
    {
        var handler = new FakeHandler(_ => Json(200, "{}"));
        var (_, error) = await Run(Provider(handler), Req(), Conn(new JsonObject { ["apiKey"] = "" }));
        Assert.Equal("auth", Assert.IsType<AiProviderError>(error).Code);
        Assert.Empty(handler.Requests);
    }

    public static IEnumerable<object[]> FrameworkFailures() =>
    [
        [new HttpRequestException("An error occurred while sending the request to https://user:pw@gw.local/secret/path?key=" + Key, new SocketException((int)SocketError.HostNotFound)), "ENOTFOUND"],
        [new InvalidOperationException("An invalid request URI was provided: https://gw.local/secret/path?key=" + Key), "InvalidOperationException"],
        [new UriFormatException("Invalid URI: https://gw.local/secret/path?key=" + Key), "UriFormatException"],
        [new FormatException("The format of value '" + Key + "' is invalid."), "FormatException"],
    ];

    [Theory]
    [MemberData(nameof(FrameworkFailures))]
    public async Task A_Failure_Of_The_Framework_Is_An_Unavailable_Error_With_The_Origin_And_A_Code_Never_Its_Text(Exception failure, string code)
    {
        var provider = Provider(new FakeHandler((_, _) => throw failure));
        var (_, error) = await Run(provider, Req(), Conn(new JsonObject { ["baseUrl"] = "https://user:pw@gw.local:8443/secret/path?key=" + Key }));
        var e = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", e.Code);
        Assert.Equal($"could not reach the Anthropic API at https://gw.local:8443 ({code})", e.Message);
        foreach (var leak in new[] { Key, "secret", "user", "pw", "key=" }) Assert.DoesNotContain(leak, e.Message);
        Assert.Null(e.InnerException);
    }

    [Theory]
    [InlineData("not a url " + Key)]
    [InlineData("http://[::1/ " + Key)]
    [InlineData("ftp://gw.local/" + Key)]
    public async Task A_Base_Url_That_Is_Not_Usable_Is_An_Unavailable_Error_That_Shows_None_Of_It(string baseUrl)
    {
        var handler = new FakeHandler(_ => Json(200, "{}"));
        var (_, error) = await Run(Provider(handler), Req(), Conn(new JsonObject { ["baseUrl"] = baseUrl }));
        var e = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", e.Code);
        Assert.DoesNotContain(Key, e.Message);
        Assert.DoesNotContain("not a url", e.Message);
        Assert.DoesNotContain("gw.local", e.Message);
        Assert.Empty(handler.Requests);
        var listing = await Assert.ThrowsAsync<AiProviderError>(() => Provider(handler).ModelsAsync(Conn(new JsonObject { ["baseUrl"] = baseUrl })));
        Assert.DoesNotContain(Key, listing.Message);
        Assert.DoesNotContain("gw.local", listing.Message);
    }

    [Fact]
    public async Task The_Bodies_Of_The_Api_Are_Cut_To_A_Short_Message()
    {
        var body = "{\"type\":\"error\",\"error\":{\"type\":\"api_error\",\"message\":\"" + new string('x', 5000) + "\"}}";
        var (_, error) = await Run(Provider(new FakeHandler(_ => Json(500, body))), Req());
        Assert.True(Assert.IsType<AiProviderError>(error).Message.Length <= 504);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Timeouts and the stop
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_Stop_Before_The_Call_Ends_Without_An_Error()
    {
        var handler = new FakeHandler(_ => Json(200, "{}"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var (events, error) = await Run(Provider(handler), Req(), ct: cts.Token);
        Assert.Empty(events);
        Assert.Null(error);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task A_Stop_While_Waiting_For_The_Headers_Ends_At_Once_Without_An_Error_And_The_Late_Response_Is_Disposed()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>();
        var stream = new StepStream();
        var provider = Provider(new FakeHandler((_, _) => late.Task));
        using var cts = new CancellationTokenSource();
        var run = Run(provider, Req(), ct: cts.Token);
        await Task.Delay(100);
        var clock = Stopwatch.StartNew();
        cts.Cancel();
        var (events, error) = await run;
        Assert.True(clock.ElapsedMilliseconds < 1000, $"took {clock.ElapsedMilliseconds} ms");
        Assert.Empty(events);
        Assert.Null(error);
        late.SetResult(Streamed(stream));
        await AiProviderHttpTests.Eventually(() => stream.Disposed);
    }

    [Fact]
    public async Task A_Stop_While_Waiting_For_The_Next_Chunk_Ends_At_Once_Without_An_Error_And_The_Response_Is_Disposed()
    {
        var lines = Case("anthropic", "streamCases", 0)["lines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();
        // up to the first text delta and the blank line after it, then silence
        var upToText = lines.FindIndex(l => l.Contains("text_delta")) + 2;
        var stream = new StepStream(honourToken: false).Add(string.Join("\n", lines.Take(upToText + 1)) + "\n").Stall();
        var provider = Provider(new FakeHandler(_ => Streamed(stream)));
        using var cts = new CancellationTokenSource();
        var got = new List<AiChatEvent>();
        var clock = new Stopwatch();
        Exception? error = null;
        try
        {
            await foreach (var e in provider.ChatAsync(Req(), Conn(), cts.Token))
            {
                got.Add(e);
                if (!clock.IsRunning)
                {
                    clock.Start();
                    cts.CancelAfter(50);
                }
            }
        }
        catch (Exception e)
        {
            error = e;
        }
        Assert.Null(error);
        Assert.NotEmpty(got);
        Assert.True(clock.ElapsedMilliseconds < 1000, $"took {clock.ElapsedMilliseconds} ms");
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task The_Response_Is_Disposed_When_The_Consumer_Leaves_The_Stream_Early_And_When_It_Ends()
    {
        var lines = Case("anthropic", "streamCases", 0)["lines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();
        var early = new StepStream().Add(string.Join("\n", lines) + "\n");
        await foreach (var _ in Provider(new FakeHandler(_ => Streamed(early))).ChatAsync(Req(), Conn(), default)) break;
        Assert.True(early.Disposed);
        var whole = new StepStream().Add(string.Join("\n", lines) + "\n");
        await Collect(Provider(new FakeHandler(_ => Streamed(whole))).ChatAsync(Req(), Conn(), default));
        Assert.True(whole.Disposed);
    }

    [Fact]
    public async Task The_Response_Is_Disposed_After_An_Error_Answer()
    {
        var stream = new StepStream().Add("{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"no\"}}");
        var (_, error) = await Run(Provider(new FakeHandler(_ => Streamed(stream, 401))), Req());
        Assert.Equal("auth", Assert.IsType<AiProviderError>(error).Code);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task Waiting_For_The_Headers_Is_Bounded_And_Is_Unavailable_Not_A_Stop()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, "{}");
        });
        var (events, error) = await Run(Provider(handler, o => o.HeadersMs = 100), Req());
        Assert.Empty(events);
        var e = Assert.IsType<AiProviderError>(error);
        Assert.Equal("unavailable", e.Code);
        Assert.DoesNotContain(Key, e.Message);
    }

    [Fact]
    public async Task Silence_Between_Chunks_Is_Bounded_Unavailable_While_A_Stream_Longer_Than_The_Limit_That_Keeps_Talking_Is_Not_Cut()
    {
        var lines = Case("anthropic", "streamCases", 0)["lines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();
        // 24 lines 70 ms apart (1680 ms in all) with a limit of 1000 ms: more than the limit in all, each gap about a fourteenth of it, so a loaded machine does not trip it
        var talking = new StepStream();
        foreach (var line in lines) talking.Add(line + "\n", 70);
        var (events, error) = await Run(Provider(new FakeHandler(_ => Streamed(talking)), o => o.IdleMs = 1000), Req());
        Assert.Null(error);
        AssertJson(Case("anthropic", "streamCases", 0)["events"], EventsJson(events));

        var silent = new StepStream().Add(string.Join("\n", lines.Take(6)) + "\n").Stall();
        var (_, cut) = await Run(Provider(new FakeHandler(_ => Streamed(silent)), o => o.IdleMs = 1000), Req());
        Assert.Equal("unavailable", Assert.IsType<AiProviderError>(cut).Code);
    }

    [Fact]
    public async Task A_Model_Listing_Is_Bounded_As_A_Whole()
    {
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Json(200, "{}");
        });
        var clock = Stopwatch.StartNew();
        var e = await Assert.ThrowsAsync<AiProviderError>(() => Provider(handler, o => o.ListingMs = 150).ModelsAsync(Conn()));
        Assert.Equal("unavailable", e.Code);
        Assert.True(clock.ElapsedMilliseconds < 3000);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Chat over HTTP
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    private static List<string> FirstStream() => Case("anthropic", "streamCases", 0)["lines"]!.AsArray().Select(l => l!.GetValue<string>()).ToList();

    [Fact]
    public async Task Chat_Posts_The_Messages_Url_With_The_Key_The_Api_Version_And_The_Body_And_Streams_The_Events()
    {
        var handler = new FakeHandler(_ => Sse(FirstStream()));
        var request = Req(r => r.System = "be brief");
        var (events, error) = await Run(Provider(handler), request);
        Assert.Null(error);
        AssertJson(Case("anthropic", "streamCases", 0)["events"], EventsJson(events));
        var seen = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Post, "https://api.anthropic.com/v1/messages"), (seen.Method, seen.Url));
        Assert.Equal(Key, seen.Headers["x-api-key"]);
        Assert.Equal("2026-10-21", seen.Headers["anthropic-version"]);
        Assert.Equal("2026-10-21", AnthropicProvider.ApiVersion);
        Assert.StartsWith("application/json", seen.Headers["content-type"]);
        Assert.Equal("text/event-stream", seen.Headers["accept"]);
        AssertJson(AnthropicProvider.ToBody(request), seen.Json);
        Assert.True(seen.Json!["stream"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("http://gateway.local:8080/", "http://gateway.local:8080/v1/messages")]
    [InlineData("http://gateway.local/proxy/v1", "http://gateway.local/proxy/v1/messages")]
    [InlineData("", "https://api.anthropic.com/v1/messages")]
    public async Task The_Base_Url_May_End_In_A_Slash_Or_In_V1(string baseUrl, string url)
    {
        var handler = new FakeHandler(_ => Sse(FirstStream()));
        await Run(Provider(handler), Req(), Conn(new JsonObject { ["baseUrl"] = baseUrl }));
        Assert.Equal(url, handler.Requests[0].Url);
    }

    [Fact]
    public async Task A_Body_That_Arrives_In_Odd_Chunks_Gives_The_Same_Events()
    {
        var bytes = Encoding.UTF8.GetBytes(string.Join("\n", FirstStream()) + "\n");
        var stream = new StepStream();
        for (var i = 0; i < bytes.Length; i += 7) stream.AddBytes(bytes[i..Math.Min(bytes.Length, i + 7)]);
        var (events, error) = await Run(Provider(new FakeHandler(_ => Streamed(stream))), Req());
        Assert.Null(error);
        AssertJson(Case("anthropic", "streamCases", 0)["events"], EventsJson(events));
    }

    [Fact]
    public async Task A_Multi_Byte_Character_Cut_Between_Two_Chunks_Survives()
    {
        var c = Cases("anthropic", "streamCases").First(x => x["name"]!.GetValue<string>().StartsWith("reasoning:"));
        var text = string.Join("\n", c["lines"]!.AsArray().Select(l => l!.GetValue<string>())) + "\n";
        var bytes = Encoding.UTF8.GetBytes(text);
        var at = Encoding.UTF8.GetByteCount(text[..text.IndexOf('×')]) + 1;
        var stream = new StepStream().AddBytes(bytes[..at]).AddBytes(bytes[at..]);
        var (events, _) = await Run(Provider(new FakeHandler(_ => Streamed(stream))), Req());
        AssertJson(c["events"], EventsJson(events));
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Models
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    private static JsonObject Entry(string id, Action<JsonObject>? change = null)
    {
        var o = new JsonObject { ["type"] = "model", ["id"] = id, ["display_name"] = id, ["created_at"] = "2026-01-01T00:00:00Z", ["lifecycle"] = "active", ["max_input_tokens"] = 1_000_000, ["max_tokens"] = 128_000 };
        change?.Invoke(o);
        return o;
    }

    private static HttpResponseMessage Page(IEnumerable<JsonObject> data, bool more = false, string? last = null) =>
        Json(200, new JsonObject { ["data"] = new JsonArray([.. data.Select(d => (JsonNode?)d)]), ["has_more"] = more, ["first_id"] = null, ["last_id"] = last }.ToJsonString());

    [Fact]
    public async Task Models_Merge_The_Api_List_With_The_Table_An_Unknown_Id_Gets_No_Tools_And_Is_Listed_As_Api()
    {
        var handler = new FakeHandler(_ => Page(
        [
            Entry("claude-opus-5-6", o => o["display_name"] = "Claude Opus 5.6"),
            Entry("claude-brand-new-9", o =>
            {
                o["max_input_tokens"] = 500_000;
                o["max_tokens"] = 64_000;
                o["capabilities"] = JsonNode.Parse("{\"image_input\":{\"supported\":true},\"pdf_input\":{\"supported\":false},\"structured_outputs\":{\"supported\":true}}");
            }),
        ]));
        var models = await Provider(handler).ModelsAsync(Conn());
        var known = models.Single(m => m.Id == "claude-opus-5-6");
        Assert.Equal(("Claude Opus 5.6", "api"), (known.Title, known.Listed));
        var k = known.Capabilities;
        Assert.Equal((true, true, true, true, true, true, true, true, 1_000_000L, 128_000L), (k.Tools, k.ParallelTools, k.Streaming, k.Images, k.Files, k.Reasoning, k.StructuredOutput, k.PromptCaching, k.ContextWindow, k.MaxOutput));
        var unknown = models.Single(m => m.Id == "claude-brand-new-9");
        var u = unknown.Capabilities;
        Assert.Equal("api", unknown.Listed);
        Assert.Equal((false, false, true, false, true, false, true, false, 500_000L, 64_000L), (u.Tools, u.ParallelTools, u.Streaming, u.Reasoning, u.Images, u.Files, u.StructuredOutput, u.PromptCaching, u.ContextWindow, u.MaxOutput));
        var seen = Assert.Single(handler.Requests);
        Assert.Matches("^https://api\\.anthropic\\.com/v1/models\\?limit=1000", seen.Url);
        Assert.Equal(HttpMethod.Get, seen.Method);
        Assert.Equal(Key, seen.Headers["x-api-key"]);
        Assert.Equal("2026-10-21", seen.Headers["anthropic-version"]);
    }

    [Fact]
    public async Task Models_Read_Every_Page_And_Leave_Out_Retired_Models()
    {
        var handler = Queue(
            () => Page([Entry("claude-sonnet-5-6")], true, "claude-sonnet-5-6"),
            () => Page([Entry("claude-haiku-5-5"), Entry("claude-old-1", o => o["lifecycle"] = "retired")]));
        var models = await Provider(handler).ModelsAsync(Conn());
        Assert.Equal(["claude-sonnet-5-6", "claude-haiku-5-5"], models.Select(m => m.Id));
        Assert.Contains("after_id=claude-sonnet-5-6", handler.Requests[1].Url);
    }

    [Fact]
    public async Task A_Cursor_Is_Escaped_In_The_Url()
    {
        var handler = Queue(() => Page([Entry("claude-sonnet-5-6")], true, "a b&c=d"), () => Page([]));
        await Provider(handler).ModelsAsync(Conn());
        Assert.Contains("after_id=a%20b%26c%3Dd", handler.Requests[1].Url);
    }

    [Fact]
    public void A_Dated_Id_Matches_The_Table_By_Its_Prefix()
    {
        Assert.Equal(200_000, AnthropicModels.Capabilities("claude-haiku-4-5-20251001")?.ContextWindow);
        Assert.Equal(1_000_000, AnthropicModels.Capabilities("claude-opus-5-6-20270101")?.ContextWindow);
        Assert.Null(AnthropicModels.Capabilities("claude-opus-5-60"));
        Assert.Null(AnthropicModels.Capabilities("gpt-4"));
    }

    [Fact]
    public void The_Table_Every_Model_Has_Tools_Prices_And_Limits()
    {
        var all = AnthropicModels.All();
        Assert.True(all.Count > 10);
        foreach (var m in all)
        {
            Assert.True(m.Capabilities is { Tools: true, Streaming: true, PromptCaching: true }, m.Id);
            Assert.Equal("USD", m.Capabilities.Prices!.Currency);
            Assert.True(m.Capabilities.Prices.Input > 0);
            Assert.True(m.Capabilities.Prices.CacheRead < m.Capabilities.Prices.Input);
            Assert.True(m.Capabilities.Prices.CacheWrite > m.Capabilities.Prices.Input);
            Assert.Equal("table", m.Listed);
        }
        var p = AnthropicModels.Capabilities("claude-opus-5-6")!.Prices!;
        Assert.Equal((4d, 20d, 0.2, 5d), (p.Input, p.Output, p.CacheRead, p.CacheWrite));
        Assert.False(AnthropicModels.Capabilities("claude-haiku-4-5-20251001")!.Reasoning);
    }

    [Fact]
    public async Task With_No_Models_Endpoint_It_Falls_Back_To_The_Table_Listed_As_Table()
    {
        var handler = new FakeHandler(_ => Json(404, "{\"type\":\"error\",\"error\":{\"type\":\"not_found_error\",\"message\":\"nope\"}}"));
        var models = await Provider(handler).ModelsAsync(Conn(new JsonObject { ["baseUrl"] = "http://gateway.local" }));
        Assert.Equal(AnthropicModels.All().Count, models.Count);
        Assert.All(models, m => Assert.Equal("table", m.Listed));
    }

    [Fact]
    public async Task A_401_Listing_Is_Thrown_As_Auth_Without_The_Key()
    {
        var body = "{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key " + Key + "\"}}";
        var e = await Assert.ThrowsAsync<AiProviderError>(() => Provider(new FakeHandler(_ => Json(401, body))).ModelsAsync(Conn()));
        Assert.Equal("auth", e.Code);
        Assert.DoesNotContain(Key, e.Message);
    }

    [Fact]
    public async Task A_Listing_That_Is_Not_Understood_Is_Unavailable()
    {
        var e = await Assert.ThrowsAsync<AiProviderError>(() => Provider(new FakeHandler(_ => Json(200, "{\"nope\":1}"))).ModelsAsync(Conn()));
        Assert.Equal("unavailable", e.Code);
    }

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // The tester and the entry point
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_Tester_Lists_The_Models_And_Scrubs_A_Failure()
    {
        var ok = await Provider(new FakeHandler(_ => Page([Entry("claude-opus-5-6")]))).TestAsync(Conn());
        Assert.True(ok.Ok);
        Assert.Matches("1 model", ok.Message);
        var bad = await Provider(new FakeHandler(_ => Json(401, "{\"type\":\"error\",\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key " + Key + "\"}}"))).TestAsync(Conn());
        Assert.False(bad.Ok);
        Assert.DoesNotContain(Key, bad.Message);
        Assert.Matches("401", bad.Message);
        var broken = await Provider(new FakeHandler((_, _) => throw new InvalidOperationException(Key))).TestAsync(Conn());
        Assert.False(broken.Ok);
        Assert.DoesNotContain(Key, broken.Message);
    }

    [Fact]
    public void The_Entry_Declares_Requires_Ai_Order_67_After_The_Ai_Plugin_And_The_Version_Of_The_Ai_Plugin()
    {
        var attribute = typeof(AnthropicPluginEntry).Assembly.GetCustomAttributes(typeof(QdPluginAttribute), false).Cast<QdPluginAttribute>().Single();
        Assert.Equal(("ai-anthropic", 67), (attribute.Id, attribute.Order));
        var ai = typeof(AiPluginEntry).Assembly.GetCustomAttributes(typeof(QdPluginAttribute), false).Cast<QdPluginAttribute>().Single();
        Assert.True(attribute.Order > ai.Order);
        var entry = (IQdPluginEntry)new AnthropicPluginEntry();
        Assert.Equal(["ai"], entry.Requires!.Keys);
        Assert.Equal("*", entry.Requires["ai"]);
        Assert.Equal(typeof(AiPluginEntry).Assembly.GetName().Version, typeof(AnthropicPluginEntry).Assembly.GetName().Version);
        Assert.Equal("Qodalis.Server.Plugin.Ai.Anthropic", typeof(AnthropicPluginEntry).Assembly.GetName().Name);
    }

    [Fact]
    public void The_Connection_Type_Has_The_Key_As_A_Required_Secret_And_The_Base_Url_As_An_Advanced_Endpoint()
    {
        var fields = AnthropicPluginEntry.ConnectionFields().ToDictionary(f => f.Key);
        Assert.Equal(["apiKey", "baseUrl"], AnthropicPluginEntry.ConnectionFields().Select(f => f.Key));
        Assert.Equal(("secret", true), (fields["apiKey"].Type, fields["apiKey"].Required));
        Assert.Equal(("url", true, true), (fields["baseUrl"].Type, fields["baseUrl"].Advanced, fields["baseUrl"].Endpoint));
    }

    [Collection("ServerPlugins")]
    public sealed class EntryPoint : IAsyncLifetime
    {
        private readonly List<string> _dirs = [];
        private readonly List<IHost> _hosts = [];

        public Task InitializeAsync() => Task.CompletedTask;

        public async Task DisposeAsync()
        {
            foreach (var host in _hosts)
            {
                await host.StopAsync();
                host.Dispose();
            }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var dir in _dirs)
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
            }
        }

        private async Task<(IHost Host, QdBuilder Builder)> StartAsync(Action<QdBuilder> configure)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"qd-ai-anthropic-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            _dirs.Add(dir);
            QdBuilder? builder = null;
            var host = await new HostBuilder().ConfigureWebHost(web =>
            {
                web.UseTestServer();
                web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
                {
                    builder = qd;
                    qd.AllowAnonymousAdmin();
                    qd.ConfigureServerPlugins(o => o.DataDir = dir);
                    configure(qd);
                }));
                web.Configure(app =>
                {
                    app.UseRouting();
                    app.UseEndpoints(e => e.MapControllers());
                    app.UseQd();
                });
            }).StartAsyncOrDispose();
            _hosts.Add(host);
            await host.Services.GetRequiredService<QdConfigRegistry>().ReadyAsync();
            return (host, builder!);
        }

        private static void WithAi(QdBuilder qd)
        {
            // The ai plugin must be configured to load; a plugin that requires it waits for that
            qd.AddConnectionType(new QdConnectionTypeDescriptor { Id = "ai-test", Title = "Test model", Kind = "ai", Fields = [] });
            qd.AddConnection("main", "ai-test", "ai");
            qd.AddPlugin<AiPluginEntry>(new { connection = "main", model = "test-model" });
        }

        [Fact]
        public async Task It_Adds_The_Connection_Type_A_Tester_And_The_Provider_On_The_Ai_Service()
        {
            var (host, qd) = await StartAsync(q =>
            {
                WithAi(q);
                q.AddPlugin<AnthropicPluginEntry>();
            });
            var plugins = host.Services.GetRequiredService<QdServerPlugins>();
            Assert.Equal(QdServerPluginStatuses.Loaded, plugins.States().Single(s => s.Name == "ai-anthropic").Status);
            var type = qd.Connections!.Types().Single(t => t.Id == "anthropic");
            Assert.Equal("ai", type.Kind);
            Assert.Equal(["apiKey", "baseUrl"], type.Fields.Select(f => f.Key));
            Assert.True(qd.Connections.Testable("anthropic"));
            var service = host.Services.GetRequiredService<QdPluginServices>().Get<AiService>(AiConstants.Service)!;
            var provider = service.Providers.All().Single(p => p.Type == "anthropic");
            Assert.Equal(("anthropic", "Anthropic"), (provider.ConnectionType, provider.Title));
            // The registered tester reaches the base URL of the connection and says what went wrong without the key or the path
            var closed = new TcpListener(System.Net.IPAddress.Loopback, 0);
            closed.Start();
            var port = ((System.Net.IPEndPoint)closed.LocalEndpoint).Port;
            closed.Stop();
            var result = await qd.Connections.TestAsync("anthropic", new JsonObject { ["apiKey"] = Key, ["baseUrl"] = $"http://127.0.0.1:{port}/secret/path" });
            Assert.False(result.Ok);
            Assert.DoesNotContain(Key, result.Message ?? "");
            Assert.DoesNotContain("secret", result.Message ?? "");
        }

        [Fact]
        public async Task Without_The_Ai_Plugin_It_Does_Not_Load()
        {
            var (host, _) = await StartAsync(q => q.AddPlugin<AnthropicPluginEntry>());
            var state = host.Services.GetRequiredService<QdServerPlugins>().States().Single(s => s.Name == "ai-anthropic");
            Assert.NotEqual(QdServerPluginStatuses.Loaded, state.Status);
        }
    }
}
