using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Qodalis.Server.Abstractions.Cache;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Abstractions.Notifications;
using Qodalis.Server.Cache;
using Qodalis.Server.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Notifications;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Tasks.EfCore;
using Qodalis.Server.Plugin.Users;
using Qodalis.Server.Plugins;
using static Qodalis.Server.Tests.TasksTestSupport;

namespace Qodalis.Server.Tests;

/// <summary>The fixes of the review of the .NET tasks plugin that are not store details: the gate, the cache's privacy, the zone, the commands, the reminders, the query parameters.</summary>
public sealed class TasksReviewFixesTests
{
    // ---- H1: the route gate

    [Fact]
    public async Task OnAProtectedServer_AnAccountWithTasksAdminAlone_IsServed_AndOneWithNeitherGetsThePluginsOwn403Body()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann").Add("boss", [], ["tasks:admin"]).Add("nobody", [], []).Add("scoped", [], ["commands:execute"]),
            qd: c => c.ServerOptions.RequireAuthentication = true);
        await h.ProjectAsync("PR", "ann", isPrivate: true);
        await h.TaskAsync("PR", "Secret", "ann");
        // a private project and a public one, a read and a write: the administrator is served everywhere
        Assert.Equal(200, (await h.Get("/projects", "boss")).Code);
        Assert.Equal(200, (await h.Get("/projects/PR", "boss")).Code);
        Assert.Equal(200, (await h.Get("/tasks/PR-1", "boss")).Code);
        Assert.Equal(201, (await h.Post("/tasks", new { project = "PR", title = "From the admin" }, "boss")).Code);
        Assert.Equal(200, (await h.Get("/my-work", "boss")).Code);
        // without either permission: the service's body, not the gate's `permission denied`
        foreach (var who in new[] { "nobody", "scoped" })
        {
            var refused = await h.Get("/projects", who);
            Assert.Equal(403, refused.Code);
            Assert.Equal("{\"error\":\"forbidden\",\"message\":\"requires tasks:use\",\"permission\":\"tasks:use\"}", refused.Body!.ToJsonString());
        }
        // not signed in: the server's own 401
        Assert.Equal(401, (await h.SendAsync(HttpMethod.Get, "/projects", null)).Code);
    }

    // ---- M2: the order is binary on every path, whatever the model says

    private sealed class HostTasksContext(DbContextOptions<HostTasksContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQdTasks();
    }

    private sealed class HostTasksContextWithProvider(DbContextOptions<HostTasksContextWithProvider> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyQdTasks(Database);
    }

    [Fact]
    public void TheStoresQueriesCarryTheBinaryCollation_AHostModelThatForgotItIsStillOrderedByCodeUnit()
    {
        using var plain = new HostTasksContext(new DbContextOptionsBuilder<HostTasksContext>().UseNpgsql("Host=localhost;Database=x").Options);
        // the host's model: no collation on the column (the README's plain ApplyQdTasks())
        Assert.Null(plain.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(TasksTaskEntity))!.FindProperty(nameof(TasksTaskEntity.Rank))!.GetCollation());
        var column = plain.Set<TasksTaskEntity>().Where(t => t.StatusId == "s");
        var order = EfCoreTasksStore<HostTasksContext>.ByRank(column, "C").ToQueryString();
        Assert.Contains("COLLATE \"C\"", order);
        var last = EfCoreTasksStore<HostTasksContext>.ByRank(column, "C", descending: true).ToQueryString();
        Assert.Contains("COLLATE \"C\" DESC", last);
        var after = EfCoreTasksStore<HostTasksContext>.Beyond(column, "C", new Anchor("t1", "B0"), after: true).ToQueryString();
        Assert.Contains("COLLATE \"C\"", after);
        // SQLite compares by code unit: no collation in the SQL
        Assert.DoesNotContain("COLLATE", EfCoreTasksStore<HostTasksContext>.ByRank(column, null).ToQueryString());
        // with the provider given to the model, the column itself is binary (the index can serve the order)
        using var withProvider = new HostTasksContextWithProvider(new DbContextOptionsBuilder<HostTasksContextWithProvider>().UseNpgsql("Host=localhost;Database=x").Options);
        Assert.Equal("C", withProvider.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(TasksTaskEntity))!.FindProperty(nameof(TasksTaskEntity.Rank))!.GetCollation());
    }

    // ---- Low 1: retry, and the unique violation of a label is name_taken

    private sealed class FakeSqlServerError(int number) : Exception("deadlock victim")
    {
        public int Number { get; } = number;
    }

    private sealed class FakePostgresError(string sqlState) : Exception("could not serialize")
    {
        public string SqlState { get; } = sqlState;
    }

    [Fact]
    public void ADeadlockIsRecognisedByTheProvidersCode_AtAnyDepth()
    {
        Assert.True(EfCoreTasksStore<TasksDbContext>.IsDeadlock(new FakeSqlServerError(1205)));
        Assert.True(EfCoreTasksStore<TasksDbContext>.IsDeadlock(new FakeSqlServerError(1213)));
        Assert.True(EfCoreTasksStore<TasksDbContext>.IsDeadlock(new FakePostgresError("40P01")));
        Assert.True(EfCoreTasksStore<TasksDbContext>.IsDeadlock(new FakePostgresError("40001")));
        Assert.True(EfCoreTasksStore<TasksDbContext>.IsDeadlock(new InvalidOperationException("outer", new FakePostgresError("40P01"))));
        Assert.False(EfCoreTasksStore<TasksDbContext>.IsDeadlock(new FakeSqlServerError(547)));
        Assert.False(EfCoreTasksStore<TasksDbContext>.IsDeadlock(new FakePostgresError("23505")));
        Assert.False(EfCoreTasksStore<TasksDbContext>.IsDeadlock(new InvalidOperationException("plain")));
    }

    [Fact]
    public async Task ADeadlockedWriteIsRunAgain_ThreeAttemptsInAll_AnyOtherErrorAtOnce()
    {
        var attempts = 0;
        var result = await EfCoreTasksStore<TasksDbContext>.RetryAsync(() => ++attempts < 3 ? throw new FakeSqlServerError(1205) : Task.FromResult(attempts));
        Assert.Equal((3, 3), (result, attempts));
        attempts = 0;
        var error = await Assert.ThrowsAsync<FakePostgresError>(() => EfCoreTasksStore<TasksDbContext>.RetryAsync<int>(() => { attempts++; throw new FakePostgresError("40P01"); }));
        Assert.Equal(("40P01", 3), (error.SqlState, attempts));
        attempts = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => EfCoreTasksStore<TasksDbContext>.RetryAsync<int>(() => { attempts++; throw new InvalidOperationException("not a deadlock"); }));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task TwoCreatesOfOneLabelAtTheSameMoment_TheSecondIs409NameTaken_NotA500()
    {
        var file = Path.Combine(Path.GetTempPath(), $"qd-tasks-labels-{Guid.NewGuid():N}.db");
        var recorder = new SqlRecorder();
        try
        {
            await using (var h = await TasksApiHost.StartAsync(d => d.Add("ann"), qd: c => c.AddTasksEfCore(o => o.UseSqlite($"Data Source={file}").AddInterceptors(recorder))))
            {
                await h.ProjectAsync("RB", "ann");
                Assert.Equal(201, (await h.Post("/projects/RB/labels", new { name = "bug" }, "ann")).Code);
                Assert.Equal(201, (await h.Post("/projects/RB/labels", new { name = "ui" }, "ann")).Code);
                // the existence check of the service misses the label the other request has just made (it reads nothing): the unique key is the arbiter
                recorder.Blind = sql => sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && sql.Contains("QdTasksLabels");
                var again = await h.Post("/projects/RB/labels", new { name = "bug" }, "ann");
                Assert.Equal((409, "name_taken"), (again.Code, again.Error));
                recorder.Blind = null;
                Assert.Equal(2, (await h.Get("/projects/RB/labels", "ann"))["items"]!.AsArray().Count);
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var f in new[] { file, file + "-wal", file + "-shm" }) if (File.Exists(f)) File.Delete(f);
        }
    }

    // ---- Low 4: a command turns any error into an error line

    [Fact]
    public async Task ACommand_TurnsAnyExceptionIntoAnErrorLineAndExitCode1_NotOnlyTheKnownKinds()
    {
        var (store, control) = TasksStoreProxy.Wrap(new InMemoryTasksStore());
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"), t => t.UseStore(store));
        await h.ProjectAsync("RB", "ann");
        control.Before = name => name == "ListTasksAsync" ? throw new TimeoutException("the database timed out") : Task.CompletedTask;
        var r = await RunAsync(h, "ann", "todo ls");
        Assert.Equal((1, "Error: the database timed out"), (r.ExitCode, r.Text));
        control.Before = name => name == "ListTasksAsync" ? throw new KeyNotFoundException("the project was deleted meanwhile") : Task.CompletedTask;
        Assert.Equal((1, "Error: the project was deleted meanwhile"), ((await RunAsync(h, "ann", "todo ls")).ExitCode, (await RunAsync(h, "ann", "todo ls")).Text));
    }

    // ---- Low 5: the time zone

    [Fact]
    public void ATimeZoneThatIsNotOne_IsRefusedInCode_NotTurnedIntoUtcSilently()
    {
        Assert.Throws<ArgumentException>(() => new QdTasksBuilder().SetTimeZone("Bad/Zone"));
        Assert.NotNull(new QdTasksBuilder().SetTimeZone("Europe/Chisinau"));
        Assert.NotNull(new QdTasksBuilder().SetTimeZone(null));
        Assert.NotNull(new QdTasksBuilder().SetTimeZone(""));
    }

    [Fact]
    public void TheServersOwnZoneIsTheObjectThePlatformGave_AndAJobIsRegisteredOnlyWithANameThePlatformKnows()
    {
        var now = new DateTimeOffset(2026, 12, 26, 22, 30, 0, TimeSpan.Zero);
        var wall = TimeZoneInfo.ConvertTimeFromUtc(now.UtcDateTime, TimeZoneInfo.Local);
        Assert.Equal((wall.Year, wall.Month, wall.Day), (TasksWhen.LocalDayOf(now, TimeZoneInfo.Local.Id).Year, TasksWhen.LocalDayOf(now, TimeZoneInfo.Local.Id).Month, TasksWhen.LocalDayOf(now, TimeZoneInfo.Local.Id).Day));
        Assert.Equal("Europe/Chisinau", TasksWhen.JobZone("Europe/Chisinau"));
        Assert.Null(TasksWhen.JobZone("Not/AZone"));
        Assert.Null(TasksWhen.JobZone(""));
        Assert.Null(TasksWhen.JobZone(null));
    }

    // ---- Low 10: small differences from the other servers

    [Fact]
    public async Task ARepeatedQueryParameter_Is400_NotTheFirstValue()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"));
        await h.ProjectAsync("RB", "ann");
        var twice = await h.Get("/tasks?status=a&status=b", "ann");
        Assert.Equal((400, "invalid_field", "status"), (twice.Code, twice.Error, twice["field"]!.GetValue<string>()));
        Assert.Equal(400, (await h.Get("/projects/RB/board/x?page=1&page=2", "ann")).Code);
        Assert.Equal(200, (await h.Get("/tasks?status=a", "ann")).Code);
    }

    [Fact]
    public void AnEmptyExcerptFallsBackToTheTitle_AsAnAbsentOneDoes()
    {
        string Message(string? excerpt) => TasksNotifications.Input("comment", "u1", new NotifyContent("RB-1", "t1", "RB", "Fix the login", "ann", Excerpt: excerpt), "tok").Message;
        Assert.Equal("Fix the login", Message(""));
        Assert.Equal("Fix the login", Message(null));
        Assert.Equal("looks good", Message("looks good"));
    }

    // ---- 11: the cache's privacy through the Cache API

    [Fact]
    public async Task TheCacheListsTheKeysOfTheTasksNamespace_NeverTheirValues()
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"));
        await h.ProjectAsync("SEC", "ann", isPrivate: true);
        await h.TaskAsync("SEC", "A very secret title", "ann");
        await h.Get("/tasks", "ann");
        await h.Get("/projects/SEC/board", "ann");
        var cache = (QdCache)h.Service<IQdCache>();
        var listing = await cache.KeysAsync("tasks", "", 1, 50);
        Assert.NotEmpty(listing.Items);
        Assert.All(listing.Items, k => Assert.True(cache.IsPrivate(k.Key), k.Key));
        // through the HTTP Cache API: the keys are listed, no value (nor a title) is shown
        var keys = await h.Client.GetStringAsync("/api/v1/qd/cache/keys?namespace=tasks");
        Assert.Contains("tasks:", keys);
        Assert.DoesNotContain("A very secret title", keys);
        foreach (var item in listing.Items)
        {
            var entry = await h.Client.GetStringAsync("/api/v1/qd/cache/entry?key=" + Uri.EscapeDataString(item.Key));
            Assert.DoesNotContain("A very secret title", entry);
        }
    }

    // ---- 15, 16: more of the vectors, and the days of a daylight saving change through the store queries

    [Fact]
    public async Task TheListVectors_InvalidSortsAreRefused_TheDefaultSortIsMostRecentlyUpdated_EveryDueFilterIsKnown()
    {
        var lists = TasksVectors.Section("lists");
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann"));
        await h.ProjectAsync("RB", "ann");
        foreach (var bad in lists["invalidSorts"]!.AsArray())
        {
            var reply = await h.Get($"/tasks?sort={Uri.EscapeDataString(bad!.GetValue<string>())}", "ann");
            Assert.True(reply.Code == 400 && reply["field"]?.GetValue<string>() == "sort", $"sort={bad}: {reply.Code}");
        }
        foreach (var due in lists["dueFilters"]!.AsArray()) Assert.Equal(200, (await h.Get($"/tasks?due={due}", "ann")).Code);
        Assert.Equal(400, (await h.Get("/tasks?due=someday", "ann")).Code);
        foreach (var field in lists["sortFields"]!.AsArray())
        {
            Assert.Equal(200, (await h.Get($"/tasks?sort={field}", "ann")).Code);
            Assert.Equal(200, (await h.Get($"/tasks?sort=-{field}", "ann")).Code);
        }
        // default: "-updated"
        Assert.Equal("-updated", lists["defaultSort"]!.GetValue<string>());
        await h.TaskAsync("RB", "First", "ann");
        h.TheClock.Value = h.TheClock.Value.AddMinutes(1);
        await h.TaskAsync("RB", "Second", "ann");
        h.TheClock.Value = h.TheClock.Value.AddMinutes(1);
        await h.Put("/tasks/RB-1", new { title = "First, edited", expectedVersion = 1 }, "ann");
        Assert.Equal(["RB-1", "RB-2"], (await h.Get("/tasks", "ann"))["items"]!.AsArray().Select(t => t!["ref"]!.GetValue<string>()));
        Assert.Equal(["RB-1", "RB-2"], (await h.Get("/tasks?sort=-updated", "ann"))["items"]!.AsArray().Select(t => t!["ref"]!.GetValue<string>()));
        Assert.Equal(["RB-2", "RB-1"], (await h.Get("/tasks?sort=updated", "ann"))["items"]!.AsArray().Select(t => t!["ref"]!.GetValue<string>()));
    }

    // 2026-03-08 is the day New York springs forward (02:00 EST becomes 03:00 EDT at 07:00 UTC), 2026-11-01 the day it falls back (02:00 EDT becomes 01:00 EST at 06:00 UTC)
    [Theory]
    [InlineData("2026-03-08T04:30:00Z", "2026-03-08", "due")]      // 23:30 EST on the 7th: the 8th is tomorrow
    [InlineData("2026-03-08T05:00:00Z", "2026-03-08", "today")]    // 00:00 EST on the 8th
    [InlineData("2026-03-08T07:30:00Z", "2026-03-08", "today")]    // 03:30 EDT, an hour that was skipped
    [InlineData("2026-03-09T03:59:00Z", "2026-03-08", "today")]    // 23:59 EDT on the 8th: still the 8th
    [InlineData("2026-03-09T04:00:00Z", "2026-03-08", "overdue")]  // 00:00 EDT on the 9th
    [InlineData("2026-11-02T04:59:00Z", "2026-11-01", "today")]    // 23:59 EST on the 1st (the day has 25 hours): still the 1st
    [InlineData("2026-11-02T05:00:00Z", "2026-11-01", "overdue")]  // 00:00 EST on the 2nd
    [InlineData("2026-11-01T05:30:00Z", "2026-11-01", "today")]    // 01:30 EDT, the first of the repeated hour
    [InlineData("2026-11-01T11:00:00Z", "2026-11-02", "due")]      // 06:00 EST on the 1st: the 2nd is tomorrow
    public async Task OnADaylightSavingChangeDay_TheDueFiltersAndTheRemindersFollowTheCalendarDayOfTheZone(string now, string dueDay, string expected)
    {
        await using var h = await TasksApiHost.StartAsync(d => d.Add("ann").Add("bob"), t => t.SetTimeZone("America/New_York"), null, DateTimeOffset.Parse(now, System.Globalization.CultureInfo.InvariantCulture));
        await h.ProjectAsync("RB", "ann");
        await h.TaskAsync("RB", "Edge", "ann", new { assignees = new[] { "bob" }, dueAt = dueDay });
        Assert.Equal(expected == "today" ? 1 : 0, (await h.Get("/tasks?due=today", "ann"))["total"]!.GetValue<int>());
        Assert.Equal(expected == "overdue" ? 1 : 0, (await h.Get("/tasks?due=overdue", "ann"))["total"]!.GetValue<int>());
        var result = await h.Tasks.SendDueRemindersAsync();
        Assert.Equal((expected == "due" ? 1 : 0, expected == "overdue" ? 1 : 0), (result.Due, result.Overdue));
    }
}

/// <summary>The tasks plugin from its entry: the settings are read when used, a time zone that is not one is ignored, and the reminders job is registered with the zone.</summary>
[Collection("ServerPlugins")]
public sealed class TasksPluginEntryTests : IAsyncLifetime
{
    private readonly List<IHost> _hosts = [];
    private readonly List<string> _dirs = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }
        foreach (var dir in _dirs)
        {
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    private sealed class Jobs : IQdJobRegistry
    {
        public Dictionary<string, QdJobOptions> Registered { get; } = [];
        public bool IsRegistered(string id) => Registered.ContainsKey(id);
        public string Register(IQdJob job, QdJobOptions options) { Registered[options.Id!] = options; return options.Id!; }
        public bool Unregister(string id) => Registered.Remove(id);
    }

    private async Task<(IHost Host, Jobs Jobs)> StartAsync(object tasksSettings)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"qd-tasks-entry-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        _dirs.Add(dir);
        var jobs = new Jobs();
        var host = await new HostBuilder().ConfigureWebHost(web =>
        {
            web.UseTestServer();
            web.ConfigureServices(s => s.AddControllers().AddQd(qd =>
            {
                qd.ConfigureServerPlugins(o => o.DataDir = dir);
                qd.Services.AddSingleton<IQdJobRegistry>(jobs);
                qd.AddPlugin<UsersPluginEntry>(new { defaultAdminPassword = "root-password-1" });
                qd.AddPlugin<TasksPluginEntry>(tasksSettings);
            }));
            web.Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(e => e.MapControllers());
                app.UseQd();
            });
        }).StartAsyncOrDispose();
        _hosts.Add(host);
        await host.Services.GetRequiredService<QdConfigRegistry>().ReadyAsync();
        return (host, jobs);
    }

    [Fact]
    public async Task TheTimeZoneOfTheEntry_IsTheTasksZone_AndTheRemindersJobIsRegisteredWithIt()
    {
        var (host, jobs) = await StartAsync(new { timeZone = "Europe/Chisinau" });
        Assert.Equal("Europe/Chisinau", host.Services.GetRequiredService<TasksService>().TimeZone);
        Assert.Equal("Europe/Chisinau", jobs.Registered[TasksJobs.RemindersId].TimeZone);
    }

    [Fact]
    public async Task ATimeZoneThatIsNotOne_IsIgnored_TheServersZoneIsUsed_AndTheJobStillRegisters()
    {
        var (host, jobs) = await StartAsync(new { timeZone = "Nope/Zone" });
        var service = host.Services.GetRequiredService<TasksService>();
        Assert.Equal(TasksWhen.ServerTimeZone, service.TimeZone);
        Assert.Equal(TasksWhen.JobZone(TasksWhen.ServerTimeZone), jobs.Registered[TasksJobs.RemindersId].TimeZone);
        Assert.Contains(TasksJobs.CleanupId, jobs.Registered.Keys);
    }

    [Fact]
    public async Task TheSettingsAreReadWhenUsed_AChangeInTheConsoleApplies_WithoutARestart()
    {
        var (host, _) = await StartAsync(new { deletedTaskDays = 12 });
        var settings = host.Services.GetRequiredService<Func<TasksSettings>>();
        Assert.Equal((12, "everyone"), (settings().DeletedTaskDays, settings().AllowProjectCreation));
        var config = host.Services.GetRequiredService<IQdConfigService>();
        await config.UpdateAsync("tasks", "settings", new QdConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["deletedTaskDays"] = 9, ["allowProjectCreation"] = "admins", ["notifyDue"] = false } }, new QdConfigContext(null, _ => true));
        Assert.Equal((9, "admins", false), (settings().DeletedTaskDays, settings().AllowProjectCreation, settings().Notify["due"]));
    }
}
