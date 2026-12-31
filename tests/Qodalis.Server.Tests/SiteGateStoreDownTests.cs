using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Health;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>
/// The gate of a site-only host runs before every route and socket and reads the routing table of the site store: a store that is down never takes the Console, the API or the health probes down. The last good
/// table is kept (a host known to be isolated stays isolated, any other request is served as before), the table is read again no faster than every few seconds and by one request at a time, and the
/// <c>site</c> entry of the health list shows the failure. Without any table ever read every request passes.
/// </summary>
public abstract class SiteGateStoreDownTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    private const string AlphaHost = "a.example.com";
    private const string BetaHost = "b.example.com";

    private static void Others(IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        var path = context.Request.Path.Value ?? "";
        if (path.StartsWith("/qd/admin", StringComparison.Ordinal) || path.StartsWith("/api/qd/other", StringComparison.Ordinal))
        {
            context.Response.ContentType = "text/plain";
            await context.Response.WriteAsync("reached:" + path);
            return;
        }
        await next();
    });

    private string Health() => H.Host.Services.GetRequiredService<IQdServiceHealth>().GetAll().Single(e => e.Id == "site").State;

    private async Task Isolated()
    {
        await Start(spy: true, afterRouting: Others);
        var alpha = await A.Site($$"""{ "name": "Alpha", "pathPrefix": "", "hosts": ["{{AlphaHost}}"] }""");
        var beta = await A.Site($$"""{ "name": "Beta", "pathPrefix": "", "hosts": ["{{BetaHost}}"] }""");
        await A.Publish(Id(alpha), [Id(alpha, "homePageId")]);
        await A.Publish(Id(beta), [Id(beta, "homePageId")]);
        Assert.Equal(200, (await A.Put($"/sites/{Id(alpha)}", """{ "isolateHost": true }""")).Status);
        Assert.Equal(404, (await A.Fetch("/qd/admin", AlphaHost)).Status);
    }

    private static void Down(SiteStoreSpy spy) => spy.Before["RoutingTableAsync"] = _ => throw new InvalidOperationException("database is down");

    [Fact]
    public async Task A_store_that_is_down_keeps_the_last_good_table_reads_it_again_at_most_every_few_seconds_and_shows_the_site_entry_failing()
    {
        await Isolated();
        H.Time.Advance(TimeSpan.FromSeconds(6));
        Down(H.Spy!);
        H.Spy!.Calls.Clear();
        // the host known to be isolated stays isolated; every other request is served as before; nothing throws
        Assert.Equal(404, (await A.Fetch("/qd/admin", AlphaHost)).Status);
        Assert.Equal("reached:/qd/admin", (await A.Fetch("/qd/admin", BetaHost)).Text);
        Assert.Equal("reached:/api/qd/other/ping", (await A.Fetch("/api/qd/other/ping")).Text);
        for (var i = 0; i < 5; i++) await A.Fetch("/api/qd/other/ping");
        Assert.Equal(1, H.Spy.CallsOf("RoutingTableAsync"));
        Assert.Equal(QdServiceStates.Failing, Health());
        // the store is back: the table is read again after the window
        H.Spy.Before.Clear();
        H.Time.Advance(TimeSpan.FromSeconds(6));
        Assert.Equal(404, (await A.Fetch("/qd/admin", AlphaHost)).Status);
        Assert.Equal("reached:/qd/admin", (await A.Fetch("/qd/admin", BetaHost)).Text);
        Assert.Equal(QdServiceStates.Ok, Health());
    }

    [Fact]
    public async Task Without_any_table_ever_read_a_failing_store_passes_every_request_and_the_site_entry_is_failing()
    {
        await Start(spy: true, afterRouting: Others, spySetup: Down);
        Assert.Equal("reached:/qd/admin", (await A.Fetch("/qd/admin", AlphaHost)).Text);
        Assert.Equal("reached:/api/qd/other/ping", (await A.Fetch("/api/qd/other/ping")).Text);
        Assert.Equal(QdServiceStates.Failing, Health());
    }

    [Fact]
    public async Task One_request_at_a_time_reads_the_table_whatever_the_number_waiting()
    {
        await Isolated();
        H.Time.Advance(TimeSpan.FromSeconds(6));
        H.Spy!.Calls.Clear();
        H.Spy.Before["RoutingTableAsync"] = async _ => await Task.Delay(400);
        var answers = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => A.Fetch("/qd/admin", AlphaHost)));
        Assert.All(answers, a => Assert.Equal(404, a.Status));
        Assert.Equal(1, H.Spy.CallsOf("RoutingTableAsync"));
    }
}

public sealed class SiteGateStoreDownMemoryTests() : SiteGateStoreDownTests(SiteStoreKind.Memory);

public sealed class SiteGateStoreDownSqliteTests() : SiteGateStoreDownTests(SiteStoreKind.Sqlite);
