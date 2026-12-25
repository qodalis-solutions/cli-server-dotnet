using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.Http;

namespace Qodalis.Cli.Http;

/// <summary>What the response cache keeps of an answer: what the handler gave, every header but the ones recomputed.</summary>
public sealed class CliStoredResponse
{
    public int Status { get; set; }
    public Dictionary<string, string[]> Headers { get; set; } = [];
    public string Body { get; set; } = "";

    /// <summary><c>utf8</c> or <c>base64</c>.</summary>
    public string Encoding { get; set; } = "utf8";

    public long StoredAt { get; set; }
}

/// <summary>Options of the response cache of a route (contract 12.1 and 20.2).</summary>
public sealed class CliResponseCacheOptions
{
    /// <summary>Seconds an entry lives.</summary>
    public int Ttl { get; set; } = 60;

    /// <summary>Seconds an entry lives, asked on every request (a setting that changes at run time); wins over <see cref="Ttl"/>. 0 or less: the route is not cached.</summary>
    public Func<int>? TtlFor { get; set; }

    /// <summary>True: this request passes through uncached (and no <c>X-Cache</c> header).</summary>
    public Func<HttpContext, bool>? Bypass { get; set; }

    /// <summary>Tags of the entries; <c>{name}</c> is replaced by the value of the route parameter <c>name</c>.</summary>
    public string[] Tags { get; set; } = [];

    /// <summary>Tags computed from the request, besides <see cref="Tags"/>.</summary>
    public Func<HttpContext, IEnumerable<string>>? TagsFor { get; set; }

    /// <summary>Request headers that make the answer differ (default <c>accept-language</c>; <c>accept-encoding</c> is never part of the key).</summary>
    public string[] Vary { get; set; } = ["accept-language"];

    /// <summary>The query parameters the route knows: a request with another parameter passes through uncached. Without it a path holds at most <see cref="MaxVariants"/> entries.</summary>
    public string[]? Query { get; set; }

    /// <summary>Most entries one path holds in this process when <see cref="Query"/> is not given; beyond that answers are not stored.</summary>
    public int MaxVariants { get; set; } = 200;

    /// <summary>Largest body stored and buffered; a larger answer is passed through as it comes and not stored.</summary>
    public int MaxEntryBytes { get; set; } = 1_048_576;

    /// <summary>The request is from a signed-in caller (a resolved principal): then it is never cached. Default: the users plugin's principal on the request.</summary>
    public Func<HttpContext, bool>? HasPrincipal { get; set; }

    /// <summary>The route sits behind a guard that already authenticated and counted the request: only <c>Cookie</c> keeps it out.</summary>
    public bool AfterGuard { get; set; }

    /// <summary>Makes the entry one caller's own: the text (a token id) is the last part of the key. Null or absent: one entry for everyone.</summary>
    public Func<HttpContext, string?>? Scope { get; set; }

    /// <summary>When set and it answers null for an <see cref="AfterGuard"/> route, nothing is cached (no token id, no caching).</summary>
    public bool RequireScope { get; set; }

    /// <summary>Asked when an answer is about to be stored: false keeps it out.</summary>
    public Func<HttpContext, bool>? ShouldStore { get; set; }
}

/// <summary>The response cache of public GET and HEAD routes: <c>[CliResponseCache(Ttl = 60, Tags = ["content:articles"])]</c> or <see cref="CliResponseCacheFilter"/>.</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class CliResponseCacheAttribute : Attribute, IFilterFactory
{
    public int Ttl { get; set; } = 60;
    public string[] Tags { get; set; } = [];
    public string[] Vary { get; set; } = ["accept-language"];
    public string[]? Query { get; set; }

    public bool IsReusable => true;

    public IFilterMetadata CreateInstance(IServiceProvider serviceProvider) => new CliResponseCacheFilter(serviceProvider.GetRequiredService<ICliCache>(), new CliResponseCacheOptions
    {
        Ttl = Ttl, Tags = Tags, Vary = Vary, Query = Query,
    });
}

/// <summary>
/// The response cache (contract 12.1, 20.2): it never stores or serves a request that carries <c>Authorization</c>, <c>Cookie</c>, <c>X-Api-Key</c> or a resolved principal; such a request
/// passes through untouched and gets no <c>X-Cache</c> header. A hit replays what the handler gave; a large answer is passed through as it comes.
/// </summary>
public sealed class CliResponseCacheFilter : IAsyncResourceFilter
{
    private static readonly HashSet<string> NotReplayed = new(["set-cookie", "date", "connection", "keep-alive", "transfer-encoding", "content-length", "x-cache", "age"], StringComparer.OrdinalIgnoreCase);
    private const int MaxPaths = 10_000;

    private readonly ICliCache _cache;
    private readonly CliResponseCacheOptions _o;
    private readonly string[] _vary;
    private readonly HashSet<string>? _known;
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, long>> _variants = new(StringComparer.Ordinal);

    public CliResponseCacheFilter(ICliCache cache, CliResponseCacheOptions options)
    {
        _cache = cache;
        _o = options;
        _vary = [.. options.Vary.Select(h => h.ToLowerInvariant()).Where(h => h != "accept-encoding")];
        _known = options.Query == null ? null : new HashSet<string>(options.Query, StringComparer.Ordinal);
    }

    private static string? Header(HttpRequest request, string name) => request.Headers.TryGetValue(name, out var v) && v.Count > 0 ? string.Join(',', v.ToArray()) : null;

    /// <summary>Whether this path may hold one more variant. A path nobody stored yet always has room; a known one holds at most <see cref="CliResponseCacheOptions.MaxVariants"/>.</summary>
    private bool Room(string path, string key)
    {
        if (_known != null) return true;
        if (!_variants.TryGetValue(path, out var keys)) return true;
        if (keys.ContainsKey(key)) return true;
        var now = Environment.TickCount64;
        if (keys.Count >= _o.MaxVariants)
            foreach (var (k, end) in keys)
                if (end <= now) keys.TryRemove(k, out _);
        return keys.Count < _o.MaxVariants;
    }

    /// <summary>Records a stored variant. The table of known paths is bounded: over <see cref="MaxPaths"/> the expired ones go, then the ones that end soonest (never a refusal of a new path).</summary>
    private void Remember(string path, string key)
    {
        if (_known != null) return;
        var end = Environment.TickCount64 + EffectiveTtl * 1000L;
        _variants.GetOrAdd(path, _ => new ConcurrentDictionary<string, long>(StringComparer.Ordinal))[key] = end;
        if (_variants.Count <= MaxPaths) return;
        lock (_variants)
        {
            if (_variants.Count <= MaxPaths) return;
            var now = Environment.TickCount64;
            foreach (var (p, keys) in _variants)
                if (keys.Values.DefaultIfEmpty(0).Max() <= now) _variants.TryRemove(p, out _);
            if (_variants.Count <= MaxPaths) return;
            foreach (var (p, _) in _variants.OrderBy(v => v.Value.Values.DefaultIfEmpty(0).Max()).Take(MaxPaths / 10)) _variants.TryRemove(p, out _);
        }
    }

    private static bool HasPrincipal(HttpContext context) => context.Items.ContainsKey(Qodalis.Cli.Security.CliPrincipal.ItemKey);

    private int EffectiveTtl => _o.TtlFor?.Invoke() ?? _o.Ttl;

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        var http = context.HttpContext;
        var request = http.Request;
        var principal = _o.HasPrincipal != null ? _o.HasPrincipal(http) : HasPrincipal(http);
        if (EffectiveTtl <= 0 || _o.Bypass?.Invoke(http) == true)
        {
            await next();
            return;
        }
        if (CliResponseCacheRules.Uncacheable(request.Method, h => request.Headers.ContainsKey(h), principal, _o.AfterGuard))
        {
            await next();
            return;
        }
        if (_known != null && request.Query.Keys.Any(k => !_known.Contains(k)))
        {
            await next();
            return;
        }
        var scope = _o.Scope?.Invoke(http);
        // Behind a guard a request without a token id is not cached
        if (_o.RequireScope && string.IsNullOrEmpty(scope))
        {
            await next();
            return;
        }
        var host = request.Host.Host;
        var path = request.Path.Value ?? "/";
        var key = CliResponseCacheRules.Key(host, path, request.QueryString.Value, name => Header(request, name), _vary, scope);

        CliStoredResponse? hit;
        try
        {
            hit = (await _cache.GetAsync<CliStoredResponse>(key, http.RequestAborted)) is { Found: true, Value: { } found } ? found : null;
        }
        catch (ArgumentException)
        {
            // a key over the length limit (a long query, a long header): answered uncached, never an error
            await next();
            return;
        }
        if (hit != null)
        {
            context.Result = new CachedResult(hit);
            return;
        }
        // A HEAD request never makes an entry (it is answered from GET's), and a path over its variants stores nothing
        if (!HttpMethods.IsGet(request.Method) || !Room(path, key))
        {
            await next();
            return;
        }
        // The tags are read now: later the router may have changed the request
        var tags = ResolveTags(context);
        await Capture(http, next, key, path, tags);
    }

    private List<string> ResolveTags(ResourceExecutingContext context)
    {
        var tags = new List<string>();
        foreach (var t in _o.Tags)
        {
            var tag = t;
            foreach (var (name, value) in context.RouteData.Values) tag = tag.Replace("{" + name + "}", Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture));
            tags.Add(tag);
        }
        if (_o.TagsFor != null) tags.AddRange(_o.TagsFor(context.HttpContext));
        return tags;
    }

    private async Task Capture(HttpContext http, ResourceExecutionDelegate next, string key, string path, List<string> tags)
    {
        var response = http.Response;
        var original = response.Body;
        var capture = new CapturingStream(original, _o.MaxEntryBytes);
        response.Headers["X-Cache"] = "MISS";
        response.Body = capture;
        try
        {
            await next();
        }
        finally
        {
            response.Body = original;
        }
        if (capture.PassedThrough) return;
        var body = capture.Held;
        var storable = (_o.ShouldStore?.Invoke(http) ?? true)
            && CliResponseCacheRules.NotStoredReason(response.StatusCode, response.Headers.ContainsKey("Set-Cookie"), response.Headers.CacheControl.ToString(), body.Length, _o.MaxEntryBytes) == null;
        // The handler's own ETag stays; one is computed only when it set none
        if (response.StatusCode == 200 && !response.Headers.ContainsKey("ETag")) response.Headers.ETag = CliHttpCache.Etag(body);
        if (storable)
        {
            var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, values) in response.Headers)
            {
                // Set for the request (CORS, the request id), not for the answer: replayed it would hand one caller's to every other
                if (NotReplayed.Contains(name) || name.StartsWith("access-control-", StringComparison.OrdinalIgnoreCase) || name is "X-Request-Id" or "X-Correlation-Id" or "traceparent" or "tracestate" or "Request-Id") continue;
                headers[name.ToLowerInvariant()] = values.ToArray()!;
            }
            var utf8 = IsUtf8(body);
            var stored = new CliStoredResponse
            {
                Status = response.StatusCode, Headers = headers, Body = utf8 ? Encoding.UTF8.GetString(body) : Convert.ToBase64String(body), Encoding = utf8 ? "utf8" : "base64",
                StoredAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            try
            {
                await _cache.SetAsync(key, stored, new CliCacheOptions { Ttl = EffectiveTtl, Tags = tags });
                Remember(path, key);
            }
            catch (ArgumentException)
            {
                // a tag over the length limit (or more than 16): the answer is sent, just not kept
            }
        }
        response.ContentLength = body.Length;
        if (body.Length > 0 && !HttpMethods.IsHead(http.Request.Method)) await original.WriteAsync(body, http.RequestAborted);
    }

    private static bool IsUtf8(byte[] body)
    {
        try
        {
            new UTF8Encoding(false, true).GetString(body);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Buffers up to the limit; a larger answer is flushed and passed through as it comes.</summary>
    private sealed class CapturingStream(Stream inner, int max) : Stream
    {
        private readonly MemoryStream _held = new();

        public bool PassedThrough { get; private set; }
        public byte[] Held => _held.ToArray();

        private void Pass()
        {
            if (PassedThrough) return;
            PassedThrough = true;
            _held.Position = 0;
            _held.CopyTo(inner);
            _held.SetLength(0);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (!PassedThrough && _held.Length + buffer.Length > max) Pass();
            if (PassedThrough) inner.Write(buffer);
            else _held.Write(buffer);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!PassedThrough && _held.Length + buffer.Length > max)
            {
                PassedThrough = true;
                _held.Position = 0;
                await _held.CopyToAsync(inner, cancellationToken);
                _held.SetLength(0);
            }
            if (PassedThrough) await inner.WriteAsync(buffer, cancellationToken);
            else _held.Write(buffer.Span);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            if (PassedThrough) await inner.FlushAsync(cancellationToken);
        }

        public override void Flush()
        {
            if (PassedThrough) inner.Flush();
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>A hit: the stored status, headers and body, with <c>X-Cache: HIT</c> and <c>Age</c>; 304 to a matching conditional request.</summary>
    private sealed class CachedResult(CliStoredResponse hit) : IActionResult
    {
        public async Task ExecuteResultAsync(ActionContext context)
        {
            var http = context.HttpContext;
            var response = http.Response;
            foreach (var (name, values) in hit.Headers) response.Headers[name] = new StringValues(values);
            response.Headers["X-Cache"] = "HIT";
            response.Headers["Age"] = Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - hit.StoredAt) / 1000).ToString(System.Globalization.CultureInfo.InvariantCulture);
            var etag = hit.Headers.TryGetValue("etag", out var tags) ? tags.FirstOrDefault() : null;
            if (!string.IsNullOrEmpty(etag) && http.Request.IsNotModified(new CliValidators(etag)))
            {
                response.StatusCode = StatusCodes.Status304NotModified;
                response.Headers.Remove("Content-Type");
                return;
            }
            response.StatusCode = hit.Status;
            var body = hit.Encoding == "base64" ? Convert.FromBase64String(hit.Body) : Encoding.UTF8.GetBytes(hit.Body);
            response.ContentLength = body.Length;
            if (!HttpMethods.IsHead(http.Request.Method)) await response.Body.WriteAsync(body, http.RequestAborted);
        }
    }
}
