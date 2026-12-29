using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Messaging.Fcm;
using Qodalis.Server.Plugin.Messaging.Smtp;
using static Qodalis.Server.Tests.MessagingTestHost;

namespace Qodalis.Server.Tests;

/// <summary>The decisions of the messaging spec's review (18-29): claiming, splitting, masking, settings, unsubscribe, bounces.</summary>
public abstract class MessagingDecisionsTests(bool sqlite)
{
    private Task<MessagingTestHost> StartAsync(Action<MessagingOptions>? o = null) => MessagingTestHost.StartAsync(sqlite, o);

    [Fact]
    public async Task AWorker_ClaimsOnlyWhatIsStillQueuedAndDue_AndDeliversTheRowItClaimed()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync(new { sendAt = h.Time.GetUtcNow().AddHours(1) });
        Assert.False(await h.Store.ClaimAsync(id, h.Time.GetUtcNow())); // not due
        Assert.True(await h.Store.ClaimAsync(id, h.Time.GetUtcNow().AddHours(2)));
        Assert.False(await h.Store.ClaimAsync(id, h.Time.GetUtcNow().AddHours(2))); // already claimed: only one worker wins
        var (retry, _) = await h.SendEmailAsync(to: "r@example.com");
        h.Primary.Outcomes.Enqueue(new ProviderException("busy", false, "http_503"));
        await h.Tick();
        Assert.False(await h.Store.ClaimAsync(retry, h.Time.GetUtcNow())); // waiting for its retry
        Assert.True(await h.Store.ClaimAsync(retry, h.Time.GetUtcNow(), onlyDue: false));
    }

    [Fact]
    public async Task StuckMessages_AreRequeuedEveryMinute_After10Minutes_NotOnlyAtStartup()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync();
        Assert.True(await h.Store.ClaimAsync(id, h.Time.GetUtcNow()));
        await h.Tick(); // nothing due; the first pass of the minute finds it too fresh
        Assert.Equal("sending", Str(await h.MessageAsync(id), "status"));
        h.Time.Advance(TimeSpan.FromMinutes(9));
        await h.Tick();
        Assert.Equal("sending", Str(await h.MessageAsync(id), "status"));
        h.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, await h.Tick());
        Assert.Equal("sent", Str(await h.MessageAsync(id), "status"));
    }

    [Fact]
    public async Task PushAndChat_WithSeveralRecipients_AreSplit_EmailIsNot()
    {
        await using var h = await StartAsync();
        var (status, sent) = await h.PostAsync($"{Admin}/send", new { channel = "push", to = new[] { "tok-1", "tok-2", "tok-3" }, subject = "Hi", text = "x", idempotencyKey = "k1" });
        Assert.Equal(HttpStatusCode.Accepted, status);
        var ids = sent.GetProperty("ids").EnumerateArray().Select(i => i.GetString()!).ToList();
        Assert.Equal(3, ids.Count);
        Assert.Equal(Str(sent, "id"), ids[0]);
        await h.Tick();
        Assert.Equal(["tok-1", "tok-2", "tok-3"], h.Primary.Sent.Select(m => m.To.Single()).Order().ToList());
        // a dead token fails only its own message
        h.Primary.Outcomes.Enqueue(new ProviderException("unregistered", true, "UNREGISTERED", null, ["dead"]));
        var (_, again) = await h.PostAsync($"{Admin}/send", new { channel = "chat", to = new[] { "dead", "live" }, text = "x" });
        await h.Tick();
        var states = new List<string>();
        foreach (var id in again.GetProperty("ids").EnumerateArray()) states.Add(Str(await h.MessageAsync(id.GetString()!), "status"));
        Assert.Equal(["failed", "sent"], states.Order().ToList());

        var email = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "a@example.com", "b@example.com" }, subject = "s", text = "x" });
        Assert.Single(email.Body.GetProperty("ids").EnumerateArray());
    }

    [Fact]
    public async Task ReorderingProviders_DoesNotMoveAMessageInFlight_BecauseItNamesItsProviderById()
    {
        await using var h = await StartAsync();
        for (var i = 0; i < 6; i++) h.Primary.Outcomes.Enqueue(new ProviderException("down", false, "network"));
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        for (var i = 0; i < 5; i++)
        {
            h.Time.Advance(TimeSpan.FromHours(3));
            await h.Tick();
        }
        // it failed over to the second provider; now the order is swapped: it must stay with the second one
        var moved = await h.MessageAsync(id);
        Assert.Equal("secondary", Str(moved, "provider"));
        h.Messaging.AddProvider(h.Secondary, 1); // secondary now first
        await h.Tick();
        Assert.Equal("secondary", Str(await h.MessageAsync(id), "provider"));
        Assert.Equal("sent", Str(await h.MessageAsync(id), "status"));
    }

    [Fact]
    public async Task AMessageWhoseProviderIsGone_RestartsTheChainFromItsStart()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync();
        var m = await h.Store.GetMessageAsync(id) ?? throw new InvalidOperationException();
        m.Provider = "removed-provider";
        m.ProviderAttempts = 3;
        await h.Store.UpdateMessageAsync(m, null);
        await h.Tick();
        var after = await h.MessageAsync(id);
        Assert.Equal("sent", Str(after, "status"));
        Assert.Equal("primary", Str(after, "provider"));
    }

    [Fact]
    public async Task ASplitSend_NamesItsMessagesKeyAndKeyHashN_AndARepeatReturnsEveryId()
    {
        await using var h = await StartAsync();
        var body = new { channel = "push", to = new[] { "t1", "t2", "t3" }, subject = "s", text = "x", idempotencyKey = "order-77" };
        var (_, first) = await h.PostAsync($"{Admin}/send", body);
        var (_, again) = await h.PostAsync($"{Admin}/send", body);
        Assert.Equal(first.GetProperty("ids").GetRawText(), again.GetProperty("ids").GetRawText());
        Assert.Equal(3, again.GetProperty("ids").GetArrayLength());
        Assert.Equal("order-77#2", Str(await h.MessageAsync(first.GetProperty("ids")[1].GetString()!, $"a;{All}"), "idempotencyKey"));
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "a@example.com" }, subject = "s", text = "x", idempotencyKey = new string('k', 191) })).Status);
        Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "a@example.com" }, subject = "s", text = "x", idempotencyKey = new string('k', 190) })).Status);
    }

    [Fact]
    public async Task TheProviderList_HasOnlyItems_AndFlagsAnUnverifiedCertificate()
    {
        await using var h = await StartAsync();
        var (_, list) = await h.GetAsync($"{Admin}/providers", $"a;{All}");
        Assert.Equal(["items", "total"], list.EnumerateObject().Select(p => p.Name).ToList());
        Assert.All(list.GetProperty("items").EnumerateArray(), p => Assert.False(p.TryGetProperty("certificateVerified", out _)));
    }

    [Fact]
    public async Task ASmtpProviderWithoutCertificateChecks_IsFlagged()
    {
        await using var h = await MessagingTestHost.StartAsync(sqlite, null, c => c.AddMessagingSmtp());
        var (status, created) = await h.PostAsync($"{Admin}/providers", new { id = "relay", type = "smtp", settings = new { host = "localhost", port = 2525, security = "none", from = "a@example.com", rejectUnauthorized = false } }, $"a;{All}");
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.False(created.GetProperty("certificateVerified").GetBoolean());
        var (_, list) = await h.GetAsync($"{Admin}/providers", $"a;{All}");
        Assert.False(list.GetProperty("items").EnumerateArray().Single(p => Str(p, "id") == "relay").GetProperty("certificateVerified").GetBoolean());
    }

    [Theory]
    [InlineData("http://127.0.0.1:9/x", false)]
    [InlineData("http://169.254.169.254/latest", false)]
    [InlineData("http://[::1]/x", false)]
    [InlineData("http://internal.example/x", false)]
    [InlineData("http://127.0.0.1:9/x", true)]
    public async Task TheWebhook_RefusesPrivateTargets_UnlessAllowed(string url, bool allow)
    {
        var handler = new RecordingHandler((r, _) => RecordingHandler.Json(HttpStatusCode.OK, "{}"));
        await using var h = await StartAsync(o =>
        {
            o.HttpHandler = () => handler;
            o.AllowPrivateWebhookHosts = allow;
            o.HostResolver = (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse("10.0.0.5") });
        });
        await h.PostAsync($"{Admin}/providers", new { id = "hook", type = "webhook", channels = new[] { "chat" }, priority = 1, enabled = true, settings = new { url } }, $"a;{All}");
        var (_, sent) = await h.PostAsync($"{Admin}/send", new { channel = "chat", to = new[] { "room" }, text = "x" });
        await h.Tick();
        var message = await h.MessageAsync(Str(sent, "id"), $"a;{All}");
        if (allow)
        {
            Assert.Equal("sent", Str(message, "status"));
            return;
        }
        // temporary, like an authentication error: the message waits for a retry (the host may be fixed or the setting changed)
        Assert.Equal("queued", Str(message, "status"));
        Assert.Contains("not allowed", Str(message, "error"));
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task TheDefaultWebhookClient_RefusesALoopbackTargetAtConnectTime()
    {
        await using var h = await StartAsync();
        await h.PostAsync($"{Admin}/providers", new { id = "hook", type = "webhook", channels = new[] { "chat" }, priority = 1, enabled = true, settings = new { url = "http://127.0.0.1:9/x" } }, $"a;{All}");
        var (_, sent) = await h.PostAsync($"{Admin}/send", new { channel = "chat", to = new[] { "room" }, text = "x" });
        await h.Tick();
        Assert.Equal("queued", Str(await h.MessageAsync(Str(sent, "id"), $"a;{All}"), "status")); // temporary: waits for a retry
    }

    [Fact]
    public async Task ErrorsAndEventDetails_AreHidden_FromCallersWithoutManage()
    {
        await using var h = await StartAsync();
        h.Primary.Outcomes.Enqueue(new ProviderException("quota exceeded for key re_123", true, "http_422"));
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        var reader = await h.MessageAsync(id, "r;messaging:read");
        Assert.Equal(JsonValueKind.Null, reader.GetProperty("error").ValueKind);
        Assert.All(reader.GetProperty("events").EnumerateArray(), e => Assert.Equal(JsonValueKind.Null, e.GetProperty("detail").ValueKind));
        var list = (await h.GetAsync($"{Admin}/messages", "r;messaging:read")).Body.GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, list.GetProperty("error").ValueKind);
        Assert.Contains("quota exceeded", Str(await h.MessageAsync(id, "m;messaging:read,messaging:manage"), "error"));
    }

    [Fact]
    public async Task ProviderSettings_FromTheApi_NeverReadFiles_AndErrorsNameOnlyTheField()
    {
        await using var h = await MessagingTestHost.StartAsync(sqlite, null, c => c.AddMessagingFcm());
        var path = Path.GetTempFileName();
        await File.WriteAllTextAsync(path, "{\"project_id\":\"p\"}");
        try
        {
            var (status, error) = await h.PostAsync($"{Admin}/providers", new { id = "push", type = "fcm", settings = new { serviceAccount = path } }, $"a;{All}");
            Assert.Equal(HttpStatusCode.BadRequest, status);
            Assert.Equal("invalid settings: serviceAccount", Str(error, "error"));
            Assert.DoesNotContain("project_id", error.GetRawText());
            var (_, broken) = await h.PostAsync($"{Admin}/providers", new { id = "push2", type = "fcm", settings = new { serviceAccount = "{\"project_id\":\"p\",\"secret\":\"leak-me\"}" } }, $"a;{All}");
            Assert.Equal("invalid settings: serviceAccount", Str(broken, "error"));
            Assert.DoesNotContain("leak-me", broken.GetRawText());
        }
        finally
        {
            File.Delete(path);
        }
        Assert.Throws<ArgumentException>(() => new FcmProviderType().Create("f", new System.Text.Json.Nodes.JsonObject { ["serviceAccount"] = path }, null!));
    }

    [Fact]
    public async Task IdsAndKeys_AreValidated()
    {
        await using var h = await StartAsync();
        foreach (var bad in new[] { "has space", "slash/inside", new string('x', 65) })
            Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync($"{Admin}/providers", new { id = bad, type = "capture" }, $"a;{All}")).Status);
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync($"{Admin}/providers", new { id = "Mixed.Case_ok-1", type = "capture" }, $"a;{All}")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PutAsync($"{Admin}/templates/{Uri.EscapeDataString("bad key")}/email/en", new { subject = "s", text = "x" }, $"a;{All}")).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.PutAsync($"{Admin}/templates/order.paid:v2-x/email/en", new { subject = "s", text = "x" }, $"a;{All}")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PutAsync($"{Admin}/templates/k/email/{new string('l', 36)}", new { subject = "s", text = "x" }, $"a;{All}")).Status);
    }

    [Fact]
    public async Task AMalformedUnsubscribeToken_Is400_NeverAnError()
    {
        await using var h = await StartAsync();
        foreach (var token in new[] { "", "x", "a.b", "!!!.???", "YQ.bad", string.Concat(Enumerable.Repeat("A.", 5)) })
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await h.SendAsync(HttpMethod.Get, $"{Public}/unsubscribe?t={Uri.EscapeDataString(token)}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await h.SendAsync(HttpMethod.Post, $"{Public}/unsubscribe?t={Uri.EscapeDataString(token)}")).StatusCode);
        }
    }

    [Fact]
    public async Task ABounceOnAMultiRecipientEmail_IsRecordedOnly_ASingleRecipientOneSuppresses()
    {
        await using var h = await StartAsync();
        h.Primary.Webhook = request => [.. JsonDocument.Parse(request.Body).RootElement.EnumerateArray().Select(e => new ProviderWebhookEvent(Str(e, "id"), Str(e, "status"), "mailbox full", e.TryGetProperty("address", out var a) ? a.GetString() : null, true))];
        var (_, multi) = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "a@example.com", "b@example.com" }, subject = "s", text = "x" });
        var single = await h.SendEmailAsync(to: "c@example.com");
        await h.Tick();
        var body = JsonSerializer.Serialize(new object[] { new { id = "primary-1", status = "bounced", address = "a@example.com" }, new { id = "primary-2", status = "bounced", address = "c@example.com" } });
        await h.SendAsync(HttpMethod.Post, $"{Public}/webhooks/primary", body);
        Assert.Equal("sent", Str(await h.MessageAsync(Str(multi, "id")), "status"));
        Assert.Equal("bounced", Str(await h.MessageAsync(single.Id), "status"));
        var suppressed = (await h.GetAsync($"{Admin}/suppressions", $"a;{All}")).Body.GetProperty("items").EnumerateArray().Select(s => Str(s, "address")).ToList();
        Assert.Equal(["c@example.com"], suppressed);
        Assert.Contains("one of 2 recipients", string.Join("|", (await h.MessageAsync(Str(multi, "id"))).GetProperty("events").EnumerateArray().Select(e => e.GetProperty("detail").GetString())));
    }

    [Fact]
    public async Task TheCleanup_AlsoPrunesTheCaptureInbox()
    {
        await using var h = await StartAsync(o => o.RetentionDays = 30);
        await h.PostAsync($"{Admin}/providers", new { id = "cap", type = "capture", channels = new[] { "sms" }, priority = 1, enabled = true }, $"a;{All}");
        await h.PostAsync($"{Admin}/send", new { channel = "sms", to = new[] { "+40700000000" }, text = "old" });
        await h.Tick();
        h.Time.Advance(TimeSpan.FromDays(31));
        await h.PostAsync($"{Admin}/send", new { channel = "sms", to = new[] { "+40700000001" }, text = "new" });
        await h.Tick();
        await h.Messaging.CleanupAsync();
        var inbox = (await h.GetAsync($"{Admin}/capture", $"a;{All}")).Body.GetProperty("items").EnumerateArray().Select(c => Str(c, "text")).ToList();
        Assert.Equal(["new"], inbox);
    }

    [Fact]
    public void TheSecretMask_ShowsATailOnlyForLongSecrets()
    {
        Assert.Equal("••••", MessagingIds.MaskSecret("short-secret"[..11]));
        Assert.Equal("••••cret", MessagingIds.MaskSecret("a-longer-secret"));
        Assert.Equal("••••", MessagingIds.MaskSecret("abcd"));
        Assert.Equal("", MessagingIds.MaskSecret(""));
    }

    [Fact]
    public void TheSmtpSettings_HaveRejectUnauthorized_DefaultTrue()
    {
        var type = new SmtpProviderType();
        var setting = type.Settings.Single(s => s.Key == "rejectUnauthorized");
        Assert.Equal(true, setting.Default);
        Assert.Contains(type.Settings, s => s.Key == "host" && s.Endpoint);
    }
}

public sealed class MessagingDecisionsInMemoryTests() : MessagingDecisionsTests(false);

public sealed class MessagingDecisionsSqliteTests() : MessagingDecisionsTests(true);
