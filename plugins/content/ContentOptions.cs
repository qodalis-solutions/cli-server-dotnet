namespace Qodalis.Cli.Plugin.Content;

/// <summary>The options of the content plugin (<c>cli.AddContent(c =&gt; c.PublicBaseUrl(...).AddSource(...))</c>).</summary>
public sealed class ContentOptions
{
    /// <summary>
    /// Where the host's site serves an article: feeds and the sitemap link to <c>&lt;PublicBaseUrl&gt;/&lt;slug&gt;</c>
    /// (e.g. <c>https://ratebell.app/blog</c>). Empty: the public API's own article URL.
    /// </summary>
    public string? PublicBaseUrlValue { get; set; }

    /// <summary>The title of the RSS and Atom feeds (default <c>Articles</c>).</summary>
    public string FeedTitle { get; set; } = "Articles";

    /// <summary>The description of the RSS feed (default: the feed title).</summary>
    public string? FeedDescription { get; set; }

    /// <summary>
    /// The public URL of the API (<c>https://api.example.com</c>, behind a proxy for example): the feeds' <c>self</c> links are
    /// <c>&lt;it&gt;/api/qcli/content/public/feed.xml</c>. Empty: taken from the request.
    /// </summary>
    public string? PublicApiBaseUrl { get; set; }

    /// <summary><c>Cache-Control: public, max-age=</c> of the public API (default 60).</summary>
    public int MaxAgeSeconds { get; set; } = 60;

    /// <summary>The importer sources of the host's code, upserted at startup (code wins for the fields it sets).</summary>
    public List<ContentSource> Sources { get; } = [];

    /// <summary>Opens the feed fetch (default: an <see cref="HttpClient"/>; tests fake it).</summary>
    public Func<HttpMessageHandler>? FeedHandler { get; set; }

    /// <summary>
    /// Allows feed URLs on loopback, private, link-local and similar addresses (default <c>false</c>: the importer refuses them, also after a
    /// redirect). For tests and a feed on the host's own network.
    /// </summary>
    public bool AllowPrivateFeedHosts { get; set; }

    /// <summary>Resolves a feed host to addresses (default: DNS); tests fake it.</summary>
    public Func<string, CancellationToken, Task<System.Net.IPAddress[]>>? HostResolver { get; set; }

    /// <summary>Fetch timeout of a feed (default 20 s).</summary>
    public TimeSpan FetchTimeout { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>Revisions kept per article (default 50).</summary>
    public int KeepRevisions { get; set; } = 50;

    /// <summary>The scheduled-publish job's period (default one minute).</summary>
    public TimeSpan PublishPollInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Runs the content plugin's background work (the <c>content-publish-scheduled</c> and <c>content-import:*</c> jobs, or the timer without the
    /// jobs plugin) in this process (default <c>true</c>). With <c>false</c> another process with the same store runs them; "fetch now" still works here.
    /// </summary>
    public bool Background { get; set; } = true;

    /// <summary>The import hook: runs for every new item before it is saved.</summary>
    public Func<ContentImportContext, CancellationToken, ValueTask>? OnImportHook { get; set; }

    /// <summary>Registers the import hook (one; a later call replaces it): change <c>Terms</c> or <c>Categories</c> of the context, or set <c>Skip</c>.</summary>
    public ContentOptions OnImport(Func<ContentImportContext, CancellationToken, ValueTask> hook)
    {
        OnImportHook = hook ?? throw new ArgumentNullException(nameof(hook));
        return this;
    }

    /// <summary>Sets <see cref="Background"/>.</summary>
    public ContentOptions RunBackground(bool enabled)
    {
        Background = enabled;
        return this;
    }

    /// <summary>Sets <see cref="PublicBaseUrlValue"/>.</summary>
    public ContentOptions PublicBaseUrl(string url)
    {
        PublicBaseUrlValue = url;
        return this;
    }

    /// <summary>Adds a feed source (an id of letters, digits, <c>-</c> and <c>_</c>, and a feed URL are required).</summary>
    public ContentOptions AddSource(ContentSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        Sources.Add(source);
        return this;
    }

    /// <summary>Adds a feed source.</summary>
    public ContentOptions AddSource(string id, string name, string feedUrl, Action<ContentSource>? configure = null)
    {
        var source = new ContentSource { Id = id, Name = name, FeedUrl = feedUrl };
        configure?.Invoke(source);
        return AddSource(source);
    }
}
