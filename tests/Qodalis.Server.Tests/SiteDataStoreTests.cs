using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Site;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Site.EfCore;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The stores' own rules of the last review (13b to 13e) and of dynamic data: a move that would repeat a slug moves nothing, a conflict names what failed (page slug, page,
/// version number, version file) and the service says it, pages are listed without a limit, and the data set, public field and approved status columns round trip.
/// </summary>
public abstract class SiteDataStoreTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private ISiteStore Store => H.Host.Services.GetRequiredService<ISiteStore>();

    private string _siteId = "";

    private async Task StartStore(bool spy = false)
    {
        await Start(spy: spy);
        _siteId = Id(await A.Site());
    }

    private PageRecord Page(string id, string slug, string parent = "", int position = 0, string kind = "page", string collection = "") => new()
    {
        Id = id, SiteId = _siteId, ParentId = parent, Slug = slug, Title = slug, Position = position, Kind = kind, ItemCollection = collection,
        Document = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray() }, CreatedAt = "2026-12-30T10:00:00.000Z", UpdatedAt = "2026-12-30T10:00:00.000Z",
    };

    private Task Create(PageRecord page) => Store.SavePageAsync(page, true, null, 50);

    private static T Conflict<T>(Func<Task<T>> _) => default!;

    private async Task<string> ConflictOf(Func<Task> action) => (await Assert.ThrowsAsync<SiteStoreConflictException>(action)).What;

    // ---------------------------------------------------------------- 13b: a move that conflicts moves nothing

    [Fact]
    public async Task A_move_that_repeats_a_slug_throws_page_slug_and_moves_nothing_not_even_the_other_moves_of_the_call()
    {
        await StartStore();
        await Create(Page("A", "a"));
        await Create(Page("B", "b"));
        await Create(Page("XA", "x", "A", 0));
        await Create(Page("XB", "x", "B", 0));
        await Create(Page("Y", "y", "B", 1));
        var moves = new[] { new PageMove("Y", "A", 1, true), new PageMove("XB", "A", 0, true) };
        Assert.Equal("page slug", await ConflictOf(() => Store.MovePagesAsync(moves, "2026-12-30T11:00:00.000Z", "me")));
        var pages = (await Store.ListPagesAsync(_siteId)).ToDictionary(p => p.Id);
        Assert.Equal(("B", "B"), (pages["XB"].ParentId, pages["Y"].ParentId));
        Assert.Equal("2026-12-30T10:00:00.000Z", pages["Y"].UpdatedAt);
        // a move that does not conflict applies, touching the page when asked
        await Store.MovePagesAsync([new PageMove("Y", "A", 5, true)], "2026-12-30T11:00:00.000Z", "me");
        var moved = (await Store.GetPageAsync("Y"))!;
        Assert.Equal(("A", 5, "2026-12-30T11:00:00.000Z", "me"), (moved.ParentId, moved.Position, moved.UpdatedAt, moved.UpdatedBy));
    }

    [Fact]
    public async Task Through_the_service_a_move_onto_a_taken_slug_is_409_slug_taken_and_nothing_moved()
    {
        await StartStore();
        var a = Id(await A.Page(_siteId, """{ "title": "A", "slug": "a" }"""));
        var b = Id(await A.Page(_siteId, """{ "title": "B", "slug": "b" }"""));
        var xa = Id(await A.Page(_siteId, $$"""{ "title": "X", "slug": "x", "parentId": "{{a}}" }"""));
        var xb = Id(await A.Page(_siteId, $$"""{ "title": "X", "slug": "x", "parentId": "{{b}}" }"""));
        var res = await A.Post($"/pages/{xb}/move", new { parentId = a });
        Assert.Equal((409, "slug_taken", "slug"), res.Error);
        Assert.Equal(b, (await A.Get($"/pages/{xb}"))["parentId"].GetValue<string>());
        Assert.Equal(a, (await A.Get($"/pages/{xa}"))["parentId"].GetValue<string>());
    }

    // ---------------------------------------------------------------- 13d: a conflict names what failed

    [Fact]
    public async Task A_page_conflict_names_the_slug_or_the_page()
    {
        await StartStore();
        await Create(Page("P1", "same"));
        Assert.Equal("page slug", await ConflictOf(() => Create(Page("P2", "same"))));
        Assert.Equal("page", await ConflictOf(() => Create(Page("P1", "other"))));
        // an update onto a taken slug is the slug too
        await Create(Page("P3", "third"));
        Assert.Equal("page slug", await ConflictOf(() => Store.SavePageAsync(Page("P3", "same"), false, null, 50)));
    }

    private PublishCommit Commit(string versionId, int number, params string[] paths) => new()
    {
        SiteId = _siteId,
        Version = new VersionRecord { Id = versionId, SiteId = _siteId, Number = number, CreatedAt = "2026-12-30T10:00:00.000Z", FileCount = paths.Length },
        Files = paths.Select(p => new VersionFileRecord(p, "text/html", 200, "<p>x</p>", "\"e\"")).ToList(),
    };

    [Fact]
    public async Task A_publish_conflict_says_a_version_number_or_a_version_file()
    {
        await StartStore();
        await Store.CommitPublishAsync(Commit("V1", 1, "/index.html"));
        // the number is taken (another publish at the same moment)
        Assert.Equal("version number", await ConflictOf(() => Store.CommitPublishAsync(Commit("V2", 1, "/index.html"))));
        // a version id that exists already (its files collide) is not a version number conflict
        Assert.Equal("version file", await ConflictOf(() => Store.CommitPublishAsync(Commit("V1", 4, "/index.html"))));
        // nothing of the failed commits stays, and the number can still be used
        Assert.Equal(1, await Store.LastVersionNumberAsync(_siteId));
        await Store.CommitPublishAsync(Commit("V5", 2, "/a.html"));
        Assert.Equal(2, await Store.LastVersionNumberAsync(_siteId));
    }

    [Fact]
    public async Task The_service_answers_each_conflict_with_its_own_message()
    {
        await Start(spy: true);
        _siteId = Id(await A.Site());
        var home = (await A.Get($"/sites/{_siteId}"))["homePageId"].GetValue<string>();
        void Fail(string method, string what) => H.Spy!.Before[method] = _ => throw new SiteStoreConflictException(what);

        Fail("CommitPublishAsync", "version number");
        var number = await A.TryPublish(_siteId, [home]);
        Assert.Equal((409, "conflict"), (number.Status, number.Code));
        Assert.Contains("another publish was made at the same moment; try again", number.Text);
        Fail("CommitPublishAsync", "version file");
        var file = await A.TryPublish(_siteId, [home]);
        Assert.Equal((409, "conflict"), (file.Status, file.Code));
        Assert.Contains("the version could not be saved: a version file exists already", file.Text);

        H.Spy!.Before.Clear();
        Fail("SavePageAsync", "page slug");
        var slug = await A.Post($"/sites/{_siteId}/pages", new { title = "T", slug = "t" });
        Assert.Equal((409, "slug_taken", "slug"), slug.Error);
        Assert.Contains("another page in this place has this slug", slug.Text);
        Fail("SavePageAsync", "page");
        var page = await A.Post($"/sites/{_siteId}/pages", new { title = "T", slug = "t" });
        Assert.Equal((409, "conflict"), (page.Status, page.Code));
        Assert.Contains("the page could not be saved: a page exists already", page.Text);
    }

    // ---------------------------------------------------------------- 13e: the page list has no limit

    /// <summary>Scale by purpose (more pages than the creation limit allows, 12 s on CI): run by <c>--filter Category=Heavy</c>. No small twin: the size is the limit of the product.</summary>
    [Fact]
    [Trait("Category", "Heavy")]
    public async Task The_list_of_the_pages_of_a_site_is_not_cut_at_the_creation_limit()
    {
        await StartStore();
        var count = SiteLimits.MaxPagesPerSite + 50;
        for (var i = 0; i < count; i += 500)
            await Task.WhenAll(Enumerable.Range(i, Math.Min(500, count - i)).Select(n => Create(Page($"PG{n:D5}", $"p{n}", "", n))));
        // the home page of the site comes with it
        Assert.Equal(count + 1, (await Store.ListPagesAsync(_siteId)).Count);
        Assert.Equal(count + 1, await Store.CountPagesAsync(_siteId));
    }

    // ---------------------------------------------------------------- dynamic data columns round trip

    [Fact]
    public async Task The_new_columns_round_trip_through_the_store()
    {
        await StartStore();
        var site = (await Store.GetSiteAsync(_siteId))!;
        Assert.Empty(site.DataCollections);
        await Store.SaveSiteAsync(site with { DataCollections = ["content/articles", "datasets/sales"] }, false);
        Assert.Equal(["content/articles", "datasets/sales"], (await Store.GetSiteAsync(_siteId))!.DataCollections);

        await Create(Page("I1", "item", "", 0, "item", "content/articles"));
        var item = (await Store.GetPageAsync("I1"))!;
        Assert.Equal(("item", "content/articles"), (item.Kind, item.ItemCollection));
        await Create(Page("N1", "normal"));
        Assert.Equal(("page", ""), ((await Store.GetPageAsync("N1"))!.Kind, (await Store.GetPageAsync("N1"))!.ItemCollection));

        await Store.SaveFormAsync(new FormRecord { Id = "F1", SiteId = _siteId, Name = "F", Fields = [], PublicFields = ["a", "b"], UpdatedAt = "2026-12-30T10:00:00.000Z" }, true);
        Assert.Equal(["a", "b"], (await Store.GetFormAsync("F1"))!.PublicFields);

        await Store.SaveSubmissionAsync(new SubmissionRecord { Id = "S1", FormId = "F1", SiteId = _siteId, CreatedAt = "2026-12-01T10:00:00.000Z", Status = "new" });
        await Store.SetSubmissionStatusAsync("S1", "approved");
        Assert.Equal("approved", (await Store.GetSubmissionAsync("S1"))!.Status);
        Assert.Equal(1, (await Store.ListSubmissionsAsync("F1", "approved", 0, 10)).Total);
        // the purge skips approved submissions
        Assert.Equal(0, await Store.PurgeSubmissionsAsync("F1", "2027-01-01T00:00:00.000Z"));
        await Store.SetSubmissionStatusAsync("S1", "read");
        Assert.Equal(1, await Store.PurgeSubmissionsAsync("F1", "2027-01-01T00:00:00.000Z"));
    }

    [Fact]
    public async Task Submissions_are_listed_by_a_set_of_statuses_and_their_values_are_replaced()
    {
        await StartStore();
        await Store.SaveFormAsync(new FormRecord { Id = "F1", SiteId = _siteId, Name = "F", Fields = [], UpdatedAt = "2026-12-30T10:00:00.000Z" }, true);
        var n = 0;
        foreach (var status in new[] { "new", "read", "approved", "rejected", "spam", "done" })
            await Store.SaveSubmissionAsync(new SubmissionRecord { Id = $"S{++n}", FormId = "F1", SiteId = _siteId, CreatedAt = $"2026-12-0{n}T10:00:00.000Z", Status = status, Data = new() { ["a"] = status } });
        var shown = await Store.ListSubmissionsInAsync("F1", SiteConstants.PublicUnmoderated, 0, 10);
        Assert.Equal(4, shown.Total);
        Assert.Equal(["S6", "S3", "S2", "S1"], shown.Items.Select(s => s.Id));
        var paged = await Store.ListSubmissionsInAsync("F1", ["approved", "spam"], 1, 1);
        Assert.Equal((2, "S3"), (paged.Total, paged.Items.Single().Id));
        Assert.Equal(0, (await Store.ListSubmissionsInAsync("F1", [], 0, 10)).Total);
        await Store.SetSubmissionDataAsync("S3", new JsonObject { ["a"] = "approved", ["estimate"] = "290" });
        Assert.Equal("290", (await Store.GetSubmissionAsync("S3"))!.Data["estimate"]!.GetValue<string>());
        Assert.Equal("approved", (await Store.GetSubmissionAsync("S3"))!.Status);
        await Store.SetSubmissionDataAsync("NOPE", new JsonObject());
    }

    [Fact]
    public async Task Data_sets_are_listed_by_name_then_id_and_a_second_create_is_a_conflict_named_dataset()
    {
        await StartStore();
        DatasetRecord Ds(string id, string name) => new()
        {
            Id = id, Name = name, Source = "db", Query = "SELECT 1", KeyField = "a", Fields = [new("a", "A", SiteFieldType.Text), new("n", "N", SiteFieldType.Number), new("t", "T", SiteFieldType.List)],
            CreatedAt = "2026-12-30T10:00:00.000Z", UpdatedAt = "2026-12-30T10:00:00.000Z",
        };
        await Store.SaveDatasetAsync(Ds("z", "Alpha"), true);
        await Store.SaveDatasetAsync(Ds("b", "Beta"), true);
        await Store.SaveDatasetAsync(Ds("a", "Beta"), true);
        Assert.Equal(["z", "a", "b"], (await Store.AllDatasetsAsync()).Select(d => d.Id));
        var page = await Store.ListDatasetsAsync(1, 1);
        Assert.Equal((3, "a"), (page.Total, page.Items.Single().Id));
        Assert.Equal("dataset", await ConflictOf(() => Store.SaveDatasetAsync(Ds("a", "Again"), true)));
        var read = (await Store.GetDatasetAsync("z"))!;
        Assert.Equal(("db", "SELECT 1", "a"), (read.Source, read.Query, read.KeyField));
        Assert.Equal([("a", SiteFieldType.Text), ("n", SiteFieldType.Number), ("t", SiteFieldType.List)], read.Fields.Select(f => (f.Name, f.Type)));
        await Store.SaveDatasetAsync(read with { Name = "Changed", KeyField = null }, false);
        Assert.Equal(("Changed", null), ((await Store.GetDatasetAsync("z"))!.Name, (await Store.GetDatasetAsync("z"))!.KeyField));
        await Store.DeleteDatasetAsync("z");
        Assert.Null(await Store.GetDatasetAsync("z"));
    }
}

public sealed class SiteDataStoreMemoryTests() : SiteDataStoreTests(SiteStoreKind.Memory);

public sealed class SiteDataStoreSqliteTests() : SiteDataStoreTests(SiteStoreKind.Sqlite)
{
    [Fact]
    public async Task The_content_type_etag_and_language_columns_are_100_wide_and_the_new_ones_have_the_widths_of_the_node_store()
    {
        await Start();
        var factory = H.Host.Services.GetRequiredService<IDbContextFactory<SiteDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        int? Width(Type entity, string property) => db.Model.FindEntityType(entity)!.FindProperty(property)!.GetMaxLength();
        Assert.Equal(100, Width(typeof(SiteVersionFileEntity), nameof(SiteVersionFileEntity.ContentType)));
        Assert.Equal(100, Width(typeof(SiteVersionFileEntity), nameof(SiteVersionFileEntity.ETag)));
        Assert.Equal(100, Width(typeof(SiteMediaEntity), nameof(SiteMediaEntity.ContentType)));
        Assert.Equal(100, Width(typeof(SiteEntity), nameof(SiteEntity.Language)));
        Assert.Equal(32, Width(typeof(SitePageEntity), nameof(SitePageEntity.Kind)));
        Assert.Equal(200, Width(typeof(SitePageEntity), nameof(SitePageEntity.ItemCollection)));
        Assert.Equal((32, 200, 200, 200, 30, 30), (Width(typeof(SiteDatasetEntity), "Id"), Width(typeof(SiteDatasetEntity), "Name"), Width(typeof(SiteDatasetEntity), "Source"),
            Width(typeof(SiteDatasetEntity), "KeyField"), Width(typeof(SiteDatasetEntity), "CreatedAt"), Width(typeof(SiteDatasetEntity), "UpdatedAt")));
        Assert.Contains("SiteDatasets", SiteModelBuilderExtensions.TableBaseNames);
    }
}
