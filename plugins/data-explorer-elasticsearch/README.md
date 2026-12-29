# Qodalis.Cli.Plugin.DataExplorer.Elasticsearch

Elasticsearch data explorer provider for [Qodalis CLI Server (.NET)](https://github.com/qodalis-solutions/cli-server-dotnet). Enables querying Elasticsearch clusters through the Data Explorer UI using REST-style queries, search DSL, cat APIs, and index mappings.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.DataExplorer.Elasticsearch
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.DataExplorer.Elasticsearch;

builder.Services.AddControllers().AddCli(cli =>
{
    cli.AddDataExplorerElasticsearch("http://localhost:9200", o =>
    {
        o.Name = "my-cluster";
        o.Description = "Production Elasticsearch cluster";
    });
});
```

## Query Format

Queries follow the Elasticsearch REST API format. The first line specifies the HTTP method and path, followed by an optional JSON body:

```
GET /my-index/_search
{
  "query": { "match_all": {} },
  "size": 10
}
```

## Workbench

The integration tests in `tests/Qodalis.Cli.Tests.RealDatabases` run it against a real Elasticsearch (`DX_IT_ELASTICSEARCH`).

| Capability | Value |
|---|---|
| Objects | indices (`type: index`, the health as `subtype`, the document count as `rows`) |
| Browse | by page (`from`/`size`), sort yes |
| Count | yes, exact (`_count`) |
| Explain | yes, for a `_search` request |
| Cancel | `request` (the HTTP request is closed, which makes the cluster stop the search) |

- **Objects.** `_cat/indices` (open indices, without the dot-indices), filtered by `q` (case-insensitive substring), sorted by name and paged, with a total. Aliases are listed in describe.
- **Describe.** Fields from `_mapping`, flattened with dots (objects, nested properties, multi-fields as `name.keyword`), `_id` first as the primary key. Properties: documents, store size, primary shards, replicas, health, status (`_cat/indices`), aliases (`_alias`), creation date (`_settings`). A call that fails leaves its properties out.
- **Browse.** `POST /<index>/_search` with `from`, `size`, `track_total_hits`, the sort and `match_all`. The default order is `_doc`. A sort field must be in the mapping; a `text` field sorts by its `.keyword` sub-field and has no sort without one. Columns are `_id` then the top-level `_source` keys; objects stay objects.
- **The 10,000 limit.** Elasticsearch reads `from + size` at most 10,000 documents; a page past it is refused with "Elasticsearch pages stop at 10,000 documents. Write a query with a filter or use search_after."
- **Explain.** The `query` of a `_search` request goes to `GET /<index>/_validate/query?explain=true&rewrite=true`; the plan is one text line per index. Another request is refused.
- **Export.** A `_search` request is streamed in chunks of 500 hits with `search_after` on a point in time (`_shard_doc` as the tiebreaker; the point in time is closed at the end), falling back to `from`/`size` up to 10,000 documents when the cluster gives none or the request has URL parameters. The columns are those of the first chunk. Any other request is one execute.
- **Timeouts.** Every request carries the source's timeout (the request is closed when it passes, answered as `errorCode: "timeout"`); a `_search` without `size` gets the row cap as its `size` and one without `timeout` the source's timeout as its `timeout`.
- **Values.** Integers beyond 2^53 (a `long` field) are `bigint`: their digits in a string, named by `columnTypes`; an answer that is no table is one `response` cell holding the text the engine sent; hits and aggregations of a search are two result sets (`hits`, `aggregations`).
- **Bounds and refusals.** A request path with a `.` or `..` segment (also percent-encoded) is refused, an explicit `size` above the row cap is lowered to the cap plus one, the client buffers at most 64 MiB of an answer, an export drops `scroll` and `aggs`, and the marker that carries a `long` beyond 2^53 through the parser is random for every answer (a stored text that looks like it stays text). Error messages are scrubbed of credentials.
- **Index names** are percent-encoded in every path the provider builds. A `user:password@` in the node URL is sent as basic authentication.

## Dependencies

- `Elastic.Clients.Elasticsearch`

## Terminal commands

None of its own: the provider is queried through the [data explorer](../../README.md#data-explorer-sources)
(`data-explorer` in the web CLI).

## Install from the Console or in code

The package declares an entry point (`ElasticsearchPluginEntry`, plugin id `data-explorer-elasticsearch`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddPlugin<ElasticsearchPluginEntry>();
```

It registers the source type `elasticsearch` and a connection tester for `elasticsearch` connections, and has no settings of its own: a source is made in the Console (Data explorer, Sources) or with
`data sources add <name> --connection <connection>` and names a **connection** (Connections page, `connections add`), which holds the address and the credential; the source holds neither
(read-only unless `--read-write`, `--max-rows`, `--timeout`). `data sources types|list|set|rm` manage them and `POST /api/qcli/data-explorer/admin/sources` is the same API (permission
`data:admin`). Order Source (70), after the data explorer entry; see [Server plugins](../../README.md#server-plugins-from-code-or-the-console).

The one source the older settings of this plugin described (Elasticsearch) is converted once, at the first start, into a connection and a stored source of the same name. Options given in code
(`cli.AddPlugin<ElasticsearchPluginEntry>(new { ... })`) still work: they become a connection of origin `code` and a read-only source of origin `code`, with a deprecation warning; declare a connection with
`cli.AddConnection(...)` instead.

Access (Elasticsearch, no diagram): `DescribeAccessAsync` reads `_security/_authenticate` and, for the listed indices and some cluster privileges, `_security/user/_has_privileges`. A cluster without security (400, 404 or 405 from `_authenticate`) is named `(security disabled)` and may do everything. `read` is `all` when `read` holds on every listed index, `some` on part; `write` follows `write` the same way; `ddl` is `yes` with `create_index`, `delete_index` or `manage` on an index or `manage` on the cluster; `admin` is `yes` with the cluster privileges `all`, `manage` or `manage_security`; the `superuser` role is everything.

## License

MIT
