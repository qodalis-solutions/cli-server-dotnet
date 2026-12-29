# Qodalis.Cli.Plugin.Users.EfCore

Entity Framework Core store for the [users plugin](../users/README.md)'s API tokens. Keeps the tokens (`token create`, the Console's Tokens page, and the tokens of terminals linked with `server add`) in a database, so they survive restarts and are shared by every instance of the server. Only each token's SHA-256 is stored.

## Install

```bash
dotnet add package Qodalis.Cli.Plugin.Users.EfCore
```

## Quick Start

```csharp
using Qodalis.Cli.Plugin.Users.EfCore;

builder.Services
    .AddControllers()
    .AddCli(cli =>
    {
        cli.AddUsers();

        // Keep API tokens in PostgreSQL (any EF Core provider works)
        cli.AddEfCoreApiTokenStore(o => o.UseNpgsql(connectionString));
    });
```

The `QcliApiTokens` table is created on first use, also inside a database that already has other tables. Expired tokens are deleted when tokens are listed (they are refused anyway). A table created by 1.0.0-beta.28 or older gets the nullable `Audience` column on first use (see [Upgrading](#upgrading-from-100-beta28-or-older-the-audience-column)); its rows keep `NULL`, read as `cli`.

Token-name uniqueness (per user, case-insensitive) and the limit of 20 tokens per user are enforced in process, not by the database. Two services sharing one `QcliApiTokens` table can each pass the check at the same moment, so a user could end up with two tokens of the same name, or 21 tokens. A host that creates tokens from more than one service should create them from one of them, or add a unique index on `(UserId, Name)` in its own migration (the name check is case-insensitive, so use a case-insensitive collation where the database supports one). Several services may *validate* tokens over the shared table (for example a guard-only service that serves the public API: `o.UseGuardOnly()` in the users plugin); tokens must be *created and revoked* from one service only.

## Hosts with their own sign-in

A host that signs users in itself (`UseExternalAuth`) turns tokens on with `AllowApiTokens()`; then its users create tokens and approve terminal links, and the plugin checks each token's user in the host's user store on every use:

```csharp
cli.AddUsers(o => o.UseExternalAuth(MyAuth.AuthenticateAsync).SetUserStore<MyUserStore>().AllowApiTokens());
cli.AddEfCoreApiTokenStore(o => o.UseNpgsql(connectionString));
```

## Table names (1.0.0-beta.30)

The table is `QcliApiTokens` (cli-server-dotnet#99: `Qcli` + PascalCase, the same on the three servers). On the first start
after an upgrade the store renames the `api_tokens` of 1.0.0-beta.29 and older (unless `UpgradeSchema = false`) to the new name, with its keys and indexes, keeping the rows.
The store's options (`AddEfCoreApiTokenStore(..., o => ...)`) set the names: `TablePrefix` (default `Qcli`), `Tables["…"]` for one table, `Schema`, and
`LegacyTableNames = true` to keep the old names.

A host that maps the table in its own model (`modelBuilder.ApplyApiTokenStorageModel()`) gets the new name there too: its next
`dotnet ef migrations add` generates the `RenameTable`, or it keeps the old name with `ApplyApiTokenStorageModel("api_tokens")` and `LegacyTableNames = true`.

With the [databases plugin](../databases-efcore), the schema is a source of a database, so the Console shows it and startup applies it.

```csharp
cli.AddDatabases(d => d.AddApiTokenStoreSchema("cli", db => db.ApplyMigrationsOnStartup()));
```


## Host migrations

A host that manages its database with EF Core migrations can create the table in its own migrations instead:

```csharp
protected override void OnModelCreating(ModelBuilder modelBuilder)
{
    modelBuilder.ApplyApiTokenStorageModel();
}
```

### Upgrading from 1.0.0-beta.28 or older (the `Audience` column)

The SQL below is for a host whose migrations own the table under its old name `api_tokens`.

By default the store adds the nullable `Audience` column to an existing token table the first time it is used (`ALTER TABLE ... ADD`, with the column type the model gives the provider: `nvarchar(16)` on SQL Server, `character varying(16)` on PostgreSQL). If the app starts before the host's own migration runs, the store adds the column first. A plain `AddColumn` migration then fails with "column already exists". A host whose migrations own the table therefore picks one of these:

1. **Turn the automatic upgrade off and add the column in a migration** (recommended; works on every provider, including SQLite):

   ```csharp
   cli.AddEfCoreApiTokenStore(o => o.UseSqlServer(connectionString), o => o.UpgradeSchema = false);
   ```

   Then run `dotnet ef migrations add QcliApiTokenAudience`. Safe order: apply the migration (`dotnet ef database update`, or `Database.Migrate()` at startup before requests are served), then let the app serve requests. Until the column exists, the store refuses to work: every token operation throws an `InvalidOperationException` that names the missing `Audience` column and `UpgradeSchema`. Tokens are not read with a guessed audience. Once the migration has run, the same process recovers on the next call.

   `UpgradeSchema = false` only stops the store from altering an existing table: a **missing** token table is still created on first use (with every column), and the host's own migration that creates it would then fail. A host whose migrations create the table must therefore apply them before the first request reaches the store.

2. **Keep the automatic upgrade and write the migration idempotently**, so it succeeds whether or not the store added the column first (either order is safe). Replace the generated `AddColumn` with:

   ```csharp
   // PostgreSQL: ADD COLUMN IF NOT EXISTS
   migrationBuilder.Sql("ALTER TABLE api_tokens ADD COLUMN IF NOT EXISTS \"Audience\" character varying(16) NULL;");

   // MariaDB: ADD COLUMN IF NOT EXISTS, with backtick-quoted identifiers
   migrationBuilder.Sql("ALTER TABLE `api_tokens` ADD COLUMN IF NOT EXISTS `Audience` varchar(16) NULL;");

   // SQL Server: guarded by COL_LENGTH
   migrationBuilder.Sql("IF COL_LENGTH('api_tokens', 'Audience') IS NULL ALTER TABLE [api_tokens] ADD [Audience] nvarchar(16) NULL;");
   ```

   MySQL (unlike MariaDB) has no `ADD COLUMN IF NOT EXISTS`: check `information_schema.COLUMNS` first, or use option 1. SQLite has no conditional `ADD COLUMN`; use option 1.

Existing rows keep `NULL`, which reads as `cli`.

## Terminal commands

None of its own: it stores the API tokens of the [users plugin](../users/README.md#terminal-commands), managed with that
plugin's `token` commands. Its migrations show in `databases runs` when the
[databases plugin](../databases/README.md#terminal-commands) runs them (`AddApiTokenStoreSchema`).

## Install from the Console or in code

The package declares an entry point (`UsersEfCorePluginEntry`, plugin id `users-efcore`), so it can be installed from the Console's
plugin store (the admin plugin's server plugins, loaded at the next start) or added in code through the same entry:

```csharp
cli.AddConnection("users", "sqlite", settings: new JsonObject { ["file"] = "users.db" });
cli.AddPlugin<UsersEfCorePluginEntry>(new { connection = "users" });
```

Its settings (config provider `users-efcore` unless noted; code options are their defaults, saved settings override them):
`connection` (a SQL connection of the server: SQLite, PostgreSQL or SQL Server, with the Console's connection picker; empty: this plugin's own SQLite file in its data folder when it already exists, else the default SQL connection, else that file; `none`: the file), `tablePrefix`; loads at order 5, before the users plugin. It requires the users plugin (`Requires` `users` = `before:*`, [plugin dependencies](../../README.md#plugin-dependencies)): without it, it is `needs-dependencies`, and the plugin store installs users with it. Kept in `plugin-settings.json` and read at start. The old `dialect` and `connectionString` still work: the first start after the update runs on them, then the upgrade step turns them into a connection named after the plugin (a SQLite file becomes a `sqlite` connection; an empty string of the postgres or mssql dialect, the connection of the database-postgres or database-mssql plugin, which also bring the providers when installed from the plugin store) and removes the old keys; as code options they become a code connection with a deprecation warning. A connection of a type without an EF Core dialect (MySQL, ...) or one that does not exist lists the plugin as `needs-configuration` with `missing: settings.connection (...)`; see
[Server plugins](../../README.md#server-plugins-from-code-or-the-console).

## License

MIT


## Identity links (`QcliIdentities`)

The [identity plugin](../identity/README.md)'s links (a user's account at GitHub and the like) can live in the same database:

```csharp
cli.AddIdentity(o => o.AllowSignUp()).AddGitHub(o => { ... });
cli.AddEfCoreIdentityStore(o => o.UseNpgsql(connectionString));   // before or after AddIdentity
```

The `QcliIdentities` table is created on first use, also inside a database that already has other tables (`Id` primary key `PK_QcliIdentities`, `UserId`, `Provider` 32, `Subject` 255, `Login` 255 null, `Email` 320 null, `CreatedAt`, `LastUsedAt` as epoch milliseconds; unique indexes `IX_QcliIdentities_Provider_Subject` and `IX_QcliIdentities_UserId_Provider`, so a user has at most one link per provider). The table has **no foreign key to a users table**: the users plugin's users are in memory or in the host's own store, so this package cannot know the table. The identity plugin removes a user's links itself (`RemoveAllForUserAsync`, and a link whose user is gone is dropped at its next sign-in); a host with its own users table can add `FK_QcliIdentities_<users table>_UserId ... ON DELETE CASCADE` in its migrations.

A host that manages its database with migrations maps the table with `modelBuilder.ApplyIdentityStorageModel()`; with the databases plugin, `d.AddIdentityStoreSchema("cli")` makes it a source of a database. The plugin entry (`users-efcore`) shares its database with the identity links too.
