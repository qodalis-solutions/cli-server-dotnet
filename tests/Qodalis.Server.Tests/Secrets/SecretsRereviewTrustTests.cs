using System.Text.Json.Nodes;
using Qodalis.Server.Tests.Connections;
using Qodalis.Server.Tests.Helpers;
using Xunit;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// Re-review finding 5 (port of secrets-rereview-trust.test.ts): the fields that say how a connection is trusted (ssl, tls, encrypt, trustServerCertificate, a CA, skipping the
/// check) count as the address: changing one on a saved connection asks for the credentials again; and the field definitions the form reads say which fields are the address.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsRereviewTrustTests : IAsyncLifetime
{
    private static readonly string AddressChanged = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "connections-and-secrets-fixtures", "2026-12-28-connections-and-secrets-vectors.json")))!["secretReferences"]!["addressChanged"]!.GetValue<string>();
    private ConnectionsApiHost _h = null!;
    private string _cw = "";

    public async Task InitializeAsync()
    {
        _h = await ConnectionsApiHost.StartAsync(_ => { });
        _cw = await _h.Host.UserWithPermissionsAsync(_h.Root, "cw", "connections:read", "connections:write", "secrets:read", "commands:execute");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public static IEnumerable<object[]> Cases() =>
    [
        ["postgres", """{"host":"db.example.com","database":"app","username":"app","password":"a-database-password-1"}""", """{"ssl":"require"}"""],
        ["mysql", """{"host":"db.example.com","database":"app","username":"app","password":"a-database-password-1"}""", """{"ssl":"require"}"""],
        ["mssql", """{"host":"sql.example.com","database":"app","username":"app","password":"a-database-password-1"}""", """{"trustServerCertificate":true}"""],
        ["mssql", """{"host":"sql.example.com","database":"app","username":"app","password":"a-database-password-1"}""", """{"encrypt":false}"""],
        ["redis", """{"host":"cache.example.com","password":"a-database-password-1"}""", """{"tls":true}"""],
        ["rabbitmq", """{"host":"mq.example.com","username":"app","password":"a-database-password-1"}""", """{"tls":true}"""],
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task ChangingHowAConnectionIsTrusted_AsksForTheCredentialsAgain(string type, string settings, string change)
    {
        Assert.Equal(201, (int)(await _h.Post("", _cw, new { name = "main", type, settings = JsonNode.Parse(settings) })).StatusCode);
        var version = (await ConnectionsApiHost.Json(await _h.Get("/main", _cw))).GetProperty("version").GetInt32();
        var res = await _h.Put("/main", _cw, new { settings = JsonNode.Parse(change), expectedVersion = version });
        Assert.Equal(400, (int)res.StatusCode);
        Assert.Equal(AddressChanged, (await ConnectionsApiHost.Json(res)).GetProperty("fields").GetProperty("password").GetString());
        // the same change with the credentials sent again is accepted
        var withPassword = JsonNode.Parse(change)!.AsObject();
        withPassword["password"] = "a-database-password-2";
        Assert.Equal(200, (int)(await _h.Put("/main", _cw, new { settings = withPassword, expectedVersion = version })).StatusCode);
    }

    [Fact]
    public async Task TheFieldDefinitionsSayWhichFieldsAreTheAddress()
    {
        var types = (await ConnectionsApiHost.Json(await _h.Get("/types", _cw))).EnumerateArray().ToList();
        var endpoints = types.ToDictionary(t => t.GetProperty("id").GetString()!, t => t.GetProperty("fields").EnumerateArray().Where(f => f.TryGetProperty("endpoint", out var e) && e.GetBoolean()).Select(f => f.GetProperty("key").GetString()!).Order().ToArray());
        Assert.Equal(["host", "port", "ssl"], endpoints["postgres"]);
        Assert.Equal(["encrypt", "host", "port", "trustServerCertificate"], endpoints["mssql"]);
        Assert.Equal(["host", "port", "tls"], endpoints["redis"]);
    }
}
