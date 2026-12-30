using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Messaging.EfCore;
using static Qodalis.Server.Tests.MessagingTestHost;

namespace Qodalis.Server.Tests;

/// <summary>A host's own context (RateBell's): the messaging entities mapped into it, its migrations create the tables.</summary>
public sealed class MessagingHostDbContext(DbContextOptions<MessagingHostDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQdMessaging();
}

public sealed class MessagingEfCoreTests : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"qd-messaging-ef-{Guid.NewGuid():N}.db");

    private string ConnectionString => $"Data Source={_file}";

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_file);
        return Task.CompletedTask;
    }

    private List<string> Tables()
    {
        using var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private static readonly string[] SpecTables =
    [
        "QdMessageAttachments", "QdMessageCapture", "QdMessageEvents", "QdMessageProviders", "QdMessageRecipients", "QdMessageSuppressions", "QdMessageTemplates", "QdMessages",
    ];

    [Fact]
    public async Task TheStoreCreatesTheTablesOfTheSpec_OnFirstUse()
    {
        await using var h = await MessagingTestHost.StartAsync(sqlite: true);
        await h.SendEmailAsync();
        Assert.IsType<EfCoreMessagingStore<MessagingDbContext>>(h.Store);
        await using var db = await h.Host.Services.GetRequiredService<IDbContextFactory<MessagingDbContext>>().CreateDbContextAsync();
        Assert.Equal(SpecTables.Order(StringComparer.Ordinal), db.Model.GetEntityTypes().Select(e => e.GetTableName()).Order(StringComparer.Ordinal));
        Assert.Equal(
            new[] { "Id", "Channel", "To", "UserId", "Subject", "Text", "Html", "Template", "Data", "Language", "Category", "Tags", "Priority", "SendAt", "IdempotencyKey", "ProviderForced", "Provider",
                "ProviderMessageId", "Status", "Attempts", "ProviderAttempts", "NextAttemptAt", "Error", "Attachments", "CreatedAt", "UpdatedAt", "CreatedBy", "ClaimToken", "LeaseUntil" }.Order(StringComparer.Ordinal),
            db.Model.FindEntityType(typeof(MessageEntity))!.GetProperties().Select(p => p.GetColumnName()).Order(StringComparer.Ordinal));
        Assert.Equal(["Address", "Channel", "CreatedAt", "MessageId"], db.Model.FindEntityType(typeof(MessageRecipientEntity))!.GetProperties().Select(p => p.GetColumnName()).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ADataSurvivesARestart_AndProvidersAreEncryptedAtRest()
    {
        var path = Path.Combine(Path.GetTempPath(), $"qd-messaging-restart-{Guid.NewGuid():N}.db");
        try
        {
            string id;
            await using (var h = await MessagingTestHost.StartAsync(sqlite: false, qd: c => c.AddMessagingEfCore(db => db.UseSqlite($"Data Source={path}"))))
            {
                id = (await h.SendEmailAsync(new { tags = new[] { "keep" } })).Id;
                await h.PostAsync($"{Admin}/providers", new { id = "hook", type = "webhook", channels = new[] { "chat" }, priority = 1, enabled = true, settings = new { url = "https://hooks.example.com/x", secret = "s3cret" } }, $"a;{All}");
                await h.PutAsync($"{Admin}/templates/t/email/en", new { subject = "s", text = "x" }, $"a;{All}");
                await h.Tick();
            }
            await using var again = await MessagingTestHost.StartAsync(sqlite: false, qd: c => c.AddMessagingEfCore(db => db.UseSqlite($"Data Source={path}")));
            Assert.Equal("sent", Str(await again.MessageAsync(id), "status"));
            var provider = (await again.Store.ListProvidersAsync()).Single(p => p.Id == "hook");
            Assert.DoesNotContain("s3cret", provider.Settings.ToJsonString());
            Assert.Equal(HttpStatusCode.OK, (await again.GetAsync($"{Admin}/templates/t/email/en", $"a;{All}")).Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    private async Task<IHost> StartHostContextAsync(bool migrate = true)
    {
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(services =>
            {
                services.AddDbContext<MessagingHostDbContext>(o => o.UseSqlite(ConnectionString));
                services.AddControllers().AddQd(qd => qd.AddMessaging(o => o.DevProvider = "capture").AddMessagingEfCore<MessagingHostDbContext>());
            });
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        if (migrate)
        {
            using var scope = host.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<MessagingHostDbContext>().Database.EnsureCreatedAsync();
        }
        return host;
    }

    [Fact]
    public async Task AHostsOwnContext_HoldsTheTables_UnderTheNamesOfTheSpec()
    {
        using var host = await StartHostContextAsync();
        Assert.Equal(SpecTables.Order(StringComparer.Ordinal).ToList(), Tables());
        var client = host.GetTestClient();
        var sent = await client.PostAsync($"{Admin}/send", new StringContent("""{"channel":"email","to":["a@b.co"],"subject":"s","text":"x"}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, sent.StatusCode);
        Assert.Equal(1, await CountAsync(host, c => c.Set<MessageEntity>().CountAsync()));
        Assert.Equal(1, await CountAsync(host, c => c.Set<MessageRecipientEntity>().CountAsync()));
        Assert.True(await CountAsync(host, c => c.Set<MessageEventEntity>().CountAsync()) >= 1); // the worker may already have sent it
    }

    private static async Task<int> CountAsync(IHost host, Func<MessagingHostDbContext, Task<int>> count)
    {
        using var scope = host.Services.CreateScope();
        return await count(scope.ServiceProvider.GetRequiredService<MessagingHostDbContext>());
    }

    [Fact]
    public async Task TheHostsContextIsNotCreatedBehindItsBack()
    {
        using var host = await StartHostContextAsync(migrate: false);
        var client = host.GetTestClient();
        // the unexpected error under /api is the generic 500 (the detail is only logged)
        Assert.Equal(System.Net.HttpStatusCode.InternalServerError, (await client.GetAsync($"{Admin}/stats")).StatusCode);
        Assert.Empty(Tables());
    }
}
