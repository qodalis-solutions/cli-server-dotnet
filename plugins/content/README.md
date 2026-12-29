# Qodalis.Server.Plugin.Content

Articles and links for a site served by the CLI server: a Console page to write and moderate, a public read API, comments with moderation, RSS/Atom feeds, a sitemap and a feed importer.

```csharp
qd.AddContent(c => c.PublicBaseUrl("https://example.com/blog"));
```

- **Content**: articles (markdown body) and links (imported or hand-made), slugs with old-slug redirects, scheduling, revisions (`KeepRevisions`, default 50), categories, tags and taxonomies.
- **Importer**: RSS 2.0 and Atom 1.0 sources (`c.AddSource(id, name, feedUrl, ...)` or the API), run as jobs (`content-import:<id>`) when the jobs plugin is mounted, else by a timer; `content-publish-scheduled` publishes due articles. A source can exclude links (`excludeUrlPatterns`), skip old items (`maxAgeDays`), carry display fields (`shortName`, `color`, `website`) and a `group` of language variants; `c.OnImport(...)` changes terms/categories or skips an item; `c.Background = false` leaves the jobs to another process on the same store.
- **Comments**: guests (opt-in), moderation, word filter, link limit, honeypot, rate limit, reports, edit window; pending comments notify moderators.
- **Author pictures**: a comment stores the author's id and name, not a picture. The host resolves it when comments are listed: `o.AuthorAvatars(async (userIds, ct) => new Dictionary<string, string?> { ["u1"] = "https://.../a.png" })` (id to URL, absolute or relative to the API host; null or missing: none). The hook runs once per list (the public comments of an article, the admin comment list) with the page's distinct author ids, never per comment and not when the page has no author ids. The public and admin comment answers (also the one comment a post or edit answers) carry `authorAvatarUrl`: the URL, or null for guests, without a hook, or when the hook has no answer. A throwing hook is logged and the comments are answered without pictures (unlike the commenter hook: pictures are decoration).
- **APIs**: admin `/api/v1/qd/content` (permissions `content:read|write|publish|sources|admin`, `comments:moderate`), public `/api/qd/content/public` (anonymous even on a protected server, ETag and `Cache-Control`), feeds `feed.xml`, `atom.xml`, `sitemap.xml`.
- **Terminal and MCP**: `content articles|sources|comments|stats`; tools `content_articles_list`, `content_article_get`, `content_comments_queue`, `content_articles_update_status`, `content_comments_moderate`, `content_sources_fetch`.
- **Storage**: in memory by default; `Qodalis.Server.Plugin.Content.EfCore` for a database.
