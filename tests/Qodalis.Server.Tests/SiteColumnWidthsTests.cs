using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Site.EfCore;

namespace Qodalis.Server.Tests;

/// <summary>
/// Rule 13c: no column is narrower than what the service validates or writes into it. SQLite ignores a length, so the SQL of PostgreSQL, SQL Server and MySQL would be the first to
/// refuse a value (the ETag, 34 characters, once met a 32-wide column); the model's <c>MaxLength</c> of each column is checked against the limit of its validation here.
/// </summary>
public class SiteColumnWidthsTests
{
    // (entity, property, the longest value the service can write)
    public static TheoryData<Type, string, int> Limits => new()
    {
        // identifiers: ULIDs (26), data set ids (1-32), hashes (32 hex)
        { typeof(SiteEntity), nameof(SiteEntity.Id), 32 }, { typeof(SitePageEntity), nameof(SitePageEntity.Id), 32 }, { typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.Id), 32 },
        { typeof(SiteSubmissionEntity), nameof(SiteSubmissionEntity.IpHash), 32 }, { typeof(SiteSubmissionEntity), nameof(SiteSubmissionEntity.FormId), 26 },
        { typeof(SiteVersionEntity), nameof(SiteVersionEntity.SiteId), 26 }, { typeof(SiteVersionFileEntity), nameof(SiteVersionFileEntity.VersionId), 26 },
        // sites
        { typeof(SiteEntity), nameof(SiteEntity.Name), 200 }, { typeof(SiteEntity), nameof(SiteEntity.PathPrefix), 200 }, { typeof(SiteEntity), nameof(SiteEntity.BaseUrl), 500 },
        { typeof(SiteEntity), nameof(SiteEntity.Language), 35 }, { typeof(SiteEntity), nameof(SiteEntity.Title), 200 }, { typeof(SiteEntity), nameof(SiteEntity.Description), 500 },
        { typeof(SiteEntity), nameof(SiteEntity.CreatedAt), 24 }, { typeof(SiteEntity), nameof(SiteEntity.UpdatedAt), 24 },
        // pages
        { typeof(SitePageEntity), nameof(SitePageEntity.Slug), 100 }, { typeof(SitePageEntity), nameof(SitePageEntity.Title), 200 }, { typeof(SitePageEntity), nameof(SitePageEntity.SeoTitle), 200 },
        { typeof(SitePageEntity), nameof(SitePageEntity.SeoDescription), 500 }, { typeof(SitePageEntity), nameof(SitePageEntity.SeoCanonicalUrl), 700 },
        { typeof(SitePageEntity), nameof(SitePageEntity.ItemCollection), 100 }, { typeof(SitePageEntity), nameof(SitePageEntity.CreatedBy), 200 }, { typeof(SitePageEntity), nameof(SitePageEntity.UpdatedBy), 200 },
        { typeof(SitePageEntity), nameof(SitePageEntity.Layout), 7 }, { typeof(SitePageEntity), nameof(SitePageEntity.Status), 9 }, { typeof(SitePageEntity), nameof(SitePageEntity.Kind), 4 },
        { typeof(SiteRevisionEntity), nameof(SiteRevisionEntity.CreatedBy), 200 },
        // menus, forms, submissions
        { typeof(SiteMenuEntity), nameof(SiteMenuEntity.Name), 100 }, { typeof(SiteFormEntity), nameof(SiteFormEntity.Name), 100 }, { typeof(SiteFormEntity), nameof(SiteFormEntity.SubmitLabel), 60 },
        { typeof(SiteFormEntity), nameof(SiteFormEntity.SuccessMessage), 500 }, { typeof(SiteFormEntity), nameof(SiteFormEntity.ErrorMessage), 500 }, { typeof(SiteFormEntity), nameof(SiteFormEntity.ConsentLabel), 300 },
        { typeof(SiteSubmissionEntity), nameof(SiteSubmissionEntity.PagePath), 400 }, { typeof(SiteSubmissionEntity), nameof(SiteSubmissionEntity.Status), 8 },
        // media
        { typeof(SiteMediaEntity), nameof(SiteMediaEntity.FileName), 100 }, { typeof(SiteMediaEntity), nameof(SiteMediaEntity.ContentType), 100 }, { typeof(SiteMediaEntity), nameof(SiteMediaEntity.Alt), 500 },
        { typeof(SiteMediaEntity), nameof(SiteMediaEntity.CreatedBy), 200 },
        // versions: a content type is the path's with charset (never longer than 100 for a claimed one, which is ignored), an ETag is a quote, 32 hex and a quote
        { typeof(SiteVersionEntity), nameof(SiteVersionEntity.Note), 500 }, { typeof(SiteVersionEntity), nameof(SiteVersionEntity.CreatedBy), 200 }, { typeof(SiteVersionEntity), nameof(SiteVersionEntity.EngineVersion), 32 },
        { typeof(SiteVersionFileEntity), nameof(SiteVersionFileEntity.Path), 400 }, { typeof(SiteVersionFileEntity), nameof(SiteVersionFileEntity.ContentType), 100 },
        { typeof(SiteVersionFileEntity), nameof(SiteVersionFileEntity.ETag), 34 },
        // redirects
        { typeof(SiteRedirectEntity), nameof(SiteRedirectEntity.FromPath), 400 }, { typeof(SiteRedirectEntity), nameof(SiteRedirectEntity.ToPath), 700 },
        // data sets
        { typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.Name), 100 }, { typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.Source), 100 }, { typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.KeyField), 64 },
    };

    private static IModel Model()
    {
        using var db = new SiteDbContext(new DbContextOptionsBuilder<SiteDbContext>().UseSqlite("Data Source=:memory:").Options);
        return db.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>().Model;
    }

    [Theory]
    [MemberData(nameof(Limits))]
    public void A_column_is_as_wide_as_the_longest_value_the_service_writes_into_it(Type entity, string property, int limit)
    {
        var column = Model().FindEntityType(entity)!.FindProperty(property)!;
        Assert.True(column.GetMaxLength() >= limit, $"{entity.Name}.{property} is {column.GetMaxLength()} wide, a value of {limit} characters is written into it");
    }

    [Fact]
    public void Every_text_column_without_a_width_is_a_text_the_service_writes_whole()
    {
        var unbounded = Model().GetEntityTypes().SelectMany(t => t.GetProperties().Where(p => p.ClrType == typeof(string) && p.GetMaxLength() == null).Select(p => $"{t.ClrType.Name}.{p.Name}"))
            .Order(StringComparer.Ordinal).ToList();
        // JSON values, documents, file content and queries: unbounded text on purpose; anything else gets a width
        var expected = new[]
        {
            "SiteDatasetEntity.Fields", "SiteDatasetEntity.Query", "SiteEntity.DataCollections", "SiteEntity.FooterText", "SiteEntity.Hosts", "SiteEntity.Theme", "SiteFormEntity.Fields",
            "SiteFormEntity.PublicFields", "SiteMenuEntity.Items", "SitePageEntity.Document", "SiteRevisionEntity.Snapshot", "SiteSubmissionEntity.Data", "SiteVersionEntity.Routes",
            "SiteVersionFileEntity.Content",
        }.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, unbounded);
    }

    [Fact]
    public void The_etag_the_service_stores_fits_its_column()
    {
        var etag = $"\"{SiteBundles.Sha256("x")[..32]}\"";
        Assert.Equal(34, etag.Length);
        Assert.True(Model().FindEntityType(typeof(SiteVersionFileEntity))!.FindProperty(nameof(SiteVersionFileEntity.ETag))!.GetMaxLength() >= etag.Length);
    }

    private static IModel SqlServerModel()
    {
        // nothing connects: the model and the script are built from the provider's conventions only
        using var db = new SiteDbContext(new DbContextOptionsBuilder<SiteDbContext>().UseSqlServer("Server=localhost;Database=none;User Id=x;Password=x;TrustServerCertificate=true").Options);
        return db.GetService<Microsoft.EntityFrameworkCore.Metadata.IDesignTimeModel>().Model;
    }

    // 16b: nvarchar(n) counts UTF-16 units, the validated limits count code points, so a text column is 2 x the limit wide on SQL Server
    public static TheoryData<Type, string, int> CodePointLimits => new()
    {
        { typeof(SiteEntity), nameof(SiteEntity.Name), 200 }, { typeof(SiteEntity), nameof(SiteEntity.Title), 200 }, { typeof(SiteEntity), nameof(SiteEntity.Description), 500 },
        { typeof(SiteEntity), nameof(SiteEntity.BaseUrl), 500 }, { typeof(SitePageEntity), nameof(SitePageEntity.Title), 200 }, { typeof(SitePageEntity), nameof(SitePageEntity.SeoTitle), 200 },
        { typeof(SitePageEntity), nameof(SitePageEntity.SeoDescription), 500 }, { typeof(SitePageEntity), nameof(SitePageEntity.SeoCanonicalUrl), 700 },
        { typeof(SiteFormEntity), nameof(SiteFormEntity.SuccessMessage), 500 }, { typeof(SiteFormEntity), nameof(SiteFormEntity.ErrorMessage), 500 }, { typeof(SiteFormEntity), nameof(SiteFormEntity.ConsentLabel), 300 },
        { typeof(SiteFormEntity), nameof(SiteFormEntity.SubmitLabel), 60 }, { typeof(SiteFormEntity), nameof(SiteFormEntity.Name), 100 }, { typeof(SiteMenuEntity), nameof(SiteMenuEntity.Name), 100 },
        { typeof(SiteMediaEntity), nameof(SiteMediaEntity.Alt), 500 }, { typeof(SiteMediaEntity), nameof(SiteMediaEntity.FileName), 100 }, { typeof(SiteVersionEntity), nameof(SiteVersionEntity.Note), 500 },
        { typeof(SiteRedirectEntity), nameof(SiteRedirectEntity.ToPath), 700 }, { typeof(SitePageEntity), nameof(SitePageEntity.Slug), 100 }, { typeof(SitePageEntity), nameof(SitePageEntity.ItemCollection), 100 },
        { typeof(SiteEntity), nameof(SiteEntity.PathPrefix), 200 }, { typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.Name), 100 }, { typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.Source), 100 },
        { typeof(SiteDatasetEntity), nameof(SiteDatasetEntity.KeyField), 64 },
    };

    [Theory]
    [MemberData(nameof(CodePointLimits))]
    public void On_SQL_Server_a_column_is_twice_as_wide_as_its_code_point_limit(Type entity, string property, int limit)
    {
        var width = SqlServerModel().FindEntityType(entity)!.FindProperty(property)!.GetMaxLength();
        Assert.True(width >= 2 * limit, $"{entity.Name}.{property} is {width} wide on SQL Server, {limit} code points need {2 * limit}");
    }

    [Fact]
    public void The_other_providers_keep_their_widths_and_SQL_Server_widens_only_the_code_point_columns()
    {
        var sqlite = Model();
        var mssql = SqlServerModel();
        var widened = new List<string>();
        foreach (var type in sqlite.GetEntityTypes())
            foreach (var property in type.GetProperties().Where(p => p.ClrType == typeof(string)))
                if (mssql.FindEntityType(type.ClrType)!.FindProperty(property.Name)!.GetMaxLength() != property.GetMaxLength()) widened.Add($"{type.ClrType.Name}.{property.Name}");
        Assert.Equal(SiteModelBuilderExtensions.CodePointColumns.Select(c => $"{c.Entity.Name}.{c.Property}").Order(StringComparer.Ordinal), widened.Order(StringComparer.Ordinal));
        Assert.Equal(200, sqlite.FindEntityType(typeof(SiteEntity))!.FindProperty(nameof(SiteEntity.Name))!.GetMaxLength());
    }

    [Fact]
    public void The_SQL_Server_create_script_holds_the_wide_columns()
    {
        using var db = new SiteDbContext(new DbContextOptionsBuilder<SiteDbContext>().UseSqlServer("Server=localhost;Database=none;User Id=x;Password=x").Options);
        var script = db.Database.GenerateCreateScript();
        Assert.Contains("[Name] nvarchar(400)", script);
        Assert.Contains("[ToPath] nvarchar(1400)", script);
    }
}
