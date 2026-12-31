using System.Reflection;
using Microsoft.Data.Sqlite;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>siteRevision</c> on a version: the site's revision at the moment it was built, set once, untouched by activation (port of the Node <c>site-version-revision.test.ts</c>).
/// This server never renders: a version is a hand-made build uploaded with <c>POST /versions</c>.
/// </summary>
public abstract class SiteVersionRevisionTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    [SkippableFact]
    public async Task A_version_made_before_the_field_answers_without_it()
    {
        // the column is emptied with SQLite's own SQL or the in-memory record is edited: neither is possible on a real engine
        Skip.If(RealEngine, "writes into the SQLite file or the in-memory record");
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var v1 = await A.Publish(siteId, [Id(site, "homePageId")]);
        // a version of before: no value stored (memory: the record has none; SQL: the column is NULL)
        if (H.DbFile != null)
        {
            using var connection = new SqliteConnection($"Data Source={H.DbFile};Pooling=False");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE QdSiteVersions SET SiteRevision = NULL";
            command.ExecuteNonQuery();
        }
        else
        {
            var store = H.Host.Services.GetService(typeof(ISiteStore))!;
            var versions = (Dictionary<string, VersionRecord>)store.GetType().GetField("_versions", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store)!;
            versions[Id(v1)] = versions[Id(v1)] with { SiteRevision = null };
        }
        var one = (await A.Get($"/versions/{Id(v1)}")).Body!.AsObject();
        Assert.False(one.ContainsKey("siteRevision"));
        var list = (await A.Get($"/sites/{siteId}/versions")).Body!["items"]![0]!.AsObject();
        Assert.False(list.ContainsKey("siteRevision"));
    }

    [SkippableFact]
    public async Task Is_the_site_revision_at_publish_listed_and_fetched_and_activation_leaves_it_alone()
    {
        await Start();
        var site = await A.Site();
        var siteId = Id(site);
        var v1 = await A.Publish(siteId, [Id(site, "homePageId")]);
        var r1 = (await A.Get($"/sites/{siteId}")).Body!["revision"]!.GetValue<int>();
        Assert.Equal(r1, v1["siteRevision"]!.GetValue<int>());
        await A.Put($"/sites/{siteId}", """{ "title": "Saved later" }""");
        var r2 = (await A.Get($"/sites/{siteId}")).Body!["revision"]!.GetValue<int>();
        Assert.True(r2 > r1);
        var v2 = await A.Publish(siteId, []);
        Assert.Equal(r2, v2["siteRevision"]!.GetValue<int>());
        var activated = await A.Post($"/versions/{Id(v1)}/activate");
        Assert.Equal(r1, activated.Body!["siteRevision"]!.GetValue<int>());
        Assert.Equal(r1, (await A.Get($"/versions/{Id(v1)}")).Body!["siteRevision"]!.GetValue<int>());
        var list = (await A.Get($"/sites/{siteId}/versions")).Body!["items"]!.AsArray().ToDictionary(x => x!["number"]!.GetValue<int>(), x => x!["siteRevision"]!.GetValue<int>());
        Assert.Equal(r1, list[1]);
        Assert.Equal(r2, list[2]);
    }
}

public sealed class SiteVersionRevisionMemoryTests() : SiteVersionRevisionTests(SiteStoreKind.Memory);

public sealed class SiteVersionRevisionSqliteTests() : SiteVersionRevisionTests(SiteStoreKind.Sqlite);
