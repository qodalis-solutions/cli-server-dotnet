# Qodalis.Server.Plugin.Site

A site builder for the Qodalis server: several sites, each a tree of pages made of blocks, with drafts and publishing, revisions, site versions with rollback, automatic redirects, menus, forms, uploads, a sitemap and a `robots.txt`, a zip export, and the published sites themselves, served by the server at its root by host name or path. Managed from the Console (a Site page, the module `@qodalis/console-module-site`), the terminal (`site`), MCP and the admin API. The contract shared with the Node and Python servers is `web-cli/docs/superpowers/specs/2026-12-30-site-builder-design.md`.

**The .NET server does not render sites.** The block engine (`@qodalis/site-engine`) is a JavaScript library, so pages are built by the client: the Console builds in the browser, or `site-engine publish` builds in CI, and either uploads the files to `POST /sites/{id}/versions`. Everything else (editing, validation, versions, redirects, serving, forms, uploads) runs here. `GET /info` answers `render: "client"`.

```csharp
qd.AddFileSystem();                                // the media of a site are files of Files: the site plugin requires it
qd.AddSite(o => { o.CacheSeconds = 60; });
```

For a database add `Qodalis.Server.Plugin.Site.EfCore` (`qd.AddSiteEfCore(o => o.UseSqlite("Data Source=site.db"))`, its own context or `ApplyQdSite()` in yours; migration source `qd-site`); without it the sites stay in memory. With the jobs plugin the job `site-purge-submissions` (hourly) removes old submissions, else a timer does (`o.Background = false` leaves it to another process on the same store).

| Setting | Option | Default | Meaning |
|---|---|---|---|
| `maxUploadMb` | `MaxUploadMb` | 10 | The largest upload |
| `cacheSeconds` | `CacheSeconds` | 60 | `Cache-Control: public, max-age` of the served pages |
| `submissionsPerHour` | `SubmissionsPerHour` | 10 | Form posts from one address to one form per hour (exact within one process; with several workers on one SQL store approximate: at most workers × the limit) |
| `keepVersions` | `KeepVersions` | 20 | Versions kept per site, newest first (the live one is never deleted) |

A server **without sign-in** refuses host names it does not know before any plugin sees the request, so the hosts of your sites must be in the server's allowed hosts (`AllowedHosts` or `QD_ALLOWED_HOSTS`). The admin plugin's `redirectRoot` should be off when a site is served at `/`.

**Body limits.** An ordinary admin body is JSON of at most 2 MB (413 `too_large`). `POST /sites/{id}/versions` takes a build of up to 26 MB (the permission `site:publish` is checked before the body is read); an upload is multipart with one file field `file`, at most `MaxUploadMb` (413 on `file`); a public form post (urlencoded or JSON) is at most 64 KB (a declared length over it is 413 before the body is read). The upload and build routes set Kestrel's request size limit themselves, after the permission check: `MaxUploadMb` is the limit, not Kestrel's 30 MB default.

## What a site is

- **Address.** `pathPrefix` is empty or one to three segments like `/blog` (`[a-z0-9-]`, up to 63 characters each; never
  `api`, `ws` or `qd` first), `hosts` are up to 20 lowercase host names. Two sites conflict (409 `address_taken`) when their
  prefixes are equal and either has no hosts or they share a host. `baseUrl` is empty or the full public address
  (`https://example.com/blog`, no trailing slash); it only feeds absolute links (canonical, sitemap).
- **Pages.** A site has a home page (empty slug, made with the site; it cannot be deleted, moved or be a parent) and
  pages in a tree up to four levels deep, 2000 at most. A slug is `[a-z0-9-]{1,100}`, made from the title when not given
  (`-2`, `-3` on a collision); `api`, `ws`, `qd`, `assets` and `404` are refused at the root. A page's `path` is its
  parent's path + `/` + slug.
- **Saving.** Every save writes a revision (the last 50 and the published one are kept); the body carries the `revision` it
  read and a stale one is 409 `conflict`. The document is normalized and validated by the engine with the references of
  the site (media, forms and pages); errors are 400 `invalid_document` with `errors: [{ path, blockId?, code, message }]`.
- **State.** `draft` (never published), `published`, or `changed` (saved after its last publish).
- **Menus, forms, uploads, redirects.** Menus hold up to 50 items with one level of children; forms 1 to 30 typed fields;
  media are links to files of the filesystem plugin (service `filesystem.files`, looked up on every use; 503 `files_unavailable` without it): `POST /sites/{id}/media` with JSON `{ path, alt?, width?, height? }` links an existing file (needs `site:edit` and `files:read`; 201, or 200 with the same id when the site already links that path), with multipart `file` it stores the upload into the site's `mediaFolder` (default `<first writable root>/site-media/<site slug>`; 409 `no_writable_root` when no root is writable) and links it, or refreshes the link a path already has (200, same id). Types are PNG, JPEG, GIF, WebP, AVIF, PDF or WOFF2 recognised by their first bytes (SVG is refused), images need an alt text. Each item has `path`, `name`, `mime`, `etag`, `size`, `status` (`ok`, `changed` once after the file changed, `missing`). Unlinking never deletes the file; a link, form or menu in use cannot be unlinked or deleted (409 `in_use` with
  `usage: { pages: [{ id, title, path }], siteFields: [...] }`). Files learns where a file is used (usage provider `site`) and follows renames and moves.

## Publishing

Publishing always builds the whole site and makes the result the active version. A request names the page ids to
`publish` and to `unpublish` (both may be empty to publish the site again after a menu or theme change); the pages named in
`publish` are taken at their current revision, the others at their published revision.

- **On the server**: not available here. The .NET server does not render (the engine is a JavaScript library), so `POST /sites/{id}/publish` is 409 `render_on_client` after its permission check.
- **On the client** (always): `POST /sites/{id}/bundle` answers `{ bundle, stamp }`
  (the stamp is the SHA-256 of the canonical JSON of the bundle), the client builds with `buildSite`, and
  `POST /sites/{id}/versions { stamp, publish, unpublish, note?, files, routes }` makes the bundle again; a different stamp is
  409 `stale`. The server path and the client path run the same code after the bundle: one transaction writes the pages'
  status and published revision, the version and its files, the site's active version and the redirects, then prunes old versions.
- An uploaded build is checked (400 `invalid_build`): at most 2500 files and 20 MB, paths `^/[A-Za-z0-9._~/-]*$` without
  `//` or `..`, content types `text/html`, `text/css`, `application/xml`, `text/plain`, `status` only 404 and only on `/404`,
  every route's page in the bundle with a file.
- **Redirects.** A page whose path changed between the previous and the new active version gets an automatic redirect
  old -> new (older redirects to it are retargeted); a redirect whose path is a live page again is removed; manual
  redirects (a path or an absolute http(s) URL) are never overwritten.
- **Rollback.** `POST /versions/{id}/activate` switches the live version; it does not change the pages in the editor.
- `POST /sites/{id}/bundle { draft: true }` (permission `site:read`) returns every page at its current revision, without a
  stamp: the Console's preview.
- **Export.** `GET /versions/{id}/export` is a zip of the version (`/` -> `index.html`, `/about` -> `about/index.html`,
  `/404` -> `404.html`, assets, and the uploads the pages use at `api/qd/site/public/media/<id>/<name>`), written by a
  small store-only zip writer.

## Serving

One middleware at the server's root (installed by the plugin through an `IStartupFilter`, no call in `Program.cs`), for `GET` and `HEAD`, never for `/api/`, `/ws/` or `/qd/`. It runs **first** in the pipeline: a site page does not pass through the host's own middleware (HTTPS redirection, HSTS, `UsePathBase`, the exception handler, response compression); a `Location` it sends is ASCII (non-ASCII targets are percent-encoded, a host is sent as punycode).
Among the sites with a live version whose prefix matches, a site listing the request's host wins over one with no hosts,
then the longest prefix; no site: the request goes on to the host application. Inside the site: a trailing slash is a 301 to
the path without it; a file of the live version is 200 (`ETag`, 304 on `If-None-Match`); else a redirect is a 301 (to the
site's prefix + target, or the external URL); else the version's `/404` file with status 404 (a site with no prefix
and no hosts hands the request on first, so a route of the host wins, and answers this 404 for what no route serves, outside `/api`, `/ws` and `/qd`; while Maintenance is on every site answers the server's 503 page). Every response has the site's `Content-Security-Policy`
(`default-src 'none'; img-src 'self' data: https:; style-src 'self'; frame-src https://www.youtube-nocookie.com
https://player.vimeo.com; form-action 'self'; base-uri 'none'; frame-ancestors 'self'`), `X-Content-Type-Options: nosniff`
and `Referrer-Policy: strict-origin-when-cross-origin`; `Cache-Control` is `public, max-age=<cacheSeconds>` for pages and
`public, max-age=31536000, immutable` under `/assets/`. The routing table (sites, prefixes, hosts, live version) is kept for
5 seconds and dropped on every write and on the internal event `site:changed`, so other copies of the server follow.

**Dynamic data.** A built file may hold regions (`<!--qs:list {json}-->`, `<!--qs:item {json}-->`) that this server fills on every request (`SiteTemplate.Fill`) with the rows
of the collections the site may use (`dataCollections`, its own forms' public fields). The order is file, static child page, redirect, item page (`<parent path>/<key>`, the file
`<parent path>/[key]`, a key matching `[A-Za-z0-9._~-]{1,200}` and not only dots), 404. A filled response has `Cache-Control: public, max-age=<min(cacheSeconds, dataCacheSeconds)>`
and the ETag of the filled body (304 on `If-None-Match`); an item without a row is the site's 404, one whose source is down (or whose collection is not allowed) is 503 with
`Retry-After: 30` and `Cache-Control: no-store`. The bundle and its stamp carry `collections` and each page's `kind` and `itemCollection`. The demo's build is made by
`scripts/build-demo-site.sh` with the real engine.

## Public routes (`/api/qd/site/public`, no sign-in)

- `GET|HEAD /media/{id}/{fileName}`: the linked file, read from Files (`ETag`, ranges, `Cache-Control: public, max-age=300`, or `immutable` for a year when `?v=` is the start of the etag; `nosniff`, `Content-Security-Policy: default-src 'none'; sandbox`); 404 when the file is gone.
- `POST /forms/{formId}` (`application/x-www-form-urlencoded` or JSON, at most 64 KB; only the form's declared fields are read): a filled `website` field is stored as `spam` and
  answered as a success; more than `submissionsPerHour` from one hashed address is 429; values are validated against the form;
  unknown fields are dropped. The answer is `303` to the site's prefix + `_page` (when it is a path of the live version, else the
  site's root) + `#<_block>-sent` or `-error`; with `Accept: application/json` it is `201 { ok: true }` or
  `{ error, code, field? }` with 400 / 429. A stored submission publishes `site:form-submitted` and, when the form has `notify`,
  a notification `site.form.submission` for the holders of `site:forms`.

## Security, in plain words

- Pages are **generated by the engine**: text is escaped, links are limited to http(s), mailto, tel, `/` and `#`, videos to
  YouTube (no-cookie) and Vimeo, and the site's CSP forbids every script and inline style, so a page cannot run code even if a
  value slipped through.
- **Media** are typed by their first bytes, never by name or declared type; SVG (which can carry script) is refused; they are
  served with `nosniff` and a `sandbox` CSP, under a file name reduced to `[A-Za-z0-9._-]`; the bytes stay in Files and are never executed.
- **Form posts** are anonymous by design, so they are small (64 KB), validated field by field, rate limited per hashed address
  (a salted SHA-256: the address itself is not kept), caught by a honeypot, and never echoed. CSV exports neutralise cells that
  start with `=`, `+`, `-`, `@`, tab or carriage return.
- The admin API is behind the server's sign-in: every route needs `site:read`, and each action its own permission (below).
  Changing a site's address needs `site:admin`: whoever sets it decides what the server serves at that address.
- Public pages are served without sign-in; they only carry what was published, never drafts.

## Permissions

| Permission | Allows |
|---|---|
| `site:read` | read everything except submissions; the Console page. Every admin route needs it |
| `site:edit` | pages (create, save, move, delete, restore), menus, forms' definitions, uploads |
| `site:publish` | publish and unpublish, activate versions, redirects, a bundle for publishing |
| `site:design` | a site's name, texts, logo, theme, and menus in use |
| `site:forms` | submissions (read, mark, delete, export), with `site:read` |
| `site:admin` | create and delete sites, addresses (`pathPrefix`, `hosts`, `baseUrl`, `indexable`), delete versions, export |

`PUT /sites/{id}` checks the permission per changed field (a field sent with its current value is not a change).

## Admin API (`/api/v1/qd/site`)

Every list takes `page` (>= 1) and `size` (1..100, default 20; anything else is 400) and answers `{ items, total }`; errors are
`{ error, code, field? }`. Creates answer 201 (so do publish and `/versions`), deletes 204.

```
GET    /info   /catalog   /stats
GET|POST /sites                      GET|PUT|DELETE /sites/{id}
GET|POST /sites/{id}/pages           GET|PUT|DELETE /pages/{id}          POST /pages/{id}/move|duplicate
GET    /pages/{id}/revisions[/{rev}] POST /pages/{id}/revisions/{rev}/restore
POST   /sites/{id}/bundle|publish|versions   GET /sites/{id}/versions   GET|DELETE /versions/{id}
POST   /versions/{id}/activate       GET /versions/{id}/export
GET|POST /sites/{id}/menus           GET|PUT|DELETE /menus/{id}
GET|POST /sites/{id}/forms           GET|PUT|DELETE /forms/{id}
GET    /forms/{id}/submissions[/export]    PATCH|DELETE /submissions/{id}
GET|POST /sites/{id}/media (JSON link: path, alt?, width?, height? | multipart: file, alt, width?, height?)     GET|PUT|DELETE /media/{id}     GET /media/{id}/usage
GET|POST /sites/{id}/redirects       DELETE /redirects/{id}
```

Events (every one carries `siteId` and `siteName`; raised after the change is stored, an error in a subscriber never fails the request): `site:changed` (internal),
`site:published` (`versionId`, `number`, `note`), `site:page-published` (`pageId`, `title`, `path`, `revision`, `versionId`; once per page that went live, after `site:published`),
`site:page-saved` (`pageId`, `title`, `slug`, `revision`, `action`: `create`, `update` or `restore`), `site:form-submitted` (`formId`, `formName`, `submissionId`, `data`, `pagePath`; spam raises nothing),
`site:theme-applied` (`themeId`, `base` until themes exist) and `site:address-changed` (`pathPrefix`, `hosts`, `previousPathPrefix`, `previousHosts`, `rebuilt`, always `false` here: this server does not
render, so a live site is not rebuilt for the new address), all usable as flow triggers. Audit events: `site.site.*`, `site.page.*`, `site.publish`,
`site.version.*`, `site.menu.*`, `site.form.*`, `site.submission.delete`, `site.media.*`, `site.redirect.*`.

## Flows

With the flows plugin the site plugin shares the steps `site.publish` (`site:publish`), `site.page.unpublish` (`site:publish`), `site.rebuild` (`site:publish`) and `site.submission.mark` (`site:forms`, `status` `read` or `spam`)
as an `IFlowStepProvider` (nothing reads them without the flows plugin; the site plugin works the same without it). A step runs as the flow, so the flow must grant its permission, and the service checks it again for
the run's identity. A missing site, page or submission, or a bad setting, is `config_error`; a 403 and anything else `step_error`. **This server never renders**: `site.publish`, `site.page.unpublish` and
`site.rebuild` check the site, the pages and the permission and then fail with the code `render_on_client` (as `POST /sites/{id}/publish` answers 409 `render_on_client`); a version is built by the Console or
`site-engine publish` and uploaded to `POST /sites/{id}/versions`. `site.submission.mark` works as on Node.
A flow made for a site carries `scope: { plugin: site, id: <site id> }` (see the flows README). Deleting a site disables the enabled flows with that scope (flows a definition source switches are left):
`DELETE /sites/{id}` answers `204` as before when none were disabled and `200 { "disabledFlows": n }` when some were; the audit entry says how many. The flows stay.

## Terminal commands

`site sites list`, `site pages list <site> [--state]`, `site pages publish|unpublish <page>...`, `site pages rm <page>...`,
`site publish <site>` (an error here: the server does not render), `site versions list <site>`, `site versions activate <version>`, `site redirects list <site>` /
`add <site> <from> <to>` / `rm <id>`, `site forms list <site>`, `site forms submissions <form> [--status]`,
`site media list <site> [--q]`, `site media rm <id>...`, `site export <site>` (prints the export address). Lists take
`--json` and the paging parameters. The publishing commands (`site publish`, `site pages publish|unpublish`) end with 1 and say to publish from the Console or with `site-engine publish`: this server does not render.

## MCP tools

`site_sites_list`, `site_pages_list`, `site_page_get`, `site_blocks_catalog`, `site_form_submissions_list` (read-only) and
`site_page_create`, `site_page_update`, `site_publish` (not on a read-only server; `site_publish` is an error here: the server does not render).

## Data

Tables `QdSiteSites`, `QdSitePages`, `QdSiteRevisions`, `QdSiteMenus`, `QdSiteForms`, `QdSiteSubmissions`, `QdSiteMedia`, `QdSiteVersions`, `QdSiteVersionFiles`, `QdSiteRedirects` (the table prefix applies), migration source `qd-site`, created when the plugin starts. Ids are uppercase ULIDs, times UTC ISO text. A page's parent is `''` at the root in the table and `null` in the API.

SQL Server: free-text columns (names, titles, descriptions, alt texts, notes, messages, redirect targets, actor names) are twice as wide as their validated limit, because `nvarchar(n)` counts UTF-16 units and the limits count code points; migration step `3` widens tables made earlier (nothing on other providers; its `Down` does nothing, since narrowing could cut text). File paths and ASCII columns keep their width.

## Behind a proxy

Serving reads the host from `X-Forwarded-Host` only when the host application registers `ForwardedHeadersOptions` in DI (the counterpart of Express `trust proxy`); without it only the `Host` header counts.

## Console

The Site page (`@qodalis/console-module-site`) is copied into the package at build time (`build/Qd.ConsoleModules.targets`, from the sibling `qodalis-console` or the npm package) and served with the other Console pages; without it the plugin works the same, only without the page.
