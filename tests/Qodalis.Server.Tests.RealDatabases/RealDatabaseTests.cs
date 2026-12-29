using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Audit.EfCore;
using Qodalis.Server.Plugin.Content;
using Qodalis.Server.Plugin.Content.EfCore;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Messaging.EfCore;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Reports.EfCore;
using Qodalis.Server.Tests;

namespace Qodalis.Server.Tests.RealDatabases;

/// <summary>A fact that runs only when its connection string is in the environment (a throwaway database of the right kind).</summary>
public sealed class RealDbFactAttribute : FactAttribute
{
    public RealDbFactAttribute(string environmentVariable)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(environmentVariable))) Skip = $"set {environmentVariable} to a throwaway database to run this";
    }
}

/// <summary>
/// The content, messaging, audit and reports stores on real servers: PostgreSQL 17 (<c>QD_TEST_PG</c>), MySQL 8 (<c>QD_TEST_MYSQL</c>) and SQL Server 2022
/// (<c>QD_TEST_MSSQL</c>), each a connection string. Every run uses its own table prefix. Without the variables the tests are skipped.
/// </summary>
public class RealDatabaseTests
{
    private static string Prefix() => "T" + Guid.NewGuid().ToString("N")[..8];

    private static Action<DbContextOptionsBuilder> Use(string kind, string connection) => kind switch
    {
        "pg" => o => o.UseNpgsql(connection),
        "mysql" => o => o.UseMySQL(connection),
        _ => o => o.UseSqlServer(connection),
    };

    private static string Connection(string variable) => Environment.GetEnvironmentVariable(variable)!;

    private static async Task ContentAsync(string kind, string variable)
    {
        var prefix = Prefix();
        await using var h = await Qodalis.Server.Tests.ContentTestHost.StartAsync(sqlite: false, qd: c => c.AddContentEfCore(Use(kind, Connection(variable)), o => o.TablePrefix = prefix));
        const string Admin = Qodalis.Server.Tests.ContentTestHost.Admin;
        // the tables and every index exist (index creation failures are errors now, not silence)
        var one = await h.CreateAsync(new { title = "One", kind = "link", sourceUrl = "https://x.example/Path" });
        var two = await h.CreateAsync(new { title = "Two", kind = "link", sourceUrl = "https://x.example/path" });
        Assert.NotEqual(Qodalis.Server.Tests.ContentTestHost.Str(one, "id"), Qodalis.Server.Tests.ContentTestHost.Str(two, "id")); // /Path and /path are different links
        Assert.Equal(HttpStatusCode.Conflict, (await h.PostAsync($"{Admin}/articles", new { title = "Dup", kind = "link", sourceUrl = "https://x.example/Path" })).Status);
        await using (var db = await h.Host.Services.GetRequiredService<IDbContextFactory<ContentDbContext>>().CreateDbContextAsync())
            Assert.Empty(await QdEfStoreSchema.EnsureIndexesAsync(db));

        // the longest values the spec allows are stored
        var long700 = "https://example.com/" + new string('a', 700 - 20);
        var big = await h.PostAsync($"{Admin}/articles", new { title = new string((char)116, 500), kind = "link", sourceUrl = long700, coverUrl = long700 });
        Assert.True(big.Status == HttpStatusCode.Created, big.Body.GetRawText());

        // concurrent writers: one wins, the rest are conflicts, never errors
        var id = Qodalis.Server.Tests.ContentTestHost.Str(await h.CreateAsync(new { title = "Race", body = "start" }), "id");
        var puts = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => h.PutAsync($"{Admin}/articles/{id}", new { body = $"edit {i}", revision = 1 })));
        Assert.True(puts.Count(p => p.Status == HttpStatusCode.OK) <= 1); // a deadlock between writers is a conflict too, so possibly none
        Assert.All(puts.Where(p => p.Status != HttpStatusCode.OK), p => Assert.Equal(HttpStatusCode.Conflict, p.Status));

        // writers without a revision: each answer is a 200 or a 409, never a 500, and some write always commits (a deadlock is retried inside the store)
        var racers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => h.PutAsync($"{Admin}/articles/{id}", new { body = $"racer {i}" })));
        Assert.All(racers, p => Assert.True(p.Status is HttpStatusCode.OK or HttpStatusCode.Conflict, p.Status.ToString()));
        Assert.True(racers.Any(p => p.Status == HttpStatusCode.OK), string.Join(" | ", racers.Select(p => $"{(int)p.Status} {p.Body.GetRawText()}")) + " FINAL " + (await h.GetAsync($"{Admin}/articles/{id}")).Body.GetProperty("body").GetString());
        var final = (await h.GetAsync($"{Admin}/articles/{id}")).Body;
        Assert.StartsWith("racer ", Qodalis.Server.Tests.ContentTestHost.Str(final, "body"));

        // atomic reports
        await h.PutAsync($"{Admin}/settings", new { reportThreshold = 100 });
        await h.PublishedAsync("Post");
        var comment = Qodalis.Server.Tests.ContentTestHost.Str((await h.PostAsync($"{Qodalis.Server.Tests.ContentTestHost.Public}/articles/post/comments", new { body = "hello" }, "mod;comments:moderate")).Body, "id");
        var reports = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => h.PostAsync($"{Qodalis.Server.Tests.ContentTestHost.Public}/comments/{comment}/report", new { reason = "rude" }, $"u{i};commands:execute")));
        Assert.All(reports, r => Assert.Equal(HttpStatusCode.NoContent, r.Status));
        Assert.Equal(10, (await h.GetAsync($"{Admin}/comments?status=approved")).Body.GetProperty("items").EnumerateArray().Single(c => Qodalis.Server.Tests.ContentTestHost.Str(c, "id") == comment).GetProperty("reportCount").GetInt32());

        // tags are lowercase and found in any case
        await h.CreateAsync(new { title = "Tagged", tags = new[] { "Rates" }, terms = new Dictionary<string, string[]> { ["Currencies"] = ["EUR"] } });
        Assert.Equal(1, (await h.GetAsync($"{Admin}/articles?tag=RATES")).Body.GetProperty("total").GetInt32());
        Assert.Equal(1, (await h.GetAsync($"{Admin}/articles?taxonomy.currencies=eur")).Body.GetProperty("total").GetInt32());
    }

    private static async Task MessagingAsync(string kind, string variable)
    {
        var prefix = Prefix();
        await using var h = await Qodalis.Server.Tests.MessagingTestHost.StartAsync(sqlite: false, qd: c => c.AddMessagingEfCore(Use(kind, Connection(variable)), o => o.TablePrefix = prefix));
        var (id, status) = await h.SendEmailAsync(new { idempotencyKey = "k1", tags = new[] { "a" } });
        Assert.Equal("queued", status);
        Assert.Equal((id, status), await h.SendEmailAsync(new { idempotencyKey = "k1" }));
        Assert.Equal(1, await h.Tick());
        Assert.Equal("sent", Qodalis.Server.Tests.MessagingTestHost.Str(await h.MessageAsync(id), "status"));
        // claims are conditional updates: one winner
        var (second, _) = await h.SendEmailAsync(to: "b@example.com");
        var claims = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => h.Store.ClaimAsync(second, h.Time.GetUtcNow())));
        Assert.Equal(1, claims.Count(c => c));
        // a lease: only the holder's write counts, and an expired lease is requeued
        var (third, _) = await h.SendEmailAsync(to: "c@example.com");
        Assert.True(await h.Store.ClaimAsync(third, h.Time.GetUtcNow(), true, "tok-a", h.Time.GetUtcNow().AddMinutes(5)));
        var row = await h.Store.GetMessageAsync(third) ?? throw new InvalidOperationException();
        row.Status = "sent";
        Assert.False(await h.Store.UpdateMessageAsync(row, null, new Qodalis.Server.Plugin.Messaging.WriteGuard("tok-other")));
        Assert.True(await h.Store.UpdateMessageAsync(row, null, new Qodalis.Server.Plugin.Messaging.WriteGuard("tok-a")));
        // a concurrent send with one idempotency key is one message
        var keyed = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => h.PostAsync($"{Qodalis.Server.Tests.MessagingTestHost.Admin}/send", new { channel = "email", to = new[] { "k@example.com" }, subject = "s", text = "x", idempotencyKey = "Race-Key" })));
        Assert.All(keyed, r => Assert.Equal(System.Net.HttpStatusCode.Accepted, r.Status));
        Assert.Single(keyed.Select(r => Qodalis.Server.Tests.MessagingTestHost.Str(r.Body, "id")).Distinct());
        await using var db = await h.Host.Services.GetRequiredService<IDbContextFactory<MessagingDbContext>>().CreateDbContextAsync();
        Assert.Empty(await QdEfStoreSchema.EnsureIndexesAsync(db));
        // a case-sensitive address column: suppressions of Ana@x and ana@x are one (addresses are lowercased) and the list works
        await h.PostAsync($"{Qodalis.Server.Tests.MessagingTestHost.Admin}/suppressions", new { channel = "email", address = "Ana@Example.com" }, $"a;{Qodalis.Server.Tests.MessagingTestHost.All}");
        Assert.Equal("suppressed", Qodalis.Server.Tests.MessagingTestHost.Str((await h.PostAsync($"{Qodalis.Server.Tests.MessagingTestHost.Admin}/send", new { channel = "email", to = new[] { "ana@example.com" }, subject = "s", text = "x" })).Body, "status"));
        // attachments: binary content (every byte value) round-trips, the record lists name, type and size, and the content goes with the message
        h.Primary.Attachments = true;
        var binary = Enumerable.Range(0, 1024).Select(i => (byte)i).ToArray();
        var withFile = await h.Messaging.SendAsync(new SendInput { Channel = "email", To = ["f@example.com"], Subject = "s", Text = "x", Attachments = [new AttachmentInput { Name = "a.bin", ContentType = "application/x-bin", Content = binary }] });
        Assert.Equal(new AttachmentInfo("a.bin", "application/x-bin", 1024), Assert.Single((await h.Store.GetMessageAsync(withFile.Id))!.Attachments));
        Assert.Equal(binary, Assert.Single(await h.Store.GetAttachmentsAsync(withFile.Id)).Content);
        await h.Tick();
        Assert.Equal(binary, h.Primary.Sent.Last().Attachments![0].Content);
        h.Time.Advance(TimeSpan.FromDays(100));
        await h.Messaging.CleanupAsync();
        Assert.Empty(await h.Store.GetAttachmentsAsync(withFile.Id));
    }

    /// <summary>The audit statistics: the bucket GROUP BY (an integer division of the timestamp), the per-event and per-actor counts, the first and last entry.</summary>
    private static async Task AuditStatsAsync(string kind, string variable)
    {
        var prefix = Prefix();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddEfCoreAuditStore(Use(kind, Connection(variable)), o => o.TablePrefix = prefix));
        await using var sp = services.BuildServiceProvider();
        var store = sp.GetRequiredService<IAuditStore>();
        var ev = prefix + "_login";
        // 10 entries a second apart from t = 1_000_000 ms: 6 by "root", 4 by "ana"; every other one is a "<prefix>_other"
        for (var i = 0; i < 10; i++)
            await store.LogAsync(new AuditEntry { Event = i % 2 == 0 ? ev : prefix + "_other", Username = "u" + i, Actor = i < 6 ? "root" : "ana", Timestamp = 1_000_000 + i * 1000L });
        var from = DateTimeOffset.FromUnixTimeMilliseconds(1_000_000);
        var options = new AuditQueryOptions { From = from, To = from.AddMilliseconds(10_000), Q = prefix.ToLowerInvariant() };
        // the entries carry the prefix in their event: the filter picks this run's rows
        var stats = await store.GetStatisticsAsync(options, 2500, 4);
        Assert.Equal(10, stats.Total);
        Assert.Equal([3, 2, 3, 2], stats.Counts); // [0,2.5s): 0,1,2  [2.5,5): 3,4  [5,7.5): 5,6,7  [7.5,10): 8,9
        Assert.Equal(1_000_000, stats.Oldest);
        Assert.Equal(1_009_000, stats.Newest);
        Assert.Equal(2, stats.Actors);
        Assert.Equal(("root", 6), (stats.ByActor[0].Actor, stats.ByActor[0].Count));
        Assert.Equal(5, stats.ByEvent.Single(e => e.Event == ev).Count);
        Assert.Equal(2, stats.BucketEvents[0].Single(e => e.Event == ev).Count);
        Assert.Equal(1, stats.BucketEvents[0].Single(e => e.Event == prefix + "_other").Count);
        // the last bucket takes what is left of the range (a width that does not divide it)
        var uneven = await store.GetStatisticsAsync(options, 3000, 3);
        Assert.Equal([3, 3, 4], uneven.Counts);
        Assert.Equal(10, await store.CountAsync(options));
    }

    [RealDbFact("QD_TEST_PG")]
    public Task AuditStats_OnPostgres() => AuditStatsAsync("pg", "QD_TEST_PG");

    [RealDbFact("QD_TEST_MYSQL")]
    public Task AuditStats_OnMySql() => AuditStatsAsync("mysql", "QD_TEST_MYSQL");

    [RealDbFact("QD_TEST_MSSQL")]
    public Task AuditStats_OnSqlServer() => AuditStatsAsync("mssql", "QD_TEST_MSSQL");

    /// <summary>The reports store's contract (shared with the in-memory and SQLite runs), each case on its own tables (a prefix per case; the throwaway database keeps them, as the other tests do).</summary>
    private static async Task ReportsAsync(string kind, string variable)
    {
        foreach (var name in ReportsStoreContract.Cases.Keys)
        {
            var prefix = Prefix();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddControllers().AddQd(qd => qd.AddReportsEfCore(Use(kind, Connection(variable)), o => o.TablePrefix = prefix));
            await using var sp = services.BuildServiceProvider();
            try
            {
                await ReportsStoreContract.RunAsync(name, sp.GetRequiredService<IReportsStore>());
            }
            catch (Exception ex)
            {
                throw new Exception($"reports contract case {name} on {kind}: {ex.Message}", ex);
            }
        }
    }

    [RealDbFact("QD_TEST_PG")]
    public Task Content_OnPostgres() => ContentAsync("pg", "QD_TEST_PG");

    [RealDbFact("QD_TEST_MYSQL")]
    public Task Content_OnMySql() => ContentAsync("mysql", "QD_TEST_MYSQL");

    [RealDbFact("QD_TEST_MSSQL")]
    public Task Content_OnSqlServer() => ContentAsync("mssql", "QD_TEST_MSSQL");

    [RealDbFact("QD_TEST_PG")]
    public Task Messaging_OnPostgres() => MessagingAsync("pg", "QD_TEST_PG");

    [RealDbFact("QD_TEST_MYSQL")]
    public Task Messaging_OnMySql() => MessagingAsync("mysql", "QD_TEST_MYSQL");

    [RealDbFact("QD_TEST_MSSQL")]
    public Task Messaging_OnSqlServer() => MessagingAsync("mssql", "QD_TEST_MSSQL");

    [RealDbFact("QD_TEST_PG")]
    public Task Reports_OnPostgres() => ReportsAsync("pg", "QD_TEST_PG");

    [RealDbFact("QD_TEST_MYSQL")]
    public Task Reports_OnMySql() => ReportsAsync("mysql", "QD_TEST_MYSQL");

    [RealDbFact("QD_TEST_MSSQL")]
    public Task Reports_OnSqlServer() => ReportsAsync("mssql", "QD_TEST_MSSQL");
}

/// <summary>The rename of 3.0.0's tables when several copies of the server start together, on the real databases.</summary>
public class RealUpgradeStartsTests
{
    [RealDbFact("QD_TEST_PG")]
    public async Task SeveralStartsAtOnce_AllSucceed_OnPostgres()
    {
        var connection = Environment.GetEnvironmentVariable("QD_TEST_PG")!;
        await using var admin = new Npgsql.NpgsqlConnection(connection);
        await admin.OpenAsync();
        async Task Sql(string statement)
        {
            await using var command = admin.CreateCommand();
            command.CommandText = statement;
            await command.ExecuteNonQueryAsync();
        }
        async Task<long> Count(string table)
        {
            await using var command = admin.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM \"{table}\"";
            return (long)(await command.ExecuteScalarAsync())!;
        }
        async Task<IReadOnlyList<string>> Old()
        {
            await using var command = admin.CreateCommand();
            command.CommandText = "SELECT table_name FROM information_schema.tables WHERE table_schema = current_schema() AND table_name LIKE 'Qcli%'";
            var names = new List<string>();
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            return names;
        }
        await Sql("DROP SCHEMA public CASCADE; CREATE SCHEMA public");

        var (errors, oldTables) = await Qodalis.Server.Tests.Upgrade.UpgradeTwoStartsTests.RunAsync(
            () => new DbContextOptionsBuilder<Qodalis.Server.Plugin.Events.EfCore.EventsDbContext>().UseNpgsql(connection), Sql, Count, Old, 4);
        Assert.Empty(errors);
        Assert.Empty(oldTables);
    }
}
