using System.Net;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests.Config;

/// <summary>
/// <c>GET /api/v1/qcli/choices/{provider}</c>: any signed-in caller asks, a provider with a permission answers an empty list without it, 404
/// <c>unknown_choice_provider</c>, at most 50 items with the real total (the counterpart of the route tests of cli-server-node <c>choices-in-flows.test.ts</c>).
/// </summary>
public sealed class ChoicesRouteTests : IAsyncLifetime
{
    private UsersTestHost _host = null!;
    private string _ann = "";
    private string _bob = "";

    public async Task InitializeAsync()
    {
        _host = await UsersTestHost.StartAsync(configureCli: cli =>
        {
            cli.AddChoiceProvider("gated", _ => [new CliConfigChoice { Value = "admin" }], new CliChoiceProviderOptions { Permission = ["users:read"] });
        });
        var root = await _host.RootTokenAsync();
        _ann = await _host.UserWithPermissionsAsync(root, "ann", "commands:execute");
        _bob = await _host.UserWithPermissionsAsync(root, "bob", "users:read");
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static JsonNode Body(HttpResponseMessage res) => JsonNode.Parse(res.Content.ReadAsStringAsync().GetAwaiter().GetResult())!;

    [Fact]
    public async Task AnySignedInCaller_ReadsAProviderWithoutAPermission_NobodySignedInIsRefused()
    {
        var res = await _host.GetAsync("choices/time-zones?q=chisinau", _ann);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("Europe/Chisinau", Body(res)["items"]!.AsArray().Select(i => i!["value"]!.GetValue<string>()));
        Assert.Equal("no-store", res.Headers.CacheControl?.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await _host.Client.GetAsync($"{UsersTestHost.Base}/choices/time-zones")).StatusCode);
    }

    [Fact]
    public async Task AProviderWithAPermission_AnswersAnEmptyListNot403_ToACallerWithoutIt()
    {
        var denied = await _host.GetAsync("choices/gated", _ann);
        Assert.Equal(HttpStatusCode.OK, denied.StatusCode);
        Assert.Equal("""{"items":[],"total":0}""", Body(denied).ToJsonString());
        Assert.Equal(["admin"], Body(await _host.GetAsync("choices/gated", _bob))["items"]!.AsArray().Select(i => i!["value"]!.GetValue<string>()));
    }

    [Fact]
    public async Task AnUnknownProvider_Is404UnknownChoiceProvider_AtMost50ItemsWithTheRealTotal()
    {
        var missing = await _host.GetAsync("choices/nope", _ann);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var body = Body(missing);
        Assert.Equal("unknown_choice_provider", body["code"]!.GetValue<string>());
        Assert.IsType<string>(body["error"]!.GetValue<string>());
        var zones = Body(await _host.GetAsync("choices/time-zones", _ann));
        Assert.Equal(50, zones["items"]!.AsArray().Count);
        Assert.True(zones["total"]!.GetValue<int>() > 50);
    }

    [Fact]
    public async Task AnUnprotectedServer_AnswersEveryCaller()
    {
        await using var open = await ConfigTestHost.StartAsync();
        var res = await open.Client.GetAsync("/api/v1/qcli/choices/permissions");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(JsonNode.Parse(await res.Content.ReadAsStringAsync())!["items"]!.AsArray().Count > 5);
    }
}
