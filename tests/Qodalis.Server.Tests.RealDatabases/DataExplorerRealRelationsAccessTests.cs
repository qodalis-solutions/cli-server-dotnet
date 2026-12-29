using System.Text.Json;
using MongoDB.Bson;
using MongoDB.Driver;
using MySqlConnector;
using Npgsql;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.DataExplorer.Elasticsearch;
using Qodalis.Server.Plugin.DataExplorer.Mongo;
using Qodalis.Server.Plugin.DataExplorer.Mysql;
using Qodalis.Server.Plugin.DataExplorer.Postgres;
using Qodalis.Server.Plugin.DataExplorer.Redis;
using StackExchange.Redis;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>
/// The relations and access operations against real databases, through the routes (port of the "relations and access" parts of Node's
/// <c>data-explorer-real-*.test.ts</c>). Everything they create is named <c>it_netrel_...</c> and dropped at the end; the databases may hold
/// other objects (another task keeps a schema <c>it_diagram</c> in PostgreSQL), so each test narrows to its own objects with the search text
/// or <c>allowedObjects</c>.
/// </summary>
public static class RelAccessJson
{
    public static JsonElement Object(JsonElement body, string name) => body.GetProperty("objects").EnumerateArray().Single(o => o.GetProperty("name").GetString() == name);

    public static JsonElement Field(JsonElement obj, string name) => obj.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == name);

    public static string[] Names(JsonElement body) => body.GetProperty("objects").EnumerateArray().Select(o => o.GetProperty("name").GetString()!).ToArray();

    public static string[] Strings(JsonElement array) => array.EnumerateArray().Select(e => e.GetString()!).ToArray();

    public static JsonElement Relation(JsonElement body, string from, string[] fields) =>
        body.GetProperty("relations").EnumerateArray().Single(r => r.GetProperty("from").GetProperty("object").GetString() == from && Strings(r.GetProperty("from").GetProperty("fields")).SequenceEqual(fields));

    /// <summary>The body of an answer that must be 200 (the text of a failure is in the assertion message).</summary>
    public static JsonElement Ok(DxResponse res)
    {
        Assert.True(res.StatusCode == 200, res.Text);
        return res.Body;
    }

    public static string Summary(JsonElement body) => string.Join("/", new[] { "read", "write", "ddl", "admin" }.Select(k => body.GetProperty("summary").GetProperty(k).GetString()));
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealPostgresRelationsTests : IAsyncLifetime
{
    private const string Var = "DX_IT_POSTGRES";
    private const string Role = "it_netrel_ro";
    private const string Schema = "it_netrel_s";
    private NpgsqlConnection? _admin;
    private RealExplorer? _s;

    private static string Connection(string? user = null, string? password = null)
    {
        var (host, port, u, p, database) = RealExplorer.ParseUrl(Environment.GetEnvironmentVariable(Var)!);
        return new NpgsqlConnectionStringBuilder { Host = host, Port = port, Username = user ?? u, Password = password ?? p, Database = database }.ToString();
    }

    private async Task Sql(string text)
    {
        await using var command = new NpgsqlCommand(text, _admin);
        await command.ExecuteNonQueryAsync();
    }

    private async Task Cleanup()
    {
        await Sql($"DROP SCHEMA IF EXISTS {Schema} CASCADE");
        await Sql($"DROP TABLE IF EXISTS public.it_netrel_orphan");
        if (Convert.ToInt32(await Scalar($"SELECT count(*) FROM pg_roles WHERE rolname = '{Role}'")) > 0)
        {
            await Sql($"DROP OWNED BY {Role}");
            await Sql($"DROP ROLE {Role}");
        }
    }

    private async Task<object?> Scalar(string text)
    {
        await using var command = new NpgsqlCommand(text, _admin);
        return await command.ExecuteScalarAsync();
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _admin = new NpgsqlConnection(Connection());
        await _admin.OpenAsync();
        await Cleanup();
        await Sql($"CREATE SCHEMA {Schema}");
        await Sql($"CREATE TABLE {Schema}.it_netrel_parent (a int, b int, note text UNIQUE, PRIMARY KEY (a, b))");
        await Sql($@"CREATE TABLE {Schema}.it_netrel_child (id int PRIMARY KEY, pa int, pb int, up int REFERENCES {Schema}.it_netrel_child (id),
            FOREIGN KEY (pa, pb) REFERENCES {Schema}.it_netrel_parent (a, b) ON DELETE CASCADE ON UPDATE SET NULL)");
        await Sql($"CREATE VIEW {Schema}.it_netrel_view AS SELECT a FROM {Schema}.it_netrel_parent");
        await Sql($"CREATE TABLE public.it_netrel_orphan (id int PRIMARY KEY)");
        await Sql($"CREATE ROLE {Role} LOGIN PASSWORD 'it_netrel_pw'");
        await Sql($"GRANT USAGE ON SCHEMA {Schema} TO {Role}");
        await Sql($"GRANT SELECT ON {Schema}.it_netrel_parent TO {Role}");
        _s = await RealExplorer.StartWithAsync(DataExplorerLanguage.Sql, DataExplorerDialect.Postgres,
            (new PostgresDataExplorerProvider(Connection()), "adm", null),
            (new PostgresDataExplorerProvider(Connection()), "allow", o => o.AllowedObjects = [$"{Schema}.it_netrel_child", $"{Schema}.it_netrel_parent"]),
            (new PostgresDataExplorerProvider(Connection()), "drop", o => o.DropColumns = ["pa"]),
            (new PostgresDataExplorerProvider(Connection(Role, "it_netrel_pw")), "ro", o => o.AllowedObjects = [$"{Schema}.*"]));
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_admin != null)
        {
            try { await Cleanup(); } catch (Exception) { }
            await _admin.DisposeAsync();
        }
        NpgsqlConnection.ClearAllPools();
    }

    [DxRealFact(Var)]
    public async Task ListsTheObjectsNamedAsObjectsNamesThemWithKeysAndTheForeignKeysAmongThem()
    {
        var res = await _s!.Get("/relations?source=adm&q=it_netrel");
        Assert.Equal(200, res.StatusCode);
        var body = res.Body;
        Assert.False(body.GetProperty("truncated").GetBoolean());
        Assert.Equal(4, body.GetProperty("total").GetInt32());
        var child = RelAccessJson.Object(body, $"{Schema}.it_netrel_child");
        Assert.Equal((Schema, "it_netrel_child", "table"), (child.GetProperty("namespace").GetString(), child.GetProperty("label").GetString(), child.GetProperty("type").GetString()));
        Assert.Equal("view", RelAccessJson.Object(body, $"{Schema}.it_netrel_view").GetProperty("type").GetString());
        var parent = RelAccessJson.Object(body, $"{Schema}.it_netrel_parent");
        Assert.Equal(["a", "b"], parent.GetProperty("fields").EnumerateArray().Where(f => f.TryGetProperty("key", out var k) && k.GetString() == "primary").Select(f => f.GetProperty("name").GetString()));
        Assert.Equal("unique", RelAccessJson.Field(parent, "note").GetProperty("key").GetString());
        Assert.Equal("foreign", RelAccessJson.Field(child, "up").GetProperty("key").GetString());
        // a composite foreign key, in constraint order, with its rules
        var composite = RelAccessJson.Relation(body, $"{Schema}.it_netrel_child", ["pa", "pb"]);
        Assert.Equal($"{Schema}.it_netrel_parent", composite.GetProperty("to").GetProperty("object").GetString());
        Assert.Equal(["a", "b"], RelAccessJson.Strings(composite.GetProperty("to").GetProperty("fields")));
        Assert.Equal(("cascade", "set null"), (composite.GetProperty("onDelete").GetString(), composite.GetProperty("onUpdate").GetString()));
        // a table that references itself
        Assert.Equal($"{Schema}.it_netrel_child", RelAccessJson.Relation(body, $"{Schema}.it_netrel_child", ["up"]).GetProperty("to").GetProperty("object").GetString());
    }

    [DxRealFact(Var)]
    public async Task NarrowsByNamespaceAndLimitLeavingOutRelationsWhoseOtherEndIsNotListed()
    {
        var only = (await _s!.Get($"/relations?source=adm&namespace={Schema}")).Body;
        Assert.Equal(3, only.GetProperty("objects").GetArrayLength());
        Assert.Equal(2, only.GetProperty("relations").GetArrayLength());
        var one = (await _s.Get($"/relations?source=adm&namespace={Schema}&limit=1")).Body;
        Assert.Equal(1, one.GetProperty("objects").GetArrayLength());
        Assert.True(one.GetProperty("truncated").GetBoolean());
        Assert.Equal(3, one.GetProperty("total").GetInt32());
        // the first object by name is it_netrel_child: its relation to the parent is gone, only the self reference stays
        Assert.Equal([$"{Schema}.it_netrel_child"], RelAccessJson.Names(one));
        Assert.Equal(1, one.GetProperty("relations").GetArrayLength());
        var search = (await _s.Get("/relations?source=adm&q=it_netrel_orphan")).Body;
        Assert.Equal(["it_netrel_orphan"], RelAccessJson.Names(search));
    }

    [DxRealFact(Var)]
    public async Task AppliesAllowedObjectsAndDropColumns()
    {
        var allowed = (await _s!.Get("/relations?source=allow&q=it_netrel")).Body;
        Assert.Equal([$"{Schema}.it_netrel_child", $"{Schema}.it_netrel_parent"], RelAccessJson.Names(allowed));
        Assert.Equal(2, allowed.GetProperty("relations").GetArrayLength());
        var dropped = (await _s.Get($"/relations?source=drop&namespace={Schema}")).Body;
        Assert.DoesNotContain("pa", RelAccessJson.Object(dropped, $"{Schema}.it_netrel_child").GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        // the composite relation over the dropped column is gone, the self reference stays
        Assert.Equal(1, dropped.GetProperty("relations").GetArrayLength());
    }

    [DxRealFact(Var)]
    public async Task DescribesASuperuser_EverythingWithTheRolesTheGrantsAndTheReadOnlyNote()
    {
        var body = (await _s!.Get("/access?source=adm&refresh=true&q=it_netrel")).Body;
        Assert.Equal("adm", body.GetProperty("source").GetString());
        Assert.True(body.GetProperty("account").GetProperty("superuser").GetBoolean());
        Assert.Equal("PostgreSQL", body.GetProperty("server").GetProperty("product").GetString());
        Assert.Equal("all/all/yes/yes", RelAccessJson.Summary(body));
        Assert.Equal(JsonValueKind.Array, body.GetProperty("roles").ValueKind);
        Assert.Equal(JsonValueKind.Array, body.GetProperty("grants").ValueKind);
        Assert.True(body.GetProperty("objects").GetProperty("total").GetInt32() >= 4);
        var child = body.GetProperty("objects").GetProperty("items").EnumerateArray().Single(o => o.GetProperty("object").GetString() == $"{Schema}.it_netrel_child");
        Assert.Contains("insert", RelAccessJson.Strings(child.GetProperty("privileges")));
        Assert.Contains("The source is read-only here although the account may write.", RelAccessJson.Strings(body.GetProperty("notes")));
        Assert.True(body.GetProperty("readOnlySource").GetBoolean());
    }

    [DxRealFact(Var)]
    public async Task DescribesAnAccountThatMayReadOneTable_ReadSomeWriteNone_ThatTableOnly()
    {
        var body = (await _s!.Get("/access?source=ro&refresh=true")).Body;
        Assert.Equal((Role, false), (body.GetProperty("account").GetProperty("name").GetString(), body.GetProperty("account").GetProperty("superuser").GetBoolean()));
        Assert.Equal("some/none/no/no", RelAccessJson.Summary(body));
        var items = body.GetProperty("objects").GetProperty("items");
        Assert.Equal(1, body.GetProperty("objects").GetProperty("total").GetInt32());
        Assert.Equal(($"{Schema}.it_netrel_parent", Schema, "select"), (items[0].GetProperty("object").GetString(), items[0].GetProperty("namespace").GetString(), string.Join(",", RelAccessJson.Strings(items[0].GetProperty("privileges")))));
        Assert.Contains($"GRANT SELECT ON \"{Schema}\".\"it_netrel_parent\" TO \"{Role}\"", RelAccessJson.Strings(body.GetProperty("grants")));
        // the account sees only what it may read, so a diagram of it holds that table alone (among this test's own objects)
        var diagram = (await _s.Get($"/relations?source=ro&namespace={Schema}")).Body;
        Assert.Equal([$"{Schema}.it_netrel_parent"], RelAccessJson.Names(diagram));
        Assert.Equal(0, diagram.GetProperty("relations").GetArrayLength());
    }

    [DxRealFact(Var)]
    public async Task NarrowsTheSummaryToAllowedObjects()
    {
        var body = (await _s!.Get("/access?source=allow&refresh=true")).Body;
        Assert.Equal(2, body.GetProperty("objects").GetProperty("total").GetInt32());
        Assert.Equal([$"{Schema}.it_netrel_child", $"{Schema}.it_netrel_parent"], body.GetProperty("objects").GetProperty("items").EnumerateArray().Select(o => o.GetProperty("object").GetString()!).Order().ToArray());
    }
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealMysqlRelationsTests : IAsyncLifetime
{
    private const string Var = "DX_IT_MYSQL";
    private const string User = "it_netrel_ro";
    private MySqlConnection? _admin;
    private RealExplorer? _s;

    private static string Connection(string? user = null, string? password = null)
    {
        var (host, port, u, p, database) = RealExplorer.ParseUrl(Environment.GetEnvironmentVariable(Var)!);
        return new MySqlConnectionStringBuilder { Server = host, Port = (uint)port, UserID = user ?? u, Password = password ?? p, Database = database }.ConnectionString;
    }

    private async Task Sql(string text)
    {
        await using var command = new MySqlCommand(text, _admin);
        await command.ExecuteNonQueryAsync();
    }

    private async Task Cleanup()
    {
        await Sql("DROP TABLE IF EXISTS it_netrel_child, it_netrel_parent");
        await Sql($"DROP USER IF EXISTS '{User}'@'%'");
    }

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        _admin = new MySqlConnection(Connection());
        await _admin.OpenAsync();
        await Cleanup();
        await Sql("CREATE TABLE it_netrel_parent (a INT, b INT, note VARCHAR(20) UNIQUE, PRIMARY KEY (a, b)) ENGINE=InnoDB");
        await Sql(@"CREATE TABLE it_netrel_child (id INT PRIMARY KEY, pa INT, pb INT, up INT NULL,
            CONSTRAINT it_netrel_self FOREIGN KEY (up) REFERENCES it_netrel_child (id),
            CONSTRAINT it_netrel_pair FOREIGN KEY (pa, pb) REFERENCES it_netrel_parent (a, b) ON DELETE CASCADE ON UPDATE SET NULL) ENGINE=InnoDB");
        await Sql($"CREATE USER '{User}'@'%' IDENTIFIED BY 'it_netrel_pw'");
        await Sql($"GRANT SELECT ON {RealExplorer.ParseUrl(Environment.GetEnvironmentVariable(Var)!).Database}.it_netrel_parent TO '{User}'@'%'");
        _s = await RealExplorer.StartWithAsync(DataExplorerLanguage.Sql, DataExplorerDialect.Mysql,
            (new MysqlDataExplorerProvider(Connection()), "adm", null),
            (new MysqlDataExplorerProvider(Connection()), "allow", o => o.AllowedObjects = ["it_netrel_child", "it_netrel_parent"]),
            (new MysqlDataExplorerProvider(Connection()), "drop", o => o.DropColumns = ["pa"]),
            (new MysqlDataExplorerProvider(Connection(User, "it_netrel_pw")), "ro", o => o.AllowedObjects = ["it_netrel_*"]));
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_admin != null)
        {
            try { await Cleanup(); } catch (Exception) { }
            await _admin.DisposeAsync();
        }
        MySqlConnection.ClearAllPools();
    }

    [DxRealFact(Var)]
    public async Task ListsTheTablesWithTheirKeysAndTheForeignKeysAmongThem()
    {
        var body = (await _s!.Get("/relations?source=adm&q=it_netrel")).Body;
        Assert.False(body.GetProperty("truncated").GetBoolean());
        Assert.Equal(["it_netrel_child", "it_netrel_parent"], RelAccessJson.Names(body));
        var child = RelAccessJson.Object(body, "it_netrel_child");
        Assert.False(child.TryGetProperty("namespace", out _));
        Assert.Equal("primary", RelAccessJson.Field(child, "id").GetProperty("key").GetString());
        Assert.Equal("foreign", RelAccessJson.Field(child, "up").GetProperty("key").GetString());
        var parent = RelAccessJson.Object(body, "it_netrel_parent");
        Assert.Equal(["a", "b"], parent.GetProperty("fields").EnumerateArray().Where(f => f.TryGetProperty("key", out var k) && k.GetString() == "primary").Select(f => f.GetProperty("name").GetString()));
        Assert.Equal(2, body.GetProperty("relations").GetArrayLength());
        var pair = RelAccessJson.Relation(body, "it_netrel_child", ["pa", "pb"]);
        Assert.Equal(("it_netrel_pair", "it_netrel_parent", "cascade", "set null"), (pair.GetProperty("name").GetString(), pair.GetProperty("to").GetProperty("object").GetString(), pair.GetProperty("onDelete").GetString(), pair.GetProperty("onUpdate").GetString()));
        Assert.Equal(["a", "b"], RelAccessJson.Strings(pair.GetProperty("to").GetProperty("fields")));
        Assert.Equal("it_netrel_self", RelAccessJson.Relation(body, "it_netrel_child", ["up"]).GetProperty("name").GetString());
    }

    [DxRealFact(Var)]
    public async Task NarrowsBySearchTextAndLimitAndAppliesAllowedObjectsAndDropColumns()
    {
        var one = (await _s!.Get("/relations?source=adm&q=it_netrel&limit=1")).Body;
        Assert.True(one.GetProperty("truncated").GetBoolean());
        Assert.Equal(1, one.GetProperty("objects").GetArrayLength());
        Assert.Equal(1, one.GetProperty("relations").GetArrayLength());
        var allowed = (await _s.Get("/relations?source=allow")).Body;
        Assert.Equal(["it_netrel_child", "it_netrel_parent"], RelAccessJson.Names(allowed));
        Assert.Equal(2, allowed.GetProperty("relations").GetArrayLength());
        var dropped = (await _s.Get("/relations?source=drop&q=it_netrel")).Body;
        Assert.DoesNotContain("pa", RelAccessJson.Object(dropped, "it_netrel_child").GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        Assert.Equal(1, dropped.GetProperty("relations").GetArrayLength());
    }

    [DxRealFact(Var)]
    public async Task DescribesTheAdministratorAccount_GlobalPrivilegesEverything()
    {
        var body = (await _s!.Get("/access?source=adm&refresh=true&q=it_netrel")).Body;
        var account = body.GetProperty("account");
        Assert.Equal(("root", "%", true), (account.GetProperty("name").GetString(), account.GetProperty("host").GetString(), account.GetProperty("superuser").GetBoolean()));
        Assert.Equal("MySQL", body.GetProperty("server").GetProperty("product").GetString());
        Assert.Equal("all/all/yes/yes", RelAccessJson.Summary(body));
        Assert.True(body.GetProperty("grants").GetArrayLength() > 0);
        Assert.Contains("The source is read-only here although the account may write.", RelAccessJson.Strings(body.GetProperty("notes")));
    }

    [DxRealFact(Var)]
    public async Task DescribesAnAccountWithATableGrant_ReadSomeWriteNone_ThatTableOnly()
    {
        var body = (await _s!.Get("/access?source=ro&refresh=true")).Body;
        var account = body.GetProperty("account");
        Assert.Equal((User, "%", false), (account.GetProperty("name").GetString(), account.GetProperty("host").GetString(), account.GetProperty("superuser").GetBoolean()));
        Assert.Equal("some/none/no/no", RelAccessJson.Summary(body));
        var items = body.GetProperty("objects").GetProperty("items");
        Assert.Equal(1, body.GetProperty("objects").GetProperty("total").GetInt32());
        Assert.Equal(("it_netrel_parent", "select"), (items[0].GetProperty("object").GetString(), string.Join(",", RelAccessJson.Strings(items[0].GetProperty("privileges")))));
        var grants = RelAccessJson.Strings(body.GetProperty("grants"));
        Assert.Contains($"GRANT USAGE ON *.* TO `{User}`@`%`", grants);
        Assert.Contains(grants, g => g.StartsWith("GRANT SELECT ON `") && g.EndsWith($".`it_netrel_parent` TO `{User}`@`%`"));
        Assert.Empty(RelAccessJson.Strings(body.GetProperty("notes")));
    }
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealMongoAccessTests : IAsyncLifetime
{
    private const string Var = "DX_IT_MONGO";
    private const string Collection = "it_netrel_docs";
    private MongoClient? _client;
    private RealExplorer? _s;

    public async Task InitializeAsync()
    {
        var url = Environment.GetEnvironmentVariable(Var);
        if (string.IsNullOrEmpty(url)) return;
        _client = new MongoClient(url);
        var db = _client.GetDatabase("demo");
        await db.DropCollectionAsync(Collection);
        await db.GetCollection<BsonDocument>(Collection).InsertOneAsync(new BsonDocument("a", 1));
        _s = await RealExplorer.StartWithAsync(DataExplorerLanguage.Json, null,
            (new MongoDataExplorerProvider(url, "demo"), "mongo", null),
            (new MongoDataExplorerProvider(url, "demo"), "allow", o => o.AllowedObjects = [Collection]));
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_client != null)
        {
            try { await _client.GetDatabase("demo").DropCollectionAsync(Collection); } catch (Exception) { }
            _client.Dispose();
        }
    }

    [DxRealFact(Var)]
    public async Task HasNoDiagramAndSaysSo()
    {
        var sources = (await _s!.Get("/sources")).Body;
        var caps = sources.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "mongo").GetProperty("capabilities");
        Assert.False(caps.GetProperty("relations").GetBoolean());
        Assert.True(caps.GetProperty("access").GetBoolean());
        var res = await _s.Get("/relations?source=mongo");
        Assert.Equal(400, res.StatusCode);
        Assert.Equal("not_supported", res.Body.GetProperty("errorCode").GetString());
    }

    [DxRealFact(Var)]
    public async Task ReportsAConnectionWithoutAuthenticationEverythingAllowed()
    {
        var body = (await _s!.Get("/access?source=mongo&refresh=true&q=it_netrel")).Body;
        var account = body.GetProperty("account");
        Assert.Equal(("(no authentication)", "demo", true), (account.GetProperty("name").GetString(), account.GetProperty("database").GetString(), account.GetProperty("superuser").GetBoolean()));
        Assert.Equal("MongoDB", body.GetProperty("server").GetProperty("product").GetString());
        Assert.Equal("all/all/yes/yes", RelAccessJson.Summary(body));
        var items = body.GetProperty("objects").GetProperty("items");
        Assert.Contains(Collection, items.EnumerateArray().Select(o => o.GetProperty("object").GetString()));
        Assert.Contains("find", RelAccessJson.Strings(items[0].GetProperty("privileges")));
        Assert.Contains("not authenticated", RelAccessJson.Strings(body.GetProperty("notes"))[0]);
    }

    [DxRealFact(Var)]
    public async Task ListsOnlyTheObjectsAllowedObjectsAllows()
    {
        var body = (await _s!.Get("/access?source=allow&refresh=true")).Body;
        Assert.Equal([Collection], body.GetProperty("objects").GetProperty("items").EnumerateArray().Select(o => o.GetProperty("object").GetString()));
    }
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealRedisAccessTests : IAsyncLifetime
{
    private const string Var = "DX_IT_REDIS";
    private const string User = "it_netrel_ro";
    private ConnectionMultiplexer? _admin;
    private RealExplorer? _s;

    private static string UrlFor(string user, string password)
    {
        var uri = new UriBuilder(Environment.GetEnvironmentVariable(Var)!) { UserName = user, Password = password };
        return uri.Uri.ToString();
    }

    private Task<RedisResult> Acl(params object[] args) => _admin!.GetDatabase().ExecuteAsync("ACL", args);

    public async Task InitializeAsync()
    {
        var url = Environment.GetEnvironmentVariable(Var);
        if (string.IsNullOrEmpty(url)) return;
        var uri = new Uri(url);
        _admin = await ConnectionMultiplexer.ConnectAsync($"{uri.Host}:{uri.Port},allowAdmin=true");
        await Acl("DELUSER", User);
        // the account may read the keys user:* and read its own rules (without +acl|getuser it could not tell what it may do);
        // +@connection lets the .NET client's handshake (CLIENT SETNAME, CLIENT SETINFO, PING, ...) through
        await Acl("SETUSER", User, "on", ">it_netrel_pw", "~user:*", "+@read", "+@connection", "+acl|whoami", "+acl|getuser", "+info");
        _s = await RealExplorer.StartWithAsync(DataExplorerLanguage.Redis, null,
            (new RedisDataExplorerProvider(url), "adm", null),
            (new RedisDataExplorerProvider(UrlFor(User, "it_netrel_pw")), "ro", null),
            (new RedisDataExplorerProvider(UrlFor(User, "it_netrel_pw")), "blind", null));
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (_admin != null)
        {
            try { await Acl("DELUSER", User); } catch (Exception) { }
            await _admin.DisposeAsync();
        }
    }

    [DxRealFact(Var)]
    public async Task HasNoDiagram()
    {
        var sources = (await _s!.Get("/sources")).Body;
        var caps = sources.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "adm").GetProperty("capabilities");
        Assert.False(caps.GetProperty("relations").GetBoolean());
        Assert.True(caps.GetProperty("access").GetBoolean());
        var res = await _s.Get("/relations?source=adm");
        Assert.Equal(400, res.StatusCode);
        Assert.Equal("not_supported", res.Body.GetProperty("errorCode").GetString());
    }

    [DxRealFact(Var)]
    public async Task DescribesTheDefaultUser_AllCommandsOnEveryKey()
    {
        var body = (await _s!.Get("/access?source=adm&refresh=true")).Body;
        var account = body.GetProperty("account");
        Assert.Equal(("default", true), (account.GetProperty("name").GetString(), account.GetProperty("superuser").GetBoolean()));
        Assert.Equal("Redis", body.GetProperty("server").GetProperty("product").GetString());
        Assert.Equal("all/all/no/yes", RelAccessJson.Summary(body));
        Assert.Equal(0, body.GetProperty("objects").GetProperty("total").GetInt32());
        var grants = RelAccessJson.Strings(body.GetProperty("grants"));
        Assert.Contains("keys: ~*", grants);
        Assert.Contains("commands: +@all", grants);
    }

    [DxRealFact(Var)]
    public async Task DescribesAnAccountWithReadOnUserKeys_ReadSomeWriteNone()
    {
        var body = RelAccessJson.Ok(await _s!.Get("/access?source=ro&refresh=true"));
        var account = body.GetProperty("account");
        Assert.Equal((User, false), (account.GetProperty("name").GetString(), account.GetProperty("superuser").GetBoolean()));
        Assert.Equal("some/none/no/no", RelAccessJson.Summary(body));
        var grants = RelAccessJson.Strings(body.GetProperty("grants"));
        Assert.Contains("keys: ~user:*", grants);
        Assert.Contains("+@read", grants.Single(g => g.StartsWith("commands:")));
    }

    [DxRealFact(Var)]
    public async Task SaysUnknownWithANoteForAnAccountThatMayNotReadItsOwnRules()
    {
        await Acl("SETUSER", User, "resetkeys", "~user:*", "-acl|getuser");
        var body = RelAccessJson.Ok(await _s!.Get("/access?source=blind&refresh=true"));
        Assert.Equal(User, body.GetProperty("account").GetProperty("name").GetString());
        Assert.Equal("unknown/unknown/unknown/unknown", RelAccessJson.Summary(body));
        Assert.Contains("Could not read the account's rules", RelAccessJson.Strings(body.GetProperty("notes"))[0]);
    }
}

[Collection("DataExplorerRealDatabases")]
public sealed class DataExplorerRealElasticsearchAccessTests : IAsyncLifetime
{
    private const string Var = "DX_IT_ELASTICSEARCH";
    private const string Index = "it_netrel_idx";
    private readonly HttpClient _http = new();
    private RealExplorer? _s;

    private static string Url => Environment.GetEnvironmentVariable(Var)!.TrimEnd('/');

    public async Task InitializeAsync()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var))) return;
        await _http.DeleteAsync($"{Url}/{Index}");
        var created = await _http.PutAsync($"{Url}/{Index}", new StringContent("{}", System.Text.Encoding.UTF8, "application/json"));
        created.EnsureSuccessStatusCode();
        _s = await RealExplorer.StartWithAsync(DataExplorerLanguage.Elasticsearch, null,
            (new ElasticsearchDataExplorerProvider(Url), "es", null),
            (new ElasticsearchDataExplorerProvider(Url), "allow", o => o.AllowedObjects = [Index]));
    }

    public async Task DisposeAsync()
    {
        if (_s != null) await _s.DisposeAsync();
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(Var)))
        {
            try { await _http.DeleteAsync($"{Url}/{Index}"); } catch (Exception) { }
        }
        _http.Dispose();
    }

    [DxRealFact(Var)]
    public async Task HasNoDiagram()
    {
        var sources = (await _s!.Get("/sources")).Body;
        var caps = sources.EnumerateArray().Single(x => x.GetProperty("name").GetString() == "es").GetProperty("capabilities");
        Assert.False(caps.GetProperty("relations").GetBoolean());
        Assert.True(caps.GetProperty("access").GetBoolean());
        var res = await _s.Get("/relations?source=es");
        Assert.Equal(400, res.StatusCode);
        Assert.Equal("not_supported", res.Body.GetProperty("errorCode").GetString());
    }

    [DxRealFact(Var)]
    public async Task ReportsAClusterWithoutSecurity_EverythingAllowed()
    {
        var body = (await _s!.Get("/access?source=es&refresh=true&q=it_netrel")).Body;
        var account = body.GetProperty("account");
        Assert.Equal(("(security disabled)", true), (account.GetProperty("name").GetString(), account.GetProperty("superuser").GetBoolean()));
        Assert.Equal("Elasticsearch", body.GetProperty("server").GetProperty("product").GetString());
        Assert.Matches(@"^\d+\.", body.GetProperty("server").GetProperty("version").GetString()!);
        Assert.Equal("all/all/yes/yes", RelAccessJson.Summary(body));
        Assert.Contains(Index, body.GetProperty("objects").GetProperty("items").EnumerateArray().Select(o => o.GetProperty("object").GetString()));
        Assert.Contains("Security is not enabled on this cluster: every request is allowed.", RelAccessJson.Strings(body.GetProperty("notes")));
    }

    [DxRealFact(Var)]
    public async Task ListsOnlyTheObjectsAllowedObjectsAllows()
    {
        var body = (await _s!.Get("/access?source=allow&refresh=true")).Body;
        Assert.Equal([Index], body.GetProperty("objects").GetProperty("items").EnumerateArray().Select(o => o.GetProperty("object").GetString()));
    }
}
