# Qodalis.Cli.Plugin.Docs

Docs plugin for the Qodalis CLI Server: markdown guides from folders or code, with front matter and variables, served
as JSON. The portal plugin shows them as the portal site's guides; any other client can read them too.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Docs
```

## Quick start

```csharp
using Qodalis.Cli.Plugin.Docs;

builder.Services.AddControllers().AddCli(cli => cli.AddDocs(o =>
{
    o.Name = "RateBell API";
    o.BaseUrl = "https://api.ratebell.app";
    o.Variables["support"] = "help@ratebell.app";
    o.AddFolder("docs");                               // relative to the content root
    o.AddPage("errors", "# Errors\nEvery error is `{ \"error\": \"…\" }`.");
}));

var app = builder.Build();
app.UseRouting();
app.UseQodalisDocs(); // reads the folders now
app.MapControllers();
```

## Options

| Option | Default | Description |
|---|---|---|
| `BasePath` | `/qcli/docs` | Where the pages are served; starts with `/`, no trailing `/`, not `/` (else `invalid docs base path: <path>`) |
| `Title` | `Guides` | The guides section's label on the portal |
| `Name` | `Documentation` | The built-in variable `{{ name }}` |
| `BaseUrl` | the request's `scheme://host[pathBase]` | The built-in variable `{{ baseUrl }}` (no trailing slash). **Set it in production**: otherwise the request's `Host` header ends up in the pages |
| `Variables` | empty | The host's variables, e.g. `o.Variables["support"] = "help@ratebell.app"` |
| `AddFolder(path)` | | Every `*.md` file directly in the folder |
| `AddPage(slug, markdown)` | | A page from code |

## Routes

| Route | Answer |
|---|---|
| `GET <BasePath>/pages` | 200, `Cache-Control: no-cache`: `[ { "slug", "title", "group", "order" } ]` in page order |
| `GET <BasePath>/pages/<slug>` | 200, `Cache-Control: no-cache`: `{ "slug", "title", "group", "order", "markdown" }` |
| unknown or invalid slug | 404 `{ "error": "page not found" }` |
| a request path base starting with `//` or `/\`, or holding whitespace or a control character | 400 `{ "error": "invalid path base" }` (`{{ baseUrl }}` carries the path base) |

`HEAD` too. No sign-in; credentials are ignored. Page order: `order`, then `title` (case-insensitive), then `slug`.

## Terminal commands

`docs`, registered by `cli.AddDocs(...)`. The pages are public, so the command needs no permission beyond
`commands:execute` on a protected server. `{{ baseUrl }}` is `DocsOptions.BaseUrl`, else empty (links relative to the
server root): a command has no request to take the host from. The routes and the command share the pages and their
views (`DocsPages`).

| Command | Permission | Does |
|---|---|---|
| `docs`, `docs list [--group <group>] [--json]` | none | Slug and title of every page, by group, in page order (`GET /pages`) |
| `docs read <slug> [--json]` (`show`, `cat`) | none | The page's markdown with the variables replaced, its title as a heading unless the page starts with one (`GET /pages/{slug}`) |

`docs list` writes one table Group, Slug, Title (the groups in page order); in the web terminal each row opens
`docs read <slug>`. `docs read` writes the page as a markdown code block. As plain text (MCP, older clients):

```text
$ docs
Group | Slug | Title
Guides | getting-started | Getting started with RateBell API
Guides | auth | Authentication
Reference | errors | Errors

$ docs read auth
# Authentication

Send `Authorization: Bearer <token>` with every request.
```

A missing, unknown or extra slug and `--group` without a name are errors (exit code 1). `--json` is unchanged.

## Pages

- **Folders**: every `*.md` file directly in the folder (no subfolders; names starting with `.` or `_` are ignored).
  The slug is the file name without `.md`, lower-cased, and must match `^[a-z0-9][a-z0-9-]*$`. `index` is the
  guides' home page. Folders are read once, when `UseQodalisDocs()` runs.
- **Front matter**: only when the first line is exactly `---`, up to the next line that is exactly `---` (without one,
  the whole file is the body). Each line is `key: value`; the keys are `title`, `group` and `order` (others are
  ignored), a value in matching `"…"` or `'…'` is unquoted, and `order` is an integer. The front matter is removed
  from `markdown`.
- **Defaults**: `title` = the first body line starting with `# `, else the slug; `group` = `Guides`; `order` = `0`.
- **Variables**: `{{ key }}` in titles and markdown, replaced per request; unknown keys are left as written.

```markdown
---
title: Authentication
group: Basics
order: 2
---
Send `Authorization: Bearer <token>` to {{ baseUrl }}/v1/rates. Questions: {{ support }}.
```

## Startup errors

`ArgumentException` with one of: `invalid docs page slug: <slug>`, `invalid docs page name: <file name>`,
`duplicate docs page: <slug>`, `docs folder not found: <path>`, `invalid order in docs page: <slug>`,
`invalid docs variable: <key>`, `docs variable is built in: <key>` (`baseUrl`, `name`), `invalid docs base path: <path>`.

## Install from the Console or in code

The package declares an entry point (`DocsPluginEntry`, plugin id `docs`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<DocsPluginEntry>(new { folder = "guides", basePath = "/help" });
```

Its settings (config provider `docs` unless noted; code options are their defaults, saved settings override them):
`folder` (relative to `<data dir>/plugin-data/docs`, default `pages`), `basePath`, `title`, `name`; served without `UseQodalisDocs()` (do not call it too). A required setting without a value lists the plugin as `needs-configuration` with `missing`; see
[Server plugins](../../README.md#server-plugins-from-code-or-the-console).

## License

MIT
