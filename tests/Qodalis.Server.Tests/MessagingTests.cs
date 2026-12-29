using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Plugin.Messaging;
using static Qodalis.Server.Tests.MessagingTestHost;

namespace Qodalis.Server.Tests;

/// <summary>
/// The messaging plugin over its API: queued delivery, retries with backoff on a fake clock, failover, idempotency, <c>sendAt</c>,
/// suppression, the rate limit, masking, templates and providers. Every test runs on the in-memory store and on EF Core over SQLite.
/// </summary>
public abstract partial class MessagingTests(bool sqlite)
{
    protected const string Admin_ = $"admin;{All}";

    protected Task<MessagingTestHost> StartAsync(Action<MessagingOptions>? options = null, Action<Qodalis.Server.Extensions.QdBuilder>? qd = null) =>
        MessagingTestHost.StartAsync(sqlite, options, qd);

    private static List<string> Statuses(JsonElement message) => message.GetProperty("events").EnumerateArray().Select(e => Str(e, "status")).ToList();

    // ---------------------------------------------------------------- send and deliver

    [Fact]
    public async Task ASend_IsQueued_ThenSentThroughTheFirstProvider_WithATimeline()
    {
        await using var h = await StartAsync();
        var (id, status) = await h.SendEmailAsync(new { tags = new[] { "welcome" }, priority = "high" });
        Assert.Equal("queued", status);
        Assert.Matches("^[0-9A-HJKMNP-TV-Z]{26}$", id);
        Assert.Equal(1, await h.Tick());

        var message = await h.MessageAsync(id);
        Assert.Equal("sent", Str(message, "status"));
        Assert.Equal("primary", Str(message, "provider"));
        Assert.Equal("primary-1", Str(message, "providerMessageId"));
        Assert.Equal(1, message.GetProperty("attempts").GetInt32());
        Assert.Equal(["queued", "sent"], Statuses(message));
        Assert.Equal("Hello", Str(message.GetProperty("rendered"), "subject"));
        Assert.Equal(["ana@example.com"], h.Primary.Sent.Single().To);
        Assert.Equal("Hi there", h.Primary.Sent.Single().Text);
        Assert.Empty(h.Secondary.Sent);
        Assert.Equal(0, await h.Tick());
    }

    [Fact]
    public async Task AProviderThatDeliversAtOnce_GivesDelivered()
    {
        await using var h = await StartAsync();
        h.Primary.Status = "delivered";
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        Assert.Equal("delivered", Str(await h.MessageAsync(id), "status"));
    }

    [Fact]
    public async Task Validation_AnswersWith400AndTheField()
    {
        await using var h = await StartAsync();
        async Task<(string? Field, string Error)> Bad(object body)
        {
            var (status, result) = await h.PostAsync($"{Admin}/send", body);
            Assert.Equal(HttpStatusCode.BadRequest, status);
            return (result.TryGetProperty("field", out var f) ? f.GetString() : null, Str(result, "error"));
        }
        Assert.Equal("channel", (await Bad(new { channel = "fax", to = new[] { "a@b.co" }, text = "x" })).Field);
        Assert.Equal("to", (await Bad(new { channel = "email", subject = "s", text = "x" })).Field);
        Assert.Equal("to", (await Bad(new { channel = "email", to = new[] { "not-an-email" }, subject = "s", text = "x" })).Field);
        Assert.Equal("subject", (await Bad(new { channel = "email", to = new[] { "a@b.co" }, text = "x" })).Field);
        Assert.Equal("text", (await Bad(new { channel = "email", to = new[] { "a@b.co" }, subject = "s" })).Field);
        Assert.Equal("template", (await Bad(new { channel = "email", to = new[] { "a@b.co" }, template = "missing.key" })).Field);
        Assert.Equal("category", (await Bad(new { channel = "email", to = new[] { "a@b.co" }, subject = "s", text = "x", category = "spam" })).Field);
        Assert.Equal("priority", (await Bad(new { channel = "email", to = new[] { "a@b.co" }, subject = "s", text = "x", priority = "urgent" })).Field);
        Assert.Equal("sendAt", (await Bad(new { channel = "email", to = new[] { "a@b.co" }, subject = "s", text = "x", sendAt = "tomorrow-ish" })).Field);
        Assert.Equal("language", (await Bad(new { channel = "email", to = new[] { "a@b.co" }, subject = "s", text = "x", language = "English" })).Field);
        Assert.Equal("to", (await Bad("""{"channel":"email","to":"a@b.co","subject":"s","text":"x"}""")).Field);
        Assert.Equal("data", (await Bad("""{"channel":"email","to":["a@b.co"],"template":"x","data":[1]}""")).Field);
        Assert.Equal("tags", (await Bad(new { channel = "email", to = new[] { "a@b.co" }, subject = "s", text = "x", tags = Enumerable.Range(0, 21).Select(i => $"t{i}") })).Field);
        Assert.Equal("to", (await Bad(new { channel = "email", to = Enumerable.Range(0, 51).Select(i => $"u{i}@b.co"), subject = "s", text = "x" })).Field);
        Assert.Equal("the message must be an object", (await Bad("[1]")).Error);
    }

    [Fact]
    public async Task EmailAddresses_AreLowercased_AndDuplicatesCollapse()
    {
        await using var h = await StartAsync();
        var (status, result) = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "Ana@Example.COM", "ana@example.com", " bob@example.com " }, subject = "s", text = "x" });
        Assert.Equal(HttpStatusCode.Accepted, status);
        var message = await h.MessageAsync(Str(result, "id"));
        Assert.Equal(["ana@example.com", "bob@example.com"], message.GetProperty("to").EnumerateArray().Select(a => a.GetString()).ToList());
    }

    // ---------------------------------------------------------------- retries, failover, permanent errors

    [Fact]
    public async Task ATemporaryError_RetriesWithTheBackoff_OnTheSameProvider()
    {
        await using var h = await StartAsync();
        h.Primary.Outcomes.Enqueue(new ProviderException("timeout", false, "network"));
        h.Primary.Outcomes.Enqueue(new ProviderException("busy", false, "http_503"));
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        var first = await h.MessageAsync(id);
        Assert.Equal("queued", Str(first, "status"));
        Assert.Equal(h.Time.GetUtcNow().AddSeconds(30), first.GetProperty("nextAttemptAt").GetDateTimeOffset());
        Assert.Equal("timeout", Str(first, "error"));

        h.Time.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(0, await h.Tick());
        h.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await h.Tick());
        var second = await h.MessageAsync(id);
        Assert.Equal("queued", Str(second, "status"));
        Assert.Equal(h.Time.GetUtcNow().AddSeconds(120), second.GetProperty("nextAttemptAt").GetDateTimeOffset());

        h.Time.Advance(TimeSpan.FromSeconds(120));
        Assert.Equal(1, await h.Tick());
        var done = await h.MessageAsync(id);
        Assert.Equal("sent", Str(done, "status"));
        Assert.Equal(3, done.GetProperty("attempts").GetInt32());
        Assert.Equal(JsonValueKind.Null, done.GetProperty("error").ValueKind);
        Assert.Equal(3, h.Primary.Sent.Count);
        Assert.Empty(h.Secondary.Sent);
        Assert.Contains("retry 1 in 30 s", Str(done.GetProperty("events")[1], "detail"));
    }

    [Fact]
    public async Task AfterTheFiveRetries_TheNextProviderTakesOver_FromTheStart()
    {
        await using var h = await StartAsync();
        for (var i = 0; i < 6; i++) h.Primary.Outcomes.Enqueue(new ProviderException("down", false, "network"));
        var (id, _) = await h.SendEmailAsync();
        var delays = new List<int>();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await h.Tick();
            var m = await h.MessageAsync(id);
            Assert.Equal("queued", Str(m, "status"));
            var delay = (int)(m.GetProperty("nextAttemptAt").GetDateTimeOffset() - h.Time.GetUtcNow()).TotalSeconds;
            delays.Add(delay);
            h.Time.Advance(TimeSpan.FromSeconds(delay));
        }
        Assert.Equal([30, 120, 600, 1800, 7200], delays);
        // the sixth failure moves on to the second provider, which is tried at once
        await h.Tick();
        var failover = await h.MessageAsync(id);
        Assert.Equal("queued", Str(failover, "status"));
        Assert.Contains("failing over to the next provider", Str(failover.GetProperty("events").EnumerateArray().Last(), "detail"));
        Assert.Equal(1, await h.Tick());
        var done = await h.MessageAsync(id);
        Assert.Equal("sent", Str(done, "status"));
        Assert.Equal("secondary", Str(done, "provider"));
        Assert.Equal(7, done.GetProperty("attempts").GetInt32());
        Assert.Equal(6, h.Primary.Sent.Count);
    }

    [Fact]
    public async Task WhenEveryProviderFails_TheMessageIsFailed_AndACanBeRetriedFromTheConsole()
    {
        await using var h = await StartAsync();
        h.Primary.Outcomes.Enqueue(new ProviderException("bad key", true, "http_422"));
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        var failed = await h.MessageAsync(id);
        Assert.Equal("failed", Str(failed, "status"));
        Assert.Equal("bad key", Str(failed, "error"));
        Assert.Empty(h.Secondary.Sent); // a permanent error does not fail over

        var (retried, result) = await h.PostAsync($"{Admin}/messages/{id}/retry", null, Admin_);
        Assert.Equal(HttpStatusCode.OK, retried);
        Assert.Equal("queued", Str(result, "status"));
        await h.Tick();
        Assert.Equal("sent", Str(await h.MessageAsync(id), "status"));
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync($"{Admin}/messages/{id}/retry", null, Admin_)).Status);
    }

    [Fact]
    public async Task ARetryAfter_ReplacesTheBackoff()
    {
        await using var h = await StartAsync();
        h.Primary.Outcomes.Enqueue(new ProviderException("slow down", false, "http_429", 7));
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        Assert.Equal(h.Time.GetUtcNow().AddSeconds(7), (await h.MessageAsync(id)).GetProperty("nextAttemptAt").GetDateTimeOffset());
    }

    [Fact]
    public async Task NoProviderForTheChannel_FailsTheMessage()
    {
        await using var h = await StartAsync();
        var (status, sent) = await h.PostAsync($"{Admin}/send", new { channel = "sms", to = new[] { "+40700000000" }, text = "hi" });
        Assert.Equal(HttpStatusCode.Accepted, status);
        await h.Tick();
        var m = await h.MessageAsync(Str(sent, "id"));
        Assert.Equal("failed", Str(m, "status"));
        Assert.Equal("no provider for the sms channel", Str(m, "error"));

        var (_, forced) = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "a@b.co" }, subject = "s", text = "x", provider = "nope" });
        await h.Tick();
        Assert.Equal("no provider for the email channel named nope", Str(await h.MessageAsync(Str(forced, "id")), "error"));
    }

    [Fact]
    public async Task AForcedProvider_IsTheOnlyOne()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync(new { provider = "secondary" });
        await h.Tick();
        Assert.Equal("secondary", Str(await h.MessageAsync(id), "provider"));
        Assert.Empty(h.Primary.Sent);
    }

    [Fact]
    public async Task InvalidAddresses_FromAProvider_AreSuppressed()
    {
        await using var h = await StartAsync();
        h.Primary.Outcomes.Enqueue(new ProviderException("no such mailbox", true, "smtp_550", null, ["ana@example.com"]));
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        Assert.Equal("failed", Str(await h.MessageAsync(id), "status"));
        var (_, list) = await h.GetAsync($"{Admin}/suppressions?channel=email", Admin_);
        var item = Assert.Single(list.GetProperty("items").EnumerateArray());
        Assert.Equal(("ana@example.com", "invalid"), (Str(item, "address"), Str(item, "reason")));

        var (_, again) = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "ana@example.com" }, subject = "s", text = "x" });
        Assert.Equal("suppressed", Str(again, "status"));
    }

    [Fact]
    public async Task ACrashedWorker_LeavesAMessageInSending_AndItIsRequeuedAtStart()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync();
        Assert.True(await h.Store.ClaimAsync(id, h.Time.GetUtcNow()));
        h.Time.Advance(TimeSpan.FromMinutes(11));
        await h.Messaging.StartAsync();
        Assert.Equal("queued", Str(await h.MessageAsync(id), "status"));
        await h.Tick();
        Assert.Equal("sent", Str(await h.MessageAsync(id), "status"));
    }

    // ---------------------------------------------------------------- idempotency, sendAt, cancel

    [Fact]
    public async Task TheSameIdempotencyKey_Within24Hours_ReturnsTheFirstMessage()
    {
        await using var h = await StartAsync();
        var first = await h.SendEmailAsync(new { idempotencyKey = "order-1" });
        var again = await h.SendEmailAsync(new { idempotencyKey = "order-1" });
        Assert.Equal(first, again);
        await h.Tick();
        Assert.Single(h.Primary.Sent);
        var afterSend = await h.SendEmailAsync(new { idempotencyKey = "order-1" });
        Assert.Equal(first.Id, afterSend.Id);
        Assert.Equal("sent", afterSend.Status);

        h.Time.Advance(TimeSpan.FromHours(25));
        var later = await h.SendEmailAsync(new { idempotencyKey = "order-1" });
        Assert.NotEqual(first.Id, later.Id);
        await h.Tick();
        Assert.Equal(2, h.Primary.Sent.Count);
    }

    [Fact]
    public async Task SendAt_HoldsTheMessageUntilItsTime()
    {
        await using var h = await StartAsync();
        var at = h.Time.GetUtcNow().AddHours(2);
        var (id, status) = await h.SendEmailAsync(new { sendAt = at });
        Assert.Equal("queued", status);
        Assert.Equal(0, await h.Tick());
        h.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(0, await h.Tick());
        Assert.Equal(at, (await h.MessageAsync(id)).GetProperty("sendAt").GetDateTimeOffset());
        h.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(1, await h.Tick());
        Assert.Equal("sent", Str(await h.MessageAsync(id), "status"));
    }

    [Fact]
    public async Task AQueuedMessage_CanBeCancelled_ButNotASentOne()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync(new { sendAt = h.Time.GetUtcNow().AddHours(1) });
        var (status, result) = await h.PostAsync($"{Admin}/messages/{id}/cancel", null, Admin_);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("cancelled", Str(result, "status"));
        h.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(0, await h.Tick());
        Assert.Empty(h.Primary.Sent);
        Assert.Equal(["queued", "cancelled"], Statuses(await h.MessageAsync(id)));

        var (sent, _) = await h.SendEmailAsync();
        await h.Tick();
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync($"{Admin}/messages/{sent}/cancel", null, Admin_)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await h.PostAsync($"{Admin}/messages/nope/cancel", null, Admin_)).Status);
    }

    // ---------------------------------------------------------------- suppression and the rate limit

    [Fact]
    public async Task ASuppressedAddress_ReceivesNothing_AndTheAnswerSaysSo()
    {
        await using var h = await StartAsync();
        Assert.Equal(HttpStatusCode.Created, (await h.PostAsync($"{Admin}/suppressions", new { channel = "email", address = "Gone@Example.com", detail = "asked" }, Admin_)).Status);
        var (_, result) = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "gone@example.com" }, subject = "s", text = "x" });
        Assert.Equal("suppressed", Str(result, "status"));
        await h.Tick();
        Assert.Empty(h.Primary.Sent);
        var message = await h.MessageAsync(Str(result, "id"));
        Assert.Contains("suppressed (manual)", Str(message.GetProperty("events")[0], "detail"));

        // one suppressed recipient among several: the others still get it, the timeline says who was dropped
        var (_, mixed) = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "gone@example.com", "ok@example.com" }, subject = "s", text = "x" });
        Assert.Equal("queued", Str(mixed, "status"));
        await h.Tick();
        Assert.Equal(["ok@example.com"], h.Primary.Sent.Single().To);
        Assert.StartsWith("dropped:", Str((await h.MessageAsync(Str(mixed, "id"))).GetProperty("events")[0], "detail"));

        // the list, the duplicate and the removal
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync($"{Admin}/suppressions", new { channel = "email", address = "gone@example.com" }, Admin_)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/suppressions/email/gone@example.com", user: Admin_)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/suppressions/email/gone@example.com", user: Admin_)).StatusCode);
        Assert.Equal("queued", (await h.SendEmailAsync(to: "gone@example.com")).Status);
        Assert.Equal("reason", Str((await h.PostAsync($"{Admin}/suppressions", new { channel = "email", address = "x@example.com", reason = "dislike" }, Admin_)).Body, "field"));
    }

    [Fact]
    public async Task AnUnsubscribe_OnlyStopsMarketing()
    {
        await using var h = await StartAsync();
        await h.PostAsync($"{Admin}/suppressions", new { channel = "email", address = "ana@example.com", reason = "unsubscribe" }, Admin_);
        Assert.Equal("queued", (await h.SendEmailAsync()).Status);
        var (_, marketing) = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "ana@example.com" }, subject = "Sale", text = "x", category = "marketing" });
        Assert.Equal("suppressed", Str(marketing, "status"));
    }

    [Fact]
    public async Task ThePerRecipientRateLimit_StopsTheTwentyFirst_ExceptHighPriorityTransactional()
    {
        await using var h = await StartAsync(o => o.PerRecipientPerHour = 3);
        for (var i = 0; i < 3; i++) Assert.Equal("queued", (await h.SendEmailAsync()).Status);
        var limited = await h.SendEmailAsync();
        Assert.Equal("rate_limited", limited.Status);
        Assert.Equal("queued", (await h.SendEmailAsync(new { priority = "high" })).Status);
        Assert.Equal("rate_limited", (await h.SendEmailAsync(new { priority = "high", category = "marketing" })).Status);
        // another address, another channel and the next hour are not limited
        Assert.Equal("queued", (await h.SendEmailAsync(to: "bob@example.com")).Status);
        h.Time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal("queued", (await h.SendEmailAsync()).Status);
        // what was dropped is not counted: the limited one did not use up a place
        await h.Tick();
        Assert.Equal(6, h.Primary.Sent.Count);
        Assert.Equal("rate_limited", Str(await h.MessageAsync(limited.Id), "status"));
    }

    // ---------------------------------------------------------------- masking, permissions, resolver

    [Fact]
    public async Task WithoutManage_AddressesAreMasked_AndBodiesAreLeftOut()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync(new { data = new { secret = 1 } });
        await h.Tick();
        const string reader = "reader;messaging:read";
        var (_, list) = await h.GetAsync($"{Admin}/messages", reader);
        var item = list.GetProperty("items")[0];
        Assert.Equal(["a***@example.com"], item.GetProperty("to").EnumerateArray().Select(a => a.GetString()).ToList());
        foreach (var field in new[] { "subject", "text", "html", "data" }) Assert.Equal(JsonValueKind.Null, item.GetProperty(field).ValueKind);
        var detail = await h.MessageAsync(id, reader);
        Assert.All(detail.GetProperty("events").EnumerateArray(), e => Assert.Equal(JsonValueKind.Null, e.GetProperty("detail").ValueKind));
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("rendered").GetProperty("text").ValueKind);

        var manager = await h.MessageAsync(id, "mgr;messaging:read,messaging:manage");
        Assert.Equal(["ana@example.com"], manager.GetProperty("to").EnumerateArray().Select(a => a.GetString()).ToList());
        Assert.Equal("Hi there", Str(manager, "text"));
        Assert.Equal("Hello", Str(manager, "subject"));
    }

    public static IEnumerable<object[]> Routes() =>
    [
        ["POST", "/send", """{"channel":"email","to":["a@b.co"],"subject":"s","text":"x"}""", "messaging:send"],
        ["GET", "/messages", null!, "messaging:read"],
        ["GET", "/messages/x", null!, "messaging:read"],
        ["POST", "/messages/x/retry", "{}", "messaging:manage"],
        ["POST", "/messages/x/cancel", "{}", "messaging:manage"],
        ["GET", "/stats", null!, "messaging:read"],
        ["GET", "/templates", null!, "messaging:manage"],
        ["GET", "/templates/k/email/en", null!, "messaging:manage"],
        ["PUT", "/templates/k/email/en", """{"text":"x"}""", "messaging:manage"],
        ["DELETE", "/templates/k/email/en", null!, "messaging:manage"],
        ["POST", "/templates/preview", """{"source":{"text":"x"}}""", "messaging:manage"],
        ["POST", "/templates/test", """{"key":"k","channel":"email","to":"a@b.co"}""", "messaging:manage"],
        ["GET", "/providers", null!, "messaging:admin"],
        ["POST", "/providers", """{"id":"p","type":"capture"}""", "messaging:admin"],
        ["PUT", "/providers/p", """{"priority":1}""", "messaging:admin"],
        ["DELETE", "/providers/p", null!, "messaging:admin"],
        ["POST", "/providers/p/test", "{}", "messaging:admin"],
        ["GET", "/suppressions", null!, "messaging:admin"],
        ["POST", "/suppressions", """{"channel":"email","address":"a@b.co"}""", "messaging:admin"],
        ["DELETE", "/suppressions/email/a@b.co", null!, "messaging:admin"],
        ["GET", "/capture", null!, "messaging:read"],
        ["DELETE", "/capture", null!, "messaging:manage"],
    ];

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task EveryRoute_NeedsItsPermission(string method, string path, string? body, string permission)
    {
        await using var h = await StartAsync();
        string[] every = ["messaging:send", "messaging:read", "messaging:manage", "messaging:admin"];
        var denied = await h.SendAsync(new HttpMethod(method), Admin + path, body, $"u;{string.Join(',', every.Where(p => p != permission))}");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains(permission, await denied.Content.ReadAsStringAsync());
        var allowed = await h.SendAsync(new HttpMethod(method), Admin + path, body, $"u;{permission}");
        Assert.NotEqual(HttpStatusCode.Forbidden, allowed.StatusCode);
    }

    [Fact]
    public async Task ARecipientResolver_FillsInTheAddressesOfAUser()
    {
        await using var h = await StartAsync(o => o.ResolveRecipients((user, channel) => Task.FromResult<IReadOnlyList<string>>(user == "u1" && channel == "email" ? ["u1@example.com", "u1.work@example.com"] : [])));
        var (_, result) = await h.PostAsync($"{Admin}/send", new { channel = "email", userId = "u1", subject = "s", text = "x" });
        Assert.Equal("queued", Str(result, "status"));
        var message = await h.MessageAsync(Str(result, "id"));
        Assert.Equal("u1", Str(message, "userId"));
        Assert.Equal(["u1@example.com", "u1.work@example.com"], message.GetProperty("to").EnumerateArray().Select(a => a.GetString()).ToList());
        Assert.Equal("to", Str((await h.PostAsync($"{Admin}/send", new { channel = "email", userId = "nobody", subject = "s", text = "x" })).Body, "field"));

        await using var plain = await StartAsync();
        var (status, error) = await plain.PostAsync($"{Admin}/send", new { channel = "email", userId = "u1", subject = "s", text = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Contains("no recipient resolver", Str(error, "error"));
    }

    // ---------------------------------------------------------------- log, stats, cleanup, audit

    [Fact]
    public async Task TheLog_FiltersAndPages_NewestFirst()
    {
        await using var h = await StartAsync();
        var ids = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            ids.Add((await h.SendEmailAsync(new { tags = i % 2 == 0 ? new[] { "even" } : Array.Empty<string>() }, to: $"user{i}@example.com")).Id);
            h.Time.Advance(TimeSpan.FromMinutes(1));
        }
        h.Primary.Outcomes.Enqueue(new ProviderException("nope", true));
        await h.Tick();
        var (_, newest) = await h.GetAsync($"{Admin}/messages?size=2", Admin_);
        Assert.Equal(5, newest.GetProperty("total").GetInt32());
        Assert.Equal([ids[4], ids[3]], newest.GetProperty("items").EnumerateArray().Select(m => Str(m, "id")).ToList());
        var (_, page2) = await h.GetAsync($"{Admin}/messages?size=2&page=2", Admin_);
        Assert.Equal([ids[2], ids[1]], page2.GetProperty("items").EnumerateArray().Select(m => Str(m, "id")).ToList());
        Assert.Equal(1, (await h.GetAsync($"{Admin}/messages?status=failed", Admin_)).Body.GetProperty("total").GetInt32());
        Assert.Equal(3, (await h.GetAsync($"{Admin}/messages?tag=even", Admin_)).Body.GetProperty("total").GetInt32());
        Assert.Equal(1, (await h.GetAsync($"{Admin}/messages?to=USER3", Admin_)).Body.GetProperty("total").GetInt32());
        Assert.Equal(0, (await h.GetAsync($"{Admin}/messages?channel=push", Admin_)).Body.GetProperty("total").GetInt32());
        var since = Uri.EscapeDataString(Start.AddMinutes(2).ToString("o"));
        var until = Uri.EscapeDataString(Start.AddMinutes(3).ToString("o"));
        Assert.Equal(2, (await h.GetAsync($"{Admin}/messages?since={since}&until={until}", Admin_)).Body.GetProperty("total").GetInt32());
        Assert.Equal("status", Str((await h.GetAsync($"{Admin}/messages?status=lost", Admin_)).Body, "field"));
        Assert.Equal("since", Str((await h.GetAsync($"{Admin}/messages?since=yesterday-ish", Admin_)).Body, "field"));
    }

    [Fact]
    public async Task Stats_CountPerStatusAndPerProvider()
    {
        await using var h = await StartAsync();
        h.Primary.Outcomes.Enqueue(null);
        h.Primary.Outcomes.Enqueue(new ProviderException("bad", true));
        await h.SendEmailAsync(to: "a@example.com");
        await h.SendEmailAsync(to: "b@example.com");
        await h.Tick();
        await h.PostAsync($"{Admin}/suppressions", new { channel = "email", address = "c@example.com" }, Admin_);
        await h.SendEmailAsync(to: "c@example.com");
        var (_, stats) = await h.GetAsync($"{Admin}/stats", Admin_);
        var byStatus = stats.GetProperty("byStatus");
        Assert.Equal((1, 1, 1), (byStatus.GetProperty("sent").GetInt32(), byStatus.GetProperty("failed").GetInt32(), byStatus.GetProperty("suppressed").GetInt32()));
        var primary = stats.GetProperty("byProvider").EnumerateArray().Single(p => Str(p, "provider") == "primary");
        Assert.Equal((1, 1, 0, 0), (primary.GetProperty("sent").GetInt32(), primary.GetProperty("failed").GetInt32(), primary.GetProperty("delivered").GetInt32(), primary.GetProperty("bounced").GetInt32()));
        Assert.Equal(0, (await h.GetAsync($"{Admin}/stats?since={Uri.EscapeDataString(Start.AddDays(1).ToString("o"))}", Admin_)).Body.GetProperty("byStatus").EnumerateObject().Count());
    }

    [Fact]
    public async Task TheDailyCleanup_DeletesOldFinishedMessages_ButNotQueuedOnes()
    {
        await using var h = await StartAsync(o => o.RetentionDays = 30);
        var (done, _) = await h.SendEmailAsync(to: "a@example.com");
        await h.Tick();
        var (waiting, _) = await h.SendEmailAsync(new { sendAt = Start.AddDays(100) }, to: "b@example.com");
        h.Time.Advance(TimeSpan.FromDays(31));
        Assert.Equal(1, await h.Messaging.CleanupAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Admin}/messages/{done}", Admin_)).Status);
        Assert.Equal("queued", Str(await h.MessageAsync(waiting), "status"));
    }

    [Fact]
    public async Task EveryChange_IsAudited_WithoutPersonalData()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync();
        await h.Tick();
        h.Primary.Outcomes.Enqueue(new ProviderException("x", true));
        var (failed, _) = await h.SendEmailAsync(to: "b@example.com");
        await h.Tick();
        await h.PostAsync($"{Admin}/messages/{failed}/retry", null, Admin_);
        var (queued, _) = await h.SendEmailAsync(new { sendAt = Start.AddDays(1) }, to: "c@example.com");
        await h.PostAsync($"{Admin}/messages/{queued}/cancel", null, Admin_);
        await h.PutAsync($"{Admin}/templates/k/email/en", new { text = "x" }, Admin_);
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/templates/k/email/en", user: Admin_);
        await h.PostAsync($"{Admin}/suppressions", new { channel = "email", address = "z@example.com" }, Admin_);
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/suppressions/email/z@example.com", user: Admin_);
        await h.PostAsync($"{Admin}/providers", new { id = "cap", type = "capture" }, Admin_);
        await h.PutAsync($"{Admin}/providers/cap", new { priority = 5 }, Admin_);
        await h.SendAsync(HttpMethod.Delete, $"{Admin}/providers/cap", user: Admin_);

        var entries = await h.Host.Services.GetRequiredService<IAuditStore>().GetEntriesAsync();
        foreach (var expected in new[]
                 {
                     "messaging.send", "messaging.retry", "messaging.cancel", "messaging.template.save", "messaging.template.reset", "messaging.suppression.add",
                     "messaging.suppression.remove", "messaging.provider.create", "messaging.provider.update", "messaging.provider.delete",
                 })
            Assert.Contains(expected, entries.Select(e => e.Event));
        var send = entries.First(e => e.Event == "messaging.send" && e.Target == $"messaging:message/{id}");
        Assert.Equal($"messaging:message/{id}", send.Target);
        Assert.Equal(["id"], send.Properties!.Keys.ToList());
        Assert.DoesNotContain(entries, e => (e.Details ?? "").Contains("ana@example.com") || (e.Target ?? "").Contains("z@example.com"));
        Assert.Equal("admin", entries.First(e => e.Event == "messaging.retry").Actor);
    }

    // ---------------------------------------------------------------- unsubscribe and webhooks

    [Fact]
    public async Task MarketingEmail_CarriesAnUnsubscribeLink_ThatSuppressesTheAddress()
    {
        await using var h = await StartAsync();
        var (id, _) = await h.SendEmailAsync(new { category = "marketing" });
        await h.Tick();
        var outbound = h.Primary.Sent.Single();
        var header = outbound.Headers!["List-Unsubscribe"].Trim('<', '>');
        Assert.StartsWith("https://api.example.com/api/qd/messaging/unsubscribe?t=", header);
        Assert.Equal("List-Unsubscribe=One-Click", outbound.Headers["List-Unsubscribe-Post"]);
        // transactional mail has none
        await h.SendEmailAsync(to: "bob@example.com");
        await h.Tick();
        Assert.Null(h.Primary.Sent[1].Headers);

        var link = header["https://api.example.com".Length..];
        // a GET (a mail scanner opening the link) only asks; the button posts
        var page = await h.SendAsync(HttpMethod.Get, link);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var confirm = await page.Content.ReadAsStringAsync();
        Assert.Contains("<form method=\"post\"", confirm);
        Assert.Equal(0, (await h.GetAsync($"{Admin}/suppressions", Admin_)).Body.GetProperty("total").GetInt32());
        Assert.True((await h.SendAsync(HttpMethod.Post, link)).IsSuccessStatusCode);
        var (_, list) = await h.GetAsync($"{Admin}/suppressions", Admin_);
        Assert.Equal("unsubscribe", Str(list.GetProperty("items")[0], "reason"));
        Assert.Equal("suppressed", Str((await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "ana@example.com" }, subject = "s", text = "x", category = "marketing" })).Body, "status"));

        var bad = await h.SendAsync(HttpMethod.Get, link[..^3] + "abc");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("not valid", await bad.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.BadRequest, (await h.SendAsync(HttpMethod.Post, $"{Public}/unsubscribe?t=garbage")).StatusCode);
    }

    [Fact]
    public async Task AProvidersWebhook_UpdatesStatuses_AndSuppressesBouncesAndComplaints()
    {
        await using var h = await StartAsync();
        h.Primary.Webhook = request => request.Headers.GetValueOrDefault("x-sig") == "ok"
            ? [.. JsonDocument.Parse(request.Body).RootElement.EnumerateArray().Select(e => new ProviderWebhookEvent(Str(e, "id"), Str(e, "status"), e.TryGetProperty("detail", out var d) ? d.GetString() : null,
                e.TryGetProperty("address", out var a) ? a.GetString() : null, e.TryGetProperty("hard", out var hard) && hard.GetBoolean()))]
            : throw new MessagingException("the webhook signature is not valid", 401);
        var delivered = await h.SendEmailAsync(to: "d@example.com");
        var bounced = await h.SendEmailAsync(to: "b@example.com");
        var complained = await h.SendEmailAsync(to: "c@example.com");
        var soft = await h.SendEmailAsync(to: "s@example.com");
        await h.Tick();

        async Task<HttpResponseMessage> Post(string body, string sig = "ok") =>
            await h.SendAsync(HttpMethod.Post, $"{Public}/webhooks/primary", body, configure: r => r.Headers.Add("x-sig", sig));
        var payload = JsonSerializer.Serialize(new object[]
        {
            new { id = "primary-1", status = "delivered" },
            new { id = "primary-2", status = "bounced", detail = "mailbox full", hard = true },
            new { id = "primary-3", status = "complained" },
            new { id = "primary-4", status = "bounced", detail = "temporary", hard = false },
            new { id = "unknown", status = "delivered" },
            new { id = "primary-1", status = "bounced", detail = "after delivered", hard = true },
        });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(payload, "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post(payload)).StatusCode);

        Assert.Equal("bounced", Str(await h.MessageAsync(delivered.Id), "status")); // delivered, then a late bounce is allowed from delivered
        Assert.Equal("bounced", Str(await h.MessageAsync(bounced.Id), "status"));
        Assert.Equal("complained", Str(await h.MessageAsync(complained.Id), "status"));
        Assert.Equal("bounced", Str(await h.MessageAsync(soft.Id), "status"));
        var (_, list) = await h.GetAsync($"{Admin}/suppressions", Admin_);
        var reasons = list.GetProperty("items").EnumerateArray().ToDictionary(s => Str(s, "address"), s => Str(s, "reason"));
        Assert.Equal(new Dictionary<string, string> { ["d@example.com"] = "bounce", ["b@example.com"] = "bounce", ["c@example.com"] = "complaint" }, reasons);
        Assert.Equal("suppressed", (await h.SendEmailAsync(to: "b@example.com")).Status);

        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Post, $"{Public}/webhooks/nobody", "{}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Post, $"{Public}/webhooks/secondary", "{}")).StatusCode);
    }
}

public sealed class MessagingInMemoryTests() : MessagingTests(false);

public sealed class MessagingSqliteTests() : MessagingTests(true);
