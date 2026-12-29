using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Messaging.Resend;
using Qodalis.Server.Plugin.Messaging.Smtp;
using static Qodalis.Server.Tests.MessagingTestHost;

namespace Qodalis.Server.Tests;

/// <summary>A provider whose send waits for a gate (and counts how many sends run at once).</summary>
public sealed class SlowProvider(string id) : IQdMessageProvider
{
    private int _running;
    public int MaxRunning { get; private set; }
    public int Calls;
    public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Hang { get; set; }

    public string Id => id;
    public string Type => "slow";
    public IReadOnlyList<string> Channels { get; } = [MessageChannels.Email];

    public async Task<ProviderSendResult> SendAsync(OutboundMessage message, CancellationToken ct = default)
    {
        var now = Interlocked.Increment(ref _running);
        lock (this) MaxRunning = Math.Max(MaxRunning, now);
        Interlocked.Increment(ref Calls);
        try
        {
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            else await Gate.Task.WaitAsync(ct);
            return new ProviderSendResult($"{id}-{message.Id}");
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }
}

/// <summary>The second review's decisions (30-41): leases, deadlines, secrets, idempotency races, parallel delivery, shapes.</summary>
public abstract class MessagingReviewTests(bool sqlite)
{
    private Task<MessagingTestHost> StartAsync(Action<MessagingOptions>? o = null, Action<Qodalis.Server.Extensions.QdBuilder>? qd = null) => MessagingTestHost.StartAsync(sqlite, o, qd);

    [Fact]
    public async Task ALostLease_DiscardsTheLateWrite_AndOnlyTheHolderWrites()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync();
        var now = h.Time.GetUtcNow();
        Assert.True(await h.Store.ClaimAsync(id, now, true, "token-a", now.AddMinutes(5)));
        h.Time.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(1, await h.Store.RequeueStuckAsync(h.Time.GetUtcNow().AddMinutes(-10), h.Time.GetUtcNow())); // the lease ended: queued again
        Assert.True(await h.Store.ClaimAsync(id, h.Time.GetUtcNow(), true, "token-b", h.Time.GetUtcNow().AddMinutes(5)));
        var m = await h.Store.GetMessageAsync(id) ?? throw new InvalidOperationException();
        m.Status = "sent";
        Assert.False(await h.Store.UpdateMessageAsync(m, null, new WriteGuard("token-a"))); // the first worker's late result
        Assert.True(await h.Store.UpdateMessageAsync(m, null, new WriteGuard("token-b")));
        Assert.Equal("sent", (await h.Store.GetMessageAsync(id))!.Status);
        Assert.Null((await h.Store.GetMessageAsync(id))!.ClaimToken);
    }

    [Fact]
    public async Task ALeasedMessage_IsNotRequeuedBeforeItsLeaseEnds()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync();
        var now = h.Time.GetUtcNow();
        Assert.True(await h.Store.ClaimAsync(id, now, true, "t", now.AddMinutes(5)));
        h.Time.Advance(TimeSpan.FromMinutes(20)); // well past the old 10 minute rule, but not past the lease? it is: the lease is 5 minutes
        Assert.Equal(1, await h.Store.RequeueStuckAsync(h.Time.GetUtcNow().AddMinutes(-10), h.Time.GetUtcNow()));
        Assert.True(await h.Store.ClaimAsync(id, h.Time.GetUtcNow(), true, "t2", h.Time.GetUtcNow().AddMinutes(5)));
        h.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(0, await h.Store.RequeueStuckAsync(h.Time.GetUtcNow().AddMinutes(-10), h.Time.GetUtcNow()));
    }

    [Fact]
    public async Task ASendPastItsDeadline_IsATemporaryError_AndTheMessageIsRetried()
    {
        await using var h = await StartAsync(o => o.SendDeadlineSeconds = 1);
        var slow = new SlowProvider("slow") { Hang = true };
        h.Messaging.AddProvider(slow, 1);
        var (id, _) = await h.SendEmailAsync(new { provider = "slow" });
        await h.Tick();
        var m = await h.MessageAsync(id, $"a;{All}");
        Assert.Equal("queued", Str(m, "status"));
        Assert.Contains("longer than", Str(m, "error"));
    }

    [Fact]
    public async Task DeliveryRunsInParallel_UpToTheConcurrency()
    {
        await using var h = await StartAsync(o => o.Concurrency = 3);
        var slow = new SlowProvider("slow");
        h.Messaging.AddProvider(slow, 1);
        var ids = new List<string>();
        for (var i = 0; i < 6; i++) ids.Add((await h.SendEmailAsync(new { provider = "slow" }, to: $"u{i}@example.com")).Id);
        var tick = h.Tick();
        for (var i = 0; i < 100 && Volatile.Read(ref slow.Calls) < 3; i++) await Task.Delay(20);
        await Task.Delay(100);
        Assert.Equal(3, Volatile.Read(ref slow.Calls)); // three at a time, the rest wait
        slow.Gate.SetResult();
        await tick;
        Assert.Equal(3, slow.MaxRunning);
        foreach (var id in ids) Assert.Equal("sent", Str(await h.MessageAsync(id), "status"));
    }

    [Fact]
    public async Task AFastMessage_IsDeliveredWhileASlowOneIsInFlight()
    {
        await using var h = await StartAsync(o => o.Concurrency = 2);
        var slow = new SlowProvider("slow");
        h.Messaging.AddProvider(slow, 1);
        var (slowId, _) = await h.SendEmailAsync(new { provider = "slow" });
        var tick = h.Tick();
        for (var i = 0; i < 100 && Volatile.Read(ref slow.Calls) == 0; i++) await Task.Delay(20);
        Assert.Equal(1, Volatile.Read(ref slow.Calls));
        // arrives now, with the slow send still running
        var (fastId, _) = await h.SendEmailAsync(new { provider = h.Primary.Id }, to: "fast@example.com");
        var sent = false;
        for (var i = 0; i < 100 && !sent; i++)
        {
            await Task.Delay(50);
            sent = Str(await h.MessageAsync(fastId), "status") == "sent";
        }
        Assert.True(sent, "the fast message waited for the slow send");
        Assert.False(tick.IsCompleted);
        slow.Gate.SetResult();
        await tick;
        Assert.Equal("sent", Str(await h.MessageAsync(slowId), "status"));
    }

    [Fact]
    public async Task CancelAndRetry_ReturnTheDetailShape_WithEventsAndRendered()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync(new { sendAt = h.Time.GetUtcNow().AddHours(1) });
        var (_, cancelled) = await h.PostAsync($"{Admin}/messages/{id}/cancel", null, $"a;{All}");
        Assert.Equal("cancelled", Str(cancelled, "status"));
        Assert.Contains(cancelled.GetProperty("events").EnumerateArray(), e => Str(e, "status") == "cancelled");
        Assert.True(cancelled.TryGetProperty("rendered", out _));
        h.Primary.Outcomes.Enqueue(new ProviderException("x", true, "x"));
        var (id2, _) = await h.SendEmailAsync(to: "r@example.com");
        await h.Tick();
        var (_, retried) = await h.PostAsync($"{Admin}/messages/{id2}/retry", null, $"a;{All}");
        Assert.Equal("queued", Str(retried, "status"));
        Assert.True(retried.GetProperty("events").GetArrayLength() >= 3);
        Assert.True(retried.TryGetProperty("rendered", out _));
    }

    [Fact]
    public async Task TwoProcessesOnOneDatabase_SeeTheSameProviders_WithinAMinute()
    {
        if (!sqlite) return; // two processes share a database only with a real one
        await using var a = await StartAsync();
        await using var b = await MessagingTestHost.StartAsync(true, sharedDb: a.DbPath);
        Assert.Equal(HttpStatusCode.Created, (await a.PostAsync($"{Admin}/providers", new { id = "shared-cap", type = "capture", channels = new[] { "sms" }, priority = 3, enabled = true }, $"a;{All}")).Status);
        Assert.DoesNotContain(b.Messaging.ProviderIds, id => id == "shared-cap"); // b has not looked yet
        b.Time.Advance(TimeSpan.FromMinutes(2));
        await b.Tick();
        Assert.Contains("shared-cap", b.Messaging.ProviderIds);
        // a change and a removal in a reach b as well
        await a.PutAsync($"{Admin}/providers/shared-cap", new { priority = 4 }, $"a;{All}");
        b.Time.Advance(TimeSpan.FromMinutes(2));
        await b.Tick();
        var (_, listed) = await b.GetAsync($"{Admin}/providers", $"a;{All}");
        Assert.Equal(4, listed.GetProperty("items").EnumerateArray().Single(p => Str(p, "id") == "shared-cap").GetProperty("priority").GetInt32());
        await a.SendAsync(HttpMethod.Delete, $"{Admin}/providers/shared-cap", configure: r => r.Headers.Add("X-Test-User", $"a;{All}"));
        b.Time.Advance(TimeSpan.FromMinutes(2));
        await b.Tick();
        Assert.DoesNotContain("shared-cap", b.Messaging.ProviderIds);
    }

    [Fact]
    public async Task ASendForcedToAnUnknownProvider_ReloadsTheStoredProvidersOnce_BeforeFailing()
    {
        if (!sqlite) return; // two processes share a database only with a real one
        await using var a = await StartAsync();
        await using var b = await MessagingTestHost.StartAsync(true, sharedDb: a.DbPath);
        await b.Tick(); // b has just read the providers: its next scheduled reload is a minute away
        Assert.Equal(HttpStatusCode.Created, (await a.PostAsync($"{Admin}/providers", new { id = "late-cap", type = "capture", channels = new[] { "sms" }, priority = 3, enabled = true }, $"a;{All}")).Status);
        Assert.DoesNotContain("late-cap", b.Messaging.ProviderIds);

        var (status, sent) = await b.PostAsync($"{Admin}/send", new { channel = "sms", to = new[] { "+40700000001" }, text = "hi", provider = "late-cap" }, $"a;{All}");
        Assert.Equal(HttpStatusCode.Accepted, status);
        await b.Tick();
        var (_, message) = await b.GetAsync($"{Admin}/messages/{Str(sent, "id")}", $"a;{All}");
        Assert.Equal("delivered", Str(message, "status")); // delivered at once, without waiting the minute
        Assert.Contains("late-cap", b.Messaging.ProviderIds);

        // still unknown after the reload: a permanent failure as before
        var (_, nope) = await b.PostAsync($"{Admin}/send", new { channel = "sms", to = new[] { "+40700000002" }, text = "hi", provider = "never-there" }, $"a;{All}");
        await b.Tick();
        var (_, failed) = await b.GetAsync($"{Admin}/messages/{Str(nope, "id")}", $"a;{All}");
        Assert.Equal("failed", Str(failed, "status"));
        Assert.Contains("never-there", Str(failed, "error"));
    }

    [Fact]
    public async Task ReloadsRunOneAtATime_AndNeverUndoAProviderCreatedOrDeletedHere()
    {
        await using var h = await StartAsync();
        // forced reloads in parallel are serialized (and share each other's result) without a failure
        await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => h.Messaging.ReloadProvidersIfDueAsync(CancellationToken.None, force: true)));
        for (var i = 0; i < 20; i++)
        {
            var id = $"race-{i}";
            // a reload that reads the store while this process creates a provider must not drop it
            var reloads = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => h.Messaging.ReloadProvidersIfDueAsync(CancellationToken.None, force: true)));
            var created = await h.PostAsync($"{Admin}/providers", new { id, type = "capture", channels = new[] { "sms" }, priority = 5, enabled = true }, $"a;{All}");
            await reloads;
            Assert.Equal(HttpStatusCode.Created, created.Status);
            Assert.Contains(id, h.Messaging.ProviderIds);
            // nor bring back one deleted here
            var reloadsAgain = Task.WhenAll(Enumerable.Range(0, 4).Select(_ => h.Messaging.ReloadProvidersIfDueAsync(CancellationToken.None, force: true)));
            var deleted = await h.SendAsync(HttpMethod.Delete, $"{Admin}/providers/{id}", configure: r => r.Headers.Add("X-Test-User", $"a;{All}"));
            await reloadsAgain;
            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.DoesNotContain(id, h.Messaging.ProviderIds);
        }
    }

    [Fact]
    public async Task AnUnreadableSecret_ListsWithAnError_NeverFails_AndAnEncryptedValueIsRefused()
    {
        await using var h = await StartAsync();
        await h.Store.SaveProviderAsync(new ProviderRecord
        {
            Id = "hook", Type = "webhook", Channels = ["chat"], Priority = 5, Enabled = true,
            Settings = new System.Text.Json.Nodes.JsonObject { ["url"] = "https://hooks.example.com/x", ["secret"] = "enc1:AAAA.BBBB.CCCC" },
        });
        await h.Messaging.StartAsync();
        var (status, list) = await h.GetAsync($"{Admin}/providers", $"a;{All}");
        Assert.Equal(HttpStatusCode.OK, status);
        var hook = list.GetProperty("items").EnumerateArray().Single(p => Str(p, "id") == "hook");
        Assert.Equal("secret cannot be decrypted; enter it again", Str(hook, "error"));
        // entering it again repairs it; a value that looks encrypted is refused
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PutAsync($"{Admin}/providers/hook", new { settings = new { secret = "enc1:AAAA.BBBB.CCCC" } }, $"a;{All}")).Status);
        var fixedUp = await h.PutAsync($"{Admin}/providers/hook", new { settings = new { secret = "brand-new-secret" } }, $"a;{All}");
        Assert.Equal(HttpStatusCode.OK, fixedUp.Status);
        Assert.False(fixedUp.Body.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task ConcurrentSendsWithOneKey_AreOneMessage_NeverA500_AndAHashIsRefused()
    {
        await using var h = await StartAsync();
        var body = new { channel = "email", to = new[] { "a@example.com" }, subject = "s", text = "x", idempotencyKey = "race-1" };
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => h.PostAsync($"{Admin}/send", body)));
        Assert.All(results, r => Assert.True(r.Status == HttpStatusCode.Accepted, $"{r.Status} {r.Body}"));
        Assert.Single(results.Select(r => Str(r.Body, "id")).Distinct());
        Assert.Equal(HttpStatusCode.BadRequest, (await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "a@example.com" }, subject = "s", text = "x", idempotencyKey = "bad#key" })).Status);
        // keys are case-sensitive
        var (_, upper) = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "a@example.com" }, subject = "s", text = "x", idempotencyKey = "RACE-1" });
        Assert.NotEqual(Str(results[0].Body, "id"), Str(upper, "id"));
    }

    [Fact]
    public async Task RetryAndCancel_AreConditional_OneWinsTheRace_AndReturnTheMessage()
    {
        await using var h = await StartAsync();
        h.Primary.Outcomes.Enqueue(new ProviderException("no", true, "x"));
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        Assert.Equal("failed", Str(await h.MessageAsync(id), "status"));
        var retries = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => h.PostAsync($"{Admin}/messages/{id}/retry", null, $"a;{All}")));
        Assert.Equal(1, retries.Count(r => r.Status == HttpStatusCode.OK));
        Assert.All(retries.Where(r => r.Status != HttpStatusCode.OK), r => Assert.Equal(HttpStatusCode.Conflict, r.Status));
        var won = retries.Single(r => r.Status == HttpStatusCode.OK).Body;
        Assert.Equal(id, Str(won, "id"));
        Assert.Equal("queued", Str(won, "status"));
        Assert.True(won.TryGetProperty("channel", out _));
        var (cs, cancelled) = await h.PostAsync($"{Admin}/messages/{id}/cancel", null, $"a;{All}");
        Assert.Equal(HttpStatusCode.OK, cs);
        Assert.Equal("cancelled", Str(cancelled, "status"));
        Assert.True(cancelled.TryGetProperty("to", out _));
    }

    [Fact]
    public async Task TheWebhookWrites_AreConditional_ALateEventForAMovedMessageIsDropped()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        var m = await h.Store.GetMessageAsync(id) ?? throw new InvalidOperationException();
        m.Status = "delivered";
        Assert.False(await h.Store.UpdateMessageAsync(m, null, new WriteGuard(Statuses: ["queued"])));
        Assert.Equal("sent", (await h.Store.GetMessageAsync(id))!.Status);
    }

    [Fact]
    public async Task ChangingRejectUnauthorized_NeedsTheSecretsAgain()
    {
        await using var h = await StartAsync(qd: c => c.AddMessagingSmtp());
        var settings = new { host = "localhost", port = 2525, security = "none", from = "a@example.com", user = "u", password = "pw-secret" };
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync($"{Admin}/providers", new { id = "relay", type = "smtp", settings }, $"a;{All}")).Status);
        var (status, error) = await h.PutAsync($"{Admin}/providers/relay", new { settings = new { rejectUnauthorized = false } }, $"a;{All}");
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("secrets required", Str(error, "error"));
        Assert.Equal(HttpStatusCode.OK, (await h.PutAsync($"{Admin}/providers/relay", new { settings = new { rejectUnauthorized = false, password = "pw-secret" } }, $"a;{All}")).Status);
    }

    [Fact]
    public async Task ATestSend_IsStoredAndAuditedUnderTheCaller_AndTheCaptureClearIsAudited()
    {
        await using var h = await StartAsync();
        await h.PutAsync($"{Admin}/templates/hello/email/en", new { subject = "Hi {{ n }}", text = "x {{ n }}" }, "boss;messaging:manage");
        var (status, sent) = await h.PostAsync($"{Admin}/templates/test", new { key = "hello", channel = "email", language = "en", data = new { n = "A" }, to = "t@example.com" }, "boss;messaging:manage");
        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal(["id"], sent.EnumerateObject().Select(p => p.Name).ToList());
        Assert.Equal("boss", Str(await h.MessageAsync(Str(sent, "id"), "boss;messaging:manage,messaging:read"), "createdBy"));
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/capture", configure: r => r.Headers.Add("X-Test-User", "boss;messaging:manage"))).StatusCode);
        var (_, audit) = await h.GetAsync("/api/v1/qd/audit?size=50", "boss;audit:read");
        var text = audit.GetRawText();
        Assert.Contains("messaging.capture.clear", text);
    }

    [Fact]
    public async Task TheShapes_AreExactlyTheWireShapes()
    {
        await using var h = await StartAsync(o => o.AddTemplate(new TemplateDefault("order.paid", "email", "Total {{ total }}", "en", "Order")), c => c.AddMessagingSmtp());
        var (_, providers) = await h.GetAsync($"{Admin}/providers", $"a;{All}");
        var provider = providers.GetProperty("items")[0];
        Assert.All(provider.EnumerateObject().Select(p => p.Name), n => Assert.Contains(n, new[] { "id", "type", "channels", "settings", "priority", "enabled", "readOnly", "attachments", "certificateVerified", "error" }));
        var (_, templates) = await h.GetAsync($"{Admin}/templates", $"a;{All}");
        var t = templates.GetProperty("items")[0];
        Assert.All(t.EnumerateObject().Select(p => p.Name), n => Assert.Contains(n, new[] { "key", "language", "channel", "subject", "text", "html", "version", "updatedAt", "updatedBy", "isDefault" }));
        Assert.True(t.GetProperty("isDefault").GetBoolean());
        Assert.Equal(JsonValueKind.Null, t.GetProperty("updatedAt").ValueKind);
        await h.PostAsync($"{Admin}/providers", new { id = "cap", type = "capture", channels = new[] { "sms" }, priority = 1, enabled = true }, $"a;{All}");
        await h.PostAsync($"{Admin}/send", new { channel = "sms", to = new[] { "+40700000000" }, text = "x" });
        await h.Tick();
        var (_, capture) = await h.GetAsync($"{Admin}/capture", $"a;{All}");
        Assert.All(capture.GetProperty("items")[0].EnumerateObject().Select(p => p.Name), n => Assert.Contains(n, new[] { "id", "channel", "to", "subject", "text", "html", "data", "attachments", "createdAt" }));
    }

    [Fact]
    public async Task AProviderRemovedDuringFailover_RestartsTheChain()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync();
        var m = await h.Store.GetMessageAsync(id) ?? throw new InvalidOperationException();
        h.Primary.Outcomes.Enqueue(new ProviderException("down", false, "network"));
        await h.Tick();
        m = await h.Store.GetMessageAsync(id) ?? throw new InvalidOperationException();
        m.Provider = "ghost"; // the provider it was on is gone
        m.NextAttemptAt = null;
        await h.Store.UpdateMessageAsync(m, null);
        h.Time.Advance(TimeSpan.FromHours(3));
        await h.Tick();
        Assert.Equal("sent", Str(await h.MessageAsync(id), "status"));
    }

    [Fact]
    public async Task AShutdown_StopsClaiming_ButLetsTheSendInFlightFinish()
    {
        await using var h = await StartAsync();
        h.Messaging.Options.TickInterval = TimeSpan.FromMilliseconds(50); // only this background ticks (the host's was started without a tick)
        var slow = new SlowProvider("slow");
        h.Messaging.AddProvider(slow, 1);
        // the host's own background service (its loop reads the interval each round)
        var background = h.Host.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<MessagingBackground>().Single();
        var (id, _) = await h.SendEmailAsync(new { provider = "slow" });
        h.Messaging.Wake();
        for (var i = 0; i < 100 && Volatile.Read(ref slow.Calls) == 0; i++) await Task.Delay(20);
        Assert.Equal(1, Volatile.Read(ref slow.Calls));
        var stopping = h.Host.StopAsync(); // a normal host stop runs the hosted service's drain
        await Task.Delay(300);
        Assert.False(stopping.IsCompleted, stopping.Exception?.ToString() ?? "completed without waiting"); // waiting for the send in flight, not cancelling it
        slow.Gate.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("sent", Str(await h.MessageAsync(id), "status"));
    }

    [Fact]
    public async Task ALineBreakInASubject_BecomesASpace()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync(new { subject = "Hello\r\nBcc: evil@example.com" });
        Assert.Equal("Hello Bcc: evil@example.com", Str(await h.MessageAsync(id, $"a;{All}"), "subject"));
    }

    [Fact]
    public async Task ARetryAfter_IsCappedAtTwoHours_AndAFailedMessageHasNoNextAttempt()
    {
        await using var h = await StartAsync();
        h.Primary.Outcomes.Enqueue(new ProviderException("slow down", false, "http_429", 86_400));
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        var next = DateTimeOffset.Parse(Str(await h.MessageAsync(id, $"a;{All}"), "nextAttemptAt"));
        Assert.Equal(h.Time.GetUtcNow().AddHours(2), next);
        h.Time.Advance(TimeSpan.FromHours(3));
        h.Primary.Outcomes.Enqueue(new ProviderException("gone", true, "x"));
        await h.Tick();
        var failed = await h.MessageAsync(id, $"a;{All}");
        Assert.Equal("failed", Str(failed, "status"));
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("nextAttemptAt").ValueKind);
    }

    [Fact]
    public async Task ASuppressionAddedAfterQueueing_IsHonouredAtDelivery()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync(to: "late@example.com");
        await h.Store.AddSuppressionAsync(new SuppressionRecord { Channel = "email", Address = "late@example.com", Reason = "bounce", CreatedAt = h.Time.GetUtcNow() });
        await h.Tick();
        Assert.Equal("suppressed", Str(await h.MessageAsync(id), "status"));
        Assert.Empty(h.Primary.Sent);
    }

    [Fact]
    public async Task ASplitSend_IsAllOrNothing_AndAWebhookBodyOver1MBIsRefused()
    {
        await using var h = await StartAsync();
        // a part's key is taken: nothing of the send is stored
        await h.Store.InsertMessageAsync(new MessageRecord { Id = "01TAKEN", Channel = "push", To = ["x"], Text = "t", IdempotencyKey = "k#2", Category = "transactional", Priority = "normal", Status = "sent", CreatedAt = h.Time.GetUtcNow(), UpdatedAt = h.Time.GetUtcNow() },
            new MessageEventRecord("01TAKEN", "sent", h.Time.GetUtcNow(), null));
        var (status, _) = await h.PostAsync($"{Admin}/send", new { channel = "push", to = new[] { "a", "b", "c" }, text = "x", idempotencyKey = "k" });
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Null(await h.Store.FindByIdempotencyKeyAsync("k", h.Time.GetUtcNow().AddDays(-1)));
        var big = await h.SendAsync(HttpMethod.Post, $"{Public}/webhooks/primary", new string('x', 1_048_577));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
    }

    [Fact]
    public async Task AKeyOlderThan24Hours_IsReleased_AndReusable()
    {
        await using var h = await StartAsync();
        var key = new { idempotencyKey = "daily" };
        var (first, _) = await h.SendEmailAsync(key);
        Assert.Equal(first, (await h.SendEmailAsync(key)).Id); // within 24 hours: the first message
        h.Time.Advance(TimeSpan.FromHours(25));
        var (again, _) = await h.SendEmailAsync(key);
        Assert.NotEqual(first, again);
        Assert.Null((await h.Store.GetMessageAsync(first))!.IdempotencyKey); // the old message gave its key up
        Assert.Equal(again, (await h.SendEmailAsync(key)).Id);
    }

    [Fact]
    public async Task AWebhookBodyWithWrongFieldTypes_Is400_OverHttp()
    {
        const string secret = "whsec_c3VwZXItc2VjcmV0LWtleQ==";
        await using var h = await StartAsync(qd: c => c.AddMessagingResend());
        var created = await h.PostAsync($"{Admin}/providers", new { id = "resend", type = "resend", channels = new[] { "email" }, priority = 5, enabled = true, settings = new { apiKey = "re_key", from = "a@example.com", webhookSecret = secret } }, $"a;{All}");
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var body = """{"type":"email.delivered","data":{"email_id":5,"to":"not-an-array"}}""";
        var ts = MessagingTestHost.Start.ToUnixTimeSeconds().ToString();
        var sig = Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(Convert.FromBase64String(secret[6..]), System.Text.Encoding.UTF8.GetBytes($"msg_9.{ts}.{body}")));
        var response = await h.SendAsync(HttpMethod.Post, $"{Public}/webhooks/resend", body, configure: r =>
        {
            r.Headers.Add("svix-id", "msg_9");
            r.Headers.Add("svix-timestamp", ts);
            r.Headers.Add("svix-signature", $"v1,{sig}");
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TheCleanupJob_IsRegisteredWithItsReadableName()
    {
        await using var h = await StartAsync(qd: c => c.ConfigureJobs(_ => { }));
        var (status, jobs) = await h.GetAsync("/api/v1/qd/jobs", $"a;{All},jobs:read");
        Assert.Equal(HttpStatusCode.OK, status);
        var job = jobs.EnumerateArray().Single(j => Str(j, "id") == "messaging-cleanup");
        Assert.Equal("Messaging: clean up the log", Str(job, "name"));
    }

    [Fact]
    public async Task TheConsoleProvider_LogsOnlyMaskedAddresses()
    {
        var logger = new CapturingLogger();
        var deps = new ProviderDeps { Http = new HttpClient(), Time = TimeProvider.System, Logger = logger, Capture = _ => Task.CompletedTask };
        var provider = new ConsoleProvider("console", deps);
        await provider.SendAsync(new OutboundMessage { Id = "01", Channel = "email", To = ["ana.maria@example.com"], Subject = "s", Text = "t" });
        var line = Assert.Single(logger.Lines);
        Assert.DoesNotContain("ana.maria@example.com", line);
        Assert.Contains("@example.com", line);
    }

    [Fact]
    public async Task TheWakeSemaphore_DoesNotAccumulate()
    {
        await using var h = await StartAsync();
        for (var i = 0; i < 1000; i++) h.Messaging.Wake();
        var woken = 0;
        while (await h.Messaging.WaitForWakeAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None)) woken++; // one pending wake, not a thousand
        Assert.InRange(woken, 0, 1);
    }
}

public sealed class MessagingReviewInMemoryTests() : MessagingReviewTests(false);

public sealed class MessagingReviewSqliteTests() : MessagingReviewTests(true);

internal sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger
{
    public List<string> Lines { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
    public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
}
