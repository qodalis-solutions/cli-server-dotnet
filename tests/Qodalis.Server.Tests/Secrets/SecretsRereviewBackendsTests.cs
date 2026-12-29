using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugin.Secrets.Aws;
using Qodalis.Server.Plugin.Secrets.Azure;
using Qodalis.Server.Plugin.Secrets.HashiCorp;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>
/// Port of secrets-backend-field-groups and secrets-aws-no-credentials: the rarely needed fields of the backends sit in the group <c>advanced</c> and a field that depends on another
/// shows only when it applies; an AWS mount stored before "Use the server's credentials" existed is in the state <c>error</c> with a plain reason, never signed with the server's own.
/// </summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class SecretsRereviewBackendsTests
{
    private const string Reason = "no credentials: enter keys or turn on 'Use the server's credentials'";

    private static List<string> AdvancedOf(IEnumerable<QdConfigSettingDefinition> s) => [.. s.Where(f => f.Group == "advanced").Select(f => f.Key).Order(StringComparer.Ordinal)];

    private static bool Shows(IEnumerable<QdConfigSettingDefinition> settings, string key, Dictionary<string, JsonNode?> values)
    {
        var when = settings.Single(s => s.Key == key).VisibleWhen;
        return when == null || when.Holds(k => values.TryGetValue(k, out var v) ? v : null);
    }

    [Fact]
    public void Hashicorp_NamespaceApproleMountCaCertSkipTlsVerifyAndPathPrefixAreAdvanced_TheRestIsNot()
    {
        var s = HashicorpVaultBackend.SettingDefinitions();
        Assert.Equal(["address", "namespace", "mountPath", "kvVersion", "pathPrefix", "auth", "token", "roleId", "secretId", "approleMount", "caCert", "skipTlsVerify"], s.Select(f => f.Key));
        Assert.Equal(["approleMount", "caCert", "namespace", "pathPrefix", "skipTlsVerify"], AdvancedOf(s));
        Assert.All(s.Where(f => f.Validation?.Required == true), f => Assert.Null(f.Group));
        Assert.True(Shows(s, "token", new() { ["auth"] = "token" }));
        Assert.False(Shows(s, "token", new() { ["auth"] = "approle" }));
        Assert.True(Shows(s, "roleId", new() { ["auth"] = "approle" }));
    }

    [Fact]
    public void Aws_SessionTokenEndpointAndNamePrefixAreAdvanced_TheKeysHideWhenTheServersCredentialsAreUsed()
    {
        var s = AwsSecretsBackend.SettingDefinitions();
        Assert.Equal(["region", "accessKeyId", "useServerCredentials", "secretAccessKey", "sessionToken", "namePrefix", "endpoint"], s.Select(f => f.Key));
        Assert.Equal(["endpoint", "namePrefix", "sessionToken"], AdvancedOf(s));
        foreach (var key in new[] { "accessKeyId", "secretAccessKey" })
        {
            Assert.False(Shows(s, key, new() { ["useServerCredentials"] = true }), key);
            Assert.True(Shows(s, key, new() { ["useServerCredentials"] = false }), key);
            Assert.True(Shows(s, key, []), $"{key} with the switch unset");
        }
        Assert.True(Shows(s, "region", new() { ["useServerCredentials"] = true }));
        Assert.True(Shows(s, "useServerCredentials", []));
    }

    [Fact]
    public void Azure_AuthorityHostScopeAndSeparatorAreAdvanced()
    {
        var s = AzureKeyVaultBackend.SettingDefinitions();
        Assert.Equal(["vaultUrl", "tenantId", "clientId", "clientSecret", "separator", "authorityHost", "scope"], s.Select(f => f.Key));
        Assert.Equal(["authorityHost", "scope", "separator"], AdvancedOf(s));
    }

    private static async Task<SecretsApiHost> Rig(JsonObject settings)
    {
        var dir = new SecretsTempDir();
        File.WriteAllText(dir.File("secret-mounts.json"), new JsonObject
        {
            ["format"] = 1,
            ["items"] = new JsonArray(new JsonObject
            {
                ["id"] = "old-aws", ["path"] = "aws", ["backend"] = "aws-secrets-manager", ["settings"] = settings, ["secrets"] = new JsonObject(), ["refreshSeconds"] = 300, ["maxStaleSeconds"] = 86400,
                ["readOnly"] = true, ["version"] = 1, ["createdAt"] = "2026-12-01T00:00:00.000Z", ["updatedAt"] = "2026-12-01T00:00:00.000Z",
            }),
            ["meta"] = new JsonObject(),
        }.ToJsonString());
        // The server's credentials are in the environment: they must not be used unasked
        return await SecretsApiHost.StartAsync(qd => qd.AddSecretBackend(new AwsSecretsBackend(env: new Dictionary<string, string?> { ["AWS_ACCESS_KEY_ID"] = "AKIAFROMTHEENVIRONMENT", ["AWS_SECRET_ACCESS_KEY"] = "environment-secret-key-0123456789" })), dir);
    }

    [Fact]
    public async Task AStoredAwsMountWithoutKeys_IsInTheStateErrorWithAPlainReason_InTheListAndTheOverview()
    {
        await using var h = await Rig(new JsonObject { ["region"] = "eu-north-1" });
        var list = JsonDocument.Parse(await (await h.Get("/-/mounts", h.Admin)).Content.ReadAsStringAsync()).RootElement;
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(("old-aws", "error", Reason), (item.GetProperty("id").GetString(), item.GetProperty("state").GetString(), item.GetProperty("lastError").GetString()));
        var overview = JsonDocument.Parse(await (await h.Get("/overview", h.Admin)).Content.ReadAsStringAsync()).RootElement;
        var mount = Assert.Single(overview.GetProperty("mounts").EnumerateArray());
        Assert.Equal(("old-aws", "error"), (mount.GetProperty("id").GetString(), mount.GetProperty("state").GetString()));
    }

    [Fact]
    public async Task WithUseServerCredentialsOffAndNoKeys_ItSaysSoToo()
    {
        await using var h = await Rig(new JsonObject { ["region"] = "eu-north-1", ["useServerCredentials"] = false, ["accessKeyId"] = "" });
        var info = JsonDocument.Parse(await (await h.Get("/-/mounts/old-aws", h.Admin)).Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(("error", Reason), (info.GetProperty("state").GetString(), info.GetProperty("lastError").GetString()));
    }

    [Fact]
    public async Task ItIsCountedByTheHealthOfTheMounts()
    {
        await using var h = await Rig(new JsonObject { ["region"] = "eu-north-1" });
        await h.Get("/-/mounts", h.Admin);
        var summaries = h.Host.Service<Qodalis.Server.Secrets.QdSecretsApi>().Mounts!.Summaries();
        Assert.Equal(["old-aws"], summaries.Where(m => m!["state"]!.GetValue<string>() == "error").Select(m => m!["id"]!.GetValue<string>()));
    }
}
