using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Plugin.Databases.EfCore;
using Qodalis.Server.Plugin.Events.EfCore;

namespace Qodalis.Server.Tests.Upgrade;

/// <summary>
/// The rule for stored names, shared by the three servers (<c>fixtures/upgrade/stored-names.json</c>, identical in each): only a field whose whole value is a name the server assigned
/// is rewritten, matched from the start; JSON fields only in the keys <c>event</c>, <c>permission</c> and <c>permissions</c>; payloads and author-written text never. Every case runs
/// here against <see cref="QdPreviousNames"/>, and the <c>untouched</c> values through the real row rewrite.
/// </summary>
public sealed class UpgradeStoredNamesFixtureTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public UpgradeStoredNamesFixtureTests() => _connection.Open();

    public void Dispose() => _connection.Dispose();

    private static JsonNode Fixture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Qodalis.Server.sln"))) dir = dir.Parent;
        return JsonNode.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "fixtures", "upgrade", "stored-names.json")))!;
    }

    private static IEnumerable<(string Input, string Expected)> Cases(string section) =>
        Fixture()[section]!.AsArray().Select(c => (c!["input"]!.GetValue<string>(), c["expected"]!.GetValue<string>()));

    [Fact]
    public void EverySourceCase_IsRewrittenOrLeft()
    {
        var cases = Cases("source").ToList();
        Assert.NotEmpty(cases);
        foreach (var (input, expected) in cases) Assert.Equal(expected, QdPreviousNames.Source(input));
    }

    [Fact]
    public void EveryOriginSourceCase()
    {
        foreach (var (input, expected) in Cases("originSource")) Assert.Equal(expected, QdPreviousNames.OriginSource(input));
    }

    [Fact]
    public void EveryEventTypeCase()
    {
        foreach (var (input, expected) in Cases("eventType")) Assert.Equal(expected, QdPreviousNames.EventType(input));
    }

    [Fact]
    public void EveryPermissionCase()
    {
        foreach (var (input, expected) in Cases("permission")) Assert.Equal(expected, QdPreviousNames.Permission(input));
    }

    [Fact]
    public void EveryConfigProviderCase()
    {
        foreach (var (input, expected) in Cases("configProvider")) Assert.Equal(expected, QdPreviousNames.ConfigProvider(input));
    }

    [Fact]
    public void EveryDocumentCase()
    {
        foreach (var c in Fixture()["document"]!.AsArray())
        {
            var input = c!["input"]!.ToJsonString();
            var rewritten = JsonNode.Parse(QdPreviousNames.RewriteDocument(input))!;
            Assert.True(JsonNode.DeepEquals(c["expected"], rewritten), c["name"]!.GetValue<string>() + ": " + rewritten.ToJsonString());
        }
    }

    [Fact]
    public async Task TheUntouchedValues_SurviveTheRealRowRewrite()
    {
        var untouched = Fixture()["untouched"]!["values"]!.AsArray().Select(v => v!.GetValue<string>()).ToList();
        var options = new DbContextOptionsBuilder<EventsDbContext>().UseSqlite(_connection);
        options.UseQdTables(QdEfTables.Resolve(new QdTableNameOptions(), EventsModelBuilderExtensions.TableBaseNames.ToDictionary(b => b, QdPreviousNames.FirstGenerationTable)));
        await using var db = new EventsDbContext(options.Options);
        await QdEfStoreSchema.EnsureAsync(db, new Dictionary<string, string>());
        foreach (var (value, i) in untouched.Select((v, i) => (v, i)))
        {
            await using var command = _connection.CreateCommand();
            command.CommandText = "INSERT INTO QdEvents (Id, Type, Source, Timestamp, DataJson, AudienceJson, Hops, CreatedAt) VALUES ($id, 'job:done', $source, '2026-12-01T00:00:00Z', $data, '{}', 0, '2026-12-01T00:00:00Z')";
            command.Parameters.AddWithValue("$id", "e" + i);
            command.Parameters.AddWithValue("$source", i == 0 ? "Qodalis.Cli.Plugin.Jobs" : "qcli/users");
            command.Parameters.AddWithValue("$data", value);
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(2, await QdEfStoreSchema.RewriteOfficialNamesAsync(db, typeof(EventEntity), nameof(EventEntity.Source)));

        await using var read = _connection.CreateCommand();
        read.CommandText = "SELECT Id, Source, DataJson FROM QdEvents ORDER BY Id";
        await using var reader = await read.ExecuteReaderAsync();
        var rows = new List<(string Source, string Data)>();
        while (await reader.ReadAsync()) rows.Add((reader.GetString(1), reader.GetString(2)));
        Assert.Equal(["Qodalis.Server.Plugin.Jobs", "qd/users"], rows.Select(r => r.Source));
        Assert.Equal(untouched, rows.Select(r => r.Data));
    }
}
