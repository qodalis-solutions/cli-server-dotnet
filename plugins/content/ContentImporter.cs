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
    private const long MaxFeedBytes = 10 * 1024 * 1024;
    private static readonly string UserAgent = "QodalisCLI-Content/" + (typeof(ContentImporter).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "1.0");

    private readonly ContentService _service;
    private readonly Lazy<HttpClient> _http;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public ContentImporter(ContentService service)
    {
        _service = service;
        _http = new Lazy<HttpClient>(() =>
        {
            var handler = service.Options.FeedHandler?.Invoke() ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, MaxAutomaticRedirections = 5 };
            var client = new HttpClient(handler, disposeHandler: true) { Timeout = service.Options.FetchTimeout };
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            client.DefaultRequestHeaders.Accept.ParseAdd("application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.8, */*;q=0.5");
            return client;
        });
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
            var xml = await DownloadAsync(uri, ct);
            var items = Parse(xml);
            fetched = items.Count;
            var store = _service.Store;
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsHttp(item.Link) || await store.GetArticleBySourceUrlAsync(item.Link!, ct) != null)
                {
                    skipped++;
                    continue;
                }
                var cover = source.AllowImages && IsHttp(item.ImageUrl) ? item.ImageUrl : null;
                await _service.AddImportedAsync(source, item.Title, item.Link!, Summarize(item.Summary, source.SummaryLength), cover, item.Date ?? _service.Now, ct);
                added++;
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

    private async Task<string> DownloadAsync(Uri uri, CancellationToken ct)
    {
        using var response = await _http.Value.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"the feed answered {(int)response.StatusCode}");
        if (response.Content.Headers.ContentLength > MaxFeedBytes) throw new InvalidOperationException("the feed is larger than 10 MB");
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > MaxFeedBytes) throw new InvalidOperationException("the feed is larger than 10 MB");
        }
        buffer.Position = 0;
        using var reader = new StreamReader(buffer, System.Text.Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }

    private static bool IsHttp(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    // ---------------------------------------------------------------- parsing

    /// <summary>The items of an RSS 2.0 or Atom 1.0 document.</summary>
    /// <exception cref="InvalidOperationException">The text is not an RSS or Atom feed.</exception>
    public static IReadOnlyList<ContentFeedItem> Parse(string xml)
    {
        XDocument document;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml.TrimStart('﻿', ' ', '\r', '\n', '\t')),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersFromEntities = 0 });
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            throw new InvalidOperationException("the feed is not valid XML");
        }
        var root = document.Root?.Name.LocalName;
        if (root is not ("rss" or "feed" or "RDF")) throw new InvalidOperationException("the document is not an RSS or Atom feed");
        return [.. document.Descendants().Where(e => e.Name.LocalName is "item" or "entry").Select(ReadItem)];
    }

    private static string? Text(XElement item, string name) =>
        item.Elements().FirstOrDefault(e => e.Name.LocalName == name && !string.IsNullOrWhiteSpace(e.Value))?.Value.Trim();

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
