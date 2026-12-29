using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Reports.EfCore;

namespace Qodalis.Server.Tests;

/// <summary>The signed links' key: the setting, else the shared store's <c>reports.linkSecret</c> (an API and a worker agree), else the state directory.</summary>
public sealed class ReportsLinkSecretTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"qd-linksecret-{Guid.NewGuid():N}");
    private string File_ => Path.Combine(_dir, "shared.db");
    private string ConnectionString => $"Data Source={File_}";

    public ReportsLinkSecretTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers().AddQd(qd => qd.AddReportsEfCore(o => o.UseSqlite(ConnectionString)));
        return services.BuildServiceProvider();
    }

    private static ReportsService Plugin(IReportsStore store, string? configured = null, string? stateDir = null) =>
        new(new ReportsOptions { LinkSecret = configured, StateDir = stateDir }, store, new ServiceCollection().BuildServiceProvider(), TimeProvider.System);

    private static string Token(ReportsService s) => s.MakeToken("run1", "csv", 4102444800);

    [Fact]
    public async Task TwoPluginsOnOneDatabase_ShareTheSecret_AndValidateEachOthersLinks()
    {
        await using var a = Services();
        await using var b = Services();
        var one = Plugin(a.GetRequiredService<IReportsStore>(), stateDir: Path.Combine(_dir, "api"));
        var two = Plugin(b.GetRequiredService<IReportsStore>(), stateDir: Path.Combine(_dir, "worker"));
        var token = Token(one);
        Assert.Equal(token, Token(two));
        var stored = await a.GetRequiredService<IReportsStore>().EnsureSharedSettingAsync(ReportsService.LinkSecretKey, "other");
        Assert.Matches("^[0-9a-f]{64}$", stored);
        // the second process signed with the stored secret: its link is accepted by the first (signature valid → run lookup, not "invalid")
        var ex = await Assert.ThrowsAsync<ReportException>(() => one.FileByTokenAsync(Token(two)));
        Assert.Equal("not_found", ex.Code);
        Assert.NotEqual(Token(Plugin(new InMemoryReportsStore(), configured: "x")), token);
    }

    [Fact]
    public async Task AConfiguredSecretWins_AndTheStoreStaysEmpty()
    {
        await using var a = Services();
        var store = a.GetRequiredService<IReportsStore>();
        var configured = Plugin(store, configured: "configured");
        Assert.Equal(Token(Plugin(new InMemoryReportsStore(), configured: "configured")), Token(configured));
        Assert.Equal("fresh", await store.EnsureSharedSettingAsync(ReportsService.LinkSecretKey, "fresh"));
    }

    [Fact]
    public async Task AnExistingStateFile_SeedsTheSharedRow()
    {
        var state = Path.Combine(_dir, "state");
        Directory.CreateDirectory(state);
        await File.WriteAllTextAsync(Path.Combine(state, "link-secret"), "from-file");
        await using var a = Services();
        var store = a.GetRequiredService<IReportsStore>();
        var plugin = Plugin(store, stateDir: state);
        Token(plugin);
        Assert.Equal("from-file", await store.EnsureSharedSettingAsync(ReportsService.LinkSecretKey, "other"));
        Assert.Equal(Token(Plugin(new InMemoryReportsStore(), configured: "from-file")), Token(plugin));
    }

    [Fact]
    public void TheMemoryStore_KeepsTheStateDirectoryFile()
    {
        var state = Path.Combine(_dir, "mem");
        var plugin = Plugin(new InMemoryReportsStore(), stateDir: state);
        var token = Token(plugin);
        var saved = File.ReadAllText(Path.Combine(state, "link-secret")).Trim();
        Assert.Matches("^[0-9a-f]{64}$", saved);
        Assert.Equal(Token(Plugin(new InMemoryReportsStore(), configured: saved)), token);
    }
}
