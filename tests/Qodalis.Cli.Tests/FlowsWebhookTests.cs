using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Cli.Plugin.Flows;

namespace Qodalis.Cli.Tests;

/// <summary>The webhook trigger (spec 7d): the public route, the token, the signature, the limits (port of the Node tests of <c>trigger.webhook</c>).</summary>
public sealed class FlowsWebhookTests
{
    private static string HookFlow(string config = "{}") => """
        {"schema":1,"nodes":[
          {"id":"trigger","type":"trigger.webhook","config":@CONFIG@},
          {"id":"done","type":"control.end","config":{"output":{"n":"{{ trigger.data.n }}","agent":"{{ trigger.headers[\"x-agent\"] }}","json":"{{ trigger.input.n }}"}}}],
         "edges":[{"id":"e1","from":"trigger","to":"done","port":"out"}]}
        """.Replace("@CONFIG@", config);

    private static async Task<(FlowsApiHost Host, string Id)> SetupAsync(string config = "{}", bool enable = true, Action<CliFlowsBuilder>? flows = null)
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
        Assert.Equal($"/api/qcli/flows/hooks/{token}", hook["path"]!.GetValue<string>());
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
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(host, $"/api/qcli/flows/hooks/{new string('0', 64)}")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await PostAsync(host, "/api/qcli/flows/hooks/short")).Status);
        Assert.Equal(200, (await host.Post($"/{id}/enable")).Code);
        Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(host, path)).Status);
    }

    [Fact]
    public async Task Hook_WithASecretTheCallNeedsAMatchingXSignatureOfTheRawBody_401Otherwise()
    {
        var (host, id) = await SetupAsync("""{"secret":"hunter2"}""");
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
    public async Task Hook_ASecretWrittenAsASecretsReference_IsTheSecretOfTheServer_AMissingOneIs500SecretMissing()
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
        Assert.Equal(HttpStatusCode.InternalServerError, missing.Status);
        Assert.Equal("secret_missing", missing.Body!["error"]!.GetValue<string>());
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
        var routes = host.Service<Qodalis.Cli.Security.CliServerOptions>().RoutePermissions;
        Assert.Contains(routes, r => r.Path == FlowWebhooks.Prefix && r.Public);
    }
}
