using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Plugin.Secrets.HashiCorp;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>A fake HashiCorp Vault: KV v2 and v1, tokens, AppRole logins with a lease, and every way a server fails (the fake of secrets-hashicorp.test.ts).</summary>
internal sealed class FakeVault : IAsyncDisposable
{
    public const string Token = "s.the-root-token-0001";
    public const string SecretId = "approle-secret-id-9999";

    public sealed class Version
    {
        public JsonNode? Data { get; set; }
        public string Created { get; set; } = "";
        public bool Deleted { get; set; }
    }

    public Dictionary<string, List<Version>> Kv2 { get; } = [];
    public Dictionary<string, JsonObject> Kv1 { get; } = [];
    public Dictionary<string, long> Tokens { get; } = new() { [Token] = long.MaxValue };
    public volatile bool Sealed;
    public volatile bool NonJson;
    public volatile bool Leak;
    public int DelayMs;
    public int TtlSeconds = 100;
    public int Logins;
    public string? Namespace;
    public string? LastTokenHeader;
    public long Now = 1_000_000;
    private WebApplication _app = null!;
    public string Url { get; private set; } = "";

    public static async Task<FakeVault> StartAsync(X509Certificate2? tls = null)
    {
        var fake = new FakeVault();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, o => { if (tls != null) o.UseHttps(tls); }));
        fake._app = builder.Build();
        fake._app.Run(fake.HandleAsync);
        await fake._app.StartAsync();
        fake.Url = fake._app.Urls.First();
        return fake;
    }

    public void Put(string key, JsonObject data)
    {
        if (!Kv2.TryGetValue(key, out var list)) Kv2[key] = list = [];
        list.Add(new Version { Data = data, Created = "2026-12-01T10:00:00.000Z" });
    }

    private static async Task Send(HttpContext ctx, int status, JsonNode body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(body.ToJsonString());
    }

    private static IEnumerable<string> Children(IEnumerable<string> keys, string prefix) =>
        keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => k[prefix.Length..].Contains('/') ? k[prefix.Length..].Split('/')[0] + "/" : k[prefix.Length..]).Distinct().Order(StringComparer.Ordinal);

    private async Task HandleAsync(HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        var raw = await reader.ReadToEndAsync();
        if (DelayMs > 0) await Task.Delay(DelayMs);
        var body = string.IsNullOrEmpty(raw) ? new JsonObject() : JsonNode.Parse(raw)!.AsObject();
        var path = ctx.Request.Path.Value!;
        var rawPath = ctx.Request.Path.ToUriComponent();
        var query = ctx.Request.Query;
        Namespace = ctx.Request.Headers["x-vault-namespace"].FirstOrDefault();
        LastTokenHeader = ctx.Request.Headers["x-vault-token"].FirstOrDefault();
        if (NonJson) { await ctx.Response.WriteAsync("<html>a proxy error page</html>"); return; }
        if (path == "/v1/sys/health")
        {
            if (Sealed) await Send(ctx, 503, new JsonObject { ["initialized"] = true, ["sealed"] = true });
            else await Send(ctx, 200, new JsonObject { ["initialized"] = true, ["sealed"] = false, ["version"] = "1.15.2" });
            return;
        }
        if (path is "/v1/auth/approle/login" or "/v1/auth/corp-approle/login")
        {
            if (body["role_id"]?.GetValue<string>() != "role-1" || body["secret_id"]?.GetValue<string>() != SecretId)
            {
                await Send(ctx, 400, new JsonObject { ["errors"] = new JsonArray($"invalid secret id {body["secret_id"]?.GetValue<string>() ?? ""}") });
                return;
            }
            Logins++;
            var token = $"s.approle-{Logins}";
            Tokens[token] = Now + TtlSeconds * 1000L;
            await Send(ctx, 200, new JsonObject { ["auth"] = new JsonObject { ["client_token"] = token, ["lease_duration"] = TtlSeconds, ["renewable"] = true } });
            return;
        }
        var presented = LastTokenHeader;
        if (presented == null || !Tokens.TryGetValue(presented, out var expires) || expires <= Now) { await Send(ctx, 403, new JsonObject { ["errors"] = new JsonArray("permission denied") }); return; }
        if (Leak) { await Send(ctx, 500, new JsonObject { ["errors"] = new JsonArray($"internal error for token {presented}") }); return; }
        if (path == "/v1/auth/token/lookup-self") { await Send(ctx, 200, new JsonObject { ["data"] = new JsonObject { ["ttl"] = 0 } }); return; }
        var list = query["list"] == "true";
        var kv2 = System.Text.RegularExpressions.Regex.Match(rawPath, "^/v1/secret/(data|metadata)/(.*)$");
        if (kv2.Success)
        {
            var key = Uri.UnescapeDataString(kv2.Groups[2].Value).TrimEnd('/');
            var kind = kv2.Groups[1].Value;
            if (kind == "metadata" && list)
            {
                var kids = Children(Kv2.Keys, key.Length > 0 ? key + "/" : "").ToList();
                if (kids.Count > 0) await Send(ctx, 200, new JsonObject { ["data"] = new JsonObject { ["keys"] = new JsonArray([.. kids.Select(k => (JsonNode?)k)]) } });
                else await Send(ctx, 404, new JsonObject { ["errors"] = new JsonArray() });
                return;
            }
            Kv2.TryGetValue(key, out var versions);
            if (kind == "metadata")
            {
                if (versions == null) { await Send(ctx, 404, new JsonObject { ["errors"] = new JsonArray() }); return; }
                var all = new JsonObject();
                for (var i = 0; i < versions.Count; i++) all[(i + 1).ToString()] = new JsonObject { ["created_time"] = versions[i].Created, ["deletion_time"] = versions[i].Deleted ? versions[i].Created : "", ["destroyed"] = false };
                await Send(ctx, 200, new JsonObject { ["data"] = new JsonObject { ["current_version"] = versions.Count, ["versions"] = all } });
                return;
            }
            if (ctx.Request.Method == "POST")
            {
                if (!Kv2.TryGetValue(key, out var existing)) Kv2[key] = existing = [];
                existing.Add(new Version { Data = body["data"]?.DeepClone(), Created = DateTimeOffset.FromUnixTimeMilliseconds(Now).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'") });
                await Send(ctx, 200, new JsonObject { ["data"] = new JsonObject { ["version"] = existing.Count } });
                return;
            }
            if (ctx.Request.Method == "DELETE")
            {
                if (versions is { Count: > 0 }) versions[^1].Deleted = true;
                ctx.Response.StatusCode = 204;
                return;
            }
            if (versions == null) { await Send(ctx, 404, new JsonObject { ["errors"] = new JsonArray() }); return; }
            var wanted = query.ContainsKey("version") ? int.Parse(query["version"]!) : versions.Count;
            var version = wanted >= 1 && wanted <= versions.Count ? versions[wanted - 1] : null;
            if (version == null || version.Deleted) { await Send(ctx, 404, new JsonObject { ["data"] = new JsonObject { ["metadata"] = new JsonObject { ["version"] = wanted, ["deletion_time"] = version?.Created ?? "" } } }); return; }
            await Send(ctx, 200, new JsonObject { ["data"] = new JsonObject { ["data"] = version.Data?.DeepClone(), ["metadata"] = new JsonObject { ["version"] = wanted, ["created_time"] = version.Created, ["deletion_time"] = "", ["destroyed"] = false } } });
            return;
        }
        var kv1 = System.Text.RegularExpressions.Regex.Match(rawPath, "^/v1/kv1/(.*)$");
        if (kv1.Success)
        {
            var key = Uri.UnescapeDataString(kv1.Groups[1].Value).TrimEnd('/');
            if (list)
            {
                var kids = Children(Kv1.Keys, key.Length > 0 ? key + "/" : "").ToList();
                if (kids.Count > 0) await Send(ctx, 200, new JsonObject { ["data"] = new JsonObject { ["keys"] = new JsonArray([.. kids.Select(k => (JsonNode?)k)]) } });
                else await Send(ctx, 404, new JsonObject { ["errors"] = new JsonArray() });
                return;
            }
            if (ctx.Request.Method == "POST") { Kv1[key] = body; ctx.Response.StatusCode = 204; return; }
            if (ctx.Request.Method == "DELETE") { Kv1.Remove(key); ctx.Response.StatusCode = 204; return; }
            if (Kv1.TryGetValue(key, out var data)) await Send(ctx, 200, new JsonObject { ["data"] = data.DeepClone() });
            else await Send(ctx, 404, new JsonObject { ["errors"] = new JsonArray() });
            return;
        }
        await Send(ctx, 404, new JsonObject { ["errors"] = new JsonArray("unsupported path") });
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

internal sealed class QuietLogger : ICliSecretBackendLogger
{
    public void Debug(string message) { }
    public void Info(string message) { }
    public void Warn(string message) { }
}

/// <summary>The HashiCorp Vault backend (spec 1b.8) against a fake Vault: KV v2 and v1, nested folders, versions, token and AppRole auth with renewal, and every way the server fails.</summary>
public sealed class SecretsHashicorpTests
{
    private const string Token = FakeVault.Token;

    private static CliSecretBackendContext Context(bool readOnly = false, TimeSpan? timeout = null) =>
        new() { Mount = "prod", ReadOnly = readOnly, Timeout = timeout ?? TimeSpan.FromSeconds(2), Logger = new QuietLogger() };

    private static ICliSecretBackendClient Connect(FakeVault fake, string settings = "{}", bool readOnly = false, TimeSpan? timeout = null)
    {
        var map = new Dictionary<string, JsonNode?> { ["address"] = fake.Url, ["token"] = Token };
        foreach (var (k, v) in JsonNode.Parse(settings)!.AsObject()) map[k] = v?.DeepClone();
        foreach (var k in map.Where(p => p.Value == null).Select(p => p.Key).ToList()) map.Remove(k);
        return new HashicorpVaultBackend(() => fake.Now).Connect(map, Context(readOnly, timeout));
    }

    private static JsonObject O(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Describes_AnIdAFormOfSettingsWithHints_WhatItCanDo()
    {
        var backend = new HashicorpVaultBackend();
        Assert.Equal("hashicorp-vault", backend.Id);
        Assert.Equal(new CliSecretBackendCapabilities(true, true, true), backend.Capabilities);
        var keys = backend.Settings.Select(s => s.Key).ToList();
        Assert.Equal(["address", "namespace", "mountPath", "kvVersion", "pathPrefix", "auth", "token", "roleId", "secretId", "approleMount", "caCert", "skipTlsVerify"], keys);
        var by = backend.Settings.ToDictionary(s => s.Key);
        Assert.Equal("secret", by["token"].Type);
        Assert.Equal("secret", by["secretId"].Type);
        Assert.True(by["address"].Validation!.Required);
        Assert.Contains("https://", by["address"].Placeholder);
        Assert.Equal(("auth", "token"), (by["token"].VisibleWhen!.Key, by["token"].VisibleWhen!.EqualsValue!.GetValue<string>()));
        Assert.Equal(("auth", "approle"), (by["roleId"].VisibleWhen!.Key, by["roleId"].VisibleWhen!.EqualsValue!.GetValue<string>()));
        Assert.True(by["caCert"].Advanced);
        Assert.Equal("advanced", by["caCert"].Group);
        Assert.True(by["address"].Endpoint);
        Assert.True(by["caCert"].Endpoint);
        Assert.True(by["skipTlsVerify"].Endpoint);
        Assert.False(by["token"].Endpoint);
        Assert.Equal(keys, HashicorpVaultBackend.SettingDefinitions().Select(s => s.Key));
    }

    [Fact]
    public void RefusesSettingsItCannotUse_WithoutEchoingACredential()
    {
        var backend = new HashicorpVaultBackend();
        JsonObject S(string json) => O(json);
        Dictionary<string, JsonNode?> M(string json) => S(json).ToDictionary(p => p.Key, p => p.Value?.DeepClone());
        Assert.Matches("http", Assert.Throws<InvalidOperationException>(() => backend.Connect(M($$"""{"address":"ftp://x","token":"{{Token}}"}"""), Context())).Message);
        Assert.Matches("address", Assert.Throws<InvalidOperationException>(() => backend.Connect(M($$"""{"address":"not a url","token":"{{Token}}"}"""), Context())).Message);
        Assert.Matches("token", Assert.Throws<InvalidOperationException>(() => backend.Connect(M("""{"address":"http://x","auth":"token"}"""), Context())).Message);
        Assert.Matches("secretId", Assert.Throws<InvalidOperationException>(() => backend.Connect(M("""{"address":"http://x","auth":"approle","roleId":"r"}"""), Context())).Message);
        Assert.Matches("kvVersion", Assert.Throws<InvalidOperationException>(() => backend.Connect(M($$"""{"address":"http://x","token":"{{Token}}","kvVersion":"3"}"""), Context())).Message);
        foreach (var bad in new[] { $$"""{"address":"ftp://x","token":"{{Token}}"}""", $$"""{"address":"http://x","token":"{{Token}}","mountPath":""}""" })
        {
            try { backend.Connect(M(bad), Context()); }
            catch (InvalidOperationException e) { Assert.DoesNotContain(Token, e.Message); }
        }
    }

    [Fact]
    public async Task Health_ReadsTheVaultVersion_ABadTokenAndASealedVaultAreToldApart()
    {
        await using var fake = await FakeVault.StartAsync();
        Assert.Equal(new CliSecretBackendHealth(true, null, "1.15.2"), await Connect(fake).HealthAsync());
        var denied = await Connect(fake, """{"token":"s.wrong"}""").HealthAsync();
        Assert.False(denied.Ok);
        Assert.Matches("(?i)permission denied|refused", denied.Message);
        Assert.DoesNotContain("s.wrong", denied.Message);
        fake.Sealed = true;
        var sealedHealth = await Connect(fake).HealthAsync();
        Assert.False(sealedHealth.Ok);
        Assert.Matches("(?i)sealed", sealedHealth.Message);
    }

    [Fact]
    public async Task ListsNestedFolders_AndMapsEachKvMapToATypedSecret_OneValueIsText_AMapIsKeyvalue_VersionsAndDatesComeWithIt()
    {
        await using var fake = await FakeVault.StartAsync();
        fake.Put("app/db", O("""{"username":"svc","password":"p4ss-word-1"}"""));
        fake.Put("app/db", O("""{"username":"svc","password":"p4ss-word-2"}"""));
        fake.Put("app/api-key", O("""{"value":"k-0123456789"}"""));
        fake.Put("top", O("""{"value":"x-top-secret"}"""));
        fake.Put("deep/a/b/c/d", O("""{"n":5,"flag":true,"nested":{"x":1}}"""));
        var items = await Connect(fake).ListAsync("");
        Assert.Equal(["app/api-key", "app/db", "deep/a/b/c/d", "top"], items.Select(i => i.Name).Order(StringComparer.Ordinal));
        var by = items.ToDictionary(i => i.Name);
        Assert.Equal(("text", "k-0123456789"), (by["app/api-key"].Type, by["app/api-key"].Value));
        Assert.Equal(("keyvalue", "svc", "p4ss-word-2", 2L, "2026-12-01T10:00:00.000Z"), (by["app/db"].Type, by["app/db"].Fields!["username"]!.GetValue<string>(), by["app/db"].Fields!["password"]!.GetValue<string>(), by["app/db"].Version, by["app/db"].CreatedAt));
        var deep = by["deep/a/b/c/d"].Fields!;
        Assert.Equal(["5", "true", """{"x":1}"""], [deep["n"]!.GetValue<string>(), deep["flag"]!.GetValue<string>(), deep["nested"]!.GetValue<string>()]);
        Assert.Equal(["app/api-key", "app/db"], (await Connect(fake).ListAsync("app")).Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Empty(await Connect(fake).ListAsync("nothing/here"));
    }

    [Fact]
    public async Task GetsOneSecret_NullForAMissingOrDeletedOne_KeepsMetadataOfTheVersionsAndReadsAnOldOne()
    {
        await using var fake = await FakeVault.StartAsync();
        fake.Put("app/db", O("""{"password":"old-pass-1234"}"""));
        fake.Put("app/db", O("""{"password":"new-pass-5678"}"""));
        var client = Connect(fake);
        var got = await client.GetAsync("app/db");
        Assert.Equal(("app/db", "new-pass-5678", 2L), (got!.Name, got.Fields!["password"]!.GetValue<string>(), got.Version));
        Assert.Null(await client.GetAsync("app/none"));
        var versions = await client.VersionsAsync("app/db");
        Assert.Equal([(1L, false), (2L, true)], versions.Select(v => (v.Version, v.Current ?? false)));
        Assert.DoesNotContain("pass", JsonSerializer.Serialize(versions));
        var old = await client.GetVersionAsync("app/db", 1);
        Assert.Equal(("old-pass-1234", 1L), (old!.Fields!["password"]!.GetValue<string>(), old.Version));
        Assert.Null(await client.GetVersionAsync("app/db", 9));
        await client.DeleteAsync("app/db");
        Assert.Null(await client.GetAsync("app/db"));
        Assert.Empty(await client.VersionsAsync("app/gone"));
    }

    [Fact]
    public async Task SendsTheNamespaceAndTheTokenHeaders_AndReadsUnderTheMountPathAndAPathPrefix()
    {
        await using var fake = await FakeVault.StartAsync();
        fake.Put("team/web/key", O("""{"value":"abcdef123456"}"""));
        var items = await Connect(fake, """{"namespace":"admin/team1","pathPrefix":"team/"}""").ListAsync("");
        Assert.Equal(["web/key"], items.Select(i => i.Name));
        Assert.Equal("admin/team1", fake.Namespace);
        Assert.Equal(Token, fake.LastTokenHeader);
        Assert.Equal("abcdef123456", (await Connect(fake, """{"pathPrefix":"team"}""").GetAsync("web/key"))!.Value);
    }

    [Fact]
    public async Task WritesAndDeletesThroughTheMount_AsTheTypeSays_AReadOnlyMountHasNoPutOrDelete()
    {
        await using var fake = await FakeVault.StartAsync();
        var client = Connect(fake);
        await client.PutAsync("new/one", new CliSecretBackendItem { Name = "new/one", Type = "text", Value = "text-value-1" });
        await client.PutAsync("new/two", new CliSecretBackendItem { Name = "new/two", Type = "keyvalue", Fields = O("""{"user":"u","pass":"p-1234567"}""") });
        Assert.Equal("""{"value":"text-value-1"}""", fake.Kv2["new/one"][0].Data!.ToJsonString());
        Assert.Equal("""{"user":"u","pass":"p-1234567"}""", fake.Kv2["new/two"][0].Data!.ToJsonString());
        Assert.True(await client.DeleteAsync("new/one"));
        Assert.Null(await client.GetAsync("new/one"));
        var readOnly = Connect(fake, readOnly: true);
        await Assert.ThrowsAsync<NotSupportedException>(() => readOnly.PutAsync("x", new CliSecretBackendItem { Name = "x", Type = "text", Value = "v" }));
        await Assert.ThrowsAsync<NotSupportedException>(() => readOnly.DeleteAsync("x"));
    }

    [Fact]
    public async Task ReadsAndWritesKvVersion1()
    {
        await using var fake = await FakeVault.StartAsync();
        fake.Kv1["legacy/db"] = O("""{"user":"u","password":"p-0001-1234"}""");
        fake.Kv1["legacy/api"] = O("""{"value":"v1-value-0000"}""");
        var client = Connect(fake, """{"mountPath":"kv1","kvVersion":"1"}""");
        Assert.Equal([("legacy/api", "text"), ("legacy/db", "keyvalue")], (await client.ListAsync("")).Select(i => (i.Name, i.Type!)).Order());
        Assert.Equal("p-0001-1234", (await client.GetAsync("legacy/db"))!.Fields!["password"]!.GetValue<string>());
        await client.PutAsync("legacy/new", new CliSecretBackendItem { Name = "legacy/new", Type = "text", Value = "new-v1-value" });
        Assert.Equal("""{"value":"new-v1-value"}""", fake.Kv1["legacy/new"].ToJsonString());
        Assert.True(await client.DeleteAsync("legacy/new"));
        Assert.False(fake.Kv1.ContainsKey("legacy/new"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.VersionsAsync("legacy/db"));
    }

    [Fact]
    public async Task EncodesAwkwardNamesInTheUrl_AndListsThemBack()
    {
        await using var fake = await FakeVault.StartAsync();
        fake.Put("a b/ü ñ#1?x", O("""{"value":"awkward-name-1"}"""));
        var client = Connect(fake);
        Assert.Equal(["a b/ü ñ#1?x"], (await client.ListAsync("")).Select(i => i.Name));
        Assert.Equal("awkward-name-1", (await client.GetAsync("a b/ü ñ#1?x"))!.Value);
    }

    [Fact]
    public async Task A403AndAServerErrorAreShortMessagesWithoutTheToken()
    {
        await using var fake = await FakeVault.StartAsync();
        fake.Put("app/x", O("""{"value":"abcdef123456"}"""));
        var err = await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake, """{"token":"s.not-valid-token"}""").ListAsync(""));
        Assert.Matches("permission denied", err.Message);
        Assert.DoesNotContain("s.not-valid-token", err.Message);
        fake.Leak = true;
        var leaked = await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake).ListAsync(""));
        Assert.Matches("500", leaked.Message);
        Assert.DoesNotContain(Token, leaked.Message);
    }

    [Fact]
    public async Task ASealedVaultIsSaidSo_AResponseThatIsNotJsonIsAnError_ASlowServerHitsTheTimeout()
    {
        await using var fake = await FakeVault.StartAsync();
        fake.Sealed = true;
        fake.Put("a", O("""{"value":"abcdef123456"}"""));
        Assert.Matches("(?i)sealed", (await Connect(fake).HealthAsync()).Message);
        fake.Sealed = false;
        fake.NonJson = true;
        Assert.Matches("not JSON", (await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake).ListAsync(""))).Message);
        fake.NonJson = false;
        fake.DelayMs = 800;
        var started = DateTime.UtcNow;
        var slow = await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake, timeout: TimeSpan.FromMilliseconds(100)).ListAsync(""));
        Assert.Matches("timed out", slow.Message);
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 700);
    }

    [Fact]
    public async Task DoesNotAnswerForAClosedPort_AConnectionErrorNamesTheAddress_NotACredential()
    {
        var fake = await FakeVault.StartAsync();
        var url = fake.Url;
        await fake.DisposeAsync();
        var client = new HashicorpVaultBackend().Connect(new Dictionary<string, JsonNode?> { ["address"] = url, ["token"] = Token }, Context());
        var err = await Assert.ThrowsAnyAsync<Exception>(() => client.ListAsync(""));
        Assert.Matches("cannot be reached|refused", err.Message);
        Assert.DoesNotContain(Token, err.Message);
    }

    [Fact]
    public async Task AppRole_LogsInWithTheRole_UsesTheTokenItGot_RenewsBeforeItExpires_AndLogsInAgainAfterA403()
    {
        await using var fake = await FakeVault.StartAsync();
        fake.Put("app/x", O("""{"value":"abcdef123456"}"""));
        const string Role = """{"auth":"approle","token":null,"roleId":"role-1","secretId":"approle-secret-id-9999"}""";
        var client = Connect(fake, Role);
        Assert.Single(await client.ListAsync(""));
        Assert.Equal(1, fake.Logins);
        Assert.Equal("s.approle-1", fake.LastTokenHeader);
        await client.ListAsync("");
        Assert.Equal(1, fake.Logins);
        // 100 s lease: past 70% of it the token is replaced before the call
        fake.Now += 80_000;
        await client.ListAsync("");
        Assert.Equal(2, fake.Logins);
        Assert.Equal("s.approle-2", fake.LastTokenHeader);
        // revoked on the server: one 403, one new login, the call succeeds
        fake.Tokens.Clear();
        Assert.Single(await client.ListAsync(""));
        Assert.Equal(3, fake.Logins);
        // a custom auth mount
        Assert.True((await Connect(fake, """{"auth":"approle","token":null,"roleId":"role-1","secretId":"approle-secret-id-9999","approleMount":"corp-approle"}""").HealthAsync()).Ok);
    }

    [Fact]
    public async Task AppRoleWithAWrongSecretId_FailsWithAMessageThatHoldsNeitherTheSecretIdNorTheToken()
    {
        await using var fake = await FakeVault.StartAsync();
        var client = Connect(fake, """{"auth":"approle","token":null,"roleId":"role-1","secretId":"wrong-secret-id-1"}""");
        var err = await Assert.ThrowsAnyAsync<Exception>(() => client.ListAsync(""));
        Assert.Matches("AppRole", err.Message);
        Assert.DoesNotContain("wrong-secret-id-1", err.Message);
        var health = await client.HealthAsync();
        Assert.False(health.Ok);
        Assert.DoesNotContain("wrong-secret-id-1", health.Message);
    }

    [Fact]
    public async Task Tls_ASelfSignedVaultFailsByDefault_WorksWithItsCa_AndWithSkipTlsVerify()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        var cert = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
        var pem = created.ExportCertificatePem();
        await using var fake = await FakeVault.StartAsync(cert);
        var refused = await Connect(fake).HealthAsync();
        Assert.False(refused.Ok);
        Assert.Matches("(?i)certificate|TLS|trusted", refused.Message);
        Assert.True((await Connect(fake, new JsonObject { ["caCert"] = pem }.ToJsonString()).HealthAsync()).Ok);
        Assert.True((await Connect(fake, """{"skipTlsVerify":true}""").HealthAsync()).Ok);
    }

    [Fact]
    public async Task ThePluginEntryRegistersTheBackend_AMountOfItShowsTheVaultSecretsInTheVaultAndResolvesThem_AndLeavesNoValueOnDisk()
    {
        await using var fake = await FakeVault.StartAsync();
        fake.Put("apps/db", O("""{"username":"svc","password":"vault-pass-777"}"""));
        fake.Put("apps/key", O("""{"value":"vault-api-key-42"}"""));
        using var dir = new SecretsTempDir();
        var h = await SecretsApiHost.StartAsync(cli => cli.AddPlugin<HashicorpSecretsPluginEntry>(id: "secrets-hashicorp"), dir);
        try
        {
            var backends = JsonNode.Parse(await (await h.Get("/-/backends", h.Admin)).Content.ReadAsStringAsync())!;
            Assert.Contains("hashicorp-vault", backends.ToJsonString());
            var created = await h.Post("/-/mounts", O($$"""{"id":"prod","path":"vault/prod","backend":"hashicorp-vault","settings":{"address":"{{fake.Url}}","token":"{{Token}}","pathPrefix":"apps"},"readOnly":true}"""), h.Admin);
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            var info = JsonNode.Parse(await created.Content.ReadAsStringAsync())!;
            Assert.Equal(("ok", 2, false), (info["state"]!.GetValue<string>(), info["count"]!.GetValue<int>(), info["writable"]!.GetValue<bool>()));
            var vault = h.Vault;
            Assert.Equal(["vault/prod/db", "vault/prod/key"], (await vault.ListAsync(new CliSecretFilter { Q = "vault/prod" })).Items.Select(i => i.Name).Order(StringComparer.Ordinal));
            Assert.Equal("vault-api-key-42", vault.Get("vault/prod/key"));
            Assert.Equal("vault-pass-777", vault.Get("vault/prod/db", "password"));
            foreach (var file in Directory.EnumerateFiles(dir.Path, "*", SearchOption.AllDirectories))
            {
                var text = await File.ReadAllTextAsync(file);
                foreach (var secret in new[] { "vault-pass-777", "vault-api-key-42", Token }) Assert.DoesNotContain(secret, text);
            }
        }
        finally
        {
            await h.DisposeAsync();
        }
    }
}
