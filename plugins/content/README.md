# Qodalis.Cli.Plugin.Content

Articles and links for a site served by the CLI server: a Console page to write and moderate, a public read API, comments with moderation, RSS/Atom feeds, a sitemap and a feed importer.

```csharp
cli.AddContent(c => c.PublicBaseUrl("https://example.com/blog"));
```

- **Content**: articles (markdown body) and links (imported or hand-made), slugs with old-slug redirects, scheduling, revisions (`KeepRevisions`, default 50), categories, tags and taxonomies.
- **Importer**: RSS 2.0 and Atom 1.0 sources (`c.AddSource(id, name, feedUrl, ...)` or the API), run as jobs (`content-import:<id>`) when the jobs plugin is mounted, else by a timer; `content-publish-scheduled` publishes due articles. A source can exclude links (`excludeUrlPatterns`), skip old items (`maxAgeDays`), carry display fields (`shortName`, `color`, `website`) and a `group` of language variants; `c.OnImport(...)` changes terms/categories or skips an item; `c.Background = false` leaves the jobs to another process on the same store.
- **Comments**: guests (opt-in), moderation, word filter, link limit, honeypot, rate limit, reports, edit window; pending comments notify moderators.
- **APIs**: admin `/api/v1/qcli/content` (permissions `content:read|write|publish|sources|admin`, `comments:moderate`), public `/api/qcli/content/public` (anonymous even on a protected server, ETag and `Cache-Control`), feeds `feed.xml`, `atom.xml`, `sitemap.xml`.
- **Terminal and MCP**: `content articles|sources|comments|stats`; tools `content_articles_list`, `content_article_get`, `content_comments_queue`, `content_articles_update_status`, `content_comments_moderate`, `content_sources_fetch`.
- **Storage**: in memory by default; `Qodalis.Cli.Plugin.Content.EfCore` for a database.
