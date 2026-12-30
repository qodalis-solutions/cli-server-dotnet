# Qodalis.Server.Plugin.FileSystem

Pluggable file storage abstraction for [Qodalis Server (.NET)](https://github.com/qodalis-solutions/server-dotnet). Defines the `IFileStorageProvider` interface and ships two built-in providers: in-memory and OS filesystem. Additional providers are available as separate packages.

## Install

```bash
dotnet add package Qodalis.Server.Plugin.FileSystem
```

## Quick Start

```csharp
using Qodalis.Server.Plugin.FileSystem;

builder.Services.AddControllers().AddQd(cli =>
{
    // In-memory provider (no persistence)
    qd.AddFileSystem(o => o.UseInMemory());

    // OS filesystem provider with allowed paths
    qd.AddFileSystem(o => o.UseOsFileSystem(os =>
    {
        os.AllowedPaths.Add("/tmp");
        os.AllowedPaths.Add("/data");
    }));
});
```

Only paths under an allowed root are reachable. The roots themselves cannot be deleted, moved or renamed (`403`, `FileStoragePermissionError`); their contents can. The comparison is made after path normalization and symlink resolution, so `/tmp/`, `/tmp/x/..` or a symlink pointing at a root are refused as well.

## Providers

| Provider | Package | Description |
|---|---|---|
| In-Memory | *(built-in)* | Volatile storage for testing and ephemeral use |
| OS Filesystem | *(built-in)* | Local disk with configurable path allowlisting |
| EF Core | `Qodalis.Server.Plugin.FileSystem.EfCore` | Any EF Core-compatible database |
| JSON File | `Qodalis.Server.Plugin.FileSystem.Json` | Single JSON file on disk |
| SQLite | `Qodalis.Server.Plugin.FileSystem.Sqlite` | SQLite database file |
| Amazon S3 | `Qodalis.Server.Plugin.FileSystem.S3` | S3 or S3-compatible storage |

## IFileStorageProvider Interface

All providers implement the `IFileStorageProvider` interface:

| Method | Description |
|---|---|
| `ListAsync(path)` | List files and directories |
| `ReadFileAsync(path)` | Read file content as text |
| `WriteFileAsync(path, content)` | Write text or binary content |
| `StatAsync(path)` | Get file/directory metadata |
| `MkdirAsync(path, recursive)` | Create a directory |
| `RemoveAsync(path, recursive)` | Delete a file or directory |
| `CopyAsync(src, dest)` | Copy a file or directory |
| `MoveAsync(src, dest)` | Move/rename a file or directory |
| `ExistsAsync(path)` | Check if a path exists |
| `GetDownloadStreamAsync(path)` | Open a download stream |
| `UploadFileAsync(path, content)` | Upload binary content |

## Events

`AddQd` wraps the provider in `QdEventFileStorageProvider`, which publishes `fs:changed` on the server's event bus
after every change: `{ action, path, newPath?, actor? }` with action `upload`, `mkdir`, `delete`, `write`, `move` or
`copy` (`newPath` for move and copy). The events WebSocket sends it to sockets with `files:read`. The filesystem API, the
MCP `fs_*` tools and any other caller of the registered `IFileStorageProvider` publish it, whatever the provider.

## Custom Provider

Implement `IFileStorageProvider` and assign it to the options:

```csharp
qd.AddFileSystem(o => o.Provider = new MyCustomProvider());
```

## Terminal commands

No server-side command: the web CLI drives `/api/qd/fs/*` (`files:read` for reading, `files:write` for changes on a
protected server) through [`@qodalis/cli-scp`](https://www.npmjs.com/package/@qodalis/cli-scp):

| Command | Permission | Does |
|---|---|---|
| `scp ls <server> <path>`, `scp cat <server> <path>`, `scp stat <server> <path>` | `files:read` | Lists a directory, prints a file, shows its details |
| `scp download <server> <remote> [local]` (`get`), `scp <server>:<remote> [local]` | `files:read` | Downloads into the virtual file system (`--save`: through the browser) |
| `scp upload <server> <local> <remote>` (`put`), `scp <local> <server>:<remote>` | `files:write` | Uploads from the virtual file system (`--local`: a file you pick) |
| `scp mkdir <server> <path>`, `scp rm <server> <path>` | `files:write` | Creates a directory, deletes a file |

The `ls`, `cat`, `cd`, ... commands of `@qodalis/cli-files` work on the browser's own file system, not the server's.
Allowed paths are a setting too: `config get filesystem` (core `config` command).

## Flow steps

With the flows plugin mounted and a file storage set (`AddFileSystem`), the server shares the steps `filesystem.read` (at most 1 MB, `utf8` or `base64`) and `filesystem.write` (at most 10 MB, `overwrite`) from `FilesystemFlowSteps`: they go through the same storage as the file system API, so its allowed folders and read-only rule apply (`permission_denied`); the flow must grant `files:read` / `files:write`.
## License

MIT

## HTTP API (`/api/qd/fs`)

Enabled by `AddFileSystem()`. Errors are `{ "error", "code", ...extra }`; the codes and statuses are the Node server's contract (`invalid_request`, `invalid_name`, `invalid_target`, `not_a_directory`, `is_a_directory`, `too_many_files` 400; `forbidden` 403; `not_found` 404; `exists`, `in_use` 409; `conflict` 412 with `etag`; `too_large` 413 with `limit`; `not_text` 415; `range_not_satisfiable` 416; `invalid_ticket` 401; `precondition_required` 428).

| Route | Permission | Notes |
|---|---|---|
| `GET /roots` | `files:read` | `{ items: [{ path, name, writable }] }` |
| `GET /ls?path[&page&size&q&sort&dir&kind&hidden]` | `files:read` | without `page`: `{ entries }` as before; with `page`: `{ items, total }`, folders first (`size` 1 to 100) |
| `GET /stat`, `GET /cat` | `files:read` | files carry `etag` and `mime`; `cat` sends `ETag`, 413 over `maxTextBytes`, 415 for non UTF-8 |
| `PUT /write?path` | `files:write` | JSON `{ content }` or raw bytes; needs `If-Match: "<etag>"` (412 `conflict` with the current `etag`) or `If-None-Match: *` (409 `exists`), else 428 |
| `POST /mkdir`, `/rename` | `files:write` | names follow the name rules (1 to 255 characters, no `/ \`, control characters, leading/trailing space, trailing dot) |
| `POST /move`, `/copy` | `files:write` | `{ from: [...], to, overwrite? }`, answer `{ results }` per item (200 when one worked, else the first error's status); a copy clash gets `a (2).txt` |
| `DELETE /rm?path[&recursive&force]`, `POST /rm` | `files:write` | `in_use` (409) when another plugin uses the file, unless `force`; the root `/` is `invalid_target` |
| `POST /upload` | `files:write` | the single-file form (`path` is the file's own path) or several `file` parts with `path` = folder, `conflict=fail\|replace\|rename`, `relativePath` per file; limits are counted on the streamed bytes |
| `GET/HEAD /download?path` | `files:read` | `ETag`, `Last-Modified`, `Accept-Ranges`, one `Range` (206/416), `If-None-Match` (304), `If-Range`; `inline=1` sends the sandbox headers, `attachment=1` forces a download |
| `POST /zip` | `files:read` | `{ paths, name? }`: stored entries named relative to the common folder, planned (limits, 413) before the first byte |
| `GET /search?path&q[&page&size]` | `files:read` | paged `{ items, total, truncated }` |
| `POST /usage` | `files:read` | `{ paths }` to `{ items: [{ path, usages }], warning? }` |
| `POST /ticket` | `files:read` | `{ ticket, expiresIn: 300 }`: a ticket opens `GET /download?path&ticket=&inline=1` (or `attachment=1`) in place of the sign-in, for `<img>`, `<video>` and PDF viewers |

Every route that changes something writes one audit entry (`fs.write`, `fs.upload`, `fs.mkdir`, `fs.rename`, `fs.move`, `fs.copy`, `fs.delete`), never with content.

The limits (`maxUploadBytes` 100 MiB, `maxTextBytes` 2 MiB, `maxUploadFiles` 50, `maxUploadTotalBytes` 1 GiB, `maxZipEntries` 10 000, `maxZipBytes` 1 GiB, `maxVisited` 20 000, `searchTimeoutMs` 5000) are settings of the `filesystem` config provider and are read on every request.

### For plugin authors

`IFileStorageProvider` has optional members with defaults (`RootsAsync`, `EtagAsync`, `ReadRangeAsync`, `ReadBytesAsync`, `WriteFileIfAsync`, `WriteStreamAsync`, `SearchAsync`); a storage with native conditions or ranges overrides them. The plugin services `filesystem.files` (`FileService`) and `filesystem.usage` (`FileUsageRegistry`) are shared through `QdPluginServices`: register an `IFileUsageProvider` to make deletes of the files your plugin links to ask first (`in_use`) and to follow moves and renames.
