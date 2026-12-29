using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Plugin.Secrets.Azure;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>A fake Entra sign-in and a fake Key Vault on one server (the fake of secrets-azure.test.ts).</summary>
internal sealed class FakeAzure : IAsyncDisposable
{
    public const string Tenant = "11111111-2222-3333-4444-555555555555";
    public const string Client = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    public const string ClientSecret = "client~secret.value-0123456789";

    public sealed class Version
    {
        public string Id { get; set; } = "";
        public string Value { get; set; } = "";
        public string? ContentType { get; set; }
        public long Created { get; set; }
        public long? Exp { get; set; }
        public bool Enabled { get; set; } = true;
    }

    public sealed class Item
    {
        public List<Version> Versions { get; } = [];
        public bool Deleted { get; set; }
    }

    public Dictionary<string, Item> Items { get; } = [];
    public Dictionary<string, long> Tokens { get; } = [];
    public int Logins;
    public int ExpiresIn = 3600;
    public int PageSize = 25;
    public int DelayMs;
    public volatile bool NonJson;
    public int? Status;
    public bool Leak;
    public bool DenyLogin;
    public long Now = 5_000_000;
    private WebApplication _app = null!;
    public string Url { get; private set; } = "";

    public static async Task<FakeAzure> StartAsync()
    {
        var fake = new FakeAzure();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        fake._app = builder.Build();
        fake._app.Run(fake.HandleAsync);
        await fake._app.StartAsync();
        fake.Url = fake._app.Urls.First();
        return fake;
    }

    public void Add(string name, string value, string? contentType = null, long? exp = null, bool enabled = true, int versions = 1)
    {
        var item = new Item();
        for (var i = 1; i <= versions; i++)
            item.Versions.Add(new Version { Id = $"ver{i}", Value = i == versions ? value : $"old-{i}", Created = 1_800_000_000 + i, ContentType = i == versions ? contentType : null, Exp = i == versions ? exp : null, Enabled = i != versions || enabled });
        Items[name] = item;
    }

    private static async Task Send(HttpContext ctx, int status, JsonNode body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json";
        await ctx.Response.WriteAsync(body.ToJsonString());
    }

    private static JsonObject Err(string code, string message) => new() { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    private JsonObject Bundle(string name, Version v)
    {
        var attrs = new JsonObject { ["enabled"] = v.Enabled, ["created"] = v.Created, ["updated"] = v.Created };
        if (v.Exp != null) attrs["exp"] = v.Exp;
        var o = new JsonObject { ["id"] = $"{Url}/secrets/{name}/{v.Id}", ["value"] = v.Value };
        if (v.ContentType != null) o["contentType"] = v.ContentType;
        o["attributes"] = attrs;
        return o;
    }

    private async Task HandleAsync(HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        var raw = await reader.ReadToEndAsync();
        if (DelayMs > 0) await Task.Delay(DelayMs);
        var path = ctx.Request.Path.Value!;
        var query = ctx.Request.Query;
        if (NonJson) { await ctx.Response.WriteAsync("<html>proxy</html>"); return; }
        if (path == $"/{Tenant}/oauth2/v2.0/token")
        {
            var form = System.Web.HttpUtility.ParseQueryString(raw);
            if (DenyLogin || form["client_secret"] != ClientSecret || form["client_id"] != Client || form["grant_type"] != "client_credentials")
            {
                await Send(ctx, 401, new JsonObject { ["error"] = "invalid_client", ["error_description"] = $"AADSTS7000215: Invalid client secret provided {form["client_secret"]}.\r\nTrace ID: x" });
                return;
            }
            Logins++;
            var token = $"eyJ.token-{Logins}.signature-part";
            Tokens[token] = Now + ExpiresIn * 1000L;
            await Send(ctx, 200, new JsonObject { ["access_token"] = token, ["expires_in"] = ExpiresIn, ["token_type"] = "Bearer" });
            return;
        }
        var bearer = (ctx.Request.Headers["authorization"].FirstOrDefault() ?? "").Replace("Bearer ", "");
        if (!Tokens.TryGetValue(bearer, out var expires) || expires <= Now) { await Send(ctx, 401, Err("Unauthorized", "Bearer token invalid or expired")); return; }
        if (Status is { } status) { await Send(ctx, status, Leak ? Err("InternalError", $"boom {bearer}") : new JsonObject()); return; }
        if (query["api-version"] != "7.4") { await Send(ctx, 400, Err("BadParameter", "api-version")); return; }
        if (path == "/secrets" && ctx.Request.Method == "GET")
        {
            var names = Items.Where(p => !p.Value.Deleted).Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
            var from = query.ContainsKey("$skiptoken") ? int.Parse(query["$skiptoken"]!) : 0;
            var page = names.Skip(from).Take(PageSize).ToList();
            var result = new JsonObject { ["value"] = new JsonArray([.. page.Select(n => (JsonNode?)new JsonObject { ["id"] = $"{Url}/secrets/{n}", ["attributes"] = new JsonObject { ["enabled"] = Items[n].Versions[^1].Enabled } })]) };
            if (from + PageSize < names.Count) result["nextLink"] = $"{Url}/secrets?api-version=7.4&$skiptoken={from + PageSize}";
            await Send(ctx, 200, result);
            return;
        }
        var m = System.Text.RegularExpressions.Regex.Match(path, "^/secrets/([^/]+)(?:/([^/]+))?$");
        if (m.Success)
        {
            var name = Uri.UnescapeDataString(m.Groups[1].Value);
            Items.TryGetValue(name, out var item);
            var live = item is { Deleted: false } ? item : null;
            var second = m.Groups[2].Success ? m.Groups[2].Value : null;
            if (second == "versions")
            {
                if (live == null) { await Send(ctx, 404, Err("SecretNotFound", "x")); return; }
                await Send(ctx, 200, new JsonObject { ["value"] = new JsonArray([.. live.Versions.Select(v => (JsonNode?)new JsonObject { ["id"] = $"{Url}/secrets/{name}/{v.Id}", ["attributes"] = new JsonObject { ["created"] = v.Created } })]) });
                return;
            }
            if (ctx.Request.Method == "PUT")
            {
                var body = JsonNode.Parse(raw)!.AsObject();
                if (!Items.TryGetValue(name, out var entry)) Items[name] = entry = new Item();
                entry.Deleted = false;
                entry.Versions.Add(new Version { Id = $"ver{entry.Versions.Count + 1}", Value = body["value"]!.GetValue<string>(), ContentType = body["contentType"]?.GetValue<string>(), Created = 1_800_000_000 + entry.Versions.Count });
                await Send(ctx, 200, Bundle(name, entry.Versions[^1]));
                return;
            }
            if (ctx.Request.Method == "DELETE")
            {
                if (live == null) { await Send(ctx, 404, Err("SecretNotFound", "x")); return; }
                live.Deleted = true;
                await Send(ctx, 200, new JsonObject());
                return;
            }
            if (live == null) { await Send(ctx, 404, Err("SecretNotFound", "A secret with (name/id) was not found in this key vault.")); return; }
            var v = second != null ? live.Versions.FirstOrDefault(x => x.Id == second) : live.Versions[^1];
            if (v != null) await Send(ctx, 200, Bundle(name, v)); else await Send(ctx, 404, Err("SecretNotFound", "version"));
            return;
        }
        await Send(ctx, 404, Err("NotFound", "x"));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>The Azure Key Vault backend (spec 1b.8) against a fake Entra sign-in and a fake vault: client credentials with a cached and renewed token, pages, versions, writes and every way the services fail.</summary>
public sealed class SecretsAzureTests
{
    private const string Tenant = FakeAzure.Tenant;
    private const string Client = FakeAzure.Client;
    private const string ClientSecret = FakeAzure.ClientSecret;

    private static CliSecretBackendContext Context(bool readOnly = false, TimeSpan? timeout = null) =>
        new() { Mount = "az", ReadOnly = readOnly, Timeout = timeout ?? TimeSpan.FromSeconds(2), Logger = new QuietLogger() };

    private static ICliSecretBackendClient Connect(FakeAzure fake, string settings = "{}", bool readOnly = false, TimeSpan? timeout = null)
    {
        var map = new Dictionary<string, JsonNode?> { ["vaultUrl"] = fake.Url, ["authorityHost"] = fake.Url, ["tenantId"] = Tenant, ["clientId"] = Client, ["clientSecret"] = ClientSecret };
        foreach (var (k, v) in JsonNode.Parse(settings)!.AsObject()) map[k] = v?.DeepClone();
        return new AzureKeyVaultBackend(() => fake.Now).Connect(map, Context(readOnly, timeout));
    }

    private static Dictionary<string, JsonNode?> M(string json) => JsonNode.Parse(json)!.AsObject().ToDictionary(p => p.Key, p => p.Value?.DeepClone());

    [Fact]
    public void Describes_AnIdAFormWithHints_WhatItCanDo()
    {
        var backend = new AzureKeyVaultBackend();
        Assert.Equal("azure-key-vault", backend.Id);
        Assert.Equal(new CliSecretBackendCapabilities(true, true, true), backend.Capabilities);
        var by = backend.Settings.ToDictionary(s => s.Key);
        Assert.Equal(["vaultUrl", "tenantId", "clientId", "clientSecret", "separator", "authorityHost", "scope"], by.Keys);
        Assert.Equal("secret", by["clientSecret"].Type);
        Assert.True(by["vaultUrl"].Validation!.Required);
        Assert.Contains("vault.azure.net", by["vaultUrl"].Placeholder);
        Assert.True(by["authorityHost"].Advanced);
        Assert.Equal("advanced", by["authorityHost"].Group);
        Assert.True(by["vaultUrl"].Endpoint);
        Assert.True(by["authorityHost"].Endpoint);
        Assert.Equal("--", by["separator"].Default!.GetValue<string>());
        Assert.Equal(by.Keys, AzureKeyVaultBackend.SettingDefinitions().Select(s => s.Key));
    }

    [Fact]
    public void RefusesSettingsItCannotUse_WithNoSecretInTheMessage()
    {
        var backend = new AzureKeyVaultBackend();
        Dictionary<string, JsonNode?> With(string key, string value)
        {
            var map = new Dictionary<string, JsonNode?> { ["vaultUrl"] = "https://v.vault.azure.net", ["tenantId"] = Tenant, ["clientId"] = Client, ["clientSecret"] = ClientSecret };
            map[key] = value;
            return map;
        }
        string Throws(string key, string value) => Assert.Throws<InvalidOperationException>(() => backend.Connect(With(key, value), Context())).Message;
        Assert.Matches("vaultUrl", Throws("vaultUrl", ""));
        Assert.Matches("vaultUrl", Throws("vaultUrl", "not a url"));
        Assert.Matches("https", Throws("vaultUrl", "ftp://x"));
        Assert.Matches("tenantId", Throws("tenantId", ""));
        Assert.Matches("clientId", Throws("clientId", ""));
        Assert.Matches("clientSecret", Throws("clientSecret", ""));
        Assert.Matches("separator", Throws("separator", "/"));
        Assert.DoesNotContain(ClientSecret, Throws("vaultUrl", "ftp://x"));
        Assert.DoesNotContain(ClientSecret, Throws("tenantId", "bad tenant"));
    }

    [Fact]
    public async Task Health_SignsInAndListsOneSecret_AWrongClientSecretIsToldApartAndNeverEchoed()
    {
        await using var fake = await FakeAzure.StartAsync();
        Assert.Equal(new CliSecretBackendHealth(true), await Connect(fake).HealthAsync());
        var wrong = await Connect(fake, """{"clientSecret":"wrong-client-secret-12345"}""").HealthAsync();
        Assert.False(wrong.Ok);
        Assert.Matches("sign-in", wrong.Message);
        Assert.Matches("AADSTS7000215", wrong.Message);
        Assert.DoesNotContain("wrong-client-secret-12345", wrong.Message);
        Assert.DoesNotContain("Trace ID", wrong.Message);
    }

    [Fact]
    public async Task ListsInPages_NamesWithTheSeparatorBecomeFolders_DisabledSecretsAreLeftOut_JsonContentBecomesKeyvalue_ExpiryComesAlong()
    {
        await using var fake = await FakeAzure.StartAsync();
        fake.PageSize = 2;
        fake.Add("prod--db", """{"user":"svc","password":"az-pass-1"}""", "application/json");
        fake.Add("prod--token", "plain-token-value", exp: 1_900_000_000);
        fake.Add("prod--deep--key", "deep-value-123");
        fake.Add("top", "top-value-1234");
        fake.Add("off", "disabled-value", enabled: false);
        var items = await Connect(fake).ListAsync("");
        Assert.Equal(["prod/db", "prod/deep/key", "prod/token", "top"], items.Select(i => i.Name).Order(StringComparer.Ordinal));
        var by = items.ToDictionary(i => i.Name);
        Assert.Equal("keyvalue", by["prod/db"].Type);
        Assert.Equal(["svc", "az-pass-1"], [by["prod/db"].Fields!["user"]!.GetValue<string>(), by["prod/db"].Fields!["password"]!.GetValue<string>()]);
        Assert.Equal(("text", "plain-token-value", DateTimeOffset.FromUnixTimeSeconds(1_900_000_000).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")), (by["prod/token"].Type, by["prod/token"].Value, by["prod/token"].ExpiresAt));
        Assert.Equal(["prod/db", "prod/deep/key", "prod/token"], (await Connect(fake).ListAsync("prod")).Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["prod--db", "prod--deep--key", "prod--token", "top"], (await Connect(fake, """{"separator":""}""").ListAsync("")).Select(i => i.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task GetsOneSecret_NullForAMissingOne_VersionsAreNumberedByAgeAndAnOldOneCanBeRead()
    {
        await using var fake = await FakeAzure.StartAsync();
        fake.Add("app--pass", "newest-value-3", versions: 3);
        var client = Connect(fake);
        var got = await client.GetAsync("app/pass");
        Assert.Equal(("text", "newest-value-3"), (got!.Type, got.Value));
        Assert.Null(await client.GetAsync("app/none"));
        Assert.Equal([(1L, false), (2L, false), (3L, true)], (await client.VersionsAsync("app/pass")).Select(v => (v.Version, v.Current ?? false)));
        Assert.Equal("old-1", (await client.GetVersionAsync("app/pass", 1))!.Value);
        Assert.Null(await client.GetVersionAsync("app/pass", 9));
        Assert.Empty(await client.VersionsAsync("app/none"));
    }

    [Fact]
    public async Task WritesAndDeletes_AMapAsJsonWithItsContentType_ANameKeyVaultCannotHoldIsRefused_AReadOnlyMountHasNoPutOrDelete()
    {
        await using var fake = await FakeAzure.StartAsync();
        var client = Connect(fake);
        await client.PutAsync("new/one", new CliSecretBackendItem { Name = "new/one", Type = "text", Value = "created-value-1" });
        await client.PutAsync("new/two", new CliSecretBackendItem { Name = "new/two", Type = "keyvalue", Fields = JsonNode.Parse("""{"user":"u"}""")!.AsObject() });
        Assert.Equal("created-value-1", fake.Items["new--one"].Versions[0].Value);
        Assert.Equal(("""{"user":"u"}""", "application/json"), (fake.Items["new--two"].Versions[0].Value, fake.Items["new--two"].Versions[0].ContentType));
        var bad = await Assert.ThrowsAnyAsync<Exception>(() => client.PutAsync("bad name_here", new CliSecretBackendItem { Name = "bad name_here", Type = "text", Value = "x-value-1234" }));
        Assert.Matches("cannot be a Key Vault name", bad.Message);
        Assert.True(await client.DeleteAsync("new/one"));
        Assert.False(await client.DeleteAsync("new/one"));
        var readOnly = Connect(fake, readOnly: true);
        await Assert.ThrowsAsync<NotSupportedException>(() => readOnly.PutAsync("x", new CliSecretBackendItem { Name = "x", Type = "text", Value = "v" }));
        await Assert.ThrowsAsync<NotSupportedException>(() => readOnly.DeleteAsync("x"));
    }

    [Fact]
    public async Task CachesTheToken_RenewsItBeforeItExpires_AndSignsInAgainAfterA401()
    {
        await using var fake = await FakeAzure.StartAsync();
        fake.Add("a", "abcdef123456");
        fake.ExpiresIn = 100;
        var client = Connect(fake);
        await client.ListAsync("");
        await client.ListAsync("");
        Assert.Equal(1, fake.Logins);
        fake.Now += 90_000;
        await client.ListAsync("");
        Assert.Equal(2, fake.Logins);
        fake.Tokens.Clear();
        Assert.Single(await client.ListAsync(""));
        Assert.Equal(3, fake.Logins);
    }

    [Fact]
    public async Task A403_ABusyVault_A5xxWithATokenInItsBody_AResponseThatIsNotJson_AndAClosedPortAreErrorsWithNoCredential()
    {
        var fake = await FakeAzure.StartAsync();
        fake.Add("a", "abcdef123456");
        fake.Status = 403;
        Assert.Matches("refused", (await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake).ListAsync(""))).Message);
        fake.Status = 429;
        Assert.Matches("busy", (await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake).ListAsync(""))).Message);
        fake.Status = 500;
        fake.Leak = true;
        var boom = await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake).ListAsync(""));
        Assert.Matches("500", boom.Message);
        Assert.DoesNotMatch("eyJ", boom.Message);
        fake.Status = null;
        fake.NonJson = true;
        Assert.Matches("not JSON", (await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake).ListAsync(""))).Message);
        var url = fake.Url;
        await fake.DisposeAsync();
        var client = new AzureKeyVaultBackend().Connect(M($$"""{"vaultUrl":"{{url}}","authorityHost":"{{url}}","tenantId":"{{Tenant}}","clientId":"{{Client}}","clientSecret":"{{ClientSecret}}"}"""), Context());
        var gone = await Assert.ThrowsAnyAsync<Exception>(() => client.ListAsync(""));
        Assert.Matches("cannot be reached", gone.Message);
        Assert.DoesNotContain(ClientSecret, gone.Message);
    }

    [Fact]
    public async Task ASlowServerHitsTheTimeout()
    {
        await using var fake = await FakeAzure.StartAsync();
        fake.DelayMs = 800;
        var started = DateTime.UtcNow;
        var err = await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake, timeout: TimeSpan.FromMilliseconds(100)).ListAsync(""));
        Assert.Matches("timed out", err.Message);
        Assert.True((DateTime.UtcNow - started).TotalMilliseconds < 700);
    }

    [Fact]
    public async Task ThePluginEntryRegistersTheBackend()
    {
        using var dir = new SecretsTempDir();
        var h = await SecretsApiHost.StartAsync(cli => cli.AddPlugin<AzureSecretsPluginEntry>(id: "secrets-azure"), dir);
        try
        {
            var backends = JsonNode.Parse(await (await h.Get("/-/backends", h.Admin)).Content.ReadAsStringAsync())!;
            Assert.Contains("azure-key-vault", backends.ToJsonString());
        }
        finally { await h.DisposeAsync(); }
    }
}
