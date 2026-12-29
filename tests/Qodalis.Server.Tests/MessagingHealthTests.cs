using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Health;
using Qodalis.Server.Plugin.Messaging;

namespace Qodalis.Server.Tests;

/// <summary>A provider that reaches something outside the process is in the health list from the start, <c>unknown</c> until its first send (contract 37).</summary>
public sealed class MessagingHealthTests
{
    private static QdServiceStatus? Entry(MessagingTestHost h, string provider) =>
        h.Host.Services.GetRequiredService<IQdServiceHealth>().GetAll().FirstOrDefault(s => s.Id == $"messaging:{provider}");

    [Fact]
    public async Task EachProviderIsListedAtStartAsUnknown_AndOkAfterItsFirstAcceptedSend()
    {
        await using var h = await MessagingTestHost.StartAsync();
        var entry = Entry(h, "primary")!;
        Assert.Equal("Messaging: primary", entry.Name);
        Assert.Equal("fake provider", entry.Description);
        Assert.Equal("unknown", entry.State);
        Assert.Equal("unknown", Entry(h, "secondary")!.State);
        await h.SendEmailAsync();
        await h.Tick();
        Assert.Equal("ok", Entry(h, "primary")!.State);
        Assert.Equal("unknown", Entry(h, "secondary")!.State);
    }

    [Fact]
    public async Task ATemporaryFailureFailsTheEntry_TheNextAcceptedSendRestoresIt_APermanentOneLeavesItAlone()
    {
        await using var h = await MessagingTestHost.StartAsync();
        h.Primary.Outcomes.Enqueue(new ProviderException("timeout", false, "network"));
        h.Primary.Outcomes.Enqueue(null);
        h.Primary.Outcomes.Enqueue(new ProviderException("mailbox does not exist", true, "rejected"));
        await h.SendEmailAsync();
        await h.Tick();
        var failing = Entry(h, "primary")!;
        Assert.Equal("failing", failing.State);
        Assert.Equal("timeout", failing.LastError);
        h.Time.Advance(TimeSpan.FromSeconds(31));
        await h.Tick();
        Assert.Equal("ok", Entry(h, "primary")!.State);
        await h.SendEmailAsync();
        await h.Tick();
        Assert.Equal("ok", Entry(h, "primary")!.State);
    }

    [Fact]
    public async Task ADeadlineIsATemporaryFailure()
    {
        await using var h = await MessagingTestHost.StartAsync(options: o => o.SendDeadlineSeconds = 1);
        h.Primary.Outcomes.Enqueue(new ProviderException("the send took longer than 1 s", false, "deadline"));
        await h.SendEmailAsync();
        await h.Tick();
        Assert.Equal("failing", Entry(h, "primary")!.State);
    }

    [Fact]
    public async Task TheDevProvidersConsoleAndCaptureAreNotListed_AndTheAttentionListStaysEmptyWhileUnknownOrOk()
    {
        await using var h = await MessagingTestHost.StartAsync(options: o => o.DevProvider = "capture");
        Assert.Null(Entry(h, "capture"));
        var attention = await h.Host.Services.GetRequiredService<Qodalis.Server.Health.QdAttentionService>().GetAsync();
        Assert.DoesNotContain(attention.Items, i => i.Id.StartsWith("service:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AProviderAddedThroughTheApiIsListed_AndLeavesTheListWhenDeleted()
    {
        await using var h = await MessagingTestHost.StartAsync();
        var admin = "root;" + MessagingTestHost.All;
        var created = await h.PostAsync($"{MessagingTestHost.Admin}/providers", new { id = "hook", type = "webhook", channels = new[] { "chat" }, priority = 1, enabled = true, settings = new { url = "https://example.com/hook" } }, admin);
        Assert.True((int)created.Status is 200 or 201, created.Body.ToString());
        Assert.Equal("webhook provider", Entry(h, "hook")!.Description);
        Assert.Equal("unknown", Entry(h, "hook")!.State);
        var deleted = await h.SendAsync(HttpMethod.Delete, $"{MessagingTestHost.Admin}/providers/hook", user: admin);
        Assert.True((int)deleted.StatusCode is 200 or 204);
        Assert.Null(Entry(h, "hook"));
    }

    [Fact]
    public async Task TheEntriesLeaveTheListWhenTheHostStops()
    {
        var h = await MessagingTestHost.StartAsync();
        var health = h.Host.Services.GetRequiredService<IQdServiceHealth>();
        Assert.Contains(health.GetAll(), s => s.Id == "messaging:primary");
        await h.Host.StopAsync();
        Assert.DoesNotContain(health.GetAll(), s => s.Id.StartsWith("messaging:", StringComparison.Ordinal));
        await h.DisposeAsync();
    }
}
