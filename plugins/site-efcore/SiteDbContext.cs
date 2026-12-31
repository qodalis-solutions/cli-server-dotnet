using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.Site.EfCore;

/// <summary>The site plugin's own EF Core context (<c>AddSiteEfCore(o =&gt; o.UseNpgsql(...))</c>).</summary>
public class SiteDbContext : DbContext
{
    private readonly QdEfTables _tables;

    public SiteDbContext(DbContextOptions<SiteDbContext> options) : base(options)
    {
        _tables = QdEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyQdSite(_tables.Table, _tables.Schema, SiteModelBuilderExtensions.CaseSensitiveCollationFor(Database.ProviderName));
}

/// <summary>The site tables as part of another model: a host maps them into its own <c>DbContext</c> and creates them in its own EF migrations.</summary>
public static class SiteModelBuilderExtensions
{
    /// <summary>Base names of the tables (<c>QdSiteSites</c>, … with the default prefix).</summary>
    public const string Sites = "SiteSites", Pages = "SitePages", Revisions = "SiteRevisions", Menus = "SiteMenus", Forms = "SiteForms", Submissions = "SiteSubmissions",
        Media = "SiteMedia", Versions = "SiteVersions", VersionFiles = "SiteVersionFiles", Redirects = "SiteRedirects", Datasets = "SiteDatasets", Parts = "SiteParts", Themes = "SiteThemes", ThemeFiles = "SiteThemeFiles", ActionPresses = "SiteActionPresses", ActionCounters = "SiteActionCounters";

    /// <summary>The base names of every table.</summary>
    public static readonly IReadOnlyList<string> TableBaseNames = [Sites, Pages, Revisions, Menus, Forms, Submissions, Media, Versions, VersionFiles, Redirects, Datasets, Parts, Themes, ThemeFiles, ActionPresses, ActionCounters];

    /// <summary>The name of the migration source the databases plugin runs (<c>AddSiteSchema</c>).</summary>
    public const string MigrationSource = "qd-site";

    /// <summary>A binary (case-sensitive) collation for slugs and paths on SQL Server and MySQL/MariaDB; <c>null</c> for providers that compare case-sensitively already.</summary>
    public static string? CaseSensitiveCollationFor(string? providerName) => providerName switch
    {
        not null when providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) => "Latin1_General_100_BIN2_UTF8",
        not null when providerName.Contains("MySql", StringComparison.OrdinalIgnoreCase) => "utf8mb4_bin",
        _ => null,
    };

    /// <summary>
    /// The free-text columns (rule 16b). The validated limits count code points (an emoji is one, and two UTF-16 units), SQL Server's <c>nvarchar(n)</c> counts units, so on SQL Server
    /// these are twice as wide (<c>nvarchar(max)</c> above 4000); the other providers count characters and keep the width. Columns validated as ASCII (ids, hashes, slugs, content
    /// types, language tags, paths) keep their width; the slug above all stays single width (it is indexed and case sensitive). Item collections, data set sources and key fields are free text in the reference and are doubled. A path column is never doubled, the file <c>Path</c> above all: the key <c>(VersionId, Path)</c> must
    /// stay under SQL Server's 900 bytes.
    /// </summary>
    public static readonly IReadOnlyList<(Type Entity, string Property)> CodePointColumns =
    [
        (typeof(SiteEntity), nameof(SiteEntity.Name)), (typeof(SiteEntity), nameof(SiteEntity.Title)), (typeof(SiteEntity), nameof(SiteEntity.Description)), (typeof(SiteEntity), nameof(SiteEntity.BaseUrl)),
        (typeof(SitePageEntity), nameof(SitePageEntity.Title)), (typeof(SitePageEntity), nameof(SitePageEntity.SeoTitle)), (typeof(SitePageEntity), nameof(SitePageEntity.SeoDescription)),
        (typeof(SitePageEntity), nameof(SitePageEntity.SeoCanonicalUrl)), (typeof(SitePageEntity), nameof(SitePageEntity.CreatedBy)), (typeof(SitePageEntity), nameof(SitePageEntity.UpdatedBy)),
        (typeof(SiteRevisionEntity), nameof(SiteRevisionEntity.CreatedBy)), (typeof(SiteMenuEntity), nameof(SiteMenuEntity.Name)),
        (typeof(SiteFormEntity), nameof(SiteFormEntity.Name)), (typeof(SiteFormEntity), nameof(SiteFormEntity.SubmitLabel)), (typeof(SiteFormEntity), nameof(SiteFormEntity.SuccessMessage)),
        (typeof(SiteFormEntity), nameof(SiteFormEntity.ErrorMessage)), (typeof(SiteFormEntity), nameof(SiteFormEntity.ConsentLabel)),
        (typeof(SiteMediaEntity), nameof(SiteMediaEntity.FileName)), (typeof(SiteMediaEntity), nameof(SiteMediaEntity.Alt)), (typeof(SiteMediaEntity), nameof(SiteMediaEntity.CreatedBy)),
        (typeof(SiteVersionEntity), nameof(SiteVersionEntity.Note)), (typeof(SiteVersionEntity), nameof(SiteVersionEntity.CreatedBy)), (typeof(SiteRedirectEntity), nameof(SiteRedirectEntity.ToPath)),
        (typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.Name)), (typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.Source)), (typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.KeyField)),
        (typeof(SitePageEntity), nameof(SitePageEntity.ItemCollection)),
        // Phase 4 (migration step 4 creates them at these widths; step 3 never touches them): the part name and the two names of who wrote it
        (typeof(SitePartEntity), nameof(SitePartEntity.Name)), (typeof(SitePartEntity), nameof(SitePartEntity.CreatedBy)), (typeof(SitePartEntity), nameof(SitePartEntity.UpdatedBy)),
        // Themes (migration step 7 creates them at these widths; step 3 never touches them)
        (typeof(SiteThemeEntity), nameof(SiteThemeEntity.Name)), (typeof(SiteThemeEntity), nameof(SiteThemeEntity.Author)), (typeof(SiteThemeEntity), nameof(SiteThemeEntity.Description)),
        (typeof(SiteThemeEntity), nameof(SiteThemeEntity.Package)), (typeof(SiteThemeEntity), nameof(SiteThemeEntity.InstalledBy)),
    ];

    /// <summary>
    /// The entities that exist since migration step 4: step 3 (widening) leaves them alone, because a database that reaches step 3 does not have them yet and step 4 creates them
    /// at the widths of the model. The header, footer and warnings columns are ASCII ids or JSON and are not in <see cref="CodePointColumns"/>.
    /// </summary>
    public static readonly IReadOnlyList<Type> Step4Entities = [typeof(SitePartEntity)];

    /// <summary>The entities that exist since migration step 7 (themes): step 3 leaves them alone, step 7 creates them at the widths of the model.</summary>
    public static readonly IReadOnlyList<Type> Step7Entities = [typeof(SiteThemeEntity), typeof(SiteThemeFileEntity), typeof(SiteActionPressEntity), typeof(SiteActionCounterEntity)];

    /// <summary>Tests only: builds the model with the SQL Server widths without the SQL Server provider (its package is not referenced by the tests, so a test of a missing provider stays true).</summary>
    public static readonly AsyncLocal<bool> ForceSqlServerWidths = new();

    /// <summary>True when the model is built for SQL Server (found from the annotations its conventions set).</summary>
    public static bool IsSqlServer(ModelBuilder modelBuilder) =>
        ForceSqlServerWidths.Value ||
        modelBuilder.Model.GetAnnotations().Any(a => a.Name.StartsWith("SqlServer:", StringComparison.OrdinalIgnoreCase));

    /// <summary>The collation for the provider the model is built for, found from the annotations its conventions set (SQL Server, MySQL); <c>null</c> elsewhere.</summary>
    public static string? DetectCollation(ModelBuilder modelBuilder)
    {
        var names = modelBuilder.Model.GetAnnotations().Select(a => a.Name).ToList();
        if (names.Any(n => n.StartsWith("SqlServer:", StringComparison.OrdinalIgnoreCase))) return "Latin1_General_100_BIN2_UTF8";
        if (names.Any(n => n.StartsWith("MySql:", StringComparison.OrdinalIgnoreCase) || n.StartsWith("MySQL:", StringComparison.OrdinalIgnoreCase))) return "utf8mb4_bin";
        return null;
    }

    /// <summary>Compares a column case-sensitively (MySQL's Oracle provider ignores <c>UseCollation</c>, so its own character set and collation methods are called by name).</summary>
    private static void CaseSensitive(PropertyBuilder property, string? collation)
    {
        if (collation == null) return;
        property.UseCollation(collation);
        if (!collation.StartsWith("utf8", StringComparison.OrdinalIgnoreCase)) return;
        var oracle = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => x.GetName().Name == "MySql.EntityFrameworkCore")
            ?.GetType("MySql.EntityFrameworkCore.Extensions.MySQLPropertyBuilderExtensions");
        foreach (var (name, value) in new[] { ("ForMySQLHasCharset", "utf8mb4"), ("ForMySQLHasCollation", collation) })
            oracle?.GetMethod(name, [typeof(PropertyBuilder), typeof(string)])?.Invoke(null, [property, value]);
    }

    /// <summary>
    /// Adds the site tables (<c>QdSiteSites</c>, <c>QdSitePages</c>, … unless <paramref name="table"/> names them) to <paramref name="modelBuilder"/>; call it from the host's
    /// <c>OnModelCreating</c>, and give the store the same names (<c>AddSiteEfCore&lt;THostContext&gt;(o =&gt; o.TablePrefix = …)</c>).
    /// </summary>
    /// <param name="modelBuilder">The host's model builder.</param>
    /// <param name="table">Base name → table name (default <c>Qd</c> + base name).</param>
    /// <param name="schema">The tables' schema.</param>
    /// <param name="caseSensitiveCollation">The collation of the path, slug and file path columns, which are compared case-sensitively (<c>null</c>: detected from the model's provider).</param>
    public static ModelBuilder ApplyQdSite(this ModelBuilder modelBuilder, Func<string, string>? table = null, string? schema = null, string? caseSensitiveCollation = null)
    {
        string Name(string baseName) => table?.Invoke(baseName) ?? "Qd" + baseName;
        caseSensitiveCollation ??= DetectCollation(modelBuilder);
        // widths of the Node store's column kinds: key 32, short 200, title 500, path 400, url 700, time 30
        const int ThemeKey = 40, ThemePath = 160, Key = 32, Short = 200, Title = 500, Path = 400, Url = 700, Time = 30;

        modelBuilder.Entity<SiteEntity>(e =>
        {
            e.ToTable(Name(Sites), schema);
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).HasMaxLength(Key);
            e.Property(s => s.Name).HasMaxLength(Short);
            e.Property(s => s.PathPrefix).HasMaxLength(Path);
            CaseSensitive(e.Property(s => s.PathPrefix), caseSensitiveCollation);
            e.Property(s => s.BaseUrl).HasMaxLength(Url);
            e.Property(s => s.Language).HasMaxLength(100);
            e.Property(s => s.Title).HasMaxLength(Title);
            e.Property(s => s.Description).HasMaxLength(Title);
            e.Property(s => s.LogoMediaId).HasMaxLength(Key);
            e.Property(s => s.FaviconMediaId).HasMaxLength(Key);
            e.Property(s => s.HeaderMenuId).HasMaxLength(Key);
            e.Property(s => s.FooterMenuId).HasMaxLength(Key);
            e.Property(s => s.HomePageId).HasMaxLength(Key);
            // the media folder is a path of Files: case sensitive, never doubled (migration step 6 adds it)
            e.Property(s => s.MediaFolder).HasMaxLength(Path);
            CaseSensitive(e.Property(s => s.MediaFolder), caseSensitiveCollation);
            e.Property(s => s.DataCollections);
            e.Property(s => s.Header).HasMaxLength(Key);
            e.Property(s => s.Footer).HasMaxLength(Key);
            // migration step 7: the theme of the site (the id is at most 40 characters, the version and the scheme as in the package)
            e.HasIndex(s => s.ThemeId).HasDatabaseName($"IX_{Name(Sites)}_ThemeId");
            e.Property(s => s.ThemeId).HasMaxLength(ThemeKey);
            e.Property(s => s.ThemeVersion).HasMaxLength(100);
            e.Property(s => s.ThemeScheme).HasMaxLength(ThemeKey);
            // migration step 7: the site's maintenance page and named texts (unbounded text, JSON)
            e.Property(s => s.Maintenance);
            e.Property(s => s.Texts);
            // migration step 7: the owner's own scripts and the consent banner texts (unbounded text, JSON)
            e.Property(s => s.Scripts);
            e.Property(s => s.Consent);
            // migration step 7: the actions buttons start (unbounded text, JSON)
            e.Property(s => s.Actions);
            e.Property(s => s.ActiveVersionId).HasMaxLength(Key);
            // migration step 7: what feeds the live pages changed this many times
            e.Property(s => s.SourceRevision);
            // migration step 7: a site-only host
            e.Property(s => s.IsolateHost);
            e.Property(s => s.CreatedAt).HasMaxLength(Time);
            e.Property(s => s.UpdatedAt).HasMaxLength(Time);
        });
        modelBuilder.Entity<SitePageEntity>(e =>
        {
            e.ToTable(Name(Pages), schema);
            e.HasKey(p => p.Id);
            e.HasIndex(p => new { p.SiteId, p.ParentId, p.Slug }).IsUnique();
            e.Property(p => p.Id).HasMaxLength(Key);
            e.Property(p => p.SiteId).HasMaxLength(Key);
            e.Property(p => p.ParentId).HasMaxLength(Key);
            e.Property(p => p.Slug).HasMaxLength(Short);
            CaseSensitive(e.Property(p => p.Slug), caseSensitiveCollation);
            e.Property(p => p.Title).HasMaxLength(Short);
            e.Property(p => p.Layout).HasMaxLength(Key);
            e.Property(p => p.SeoTitle).HasMaxLength(Short);
            e.Property(p => p.SeoDescription).HasMaxLength(Title);
            e.Property(p => p.SeoOgImageMediaId).HasMaxLength(Key);
            e.Property(p => p.SeoCanonicalUrl).HasMaxLength(Url);
            e.Property(p => p.Status).HasMaxLength(Key);
            e.Property(p => p.PublishedAt).HasMaxLength(Time);
            e.Property(p => p.CreatedAt).HasMaxLength(Time);
            e.Property(p => p.UpdatedAt).HasMaxLength(Time);
            e.Property(p => p.CreatedBy).HasMaxLength(Short);
            e.Property(p => p.UpdatedBy).HasMaxLength(Short);
            e.Property(p => p.Kind).HasMaxLength(Key);
            e.Property(p => p.ItemCollection).HasMaxLength(Short);
            e.Property(p => p.Header).HasMaxLength(Key);
            e.Property(p => p.Footer).HasMaxLength(Key);
        });
        modelBuilder.Entity<SiteRevisionEntity>(e =>
        {
            e.ToTable(Name(Revisions), schema);
            e.HasKey(r => new { r.PageId, r.Revision });
            e.Property(r => r.PageId).HasMaxLength(Key);
            e.Property(r => r.CreatedAt).HasMaxLength(Time);
            e.Property(r => r.CreatedBy).HasMaxLength(Short);
        });
        modelBuilder.Entity<SiteMenuEntity>(e =>
        {
            e.ToTable(Name(Menus), schema);
            e.HasKey(m => m.Id);
            e.HasIndex(m => m.SiteId);
            e.Property(m => m.Id).HasMaxLength(Key);
            e.Property(m => m.SiteId).HasMaxLength(Key);
            e.Property(m => m.Name).HasMaxLength(Short);
            e.Property(m => m.UpdatedAt).HasMaxLength(Time);
        });
        modelBuilder.Entity<SiteFormEntity>(e =>
        {
            e.ToTable(Name(Forms), schema);
            e.HasKey(f => f.Id);
            e.HasIndex(f => f.SiteId);
            e.Property(f => f.Id).HasMaxLength(Key);
            e.Property(f => f.SiteId).HasMaxLength(Key);
            e.Property(f => f.Name).HasMaxLength(Short);
            e.Property(f => f.SubmitLabel).HasMaxLength(Short);
            e.Property(f => f.SuccessMessage).HasMaxLength(Title);
            e.Property(f => f.ErrorMessage).HasMaxLength(Title);
            e.Property(f => f.ConsentLabel).HasMaxLength(Title);
            e.Property(f => f.PublicFields);
            e.Property(f => f.Moderation);
            e.Property(f => f.UpdatedAt).HasMaxLength(Time);
        });
        modelBuilder.Entity<SiteSubmissionEntity>(e =>
        {
            e.ToTable(Name(Submissions), schema);
            e.HasKey(s => s.Id);
            e.HasIndex(s => new { s.FormId, s.Status, s.CreatedAt });
            e.HasIndex(s => new { s.FormId, s.IpHash, s.CreatedAt });
            e.Property(s => s.Id).HasMaxLength(Key);
            e.Property(s => s.FormId).HasMaxLength(Key);
            e.Property(s => s.SiteId).HasMaxLength(Key);
            e.Property(s => s.CreatedAt).HasMaxLength(Time);
            e.Property(s => s.PagePath).HasMaxLength(Path);
            e.Property(s => s.IpHash).HasMaxLength(Key);
            e.Property(s => s.Status).HasMaxLength(Key);
        });
        modelBuilder.Entity<SiteMediaEntity>(e =>
        {
            e.ToTable(Name(Media), schema);
            e.HasKey(m => m.Id);
            e.HasIndex(m => new { m.SiteId, m.CreatedAt });
            // migration step 6 adds the path and etag columns and these two indexes (the same names on a new and an upgraded database)
            e.HasIndex(m => new { m.SiteId, m.Path }).IsUnique().HasDatabaseName($"UX_{Name(Media)}_SiteId_Path");
            e.HasIndex(m => m.Path).HasDatabaseName($"IX_{Name(Media)}_Path");
            e.Property(m => m.Id).HasMaxLength(Key);
            e.Property(m => m.SiteId).HasMaxLength(Key);
            e.Property(m => m.Path).HasMaxLength(Path).HasDefaultValue("");
            CaseSensitive(e.Property(m => m.Path), caseSensitiveCollation);
            e.Property(m => m.Etag).HasMaxLength(100).HasDefaultValue("");
            e.Property(m => m.FileName).HasMaxLength(Short);
            // wider than the Node store's key (32): a content type with a charset ("application/javascript; charset=utf-8") does not fit in it
            e.Property(m => m.ContentType).HasMaxLength(100);
            e.Property(m => m.Alt).HasMaxLength(Title);
            e.Property(m => m.Decorative);
            e.Property(m => m.CreatedAt).HasMaxLength(Time);
            e.Property(m => m.CreatedBy).HasMaxLength(Short);
        });
        modelBuilder.Entity<SiteVersionEntity>(e =>
        {
            e.ToTable(Name(Versions), schema);
            e.HasKey(v => v.Id);
            e.HasIndex(v => new { v.SiteId, v.Number }).IsUnique();
            e.Property(v => v.Id).HasMaxLength(Key);
            e.Property(v => v.SiteId).HasMaxLength(Key);
            e.Property(v => v.CreatedAt).HasMaxLength(Time);
            e.Property(v => v.CreatedBy).HasMaxLength(Short);
            e.Property(v => v.EngineVersion).HasMaxLength(Key);
            e.Property(v => v.Note).HasMaxLength(Title);
            e.Property(v => v.Warnings);
            e.Property(v => v.SiteRevision);
            // migration step 7: the source revision of the site the bundle was made at
            e.Property(v => v.SourceRevision);
            e.Property(v => v.ThemeId).HasMaxLength(ThemeKey);
            e.Property(v => v.ThemeVersion).HasMaxLength(100);
            // migration step 7: the outside hosts of the version's scripts and what it was built from (unbounded text, JSON)
            e.Property(v => v.ScriptHosts);
            e.Property(v => v.Meta);
        });
        modelBuilder.Entity<SiteVersionFileEntity>(e =>
        {
            e.ToTable(Name(VersionFiles), schema);
            e.HasKey(f => new { f.VersionId, f.Path });
            e.Property(f => f.VersionId).HasMaxLength(Key);
            e.Property(f => f.Path).HasMaxLength(Path);
            CaseSensitive(e.Property(f => f.Path), caseSensitiveCollation);
            e.Property(f => f.ContentType).HasMaxLength(100);
            e.Property(f => f.ETag).HasMaxLength(100);
            e.Property(f => f.Encoding).HasMaxLength(Key);
        });
        modelBuilder.Entity<SiteRedirectEntity>(e =>
        {
            e.ToTable(Name(Redirects), schema);
            e.HasKey(r => r.Id);
            e.HasIndex(r => new { r.SiteId, r.FromPath }).IsUnique();
            e.Property(r => r.Id).HasMaxLength(Key);
            e.Property(r => r.SiteId).HasMaxLength(Key);
            e.Property(r => r.FromPath).HasMaxLength(Path);
            CaseSensitive(e.Property(r => r.FromPath), caseSensitiveCollation);
            e.Property(r => r.ToPath).HasMaxLength(Url);
            e.Property(r => r.CreatedAt).HasMaxLength(Time);
        });
        modelBuilder.Entity<SiteDatasetEntity>(e =>
        {
            e.ToTable(Name(Datasets), schema);
            e.HasKey(d => d.Id);
            e.Property(d => d.Id).HasMaxLength(Key);
            e.Property(d => d.Name).HasMaxLength(Short);
            e.Property(d => d.Source).HasMaxLength(Short);
            e.Property(d => d.KeyField).HasMaxLength(Short);
            e.Property(d => d.CreatedAt).HasMaxLength(Time);
            e.Property(d => d.UpdatedAt).HasMaxLength(Time);
        });
        modelBuilder.Entity<SitePartEntity>(e =>
        {
            e.ToTable(Name(Parts), schema);
            e.HasKey(p => p.Id);
            // the same index as Node's IX_<table>_SiteId_Kind (EF's default name)
            e.HasIndex(p => new { p.SiteId, p.Kind });
            e.Property(p => p.Id).HasMaxLength(Key);
            e.Property(p => p.SiteId).HasMaxLength(Key);
            e.Property(p => p.Kind).HasMaxLength(Key);
            e.Property(p => p.Name).HasMaxLength(Short);
            e.Property(p => p.CreatedAt).HasMaxLength(Time);
            e.Property(p => p.UpdatedAt).HasMaxLength(Time);
            e.Property(p => p.CreatedBy).HasMaxLength(Short);
            e.Property(p => p.UpdatedBy).HasMaxLength(Short);
        });
        modelBuilder.Entity<SiteThemeEntity>(e =>
        {
            e.ToTable(Name(Themes), schema);
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasMaxLength(ThemeKey);
            e.Property(t => t.Version).HasMaxLength(100);
            e.Property(t => t.Name).HasMaxLength(Short);
            e.Property(t => t.Author).HasMaxLength(Short);
            e.Property(t => t.Description).HasMaxLength(Title);
            e.Property(t => t.Source).HasMaxLength(Key);
            e.Property(t => t.Package).HasMaxLength(Short);
            e.Property(t => t.Integrity).HasMaxLength(100);
            e.Property(t => t.InstalledAt).HasMaxLength(Time);
            e.Property(t => t.InstalledBy).HasMaxLength(Short);
        });
        modelBuilder.Entity<SiteActionPressEntity>(e =>
        {
            e.ToTable(Name(ActionPresses), schema);
            e.HasKey(p => p.Id);
            // the last seven days of an action are counted by this index
            e.HasIndex(p => new { p.SiteId, p.ActionId, p.At }).HasDatabaseName($"IX_{Name(ActionPresses)}_SiteId_ActionId_At");
            e.Property(p => p.Id).HasMaxLength(Key);
            e.Property(p => p.SiteId).HasMaxLength(Key);
            e.Property(p => p.ActionId).HasMaxLength(Key);
            e.Property(p => p.At).HasMaxLength(Time);
            e.Property(p => p.IpHash).HasMaxLength(Key);
        });
        modelBuilder.Entity<SiteActionCounterEntity>(e =>
        {
            e.ToTable(Name(ActionCounters), schema);
            e.HasKey(c => new { c.SiteId, c.ActionId });
            e.Property(c => c.SiteId).HasMaxLength(Key);
            e.Property(c => c.ActionId).HasMaxLength(Key);
            e.Property(c => c.LastPressedAt).HasMaxLength(Time);
            e.Property(c => c.LastRefusedAt).HasMaxLength(Time);
            e.Property(c => c.LastRefusedReason).HasMaxLength(Short);
        });
        modelBuilder.Entity<SiteThemeFileEntity>(e =>
        {
            e.ToTable(Name(ThemeFiles), schema);
            // (ThemeId, Path): 40 + 160 characters, 400 bytes on SQL Server (900 allowed); the path is case sensitive and never doubled
            e.HasKey(f => new { f.ThemeId, f.Path });
            e.Property(f => f.ThemeId).HasMaxLength(ThemeKey);
            e.Property(f => f.Path).HasMaxLength(ThemePath);
            CaseSensitive(e.Property(f => f.Path), caseSensitiveCollation);
            e.Property(f => f.ContentType).HasMaxLength(100);
            e.Property(f => f.Hash).HasMaxLength(100);
        });
        if (IsSqlServer(modelBuilder))
            foreach (var (entity, name) in CodePointColumns)
            {
                var property = modelBuilder.Entity(entity).Metadata.FindProperty(name)!;
                if (property.GetMaxLength() is { } width) modelBuilder.Entity(entity).Property(name).HasMaxLength(width * 2);
            }
        return modelBuilder;
    }
}
