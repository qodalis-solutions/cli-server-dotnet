using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Databases;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Site.EfCore;

/// <summary>Keeps the site plugin's data in a database through EF Core.</summary>
public static class EfCoreSiteExtensions
{
    /// <summary>
    /// Keeps the sites, pages, forms, versions and the rest in a database with the plugin's own <see cref="SiteDbContext"/> instead of in memory. The tables
    /// (<c>QdSiteSites</c>, …) are created on first use, by the databases plugin (<see cref="AddSiteSchema"/>) or by the host's migrations
    /// (<c>modelBuilder.ApplyQdSite()</c> with <c>o =&gt; o.EnsureCreated = false</c>).
    /// </summary>
    /// <param name="builder">The CLI builder.</param>
    /// <param name="configure">Configures the context's options (the provider and its connection).</param>
    /// <param name="options">The tables' names (<c>TablePrefix</c>, <c>Tables</c>, <c>Schema</c>) and <c>EnsureCreated</c>.</param>
    public static QdBuilder AddSiteEfCore(this QdBuilder builder, Action<DbContextOptionsBuilder> configure, Action<EfCoreSiteStoreOptions>? options = null)
    {
        var storeOptions = new EfCoreSiteStoreOptions();
        options?.Invoke(storeOptions);
        var tables = QdEfTables.Resolve(storeOptions, SiteModelBuilderExtensions.TableBaseNames.ToDictionary(n => n, n => QdPreviousNames.FirstGenerationTable(n)));
        builder.Services.AddDbContextFactory<SiteDbContext>(o =>
        {
            configure(o);
            o.UseQdTables(tables);
        });
        return UseStore<SiteDbContext>(builder, storeOptions);
    }

    /// <summary>
    /// Keeps the site data in the host's own <typeparamref name="TContext"/>, whose model has the site entities (<c>modelBuilder.ApplyQdSite()</c> in its
    /// <c>OnModelCreating</c>): the host's EF migrations create the tables. The context is read from the container (a factory when the host registered one,
    /// else a scoped context). Give <c>ApplyQdSite</c> the same names as <paramref name="options"/> when the defaults are changed.
    /// </summary>
    public static QdBuilder AddSiteEfCore<TContext>(this QdBuilder builder, Action<EfCoreSiteStoreOptions>? options = null) where TContext : DbContext
    {
        var storeOptions = new EfCoreSiteStoreOptions();
        options?.Invoke(storeOptions);
        return UseStore<TContext>(builder, storeOptions);
    }

    private static QdBuilder UseStore<TContext>(QdBuilder builder, EfCoreSiteStoreOptions options) where TContext : DbContext
    {
        builder.Services.RemoveAll<ISiteStore>();
        builder.Services.AddSingleton<ISiteStore>(sp => new EfCoreSiteStore<TContext>(sp, options));
        return builder.AddInstalledPlugin(typeof(EfCoreSiteStore<>).Assembly);
    }

    /// <summary>
    /// The site tables as source <c>qd-site</c> of <paramref name="database"/> in the databases plugin (registered on the store's connection when the
    /// database is not added yet): migration <c>1</c> creates the tables with the provider's SQL. Call
    /// <see cref="AddSiteEfCore(QdBuilder, Action{DbContextOptionsBuilder}, Action{EfCoreSiteStoreOptions}?)"/> too.
    /// </summary>
    public static QdDatabasesBuilder AddSiteSchema(this QdDatabasesBuilder builder, string database, Action<QdMigrationDatabaseOptions>? configure = null) =>
        builder.AddEfCoreStore<SiteDbContext>(database, SiteModelBuilderExtensions.MigrationSource, "site sites, pages, revisions, menus, forms, submissions, media, versions, redirects, data sets, parts, themes and theme files tables", configure, DynamicDataUpgrade(), WidenCodePointColumns(), PartsUpgrade(), SiteRevisionUpgrade(), MediaOnFilesUpgrade(), ThemesUpgrade());

    /// <summary>
    /// Migration <c>2</c>, dynamic data: the columns <c>DataCollections</c> (sites), <c>Kind</c> and <c>ItemCollection</c> (pages) and <c>PublicFields</c> (forms), each added only when the
    /// table lacks it, and the data sets table, created only when missing. Safe on a database of step 1 and when run again (a new database has all of it from migration 1).
    /// </summary>
    private static QdMigration DynamicDataUpgrade() => new()
    {
        Id = "2",
        Name = "Site dynamic data: page kinds, collections, public fields, data sets",
        Transaction = false,
        Up = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var db = lease.Context;
            foreach (var (entity, columns) in new (Type, string[])[]
            {
                (typeof(SiteEntity), [nameof(SiteEntity.DataCollections)]),
                (typeof(SitePageEntity), [nameof(SitePageEntity.Kind), nameof(SitePageEntity.ItemCollection)]),
                (typeof(SiteFormEntity), [nameof(SiteFormEntity.PublicFields)]),
            })
                if (db.Model.FindEntityType(entity)?.GetTableName() is { } table)
                    await QdEfStoreSchema.EnsureColumnsAsync(db, table, columns, session.CancellationToken);
            await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>(), session.CancellationToken);
        }),
        // rule 12k: drops the data sets table and the four added columns that are there (the sites, pages and forms keep every other column and all their rows)
        Down = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var model = lease.Context.Model;
            foreach (var (entity, column) in new (Type, string)[]
            {
                (typeof(SiteEntity), nameof(SiteEntity.DataCollections)), (typeof(SitePageEntity), nameof(SitePageEntity.Kind)),
                (typeof(SitePageEntity), nameof(SitePageEntity.ItemCollection)), (typeof(SiteFormEntity), nameof(SiteFormEntity.PublicFields)),
            })
                if (model.FindEntityType(entity) is { } type && type.GetTableName() is { } table
                    && await QdSqlSchema.ColumnExistsAsync(session, table, column, type.GetSchema()))
                    await session.ExecuteAsync($"ALTER TABLE {QdSqlSchema.QuoteTable(session.Dialect, table, type.GetSchema())} DROP COLUMN {QdSqlSchema.QuoteIdent(session.Dialect, column)}");
            if (model.FindEntityType(typeof(SiteDatasetEntity)) is { } datasets && datasets.GetTableName() is { } datasetTable
                && await QdSqlSchema.TableExistsAsync(session, datasetTable, datasets.GetSchema()))
                await session.ExecuteAsync($"DROP TABLE {QdSqlSchema.QuoteTable(session.Dialect, datasetTable, datasets.GetSchema())}");
        }),
    };

    /// <summary>
    /// Migration <c>3</c>, SQL Server only (nothing on the other providers): the <see cref="SiteModelBuilderExtensions.CodePointColumns"/> of a database made before they were widened
    /// become the width of the model (twice the validated limit, <c>nvarchar(max)</c> above 4000), because <c>nvarchar(n)</c> counts UTF-16 units and the limits count code points.
    /// A column is altered only when it is narrower than that, so a run again changes nothing. <c>Down</c> does nothing: narrowing a column could cut text that is there, and a
    /// wider column holds everything a narrow one did.
    /// </summary>
    private static QdMigration WidenCodePointColumns() => new()
    {
        Id = "3",
        Name = "Site SQL Server text columns hold the validated length in UTF-16 units",
        Transaction = false,
        Up = QdMigrationStep.FromCode(async session =>
        {
            if (session.Dialect != QdSqlDialects.SqlServer) return;
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            foreach (var (entity, name) in SiteModelBuilderExtensions.CodePointColumns)
            {
                // the columns of step 4 are made at their width by step 4 (a database that is at step 3 does not have them)
                // (the themes of step 7 likewise)
                if (SiteModelBuilderExtensions.Step4Entities.Contains(entity) || SiteModelBuilderExtensions.Step7Entities.Contains(entity)) continue;
                var type = lease.Context.Model.FindEntityType(entity);
                var property = type?.FindProperty(name);
                if (type?.GetTableName() is not { } table || property?.GetMaxLength() is not { } width) continue;
                var schema = type.GetSchema();
                if (!await QdSqlSchema.ColumnExistsAsync(session, table, property.GetColumnName(), schema)) continue;
                var rows = await session.QueryAsync(
                    "SELECT CHARACTER_MAXIMUM_LENGTH AS w FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME = ? AND COLUMN_NAME = ? AND TABLE_SCHEMA = COALESCE(?, SCHEMA_NAME())",
                    table, property.GetColumnName(), schema);
                // -1 is nvarchar(max)
                var current = Convert.ToInt32(rows[0]["w"], System.Globalization.CultureInfo.InvariantCulture);
                if (current == -1 || current >= width) continue;
                var size = width > 4000 ? "max" : width.ToString(System.Globalization.CultureInfo.InvariantCulture);
                await session.ExecuteAsync(
                    $"ALTER TABLE {QdSqlSchema.QuoteTable(session.Dialect, table, schema)} ALTER COLUMN {QdSqlSchema.QuoteIdent(session.Dialect, property.GetColumnName())} nvarchar({size}) {(property.IsNullable ? "NULL" : "NOT NULL")}");
            }
        }),
        Down = QdMigrationStep.FromCode(_ => Task.CompletedTask),
    };

    /// <summary>Every column a later version added to a table of an earlier one (steps 2, 4, 5, 6 and 7), by entity: what a database made by an earlier version lacks.</summary>
    private static IEnumerable<(Type Entity, string Column)> LaterColumns() =>
    [
        (typeof(SiteEntity), nameof(SiteEntity.DataCollections)), (typeof(SitePageEntity), nameof(SitePageEntity.Kind)), (typeof(SitePageEntity), nameof(SitePageEntity.ItemCollection)),
        (typeof(SiteFormEntity), nameof(SiteFormEntity.PublicFields)),
        .. Step4Columns,
        (typeof(SiteVersionEntity), nameof(SiteVersionEntity.SiteRevision)),
        (typeof(SiteEntity), nameof(SiteEntity.MediaFolder)), (typeof(SiteMediaEntity), nameof(SiteMediaEntity.Path)), (typeof(SiteMediaEntity), nameof(SiteMediaEntity.Etag)),
        .. Step7Columns,
    ];

    /// <summary>
    /// What the first use of the store does when the databases plugin did not run the migrations (as the flows and tasks stores do): after the missing tables are created, the columns of later versions are
    /// added to tables of an earlier one, the rows of media of before step 6 get their placeholder path (as step 6 does, so that the unique index on the path can be made) and the missing indexes are created.
    /// </summary>
    internal static async Task EnsureLaterColumnsAsync(DbContext db, CancellationToken ct)
    {
        foreach (var (entity, column) in LaterColumns())
            if (db.Model.FindEntityType(entity)?.GetTableName() is { } table)
                await QdEfStoreSchema.EnsureColumnsAsync(db, table, [column], ct);
        await db.Set<SiteMediaEntity>().Where(m => m.Path == "").ExecuteUpdateAsync(s => s.SetProperty(m => m.Path, m => UnlinkedFolder + m.Id + "/" + m.FileName), ct);
        await QdEfStoreSchema.EnsureIndexesAsync(db, ct);
    }

    /// <summary>The columns step 4 adds to existing tables, in the order they are added (and so dropped in reverse by <c>Down</c>): nullable, a row of before reads <c>null</c> / <c>default</c> / no warnings.</summary>
    private static readonly (Type Entity, string Column)[] Step4Columns =
    [
        (typeof(SiteEntity), nameof(SiteEntity.Header)), (typeof(SiteEntity), nameof(SiteEntity.Footer)),
        (typeof(SitePageEntity), nameof(SitePageEntity.Header)), (typeof(SitePageEntity), nameof(SitePageEntity.Footer)),
        (typeof(SiteVersionEntity), nameof(SiteVersionEntity.Warnings)),
    ];

    /// <summary>
    /// Migration <c>4</c>, Phase 4 (site parts, header and footer choices, warnings of a version): the nullable columns <c>Header</c> and <c>Footer</c> (sites, pages) and <c>Warnings</c> (versions),
    /// each added only when the table lacks it, and the table <c>QdSiteParts</c> with its index <c>IX_&lt;table&gt;_SiteId_Kind</c>, created only when missing. Re-runnable after a failure part way
    /// (what is there stays). The columns and the table are made from the model, so on SQL Server the free-text ones (<c>Name</c>, <c>CreatedBy</c>, <c>UpdatedBy</c> of a part) have the doubled
    /// widths. <c>Down</c> drops the parts table first, then the columns in the reverse order of adding (<c>Warnings</c>, the pages' <c>Footer</c> and <c>Header</c>, the sites' <c>Footer</c> and <c>Header</c>);
    /// the other columns and every row stay.
    /// </summary>
    private static QdMigration PartsUpgrade() => new()
    {
        Id = "4",
        Name = "Site parts, header and footer choices, warnings of a version",
        Transaction = false,
        Up = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var db = lease.Context;
            foreach (var (entity, column) in Step4Columns)
                if (db.Model.FindEntityType(entity)?.GetTableName() is { } table)
                    await QdEfStoreSchema.EnsureColumnsAsync(db, table, [column], session.CancellationToken);
            await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>(), session.CancellationToken);
        }),
        Down = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var model = lease.Context.Model;
            if (model.FindEntityType(typeof(SitePartEntity)) is { } parts && parts.GetTableName() is { } partsTable
                && await QdSqlSchema.TableExistsAsync(session, partsTable, parts.GetSchema()))
                await session.ExecuteAsync($"DROP TABLE {QdSqlSchema.QuoteTable(session.Dialect, partsTable, parts.GetSchema())}");
            foreach (var (entity, column) in Step4Columns.Reverse())
                if (model.FindEntityType(entity) is { } type && type.GetTableName() is { } table
                    && await QdSqlSchema.ColumnExistsAsync(session, table, column, type.GetSchema()))
                    await session.ExecuteAsync($"ALTER TABLE {QdSqlSchema.QuoteTable(session.Dialect, table, type.GetSchema())} DROP COLUMN {QdSqlSchema.QuoteIdent(session.Dialect, column)}");
        }),
    };

    /// <summary>
    /// Migration <c>5</c>, the site revision of a version (landed after step 6, so a database with 1,2,3,4,6 applied still receives it: the runner goes by the ids applied): the nullable
    /// integer column <c>SiteRevision</c> on the versions table, added only when the table lacks it (re-runnable). A version of before reads without it. <c>Down</c> drops the column when there.
    /// </summary>
    private static QdMigration SiteRevisionUpgrade() => new()
    {
        Id = "5",
        Name = "the site revision of a version",
        Transaction = false,
        Up = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var db = lease.Context;
            if (db.Model.FindEntityType(typeof(SiteVersionEntity))?.GetTableName() is { } table)
                await QdEfStoreSchema.EnsureColumnsAsync(db, table, [nameof(SiteVersionEntity.SiteRevision)], session.CancellationToken);
        }),
        Down = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            if (lease.Context.Model.FindEntityType(typeof(SiteVersionEntity)) is { } type && type.GetTableName() is { } table)
                await DropColumnAsync(session, table, type.GetSchema(), nameof(SiteVersionEntity.SiteRevision));
        }),
    };

    /// <summary>The folder of the placeholder paths step 6 gives the media rows of before the media lived in Files (<c>/.unlinked/&lt;id&gt;/&lt;FileName&gt;</c>): such a link has no file and reads as missing.</summary>
    public const string UnlinkedFolder = "/.unlinked/";

    /// <summary>
    /// Migration <c>6</c>, media on Files (the ids follow the Node store's; step <c>5</c>, the version's <c>siteRevision</c>, landed after it): <c>MediaFolder</c> (sites, nullable, no default),
    /// <c>Path</c> and <c>Etag</c> (media, <c>NOT NULL DEFAULT ''</c>, so the rows of before stay), each added only when the table lacks it; every media row whose <c>Path</c> is <c>''</c> then gets the
    /// placeholder <c>/.unlinked/&lt;Id&gt;/&lt;FileName&gt;</c> (SQLite <c>||</c>, the others <c>CONCAT</c>) and keeps the empty <c>Etag</c>; last the indexes <c>UX_&lt;table&gt;_SiteId_Path</c> (unique) and
    /// <c>IX_&lt;table&gt;_Path</c>, created when missing. Re-runnable after a failure part way. A new database has all of it from migration 1 (the model), an upgraded one ends the same.
    /// <c>Down</c> drops the two indexes, then <c>Etag</c> and <c>Path</c> (on SQL Server their default constraints first), then <c>MediaFolder</c>; the rows stay without the new columns.
    /// </summary>
    private static QdMigration MediaOnFilesUpgrade() => new()
    {
        Id = "6",
        Name = "media on Files: the path and etag of a link, the media folder of a site",
        Transaction = false,
        Up = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var db = lease.Context;
            if (db.Model.FindEntityType(typeof(SiteEntity))?.GetTableName() is { } sites)
                await QdEfStoreSchema.EnsureColumnsAsync(db, sites, [nameof(SiteEntity.MediaFolder)], session.CancellationToken);
            var media = db.Model.FindEntityType(typeof(SiteMediaEntity));
            if (media?.GetTableName() is { } table)
            {
                await QdEfStoreSchema.EnsureColumnsAsync(db, table, [nameof(SiteMediaEntity.Path), nameof(SiteMediaEntity.Etag)], session.CancellationToken);
                var t = QdSqlSchema.QuoteTable(session.Dialect, table, media.GetSchema());
                var path = QdSqlSchema.QuoteIdent(session.Dialect, nameof(SiteMediaEntity.Path));
                var id = QdSqlSchema.QuoteIdent(session.Dialect, nameof(SiteMediaEntity.Id));
                var name = QdSqlSchema.QuoteIdent(session.Dialect, nameof(SiteMediaEntity.FileName));
                var placeholder = session.Dialect == QdSqlDialects.Sqlite ? $"'{UnlinkedFolder}' || {id} || '/' || {name}" : $"CONCAT('{UnlinkedFolder}', {id}, '/', {name})";
                await session.ExecuteAsync($"UPDATE {t} SET {path} = {placeholder} WHERE {path} = ''");
            }
            await QdEfStoreSchema.EnsureIndexesAsync(db, session.CancellationToken);
        }),
        Down = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var model = lease.Context.Model;
            if (model.FindEntityType(typeof(SiteMediaEntity)) is { } media && media.GetTableName() is { } table)
            {
                var schema = media.GetSchema();
                foreach (var index in new[] { $"UX_{table}_SiteId_Path", $"IX_{table}_Path" })
                    if (await QdSqlSchema.IndexExistsAsync(session, table, index, schema))
                        await session.ExecuteAsync(session.Dialect is QdSqlDialects.SqlServer or QdSqlDialects.MySql
                            ? $"DROP INDEX {QdSqlSchema.QuoteIdent(session.Dialect, index)} ON {QdSqlSchema.QuoteTable(session.Dialect, table, schema)}"
                            : $"DROP INDEX {QdSqlSchema.QuoteTable(session.Dialect, index, schema)}");
                foreach (var column in new[] { nameof(SiteMediaEntity.Etag), nameof(SiteMediaEntity.Path) })
                    await DropColumnAsync(session, table, schema, column);
            }
            if (model.FindEntityType(typeof(SiteEntity)) is { } sites && sites.GetTableName() is { } siteTable)
                await DropColumnAsync(session, siteTable, sites.GetSchema(), nameof(SiteEntity.MediaFolder));
        }),
    };

    /// <summary>The columns step 7 adds to existing tables, in the order they are added (and so dropped in reverse by <c>Down</c>), all nullable: a row of before is on the built-in look, has no encoding, is not decorative, has moderation on, is not in maintenance, has no texts, no scripts, no consent texts and no actions, and a version has no script hosts and no recorded build, and a site and a version are at source revision 0 (a null reads as 0: the live pages of a version of before count as current), and a site is not on a site-only host (<c>IsolateHost</c>: a null reads as false).</summary>
    private static readonly (Type Entity, string Column)[] Step7Columns =
    [
        (typeof(SiteEntity), nameof(SiteEntity.ThemeId)), (typeof(SiteEntity), nameof(SiteEntity.ThemeVersion)), (typeof(SiteEntity), nameof(SiteEntity.ThemeScheme)),
        (typeof(SiteVersionEntity), nameof(SiteVersionEntity.ThemeId)), (typeof(SiteVersionEntity), nameof(SiteVersionEntity.ThemeVersion)),
        (typeof(SiteVersionFileEntity), nameof(SiteVersionFileEntity.Encoding)),
        (typeof(SiteMediaEntity), nameof(SiteMediaEntity.Decorative)),
        (typeof(SiteFormEntity), nameof(SiteFormEntity.Moderation)),
        (typeof(SiteEntity), nameof(SiteEntity.Maintenance)), (typeof(SiteEntity), nameof(SiteEntity.Texts)),
        (typeof(SiteEntity), nameof(SiteEntity.Scripts)), (typeof(SiteEntity), nameof(SiteEntity.Consent)), (typeof(SiteEntity), nameof(SiteEntity.Actions)),
        (typeof(SiteVersionEntity), nameof(SiteVersionEntity.ScriptHosts)), (typeof(SiteVersionEntity), nameof(SiteVersionEntity.Meta)),
        (typeof(SiteThemeEntity), nameof(SiteThemeEntity.Trust)),
        (typeof(SiteEntity), nameof(SiteEntity.SourceRevision)), (typeof(SiteVersionEntity), nameof(SiteVersionEntity.SourceRevision)),
        (typeof(SiteEntity), nameof(SiteEntity.IsolateHost)),
    ];

    /// <summary>
    /// Migration <c>7</c>, site themes (the ids follow the Node store's step 7, in its amended form: no <c>Archive</c> column): the tables <c>QdSiteThemes</c> and <c>QdSiteThemeFiles</c> (created
    /// only when missing), the tables <c>QdSiteActionPresses</c> (with its index on site, action and time) and <c>QdSiteActionCounters</c>, the nullable columns <c>ThemeId</c>, <c>ThemeVersion</c>, <c>ThemeScheme</c> (sites), <c>ThemeId</c>, <c>ThemeVersion</c> (versions), <c>Encoding</c> (version files),
    /// <c>Decorative</c> (media), <c>Moderation</c> (forms), <c>Trust</c> (themes: JSON text, the decision about the scripts of a theme, store or administrator; null: none; part of the table when step 7 creates it, added here when an earlier run of the step left the table without it) and, on the sites table, <c>Maintenance</c> (JSON <c>{"message"}</c>; null: off) <c>Texts</c> (JSON object of named texts; null: none), <c>Scripts</c>, <c>Consent</c> and <c>Actions</c> (JSON; null: none) and, on the versions table, <c>ScriptHosts</c> and <c>Meta</c> (JSON; null: none), each added only when the table lacks it, and the index <c>IX_&lt;sites&gt;_ThemeId</c>, created when missing. Re-runnable after a
    /// failure part way. <c>Down</c> drops the index, the columns in the reverse order of adding and the four tables (the counters, the presses, the theme files, the themes); every other column and row stays.
    /// </summary>
    private static QdMigration ThemesUpgrade() => new()
    {
        Id = "7",
        Name = "site themes: installed themes and their files, the theme of a site and of a version",
        Transaction = false,
        Up = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var db = lease.Context;
            await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>(), session.CancellationToken);
            foreach (var (entity, column) in Step7Columns)
                if (db.Model.FindEntityType(entity)?.GetTableName() is { } table)
                    await QdEfStoreSchema.EnsureColumnsAsync(db, table, [column], session.CancellationToken);
            await QdEfStoreSchema.EnsureIndexesAsync(db, session.CancellationToken);
            // the live pages of every version that exists now count as current: every site starts at source revision 0, and so does every version of before
            await db.Set<SiteEntity>().Where(s => s.SourceRevision == null).ExecuteUpdateAsync(u => u.SetProperty(s => s.SourceRevision, 0), session.CancellationToken);
            await db.Set<SiteVersionEntity>().Where(v => v.SourceRevision == null).ExecuteUpdateAsync(u => u.SetProperty(v => v.SourceRevision, 0), session.CancellationToken);
        }),
        Down = QdMigrationStep.FromCode(async session =>
        {
            await using var lease = await QdEfCoreContexts.CreateAsync<SiteDbContext>(session);
            var model = lease.Context.Model;
            if (model.FindEntityType(typeof(SiteEntity)) is { } sites && sites.GetTableName() is { } siteTable
                && await QdSqlSchema.IndexExistsAsync(session, siteTable, $"IX_{siteTable}_ThemeId", sites.GetSchema()))
                await session.ExecuteAsync(session.Dialect is QdSqlDialects.SqlServer or QdSqlDialects.MySql
                    ? $"DROP INDEX {QdSqlSchema.QuoteIdent(session.Dialect, $"IX_{siteTable}_ThemeId")} ON {QdSqlSchema.QuoteTable(session.Dialect, siteTable, sites.GetSchema())}"
                    : $"DROP INDEX {QdSqlSchema.QuoteTable(session.Dialect, $"IX_{siteTable}_ThemeId", sites.GetSchema())}");
            foreach (var (entity, column) in Step7Columns.Reverse())
                if (model.FindEntityType(entity) is { } type && type.GetTableName() is { } table)
                    await DropColumnAsync(session, table, type.GetSchema(), column);
            foreach (var entity in new[] { typeof(SiteActionCounterEntity), typeof(SiteActionPressEntity), typeof(SiteThemeFileEntity), typeof(SiteThemeEntity) })
                if (model.FindEntityType(entity) is { } type && type.GetTableName() is { } table && await QdSqlSchema.TableExistsAsync(session, table, type.GetSchema()))
                    await session.ExecuteAsync($"DROP TABLE {QdSqlSchema.QuoteTable(session.Dialect, table, type.GetSchema())}");
        }),
    };

    /// <summary>Drops a column when the table has it (on SQL Server its default constraint first).</summary>
    private static async Task DropColumnAsync(QdSqlSession session, string table, string? schema, string column)
    {
        if (!await QdSqlSchema.ColumnExistsAsync(session, table, column, schema)) return;
        var quoted = QdSqlSchema.QuoteTable(session.Dialect, table, schema);
        if (session.Dialect == QdSqlDialects.SqlServer)
            await session.ExecuteAsync(
                "DECLARE @c sysname; SELECT @c = d.name FROM sys.default_constraints d JOIN sys.columns col ON d.parent_object_id = col.object_id AND d.parent_column_id = col.column_id " +
                $"WHERE d.parent_object_id = OBJECT_ID(N'{quoted.Replace("'", "''")}') AND col.name = N'{column}'; IF @c IS NOT NULL EXEC(N'ALTER TABLE {quoted.Replace("'", "''")} DROP CONSTRAINT [' + @c + N']');");
        await session.ExecuteAsync($"ALTER TABLE {quoted} DROP COLUMN {QdSqlSchema.QuoteIdent(session.Dialect, column)}");
    }
}
