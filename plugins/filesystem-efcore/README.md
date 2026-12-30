# Qodalis.Server.Plugin.FileSystem.EfCore

Entity Framework Core persistence provider for [Qodalis Server (.NET)](https://github.com/qodalis-solutions/server-dotnet) file storage. Stores the virtual filesystem in any EF Core-compatible database (SQL Server, PostgreSQL, MySQL, SQLite, etc.).

## Install

```bash
dotnet add package Qodalis.Server.Plugin.FileSystem.EfCore
```

## Quick Start

```csharp
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Plugin.FileSystem.EfCore;

var efOptions = new DbContextOptionsBuilder<FileStorageDbContext>()
    .UseSqlServer("Server=localhost;Database=MyDb;...")
    .Options;

builder.Services.AddControllers().AddQd(cli =>
{
    qd.AddFileSystem(o => o.UseEfCore(efOptions));
});
```

The `FileStorageDbContext` schema is created automatically on first use via `Database.EnsureCreated()`.

## Table names (1.0.0-beta.30)

The table is `QdFiles` (server-dotnet#99). The first start after an upgrade renames the `files` table of
1.0.0-beta.29 and older, keeping the files; `o.UseEfCore(efOptions, t => t.LegacyTableNames = true)` keeps the old
name, `TablePrefix`, `Tables["Files"]` and `Schema` set others.

## Dependencies

- `Qodalis.Server.Plugin.FileSystem`
- `Microsoft.EntityFrameworkCore` 8.0
- `Microsoft.EntityFrameworkCore.Relational` 8.0

## Terminal commands

None of its own: the storage is reached through the [filesystem plugin](../filesystem/README.md#terminal-commands)
(`scp` in the web CLI).

## Install from the Console or in code

The package declares an entry point (`FileSystemEfCorePluginEntry`, plugin id `filesystem-efcore`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
qd.AddConnection("files", "sqlite", settings: new JsonObject { ["file"] = "files.db" });
qd.AddPlugin<FileSystemEfCorePluginEntry>(new { connection = "files" });
```

Its settings (config provider `filesystem-efcore` unless noted; code options are their defaults, saved settings override them):
`connection` (a SQL connection of the server: SQLite, PostgreSQL or SQL Server, with the Console's connection picker; empty: this plugin's own SQLite file in its data folder when it already exists, else the default SQL connection, else that file; `none`: the file), `tablePrefix`, `readOnly` (default true); kept in `plugin-settings.json` and read at start. The old `dialect` and `connectionString` still work: the first start after the update runs on them, then the upgrade step turns them into a connection named after the plugin (a SQLite file becomes a `sqlite` connection; an empty string of the postgres or mssql dialect, the connection of the database-postgres or database-mssql plugin) and removes the old keys; as code options they become a code connection with a deprecation warning. A connection of a type without an EF Core dialect (MySQL, ...) or one that does not exist lists the plugin as `needs-configuration` with `missing: settings.connection (...)`; see
[Server plugins](../../README.md#server-plugins-from-code-or-the-console).

Paths are compared exactly: on SQL Server (`Latin1_General_100_BIN2_UTF8`) and MySQL (`utf8mb4_bin`) the `Path` and `ParentPath` columns have a binary collation, so `/Docs` and `/docs` are two entries (their default collations ignore case). A table of an earlier release is altered by the provider on first use, and by step 2 of the databases plugin's source `qd-filesystem-efcore` (`AddFilesystemSchema`; its `Down` gives the columns the database's collation back). The same step makes the generation of the database (table `QdFilesMeta`), which is part of every etag (`<generation>-<id>-<revision>`), so a database made again never repeats an etag.

## License

MIT
