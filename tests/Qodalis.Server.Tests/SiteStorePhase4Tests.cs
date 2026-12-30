using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Site;
using Qodalis.Server.Plugin.Site.EfCore;

namespace Qodalis.Server.Tests;

/// <summary>
/// The store-level contract of Phase 4 (parts, header and footer choices, warnings of a version, batch revisions), on the in-memory store and on the EF store over SQLite: the cases of the Node
/// <c>MemorySiteStore</c> / <c>SqlSiteStore</c> (<c>listParts</c>, <c>getPart</c>, <c>savePart</c>, <c>deletePart</c>, <c>getRevisions</c>), without the service.
/// </summary>
public abstract class SiteStorePhase4Tests : IAsyncLifetime
{
    protected ISiteStore Store = null!;

    protected abstract Task<ISiteStore> CreateAsync();
    protected virtual Task CleanupAsync() => Task.CompletedTask;

    public async Task InitializeAsync() => Store = await CreateAsync();
    public Task DisposeAsync() => CleanupAsync();

    private const string Emoji = "\U0001F600"; // 2 UTF-16 units, 1 code point
    private const string Kanji = "\u65E5";
    private const string Accent = "\u00E9";

    protected static string At(int minutes) => SiteIds.Iso(new DateTimeOffset(2026, 12, 30, 10, 0, 0, TimeSpan.Zero).AddMinutes(minutes));

    protected static SiteRecord NewSite(string id = "S1", string prefix = "/s1") => new()
    {
        Id = id, Name = "Site " + id, PathPrefix = prefix, Title = "T", Description = "D", HomePageId = "P0", CreatedAt = At(0), UpdatedAt = At(0),
    };

    protected static PageRecord NewPage(string id, string siteId = "S1", string slug = "", int revision = 1) => new()
    {
        Id = id, SiteId = siteId, Slug = slug, Title = "Page " + id, Revision = revision, CreatedAt = At(0), UpdatedAt = At(0),
        Document = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray() },
    };

    protected static PartRecord NewPart(string id, string kind = "shared", string name = "Part", string siteId = "S1", int revision = 1) => new()
    {
        Id = id, SiteId = siteId, Kind = kind, Name = name, Revision = revision, CreatedAt = At(1), UpdatedAt = At(2), CreatedBy = "ann", UpdatedBy = "bob",
        Document = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "hi " + Emoji }) },
    };

    private static string Rep(string unit, int n) => string.Concat(Enumerable.Repeat(unit, n));

    private static int CodePoints(string s) => s.EnumerateRunes().Count();

    // ---- parts: create, read, update, delete

    [Fact]
    public async Task A_part_round_trips_with_every_field_and_a_missing_one_is_null()
    {
        var part = NewPart("T1", "header", "Main header");
        await Store.SavePartAsync(part, true);
        var back = (await Store.GetPartAsync("T1"))!;
        Assert.Equal(("T1", "S1", "header", "Main header", 1, At(1), At(2), "ann", "bob"), (back.Id, back.SiteId, back.Kind, back.Name, back.Revision, back.CreatedAt, back.UpdatedAt, back.CreatedBy, back.UpdatedBy));
        Assert.Equal(part.Document.ToJsonString(), back.Document.ToJsonString());
        Assert.Null(await Store.GetPartAsync("nope"));
        await Store.SavePartAsync(NewPart("T2") with { CreatedBy = null, UpdatedBy = null }, true);
        var bare = (await Store.GetPartAsync("T2"))!;
        Assert.Equal((null, null), (bare.CreatedBy, bare.UpdatedBy));
    }

    [Fact]
    public async Task A_part_that_is_read_is_a_copy_and_changing_it_changes_nothing()
    {
        await Store.SavePartAsync(NewPart("T1"), true);
        var one = (await Store.GetPartAsync("T1"))!;
        one.Document["blocks"]!.AsArray().Clear();
        (await Store.ListPartsAsync("S1"))[0].Document["version"] = 9;
        Assert.Single((await Store.GetPartAsync("T1"))!.Document["blocks"]!.AsArray());
        Assert.Equal(1, (int)(await Store.GetPartAsync("T1"))!.Document["version"]!);
    }

    [Fact]
    public async Task Creating_a_part_with_an_id_that_exists_is_a_store_conflict_named_part_and_changes_nothing()
    {
        await Store.SavePartAsync(NewPart("T1", name: "First"), true);
        var ex = await Assert.ThrowsAsync<SiteStoreConflictException>(() => Store.SavePartAsync(NewPart("T1", name: "Second"), true));
        Assert.Equal("part", ex.What);
        Assert.Equal("First", (await Store.GetPartAsync("T1"))!.Name);
    }

    [Fact]
    public async Task An_update_with_the_stored_revision_applies_and_a_stale_one_or_one_for_a_gone_part_is_a_revision_conflict()
    {
        await Store.SavePartAsync(NewPart("T1", name: "A"), true);
        await Store.SavePartAsync(NewPart("T1", name: "B", revision: 2), false, 1);
        Assert.Equal(("B", 2), ((await Store.GetPartAsync("T1"))!.Name, (await Store.GetPartAsync("T1"))!.Revision));
        await Assert.ThrowsAsync<SiteRevisionConflictException>(() => Store.SavePartAsync(NewPart("T1", name: "C", revision: 3), false, 1));
        Assert.Equal("B", (await Store.GetPartAsync("T1"))!.Name);
        await Assert.ThrowsAsync<SiteRevisionConflictException>(() => Store.SavePartAsync(NewPart("GONE", revision: 2), false, 1));
        Assert.Null(await Store.GetPartAsync("GONE"));
    }

    [Fact]
    public async Task Of_two_updates_that_read_the_same_revision_only_one_wins()
    {
        await Store.SavePartAsync(NewPart("T1", name: "A"), true);
        var results = await Task.WhenAll(new[] { "X", "Y", "Z" }.Select(async name =>
        {
            try
            {
                await Store.SavePartAsync(NewPart("T1", name: name, revision: 2), false, 1);
                return true;
            }
            catch (SiteRevisionConflictException) { return false; }
        }));
        Assert.Single(results, true);
        Assert.Equal(2, (await Store.GetPartAsync("T1"))!.Revision);
    }

    [Fact]
    public async Task An_update_replaces_every_column_including_the_document_and_the_updater()
    {
        await Store.SavePartAsync(NewPart("T1", "footer", "Old"), true);
        var changed = NewPart("T1", "footer", "New", revision: 2) with
        {
            UpdatedAt = At(9), UpdatedBy = "cy", Document = new JsonObject { ["version"] = 1, ["blocks"] = new JsonArray() },
        };
        await Store.SavePartAsync(changed, false, 1);
        var back = (await Store.GetPartAsync("T1"))!;
        Assert.Equal(("New", At(9), "cy", "ann", At(1)), (back.Name, back.UpdatedAt, back.UpdatedBy, back.CreatedBy, back.CreatedAt));
        Assert.Empty(back.Document["blocks"]!.AsArray());
    }

    [Fact]
    public async Task Deleting_a_part_removes_only_that_part_and_a_missing_one_is_not_an_error()
    {
        await Store.SavePartAsync(NewPart("T1"), true);
        await Store.SavePartAsync(NewPart("T2", name: "Other"), true);
        await Store.DeletePartAsync("T1");
        await Store.DeletePartAsync("T1");
        Assert.Null(await Store.GetPartAsync("T1"));
        Assert.NotNull(await Store.GetPartAsync("T2"));
        Assert.Equal(1, await Store.CountPartsAsync("S1"));
    }

    [Fact]
    public async Task The_store_does_not_enforce_a_unique_name_the_service_does_and_the_same_name_may_exist_in_other_kinds_and_sites()
    {
        await Store.SavePartAsync(NewPart("T1", "shared", "Same"), true);
        await Store.SavePartAsync(NewPart("T2", "shared", "Same"), true);
        await Store.SavePartAsync(NewPart("T3", "snippet", "Same"), true);
        await Store.SavePartAsync(NewPart("T4", "shared", "Same", "S2"), true);
        Assert.Equal(3, await Store.CountPartsAsync("S1"));
        Assert.Equal(1, await Store.CountPartsAsync("S2"));
    }

    // ---- parts: list, count, delete site

    [Fact]
    public async Task Parts_are_listed_by_kind_then_name_in_code_unit_order_then_id_and_only_those_of_the_site()
    {
        // code unit order: upper case before lower case, an astral character (a surrogate pair, 0xD83D) before a BMP character above 0xD83D
        foreach (var (id, kind, name) in new[]
        {
            ("T1", "shared", "b"), ("T2", "shared", "B"), ("T3", "header", "z"), ("T4", "shared", "\uFF21"), ("T5", "shared", Emoji), ("T6", "footer", "a"),
            ("T7", "shared", "b"), ("T8", "snippet", "a"), ("T9", "template", "a"),
        })
            await Store.SavePartAsync(NewPart(id, kind, name), true);
        await Store.SavePartAsync(NewPart("OTHER", "header", "0", "S2"), true);
        var list = await Store.ListPartsAsync("S1");
        Assert.Equal(["T6", "T3", "T2", "T1", "T7", "T5", "T4", "T8", "T9"], list.Select(p => p.Id));
        Assert.Equal(9, await Store.CountPartsAsync("S1"));
        Assert.Empty(await Store.ListPartsAsync("S3"));
        Assert.Equal(0, await Store.CountPartsAsync("S3"));
        Assert.All(list, p => Assert.NotEmpty(p.Document));
    }

    [Fact]
    public async Task Deleting_a_site_deletes_its_parts_and_nobody_elses()
    {
        await Store.SaveSiteAsync(NewSite("S1", "/a"), true);
        await Store.SaveSiteAsync(NewSite("S2", "/b"), true);
        await Store.SavePartAsync(NewPart("T1"), true);
        await Store.SavePartAsync(NewPart("T2", siteId: "S2"), true);
        await Store.DeleteSiteAsync("S1");
        Assert.Null(await Store.GetPartAsync("T1"));
        Assert.NotNull(await Store.GetPartAsync("T2"));
    }

    [Theory]
    [InlineData(Emoji)]
    [InlineData(Kanji)]
    [InlineData(Accent)]
    public async Task The_longest_part_name_and_creator_in_astral_kanji_and_accented_text_read_back_unchanged(string unit)
    {
        // 100 code points of name (the service's limit) and 200 of creator / updater (the width of the column)
        var name = Rep(unit, 100);
        var by = Rep(unit, 200);
        var document = new JsonObject
        {
            ["version"] = 1,
            ["blocks"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = Rep(unit, 20000) }),
        };
        await Store.SavePartAsync(NewPart("T1", "snippet", name) with { CreatedBy = by, UpdatedBy = by, Document = document }, true);
        var back = (await Store.GetPartAsync("T1"))!;
        Assert.Equal((100, 200, 200), (CodePoints(back.Name), CodePoints(back.CreatedBy!), CodePoints(back.UpdatedBy!)));
        Assert.Equal((name, by, by), (back.Name, back.CreatedBy, back.UpdatedBy));
        Assert.Equal(document.ToJsonString(), back.Document.ToJsonString());
        Assert.Equal(name, (await Store.ListPartsAsync("S1"))[0].Name);
    }

    // ---- header and footer choices

    [Fact]
    public async Task A_site_keeps_its_header_and_footer_choice_and_null_means_the_built_in_one()
    {
        await Store.SaveSiteAsync(NewSite(), true);
        var plain = (await Store.GetSiteAsync("S1"))!;
        Assert.Equal((null, null), (plain.Header, plain.Footer));
        await Store.SaveSiteAsync(plain with { Header = "01HEADERPARTID", Footer = "01FOOTERPARTID", Revision = 2 }, false, 1);
        var chosen = (await Store.GetSiteAsync("S1"))!;
        Assert.Equal(("01HEADERPARTID", "01FOOTERPARTID"), (chosen.Header, chosen.Footer));
        await Store.SaveSiteAsync(chosen with { Header = null, Revision = 3 }, false, 2);
        var back = (await Store.GetSiteAsync("S1"))!;
        Assert.Equal((null, "01FOOTERPARTID"), (back.Header, back.Footer));
    }

    [Fact]
    public async Task A_page_stores_the_text_default_by_default_and_none_or_a_part_id_when_chosen()
    {
        await Store.SaveSiteAsync(NewSite(), true);
        await Store.SavePageAsync(NewPage("P1", slug: "a"), true, null, 50);
        var plain = (await Store.GetPageAsync("P1"))!;
        Assert.Equal(("default", "default"), (plain.Header, plain.Footer));
        await Store.SavePageAsync(plain with { Header = "none", Footer = "01FOOTERPARTID", Revision = 2 }, false, null, 50, 1);
        var back = (await Store.GetPageAsync("P1"))!;
        Assert.Equal(("none", "01FOOTERPARTID"), (back.Header, back.Footer));
        Assert.Equal(("none", "01FOOTERPARTID"), ((await Store.ListPagesAsync("S1"))[0].Header, (await Store.ListPagesAsync("S1"))[0].Footer));
    }

    [Fact]
    public async Task A_revision_snapshot_keeps_the_choices_and_a_snapshot_without_them_reads_null_for_the_caller_to_take_as_default()
    {
        await Store.SaveSiteAsync(NewSite(), true);
        var page = NewPage("P1", slug: "a") with { Header = "none", Footer = "01FOOTERPARTID" };
        await Store.SavePageAsync(page, true, new RevisionRecord("P1", 1, page.Snapshot(), At(1), "ann"), 50);
        var legacy = page with { Revision = 2 };
        await Store.SavePageAsync(legacy, false, new RevisionRecord("P1", 2, legacy.Snapshot() with { Header = null, Footer = null }, At(2), "ann"), 50, 1);
        var one = (await Store.GetRevisionAsync("P1", 1))!.Snapshot;
        Assert.Equal(("none", "01FOOTERPARTID"), (one.Header, one.Footer));
        var two = (await Store.GetRevisionAsync("P1", 2))!.Snapshot;
        Assert.Equal((null, null), (two.Header, two.Footer));
        Assert.Equal("Page P1", two.Title);
    }

    // ---- warnings of a version

    protected static VersionRecord NewVersion(string id, int number, IReadOnlyList<string> warnings) => new()
    {
        Id = id, SiteId = "S1", Number = number, CreatedAt = At(number), CreatedBy = "ann", EngineVersion = "1.0.0", Routes = [new SiteRoute("P0", "/")], FileCount = 1, Note = "n", Warnings = warnings,
    };

    [Fact]
    public async Task A_version_keeps_its_warnings_in_order_and_a_version_without_any_has_an_empty_list()
    {
        await Store.SaveSiteAsync(NewSite(), true);
        string[] warnings = ["first " + Emoji, "second " + Kanji, "tab\tand \"quotes\" and <b>markup</b> " + Accent, Rep(Emoji, 500)];
        await Store.CommitPublishAsync(new PublishCommit { SiteId = "S1", Version = NewVersion("V1", 1, warnings), Files = [new VersionFileRecord("/index.html", "text/html", 200, "x", "e")] });
        await Store.CommitPublishAsync(new PublishCommit { SiteId = "S1", Version = NewVersion("V2", 2, []), Files = [new VersionFileRecord("/index.html", "text/html", 200, "x", "e")] });
        Assert.Equal(warnings, (await Store.GetVersionAsync("V1"))!.Warnings);
        Assert.Empty((await Store.GetVersionAsync("V2"))!.Warnings);
        var list = (await Store.ListVersionsAsync("S1", 0, 10)).Items;
        Assert.Equal(["V2", "V1"], list.Select(v => v.Id));
        Assert.Equal(warnings, list[1].Warnings);
    }

    [Fact]
    public async Task The_hundred_warnings_the_service_keeps_all_read_back()
    {
        await Store.SaveSiteAsync(NewSite(), true);
        var warnings = Enumerable.Range(0, SiteLimits.MaxWarnings).Select(i => $"w{i} {Emoji}").ToList();
        await Store.CommitPublishAsync(new PublishCommit { SiteId = "S1", Version = NewVersion("V1", 1, warnings), Files = [new VersionFileRecord("/index.html", "text/html", 200, "x", "e")] });
        Assert.Equal(warnings, (await Store.GetVersionAsync("V1"))!.Warnings);
    }

    // ---- revisions in batches

    private async Task<List<RevisionKey>> SeedRevisionsAsync(int pages, int revisionsEach)
    {
        await Store.SaveSiteAsync(NewSite(), true);
        var keys = new List<RevisionKey>();
        for (var p = 0; p < pages; p++)
        {
            var id = $"P{p:D4}";
            var page = NewPage(id, slug: "s" + p);
            await Store.SavePageAsync(page, true, new RevisionRecord(id, 1, page.Snapshot() with { Title = $"{id} r1" }, At(1), "ann"), 50);
            keys.Add(new RevisionKey(id, 1));
            for (var r = 2; r <= revisionsEach; r++)
            {
                var next = page with { Revision = r };
                await Store.SavePageAsync(next, false, new RevisionRecord(id, r, next.Snapshot() with { Title = $"{id} r{r}" }, At(r), "bob"), 50, r - 1);
                keys.Add(new RevisionKey(id, r));
            }
        }
        return keys;
    }

    [Fact]
    public async Task Revisions_in_a_batch_are_the_ones_loaded_one_by_one_and_only_the_ones_asked_for()
    {
        var all = await SeedRevisionsAsync(6, 3);
        var asked = new[] { new RevisionKey("P0000", 2), new RevisionKey("P0003", 3), new RevisionKey("P0005", 1), new RevisionKey("P0003", 3) };
        var batch = await Store.GetRevisionsAsync(asked);
        Assert.Equal(3, batch.Count);
        foreach (var key in asked.Distinct())
        {
            var single = (await Store.GetRevisionAsync(key.PageId, key.Revision))!;
            var found = Assert.Single(batch, r => r.PageId == key.PageId && r.Revision == key.Revision);
            Assert.Equal((single.CreatedAt, single.CreatedBy, single.Snapshot.Title, single.Snapshot.Document.ToJsonString()), (found.CreatedAt, found.CreatedBy, found.Snapshot.Title, found.Snapshot.Document.ToJsonString()));
        }
        Assert.Equal(all.Count, (await Store.GetRevisionsAsync(all)).Count);
    }

    [Fact]
    public async Task Keys_that_do_not_exist_are_left_out_and_an_empty_list_gives_an_empty_answer()
    {
        await SeedRevisionsAsync(2, 2);
        Assert.Empty(await Store.GetRevisionsAsync([]));
        var batch = await Store.GetRevisionsAsync([new RevisionKey("P0000", 9), new RevisionKey("NOPE", 1), new RevisionKey("P0001", 2)]);
        Assert.Equal([new RevisionKey("P0001", 2)], batch.Select(r => new RevisionKey(r.PageId, r.Revision)));
    }

    [Fact]
    public async Task More_than_one_chunk_of_keys_is_read_whole_and_a_page_s_other_revisions_are_not_returned()
    {
        // 250 pages x 2 revisions: ask for revision 2 of each (250 keys = two chunks on a database) and revision 1 of none
        var all = await SeedRevisionsAsync(250, 2);
        var keys = all.Where(k => k.Revision == 2).ToList();
        Assert.Equal(250, keys.Count);
        var batch = await Store.GetRevisionsAsync(keys);
        Assert.Equal(250, batch.Count);
        Assert.All(batch, r => Assert.Equal(2, r.Revision));
        Assert.Equal(keys.Select(k => k.PageId).Order(StringComparer.Ordinal), batch.Select(r => r.PageId).Order(StringComparer.Ordinal));
        Assert.All(batch, r => Assert.Equal($"{r.PageId} r2", r.Snapshot.Title));
    }
}

public sealed class SiteStorePhase4MemoryTests : SiteStorePhase4Tests
{
    protected override Task<ISiteStore> CreateAsync() => Task.FromResult<ISiteStore>(new InMemorySiteStore());
}

public sealed class SiteStorePhase4SqliteTests : SiteStorePhase4Tests
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-site-p4-{Guid.NewGuid():N}.db");
    private ServiceProvider _services = null!;

    private string ConnectionString => $"Data Source={_file}";

    protected override Task<ISiteStore> CreateAsync()
    {
        _services = new ServiceCollection().AddDbContextFactory<SiteDbContext>(o => o.UseSqlite(ConnectionString)).BuildServiceProvider();
        return Task.FromResult<ISiteStore>(new EfCoreSiteStore<SiteDbContext>(_services));
    }

    protected override async Task CleanupAsync()
    {
        await _services.DisposeAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
    }

    private void Sql(string sql)
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public async Task Rows_of_before_phase_4_read_the_site_choices_as_null_the_page_choices_as_default_and_the_warnings_as_none()
    {
        await Store.SaveSiteAsync(NewSite(), true);
        await Store.SavePageAsync(NewPage("P1", slug: "a") with { Header = "none", Footer = "none" }, true, null, 50);
        await Store.CommitPublishAsync(new PublishCommit { SiteId = "S1", Version = NewVersion("V1", 1, ["w"]), Files = [new VersionFileRecord("/index.html", "text/html", 200, "x", "e")] });
        Sql("UPDATE QdSiteSites SET Header = 'x', Footer = 'y'; UPDATE QdSiteSites SET Header = NULL, Footer = NULL; UPDATE QdSitePages SET Header = NULL, Footer = NULL; UPDATE QdSiteVersions SET Warnings = NULL");
        var site = (await Store.GetSiteAsync("S1"))!;
        Assert.Equal((null, null), (site.Header, site.Footer));
        var page = (await Store.GetPageAsync("P1"))!;
        Assert.Equal(("default", "default"), (page.Header, page.Footer));
        Assert.Empty((await Store.GetVersionAsync("V1"))!.Warnings);
        // an empty text id is no id either
        Sql("UPDATE QdSiteSites SET Header = ''");
        Assert.Null((await Store.GetSiteAsync("S1"))!.Header);
    }

    [Fact]
    public async Task The_parts_table_and_its_index_have_the_names_of_the_node_store()
    {
        await Store.CountSitesAsync();
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        List<string> Names(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var names = new List<string>();
            while (reader.Read()) names.Add(reader.GetString(0));
            return names;
        }
        Assert.Equal(["CreatedAt", "CreatedBy", "Document", "Id", "Kind", "Name", "Revision", "SiteId", "UpdatedAt", "UpdatedBy"], Names("SELECT name FROM pragma_table_info('QdSiteParts')").Order(StringComparer.Ordinal));
        Assert.Contains("IX_QdSiteParts_SiteId_Kind", Names("SELECT name FROM sqlite_master WHERE type = 'index'"));
        Assert.Contains("Header", Names("SELECT name FROM pragma_table_info('QdSiteSites')"));
        Assert.Contains("Footer", Names("SELECT name FROM pragma_table_info('QdSitePages')"));
        Assert.Contains("Warnings", Names("SELECT name FROM pragma_table_info('QdSiteVersions')"));
    }

    [Fact]
    public async Task Part_columns_hold_the_document_without_a_width_and_the_kind_as_text()
    {
        await Store.SavePartAsync(NewPart("T1", "template"), true);
        await Store.SavePartAsync(NewPart("T2", "footer"), true);
        Assert.Equal(["template"], (await Store.ListPartsAsync("S1")).Where(p => p.Id == "T1").Select(p => p.Kind));
    }
}
