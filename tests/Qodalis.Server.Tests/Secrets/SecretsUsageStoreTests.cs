using System.Text.Json.Nodes;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>Usage counters (spec 1b.5): per secret and consumer, 90 days, flushed to a file (Node <c>secrets-usage.test.ts</c>, first block).</summary>
public sealed class SecretsUsageStoreTests : IDisposable
{
    private const long Day = 86_400_000;
    private readonly SecretsTempDir _dir = new();
    private long _clock = DateTimeOffset.Parse("2026-12-28T12:00:00.000Z").ToUnixTimeMilliseconds();

    public void Dispose() => _dir.Dispose();

    private string FilePath => _dir.File("secrets-usage.json");

    private QdSecretUsageStore Store(string? file = "") => new(file == "" ? FilePath : file, () => _clock);

    [Fact]
    public void CountsPerConsumerAndDay_KeepsTheFirstAndLastUse_AndDropsWhatIsOlderThan90Days()
    {
        var u = Store();
        u.Record("a", "plugin:weather");
        u.Record("a", "plugin:weather");
        _clock += Day;
        u.Record("a", "flow:nightly");
        u.Record("a", "plugin:weather");
        var rows = u.Consumers("a");
        Assert.Equal(2, rows.Count);
        var weather = rows.Single(r => r.Consumer == "plugin:weather");
        Assert.Equal(3, weather.Count);
        Assert.Equal("2026-12-28T12:00:00.000Z", weather.FirstUsedAt);
        Assert.Equal("2026-12-29T12:00:00.000Z", weather.LastUsedAt);
        Assert.Equal(2, weather.Days["2026-12-28"]);
        Assert.Equal(1, weather.Days["2026-12-29"]);
        Assert.Equal("2026-12-29T12:00:00.000Z", u.LastUsedAt("a"));
        Assert.Null(u.LastUsedAt("b"));
        _clock += 89 * Day;
        Assert.Equal(2, u.Consumers("a").Count);
        _clock += 2 * Day;
        Assert.Empty(u.Consumers("a"));
        Assert.Null(u.LastUsedAt("a"));
        u.Stop();
    }

    [Fact]
    public void IsFlushedAtStop_ReadAgainAtStart_HoldsNoValue_AndADeletedSecretIsForgotten()
    {
        var u = Store();
        u.Record("db/pw", "connection:main");
        Assert.False(File.Exists(FilePath));
        u.Flush();
        Assert.Equal(1, JsonNode.Parse(File.ReadAllText(FilePath))!["format"]!.GetValue<int>());
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(FilePath));
        u.Record("db/pw", "connection:main");
        u.Stop();
        var again = Store();
        again.Load();
        Assert.Equal(("connection:main", 2), (again.Consumers("db/pw")[0].Consumer, again.Consumers("db/pw")[0].Count));
        again.Forget("db/pw");
        again.Stop();
        var third = Store();
        third.Load();
        Assert.Empty(third.Consumers("db/pw"));
        third.Stop();
    }

    [Fact]
    public void SurvivesADamagedFileAndAMissingOne_AndKeepsMemoryOnlyWithoutAFile()
    {
        File.WriteAllText(FilePath, "{not json");
        var u = Store();
        u.Load();
        u.Record("a", "x");
        Assert.NotNull(u.LastUsedAt("a"));
        u.Stop();
        var mem = Store(null);
        mem.Record("a", "x");
        mem.Stop();
        Assert.Equal(["secrets-usage.json"], Directory.GetFiles(_dir.Path).Select(Path.GetFileName));
    }

    [Fact]
    public void ARenamedSecretKeepsItsCounters()
    {
        var u = Store(null);
        u.Record("old", "x");
        u.Rename("old", "new");
        Assert.Empty(u.Consumers("old"));
        Assert.Single(u.Consumers("new"));
    }
}
