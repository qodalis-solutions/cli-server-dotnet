using System.Globalization;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Http;

namespace Qodalis.Cli.Tests;

/// <summary>The HTTP caching sections of the shared vectors: <c>etag</c>, <c>notModified</c>, <c>responseCacheKeys</c> and <c>responseCacheable</c>.</summary>
public class HttpCacheVectorTests
{
    private static Func<string, string?> Headers(JsonNode? headers)
    {
        var map = ((JsonObject?)headers ?? []).ToDictionary(p => p.Key.ToLowerInvariant(), p => (string?)p.Value);
        return name => map.GetValueOrDefault(name.ToLowerInvariant());
    }

    [Fact]
    public void Etag_OfTheBody()
    {
        foreach (var c in EventsVectors.Section("etag"))
            Assert.Equal((string)c!["etag"]!, CliHttpCache.Etag(EventsVectors.Expand(c["body"])!.GetValue<string>()));
    }

    [Fact]
    public void NotModified_ForRequestHeadersAndValidators()
    {
        var n = 0;
        foreach (var c in EventsVectors.Section("notModified"))
        {
            var v = (JsonObject)c!["validators"]!;
            DateTimeOffset? modified = v["lastModified"] switch
            {
                null => null,
                JsonValue value when value.TryGetValue<long>(out var ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms),
                var other => DateTimeOffset.Parse((string)other!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal),
            };
            var result = CliHttpCache.NotModified(Headers(c["headers"]), new CliValidators((string?)v["etag"], modified));
            Assert.True((bool)c["result"]! == result, c.ToJsonString());
            n++;
        }
        Assert.Equal(20, n);
    }

    [Fact]
    public void ResponseCacheKeys_HostPathQueryVaryAndScope()
    {
        var n = 0;
        foreach (var c in EventsVectors.Section("responseCacheKeys"))
        {
            var vary = c!["vary"] is JsonArray a ? a.Select(x => (string)x!).ToList() : null;
            var key = CliResponseCacheRules.Key((string)c["host"]!, (string)c["path"]!, (string)c["query"]!, Headers(c["headers"]), vary, (string?)c["scope"]);
            Assert.Equal((string)c["key"]!, key);
            n++;
        }
        Assert.Equal(20, n);
    }

    [Fact]
    public void ResponseCacheable_RequestsAndResponses()
    {
        var section = (JsonObject)EventsVectors.Load()["responseCacheable"]!;
        var requests = 0;
        foreach (var c in (JsonArray)section["requests"]!)
        {
            var headers = Headers(c!["headers"]);
            var got = CliResponseCacheRules.Uncacheable((string)c["method"]!, h => headers(h) != null, (bool?)c["principal"] == true, (bool?)c["afterGuard"] == true);
            Assert.True((bool)c["uncacheable"]! == got, c.ToJsonString());
            requests++;
        }
        var responses = 0;
        foreach (var c in (JsonArray)section["responses"]!)
        {
            var headers = Headers(c!["headers"]);
            var max = c["maxEntryBytes"] is { } m ? (long)m : 1_048_576L;
            Assert.Equal((string?)c["reason"], CliResponseCacheRules.NotStoredReason((int)c["status"]!, headers("set-cookie") != null, headers("cache-control"), (long)c["bytes"]!, max));
            responses++;
        }
        Assert.Equal((15, 16), (requests, responses));
    }
}
