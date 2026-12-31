using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Server.Plugin.Site;
using static Qodalis.Server.Tests.SiteApi;

namespace Qodalis.Server.Tests;

/// <summary>The public media route takes the request's cancellation token into the lookup of the file: a visitor who went away does not keep the request waiting for the store.</summary>
public abstract class SiteMediaCancelTests(SiteStoreKind kind) : SiteTestBase(kind)
{
    [Fact]
    public async Task A_request_that_is_cancelled_while_the_media_is_looked_up_stops_waiting()
    {
        await Start(spy: true);
        var site = await A.Site();
        var upload = await A.Upload(Id(site), SiteTestHost.Png, "pic.png", new() { ["alt"] = "x" });
        Assert.True(upload.Status == 201, upload.Text);
        var id = upload.Id;
        H.Spy!.Before["GetMediaAsync"] = async _ => await Task.Delay(TimeSpan.FromSeconds(20));
        var controller = new SitePublicController(H.Service) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.Media(id, "pic.png", cts.Token));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }
}

public sealed class SiteMediaCancelMemoryTests() : SiteMediaCancelTests(SiteStoreKind.Memory);

public sealed class SiteMediaCancelSqliteTests() : SiteMediaCancelTests(SiteStoreKind.Sqlite);
