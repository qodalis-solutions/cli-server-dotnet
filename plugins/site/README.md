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
| `submissionsPerFormPerHour` | `SubmissionsPerFormPerHour` | 200 | Valid form posts to one form per hour from all addresses together (in memory, per process; an IPv6 address counts by its /56 and, in a wider bucket of ten times the limit, by its /48; a refused post uses none of it) |
| `keepVersions` | `KeepVersions` | 20 | Versions kept per site, newest first (the live one is never deleted) |

**A site and the Console on one address.** A script on a page of a site runs on the server's own origin when the site is served on a host that also serves the Console, so on a shared address `site:scripts`, trusting a theme and installing a block pack are administrator-level acts. `isolateHost` (a site setting, `site:admin`, command `site sites set <site> isolate-host=on|off`) makes the hosts of a site answer only the site: its pages, built assets, the anonymous public routes of the sites that list the host (an upload, a form, an action) and the routes the enabled block packs declare, and the site's own 404 for everything else (the Console, the private API, the sockets, Swagger, other plugins). It needs a host (400, field `isolateHost`); a request made to one of those hosts cannot turn it on (409 `would_lock_out`), a server command always can. `GET /sites/{id}` and the list items say `sharesConsoleAddress` (no hosts, or `isolateHost` off) and `scriptsShareConsole` (that, and a live page runs a script of the owner, of a trusted or bundled theme or of a pack without the sandbox).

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
| `site:forms` | submissions (read, mark, delete, export, set the values of fields a flow sets), with `site:read` |
| `site:admin` | create and delete sites, addresses (`pathPrefix`, `hosts`, `baseUrl`, `indexable`, `isolateHost`), delete versions, export |
| `site:scripts` | the owner's own scripts and the consent texts of a site (`scripts`, `consent` of `PUT /sites/{id}`; checked before the body is read) and activating a version that has scripts the site no longer has |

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
GET    /forms/{id}/submissions[/export]    PATCH|DELETE /submissions/{id}     PUT /submissions/{id}/values
POST   /sites/{id}/forms/{formId}/submissions/status   { ids (1 to 200), status } -> { changed, failed: [{ id, code }] }
GET|POST /sites/{id}/media (JSON link: path, alt?, width?, height? | multipart: file, alt, width?, height?)     GET|PUT|DELETE /media/{id}     GET /media/{id}/usage
GET|POST /sites/{id}/redirects       DELETE /redirects/{id}
GET    /script-presets               GET /sites/{id}/scripts   (scripts and consent are written with PUT /sites/{id}; site:scripts)
GET    /sites/{id}/texts             PUT|DELETE /sites/{id}/texts/{name}   (DELETE ?force=1)
POST   /sites/{id}/maintenance       { on, message? } -> { siteId, maintenance, message }
```

Events (every one carries `siteId` and `siteName`; raised after the change is stored, an error in a subscriber never fails the request): `site:changed` (internal),
`site:published` (`cause`, `versionId`, `number`, `note`), `site:page-published` (`pageId`, `title`, `path`, `revision`, `versionId`; once per page that went live, after `site:published`),
`site:page-unpublished` (`pageId`, `title`, `path`, `versionId`), `site:publish-failed` (`error`, `code`; a build or a commit that did not work, nothing went live), `site:media-added` (`mediaId`, `path`, `name`, `contentType`, `how`: `upload` or `link`),
`site:page-not-found` (`path`, `referrer`; sampled: the same address once a minute, ten a minute per site, nothing for files with an extension), `site:page-saved` (`pageId`, `title`, `slug`, `revision`, `action`: `create`, `update` or `restore`), `site:form-submitted` (`formId`, `formName`, `submissionId`, `data`, `pagePath`; spam raises nothing),
`site:submission-status-changed` (`site:forms` holders only; `formId`, `formName`, `submissionId`, `status`, `previousStatus`), `site:theme-applied` (`themeId`, `themeVersion`, `scheme`, `change`: `apply`, `restore`, `create` or `tokens`), `site:theme-installed` and `site:theme-removed` (`site:themes` holders only; `themeId`, `name`, `version`, `source`) and `site:address-changed` (`pathPrefix`, `hosts`, `previousPathPrefix`, `previousHosts`, `rebuilt`, always `false` here: this server does not
render, so a live site is not rebuilt for the new address), all usable as flow triggers. Audit events: `site.site.*`, `site.page.*`, `site.publish`,
`site.version.*`, `site.menu.*`, `site.text.set|delete`, `site.site.maintenance`, `site.form.*`, `site.submission.status|approve|unapprove|update|delete`, `site.media.*`, `site.redirect.*`.

## Flows

With the flows plugin the site plugin shares its steps as an `IFlowStepProvider` (nothing reads them without the flows plugin; the site plugin works the same without it):

| Step | Needs | Does |
|---|---|---|
| `site.publish`, `site.page.unpublish`, `site.rebuild` | `site:publish` | checks the site, the pages and the permission, then fails `render_on_client` (see below) |
| `site.theme.apply` | `site:design` | puts a theme on a site (nothing is published) |
| `site.submission.mark` | `site:forms` | `read`, `spam` or `approved` |
| `site.submission.get`, `set_status`, `update`, `delete` | `site:forms` | reads one submission; sets `new`, `read`, `approved`, `rejected`, `spam` or `done`; writes the fields a form declares "set by a flow"; removes it |
| `site.page.create`, `update`, `duplicate`, `delete` | `site:edit` | pages as drafts; `update` sets title, address, search text and the fields of blocks by block id |
| `site.block.set` | `site:edit` | fields of one block of a page or of a shared part (`site:design` for a header or footer) |
| `site.menu.set_item` | `site:edit` | adds, changes or removes an item of a menu by its label |
| `site.media.add` | `site:edit`, `files:read` | links a file of Files to the site |
| `site.setting.set` | `site:edit` | sets a named site text; **saved, and `rebuilt` is `false`**: this server does not render, so the pages that show it have it after the next build |
| `site.maintenance.set` | `site:admin` | puts one site in maintenance (503 with the message) or takes it out |

A step runs as the flow, so the flow must grant the permission it lists (checked before anything is looked up, so a missing grant is `step_error` and says nothing about what exists), and the service checks it again for
the run's identity. A missing site, page, block or submission, or a bad setting, is `config_error`; a 403, a 409 and anything else `step_error`. **This server never renders**: `site.publish`, `site.page.unpublish` and
`site.rebuild` check the site, the pages and the permission and then fail with the code `render_on_client` (as `POST /sites/{id}/publish` answers 409 `render_on_client`); a version is built by the Console or
`site-engine publish` and uploaded to `POST /sites/{id}/versions`. A flow whose scope names a site can use every step on that site only: a step that names another site fails `out_of_scope` (the scope is the one
the running version declares, not the draft's, and it is a guard against mistakes, not a permission: site permissions are global). What a step raises is one hop deeper than its run, with the run's correlation id,
so the flows plugin's loop guard stops a flow that saves the page it was started by; `site:published` says `cause` (`person`, or `flow` when a step caused it).
A flow made for a site carries `scope: { plugin: site, id: <site id> }` (see the flows README). Deleting a site disables the enabled flows with that scope (flows a definition source switches are left):
`DELETE /sites/{id}` answers `204` as before when none were disabled and `200 { "disabledFlows": n }` when some were; the audit entry says how many. The flows stay.

## Terminal commands

Everything the Console does to a site, the `site` command does too (as on the Node server), with the same permissions, validation and errors as the routes (a command calls the
service with the calling user, never the store). `site` alone lists the groups, `help site <group>` the commands (each has its parameters and one example); a bare group runs its list.
The code is `SiteCommands.cs` (the framework and the root) and `SiteCommands.<Group>.cs`.

Conventions: every list is paged (`--page`/`--size` of 1 to 100, or `--skip`/`--take`, default 20) and prints the total; `--json` prints the route's `{ items, total }`.
A site is named by its id, its name or its address (path prefix, host or base URL), a page as `<site>:<path>` (or its id), a part, menu or form as
`<site>:<name>` (or its id), a file as `<site>:<path in Files>` or its file name, a version as `<site>:<number>`; a name that fits several is an error that lists the
candidates. Simple values are `key=value` words (`site sites set shop name="Shop" language=de`; an unknown key says the allowed ones). Structured values
(a page document, menu items, form fields, a theme) come as `--json '<text>'` or `--file <path in Files>` (read with the caller's `files:read`), and
`show --json` prints what `set --json` accepts, so a round trip changes nothing (`No change.`, no revision). A command that deletes or replaces live content asks for `--yes`;
without it, it prints what it would do and ends with 1. `--revision <n>` makes a change fail when the item changed meanwhile (without it the last writer wins).

This server does not render: `site publish`, `site pages publish|unpublish` check the site and the permission, then end with 1 (`render_on_client`) and say to publish from the Console or with
`site-engine publish`; a version made by the client is listed, shown, activated, deleted and exported as usual. Changing the address of a live site says the client builds it again. `site themes list|show|install|download|rm|apply|add|preview|export` are the commands of the theme routes (`preview` answers `render_on_client`); the flow step `site.theme.apply` and the MCP tools `site_themes_list` and `site_theme_apply` do the same.

Themes on a site (routes under `/api/v1/qd/site`; the rules are those of the Node plugin's "Themes rules"): `POST /sites/{id}/theme` `{ themeId, scheme?, tokens: theme|keep, chrome: theme|keep, headerMenuId?, footerMenuId?, revision? }`
or `{ restore }` (`site:design`; never publishes; the answer has `changes`, `addedParts`, `warnings` as `{ code, message, params }`, `unpublished` and `undo`), `GET /sites/{id}/theme/suggest`, `POST /sites/{id}/theme/add`
`{ themeId?, pages?, sections? }` (`site:edit`), `POST /sites` with `themeId`, `scheme?`, `pages` (`site:admin`), `POST /sites/{id}/theme/export` (`site:design` + `site:themes`). Every change that writes
several things is all or nothing: what it made is taken back and nothing is audited when it fails. A page or link of a theme under a mount of the server (`SiteOptions.ServerSegments`) is 409 `reserved_address`.
The previews (`POST /sites/{id}/preview`, `POST /themes/{id}/preview`) answer 409 `render_on_client`. Pictures of a package that are SVG are left empty with the warning `media_skipped` until site media take SVG.

| Command | What it does | Permission |
|---|---|---|
| `site info`, `site stats` | the engine and render mode; the counts | `site:read` |
| `site sites list [--q]` / `show <site>` | sites; one site (its `--json` is what `set` takes) | `site:read` |
| `site sites create <name> [key=value] [--json/--file]` | creates a site with its home page | `site:admin` |
| `site sites set <site> key=value... [--json/--file] [--revision]` | name, title, description, language, `path=`, `hosts=`, `base-url=`, `indexable=`, `logo=`, `favicon=`, `header=`, `footer=`, `header-menu=`, `footer-menu=`, `footer-text=`, `media-folder=`, `data-collections=`; moving a live site needs `--yes` | `site:design`, `site:admin` (by field) |
| `site sites rm <site> --yes`, `site sites check-address path= hosts= [site=]` | deletes a site; checks an address | `site:admin`; `site:read` |
| `site pages list <site> [--state] [--q]` / `show <page>` | pages in tree order; one page | `site:read` |
| `site pages create <site> <title> [key=value] [--json/--file]`, `set`, `mv <page> parent= position=`, `cp`, `rm --yes` | creates, changes (title, slug, layout, kind, collection, in-sitemap, header, footer, seo-*), moves, duplicates, deletes pages | `site:edit` |
| `site pages publish <page>...`, `unpublish <page>...` | `render_on_client` here | `site:publish` |
| `site pages revisions <page> [<n>]`, `restore <page> <n>`, `doc get <page>`, `doc set <page> --json/--file` | revisions; the document of a page | `site:read`; `site:edit` |
| `site parts list <site> [--kind] [--q]`, `show`, `usage` | parts and where they are used | `site:read` |
| `site parts create <site> <kind> <name> [--json/--file]`, `set`, `cp`, `rm --yes`, `doc get`, `doc set` | headers and footers need `site:design` | `site:edit` |
| `site menus list <site>`, `show <menu>` | menus | `site:read` |
| `site menus create <site> <name> [--json/--file]`, `set`, `rm --yes`, `items get`, `items set --json/--file` | a menu of the site's design needs `site:design` | `site:edit` |
| `site media list <site> [--q]`, `show`, `usage` | files of Files linked to the site | `site:read` |
| `site media link <site> <path in Files> alt=`, `set <file> alt=`, `rm <file>... --yes` | a terminal cannot upload: put the file in Files, then link it | `site:edit` (+ `files:read` to link) |
| `site forms list <site>`, `show <form>` | forms | `site:read` |
| `site forms create <site> <name> --json/--file`, `set <form> key=value`, `rm --yes` | `submit-label=`, `success-message=`, `error-message=`, `consent-label=`, `notify=`, `retention-days=`, `public-fields=`, fields by `--json` | `site:edit` |
| `site forms submissions <form> [--status]`, `submission show <form> <id>`, `submission mark <status> <id>...`, `submission approve|reject <id>...`, `submission rm <id>... --yes`, `export <form>` | submissions and their CSV | `site:forms` |
| `site texts list <site>` / `set <site> <name> <value...>` / `rm <site> <name> [force=1] --yes` | the named texts of a site | `site:read`; `site:edit` |
| `site scripts list <site>` / `presets` / `add <site> <id> key=value...` / `set <site> <id> key=value...` / `enable\|disable <site> <id>` / `remove <site> <id> --yes` (words `value.<name>=`, `attr.<name>=`, `pages=all\|only:ids\|except:ids`) | the owner's scripts | `site:read`; `site:scripts` to change |
| `site maintenance <site> on\|off [--message]` | one site answers 503 with the message, or comes back | `site:admin` |
| `site pages blocks set <page> <block> --json`, `site parts blocks set <part> <block> --json` | fields of one block (Node has no command for the `site.block.set` step) | `site:edit` |
| `site menus item add\|set\|rm <menu> <label> [--to --new-label --position]` | one item of a menu | `site:edit` |
| `site forms submission values <submission> --json` | the fields a form lets a flow set | `site:forms` |
| `site data collections <site>`, `site data rows <site> <collection> [--limit]` | what a site may show; sample rows | `site:read` |
| `site data sets list`, `show <id>`, `create <id> name= source= query= key= --json fields`, `set`, `rm --yes`, `test source= query=` | data sets (need the data explorer) | `site:admin` |
| `site theme show <site>`, `presets` | the theme as JSON; the engine's ready-made themes | `site:read` |
| `site theme set <site> --json/--file`, `apply-preset <site> <preset>` | replaces the theme | `site:design` |
| `site publish <site>` | `render_on_client` here | `site:publish` |
| `site versions list <site>`, `show <version>` | versions, newest first | `site:read` |
| `site versions activate <version> --yes`, `site redirects add <site> <from> <to>`, `site redirects rm <id> --yes` | rollback; redirects | `site:publish` |
| `site redirects list <site>` | redirects | `site:read` |
| `site versions rm <version> --yes`, `site versions export <version>`, `site export <site>` | deletes a version; prints the address of the zip | `site:admin` |
| `site flows list <site>` | the flows scoped to the site (only with the flows plugin) | `site:read` (+ `flows:read`) |

## MCP tools

`site_sites_list`, `site_pages_list`, `site_page_get`, `site_blocks_catalog`, `site_form_submissions_list` (read-only) and
`site_page_create`, `site_page_update`, `site_publish` (not on a read-only server; `site_publish` is an error here: the server does not render).
Scripts: `site_scripts_list` and `site_script_presets_list` (read-only), `site_script_set` (needs `site:scripts`; Node has no MCP tool for the presets, this one is added).

## Data

Tables `QdSiteSites`, `QdSitePages`, `QdSiteRevisions`, `QdSiteMenus`, `QdSiteForms`, `QdSiteSubmissions`, `QdSiteMedia`, `QdSiteVersions`, `QdSiteVersionFiles`, `QdSiteRedirects` (the table prefix applies), migration source `qd-site`, created when the plugin starts. Ids are uppercase ULIDs, times UTC ISO text. A page's parent is `''` at the root in the table and `null` in the API.

SQL Server: free-text columns (names, titles, descriptions, alt texts, notes, messages, redirect targets, actor names) are twice as wide as their validated limit, because `nvarchar(n)` counts UTF-16 units and the limits count code points; migration step `3` widens tables made earlier (nothing on other providers; its `Down` does nothing, since narrowing could cut text). File paths and ASCII columns keep their width.

## Behind a proxy

Serving reads the host from `X-Forwarded-Host` only when the host application registers `ForwardedHeadersOptions` in DI (the counterpart of Express `trust proxy`); without it only the `Host` header counts.

## Console

The Site page (`@qodalis/console-module-site`) is copied into the package at build time (`build/Qd.ConsoleModules.targets`, from the sibling `qodalis-console` or the npm package) and served with the other Console pages; without it the plugin works the same, only without the page.

## Forms: moderation, statuses and fields set by a flow

Submission statuses: `new`, `read`, `approved`, `rejected`, `spam`, `done`. A form has `moderation` (default on; the column `Moderation` of migration step 7, empty reads as on): on, a public list of the form
(the collection `forms/<id>`, and its item pages) shows approved submissions only; off, every submission that is not `spam` or `rejected`. A field may be `setByFlow` (never required): it is not in the
bundle's form, a visitor's value for it is dropped, and only `PUT /submissions/{id}/values` writes it (400 `not_flow_field` for any other field; the value is checked like a visitor's, a number or a
boolean is sent as text, an empty text removes the value). A number field set by a flow is stored as text, so a list reads it as empty (as on Node). A status change audits `site.submission.status`
(and `approve`/`unapprove` when it enters or leaves `approved`), raises `site:submission-status-changed` and refreshes the data cache when a list shows or hides the submission.

## Site texts and maintenance

**Texts** (`site.texts`, migration step 7): named, reusable texts a block field of type string, text or markdown can show with `{ "bind": { "text": "<name>" } }` instead of a text. A name is
`[a-z][a-z0-9_]{0,39}`, a site has at most 100, each is at most 2,000 characters without control characters (new lines are fine, a lone surrogate is not); the checks are the engine's (`validateSiteTexts`,
codes `invalid_type`, `too_many_texts`, `invalid_text_name`, `invalid_text_value`) and run against its shared vectors (`site-vectors/site-texts`). `GET /sites/{id}/texts` lists them by name, paged, each with
`usedBy`: the pages (`pageId`, `pageTitle`) and then the parts (`partId`, `partName`) whose draft binds it. `PUT /sites/{id}/texts/{name}` `{ value }` (`site:edit`) sets one and bumps the site's revision; an
unchanged value changes nothing. `DELETE` of a text that something binds is 409 `text_in_use` (with `usedBy`) unless `?force=1`, which first writes the text's last value into those pages (a new revision each)
and parts as plain text. A document that binds a name the site does not have is valid (the build shows nothing there and warns), as on the Node server.

**This server does not render, so a text change cannot rebuild the live site.** The change is saved and the next bundle (`POST /sites/{id}/bundle`) carries `site.texts`, so its stamp changes; the answer of
`PUT`/`DELETE` for a site that has a live version is `{ rebuilt: false, live: false, reason: "render_on_client" }` (where Node answers the result of its own rebuild). To put the text on the live site the Console
(or `site-engine publish`) makes the bundle again, builds it with the engine and uploads it with `POST /sites/{id}/versions`; until then visitors see the old text. A site with no live version, and a change
that changed nothing, answer `{ rebuilt: false }` only.

**Maintenance** (`maintenance` of the site JSON: `null`, or `{ message }`; migration step 7): `POST /sites/{id}/maintenance` `{ on, message? }` (`site:admin`; `on` must be a boolean, the message at most 300
characters) puts one site in maintenance. Every address of that site then answers 503 with `Retry-After: 300`, `Cache-Control: no-store` and a small page with the escaped message (a default sentence when it is empty);
the other sites, the Console, the API and the sockets are not affected, and the server-wide maintenance of the admin plugin stays what it is (it is checked first). A visitor's form post to such a site is 503
`{ error, code: "maintenance" }` with `Retry-After` (whatever the client accepts: a browser form is not sent back to the page), nothing stored and no flow started. Audit: `site.site.maintenance`; the audit
entry drops the routing table, so the change is seen at once. The terminal has `site maintenance <site> on|off`, the MCP tool `site_maintenance_set` and the flow step `site.maintenance.set` (the Node server has the step only).

## Site scripts (the owner's own scripts)

`site.scripts` (a list of at most 20: presets, `external` https addresses, own `code`; `scripts` and `consent` in the site JSON, migration step 7) and `site.consent` (banner texts `{ text, accept, reject }`). The checks are the engine's
(`SiteScripts.Validate` against `site-vectors/site-scripts`; 400 `invalid_scripts` with `errors`, a port above 65535 or in other than plain digits is refused); changing either needs `site:scripts` (403 before the body is read; audit
`site.scripts.change` with each entry's name, kind and a hash of what it runs, never the code). `GET /script-presets` lists the catalogue's presets; `GET /sites/{id}/scripts` answers `{ scripts, consent, themeScripts }`, and
`GET /sites/{id}` has `themeScripts { runs, reason }` (`site_scripts`: the owner's scripts are on and the theme is not trusted, so its script is left out; `policy`; `none`).

**This server does not render:** the bundle carries `site.scripts` and `site.consent`, the client's engine writes one file `/assets/site.<hash20>.js` per entry with code (and the consent file) and the tags, and `POST /versions` checks the
build: a script file must be one the server knows byte for byte (`script_unknown`, from the site's scripts and the engine's two files), each page's tags must be exactly the planned ones of that page (`invalid_build`, `finding`), and
`scriptHosts` may name only hosts the scripts name (the host of an external address, a preset's hosts, the host of a preset's address value or its default: Umami without `scriptUrl` is `cloud.umami.is`). The version keeps the hosts
(`ScriptHosts`) and the identity of each enabled script (`Meta`: `scriptIds`, `scriptLabels`); the page policy is decided when a page is served: owner scripts are never sandboxed, `script-src` has the exact addresses and `https://<host>`
for each of the version's hosts and the https addresses the page links (an address that cannot be read is skipped, serving never throws), and an untrusted theme's script is left out next to them. Activating a version whose scripts
(by identity: kind, address, attributes, code, preset values, placement, pages, consent; not name or switch) are not all in the site now needs `site:scripts` (**403** `scripts_differ`, `scripts: [{ id?, name, kind, change }]`); a
version with fewer scripts is free. Applying or exporting a theme never touches the scripts.

## Buttons that start a flow (actions, recipes, automations)

A site owns **actions** (`site.actions`, at most 50, column `Actions` of the sites table, kept out of the site JSON: they have their own routes). An action names a flow; a button's link is `{ "type": "action", "actionId" }` and the engine of the client writes it as a small form that posts to `/api/qd/site/public/sites/{siteId}/actions/{actionId}`. This server does not render: the bundle carries `site.actions` and `site.flows` (true with the flows plugin), a change of an action never builds the site. The flows plugin is reached through `IFlowsRecipes` and the tasks plugin through `ITasksMembers` (`Qodalis.Server.Abstractions`); without the flows plugin there are no recipes and no button works.

- **Admin routes** (`site:read` to read, `site:edit` to change or test): `GET /action-recipes`; `GET|POST /sites/{id}/actions` (POST gives the id: `act-` and 12 hex characters, never reused); `GET|PUT|DELETE /sites/{id}/actions/{actionId}` (PUT replaces an action that exists; `flowId` may be the flow's name, the action keeps its id); `PUT …/enabled`, `PUT …/recipe { params }` (409 `recipe_detached` once the flow was changed in the flow editor), `POST …/test`, `GET …/usage`; `POST /sites/{id}/actions/from-recipe`; `GET /sites/{id}/automations` (`formId`, `actionId`, `kind`), `PUT|DELETE /sites/{id}/automations/{flow:<id>|action:<id>}[/recipe]`; `POST /sites/{id}/forms/{formId}/flows/{flowId}/test`. Naming a flow needs `flows:read`; a recipe needs `flows:publish` and the permissions of its steps (409 `recipe_needs` lists what is unmet, also for an event recipe whose effect needs a plugin that is not there).
- **Recipes**: `email-me`, `notify-me`, `create-task` (the flow is made a member of the project, as the person), `call-url`, `run-flow`, `add-row` (always unmet) and the event recipes `entry-approved`, `page-not-found`, `publish-failed`. What decides where something goes (`to`, `url`, `flow`, `project`) is typed once as a literal: no `{{ }}`; a url must be one the HTTP step may call. The flow is made with the person's own account, with a marker the flows plugin keeps while the draft is what the recipe made (`recipe_detached` afterwards).
- **The press**: the origin (the `Origin` header, else `Referer`) is compared whole, scheme, host and port, with the site's own addresses; a honeypot answers success and starts nothing; a script press sends `_t` (under 600 ms is refused); the fields are the action's own; a flow that is gone, off or unpublished refuses the press without using the visitor's budget; the limits (10 per visitor and 1,000 per site an hour, the action's own up to 100 and 10,000, IPv6 by /56 and /48) are in memory and bounded. A refusal that is not the visitor's mistake is one generic body `{ ok: false, message, redirect: null, code: "refused" }` and moves one counter row of the action (table `QdSiteActionCounters`, written at most once a second); accepted presses are rows (`QdSiteActionPresses`, kept 90 days). A site in maintenance answers 503 with `Retry-After`. A browser form without a script gets 303 to the success page or back to a page of the site the live version has (else the site's front page), with the cookie `qs_action` (30 seconds). The event `site:action-pressed` (audience `site:edit`) starts the flow; a test run (`POST …/test`) carries `test: true` and really does what the flow does.
- **Removing an action** is refused while a button uses it (409 `in_use`); the flows that start from it (of any scope) are switched off first and the flows a recipe made go after it; if the flows plugin fails the action stays and what was switched off is switched on again. 403 up front without `flows:edit` or `flows:publish` where needed.
- **What the Flows tab shows**: the recipe values (addresses, project keys, flow names), the flow's title and its last error are shown only to someone with `flows:read`; the others get `recipe: { id, params: {}, masked: true }` and a sentence without values.
- **Terminal and MCP**: `site actions list|recipes|add|set|enable|disable|remove|stats|test|usage` and `site automations list|set|remove|test` (this server's addition: every operation of the API has a command); MCP tools `site_actions_list` and `site_automations_list`.

## Blocks from other plugins (block packs)

A plugin adds blocks to the builder through the service `site.blocks` (`ISiteBlocks`, in `Qodalis.Server.Abstractions`): `context.Service<ISiteBlocks>("site.blocks")` in its entry gives the service bound to that plugin (the owner is the loader's word, never an argument; the pack id is the plugin's id or starts with `<id>-`; `Unregister` removes only its own packs). What is shared as `site.blocks` and injected as `ISiteBlocks` is a closed facade (the registry type is internal); code that reaches it without the loader (`Builder.PluginServices`, dependency injection) names the owner, which must be a plugin the server loaded (its declared capabilities are checked, never skipped) or an owner the host named (`SiteOptions.HostBlockOwners`; `weather`, added in code, always is one): any other owner is refused with `owner_unknown`. **This is not a sandbox**: an in-process plugin is trusted code. The binding keeps an honest plugin from acting in another's name by mistake and keeps the capability list an administrator sees at install true; code that names another loaded plugin's id, or uses reflection, still acts as it. A host that registers in code (no loader) names the owner: `Register(pack, "shop")`. A pack is JSON (`id`, `name`, `blocks`, `css`, `js`, `files` (`content` or `base64`), `publicRoutes` under `/api/qd/<plugin>/public/`), checked with the engine's rules; `Register` never throws.

- A loaded plugin must declare the capability `site-blocks` (and `visitor-scripts` for a pack with scripts) in the `Capabilities` of its entry (a closed list: `site-blocks`, `visitor-scripts`, `public-routes`, `outbound-http`; recorded at discovery, shown in the plugin list and the install plan).
- Routes: `GET /block-packs`, `GET /block-packs/{id}`, `GET /block-packs/{id}/files/{path}` (css, js, assets, fonts, screenshots; sandboxed), `POST /block-packs/{id}/disable|enable` and `PUT /block-packs/{id}/disabled` (`site:admin`; setting `disabledBlockPacks`); `site blocks list|disable|enable`, MCP `site_block_packs_list`; `GET /catalog?site=` has the pack blocks with `pack: { id, name }`.
- This server never renders: the bundle carries the packs for the client's engine, a pack's script is a script the server knows (byte for byte, under the hash of its body), and the page policy lets it run only as the registered pack has it now. Bundled theme ids are reserved before any pack registers.
- The weather plugin is the example: block `weather:forecast`, its anonymous route `GET /api/qd/weather/public/forecast` (404 while the pack is off). Behind a reverse proxy configure forwarded headers (trust proxy): without it all visitors share one limit bucket.

## Themes from the Plugin store

Themes of kind `site-theme` come from the Plugin store through the shared client of the admin plugin (the plugin service `plugin-store`: `JsonAsync`, `DownloadAsync`, `Integrity`, `Unpack`; without the admin plugin or its store every store route answers 503 `store_unavailable`, `reason: not_configured`). Routes (all `site:themes`, the trust call `site:admin`, pictures `site:read`): `GET /themes/store?page&size&q`, `GET /themes/store/pictures?name&version&file=cover|<name>`, `POST /themes/store/install { name, version?, replace?, downgrade? }`, `POST /themes/{id}/update`, `POST /themes/{id}/trust { trusted, version, integrity }`. Commands: `site themes store`, `site themes install <name>[@version] --store`, `site themes update`, `site themes trust <theme> on|off`; MCP: `site_themes_store_list`.

- The tarball is read by the one strict reader (`NpmTarball`); downloads follow at most 3 checked redirect hops, only to the store's host, the npm registry's, `downloadHosts` (and jsDelivr for pictures), over https, with no credentials or IP literals, to a checked non-private address (the store's own host excepted), never under an environment proxy; only `sha512` integrities; one store install at a time; the ids `store`, `check` and `upload` are reserved.
- The scripts of a store theme are trusted only from an https store, with `theme.scriptsReviewed === true` for exactly the installed version and the installed `js` files (the manifest's and every file under `js/`) equal to the store's `theme.scripts` by path and sha256. An administrator's decision is bound to `{version, integrity}` (409 `theme_changed`) and to the script hashes (a "yes" is dropped when an update brings other scripts, a "no" stays). The trust record holds only fields that are set: `givenBy` exists only when someone decided; `storeReviewed` is what the store said (never the server's decision); `withdrawnAt` marks a store withdrawal.
- The trust the store gave is checked at start and every 10 minutes (a definite no withdraws, an unknown answer keeps it for 7 days, a network or 5xx failure changes nothing, a later yes gives it back or grants it; an administrator's decision is never touched). Every change is audited (`site.theme.trust`).
