using System.Net;
using System.Text.Json;
using Qodalis.Cli.Plugin.Messaging;
using static Qodalis.Cli.Tests.MessagingTestHost;

namespace Qodalis.Cli.Tests;

public abstract class MessagingTemplatesApiTests(bool sqlite)
{
    private const string Mgr = "mgr;messaging:manage,messaging:read,messaging:send";

    private Task<MessagingTestHost> StartAsync() => MessagingTestHost.StartAsync(sqlite, o =>
    {
        o.AddTemplate(new TemplateDefault("order.paid", "email", "Total {{ total | number:2 }} for {{ name }}", "en", "Order {{ name }}"));
        o.AddTemplate(new TemplateDefault("order.paid", "email", "Total {{ total | number:2 }}, {{ name }}", "ro", "Comanda {{ name }}"));
    });

    [Fact]
    public async Task ADefaultTemplate_IsRenderedWithData_AndFallsBackToEnglish()
    {
        await using var h = await StartAsync();
        var (_, sent) = await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "a@b.co" }, template = "order.paid", data = new { total = 12.5, name = "Ana" }, language = "ro-RO" });
        await h.Tick();
        Assert.Equal("Comanda Ana", h.Primary.Sent.Single().Subject);
        Assert.Equal("Total 12.50, Ana", h.Primary.Sent.Single().Text);
        await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "b@b.co" }, template = "order.paid", data = new { total = 1, name = "Bo" }, language = "de" });
        await h.Tick();
        Assert.Equal("Order Bo", h.Primary.Sent[1].Subject);
        Assert.Equal("queued", Str(sent, "status"));
    }

    [Fact]
    public async Task AnOverride_BeatsTheDefault_AndResetBringsTheDefaultBack()
    {
        await using var h = await StartAsync();
        var (status, saved) = await h.PutAsync($"{Admin}/templates/order.paid/email/en", new { subject = "Paid {{ name }}", text = "Thanks {{ name }}" }, Mgr);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(2, saved.GetProperty("version").GetInt32()); // the default is version 1
        Assert.False(saved.GetProperty("isDefault").GetBoolean());
        Assert.True(saved.GetProperty("hasDefault").GetBoolean());
        var (_, again) = await h.PutAsync($"{Admin}/templates/order.paid/email/en", new { subject = "Paid {{ name }}", text = "Thanks again {{ name }}" }, Mgr);
        Assert.Equal(3, again.GetProperty("version").GetInt32());

        await h.PostAsync($"{Admin}/send", new { channel = "email", to = new[] { "a@b.co" }, template = "order.paid", data = new { name = "Ana" } });
        await h.Tick();
        Assert.Equal("Thanks again Ana", h.Primary.Sent.Single().Text);

        var (_, list) = await h.GetAsync($"{Admin}/templates", Mgr);
        var items = list.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.False(items.Single(i => Str(i, "language") == "en").GetProperty("isDefault").GetBoolean());
        Assert.True(items.Single(i => Str(i, "language") == "ro").GetProperty("isDefault").GetBoolean());

        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/templates/order.paid/email/en", user: Mgr)).StatusCode);
        var (_, back) = await h.GetAsync($"{Admin}/templates/order.paid/email/en", Mgr);
        Assert.True(back.GetProperty("isDefault").GetBoolean());
        Assert.Equal("Total {{ total | number:2 }} for {{ name }}", Str(back, "text"));
        // nothing to reset any more
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/templates/order.paid/email/en", user: Mgr)).StatusCode);
    }

    [Fact]
    public async Task ASyntaxError_IsRefusedWithPositionLineAndColumn()
    {
        await using var h = await StartAsync();
        var (status, error) = await h.PutAsync($"{Admin}/templates/t/email/en", new { subject = "ok", text = "line one\nsecond {{ oops" }, Mgr);
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal((16, 2, 8), (error.GetProperty("position").GetInt32(), error.GetProperty("line").GetInt32(), error.GetProperty("column").GetInt32()));
        Assert.True(error.TryGetProperty("error", out _));
        var (_, none) = await h.GetAsync($"{Admin}/templates", Mgr);
        Assert.Equal(2, none.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.NotFound, (await h.GetAsync($"{Admin}/templates/t/email/en", Mgr)).Status);
        Assert.Equal("channel", Str((await h.PutAsync($"{Admin}/templates/t/fax/en", new { text = "x" }, Mgr)).Body, "field"));
    }

    [Fact]
    public async Task Preview_RendersASourceOrAStoredTemplate_WithoutSending()
    {
        await using var h = await StartAsync();
        var (_, fromSource) = await h.PostAsync($"{Admin}/templates/preview", new { source = new { subject = "Hi {{ n }}", text = "<b>{{ n }}</b>", html = "<p>{{ n }}</p>" }, data = new { n = "<x>" } }, Mgr);
        Assert.Equal("Hi <x>", Str(fromSource, "subject"));
        Assert.Equal("<b><x></b>", Str(fromSource, "text"));
        Assert.Equal("<p>&lt;x&gt;</p>", Str(fromSource, "html"));
        var (_, stored) = await h.PostAsync($"{Admin}/templates/preview", new { key = "order.paid", channel = "email", language = "en", data = new { total = 3, name = "Ana" } }, Mgr);
        Assert.Equal("Total 3.00 for Ana", Str(stored, "text"));
        var (bad, error) = await h.PostAsync($"{Admin}/templates/preview", new { source = new { text = "{{#if}}" } }, Mgr);
        Assert.Equal(HttpStatusCode.BadRequest, bad);
        Assert.True(error.TryGetProperty("line", out _));
        Assert.Empty(h.Primary.Sent);
    }

    [Fact]
    public async Task TestSend_SendsTheTemplateTaggedTest_ToTheAddress()
    {
        await using var h = await StartAsync();
        var (status, result) = await h.PostAsync($"{Admin}/templates/test", new { key = "order.paid", channel = "email", to = "me@example.com", data = new { total = 1, name = "Me" } }, "mgr;messaging:manage");
        Assert.Equal(HttpStatusCode.Accepted, status);
        await h.Tick();
        Assert.Equal(["me@example.com"], h.Primary.Sent.Single().To);
        var message = await h.MessageAsync(Str(result, "id"));
        Assert.Equal(["test"], message.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).ToList());
        Assert.Equal("high", Str(message, "priority"));
    }

    // ---------------------------------------------------------------- providers

    [Fact]
    public async Task AProviderMadeInTheConsole_IsStored_MasksItsSecret_AndKeepsItWhenOmitted()
    {
        await using var h = await StartAsync();
        var (list, providers) = await h.GetAsync($"{Admin}/providers", "adm;messaging:admin");
        Assert.Equal(HttpStatusCode.OK, list);
        Assert.Contains(providers.GetProperty("items").EnumerateArray(), p => Str(p, "id") == "primary" && p.GetProperty("readOnly").GetBoolean());
        Assert.Contains(providers.GetProperty("types").EnumerateArray(), t => Str(t, "type") == "capture");
        Assert.Contains(providers.GetProperty("types").EnumerateArray(), t => Str(t, "type") == "webhook");

        var (created, hook) = await h.PostAsync($"{Admin}/providers", new { id = "hook", type = "webhook", channels = new[] { "chat" }, priority = 5, enabled = true, settings = new { url = "https://hooks.example.com/x", secret = "s3cret" } }, "adm;messaging:admin");
        Assert.Equal(HttpStatusCode.Created, created);
        Assert.Equal("webhook", Str(hook, "type"));
        Assert.DoesNotContain("s3cret", hook.GetRawText());
        Assert.Equal("https://hooks.example.com/x", Str(hook.GetProperty("settings"), "url"));
        var stored = await h.Store.ListProvidersAsync();
        Assert.DoesNotContain("s3cret", stored.Single(p => p.Id == "hook").Settings.ToJsonString()); // encrypted at rest

        // an empty secret keeps the stored one while the endpoint stays; a new endpoint needs the secret again
        var (_, updated) = await h.PutAsync($"{Admin}/providers/hook", new { priority = 1, settings = new { url = "https://hooks.example.com/x", secret = "" } }, "adm;messaging:admin");
        Assert.Equal(1, updated.GetProperty("priority").GetInt32());
        var moved = await h.PutAsync($"{Admin}/providers/hook", new { settings = new { url = "https://hooks.example.com/y" } }, "adm;messaging:admin");
        Assert.Equal(HttpStatusCode.BadRequest, moved.Status);
        Assert.Contains("secrets required", Str(moved.Body, "error"));
        Assert.Equal("https://hooks.example.com/x", Str((await h.GetAsync($"{Admin}/providers", "adm;messaging:admin")).Body.GetProperty("items").EnumerateArray().Single(p => Str(p, "id") == "hook").GetProperty("settings"), "url"));
        var resent = await h.PutAsync($"{Admin}/providers/hook", new { settings = new { url = "https://hooks.example.com/y", secret = "n3w-s3cret" } }, "adm;messaging:admin");
        Assert.Equal(HttpStatusCode.OK, resent.Status);
        Assert.Equal("https://hooks.example.com/y", Str(resent.Body.GetProperty("settings"), "url"));
        Assert.Equal("••••", Str(resent.Body.GetProperty("settings"), "secret")); // under 12 characters: no tail

        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync($"{Admin}/providers", new { id = "hook", type = "capture" }, "adm;messaging:admin")).Status);
        Assert.Equal("type", Str((await h.PostAsync($"{Admin}/providers", new { id = "z", type = "nope" }, "adm;messaging:admin")).Body, "field"));
        Assert.Equal(HttpStatusCode.Conflict, (await h.PutAsync($"{Admin}/providers/primary", new { priority = 1 }, "adm;messaging:admin")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/providers/hook", user: "adm;messaging:admin")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/providers/hook", user: "adm;messaging:admin")).StatusCode);
    }

    [Fact]
    public async Task TheCaptureProvider_KeepsMessagesInTheInbox()
    {
        await using var h = await StartAsync();
        await h.PostAsync($"{Admin}/providers", new { id = "cap", type = "capture", channels = new[] { "sms" }, priority = 1, enabled = true }, "adm;messaging:admin");
        var (_, sent) = await h.PostAsync($"{Admin}/send", new { channel = "sms", to = new[] { "+40700000000" }, text = "code 123" });
        await h.Tick();
        Assert.Equal("delivered", Str(await h.MessageAsync(Str(sent, "id")), "status"));
        var (_, masked) = await h.GetAsync($"{Admin}/capture", "r;messaging:read");
        Assert.Equal(JsonValueKind.Null, masked.GetProperty("items")[0].GetProperty("text").ValueKind);
        var (_, inbox) = await h.GetAsync($"{Admin}/capture", "m;messaging:read,messaging:manage");
        var item = Assert.Single(inbox.GetProperty("items").EnumerateArray());
        Assert.Equal("code 123", Str(item, "text"));
        Assert.Equal(HttpStatusCode.NoContent, (await h.SendAsync(HttpMethod.Delete, $"{Admin}/capture", user: "m;messaging:manage")).StatusCode);
        Assert.Equal(0, (await h.GetAsync($"{Admin}/capture", "r;messaging:read")).Body.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task TheWebhookProvider_PostsASignedJson_AndMapsErrors()
    {
        var handler = new RecordingHandler((r, _) => RecordingHandler.Json(HttpStatusCode.OK, "{}"));
        await using var h = await MessagingTestHost.StartAsync(sqlite, o => o.HttpHandler = () => handler);
        await h.PostAsync($"{Admin}/providers", new { id = "hook", type = "webhook", channels = new[] { "chat" }, priority = 1, enabled = true, settings = new { url = "https://hooks.example.com/x", secret = "s3cret" } }, "adm;messaging:admin");
        var (_, sent) = await h.PostAsync($"{Admin}/send", new { channel = "chat", to = new[] { "room-1" }, text = "deployed" });
        await h.Tick();
        Assert.Equal("sent", Str(await h.MessageAsync(Str(sent, "id")), "status"));
        var call = Assert.Single(handler.Calls);
        Assert.Equal("https://hooks.example.com/x", call.Request.RequestUri!.ToString());
        Assert.Contains("deployed", call.Body);
        Assert.True(call.Request.Headers.Contains("X-Qcli-Signature"));
        var (ok, error) = await h.PostAsync($"{Admin}/providers/hook/test", null, "adm;messaging:admin");
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.True(error.GetProperty("ok").GetBoolean());
    }
}

public sealed class MessagingTemplatesApiInMemoryTests() : MessagingTemplatesApiTests(false);

public sealed class MessagingTemplatesApiSqliteTests() : MessagingTemplatesApiTests(true);
