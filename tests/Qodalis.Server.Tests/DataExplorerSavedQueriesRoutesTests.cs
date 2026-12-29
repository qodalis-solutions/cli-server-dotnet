using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Extensions;
using Qodalis.Server.Services;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The memory store with a way to empty it between tests.</summary>
internal sealed class ClearableSavedQueryStore : MemoryDataExplorerSavedQueryStore
{
    public void Clear() => Items.Clear();
}

/// <summary>A provider that only executes; the saved query routes need sources (a SQL one, a restricted SQL one, a restricted document one).</summary>
internal sealed class PlainDataExplorerProvider : IDataExplorerProvider
{
    public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(FollowupProvider.OkResult());
}

/// <summary>The server of the saved query route tests: the users plugin protecting it, three sources, one memory store, one audit store.</summary>
public sealed class SavedQueriesServerFixture : IAsyncLifetime
{
    public UsersTestHost Host { get; private set; } = null!;
    internal ClearableSavedQueryStore Store { get; } = new();
    internal ListAuditStore Audit { get; } = new();
    public Dictionary<string, string> Tokens { get; } = [];
    public Dictionary<string, string> Ids { get; } = [];
    public string Root { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        Host = await UsersTestHost.StartAsync(configureQd: qd =>
        {
            qd.Services.AddSingleton<IDataExplorerSavedQueryStore>(Store);
            qd.Services.AddSingleton<IAuditStore>(Audit);
            qd.AddDataExplorerProvider(new PlainDataExplorerProvider(), o => { o.Name = "main"; o.Description = "main"; });
            qd.AddDataExplorerProvider(new PlainDataExplorerProvider(), o => { o.Name = "secret"; o.Description = "secret"; o.RequiredPermissions = ["data:secret"]; });
            qd.AddDataExplorerProvider(new PlainDataExplorerProvider(), o => { o.Name = "docs"; o.Description = "docs"; o.Language = DataExplorerLanguage.Json; o.RequiredPermissions = ["data:docs"]; });
        });
        Root = await Host.RootTokenAsync();
        await User("owner", "data:query");
        await User("other", "data:query");
        await User("manager", "data:query", "data:manage");
        await User("secretuser", "data:query", "data:secret");
        await User("secretmgr", "data:query", "data:secret", "data:manage");
        await User("docsuser", "data:query", "data:docs");
        await User("nodata", "commands:execute");
        await User("wild", "data:*");
    }

    private async Task User(string name, params string[] permissions)
    {
        await Host.CreateGroupAsync(Root, $"{name}-group", permissions);
        var created = await Host.CreateUserAsync(Root, name, $"{name}-pass1", [$"{name}-group"]);
        Ids[name] = created.GetProperty("id").GetString()!;
        Tokens[name] = (await Host.LoginAsync(name, $"{name}-pass1")).Token;
    }

    public Task DisposeAsync() => Host.DisposeAsync().AsTask();
}

/// <summary>
/// The saved query rules through the routes with the users plugin (private by default, shared for the people who may
/// use the source, <c>data:manage</c> for everything shared). Port of the "saved queries over the routes" part of
/// Node's <c>data-explorer-saved-queries.test.ts</c>.
/// </summary>
public sealed class DataExplorerSavedQueriesRoutesTests : IClassFixture<SavedQueriesServerFixture>
{
    private const string Sq = "/api/qd/data-explorer/saved-queries";
    private const string De = "/api/qd/data-explorer";
    private static readonly object Missing = new();

    private readonly SavedQueriesServerFixture _f;

    public DataExplorerSavedQueriesRoutesTests(SavedQueriesServerFixture fixture)
    {
        _f = fixture;
        // every test starts from an empty store
        _f.Store.Clear();
        _f.Audit.Entries.Clear();
    }

    private async Task<(int Status, JsonElement Body)> Send(HttpMethod method, string url, string who, object? body = null)
    {
        var res = await _f.Host.SendAsync(method, url, who == "none" ? null : _f.Tokens[who], body);
        var text = await res.Content.ReadAsStringAsync();
        JsonElement json = default;
        if (text.Length > 0) { try { json = JsonSerializer.Deserialize<JsonElement>(text); } catch (JsonException) { } }
        return ((int)res.StatusCode, json);
    }

    private Task<(int Status, JsonElement Body)> Get(string url, string who = "owner") => Send(HttpMethod.Get, Sq + url, who);
    private Task<(int Status, JsonElement Body)> Post(object body, string who = "owner") => Send(HttpMethod.Post, Sq, who, body);
    private Task<(int Status, JsonElement Body)> Put(string id, object body, string who = "owner") => Send(HttpMethod.Put, $"{Sq}/{id}", who, body);
    private Task<(int Status, JsonElement Body)> Del(string id, string who = "owner") => Send(HttpMethod.Delete, $"{Sq}/{id}", who);

    /// <summary>A request body: the defaults of Node's <c>body()</c>, with the given keys replaced (the value <see cref="Missing"/> removes a key).</summary>
    private static Dictionary<string, object?> Body(params (string Key, object? Value)[] over)
    {
        var body = new Dictionary<string, object?> { ["name"] = "My query", ["description"] = "about it", ["source"] = "main", ["query"] = "SELECT 1" };
        foreach (var (key, value) in over)
        {
            if (ReferenceEquals(value, Missing)) body.Remove(key); else body[key] = value;
        }
        return body;
    }

    private static Dictionary<string, object?> WithVersion(Dictionary<string, object?> body, object? version)
    {
        body["version"] = version;
        return body;
    }

    private async Task<string[]> Names(string who, string qs = "")
    {
        var (status, body) = await Get(qs, who);
        Assert.Equal(200, status);
        return body.GetProperty("items").EnumerateArray().Select(q => q.GetProperty("name").GetString()!).ToArray();
    }

    private static string Str(JsonElement e, string name) => e.GetProperty(name).GetString()!;

    [Fact]
    public async Task Creates_APrivateQuery_201WithTheWholeSavedQuery_TheOwnerAndLanguageFromTheServer()
    {
        var (status, created) = await Post(Body(("parameters", new { id = 7 }), ("language", "json")));
        Assert.Equal(201, status);
        Assert.Equal(("My query", "about it", "main", "sql", "SELECT 1", false, _f.Ids["owner"], "owner", 1),
            (Str(created, "name"), Str(created, "description"), Str(created, "source"), Str(created, "language"), Str(created, "query"),
                created.GetProperty("shared").GetBoolean(), Str(created, "ownerId"), Str(created, "ownerName"), created.GetProperty("version").GetInt32()));
        Assert.Equal(7, created.GetProperty("parameters").GetProperty("id").GetInt32());
        Assert.Equal(
            ["createdAt", "description", "id", "language", "name", "ownerId", "ownerName", "parameters", "query", "shared", "source", "updatedAt", "version"],
            created.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(Str(created, "createdAt"), DateTimeOffset.Parse(Str(created, "createdAt")).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"));
        var (_, again) = await Get($"/{Str(created, "id")}");
        Assert.Equal(created.GetRawText(), again.GetRawText());
    }

    [Fact]
    public async Task Trims_TheName_DefaultsTheDescription_AndIgnoresAClientSentOwnerVersionIdAndTimestamps()
    {
        var body = Body(("name", "  spaced  "), ("description", Missing), ("ownerId", "someone-else"), ("ownerName", "Mallory"), ("version", 41), ("id", "chosen"),
            ("createdAt", "2000-01-01T00:00:00.000Z"), ("updatedAt", "2000-01-01T00:00:00.000Z"));
        var (status, created) = await Post(body);
        Assert.Equal(201, status);
        Assert.Equal(("spaced", "", _f.Ids["owner"], "owner", 1), (Str(created, "name"), Str(created, "description"), Str(created, "ownerId"), Str(created, "ownerName"), created.GetProperty("version").GetInt32()));
        Assert.NotEqual("chosen", Str(created, "id"));
        Assert.False(Str(created, "createdAt").StartsWith("2000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APrivateQueryIsInvisibleToAnotherUser_404OnGetPutAndDelete_NeverA403_AbsentFromEveryList()
    {
        var (_, created) = await Post(Body(("name", "secret plan")));
        var id = Str(created, "id");
        Assert.Equal(404, (await Get($"/{id}", "other")).Status);
        Assert.Equal(404, (await Put(id, WithVersion(Body(("name", "hijack")), 1), "other")).Status);
        Assert.Equal(404, (await Del(id, "other")).Status);
        Assert.Equal(404, (await Get($"/{id}", "manager")).Status);
        Assert.Equal(404, (await Del(id, "manager")).Status);
        Assert.Equal(404, (await Get($"/{id}", "wild")).Status);
        foreach (var scope in new[] { "all", "shared", "mine" }) Assert.Empty(await Names("other", $"?scope={scope}"));
        Assert.Empty(await Names("manager", "?scope=all"));
        Assert.Equal(["secret plan"], await Names("owner", "?scope=mine"));
        var (status, kept) = await Get($"/{id}");
        Assert.Equal(200, status);
        Assert.Equal(("secret plan", 1), (Str(kept, "name"), kept.GetProperty("version").GetInt32()));
    }

    [Fact]
    public async Task AnUnknownIdAnswers404OnGetPutAndDelete()
    {
        Assert.Equal(404, (await Get("/nope")).Status);
        Assert.Equal(404, (await Put("nope", WithVersion(Body(), 1))).Status);
        Assert.Equal(404, (await Del("nope")).Status);
    }

    [Fact]
    public async Task Lists_WithPagingQScopeAndSource_DefaultPage1Size20_BadPagingIs400()
    {
        foreach (var n in new[] { "c", "A", "b" }) Assert.Equal(201, (await Post(Body(("name", n), ("description", n == "b" ? "needle inside" : "")))).Status);
        var (_, all) = await Get("");
        Assert.Equal(["A", "b", "c"], all.GetProperty("items").EnumerateArray().Select(q => Str(q, "name")));
        Assert.Equal(3, all.GetProperty("total").GetInt32());
        var (_, page2) = await Get("?page=2&size=2");
        Assert.Equal(["c"], page2.GetProperty("items").EnumerateArray().Select(q => Str(q, "name")));
        Assert.Equal(3, page2.GetProperty("total").GetInt32());
        Assert.Equal(["A", "b"], (await Get("?size=2")).Body.GetProperty("items").EnumerateArray().Select(q => Str(q, "name")));
        Assert.Equal(["b"], await Names("owner", "?q=NEEDLE"));
        Assert.Equal(["A", "b", "c"], await Names("owner", "?source=main"));
        Assert.Empty(await Names("owner", "?source=docs"));
        Assert.Empty(await Names("owner", "?scope=shared"));
        foreach (var bad in new[] { "?page=0", "?page=x", "?size=0", "?size=101", "?scope=weird", "?size=1.5" })
            Assert.Equal(400, (await Get(bad)).Status);
    }

    [Fact]
    public async Task ASharedQueryIsListedOnlyForCallersWhoMayUseItsSource()
    {
        var (_, shared) = await Post(Body(("name", "for secret"), ("source", "secret"), ("shared", true)), "secretmgr");
        Assert.Equal(["for secret"], await Names("secretuser"));
        Assert.Equal(["for secret"], await Names("secretmgr", "?scope=mine"));
        foreach (var who in new[] { "owner", "other", "manager", "docsuser" })
        {
            Assert.Empty(await Names(who));
            Assert.Equal(404, (await Get($"/{Str(shared, "id")}", who)).Status);
        }
        Assert.Equal(200, (await Get($"/{Str(shared, "id")}", "secretuser")).Status);
        // the caller may not name a source they may not use
        Assert.Equal(400, (await Post(Body(("source", "secret")), "owner")).Status);
        Assert.Equal(400, (await Post(Body(("source", "secret")), "manager")).Status);
    }

    [Fact]
    public async Task AnAnySourceSharedQueryFollowsTheLanguageRule_VisibleToCallersWhoMayUseAtLeastOneSourceOfThatLanguage()
    {
        var (_, sql) = await Post(Body(("name", "any sql"), ("source", null), ("language", "sql"), ("shared", true)), "manager");
        var (_, json) = await Post(Body(("name", "any json"), ("source", null), ("language", "json"), ("shared", true)), "manager");
        Assert.Equal(JsonValueKind.Null, sql.GetProperty("source").ValueKind);
        Assert.Equal("sql", Str(sql, "language"));
        Assert.Equal(["any sql"], await Names("owner"));
        Assert.Equal(["any json", "any sql"], await Names("docsuser"));
        Assert.Equal(404, (await Get($"/{Str(json, "id")}", "owner")).Status);
        Assert.Equal(200, (await Get($"/{Str(json, "id")}", "docsuser")).Status);
        // for a source: its own queries plus the any-source ones of its language
        Assert.Equal(201, (await Post(Body(("name", "on main")), "manager")).Status);
        Assert.Equal(["any sql"], await Names("owner", "?source=main"));
        Assert.Equal(["any sql", "on main"], await Names("manager", "?source=main"));
        Assert.Equal(["any json"], await Names("docsuser", "?source=docs"));
    }

    [Fact]
    public async Task Sharing_Editing_UnsharingAndDeletingASharedQueryNeedDataManage_403WithoutIt_SuccessWithIt()
    {
        var (forbidden, refused) = await Post(Body(("shared", true)), "owner");
        Assert.Equal(403, forbidden);
        Assert.Equal("forbidden", Str(refused, "errorCode"));
        var (_, mine) = await Post(Body(("name", "private mine")));
        // an owner cannot share their own private query without the permission
        Assert.Equal(403, (await Put(Str(mine, "id"), WithVersion(Body(("name", "private mine"), ("shared", true)), 1))).Status);
        // a manager cannot see a private one, so the owner's stays 404 to them
        Assert.Equal(404, (await Put(Str(mine, "id"), WithVersion(Body(("name", "private mine"), ("shared", true)), 1), "manager")).Status);

        var (_, shared) = await Post(Body(("name", "team query"), ("shared", true)), "manager");
        var id = Str(shared, "id");
        Assert.True(shared.GetProperty("shared").GetBoolean());
        Assert.Equal(["private mine", "team query"], await Names("owner"));
        Assert.Equal(200, (await Get($"/{id}", "owner")).Status);
        // another holder of data:query changes nothing
        Assert.Equal(403, (await Put(id, WithVersion(Body(("name", "team query v2"), ("shared", true)), 1), "owner")).Status);
        Assert.Equal(403, (await Put(id, WithVersion(Body(("name", "team query"), ("shared", false)), 1), "owner")).Status);
        Assert.Equal(403, (await Del(id, "owner")).Status);
        Assert.Equal(403, (await Del(id, "other")).Status);
        var (_, untouched) = await Get($"/{id}");
        Assert.Equal(("team query", 1), (Str(untouched, "name"), untouched.GetProperty("version").GetInt32()));
        // any manager (not only the owner) edits, unshares, and deletes
        var (_, edited) = await Put(id, WithVersion(Body(("name", "team query v2"), ("shared", true)), 1), "wild");
        Assert.Equal(("team query v2", 2, _f.Ids["manager"], "manager"), (Str(edited, "name"), edited.GetProperty("version").GetInt32(), Str(edited, "ownerId"), Str(edited, "ownerName")));
        var (_, unshared) = await Put(id, WithVersion(Body(("name", "team query v2"), ("shared", false)), 2), "manager");
        Assert.Equal((false, 3), (unshared.GetProperty("shared").GetBoolean(), unshared.GetProperty("version").GetInt32()));
        Assert.Equal(404, (await Get($"/{id}", "owner")).Status);
        var (_, again) = await Put(id, WithVersion(Body(("name", "team query v2"), ("shared", true)), 3), "manager");
        Assert.True(again.GetProperty("shared").GetBoolean());
        Assert.Equal(204, (await Del(Str(again, "id"), "manager")).Status);
        Assert.Equal(404, (await Get($"/{Str(again, "id")}", "manager")).Status);
    }

    private Task<DataExplorerSavedQuery> Seed(string name, string ownerKey, string? source = "main", bool shared = false) =>
        _f.Store.CreateAsync(new DataExplorerSavedQueryInput { Name = name, Source = source, Language = "sql", Query = "SELECT 1", Shared = shared },
            new DataExplorerSavedQueryOwner(_f.Ids[ownerKey], ownerKey));

    [Fact]
    public async Task AnOwnerWithoutDataManageCanReadTheirOwnSharedQuery_ButNotChangeIt_AndAManagerEditingItLeavesTheOwnerUnchanged()
    {
        var created = await Seed("shared by owner", "owner", shared: true);
        var (_, read) = await Get($"/{created.Id}");
        Assert.Equal(_f.Ids["owner"], Str(read, "ownerId"));
        Assert.Equal(["shared by owner"], await Names("owner", "?scope=mine"));
        Assert.Equal(403, (await Put(created.Id, WithVersion(Body(("name", "x"), ("shared", true)), 1))).Status);
        Assert.Equal(403, (await Del(created.Id)).Status);
        var (status, edited) = await Put(created.Id, WithVersion(Body(("name", "edited by manager"), ("shared", true)), 1), "manager");
        Assert.Equal(200, status);
        Assert.Equal(("edited by manager", _f.Ids["owner"], "owner", created.CreatedAt), (Str(edited, "name"), Str(edited, "ownerId"), Str(edited, "ownerName"), Str(edited, "createdAt")));
    }

    [Fact]
    public async Task APrivateQueryCanBeChangedAndDeletedByItsOwnerAlone_AndTheOwnerNeverChanges()
    {
        var (_, created) = await Post(Body(("name", "p")));
        var id = Str(created, "id");
        var update = WithVersion(Body(("name", "p2"), ("query", "SELECT 2"), ("description", "")), 1);
        update["ownerId"] = "someone";
        update["ownerName"] = "x";
        var (status, res) = await Put(id, update);
        Assert.Equal(200, status);
        Assert.Equal(("p2", "SELECT 2", 2, _f.Ids["owner"], "owner"), (Str(res, "name"), Str(res, "query"), res.GetProperty("version").GetInt32(), Str(res, "ownerId"), Str(res, "ownerName")));
        Assert.Equal(404, (await Del(id, "other")).Status);
        Assert.Equal(204, (await Del(id)).Status);
        Assert.Equal(404, (await Get($"/{id}")).Status);
    }

    [Fact]
    public async Task AVersionThatIsNotTheStoredOneAnswers409WithTheCurrentQuery_TheVersionGrowsByOneWithEachUpdate()
    {
        var (_, created) = await Post(Body(("name", "v")));
        var id = Str(created, "id");
        var (_, v2) = await Put(id, WithVersion(Body(("name", "v-two")), 1));
        Assert.Equal(2, v2.GetProperty("version").GetInt32());
        var (conflict, body) = await Put(id, WithVersion(Body(("name", "v-late")), 1));
        Assert.Equal(409, conflict);
        Assert.Equal(JsonValueKind.String, body.GetProperty("error").ValueKind);
        Assert.Equal("version_conflict", Str(body, "errorCode"));
        Assert.Equal(v2.GetRawText(), body.GetProperty("current").GetRawText());
        var (ahead, aheadBody) = await Put(id, WithVersion(Body(("name", "v-ahead")), 5));
        Assert.Equal(409, ahead);
        Assert.Equal(2, aheadBody.GetProperty("current").GetProperty("version").GetInt32());
        Assert.Equal("v-two", Str((await Get($"/{id}")).Body, "name"));
        var results = await Task.WhenAll(Enumerable.Range(1, 4).Select(i => Put(id, WithVersion(Body(("name", $"v-{i}")), 2))));
        Assert.Equal([200, 409, 409, 409], results.Select(r => r.Status).Order());
    }

    [Fact]
    public async Task ItDoesNotHandAConflictingQueryToACallerWhoMayNoLongerSeeIt()
    {
        var (_, shared) = await Post(Body(("name", "s"), ("shared", true)), "manager");
        var id = Str(shared, "id");
        // the manager makes it private in between: a stale update by another manager cannot read it
        Assert.Equal(200, (await Put(id, WithVersion(Body(("name", "s"), ("shared", false)), 1), "manager")).Status);
        Assert.Equal(404, (await Put(id, WithVersion(Body(("name", "s2"), ("shared", true)), 1), "wild")).Status);
    }

    [Fact]
    public async Task ValidatesEveryField_400WithAMessage()
    {
        async Task Bad(params (string Key, object? Value)[] over)
        {
            var (status, body) = await Post(Body(over));
            Assert.True(status == 400, string.Join(",", over.Select(o => o.Key)) + " answered " + status);
            Assert.Equal(JsonValueKind.String, body.GetProperty("error").ValueKind);
        }
        async Task Ok(params (string Key, object? Value)[] over) => Assert.Equal(201, (await Post(Body(over))).Status);
        await Bad(("name", Missing));
        await Bad(("name", ""));
        await Bad(("name", "   "));
        await Bad(("name", 5));
        await Bad(("name", new string('n', 121)));
        await Ok(("name", new string('n', 120)));
        await Ok(("name", $" {new string('n', 120)} "));
        await Bad(("description", 5));
        await Bad(("description", new string('d', 501)));
        await Ok(("description", new string('d', 500)));
        await Bad(("query", Missing));
        await Bad(("query", ""));
        await Bad(("query", "  \n "));
        await Bad(("query", 7));
        await Bad(("query", new string('q', 100_001)));
        await Ok(("query", new string('q', 100_000)));
        await Bad(("parameters", new[] { 1 }));
        await Bad(("parameters", "x"));
        await Bad(("parameters", new { big = new string('x', 20_000) }));
        await Ok(("parameters", new { ok = new string('x', 19_000) }));
        await Bad(("shared", "yes"));
        await Bad(("source", 5));
        await Bad(("source", "unknown"));
        await Bad(("source", "secret"));
        await Bad(("source", null), ("language", Missing));
        await Bad(("source", null), ("language", ""));
        await Bad(("source", null), ("language", "cobol"));
        await Bad(("source", null), ("language", 5));
        Assert.Equal(400, (await Send(HttpMethod.Post, Sq, "owner", "[1]")).Status);
        var (_, one) = await Post(Body());
        Assert.Equal(400, (await Put(Str(one, "id"), WithVersion(Body(), "x"))).Status);
        var (_, two) = await Post(Body());
        Assert.Equal(400, (await Put(Str(two, "id"), Body())).Status);
        var (_, three) = await Post(Body());
        Assert.Equal(400, (await Put(Str(three, "id"), WithVersion(Body(("name", "")), 1))).Status);
    }

    [Fact]
    public async Task TakesTheLanguageFromTheSource_AndIgnoresADifferentOneFromTheClient()
    {
        var (_, created) = await Post(Body(("source", "main"), ("language", "json")));
        Assert.Equal("sql", Str(created, "language"));
        var (_, updated) = await Put(Str(created, "id"), WithVersion(Body(("source", "main"), ("language", "json")), 1));
        Assert.Equal("sql", Str(updated, "language"));
    }

    [Fact]
    public async Task AnAnySourceQueryNeedsALanguage_TheServersSourceLanguagesAreTheChoices()
    {
        var (_, created) = await Post(Body(("source", null), ("language", "json")));
        Assert.Equal(JsonValueKind.Null, created.GetProperty("source").ValueKind);
        Assert.Equal("json", Str(created, "language"));
        var (_, moved) = await Put(Str(created, "id"), WithVersion(Body(("source", "main")), 1));
        Assert.Equal(("main", "sql"), (Str(moved, "source"), Str(moved, "language")));
    }

    [Fact]
    public async Task LimitsAnOwnerTo500SavedQueries_400WithAMessage_OtherOwnersAreUnaffected_DeletingMakesRoom()
    {
        for (var i = 0; i < DataExplorerSavedQueryLimits.MaxPerOwner; i++) await Seed($"bulk {i}", "owner");
        var (status, refused) = await Post(Body(("name", "one too many")));
        Assert.Equal(400, status);
        Assert.Contains("500", Str(refused, "error"));
        Assert.Equal(201, (await Post(Body(("name", "other can")), "other")).Status);
        var first = (await Get("?size=1")).Body.GetProperty("items")[0];
        Assert.Equal(204, (await Del(Str(first, "id"))).Status);
        Assert.Equal(201, (await Post(Body(("name", "room again")))).Status);
    }

    [Fact]
    public async Task ASavedQueryWhoseSourceNoLongerExistsStays_ListedForItsOwner_AndForManagersWhenShared_ByNameAsStored()
    {
        var mine = await Seed("orphan mine", "owner", "removed-source");
        var shared = await Seed("orphan shared", "other", "removed-source", shared: true);
        Assert.Equal(["orphan mine"], await Names("owner"));
        Assert.Equal("removed-source", Str((await Get($"/{mine.Id}")).Body, "source"));
        Assert.Equal(["orphan shared"], await Names("other"));
        Assert.Equal(["orphan shared"], await Names("manager"));
        Assert.Equal(404, (await Get($"/{shared.Id}", "owner")).Status);
        Assert.Equal("removed-source", Str((await Get($"/{shared.Id}", "manager")).Body, "source"));
        // a manager can still edit the orphan, keeping its source; naming another removed source is refused
        var (status, edited) = await Put(shared.Id, new { name = "orphan shared 2", query = "SELECT 9", source = "removed-source", shared = true, version = 1 }, "manager");
        Assert.Equal(200, status);
        Assert.Equal(("removed-source", "sql", "orphan shared 2"), (Str(edited, "source"), Str(edited, "language"), Str(edited, "name")));
        Assert.Equal(400, (await Put(shared.Id, new { name = "x", query = "SELECT 9", source = "other-gone", shared = true, version = 2 }, "manager")).Status);
        Assert.Equal(204, (await Del(shared.Id, "manager")).Status);
    }

    [Fact]
    public async Task TheGateStillRequiresDataQueryForEverySavedQueryRoute()
    {
        Assert.Equal(403, (await Get("", "nodata")).Status);
        Assert.Equal(403, (await Post(Body(), "nodata")).Status);
        Assert.Equal(403, (await Get("/x", "nodata")).Status);
        Assert.Equal(403, (await Put("x", WithVersion(Body(), 1), "nodata")).Status);
        Assert.Equal(403, (await Del("x", "nodata")).Status);
        Assert.Equal(401, (await Get("", "none")).Status);
    }

    [Fact]
    public async Task GetSources_ReportsSavedQueriesAndManageSavedQueriesForEachUser()
    {
        async Task<string> Caps(string who)
        {
            var (status, sources) = await Send(HttpMethod.Get, De + "/sources", who);
            Assert.Equal(200, status);
            return string.Join(";", sources.EnumerateArray().Select(s =>
                $"{Str(s, "name")},{s.GetProperty("capabilities").GetProperty("savedQueries").GetBoolean()},{s.GetProperty("capabilities").GetProperty("manageSavedQueries").GetBoolean()}"));
        }
        Assert.Equal("main,True,False", await Caps("owner"));
        Assert.Equal("main,True,True", await Caps("manager"));
        Assert.Equal("main,True,False;docs,True,False", await Caps("docsuser"));
        Assert.Equal("main,True,True;secret,True,True", await Caps("secretmgr"));
        // a wildcard grant (data:*) and the administrator group (*) hold data:manage
        Assert.Equal("main,True,True;secret,True,True;docs,True,True", await Caps("wild"));
        var (_, asRoot) = await Send(HttpMethod.Get, De + "/sources", "none");
        _ = asRoot;
        var rootSources = await _f.Host.SendAsync(HttpMethod.Get, De + "/sources", _f.Root);
        Assert.Equal(200, (int)rootSources.StatusCode);
        Assert.All((await UsersTestHost.ReadJsonAsync(rootSources)).EnumerateArray(), s => Assert.True(s.GetProperty("capabilities").GetProperty("manageSavedQueries").GetBoolean()));
    }

    [Fact]
    public async Task AuditsCreateUpdateAndDeleteAsDataSavedQuery_WithIdNameSharedAndAction_NeverTheQueryText()
    {
        const string marker = "SELECT secret_marker_text FROM t";
        var (_, created) = await Post(Body(("name", "audited"), ("query", marker)), "manager");
        var (_, updated) = await Put(Str(created, "id"), WithVersion(Body(("name", "audited 2"), ("query", $"{marker} WHERE 1"), ("shared", true)), 1), "manager");
        Assert.Equal(204, (await Del(Str(created, "id"), "manager")).Status);
        var entries = _f.Audit.Entries.Where(e => e.Event == "data_saved_query").ToList();
        var forId = entries.Where(e => (string?)e.Properties!["id"] == Str(created, "id")).ToList();
        Assert.Equal(3, forId.Count);
        var byAction = forId.ToDictionary(e => (string)e.Properties!["action"]!);
        Assert.Equal(("manager", "audited", "audited", false), (byAction["create"].Username, byAction["create"].Details, byAction["create"].Properties!["name"], byAction["create"].Properties!["shared"]));
        Assert.Equal(("audited 2", true), (byAction["update"].Properties!["name"], byAction["update"].Properties!["shared"]));
        Assert.Equal(("audited 2", true), (byAction["delete"].Properties!["name"], byAction["delete"].Properties!["shared"]));
        Assert.Equal(2, updated.GetProperty("version").GetInt32());
        Assert.DoesNotContain("secret_marker_text", JsonSerializer.Serialize(entries));
        // a refused write is not audited
        var before = _f.Audit.Entries.Count(e => e.Event == "data_saved_query");
        Assert.Equal(403, (await Post(Body(("shared", true)), "owner")).Status);
        Assert.Equal(before, _f.Audit.Entries.Count(e => e.Event == "data_saved_query"));
    }
}
