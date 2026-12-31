using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Plugin.Ai;

namespace Qodalis.Server.Tests;

/// <summary>What the tests of the three model-provider plugins share: a fake HTTP handler, bodies that arrive in steps, the vectors of <c>providers.*</c> and the events as the vectors write them.</summary>
internal static class AiProviderTestKit
{
    /// <summary>A request the fake handler saw: method, URL, headers (lower-case names) and the text of the body.</summary>
    internal sealed record Seen(HttpMethod Method, string Url, Dictionary<string, string> Headers, string Body)
    {
        public JsonNode? Json => string.IsNullOrEmpty(Body) ? null : JsonNode.Parse(Body);
    }

    /// <summary>Answers each request with <c>respond</c>, never touches the network, and keeps what it saw.</summary>
    internal sealed class FakeHandler(Func<Seen, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private readonly List<Seen> _seen = [];

        public IReadOnlyList<Seen> Requests
        {
            get
            {
                lock (_seen) return [.. _seen];
            }
        }

        public FakeHandler(Func<Seen, HttpResponseMessage> respond) : this((s, _) => Task.FromResult(respond(s)))
        {
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in request.Headers) headers[h.Key.ToLowerInvariant()] = string.Join(",", h.Value);
            if (request.Content is not null)
                foreach (var h in request.Content.Headers) headers[h.Key.ToLowerInvariant()] = string.Join(",", h.Value);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var seen = new Seen(request.Method, request.RequestUri!.AbsoluteUri, headers, body);
            lock (_seen) _seen.Add(seen);
            return await respond(seen, cancellationToken);
        }
    }

    /// <summary>A handler that answers the queued responses in order.</summary>
    internal static FakeHandler Queue(params Func<HttpResponseMessage>[] answers)
    {
        var queue = new Queue<Func<HttpResponseMessage>>(answers);
        return new FakeHandler(_ =>
        {
            lock (queue) return queue.Count > 0 ? queue.Dequeue()() : throw new InvalidOperationException("no more answers queued");
        });
    }

    internal static HttpResponseMessage Json(int status, string body, IDictionary<string, string>? headers = null)
    {
        var response = new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        foreach (var (k, v) in headers ?? new Dictionary<string, string>()) response.Headers.TryAddWithoutValidation(k, v);
        return response;
    }

    internal static HttpResponseMessage Lines(IEnumerable<string> lines, int status = 200, string contentType = "text/event-stream") =>
        new((System.Net.HttpStatusCode)status) { Content = new StringContent(string.Join("\n", lines) + "\n", Encoding.UTF8, contentType) };

    /// <summary>A response body that gives its chunks one by one; a step may wait, stall for ever, or fail. <see cref="Disposed"/> says whether the response was disposed.</summary>
    internal sealed class StepStream(bool honourToken = true) : Stream
    {
        internal sealed record Step(byte[]? Data, TimeSpan Delay = default, bool Stall = false, Exception? Fail = null);

        private readonly Queue<Step> _steps = new();
        private byte[]? _rest;
        public volatile bool Disposed;
        public int Reads;

        public StepStream Add(string text, int delayMs = 0)
        {
            _steps.Enqueue(new(Encoding.UTF8.GetBytes(text), TimeSpan.FromMilliseconds(delayMs)));
            return this;
        }

        public StepStream AddBytes(byte[] data)
        {
            _steps.Enqueue(new(data));
            return this;
        }

        public StepStream Stall()
        {
            _steps.Enqueue(new(null, Stall: true));
            return this;
        }

        public StepStream Fail(Exception e)
        {
            _steps.Enqueue(new(null, Fail: e));
            return this;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Reads);
            if (_rest is null)
            {
                if (!_steps.TryDequeue(out var step)) return 0;
                if (step.Fail is not null) throw step.Fail;
                var token = honourToken ? cancellationToken : CancellationToken.None;
                if (step.Stall) await Task.Delay(Timeout.Infinite, token);
                if (step.Delay > TimeSpan.Zero) await Task.Delay(step.Delay, token);
                _rest = step.Data;
            }
            var n = Math.Min(buffer.Length, _rest!.Length);
            _rest.AsMemory(0, n).CopyTo(buffer);
            _rest = n == _rest.Length ? null : _rest[n..];
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal static HttpResponseMessage Streamed(StepStream stream, int status = 200) =>
        new((System.Net.HttpStatusCode)status) { Content = new StreamContent(stream) };

    // ------------------------------------------------------------------------------------------------------------------------------------------------------
    // Vectors
    // ------------------------------------------------------------------------------------------------------------------------------------------------------

    /// <summary>The section <c>providers.&lt;name&gt;</c> of the shared vectors.</summary>
    internal static JsonObject Vectors(string provider) => AiVectors.Root["providers"]![provider]!.AsObject();

    internal static IEnumerable<JsonObject> Cases(string provider, string section) => Vectors(provider)[section]!.AsArray().Select(n => n!.AsObject());

    /// <summary>The names of a section's cases as xunit theory data (one row per case, by index).</summary>
    internal static IEnumerable<object[]> Index(string provider, string section) =>
        Vectors(provider)[section]!.AsArray().Select((c, i) => new object[] { i, c!["name"]!.GetValue<string>() });

    internal static JsonObject Case(string provider, string section, int index) => Vectors(provider)[section]!.AsArray()[index]!.AsObject();

    internal static AiChatRequest Request(JsonNode? node) => JsonSerializer.Deserialize<AiChatRequest>(node!.ToJsonString(), AiJson.Options)!;

    internal static QdResolvedConnection Connection(string type, JsonObject? settings = null) =>
        new() { Name = "main", Type = type, Kind = "ai", Settings = settings ?? new JsonObject() };

    internal static async Task<List<AiChatEvent>> Collect(IAsyncEnumerable<AiChatEvent> events, CancellationToken cancellationToken = default)
    {
        var list = new List<AiChatEvent>();
        await foreach (var e in events.WithCancellation(cancellationToken)) list.Add(e);
        return list;
    }

    internal static async IAsyncEnumerable<string> AsLines(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            await Task.Yield();
            yield return line;
        }
    }

    /// <summary>An event as the vectors write it: only the fields its type carries.</summary>
    internal static JsonObject EventJson(AiChatEvent e)
    {
        var o = new JsonObject { ["type"] = e.Type };
        switch (e.Type)
        {
            case "text":
            case "reasoning":
                o["delta"] = e.Delta;
                break;
            case "tool-call":
                o["callId"] = e.CallId;
                o["name"] = e.Name;
                o["args"] = e.Args?.DeepClone();
                break;
            case "usage":
                o["input"] = e.Input;
                o["output"] = e.Output;
                if (e.CacheRead is not null) o["cacheRead"] = e.CacheRead;
                if (e.CacheWrite is not null) o["cacheWrite"] = e.CacheWrite;
                break;
            case "end":
                o["reason"] = e.Reason;
                if (e.Message is not null) o["message"] = e.Message;
                if (e.ProviderData is not null) o["providerData"] = e.ProviderData.DeepClone();
                break;
        }
        return o;
    }

    internal static JsonArray EventsJson(IEnumerable<AiChatEvent> events) => new([.. events.Select(e => (JsonNode?)EventJson(e))]);

    internal static string Show(JsonNode? node) => node?.ToJsonString() ?? "null";

    /// <summary>Two JSON values are equal when their objects have the same keys (in any order), their arrays the same items in order and their numbers the same value.</summary>
    internal static bool JsonEq(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null): return true;
            case (JsonObject x, JsonObject y):
                return x.Count == y.Count && x.All(p => y.TryGetPropertyValue(p.Key, out var other) && JsonEq(p.Value, other));
            case (JsonArray x, JsonArray y):
                return x.Count == y.Count && x.Zip(y).All(t => JsonEq(t.First, t.Second));
            case (JsonValue x, JsonValue y):
                if (x.TryGetValue<double>(out var dx) && y.TryGetValue<double>(out var dy)) return dx == dy;
                return x.ToJsonString() == y.ToJsonString();
            default: return false;
        }
    }

    internal static void AssertJson(JsonNode? expected, JsonNode? actual) =>
        Xunit.Assert.True(JsonEq(expected, actual), $"expected {Show(expected)}{Environment.NewLine}actual   {Show(actual)}");

    /// <summary>The headers of a vector case as a plain dictionary.</summary>
    internal static Dictionary<string, string> HeadersOf(JsonNode? node) =>
        (node as JsonObject)?.ToDictionary(p => p.Key, p => p.Value!.GetValue<string>()) ?? [];

    internal static HttpResponseMessage FromCase(JsonObject c)
    {
        var response = Json(c["status"]!.GetValue<int>(), c["body"]?.GetValue<string>() ?? "", HeadersOf(c["headers"]));
        return response;
    }
}
