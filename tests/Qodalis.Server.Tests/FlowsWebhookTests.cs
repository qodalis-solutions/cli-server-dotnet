using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>The webhook trigger (spec 7d): the public route, the token, the signature, the limits (port of the Node tests of <c>trigger.webhook</c>).</summary>
public sealed class FlowsWebhookTests
{
    private static string HookFlow(string config = "{}") => """
        {"schema":1,"nodes":[
          {"id":"trigger","type":"trigger.webhook","config":@CONFIG@},
          {"id":"done","type":"control.end","config":{"output":{"n":"{{ trigger.data.n }}","agent":"{{ trigger.headers[\"x-agent\"] }}","json":"{{ trigger.input.n }}"}}}],
         "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
        """.Replace("@CONFIG@", config);

    private static async Task<(FlowsApiHost Host, string Id)> SetupAsync(string config = "{}", bool enable = true, Action<QdFlowsBuilder>? flows = null)
    {
        var host = await FlowsApiHost.StartAsync(flows);
        var id = await host.MakeAsync("hooked", HookFlow(config), publish: true);
        if (enable) Assert.Equal(200, (await host.Post($"/{id}/enable")).Code);
        return (host, id);
    }

    private static async Task<(HttpStatusCode Status, JsonNode? Body)> PostAsync(FlowsApiHost host, string path, string? body = null, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body ?? "{}", Encoding.UTF8, "application/json") };
        configure?.Invoke(request);
        var response = await host.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length > 0 && response.Content.Headers.ContentType?.MediaType == "application/json" ? JsonNode.Parse(text) : null);
    }

    private static void HunterSecret(QdFlowsBuilder f) => f.SetSecrets(new Dictionary<string, string> { ["HUNTER"] = "hunter2" });

    private static string Sign(string secret, string body) => $"sha256={Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant()}";

    [Fact]
    public async Task Post_FlowsHooksToken_Answers202WithARunId_TheBodyAndLowerCaseHeadersReachTheRun_TheWebhookRouteGivesTheToken()
    {
        var (host, id) = await SetupAsync();
        await using var _ = host;
        var hook = await host.Get($"/{id}/webhook");
        Assert.Equal(200, hook.Code);
        var token = hook["token"]!.GetValue<string>();
        Assert.Matches("^[0-9a-f]{64}$", token);
        Assert.Equal($"/api/qd/flows/hooks/{token}", hook["path"]!.GetValue<string>());
        Assert.Equal(token, (await host.Get($"/{id}/webhook"))["token"]!.GetValue<string>());
        var path = hook["path"]!.GetValue<string>();
        Assert.Equal($"http://localhost{path}", hook["url"]!.GetValue<string>());
        Assert.False(hook["signed"]!.GetValue<bool>());
        var (status, body) = await PostAsync(host, path, """{"n":5}""", r =>
        {
            r.Headers.Add("X-Agent", "curl");
            r.Headers.Add("Authorization", "Bearer nope");
        });
        Assert.Equal(HttpStatusCode.Accepted, status);
        var done = await host.FinishedAsync(body!["runId"]!.GetValue<string>());
        Assert.Equal("5", done["output"]!["n"]!.ToString());
        Assert.Equal("curl", done["output"]!["agent"]!.GetValue<string>());
        Assert.Equal("5", done["output"]!["json"]!.ToString());
        Assert.DoesNotContain("Bearer nope", done["trigger"]!.ToJsonString());
        Assert.Equal("webhook", done["trigger"]!["kind"]!.GetValue<string>());
        // rotating makes the old token useless
        var rotated = await host.Post($"/{id}/webhook/rotate");
        Assert.NotEqual(token, rotated["token"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(host, path)).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(host, rotated["path"]!.GetValue<string>())).Status);
    }

    [Fact]
    public async Task Hook_404ForAnUnknownTokenADisabledFlowOrAMalformedToken_TheFlowKeepsWorkingOnceEnabledAgain()
    {
        var (host, id) = await SetupAsync(enable: false);
        await using var _ = host;
        var hook = await host.Get($"/{id}/webhook");
        var path = hook["path"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(host, path)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(host, $"/api/qd/flows/hooks/{new string('0', 64)}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(host, "/api/qd/flows/hooks/short")).Status);
        Assert.Equal(200, (await host.Post($"/{id}/enable")).Code);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(host, path)).Status);
    }

    [Fact]
    public async Task Hook_WithASecretTheCallNeedsAMatchingXSignatureOfTheRawBody_401Otherwise()
    {
        var (host, id) = await SetupAsync("""{"secret":"{{ secrets.HUNTER }}"}""", flows: HunterSecret);
        await using var _ = host;
        var hook = await host.Get($"/{id}/webhook");
        Assert.True(hook["signed"]!.GetValue<bool>());
        var path = hook["path"]!.GetValue<string>();
        const string body = """{"n":1}""";
        Task<(HttpStatusCode Status, JsonNode? Body)> Post(string? signature) => PostAsync(host, path, body, r =>
        {
            if (signature != null) r.Headers.Add("X-Signature", signature);
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(null)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("sha256=00")).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(Sign("wrong", body))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await Post(Sign("hunter2", body))).Status);
    }

    [Fact]
    public async Task Hook_ASecretWrittenAsASecretsReference_IsTheSecretOfTheServer_AMissingOneIs503NotConfigured()
    {
        var (host, id) = await SetupAsync("""{"secret":"{{ secrets.HOOK }}"}""", flows: f => f.SetSecrets(new Dictionary<string, string> { ["HOOK"] = "s3cret-value" }));
        await using var _ = host;
        var path = (await host.Get($"/{id}/webhook"))["path"]!.GetValue<string>();
        const string body = """{"n":2}""";
        Assert.Equal(HttpStatusCode.Unauthorized, (await PostAsync(host, path, body, r => r.Headers.Add("X-Signature", Sign("{{ secrets.HOOK }}", body)))).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(host, path, body, r => r.Headers.Add("X-Signature", Sign("s3cret-value", body)))).Status);
        var (other, otherId) = await SetupAsync("""{"secret":"{{ secrets.NOPE }}"}""");
        await using var _2 = other;
        var missing = await PostAsync(other, (await other.Get($"/{otherId}/webhook"))["path"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, missing.Status);
        Assert.Equal("not_configured", missing.Body!["error"]!.GetValue<string>());
        Assert.DoesNotContain("NOPE", missing.Body.ToJsonString());
    }

    [Fact]
    public async Task Hook_Limits_60CallsAMinutePerToken_429_AndABodyOver256KB_413()
    {
        // The count is per minute of the clock: do not let a minute end in the middle of the test
        if (DateTime.UtcNow.Second > 50) await Task.Delay(TimeSpan.FromSeconds(61 - DateTime.UtcNow.Second));
        var (host, id) = await SetupAsync();
        await using var _ = host;
        var path = (await host.Get($"/{id}/webhook"))["path"]!.GetValue<string>();
        var big = await PostAsync(host, path, $$"""{"blob":"{{new string('x', 300 * 1024)}}"}""");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.Status);
        var limited = 0;
        for (var i = 0; i < 70; i++) if ((await PostAsync(host, path, $$"""{"i":{{i}}}""")).Status == (HttpStatusCode)429) limited++;
        // one call was already counted by the 413 above
        Assert.True(limited >= 9, $"{limited} calls were limited");
    }

    [Fact]
    public async Task Hook_ABusyFlow_OverlapSkipWithItsSlotTaken_Answers429FlowBusy()
    {
        await using var host = await FlowsApiHost.StartAsync();
        const string def = """
            {"schema":1,"limits":{"overlap":"skip","maxConcurrentRuns":1},"nodes":[{"id":"trigger","type":"trigger.webhook","config":{}},{"id":"nap","type":"control.wait","config":{"duration":"1h"}},{"id":"done","type":"control.end","config":{}}],
             "edges":[{"id":"e1","from":"trigger","to":"nap","port":"out"},{"id":"e2","from":"nap","to":"done","port":"out"}]}
            """;
        var id = await host.MakeAsync("busy", def, publish: true);
        Assert.Equal(200, (await host.Post($"/{id}/enable")).Code);
        var info = await host.Get($"/{id}/webhook");
        var url = info["url"]!.GetValue<string>();
        Assert.EndsWith(info["path"]!.GetValue<string>(), url);
        var path = info["path"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(host, path)).Status);
        var second = await PostAsync(host, path);
        Assert.Equal((HttpStatusCode)429, second.Status);
        Assert.Equal("flow_busy", second.Body!["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Hook_ABodyThatIsNotJson_Is400_AnEmptyBodyIsAnEmptyObject()
    {
        var (host, id) = await SetupAsync();
        await using var _ = host;
        var path = (await host.Get($"/{id}/webhook"))["path"]!.GetValue<string>();
        var bad = await PostAsync(host, path, "{not json");
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_json"), (bad.Status, bad.Body!["error"]!.GetValue<string>()));
        var empty = await PostAsync(host, path, "");
        Assert.Equal(HttpStatusCode.Accepted, empty.Status);
    }

    private static async Task<string> PathOfAsync(FlowsApiHost host, string id) => (await host.Get($"/{id}/webhook"))["path"]!.GetValue<string>();

    private static async Task<int> RunsAsync(FlowsApiHost host) => (await host.Get("/runs"))["total"]!.GetValue<int>();

    private static Task<(HttpStatusCode Status, JsonNode? Body)> RawAsync(FlowsApiHost host, string path, string body, string contentType, string? signature = null) =>
        PostAsync(host, path, null, r =>
        {
            r.Content = new StringContent(body, new UTF8Encoding(false), contentType);
            if (signature != null) r.Headers.Add("X-Signature", signature);
        });

    [Fact]
    public async Task Hook_AJsonBodySentAsTextPlainWithAValidSignature_StartsARunWithTheData()
    {
        var (host, id) = await SetupAsync("""{"secret":"{{ secrets.HUNTER }}"}""", flows: HunterSecret);
        await using var _ = host;
        var path = await PathOfAsync(host, id);
        const string body = """{"n":11}""";
        var reply = await RawAsync(host, path, body, "text/plain", Sign("hunter2", body));
        Assert.Equal(HttpStatusCode.Accepted, reply.Status);
        var done = await host.FinishedAsync(reply.Body!["runId"]!.GetValue<string>());
        Assert.Equal("11", done["output"]!["n"]!.ToString());
        // any other content type too, and none at all
        var form = await RawAsync(host, path, body, "application/x-www-form-urlencoded", Sign("hunter2", body));
        Assert.True(form.Status == HttpStatusCode.Accepted, $"form content type: {form.Status} {form.Body}");
    }

    [Fact]
    public async Task Hook_UnusualJsonSpacingStillVerifies_TheSignatureIsOverTheRawBytes_NotOverTheJsonThatWasParsed()
    {
        var (host, id) = await SetupAsync("""{"secret":"{{ secrets.HUNTER }}"}""", flows: HunterSecret);
        await using var _ = host;
        var path = await PathOfAsync(host, id);
        const string spaced = "{ \"n\" :   7 ,\r\n  \"x\" : [ 1 ,2 ]\n}\n";
        var ok = await RawAsync(host, path, spaced, "application/json", Sign("hunter2", spaced));
        Assert.Equal(HttpStatusCode.Accepted, ok.Status);
        Assert.Equal("7", (await host.FinishedAsync(ok.Body!["runId"]!.GetValue<string>()))["output"]!["n"]!.ToString());
        // the signature of the compact form of the same JSON does not match the bytes that were sent
        var compact = JsonNode.Parse(spaced)!.ToJsonString();
        var refused = await RawAsync(host, path, spaced, "application/json", Sign("hunter2", compact));
        Assert.Equal((HttpStatusCode.Unauthorized, "bad_signature"), (refused.Status, refused.Body!["error"]!.GetValue<string>()));
        // and the signature must be the hex of the whole header: a different case of the hex digits is the same bytes, a different prefix is not
        Assert.Equal(HttpStatusCode.Unauthorized, (await RawAsync(host, path, spaced, "application/json", Sign("hunter2", spaced).Replace("sha256=", "sha1="))).Status);
    }

    [Fact]
    public async Task Hook_ABodyThatIsNotJson_Is400InvalidJsonAndMakesNoRun_AnEmptyOrBlankBodyStartsARunWithEmptyData()
    {
        var (host, id) = await SetupAsync();
        await using var _ = host;
        var path = await PathOfAsync(host, id);
        var before = await RunsAsync(host);
        foreach (var junk in new[] { "{not json", "[1,2", "hello", "{\"a\":1}{\"b\":2}" })
        {
            var bad = await PostAsync(host, path, junk);
            Assert.Equal((HttpStatusCode.BadRequest, "invalid_json"), (bad.Status, bad.Body!["error"]!.GetValue<string>()));
        }
        Assert.Equal(before, await RunsAsync(host));
        foreach (var blank in new[] { "", "  \r\n\t " })
        {
            var empty = await PostAsync(host, path, blank);
            Assert.Equal(HttpStatusCode.Accepted, empty.Status);
            var run = await host.FinishedAsync(empty.Body!["runId"]!.GetValue<string>());
            Assert.True(Qodalis.Server.Expressions.FlowExpression.DeepEqual(new JsonObject(), run["trigger"]!["data"]), $"trigger.data was {run["trigger"]!["data"]}");
        }
        Assert.Equal(before + 2, await RunsAsync(host));
    }

    [Fact]
    public async Task Hook_ABodyOver256KB_Is413TooLarge_AndMakesNoRun_ExactlyTheLimitIsAccepted_TheCheckComesBeforeTheSignature()
    {
        var (host, id) = await SetupAsync("""{"secret":"{{ secrets.HUNTER }}"}""", flows: HunterSecret);
        await using var _ = host;
        var path = await PathOfAsync(host, id);
        var before = await RunsAsync(host);
        var big = $$"""{"blob":"{{new string('x', 300 * 1024)}}"}""";
        // unsigned and badly signed: the size answers first
        foreach (var sig in new string?[] { null, "sha256=00" })
        {
            var reply = await RawAsync(host, path, big, "application/json", sig);
            Assert.Equal((HttpStatusCode.RequestEntityTooLarge, "too_large"), (reply.Status, reply.Body!["error"]!.GetValue<string>()));
        }
        Assert.Equal(before, await RunsAsync(host));
        var filler = FlowWebhooks.MaxBodyBytes - """{"blob":""}""".Length;
        var exact = $$"""{"blob":"{{new string('y', filler)}}"}""";
        Assert.Equal(FlowWebhooks.MaxBodyBytes, Encoding.UTF8.GetByteCount(exact));
        Assert.Equal(HttpStatusCode.Accepted, (await RawAsync(host, path, exact, "application/json", Sign("hunter2", exact))).Status);
    }

    [Fact]
    public async Task Hook_NeedsNoSession_OnAProtectedServerTheTokenIsTheCredential_WhileTheFlowsApiStillAsksForSignIn()
    {
        await using var h = await Helpers.UsersTestHost.StartAsync(o => o.ProtectServer = true, configureQd: qd => qd.AddFlows(f => f.WorkerIntervalMs = 20));
        var flows = h.Host.Services.GetRequiredService<FlowsService>();
        var made = await flows.CreateAsync(FlowsService.SystemCaller, new FlowCreateRequest { Name = JsonValue.Create("hooked"), Definition = (JsonObject)JsonNode.Parse(HookFlow())! });
        await flows.PublishAsync(FlowsService.SystemCaller, made.Id);
        await flows.SetEnabledAsync(FlowsService.SystemCaller, made.Id, true);
        var token = await h.Host.Services.GetRequiredService<FlowWebhooks>().TokenOfAsync(made.Id);
        using var anonymous = new HttpRequestMessage(HttpMethod.Post, $"{FlowWebhooks.Prefix}/{token}") { Content = new StringContent("""{"n":1}""", Encoding.UTF8, "application/json") };
        Assert.Equal(HttpStatusCode.Accepted, (await h.Client.SendAsync(anonymous)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.GetAsync("/api/v1/qd/flows")).StatusCode);
    }

    [Fact]
    public async Task Hook_ABadSignatureIs401BadSignature_AndWhenTheSignatureAndTheJsonAreBothWrongTheAnswerIs401NotAJsonError_NoRun()
    {
        var (host, id) = await SetupAsync("""{"secret":"{{ secrets.HUNTER }}"}""", flows: HunterSecret);
        await using var _ = host;
        var path = await PathOfAsync(host, id);
        var before = await RunsAsync(host);
        const string junk = "{not json";
        var both = await RawAsync(host, path, junk, "application/json", Sign("wrong", junk));
        Assert.Equal((HttpStatusCode.Unauthorized, "bad_signature"), (both.Status, both.Body!["error"]!.GetValue<string>()));
        var unsigned = await RawAsync(host, path, junk, "application/json");
        Assert.Equal((HttpStatusCode.Unauthorized, "bad_signature"), (unsigned.Status, unsigned.Body!["error"]!.GetValue<string>()));
        Assert.Equal(before, await RunsAsync(host));
        // a right signature over text that is not JSON gets as far as the JSON check
        var json = await RawAsync(host, path, junk, "application/json", Sign("hunter2", junk));
        Assert.Equal((HttpStatusCode.BadRequest, "invalid_json"), (json.Status, json.Body!["error"]!.GetValue<string>()));
        Assert.Equal(before, await RunsAsync(host));
    }

    [Fact]
    public async Task Hook_TheOrderOfTheChecks_TokenThenRateLimitThenTheFlowThenSizeThenSignatureThenJson()
    {
        // The count is per minute of the clock: do not let a minute end in the middle of the test
        if (DateTime.UtcNow.Second > 45) await Task.Delay(TimeSpan.FromSeconds(61 - DateTime.UtcNow.Second));
        var (host, id) = await SetupAsync("""{"secret":"{{ secrets.HUNTER }}"}""", enable: false, flows: HunterSecret);
        await using var _ = host;
        var path = await PathOfAsync(host, id);
        // a malformed token is 404 and is not counted
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(host, "/api/qd/flows/hooks/short")).Status);
        // the flow is disabled: 404 comes before the size and the signature
        var big = $$"""{"blob":"{{new string('x', 300 * 1024)}}"}""";
        Assert.Equal(HttpStatusCode.NotFound, (await RawAsync(host, path, big, "application/json", "sha256=00")).Status);
        Assert.Equal(200, (await host.Post($"/{id}/enable")).Code);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await RawAsync(host, path, big, "application/json", "sha256=00")).Status);
        // the rate limit comes before the flow checks: disable the flow, and the calls past the limit are 429 instead of 404
        Assert.Equal(200, (await host.Post($"/{id}/disable")).Code);
        // 60 a minute: calls go on until the first 429, the ones before already count. A busy process that takes a minute boundary in the middle of the loop starts a new count, so it may take more than 62
        var statuses = new List<HttpStatusCode>();
        (HttpStatusCode Status, JsonNode? Body) limited = default;
        for (var i = 0; i < 200 && limited.Body == null; i++)
        {
            var answer = await PostAsync(host, path);
            statuses.Add(answer.Status);
            if (answer.Status == (HttpStatusCode)429) limited = answer;
        }
        Assert.Contains(HttpStatusCode.NotFound, statuses);
        Assert.Equal(((HttpStatusCode)429, "rate_limited"), (limited.Status, limited.Body!["error"]!.GetValue<string>()));
        // another token is not limited
        var (other, otherId) = await SetupAsync();
        await using var _2 = other;
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(other, await PathOfAsync(other, otherId))).Status);
    }

    [Fact]
    public async Task Webhook_TheTokenRoutesNeedFlowsEdit_AndAFlowWithoutAWebhookTriggerHasNone()
    {
        await using var host = await FlowsApiHost.StartAsync();
        var plain = await host.MakeAsync("plain", publish: true);
        var hooked = await host.MakeAsync("hooked", HookFlow(), publish: true);
        var reader = FlowsApiHost.User("ann", "flows:read");
        Assert.Equal(403, (await host.Get($"/{hooked}/webhook", reader)).Code);
        Assert.Equal(403, (await host.Post($"/{hooked}/webhook/rotate", null, reader)).Code);
        var none = await host.Get($"/{plain}/webhook");
        Assert.Equal((400, "trigger"), (none.Code, none["field"]!.GetValue<string>()));
        Assert.Equal(200, (await host.Get($"/{hooked}/webhook", FlowsApiHost.User("bob", "flows:read", "flows:edit"))).Code);
    }

    [Fact]
    public async Task Yaml_TypeWebhookWithASecret()
    {
        await using var host = await FlowsApiHost.StartAsync();
        var service = host.Service<FlowsService>();
        const string yaml = "name: yaml-hook\ntrigger:\n  type: webhook\n  secret: \"{{ secrets.HOOK }}\"\nsteps:\n  - id: say\n    type: log\n    message: got {{ trigger.data.n }}\n";
        var read = await service.YamlCheckAsync(FlowsService.SystemCaller, JsonValue.Create(yaml));
        Assert.Empty(read.Errors);
        var trigger = read.Flows[0].Definition["nodes"]![0]!;
        Assert.Equal("trigger.webhook", trigger["type"]!.GetValue<string>());
        Assert.Equal("{{ secrets.HOOK }}", trigger["config"]!["secret"]!.GetValue<string>());
        await service.ImportYamlAsync(FlowsService.SystemCaller, JsonValue.Create(yaml));
        Assert.Contains("type: webhook\n  secret:", (await service.ToYamlAsync(FlowsService.SystemCaller, new FlowYamlExportRequest { Ids = new JsonArray("yaml-hook") })).Yaml);
    }

    [Fact]
    public async Task TheHookPrefixIsAPublicRouteOfTheServer()
    {
        await using var host = await FlowsApiHost.StartAsync();
        var routes = host.Service<Qodalis.Server.Security.QdServerOptions>().RoutePermissions;
        Assert.Contains(routes, r => r.Path == FlowWebhooks.Prefix && r.Public);
    }

    // ------------------------------------------------------------------ contract 22.4

    [Fact]
    public async Task AnUnknownToken_Answers404_WithoutARateLimitEntryAndWithoutReadingTheBody()
    {
        var (host, id) = await SetupAsync();
        await using var _ = host;
        var hooks = host.Service<FlowWebhooks>();
        var read = 0;
        var unknown = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        for (var i = 0; i < 70; i++)
        {
            var (status, _) = await hooks.ReceiveAsync(unknown, new Dictionary<string, string>(), _ => { read++; return Task.FromResult(Array.Empty<byte>()); });
            Assert.Equal(404, status);
        }
        Assert.Equal(0, read);
        Assert.Equal(0, hooks.RateEntries);
        // a known token gets an entry, and its body is read once the checks passed
        var token = (await host.Get($"/{id}/webhook"))["token"]!.GetValue<string>();
        var (ok, _) = await hooks.ReceiveAsync(token, new Dictionary<string, string>(), _ => { read++; return Task.FromResult(Encoding.UTF8.GetBytes("{}")); });
        Assert.Equal(202, ok);
        Assert.Equal((1, 1), (read, hooks.RateEntries));
    }

    [Fact]
    public async Task TheRateLimitMapIsSweptOfExpiredEntries_OnceAMinute()
    {
        var time = new Qodalis.Server.Tests.Helpers.FakeTimeProvider(new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        var store = new InMemoryFlowsStore();
        var hooks = new FlowWebhooks(store, time);
        var flow = new FlowRecord { Id = "f1", Name = "hooked", Title = "h", CreatedAt = "t", UpdatedAt = "t", CreatedBy = "x", UpdatedBy = "x", Enabled = false, Draft = new JsonObject() };
        await store.InsertFlowAsync(flow);
        var tokens = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            var f = flow with { Id = $"f{i + 2}", Name = $"hooked{i}" };
            await store.InsertFlowAsync(f);
            tokens.Add(await hooks.RotateAsync(f.Id));
        }
        foreach (var t in tokens) await hooks.ReceiveAsync(t, new Dictionary<string, string>(), []);
        Assert.Equal(5, hooks.RateEntries);
        time.Advance(TimeSpan.FromMinutes(2));
        await hooks.ReceiveAsync(tokens[0], new Dictionary<string, string>(), []);
        // the four others expired and were swept; the one just called is the only entry
        Assert.Equal(1, hooks.RateEntries);
    }
}
