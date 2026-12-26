using System.Net;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Security;
using Qodalis.Cli.Tests.Config;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>Hosts and origins (contract 21.2): a server without sign-in answers only the hosts it knows; a <c>Host</c> header is no proof of the own origin.</summary>
[Collection(ProcessEnvironment.Collection)]
public sealed class AllowedHostsTests
{
    private const string Version = "/api/v1/qcli/version";

    private static async Task<HttpResponseMessage> Get(ConfigTestHost h, string host)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Version);
        request.Headers.Host = host;
        return await h.Client.SendAsync(request);
    }

    [Fact]
    public void HostNames_AreParsedAndClassified()
    {
        Assert.Equal("example.com", CliHostPolicy.Hostname("Example.COM:8080"));
        Assert.Equal("app.example.com", CliHostPolicy.Hostname("https://app.example.com/x"));
        Assert.Equal("::1", CliHostPolicy.Hostname("[::1]:8047"));
        Assert.All(new[] { "localhost", "a.localhost", "127.0.0.1", "10.1.2.3", "::1" }, h => Assert.True(CliHostPolicy.IsLoopbackOrIp(h), h));
        Assert.All(new[] { "example.com", "localhost.evil.example", "xlocalhost" }, h => Assert.False(CliHostPolicy.IsLoopbackOrIp(h), h));
    }

    [Fact]
    public async Task AServerWithoutSignIn_RefusesADomainHostWith403_LoopbackNamesAndIpLiteralsPass()
    {
        await using var h = await ConfigTestHost.StartAsync();
        var refused = await Get(h, "evil.example:8047");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("host_not_allowed", JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
        foreach (var host in new[] { "localhost:8047", "app.localhost", "127.0.0.1:8047", "10.0.0.5", "[::1]:8047" })
            Assert.Equal(HttpStatusCode.OK, (await Get(h, host)).StatusCode);
    }

    [Fact]
    public async Task TheProbes_AnswerForAnyHost_OnAServerWithoutSignIn()
    {
        await using var h = await ConfigTestHost.StartAsync();
        foreach (var path in new[] { "/api/v1/qcli/status/live", "/api/v1/qcli/status/ready" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Host = "lb.internal.example:8047";
            Assert.NotEqual(HttpStatusCode.Forbidden, (await h.Client.SendAsync(request)).StatusCode);
        }
        // everything else of that host is still refused
        Assert.Equal(HttpStatusCode.Forbidden, (await Get(h, "lb.internal.example:8047")).StatusCode);
    }

    [Fact]
    public async Task WhenForwardedHostsAreTrusted_BothTheForwardedHostAndTheHostMustBeAllowed()
    {
        await using var h = await ConfigTestHost.StartAsync(cli =>
        {
            cli.SetAllowedHosts("app.example", "internal.example");
            cli.Services.Configure<Microsoft.AspNetCore.Builder.ForwardedHeadersOptions>(o => o.ForwardedHeaders = Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedHost);
        });
        async Task<HttpStatusCode> Forwarded(string host, string forwarded)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, Version);
            request.Headers.Host = host;
            request.Headers.Add("X-Forwarded-Host", forwarded);
            return (await h.Client.SendAsync(request)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, await Forwarded("internal.example", "app.example"));
        Assert.Equal(HttpStatusCode.Forbidden, await Forwarded("internal.example", "evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, await Forwarded("evil.example", "app.example"));
        // a forwarded host with a port, or a list of them (the first is the client's)
        Assert.Equal(HttpStatusCode.OK, await Forwarded("internal.example", "app.example:443"));
        Assert.Equal(HttpStatusCode.Forbidden, await Forwarded("internal.example", "app.example, evil.example"));
    }

    [Fact]
    public async Task WhenForwardedHostsAreNotTrusted_TheForwardedHeaderIsIgnoredByTheGuard()
    {
        await using var h = await ConfigTestHost.StartAsync(cli => cli.SetAllowedHosts("app.example"));
        var request = new HttpRequestMessage(HttpMethod.Get, Version);
        request.Headers.Host = "app.example";
        request.Headers.Add("X-Forwarded-Host", "evil.example");
        Assert.Equal(HttpStatusCode.OK, (await h.Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task TheOption_TheVariableAndTheHostOfAnAllowedOrigin_AdmitANameWildcardsToo()
    {
        Environment.SetEnvironmentVariable(CliHostPolicy.EnvironmentVariable, "env.example, *.wild.example");
        try
        {
            await using var h = await ConfigTestHost.StartAsync(cli => cli.SetAllowedHosts("opt.example").SetAllowedOrigins("https://origin.example"));
            foreach (var host in new[] { "opt.example", "env.example:80", "a.wild.example", "ORIGIN.example" })
                Assert.Equal(HttpStatusCode.OK, (await Get(h, host)).StatusCode);
            foreach (var host in new[] { "wild.example", "x.evil.example", "opt.example.evil" })
                Assert.Equal(HttpStatusCode.Forbidden, (await Get(h, host)).StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(CliHostPolicy.EnvironmentVariable, null);
        }
        await using var star = await ConfigTestHost.StartAsync(cli => cli.SetAllowedHosts("*"));
        Assert.Equal(HttpStatusCode.OK, (await Get(star, "anything.example")).StatusCode);
    }

    [Fact]
    public async Task AnUpgradeFromARebindingPage_IsRefused_OnAnUnprotectedServer_EvenWhenOriginEqualsHost()
    {
        await using var h = await ConfigTestHost.StartAsync(cli => cli.SetAllowedHosts("*"));
        // the host is allowed by a deployment, but a page of that name is still not the server's own origin
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => WsSession.OpenAsync(h.Host, "/ws/v2/qcli/events", "http://evil.example", "evil.example"));
        Assert.Contains("403", refused.Message);
        await using var local = await WsSession.OpenAsync(h.Host, "/ws/v2/qcli/events", "http://127.0.0.1:8047");
        await using var listed = await ConfigTestHost.StartAsync(cli => cli.SetAllowedHosts("*").SetAllowedOrigins("https://console.example"));
        await using var ok = await WsSession.OpenAsync(listed.Host, "/ws/v2/qcli/events", "https://console.example", "console.example");
        // and the plain unprotected server refuses the unknown host before any upgrade
        await using var strict = await ConfigTestHost.StartAsync();
        var noHost = await Assert.ThrowsAsync<InvalidOperationException>(() => WsSession.OpenAsync(strict.Host, "/ws/v2/qcli/events", null, "rebound.example"));
        Assert.Contains("403", noHost.Message);
    }

    [Fact]
    public async Task AProtectedServer_IsNotAffected_ByTheHostRule()
    {
        await using var h = await UsersTestHost.StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/qcli/version");
        request.Headers.Host = "any.example";
        Assert.NotEqual(HttpStatusCode.Forbidden, (await h.Client.SendAsync(request)).StatusCode);
    }
}
