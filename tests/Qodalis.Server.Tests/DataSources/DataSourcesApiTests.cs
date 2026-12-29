using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Sql;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.DataSources;

/// <summary>The sources admin API (<c>/api/qd/data-explorer/admin/sources</c>, <c>/source-types</c>) with real SQLite files: contract, permissions, paging, errors, no secret in any body.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class DataSourcesApiTests
{
    private static DataExplorerSourceType Sqlite() => new()
    {
        Type = "sqlite", Title = "SQLite", ConnectionTypes = ["sqlite"], Language = DataExplorerLanguage.Sql, Dialect = DataExplorerDialect.Sqlite, Kind = DataExplorerKind.Relational,
        DefaultOutputFormat = DataExplorerOutputFormat.Table,
        Settings = [new QdConfigSettingDefinition { Key = "masking", Label = "Masking", Type = QdConfigEntryTypes.Enum, Validation = new QdConfigValidation { Options = ["strict", "results", "off"] } }],
        Create = (connection, _) => new SqlDataExplorerProvider($"Data Source={connection.Text("file")}"),
        Check = _ => Task.FromResult<string?>(null),
    };

    private static async Task<DataSourcesHost> Rig(bool withType = true, bool codeSource = false)
    {
        var h = await DataSourcesHost.StartAsync(types: _ => withType ? [Sqlite()] : [], noTypes: !withType, codeSource: codeSource);
        var file = Path.Combine(h.Dir.Path, "app.db");
        using (var db = new SqliteConnection($"Data Source={file}"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "create table t(a integer, b text); insert into t values (1,'x'),(2,'y')";
            cmd.ExecuteNonQuery();
        }
        await h.Connections.CreateAsync(new Qodalis.Server.Abstractions.Connections.QdConnectionInput { Name = "app", Type = "sqlite", Settings = new JsonObject { ["file"] = file } });
        return h;
    }

    private static int Status(HttpResponseMessage res) => (int)res.StatusCode;

    private static Task<JsonElement> Json(HttpResponseMessage res) => DataSourcesHost.Json(res);

    [Fact]
    public async Task GetSourceTypes_IsAPlainArrayOfTheInstalledTypesWithTheirSettings()
    {
        await using var h = await Rig();
        var res = await h.Get("/source-types", h.Querier);
        Assert.Equal(200, Status(res));
        var types = await Json(res);
        Assert.Equal(JsonValueKind.Array, types.ValueKind);
        var one = Assert.Single(types.EnumerateArray());
        Assert.Equal(["type", "title", "connectionTypes", "language", "dialect", "kind", "settings"], one.EnumerateObject().Select(p => p.Name));
        Assert.Equal("""["sqlite"]""", one.GetProperty("connectionTypes").GetRawText());
        Assert.Equal(("sql", "sqlite", "relational"), (one.GetProperty("language").GetString(), one.GetProperty("dialect").GetString(), one.GetProperty("kind").GetString()));
        Assert.Equal("masking", one.GetProperty("settings")[0].GetProperty("key").GetString());
    }

    [Fact]
    public async Task TheRoutes_AreServedWhenOnlyASourceTypeExists_NoSourceNoDataExplorerPlugin()
    {
        await using var h = await Rig();
        Assert.Equal("[]", (await Json(await h.Get("/sources", h.Querier))).GetRawText());
    }

    [Fact]
    public async Task Permissions_DataAdminIsNeeded_DataQueryAloneIs403_AnonymousIs401()
    {
        await using var h = await Rig();
        Assert.Equal(401, Status(await h.Get("/admin/sources", null)));
        Assert.Equal(403, Status(await h.Get("/admin/sources", h.Querier)));
        Assert.Equal(403, Status(await h.Post("/admin/sources", h.Querier, new { name = "a", connection = "app" })));
        Assert.Equal(403, Status(await h.Post("/admin/sources/test", h.Querier, new { connection = "app" })));
        Assert.Equal(403, Status(await h.Delete("/admin/sources/x", h.Querier)));
        Assert.Equal(200, Status(await h.Get("/admin/sources", h.Admin)));
        // the prefix keeps needing data:query
        Assert.Equal(403, Status(await h.Get("/admin/sources", h.OnlyAdmin)));
        Assert.Equal(200, Status(await h.Get("/source-types", h.Querier)));
    }

    [Fact]
    public async Task Create201_Get_ListPagedWithQ_UpdateWithExpectedVersion_Delete_AndTheSourceAnswersQueries()
    {
        await using var h = await Rig();
        var created = await h.Post("/admin/sources", h.Admin, new { name = "orders", description = "Orders", connection = "app", maxRows = 10 });
        Assert.Equal(201, Status(created));
        var body = await Json(created);
        Assert.Equal(["name", "description", "type", "connection", "readOnly", "timeoutMs", "maxRows", "origin", "version", "createdAt", "updatedAt", "state"], body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(("orders", "sqlite", "app", "stored", "ready", 1, true, 30000, 10),
            (body.GetProperty("name").GetString(), body.GetProperty("type").GetString(), body.GetProperty("connection").GetString(), body.GetProperty("origin").GetString(), body.GetProperty("state").GetString(),
             body.GetProperty("version").GetInt32(), body.GetProperty("readOnly").GetBoolean(), body.GetProperty("timeoutMs").GetInt32(), body.GetProperty("maxRows").GetInt32()));
        Assert.Equal(body.GetProperty("createdAt").GetString(), body.GetProperty("updatedAt").GetString());
        var query = await h.Run("orders", "select a from t order by a");
        Assert.True(query.Success);
        Assert.Equal(2, query.Rows!.Count);

        Assert.Equal(201, Status(await h.Post("/admin/sources", h.Admin, new { name = "extra", connection = "app" })));
        var list = await Json(await h.Get("/admin/sources?page=1&size=1", h.Admin));
        Assert.Equal(["items", "total"], list.EnumerateObject().Select(p => p.Name));
        Assert.Equal(2, list.GetProperty("total").GetInt32());
        Assert.Equal(1, list.GetProperty("items").GetArrayLength());
        Assert.Equal(["orders"], (await Json(await h.Get("/admin/sources?q=ord", h.Admin))).GetProperty("items").EnumerateArray().Select(s => s.GetProperty("name").GetString()));

        Assert.Equal(1, (await Json(await h.Get("/admin/sources/orders", h.Admin))).GetProperty("version").GetInt32());
        var put = await h.Put("/admin/sources/orders", h.Admin, new { description = "More", maxRows = 1, expectedVersion = 1 });
        Assert.Equal(200, Status(put));
        var updated = await Json(put);
        Assert.Equal(("More", 1, 2, "app"), (updated.GetProperty("description").GetString(), updated.GetProperty("maxRows").GetInt32(), updated.GetProperty("version").GetInt32(), updated.GetProperty("connection").GetString()));
        Assert.True((await h.Run("orders", "select a from t")).Truncated);

        var gone = await h.Delete("/admin/sources/orders", h.Admin);
        Assert.Equal(200, Status(gone));
        Assert.Equal("""{"deleted":true}""", (await Json(gone)).GetRawText());
        Assert.Equal(DataExplorerErrorCodes.UnknownSource, (await h.Run("orders", "select 1")).ErrorCode);
        Assert.Equal(404, Status(await h.Delete("/admin/sources/orders", h.Admin)));
    }

    [Fact]
    public async Task Errors_400InvalidWithFields_409Exists_409VersionConflict_404NotFound_409ReadOnlyOrigin()
    {
        await using var h = await Rig(codeSource: true);
        var bad = await h.Post("/admin/sources", h.Admin, new { name = "x y", connection = "nope", timeoutMs = -1 });
        Assert.Equal(400, Status(bad));
        var badBody = await Json(bad);
        Assert.Equal("invalid", badBody.GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.String, badBody.GetProperty("error").ValueKind);
        var fields = badBody.GetProperty("fields");
        Assert.True(fields.TryGetProperty("name", out _) && fields.TryGetProperty("connection", out _) && fields.TryGetProperty("timeoutMs", out _));
        Assert.Equal(201, Status(await h.Post("/admin/sources", h.Admin, new { name = "one", connection = "app" })));
        var dup = await h.Post("/admin/sources", h.Admin, new { name = "one", connection = "app" });
        Assert.Equal(409, Status(dup));
        Assert.Equal("exists", (await Json(dup)).GetProperty("code").GetString());
        Assert.Equal("exists", (await Json(await h.Post("/admin/sources", h.Admin, new { name = "codesrc", connection = "app" }))).GetProperty("code").GetString());
        var conflict = await h.Put("/admin/sources/one", h.Admin, new { description = "x", expectedVersion = 7 });
        Assert.Equal(409, Status(conflict));
        Assert.Equal("version_conflict", (await Json(conflict)).GetProperty("code").GetString());
        Assert.Equal(400, Status(await h.Put("/admin/sources/one", h.Admin, new { description = "x" })));
        var ghost = await h.Get("/admin/sources/ghost", h.Admin);
        Assert.Equal(404, Status(ghost));
        Assert.Equal("not_found", (await Json(ghost)).GetProperty("code").GetString());
        var ro = await h.Put("/admin/sources/codesrc", h.Admin, new { description = "x", expectedVersion = 1 });
        Assert.Equal(409, Status(ro));
        Assert.Equal("read_only_origin", (await Json(ro)).GetProperty("code").GetString());
        Assert.Equal("read_only_origin", (await Json(await h.Delete("/admin/sources/codesrc", h.Admin))).GetProperty("code").GetString());
        var coded = await Json(await h.Get("/admin/sources/codesrc", h.Admin));
        Assert.Equal(("code", "ready", ""), (coded.GetProperty("origin").GetString(), coded.GetProperty("state").GetString(), coded.GetProperty("connection").GetString()));
    }

    [Fact]
    public async Task PostTest_AnswersOkLatencyMs_AMissingConnectionIsOkFalse_NoConnectionIs400()
    {
        await using var h = await Rig();
        var ok = await h.Post("/admin/sources/test", h.Admin, new { connection = "app" });
        Assert.Equal(200, Status(ok));
        var okBody = await Json(ok);
        Assert.True(okBody.GetProperty("ok").GetBoolean());
        Assert.True(okBody.TryGetProperty("latencyMs", out _));
        var missing = await h.Post("/admin/sources/test", h.Admin, new { connection = "ghost", type = "sqlite" });
        Assert.Equal(200, Status(missing));
        var missingBody = await Json(missing);
        Assert.False(missingBody.GetProperty("ok").GetBoolean());
        Assert.Equal(JsonValueKind.String, missingBody.GetProperty("message").ValueKind);
        Assert.Equal(400, Status(await h.Post("/admin/sources/test", h.Admin, new { })));
    }

    [Fact]
    public async Task ADeletedConnection_LeavesTheSourceInErrorInTheList_200_NeverA500()
    {
        await using var h = await Rig();
        Assert.Equal(201, Status(await h.Post("/admin/sources", h.Admin, new { name = "one", connection = "app" })));
        await h.Connections.DeleteAsync("app", force: true);
        var list = await h.Get("/admin/sources", h.Admin);
        Assert.Equal(200, Status(list));
        var item = (await Json(list)).GetProperty("items")[0];
        Assert.Equal(("one", "error"), (item.GetProperty("name").GetString(), item.GetProperty("state").GetString()));
        Assert.Contains("app", item.GetProperty("message").GetString());
    }

    [Fact]
    public async Task GetSources_ItemsCarryTypeAndOrigin()
    {
        await using var h = await Rig();
        Assert.Equal(201, Status(await h.Post("/admin/sources", h.Admin, new { name = "one", connection = "app" })));
        var item = Assert.Single((await Json(await h.Get("/sources", h.Querier))).EnumerateArray());
        Assert.Equal(("one", "sqlite", "stored"), (item.GetProperty("name").GetString(), item.GetProperty("type").GetString(), item.GetProperty("origin").GetString()));
    }

    [Fact]
    public async Task TheChoiceProviderDataSources_ListsTheSourcesWithTheTypeAsBadge_ForDataAdminOrDataQuery()
    {
        await using var h = await Rig();
        Assert.Equal(201, Status(await h.Post("/admin/sources", h.Admin, new { name = "one", connection = "app" })));
        async Task<JsonElement> Asking(string token)
        {
            var res = await h.Host.GetAsync("/api/v1/qd/choices/data-sources", token);
            var text = await res.Content.ReadAsStringAsync();
            Assert.True(res.IsSuccessStatusCode, text);
            return JsonSerializer.Deserialize<JsonElement>(text);
        }
        var admin = (await Asking(h.Admin)).GetProperty("items")[0];
        Assert.Equal(("one", "sqlite"), (admin.GetProperty("value").GetString(), admin.GetProperty("badge").GetString()));
        Assert.Equal(["one"], (await Asking(h.Querier)).GetProperty("items").EnumerateArray().Select(c => c.GetProperty("value").GetString()));
        Assert.Equal(0, (await Asking(h.Conn)).GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task NeverLeaksAPasswordOrAConnectionStringInAnyBody()
    {
        await using var h = await Rig();
        await h.Connections.CreateAsync(new Qodalis.Server.Abstractions.Connections.QdConnectionInput
        {
            Name = "pg", Type = "postgres", Settings = new JsonObject { ["host"] = "db.example.com", ["database"] = "app", ["username"] = "u", ["password"] = DataSourcesHost.Password },
        });
        await h.Post("/admin/sources", h.Admin, new { name = "pgs", connection = "pg", type = "sqlite" });
        await h.Get("/admin/sources", h.Admin);
        await h.Post("/admin/sources/test", h.Admin, new { connection = "pg" });
        await h.Get("/sources", h.Querier);
        foreach (var body in h.Bodies)
        {
            Assert.DoesNotContain("p@ss", body);
            Assert.DoesNotContain("postgres://", body);
        }
    }
}
