using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Qodalis.Cli.Plugin.Content;

/// <summary>One item of a feed, as read from RSS 2.0 or Atom 1.0.</summary>
public sealed record ContentFeedItem(string? Title, string? Link, string? Summary, DateTimeOffset? Date, string? ImageUrl);

/// <summary>
/// Reads RSS 2.0 and Atom 1.0 feeds into <c>link</c> articles: a new item (its link is not the <c>SourceUrl</c> of any article,
/// whatever the status, which makes <c>hidden</c> articles tombstones) becomes a link article of the source's language, terms and
/// categories. The fetch has a 20 s timeout and a <c>QodalisCLI-Content/&lt;version&gt;</c> user agent, and only http(s) URLs.
/// </summary>
public sealed partial class ContentImporter : IDisposable
{
    static ContentImporter()
    {
        // feeds in windows-1251, iso-8859-x, shift_jis, ...: the XML declaration names them, the code pages must be available to read them
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
    }

    private const long MaxFeedBytes = 8 * 1024 * 1024;
    private const int MaxRedirects = 5;
    private static readonly string UserAgent = "QodalisCLI-Content/" + (typeof(ContentImporter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "1.0");

    private readonly ContentService _service;
    private readonly Lazy<HttpClient> _http;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public ContentImporter(ContentService service)
    {
        _service = service;
        _http = new Lazy<HttpClient>(() =>
        {
            var handler = service.Options.FeedHandler?.Invoke() ?? DefaultHandler(service.Options);
            // the whole download is bounded by FetchTimeout in DownloadAsync (headers and body); the client itself never times out
            var client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.8, */*;q=0.5");
            return client;
        });
    }

    /// <summary>
    /// The default handler: no automatic redirects (each hop is checked here), and a connect callback that connects to an address
    /// that passed the check, so a host that resolves differently the second time (DNS rebinding) cannot reach the private network.
    /// </summary>
    private static SocketsHttpHandler DefaultHandler(ContentOptions options)
    {
        var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false, UseProxy = false };
        if (!options.AllowPrivateFeedHosts)
        {
            handler.ConnectCallback = async (context, ct) =>
            {
                var addresses = await ResolveAsync(options, context.DnsEndPoint.Host, ct);
                var address = addresses.FirstOrDefault(IsPublicAddress) ?? throw new InvalidOperationException(HostRefused);
                var socket = new System.Net.Sockets.Socket(address.AddressFamily, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                    return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            };
        }
        return handler;
    }

    private const string HostRefused = "the feed host is not allowed";

    private static async Task<IPAddress[]> ResolveAsync(ContentOptions options, string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host.Trim('[', ']'), out var literal)) return [literal];
        return options.HostResolver != null ? await options.HostResolver(host, ct) : await Dns.GetHostAddressesAsync(host, ct);
    }

    /// <summary>
    /// Whether an address is routable on the public internet: not loopback, private (10/8, 172.16/12, 192.168/16), link-local
    /// (169.254/16, fe80::/10), carrier-grade NAT (100.64/10), unique local (fc00::/7), multicast or unspecified; an IPv4-mapped IPv6
    /// address is judged as its IPv4 address.
    /// </summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            // IPv6 forms that carry an IPv4 address are judged by it; ranges that are never public are refused
            var v6 = address.GetAddressBytes();
            static bool Prefix(byte[] bytes, params byte[] prefix) => bytes.Take(prefix.Length).SequenceEqual(prefix);
            if (Prefix(v6, 0x20, 0x01, 0x0d, 0xb8) || Prefix(v6, 0x01, 0x00, 0, 0, 0, 0, 0, 0)) return false; // documentation 2001:db8::/32, discard 100::/64
            if (Prefix(v6, 0x00, 0x64, 0xff, 0x9b, 0, 0, 0, 0, 0, 0, 0, 0)) return IsPublicAddress(new IPAddress(v6[12..])); // NAT64 64:ff9b::/96
            if (Prefix(v6, 0x00, 0x64, 0xff, 0x9b, 0x00, 0x01)) return IsPublicAddress(new IPAddress(v6[12..])); // local-use NAT64 64:ff9b:1::/48
            if (Prefix(v6, 0x20, 0x02)) return IsPublicAddress(new IPAddress(v6[2..6])); // 6to4 2002::/16
            if (Prefix(v6, 0x20, 0x01, 0x00, 0x00)) return IsPublicAddress(new IPAddress(v6[12..].Select(x => (byte)~x).ToArray())); // Teredo 2001::/32: the client address is inverted
            if (v6.Take(12).All(x => x == 0) && !address.Equals(IPAddress.IPv6Loopback) && !address.Equals(IPAddress.IPv6Any)) return IsPublicAddress(new IPAddress(v6[12..])); // IPv4-compatible ::a.b.c.d
            if (v6.Take(8).All(x => x == 0) && v6[8] == 0xff && v6[9] == 0xff && v6[10] == 0 && v6[11] == 0) return IsPublicAddress(new IPAddress(v6[12..])); // ::ffff:0:a.b.c.d
        }
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.None)) return false;
        var b = address.GetAddressBytes();
        if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return !(b[0] == 0 || b[0] == 10 || b[0] >= 224
                || (b[0] == 100 && b[1] is >= 64 and <= 127)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] is >= 16 and <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 192 && b[1] == 0 && b[2] == 0)
                || (b[0] == 198 && b[1] is 18 or 19));
        }
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.IsIPv6UniqueLocal) return false;
        return true;
    }

    private async Task CheckHostAsync(Uri uri, CancellationToken ct)
    {
        if (_service.Options.AllowPrivateFeedHosts) return;
        IPAddress[] addresses;
        try
        {
            addresses = await ResolveAsync(_service.Options, uri.Host, ct);
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException)
        {
            throw new InvalidOperationException("the feed host could not be resolved");
        }
        if (addresses.Length == 0 || addresses.Any(a => !IsPublicAddress(a))) throw new InvalidOperationException(HostRefused);
    }

    public void Dispose()
    {
        if (_http.IsValueCreated) _http.Value.Dispose();
    }

    /// <summary>Fetches the source's feed and adds its new items; records <c>LastFetchedAt</c> and <c>LastError</c>.</summary>
    public async Task<FetchResultDto> ImportAsync(ContentSource source, CancellationToken ct = default)
    {
        var gate = _locks.GetOrAdd(source.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        int fetched = 0, added = 0, skipped = 0;
        string? error = null;
        try
        {
            if (!Uri.TryCreate(source.FeedUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                throw new InvalidOperationException("the feed URL must be http or https");
            var items = await DownloadAsync(uri, ct);
            fetched = items.Count;
            var store = _service.Store;
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                // one bad item never fails the run: an over-long link is skipped, an over-long image dropped, a title cut
                var link = ContentService.NoNul(item.Link);
                if (!IsHttp(link) || link!.Length > ContentService.MaxUrl)
                {
                    skipped++;
                    continue;
                }
                try
                {
                    if (await store.GetArticleBySourceUrlAsync(link, ct) != null)
                    {
                        skipped++;
                        continue;
                    }
                    var image = ContentService.NoNul(item.ImageUrl);
                    var cover = source.AllowImages && IsHttp(image) && image!.Length <= ContentService.MaxUrl ? image : null;
                    await _service.AddImportedAsync(source, item.Title, link, Summarize(item.Summary, source.SummaryLength), cover, item.Date ?? _service.Now, ct);
                    added++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    skipped++; // a race on the same link or a value the store refuses: the item is left out
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = ex is TaskCanceledException ? $"the feed did not answer in {_service.Options.FetchTimeout.TotalSeconds:0} s" : ex.Message;
        }
        finally
        {
            gate.Release();
        }
        // the source may have changed meanwhile: only the two fields of the run are written to the fresh copy
        if (await _service.Store.GetSourceAsync(source.Id, CancellationToken.None) is { } fresh)
        {
            fresh.LastFetchedAt = _service.Now;
            fresh.LastError = error;
            await _service.Store.SaveSourceAsync(fresh, CancellationToken.None);
        }
        return new FetchResultDto(fetched, added, skipped, error);
    }

    private async Task<IReadOnlyList<ContentFeedItem>> DownloadAsync(Uri uri, CancellationToken callerToken)
    {
        // one deadline for every hop, the headers and the body: a server that sends a byte a minute cannot hold the run
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        deadline.CancelAfter(_service.Options.FetchTimeout);
        var ct = deadline.Token;
        try
        {
            return await DownloadCoreAsync(uri, ct);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            throw new TaskCanceledException();
        }
    }

    private async Task<IReadOnlyList<ContentFeedItem>> DownloadCoreAsync(Uri uri, CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            if (uri.Scheme is not ("http" or "https")) throw new InvalidOperationException("the feed URL must be http or https");
            await CheckHostAsync(uri, ct);
            using var response = await _http.Value.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                if (hop >= MaxRedirects) throw new InvalidOperationException("the feed redirects too many times");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                continue;
            }
            var kind = $"HTTP {(int)response.StatusCode}, content-type {response.Content.Headers.ContentType?.MediaType ?? "none"}";
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"not a valid RSS/Atom feed ({kind})");
            if (response.Content.Headers.ContentLength > MaxFeedBytes) throw new InvalidOperationException("the feed is larger than 8 MB");
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var buffer = new MemoryStream();
            var chunk = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(chunk, ct)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxFeedBytes) throw new InvalidOperationException("the feed is larger than 8 MB");
            }
            buffer.Position = 0;
            try
            {
                return Parse(buffer);
            }
            catch (InvalidOperationException)
            {
                throw new InvalidOperationException($"not a valid RSS/Atom feed ({kind})");
            }
        }
    }

    private static bool IsHttp(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    // ---------------------------------------------------------------- parsing

    /// <summary>The items of an RSS 2.0 or Atom 1.0 document.</summary>
    /// <exception cref="InvalidOperationException">The text is not an RSS or Atom feed.</exception>
    public static IReadOnlyList<ContentFeedItem> Parse(string xml) =>
        Read(XmlReader.Create(new StringReader(xml.TrimStart('﻿', ' ', '\r', '\n', '\t')), ReaderSettings));

    /// <summary>The items of a feed read from bytes: the XML declaration's encoding (or the BOM) decides how they are decoded.</summary>
    public static IReadOnlyList<ContentFeedItem> Parse(Stream xml) => Read(XmlReader.Create(xml, ReaderSettings));

    // A DOCTYPE is ignored (never processed, nothing is fetched or expanded); characters XML does not allow are let through and stripped from the text
    private static XmlReaderSettings ReaderSettings => new() { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersFromEntities = 0, CheckCharacters = false };

    private static IReadOnlyList<ContentFeedItem> Read(XmlReader reader)
    {
        XDocument document;
        try
        {
            using (reader) document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            throw new InvalidOperationException("the feed is not valid XML");
        }
        var root = document.Root?.Name.LocalName;
        if (root is not ("rss" or "feed" or "RDF")) throw new InvalidOperationException("the document is not an RSS or Atom feed");
        return [.. document.Descendants().Where(e => e.Name.LocalName is "item" or "entry").Select(ReadItem)];
    }

    [GeneratedRegex("[\\u0000-\\u0008\\u000B\\u000C\\u000E-\\u001F\\uFFFE\\uFFFF]", RegexOptions.CultureInvariant)]
    private static partial Regex InvalidXmlChars();

    /// <summary>Text without the characters XML 1.0 does not allow (feeds in the wild carry them; they break our own XML output).</summary>
    internal static string StripInvalidXml(string value) => InvalidXmlChars().Replace(value, "");

    private static string? Text(XElement item, string name) =>
        item.Elements().FirstOrDefault(e => e.Name.LocalName == name && !string.IsNullOrWhiteSpace(e.Value))?.Value.Trim() is { } text ? StripInvalidXml(text) : null;

    private static ContentFeedItem ReadItem(XElement item)
    {
        var atom = item.Name.LocalName == "entry";
        string? link = null;
        string? image = null;
        foreach (var l in item.Elements().Where(e => e.Name.LocalName == "link"))
        {
            var href = (string?)l.Attribute("href");
            var rel = (string?)l.Attribute("rel");
            var type = (string?)l.Attribute("type") ?? "";
            if (href != null && rel == "enclosure" && type.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) image ??= href;
            else if (href != null && (rel is null or "alternate")) link ??= href.Trim();
            else if (!atom && href == null && !string.IsNullOrWhiteSpace(l.Value)) link ??= l.Value.Trim();
        }
        link ??= atom ? null : Text(item, "guid") is { } guid && IsHttp(guid) ? guid : null;
        foreach (var e in item.Elements())
        {
            var name = e.Name.LocalName;
            var url = (string?)e.Attribute("url");
            var type = (string?)e.Attribute("type") ?? "";
            var medium = (string?)e.Attribute("medium") ?? "";
            if (url == null) continue;
            if (name == "enclosure" && (type.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || LooksLikeImage(url))) image ??= url;
            else if (name == "content" && (medium == "image" || type.StartsWith("image/", StringComparison.OrdinalIgnoreCase))) image ??= url;
            else if (name == "thumbnail") image ??= url;
        }
        var summary = Text(item, "summary") ?? Text(item, "description") ?? Text(item, "encoded") ?? Text(item, "content");
        var date = Text(item, "pubDate") ?? Text(item, "published") ?? Text(item, "date") ?? Text(item, "updated");
        return new ContentFeedItem(Text(item, "title"), link, summary, ParseDate(date), image?.Trim());
    }

    private static bool LooksLikeImage(string url) =>
        Regex.IsMatch(url.Split('?')[0], @"\.(jpe?g|png|gif|webp|avif)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UT"] = "+00:00", ["UTC"] = "+00:00", ["GMT"] = "+00:00", ["Z"] = "+00:00", ["EST"] = "-05:00", ["EDT"] = "-04:00", ["CST"] = "-06:00", ["CDT"] = "-05:00",
        ["MST"] = "-07:00", ["MDT"] = "-06:00", ["PST"] = "-08:00", ["PDT"] = "-07:00",
    };

    [GeneratedRegex(@"^[A-Za-z]{3,9},\s*", RegexOptions.CultureInvariant)]
    private static partial Regex Weekday();

    [GeneratedRegex(@"(?<=\d\s)([+-]\d{2})(\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex NumericOffset();

    /// <summary>An RFC 822 (RSS) or ISO 8601 (Atom) date; null when it is neither.</summary>
    internal static DateTimeOffset? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        // the weekday is dropped: feeds often get it wrong, and .NET refuses a date whose weekday does not match
        var value = Weekday().Replace(text.Trim(), "");
        var space = value.LastIndexOf(' ');
        if (space > 0 && Zones.TryGetValue(value[(space + 1)..], out var offset)) value = value[..space] + " " + offset;
        // RFC 822 writes the offset without a colon (+0200), which .NET does not read
        value = NumericOffset().Replace(value, "$1:$2");
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date.ToUniversalTime() : null;
    }

    // ---------------------------------------------------------------- text

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex Scripts();

    [GeneratedRegex(@"<[^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    /// <summary>The text of an HTML fragment: no tags, entities decoded, whitespace collapsed.</summary>
    internal static string StripHtml(string? html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var text = Tags().Replace(Scripts().Replace(html, " "), " ");
        return Whitespace().Replace(WebUtility.HtmlDecode(text), " ").Trim();
    }

    /// <summary>The item's text cut to <paramref name="length"/> characters at a word boundary, with <c>…</c> when it was cut.</summary>
    internal static string Summarize(string? html, int length)
    {
        var text = StripHtml(html);
        if (text.Length <= length) return text;
        var cut = text[..length];
        if (!char.IsWhiteSpace(text[length]))
        {
            var space = cut.LastIndexOf(' ');
            if (space > 0) cut = cut[..space];
        }
        return cut.TrimEnd() + "…";
    }
}
