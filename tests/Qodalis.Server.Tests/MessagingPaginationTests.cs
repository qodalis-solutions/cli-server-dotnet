using System.Net;
using Qodalis.Server.Plugin.Messaging;
using static Qodalis.Server.Tests.MessagingTestHost;

namespace Qodalis.Server.Tests;

/// <summary>Every list of the messaging plugin takes page (from 1) and size (1..100, default 20) and answers { items, total }.</summary>
public abstract class MessagingPaginationTests(bool sqlite)
{
    private static async Task CheckPagedAsync(MessagingTestHost h, string url, int total)
    {
        var user = $"a;{All}";
        string Url(string query) => $"{url}{(url.Contains('?') ? '&' : '?')}{query}";
        var (_, first) = await h.GetAsync(Url("size=2"), user);
        Assert.Equal(total, first.GetProperty("total").GetInt32());
        Assert.Equal(Math.Min(2, total), first.GetProperty("items").GetArrayLength());
        var lastPage = (total + 1) / 2;
        var (_, last) = await h.GetAsync(Url($"page={lastPage}&size=2"), user);
        Assert.Equal(total - (lastPage - 1) * 2, last.GetProperty("items").GetArrayLength());
        var (_, beyond) = await h.GetAsync(Url($"page={lastPage + 1}&size=2"), user);
        Assert.Equal(0, beyond.GetProperty("items").GetArrayLength());
        Assert.Equal(total, beyond.GetProperty("total").GetInt32());
        var (_, all) = await h.GetAsync(url, user);
        Assert.Equal(Math.Min(total, 20), all.GetProperty("items").GetArrayLength());
        foreach (var bad in new[] { "size=0", "size=101", "size=x", "page=0", "page=-3" })
            Assert.Equal(HttpStatusCode.BadRequest, (await h.GetAsync(Url(bad), user)).Status);
        Assert.Equal(HttpStatusCode.OK, (await h.GetAsync(Url("size=100"), user)).Status);
    }

    [Fact]
    public async Task EveryList_IsPaged_WithTotalLastPageAndSizeBounds()
    {
        await using var h = await MessagingTestHost.StartAsync(sqlite, o =>
        {
            o.AddTemplate(new TemplateDefault("t.one", "email", "text one", "en", "One"));
            o.AddTemplate(new TemplateDefault("t.two", "email", "text two", "en", "Two"));
            o.AddTemplate(new TemplateDefault("t.three", "email", "text three", "en", "Three"));
        });
        for (var i = 0; i < 5; i++) await h.SendEmailAsync(to: $"p{i}@example.com");
        for (var i = 0; i < 3; i++) await h.PostAsync($"{Admin}/providers", new { id = $"cap{i}", type = "capture", channels = new[] { "sms" }, priority = 50 + i, enabled = true }, $"a;{All}");
        for (var i = 0; i < 5; i++) await h.PostAsync($"{Admin}/suppressions", new { channel = "email", address = $"s{i}@example.com" }, $"a;{All}");
        for (var i = 0; i < 3; i++) await h.PostAsync($"{Admin}/send", new { channel = "sms", to = new[] { $"+4070000000{i}" }, text = "x" });
        await h.Tick();

        await CheckPagedAsync(h, $"{Admin}/messages", 8);
        await CheckPagedAsync(h, $"{Admin}/templates", 3);
        await CheckPagedAsync(h, $"{Admin}/providers", 5); // two in code, three stored
        await CheckPagedAsync(h, $"{Admin}/suppressions", 5);
        await CheckPagedAsync(h, $"{Admin}/capture", 3);
    }
}

public sealed class MessagingPaginationInMemoryTests() : MessagingPaginationTests(false);

public sealed class MessagingPaginationSqliteTests() : MessagingPaginationTests(true);
