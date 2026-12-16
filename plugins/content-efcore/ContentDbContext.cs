using Microsoft.EntityFrameworkCore;
using Qodalis.Cli.Plugin.Databases.EfCore;

namespace Qodalis.Cli.Plugin.Content.EfCore;

/// <summary>The content plugin's own EF Core context (<c>AddContentEfCore(o =&gt; o.UseNpgsql(...))</c>).</summary>
public class ContentDbContext : DbContext
{
    private readonly QcliEfTables _tables;

    public ContentDbContext(DbContextOptions<ContentDbContext> options) : base(options)
    {
        _tables = QcliEfTables.Of(options);
    }

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyQcliContent(_tables.Table, _tables.Schema, ContentModelBuilderExtensions.CaseSensitiveCollationFor(Database.ProviderName));
}

/// <summary>The content tables as part of another model: a host such as RateBell maps them into its own <c>DbContext</c> and creates them in its own EF migrations.</summary>
public static class ContentModelBuilderExtensions
{
    /// <summary>Base names of the tables (<c>QcliContentArticles</c>, … with the default prefix).</summary>
    public const string Articles = "ContentArticles", Slugs = "ContentSlugs", Categories = "ContentCategories", ArticleCategories = "ContentArticleCategories",
        Tags = "ContentTags", Terms = "ContentTerms", Revisions = "ContentRevisions", Sources = "ContentSources", Comments = "ContentComments",
        Reports = "ContentReports", Settings = "ContentSettings";

    /// <summary>A binary (case-sensitive) collation for slugs and URLs on SQL Server and MySQL/MariaDB; <c>null</c> for providers that compare case-sensitively already.</summary>
    public static string? CaseSensitiveCollationFor(string? providerName) => providerName switch
    {
        not null when providerName.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) => "Latin1_General_100_BIN2_UTF8",
        not null when providerName.Contains("MySql", StringComparison.OrdinalIgnoreCase) => "utf8mb4_bin",
        _ => null,
    };

    /// <summary>The collation for the provider the model is built for, found from the annotations its conventions set (SQL Server, MySQL); <c>null</c> elsewhere.</summary>
    public static string? DetectCollation(ModelBuilder modelBuilder)
    {
        var names = modelBuilder.Model.GetAnnotations().Select(a => a.Name).ToList();
        if (names.Any(n => n.StartsWith("SqlServer:", StringComparison.OrdinalIgnoreCase))) return "Latin1_General_100_BIN2_UTF8";
        if (names.Any(n => n.StartsWith("MySql:", StringComparison.OrdinalIgnoreCase) || n.StartsWith("MySQL:", StringComparison.OrdinalIgnoreCase))) return "utf8mb4_bin";
        return null;
    }

    /// <summary>
    /// Compares a column case-sensitively. MySQL's EF providers ignore <c>UseCollation</c>, so there the column type carries the character set and a
    /// binary collation; elsewhere the collation is set on the property.
    /// </summary>
    internal static void CaseSensitive(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<string> property, int length, string? collation)
    {
        if (collation == null) return;
        if (collation.StartsWith("utf8", StringComparison.OrdinalIgnoreCase))
        {
            // Pomelo honours UseCollation; Oracle's MySql.EntityFrameworkCore ignores it and has its own ForMySQLHasCharset/ForMySQLHasCollation (called by name: the
            // package is the host's choice, not a dependency of this one)
            property.UseCollation(collation);
            var oracle = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(x => x.GetName().Name == "MySql.EntityFrameworkCore")
                ?.GetType("MySql.EntityFrameworkCore.Extensions.MySQLPropertyBuilderExtensions");
            foreach (var (name, value) in new[] { ("ForMySQLHasCharset", "utf8mb4"), ("ForMySQLHasCollation", collation) })
                oracle?.GetMethod(name, [typeof(Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder), typeof(string)])?.Invoke(null, [property, value]);
        }
        else property.UseCollation(collation);
    }

    /// <summary>The base names of every table.</summary>
    public static readonly IReadOnlyList<string> TableBaseNames =
        [Articles, Slugs, Categories, ArticleCategories, Tags, Terms, Revisions, Sources, Comments, Reports, Settings];

    /// <summary>
    /// Adds the content tables (<c>QcliContentArticles</c>, <c>QcliContentSlugs</c>, … unless <paramref name="table"/> names them) to
    /// <paramref name="modelBuilder"/>; call it from the host's <c>OnModelCreating</c>, and give the store the same names
    /// (<c>AddContentEfCore&lt;THostContext&gt;(o =&gt; o.TablePrefix = …)</c>).
    /// </summary>
    /// <param name="modelBuilder">The host's model builder.</param>
    /// <param name="table">Base name → table name (default <c>Qcli</c> + base name).</param>
    /// <param name="schema">The tables' schema.</param>
    /// <param name="caseSensitiveCollation">
    /// The collation of the slug and source URL columns, which are compared case-sensitively (<c>null</c>: the database's, right on PostgreSQL and
    /// SQLite; see <see cref="CaseSensitiveCollationFor"/> for SQL Server and MySQL).
    /// </param>
    public static ModelBuilder ApplyQcliContent(this ModelBuilder modelBuilder, Func<string, string>? table = null, string? schema = null, string? caseSensitiveCollation = null)
    {
        string Name(string baseName) => table?.Invoke(baseName) ?? "Qcli" + baseName;
        caseSensitiveCollation ??= DetectCollation(modelBuilder);

        modelBuilder.Entity<ContentArticleEntity>(e =>
        {
            e.ToTable(Name(Articles), schema);
            e.HasKey(a => a.Id);
            e.HasIndex(a => a.Slug).IsUnique();
            // a link's source URL is unique where there is one (providers allow several NULLs; SQL Server gets the filter from EF)
            e.HasIndex(a => a.SourceUrl).IsUnique();
            e.HasIndex(a => new { a.Status, a.PublishedAt });
            e.HasIndex(a => a.Language);
            e.HasIndex(a => a.SourceId);
            e.Property(a => a.Id).HasMaxLength(64);
            e.Property(a => a.Kind).HasMaxLength(16);
            e.Property(a => a.Slug).HasMaxLength(200);
            CaseSensitive(e.Property(a => a.Slug), 200, caseSensitiveCollation);
            CaseSensitive(e.Property(a => a.SourceUrl), 700, caseSensitiveCollation);
            e.Property(a => a.Title).HasMaxLength(500);
            e.Property(a => a.Excerpt).HasMaxLength(2000);
            e.Property(a => a.SourceUrl).HasMaxLength(700);
            e.Property(a => a.SourceId).HasMaxLength(64);
            e.Property(a => a.CoverUrl).HasMaxLength(700);
            e.Property(a => a.Language).HasMaxLength(35);
            e.Property(a => a.Status).HasMaxLength(16);
            e.Property(a => a.CreatedBy).HasMaxLength(256);
            e.Property(a => a.UpdatedBy).HasMaxLength(256);
            e.Property(a => a.MetaTitle).HasMaxLength(300);
            e.Property(a => a.MetaDescription).HasMaxLength(1000);
            e.Property(a => a.CanonicalUrl).HasMaxLength(700);
            e.Property(a => a.OgImageUrl).HasMaxLength(700);
            e.Property(a => a.CommentsMode).HasMaxLength(16);
            // the optimistic concurrency of an update: UPDATE ... WHERE Id = @id AND Revision = @loaded
            e.Property(a => a.Revision).IsConcurrencyToken();
        });
        modelBuilder.Entity<ContentSlugEntity>(e =>
        {
            e.ToTable(Name(Slugs), schema);
            e.HasKey(s => s.Slug);
            e.HasIndex(s => s.ArticleId);
            e.Property(s => s.Slug).HasMaxLength(200);
            CaseSensitive(e.Property(s => s.Slug), 200, caseSensitiveCollation);
            e.Property(s => s.ArticleId).HasMaxLength(64);
        });
        modelBuilder.Entity<ContentCategoryEntity>(e =>
        {
            e.ToTable(Name(Categories), schema);
            e.HasKey(c => c.Id);
            e.HasIndex(c => c.Slug).IsUnique();
            e.Property(c => c.Id).HasMaxLength(64);
            e.Property(c => c.ParentId).HasMaxLength(64);
            e.Property(c => c.Slug).HasMaxLength(200);
            e.Property(c => c.Name).HasMaxLength(100);
        });
        modelBuilder.Entity<ContentArticleCategoryEntity>(e =>
        {
            e.ToTable(Name(ArticleCategories), schema);
            e.HasKey(c => new { c.ArticleId, c.CategoryId });
            e.HasIndex(c => c.CategoryId);
            e.Property(c => c.ArticleId).HasMaxLength(64);
            e.Property(c => c.CategoryId).HasMaxLength(64);
        });
        modelBuilder.Entity<ContentTagEntity>(e =>
        {
            e.ToTable(Name(Tags), schema);
            e.HasKey(t => new { t.ArticleId, t.Tag });
            e.HasIndex(t => t.Tag);
            e.Property(t => t.ArticleId).HasMaxLength(64);
            e.Property(t => t.Tag).HasMaxLength(100);
        });
        modelBuilder.Entity<ContentTermEntity>(e =>
        {
            e.ToTable(Name(Terms), schema);
            e.HasKey(t => new { t.ArticleId, t.Taxonomy, t.Value });
            e.HasIndex(t => new { t.Taxonomy, t.Value });
            e.Property(t => t.ArticleId).HasMaxLength(64);
            e.Property(t => t.Taxonomy).HasMaxLength(50);
            e.Property(t => t.Value).HasMaxLength(200);
        });
        modelBuilder.Entity<ContentRevisionEntity>(e =>
        {
            e.ToTable(Name(Revisions), schema);
            e.HasKey(r => new { r.ArticleId, r.Revision });
            e.Property(r => r.ArticleId).HasMaxLength(64);
            e.Property(r => r.CreatedBy).HasMaxLength(256);
        });
        modelBuilder.Entity<ContentSourceEntity>(e =>
        {
            e.ToTable(Name(Sources), schema);
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).HasMaxLength(64);
            e.Property(s => s.Name).HasMaxLength(100);
            e.Property(s => s.FeedUrl).HasMaxLength(2000);
            e.Property(s => s.Language).HasMaxLength(35);
            e.Property(s => s.LastError).HasMaxLength(2000);
            e.Property(s => s.ShortName).HasMaxLength(32);
            e.Property(s => s.Color).HasMaxLength(7);
            e.Property(s => s.Website).HasMaxLength(300);
            e.Property(s => s.Group).HasColumnName("GroupKey").HasMaxLength(64);
        });
        modelBuilder.Entity<ContentCommentEntity>(e =>
        {
            e.ToTable(Name(Comments), schema);
            e.HasKey(c => c.Id);
            e.HasIndex(c => new { c.ArticleId, c.Status, c.CreatedAt });
            e.HasIndex(c => new { c.Status, c.CreatedAt });
            e.HasIndex(c => new { c.Ip, c.CreatedAt });
            e.Property(c => c.Id).HasMaxLength(64);
            e.Property(c => c.ArticleId).HasMaxLength(64);
            e.Property(c => c.ParentId).HasMaxLength(64);
            e.Property(c => c.AuthorUserId).HasMaxLength(128);
            e.Property(c => c.AuthorName).HasMaxLength(100);
            e.Property(c => c.AuthorEmail).HasMaxLength(320);
            e.Property(c => c.Status).HasMaxLength(16);
            e.Property(c => c.Ip).HasMaxLength(64);
        });
        modelBuilder.Entity<ContentReportEntity>(e =>
        {
            e.ToTable(Name(Reports), schema);
            e.HasKey(r => r.Id);
            e.HasIndex(r => r.CommentId);
            e.HasIndex(r => new { r.CommentId, r.ReporterKey }).IsUnique();
            e.HasIndex(r => new { r.ReporterKey, r.CreatedAt });
            e.Property(r => r.ReporterKey).HasMaxLength(160);
            e.Property(r => r.Id).HasMaxLength(64);
            e.Property(r => r.CommentId).HasMaxLength(64);
            e.Property(r => r.Reason).HasMaxLength(500);
            e.Property(r => r.ReporterUserId).HasMaxLength(128);
        });
        modelBuilder.Entity<ContentSettingEntity>(e =>
        {
            e.ToTable(Name(Settings), schema);
            e.HasKey(s => s.Key);
            e.Property(s => s.Key).HasMaxLength(100);
        });
        return modelBuilder;
    }
}
