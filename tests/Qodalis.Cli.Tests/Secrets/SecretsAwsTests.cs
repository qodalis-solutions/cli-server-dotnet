using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Plugin.Secrets.Aws;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>A fake AWS Secrets Manager that checks the SigV4 signature of every request (the fake of secrets-aws.test.ts).</summary>
internal sealed class FakeAws : IAsyncDisposable
{
    public const string Access = "AKIAQODALISEXAMPLE";
    public const string Secret = "qodalis/Example+SecretAccessKey0123456789";
    public const string Session = "FwoGZXIvYXdzEXAMPLE//////////token==";

    public sealed class Version
    {
        public string Id { get; set; } = "";
        public string? String { get; set; }
        public string? Binary { get; set; }
        public long Created { get; set; }
    }

    public sealed class Stored
    {
        public List<Version> Versions { get; } = [];
        public bool Deleted { get; set; }
    }

    public Dictionary<string, Stored> Secrets { get; } = [];
    public int PageSize = 100;
    public int Throttle;
    public int DelayMs;
    public volatile bool NonJson;
    public int? Status;
    public bool Leak;
    public List<string> Calls { get; } = [];
    public string? SessionSeen;
    private WebApplication _app = null!;
    public string Url { get; private set; } = "";

    public static async Task<FakeAws> StartAsync()
    {
        var fake = new FakeAws();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        fake._app = builder.Build();
        fake._app.Run(fake.HandleAsync);
        await fake._app.StartAsync();
        fake.Url = fake._app.Urls.First();
        return fake;
    }

    public void Add(string name, string? @string = null, string? binary = null, int versions = 1)
    {
        var stored = new Stored();
        for (var i = 1; i <= versions; i++)
            stored.Versions.Add(new Version { Id = $"v{i}", Created = 1_800_000_000 + i, String = i == versions ? @string : $"old-{i}", Binary = i == versions ? binary : null });
        Secrets[name] = stored;
    }

    private static async Task Send(HttpContext ctx, int status, JsonNode body)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/x-amz-json-1.1";
        await ctx.Response.WriteAsync(body.ToJsonString());
    }

    private static JsonObject Error(string type, string message) => new() { ["__type"] = type, ["message"] = message };

    private async Task HandleAsync(HttpContext ctx)
    {
        using var reader = new StreamReader(ctx.Request.Body);
        var raw = await reader.ReadToEndAsync();
        if (DelayMs > 0) await Task.Delay(DelayMs);
        if (NonJson) { await ctx.Response.WriteAsync("<html>gateway</html>"); return; }
        var target = (ctx.Request.Headers["x-amz-target"].FirstOrDefault() ?? "").Replace("secretsmanager.", "");
        lock (Calls) Calls.Add(target);
        SessionSeen = ctx.Request.Headers["x-amz-security-token"].FirstOrDefault();
        var date = ctx.Request.Headers["x-amz-date"].FirstOrDefault() ?? "";
        var headers = new Dictionary<string, string> { ["content-type"] = ctx.Request.Headers["content-type"].FirstOrDefault() ?? "", ["x-amz-target"] = ctx.Request.Headers["x-amz-target"].FirstOrDefault() ?? "" };
        var expected = SigV4.Sign(new SigV4Input("POST", new Uri($"http://{ctx.Request.Host}{ctx.Request.Path}{ctx.Request.QueryString}"), headers, raw, "eu-north-1", "secretsmanager", Access, Secret, SessionSeen != null ? Session : null, date));
        if (ctx.Request.Headers["authorization"].FirstOrDefault() != expected.Authorization)
        {
            await Send(ctx, 400, Error("InvalidSignatureException", $"The request signature does not match for {Access} {Secret}"));
            return;
        }
        if (Status is { } status) { await Send(ctx, status, Leak ? Error("InternalFailure", $"boom {Secret}") : new JsonObject()); return; }
        if (Throttle > 0) { Throttle--; await Send(ctx, 400, Error("ThrottlingException", "Rate exceeded")); return; }
        var body = string.IsNullOrEmpty(raw) ? new JsonObject() : JsonNode.Parse(raw)!.AsObject();
        Stored? Need(string id) => Secrets.TryGetValue(id, out var s) && !s.Deleted ? s : null;
        if (target == "ListSecrets")
        {
            var prefix = body["Filters"]?[0]?["Values"]?[0]?.GetValue<string>() ?? "";
            var all = Secrets.Where(p => p.Key.StartsWith(prefix, StringComparison.Ordinal) && !p.Value.Deleted).Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
            var from = body["NextToken"] != null ? int.Parse(body["NextToken"]!.GetValue<string>()) : 0;
            var size = Math.Min(PageSize, body["MaxResults"]?.GetValue<int>() ?? 100);
            var page = all.Skip(from).Take(size).ToList();
            var result = new JsonObject { ["SecretList"] = new JsonArray([.. page.Select(n => (JsonNode?)new JsonObject { ["Name"] = n })]) };
            if (from + size < all.Count) result["NextToken"] = (from + size).ToString();
            await Send(ctx, 200, result);
            return;
        }
        if (target == "GetSecretValue")
        {
            var s = Need(body["SecretId"]!.GetValue<string>());
            if (s == null) { await Send(ctx, 400, Error("ResourceNotFoundException", "Secrets Manager can't find the specified secret.")); return; }
            var v = body["VersionId"] != null ? s.Versions.FirstOrDefault(x => x.Id == body["VersionId"]!.GetValue<string>()) : s.Versions[^1];
            if (v == null) { await Send(ctx, 400, Error("ResourceNotFoundException", "version")); return; }
            var o = new JsonObject { ["Name"] = body["SecretId"]!.GetValue<string>(), ["VersionId"] = v.Id, ["CreatedDate"] = v.Created };
            if (v.Binary != null) o["SecretBinary"] = v.Binary; else o["SecretString"] = v.String;
            await Send(ctx, 200, o);
            return;
        }
        if (target == "ListSecretVersionIds")
        {
            var s = Need(body["SecretId"]!.GetValue<string>());
            if (s == null) { await Send(ctx, 400, Error("ResourceNotFoundException", "x")); return; }
            await Send(ctx, 200, new JsonObject { ["Versions"] = new JsonArray([.. s.Versions.Select((v, i) => (JsonNode?)new JsonObject { ["VersionId"] = v.Id, ["CreatedDate"] = v.Created, ["VersionStages"] = new JsonArray(i == s.Versions.Count - 1 ? "AWSCURRENT" : "AWSPREVIOUS") })]) });
            return;
        }
        if (target == "PutSecretValue")
        {
            var s = Need(body["SecretId"]!.GetValue<string>());
            if (s == null) { await Send(ctx, 400, Error("ResourceNotFoundException", "x")); return; }
            s.Versions.Add(new Version { Id = $"v{s.Versions.Count + 1}", String = body["SecretString"]?.GetValue<string>(), Binary = body["SecretBinary"]?.GetValue<string>(), Created = 1_800_000_000 + s.Versions.Count });
            await Send(ctx, 200, new JsonObject());
            return;
        }
        if (target == "CreateSecret")
        {
            var s = new Stored();
            s.Versions.Add(new Version { Id = "v1", String = body["SecretString"]?.GetValue<string>(), Binary = body["SecretBinary"]?.GetValue<string>(), Created = 1_800_000_000 });
            Secrets[body["Name"]!.GetValue<string>()] = s;
            await Send(ctx, 200, new JsonObject { ["Name"] = body["Name"]!.GetValue<string>() });
            return;
        }
        if (target == "DeleteSecret")
        {
            var s = Need(body["SecretId"]!.GetValue<string>());
            if (s == null) { await Send(ctx, 400, Error("ResourceNotFoundException", "x")); return; }
            s.Deleted = true;
            await Send(ctx, 200, new JsonObject { ["Name"] = body["SecretId"]!.GetValue<string>() });
            return;
        }
        await Send(ctx, 400, Error("UnknownOperationException", ""));
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>The AWS Secrets Manager backend (spec 1b.8) against a fake service that checks the SigV4 signature of every request: listing in pages, typed content, versions, writes, throttling and every way the service fails.</summary>
public sealed class SecretsAwsTests
{
    private const string Access = FakeAws.Access;
    private const string Secret = FakeAws.Secret;
    private const string Session = FakeAws.Session;
    private const long Now = 1_798_452_900_000; // 2026-12-28T10:15:00Z

    private static readonly List<int> Sleeps = [];

    private static CliSecretBackendContext Context(bool readOnly = false, TimeSpan? timeout = null) =>
        new() { Mount = "aws", ReadOnly = readOnly, Timeout = timeout ?? TimeSpan.FromSeconds(2), Logger = new QuietLogger() };

    private static ICliSecretBackendClient Connect(FakeAws fake, string settings = "{}", bool readOnly = false, TimeSpan? timeout = null, Dictionary<string, string?>? env = null)
    {
        var map = new Dictionary<string, JsonNode?> { ["region"] = "eu-north-1", ["endpoint"] = fake.Url, ["accessKeyId"] = Access, ["secretAccessKey"] = Secret };
        foreach (var (k, v) in JsonNode.Parse(settings)!.AsObject()) map[k] = v?.DeepClone();
        foreach (var k in map.Where(p => p.Value == null).Select(p => p.Key).ToList()) map.Remove(k);
        return new AwsSecretsBackend(() => Now, ms => { lock (Sleeps) Sleeps.Add(ms); return Task.CompletedTask; }, env ?? []).Connect(map, Context(readOnly, timeout));
    }

    private static Dictionary<string, JsonNode?> M(string json) => JsonNode.Parse(json)!.AsObject().ToDictionary(p => p.Key, p => p.Value?.DeepClone());

    public static IEnumerable<object[]> SigCases() => SecretsFixtures.Section("sigv4").GetProperty("cases").EnumerateArray().Select((_, i) => new object[] { i });

    [Theory]
    [MemberData(nameof(SigCases))]
    public void SignsLikeTheFixture(int index)
    {
        var c = SecretsFixtures.Section("sigv4").GetProperty("cases")[index];
        var query = string.Join("&", c.GetProperty("query").EnumerateObject().Select(p => $"{Uri.EscapeDataString(p.Name)}={Uri.EscapeDataString(p.Value.GetString()!)}"));
        var url = new Uri($"https://{c.GetProperty("host").GetString()}{c.GetProperty("path").GetString()}{(query != "" ? "?" + query : "")}");
        var headers = c.GetProperty("headers").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!);
        var session = c.TryGetProperty("sessionToken", out var st) ? st.GetString() : null;
        var o = SigV4.Sign(new SigV4Input(c.GetProperty("method").GetString()!, url, headers, c.GetProperty("body").GetString()!, c.GetProperty("region").GetString()!, c.GetProperty("service").GetString()!, c.GetProperty("accessKey").GetString()!, c.GetProperty("secretKey").GetString()!, session, c.GetProperty("amzDate").GetString()!));
        var e = c.GetProperty("expected");
        Assert.Equal(e.GetProperty("signedHeaders").GetString(), o.SignedHeaders);
        Assert.Equal(e.GetProperty("payloadHash").GetString(), o.PayloadHash);
        Assert.Equal(e.GetProperty("canonicalRequest").GetString(), o.CanonicalRequest);
        Assert.Equal(e.GetProperty("signature").GetString(), o.Signature);
        Assert.Equal(e.GetProperty("authorization").GetString(), o.Authorization);
    }

    [Fact]
    public void Describes_AnIdAFormWithHints_WhatItCanDo()
    {
        var backend = new AwsSecretsBackend();
        Assert.Equal("aws-secrets-manager", backend.Id);
        Assert.Equal(new CliSecretBackendCapabilities(true, true, true), backend.Capabilities);
        var by = backend.Settings.ToDictionary(s => s.Key);
        Assert.Equal(["region", "accessKeyId", "useServerCredentials", "secretAccessKey", "sessionToken", "namePrefix", "endpoint"], by.Keys);
        Assert.Equal("secret", by["secretAccessKey"].Type);
        Assert.Equal("secret", by["sessionToken"].Type);
        Assert.True(by["region"].Validation!.Required);
        Assert.Equal("eu-north-1", by["region"].Placeholder);
        Assert.True(by["endpoint"].Advanced);
        Assert.Equal("advanced", by["endpoint"].Group);
        Assert.True(by["endpoint"].Endpoint);
        Assert.True(by["region"].Endpoint);
        // The keys are asked only for a mount that signs with its own (a switch never set counts as off)
        Assert.Equal("""{"key":"useServerCredentials","anyOf":[{"key":"useServerCredentials","equals":false},{"key":"useServerCredentials","equals":null}]}""", System.Text.Json.JsonSerializer.Serialize(by["accessKeyId"].VisibleWhen));
        Assert.NotNull(by["secretAccessKey"].VisibleWhen);
        Assert.Equal(by.Keys, AwsSecretsBackend.SettingDefinitions().Select(s => s.Key));
    }

    [Fact]
    public async Task RefusesSettingsItCannotUse_WithNoCredentialInTheMessage_TheEnvironmentStandsInOnlyWhenTheFormSaysSo()
    {
        var backend = new AwsSecretsBackend(env: new Dictionary<string, string?>());
        Assert.Matches("region", Assert.Throws<InvalidOperationException>(() => backend.Connect(M($$"""{"accessKeyId":"{{Access}}","secretAccessKey":"{{Secret}}"}"""), Context())).Message);
        Assert.Matches("region", Assert.Throws<InvalidOperationException>(() => backend.Connect(M($$"""{"region":"mars","accessKeyId":"{{Access}}","secretAccessKey":"{{Secret}}"}"""), Context())).Message);
        Assert.Matches("no credentials: enter keys or turn on", Assert.Throws<InvalidOperationException>(() => backend.Connect(M("""{"region":"eu-north-1"}"""), Context())).Message);
        Assert.Matches("secretAccessKey", Assert.Throws<InvalidOperationException>(() => backend.Connect(M($$"""{"region":"eu-north-1","accessKeyId":"{{Access}}"}"""), Context())).Message);
        try { backend.Connect(M($$"""{"region":"eu-north-1","accessKeyId":"{{Access}}","endpoint":"ftp://x"}"""), Context()); }
        catch (InvalidOperationException e) { Assert.DoesNotContain(Access, e.Message); }
        await using var fake = await FakeAws.StartAsync();
        fake.Add("one", "plain-text-value");
        var viaEnv = Connect(fake, """{"accessKeyId":null,"secretAccessKey":null,"useServerCredentials":true}""", env: new() { ["AWS_ACCESS_KEY_ID"] = Access, ["AWS_SECRET_ACCESS_KEY"] = Secret, ["AWS_SESSION_TOKEN"] = Session });
        Assert.Equal(["one"], (await viaEnv.ListAsync("")).Select(i => i.Name));
        Assert.Equal(Session, fake.SessionSeen);
        // Keys left empty without the switch never fall back to the environment
        var withEnv = new AwsSecretsBackend(env: new Dictionary<string, string?> { ["AWS_ACCESS_KEY_ID"] = Access, ["AWS_SECRET_ACCESS_KEY"] = Secret });
        Assert.Matches("no credentials", Assert.Throws<InvalidOperationException>(() => withEnv.Connect(M("""{"region":"eu-north-1"}"""), Context())).Message);
        Assert.Matches("AWS_ACCESS_KEY_ID", Assert.Throws<InvalidOperationException>(() => backend.Connect(M("""{"region":"eu-north-1","useServerCredentials":true}"""), Context())).Message);
    }

    [Fact]
    public void TheServersCredentialsSwitch_IsABooleanThatIsOffByDefault_AndItsLabelNeverSaysAmbientOrEnv()
    {
        var field = AwsSecretsBackend.SettingDefinitions().Single(d => d.Key == "useServerCredentials");
        Assert.Equal("boolean", field.Type);
        Assert.False(field.Default!.GetValue<bool>());
        Assert.DoesNotMatch("(?i)ambient|env", field.Label);
    }

    [Fact]
    public async Task TheTimeThatIsSignedIsTheTimeThatIsSent_EvenWhenTheClockMovesBetweenReadings()
    {
        await using var fake = await FakeAws.StartAsync();
        var t = new DateTimeOffset(2026, 12, 28, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        // A clock that moves a second on every reading: two readings in one call give two different times, and the fake refuses the signature
        var client = new AwsSecretsBackend(() => t += 1000, env: new Dictionary<string, string?>()).Connect(M($$"""{"region":"eu-north-1","endpoint":"{{fake.Url}}","accessKeyId":"{{Access}}","secretAccessKey":"{{Secret}}"}"""), Context());
        Assert.Empty(await client.ListAsync(""));
    }

    [Fact]
    public async Task Health_AGoodSignatureIsOk_AWrongKeyIsToldApartWithoutEchoingTheKey()
    {
        await using var fake = await FakeAws.StartAsync();
        Assert.Equal(new CliSecretBackendHealth(true), await Connect(fake).HealthAsync());
        var wrong = await Connect(fake, """{"secretAccessKey":"a-wrong-secret-key-1234567"}""").HealthAsync();
        Assert.False(wrong.Ok);
        Assert.Matches("InvalidSignature", wrong.Message);
        Assert.DoesNotContain("a-wrong-secret-key-1234567", wrong.Message);
        Assert.DoesNotContain(Access, wrong.Message);
    }

    [Fact]
    public async Task ListsInPages_MapsTheContentToTypes_AndAppliesTheNamePrefix()
    {
        await using var fake = await FakeAws.StartAsync();
        fake.PageSize = 2;
        fake.Add("prod/db", """{"user":"svc","password":"aws-pass-1","port":5432}""");
        fake.Add("prod/token", "plain-token-value");
        fake.Add("prod/nested/cert", binary: "AQIDBA==");
        fake.Add("prod/list", "[1,2,3]");
        fake.Add("other/x", "not-under-the-prefix");
        var items = await Connect(fake, """{"namePrefix":"prod/"}""").ListAsync("");
        Assert.Equal(["db", "list", "nested/cert", "token"], items.Select(i => i.Name).Order(StringComparer.Ordinal));
        var by = items.ToDictionary(i => i.Name);
        Assert.Equal("keyvalue", by["db"].Type);
        Assert.Equal(["svc", "aws-pass-1", "5432"], [by["db"].Fields!["user"]!.GetValue<string>(), by["db"].Fields!["password"]!.GetValue<string>(), by["db"].Fields!["port"]!.GetValue<string>()]);
        Assert.Equal(("text", "plain-token-value"), (by["token"].Type, by["token"].Value));
        Assert.Equal(("text", "[1,2,3]"), (by["list"].Type, by["list"].Value));
        Assert.Equal(("file", "AQIDBA==", "cert"), (by["nested/cert"].Type, by["nested/cert"].Fields!["content"]!.GetValue<string>(), by["nested/cert"].Fields!["fileName"]!.GetValue<string>()));
        Assert.True(fake.Calls.Count(c => c == "ListSecrets") > 1);
        Assert.Equal(["nested/cert"], (await Connect(fake, """{"namePrefix":"prod/"}""").ListAsync("nested")).Select(i => i.Name));
    }

    [Fact]
    public async Task GetsOneSecret_NullForAMissingOrDeletedOne_VersionsAreNumberedByAgeAndAnOldOneCanBeRead()
    {
        await using var fake = await FakeAws.StartAsync();
        fake.Add("app/pass", "newest-value-3", versions: 3);
        var client = Connect(fake);
        var got = await client.GetAsync("app/pass");
        Assert.Equal(("text", "newest-value-3", DateTimeOffset.FromUnixTimeSeconds(1_800_000_003).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")), (got!.Type, got.Value, got.CreatedAt));
        Assert.Null(await client.GetAsync("app/none"));
        Assert.Equal([(1L, false), (2L, false), (3L, true)], (await client.VersionsAsync("app/pass")).Select(v => (v.Version, v.Current ?? false)));
        Assert.Equal("old-1", (await client.GetVersionAsync("app/pass", 1))!.Value);
        Assert.Null(await client.GetVersionAsync("app/pass", 9));
        Assert.Empty(await client.VersionsAsync("app/none"));
    }

    [Fact]
    public async Task WritesANewVersionOrANewSecret_AndDeletes_AReadOnlyMountHasNoPutOrDelete()
    {
        await using var fake = await FakeAws.StartAsync();
        var client = Connect(fake, """{"namePrefix":"prod/"}""");
        await client.PutAsync("new", new CliSecretBackendItem { Name = "new", Type = "text", Value = "created-value-1" });
        Assert.Equal("created-value-1", fake.Secrets["prod/new"].Versions[0].String);
        await client.PutAsync("new", new CliSecretBackendItem { Name = "new", Type = "keyvalue", Fields = JsonNode.Parse("""{"user":"u","pass":"p-1"}""")!.AsObject() });
        Assert.Equal(["created-value-1", """{"user":"u","pass":"p-1"}"""], fake.Secrets["prod/new"].Versions.Select(v => v.String));
        Assert.True(await client.DeleteAsync("new"));
        Assert.False(await client.DeleteAsync("new"));
        var readOnly = Connect(fake, readOnly: true);
        await Assert.ThrowsAsync<NotSupportedException>(() => readOnly.PutAsync("x", new CliSecretBackendItem { Name = "x", Type = "text", Value = "v" }));
        await Assert.ThrowsAsync<NotSupportedException>(() => readOnly.DeleteAsync("x"));
    }

    [Fact]
    public async Task RetriesThrottlingWithAGrowingWait_AndGivesUpWithAClearMessageAfterAFewTries()
    {
        await using var fake = await FakeAws.StartAsync();
        fake.Add("a", "abcdef123456");
        lock (Sleeps) Sleeps.Clear();
        fake.Throttle = 2;
        Assert.Single(await Connect(fake).ListAsync(""));
        lock (Sleeps)
        {
            Assert.Equal(2, Sleeps.Count);
            Assert.True(Sleeps[1] > Sleeps[0]);
        }
        fake.Throttle = 10;
        var err = await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake).ListAsync(""));
        Assert.Matches("ThrottlingException", err.Message);
    }

    [Fact]
    public async Task A5xxAnswer_AResponseThatIsNotJson_AndAClosedPortAreErrors_TheMessageHoldsNoKey()
    {
        var fake = await FakeAws.StartAsync();
        fake.Status = 500;
        fake.Leak = true;
        var boom = await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake).ListAsync(""));
        Assert.Matches("InternalFailure", boom.Message);
        Assert.DoesNotContain(Secret, boom.Message);
        fake.Status = null;
        fake.NonJson = true;
        Assert.Matches("not JSON", (await Assert.ThrowsAnyAsync<Exception>(() => Connect(fake).ListAsync(""))).Message);
        var url = fake.Url;
        await fake.DisposeAsync();
        var client = new AwsSecretsBackend(() => Now).Connect(M($$"""{"region":"eu-north-1","endpoint":"{{url}}","accessKeyId":"{{Access}}","secretAccessKey":"{{Secret}}"}"""), Context());
        var gone = await Assert.ThrowsAnyAsync<Exception>(() => client.ListAsync(""));
        Assert.Matches("cannot be reached", gone.Message);
        Assert.DoesNotContain(Secret, gone.Message);
    }

    [Fact]
    public async Task ASlowServiceHitsTheTimeout()
    {
        await using var fake = await FakeAws.StartAsync();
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
        var h = await SecretsApiHost.StartAsync(cli => cli.AddPlugin<AwsSecretsPluginEntry>(id: "secrets-aws"), dir);
        try
        {
            var backends = JsonNode.Parse(await (await h.Get("/-/backends", h.Admin)).Content.ReadAsStringAsync())!;
            Assert.Contains("aws-secrets-manager", backends.ToJsonString());
        }
        finally { await h.DisposeAsync(); }
    }
}
