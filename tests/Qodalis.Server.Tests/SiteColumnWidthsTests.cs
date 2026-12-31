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
        // Phase 4: parts (a name is at most 100 code points, kinds are the five words), header and footer choices (a ULID, `default`, `none`)
        { typeof(SitePartEntity), nameof(SitePartEntity.Id), 32 }, { typeof(SitePartEntity), nameof(SitePartEntity.SiteId), 26 }, { typeof(SitePartEntity), nameof(SitePartEntity.Kind), 8 },
        { typeof(SitePartEntity), nameof(SitePartEntity.Name), 100 }, { typeof(SitePartEntity), nameof(SitePartEntity.CreatedBy), 200 }, { typeof(SitePartEntity), nameof(SitePartEntity.UpdatedBy), 200 },
        { typeof(SitePartEntity), nameof(SitePartEntity.CreatedAt), 24 }, { typeof(SitePartEntity), nameof(SitePartEntity.UpdatedAt), 24 },
        { typeof(SiteEntity), nameof(SiteEntity.Header), 26 }, { typeof(SiteEntity), nameof(SiteEntity.Footer), 26 },
        { typeof(SitePageEntity), nameof(SitePageEntity.Header), 26 }, { typeof(SitePageEntity), nameof(SitePageEntity.Footer), 26 },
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
            "SiteDatasetEntity.Fields", "SiteDatasetEntity.Query", "SiteEntity.Actions", "SiteEntity.DataCollections", "SiteEntity.FooterText", "SiteEntity.Hosts", "SiteEntity.Consent", "SiteEntity.Maintenance", "SiteEntity.Scripts", "SiteEntity.Texts", "SiteEntity.Theme", "SiteFormEntity.Fields",
            "SiteFormEntity.PublicFields", "SiteMenuEntity.Items", "SitePageEntity.Document", "SitePartEntity.Document", "SiteRevisionEntity.Snapshot", "SiteSubmissionEntity.Data", "SiteThemeEntity.Manifest", "SiteThemeEntity.Trust",
            "SiteThemeFileEntity.Content", "SiteVersionEntity.Meta", "SiteVersionEntity.Routes", "SiteVersionEntity.ScriptHosts", "SiteVersionEntity.Warnings", "SiteVersionFileEntity.Content",
        }.Order(StringComparer.Ordinal).ToList();
        Assert.Equal(expected, unbounded);
    }

    [Fact]
    public void On_SQL_Server_the_ids_kinds_and_header_footer_choices_of_phase_4_keep_their_width()
    {
        var model = SqlServerModel();
        foreach (var (entity, name) in new (Type, string)[]
        {
            (typeof(SitePartEntity), nameof(SitePartEntity.Id)), (typeof(SitePartEntity), nameof(SitePartEntity.SiteId)), (typeof(SitePartEntity), nameof(SitePartEntity.Kind)),
            (typeof(SiteEntity), nameof(SiteEntity.Header)), (typeof(SiteEntity), nameof(SiteEntity.Footer)), (typeof(SitePageEntity), nameof(SitePageEntity.Header)), (typeof(SitePageEntity), nameof(SitePageEntity.Footer)),
        })
            Assert.Equal(32, model.FindEntityType(entity)!.FindProperty(name)!.GetMaxLength());
        // the slug and the paths stay single width (they are keys of indexes), the part's new free text is doubled
        Assert.Equal(200, model.FindEntityType(typeof(SitePageEntity))!.FindProperty(nameof(SitePageEntity.Slug))!.GetMaxLength());
        Assert.Equal(400, model.FindEntityType(typeof(SiteVersionFileEntity))!.FindProperty(nameof(SiteVersionFileEntity.Path))!.GetMaxLength());
        Assert.Equal(400, model.FindEntityType(typeof(SitePartEntity))!.FindProperty(nameof(SitePartEntity.Name))!.GetMaxLength());
    }

    [Fact]
    public void Step_4_entities_are_exactly_the_ones_step_3_leaves_alone()
    {
        Assert.Equal([typeof(SitePartEntity)], SiteModelBuilderExtensions.Step4Entities);
        Assert.Contains(SiteModelBuilderExtensions.CodePointColumns, c => c.Entity == typeof(SitePartEntity) && c.Property == nameof(SitePartEntity.Name));
    }

    [Fact]
    public void Step_7_entities_are_the_theme_tables_and_their_free_text_is_widened_on_SQL_Server()
    {
        Assert.Equal([typeof(SiteThemeEntity), typeof(SiteThemeFileEntity), typeof(SiteActionPressEntity), typeof(SiteActionCounterEntity)], SiteModelBuilderExtensions.Step7Entities);
        var model = SqlServerModel();
        Assert.True(model.FindEntityType(typeof(SiteThemeEntity))!.FindProperty(nameof(SiteThemeEntity.Name))!.GetMaxLength() >= 400);
        Assert.True(model.FindEntityType(typeof(SiteThemeEntity))!.FindProperty(nameof(SiteThemeEntity.Description))!.GetMaxLength() >= 1000);
        // the path is part of the key and never doubled
        Assert.Equal(160, model.FindEntityType(typeof(SiteThemeFileEntity))!.FindProperty(nameof(SiteThemeFileEntity.Path))!.GetMaxLength());
        Assert.Equal(40, model.FindEntityType(typeof(SiteThemeEntity))!.FindProperty(nameof(SiteThemeEntity.Id))!.GetMaxLength());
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
        // the SQL Server provider is not referenced by the tests: the model is built directly with the model's own switch
        SiteModelBuilderExtensions.ForceSqlServerWidths.Value = true;
        try
        {
            var builder = new Microsoft.EntityFrameworkCore.ModelBuilder();
            builder.ApplyQdSite();
            return builder.FinalizeModel();
        }
        finally { SiteModelBuilderExtensions.ForceSqlServerWidths.Value = false; }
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
        // Phase 4: the free text of a part
        { typeof(SitePartEntity), nameof(SitePartEntity.Name), 100 }, { typeof(SitePartEntity), nameof(SitePartEntity.CreatedBy), 200 }, { typeof(SitePartEntity), nameof(SitePartEntity.UpdatedBy), 200 },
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
                if (mssql.FindEntityType(type.ClrType)?.FindProperty(property.Name) is { } other && other.GetMaxLength() != property.GetMaxLength()) widened.Add($"{type.ClrType.Name}.{property.Name}");
        Assert.Equal(SiteModelBuilderExtensions.CodePointColumns.Select(c => $"{c.Entity.Name}.{c.Property}").Order(StringComparer.Ordinal), widened.Order(StringComparer.Ordinal));
        Assert.Equal(200, sqlite.FindEntityType(typeof(SiteEntity))!.FindProperty(nameof(SiteEntity.Name))!.GetMaxLength());
    }
}
