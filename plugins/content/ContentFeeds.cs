using System.Globalization;
using System.Xml.Linq;

namespace Qodalis.Server.Plugin.Content;

/// <summary>The RSS 2.0 feed, the Atom 1.0 feed and the sitemap of the published articles.</summary>
public static class ContentFeeds
{
    private static readonly XNamespace AtomNs = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";

    /// <summary>Text without the characters XML 1.0 does not allow.</summary>
    private static string Clean(string value) => ContentImporter.StripInvalidXml(value);

    private static string Render(XElement root) => "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + root.ToString(SaveOptions.DisableFormatting);

    private static string Rfc822(DateTimeOffset date) => date.UtcDateTime.ToString("ddd, dd MMM yyyy HH:mm:ss 'GMT'", CultureInfo.InvariantCulture);

    private static string Iso(DateTimeOffset date) => date.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>RSS 2.0, the newest first; each item links to <paramref name="url"/> of its slug.</summary>
    public static string Rss(string title, string description, string link, string selfUrl, IReadOnlyList<ContentArticle> articles, Func<string, string> url, IReadOnlyDictionary<string, string> categoryNames)
    {
        var channel = new XElement("channel", new XElement("title", Clean(title)), new XElement("link", link));
        if (!string.IsNullOrWhiteSpace(description)) channel.Add(new XElement("description", Clean(description)));
        channel.Add(new XElement(AtomNs + "link", new XAttribute("href", selfUrl), new XAttribute("rel", "self"), new XAttribute("type", "application/rss+xml")));
        if (articles.Count > 0) channel.Add(new XElement("lastBuildDate", Rfc822(articles.Max(a => a.PublishedAt ?? a.UpdatedAt))));
        foreach (var a in articles)
        {
            var item = new XElement("item", new XElement("title", Clean(a.Title)), new XElement("link", url(a.Slug)),
                new XElement("guid", new XAttribute("isPermaLink", "true"), url(a.Slug)));
            if (!string.IsNullOrEmpty(a.Excerpt)) item.Add(new XElement("description", Clean(a.Excerpt)));
            if (a.PublishedAt is { } published) item.Add(new XElement("pubDate", Rfc822(published)));
            foreach (var tag in a.Tags.Concat(a.Categories.Select(id => categoryNames.GetValueOrDefault(id)).OfType<string>())) item.Add(new XElement("category", Clean(tag)));
            channel.Add(item);
        }
        return Render(new XElement("rss", new XAttribute("version", "2.0"), new XAttribute(XNamespace.Xmlns + "atom", AtomNs.NamespaceName), channel));
    }

    /// <summary>Atom 1.0, the newest first.</summary>
    public static string Atom(string title, string link, string selfUrl, IReadOnlyList<ContentArticle> articles, Func<string, string> url, IReadOnlyDictionary<string, string> categoryNames)
    {
        var feed = new XElement(AtomNs + "feed",
            new XElement(AtomNs + "title", Clean(title)), new XElement(AtomNs + "id", link),
            new XElement(AtomNs + "link", new XAttribute("rel", "self"), new XAttribute("href", selfUrl)),
            new XElement(AtomNs + "link", new XAttribute("rel", "alternate"), new XAttribute("href", link)),
            new XElement(AtomNs + "updated", Iso(articles.Count > 0 ? articles.Max(a => a.UpdatedAt) : DateTimeOffset.UnixEpoch)));
        foreach (var a in articles)
        {
            var entry = new XElement(AtomNs + "entry", new XElement(AtomNs + "title", Clean(a.Title)), new XElement(AtomNs + "id", url(a.Slug)),
                new XElement(AtomNs + "link", new XAttribute("rel", "alternate"), new XAttribute("href", url(a.Slug))),
                new XElement(AtomNs + "updated", Iso(a.UpdatedAt)));
            if (a.PublishedAt is { } published) entry.Add(new XElement(AtomNs + "published", Iso(published)));
            if (!string.IsNullOrEmpty(a.Excerpt)) entry.Add(new XElement(AtomNs + "summary", Clean(a.Excerpt)));
            foreach (var author in a.Authors) entry.Add(new XElement(AtomNs + "author", new XElement(AtomNs + "name", Clean(author))));
            foreach (var tag in a.Tags.Concat(a.Categories.Select(id => categoryNames.GetValueOrDefault(id)).OfType<string>())) entry.Add(new XElement(AtomNs + "category", new XAttribute("term", Clean(tag))));
            feed.Add(entry);
        }
        return Render(feed);
    }

    /// <summary>A sitemap: <c>loc</c> and <c>lastmod</c> of each article.</summary>
    public static string Sitemap(IReadOnlyList<ContentArticle> articles, Func<string, string> url) =>
        Render(new XElement(SitemapNs + "urlset", articles.Select(a =>
            new XElement(SitemapNs + "url", new XElement(SitemapNs + "loc", url(a.Slug)), new XElement(SitemapNs + "lastmod", Iso(a.UpdatedAt))))));
}
