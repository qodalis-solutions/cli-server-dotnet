using Microsoft.AspNetCore.Http;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Content;

/// <summary>A site user who comments, as the host's commenter hook identifies them.</summary>
public sealed record ContentCommenter(string UserId, string Name);

/// <summary>Who calls a public comment route: a commenter from the hook, or the CLI principal (without the hook).</summary>
public sealed record ContentCaller(string UserId, string UserName, QdPrincipal? Principal = null)
{
    public static ContentCaller? Of(QdPrincipal? principal) => principal == null ? null : new(principal.UserId, principal.UserName, principal);
}

/// <summary>The options of the content plugin (<c>qd.AddContent(c =&gt; c.PublicBaseUrl(...).AddSource(...))</c>).</summary>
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
    /// <c>&lt;it&gt;/api/qd/content/public/feed.xml</c>. Empty: taken from the request.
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

    /// <summary>
    /// Runs each enabled source's import once shortly after start (default <c>false</c>) instead of waiting a full interval: the import jobs are
    /// registered with run-on-start, the timer loop (without the jobs plugin) runs at once. Only in the process with <see cref="Background"/>.
    /// </summary>
    public bool ImportOnStart { get; set; }

    /// <summary>Sets <see cref="ImportOnStart"/>.</summary>
    public ContentOptions RunImportOnStart(bool enabled = true)
    {
        ImportOnStart = enabled;
        return this;
    }

    /// <summary>The import hook: runs for every new item before it is saved.</summary>
    public Func<ContentImportContext, CancellationToken, ValueTask>? OnImportHook { get; set; }

    /// <summary>Registers the import hook (one; a later call replaces it): change <c>Terms</c> or <c>Categories</c> of the context, or set <c>Skip</c>.</summary>
    public ContentOptions OnImport(Func<ContentImportContext, CancellationToken, ValueTask> hook)
    {
        OnImportHook = hook ?? throw new ArgumentNullException(nameof(hook));
        return this;
    }

    /// <summary>The commenter hook: who is calling the public comment routes (null: signed out). Set: the CLI principal is not consulted there.</summary>
    public Func<HttpContext, CancellationToken, ValueTask<ContentCommenter?>>? CommenterHook { get; set; }

    /// <summary>
    /// Registers the commenter hook (one; a later call replaces it). The public comment routes (list, post, edit, delete, report) then identify the
    /// caller only through it: <c>UserId</c> is the author id, <c>Name</c> the public author name (cut to 80 characters). Null means signed out.
    /// </summary>
    public ContentOptions Commenter(Func<HttpContext, CancellationToken, ValueTask<ContentCommenter?>> hook)
    {
        CommenterHook = hook ?? throw new ArgumentNullException(nameof(hook));
        return this;
    }

    /// <summary>The author avatars hook: author user ids of one page of comments to avatar URLs (null or missing: none).</summary>
    public Func<IReadOnlyCollection<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string?>>>? AuthorAvatarsHook { get; set; }

    /// <summary>
    /// Registers the author avatars hook (one; a later call replaces it): given the distinct author user ids of one page of comments, it answers
    /// id to avatar URL (absolute, or relative to the API host; null or missing: none). Called once per list (the public comments of an article,
    /// the admin comment list), never per comment and not when the page has no author ids. Pictures are decoration: a throwing hook is logged and
    /// the comments are answered without pictures (<c>authorAvatarUrl</c> null).
    /// </summary>
    public ContentOptions AuthorAvatars(Func<IReadOnlyCollection<string>, CancellationToken, ValueTask<IReadOnlyDictionary<string, string?>>> hook)
    {
        AuthorAvatarsHook = hook ?? throw new ArgumentNullException(nameof(hook));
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
