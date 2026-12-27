using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Cache;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Cache;
using Qodalis.Cli.Tests.Config;

namespace Qodalis.Cli.Tests;

/// <summary>A source's schema is kept in the cache (<c>data-explorer:schema:&lt;source&gt;:&lt;filter hash&gt;</c>, 600 s), once at a time, and <c>refresh=1</c> reads it again.</summary>
public sealed class DataExplorerSchemaCacheTests
{
    private sealed class CountingProvider : IDataExplorerProvider
    {
        public int Reads;
        public bool Fail;
        public bool? TokenCanBeCancelled;
        public Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken ct = default)
        {
            Reads++;
            TokenCanBeCancelled = ct.CanBeCanceled;
            if (Fail) return Task.FromResult<DataExplorerSchemaResult?>(null);
            return Task.FromResult<DataExplorerSchemaResult?>(new DataExplorerSchemaResult { Source = options.Name, Tables = [new DataExplorerSchemaTable { Name = $"t{Reads}", Type = "table" }] });
        }
        public Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static async Task<string> Tables(ConfigTestHost h, string query = "")
    {
        var res = await h.Client.GetAsync("/api/qcli/data-explorer/schema?source=main" + query);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return string.Join(",", JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("tables").EnumerateArray().Select(t => t.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task TheSchemaIsReadOnce_RefreshReadsAgain_AtMostOncePerTenSeconds_AndANullIsNotKept()
    {
        var provider = new CountingProvider();
        await using var h = await ConfigTestHost.StartAsync(cli => cli.AddDataExplorerProvider(provider, o => { o.Name = "main"; o.Language = DataExplorerLanguage.Sql; }));
        Assert.Equal("t1", await Tables(h));
        Assert.Equal("t1", await Tables(h));
        Assert.Equal(1, provider.Reads);
        var keys = (await h.Service<CliCache>().KeysAsync("data-explorer", "", 1, 10)).Items;
        Assert.Matches(@"^data-explorer:schema:main:[A-Za-z0-9_-]{16}$", Assert.Single(keys).Key);
        Assert.Equal("t2", await Tables(h, "&refresh=1"));
        Assert.Equal("t2", await Tables(h));
        Assert.Equal("t2", await Tables(h, "&refresh=1")); // the second refresh within ten seconds is ignored
        Assert.Equal(2, provider.Reads);
    }

    [Fact]
    public async Task ASourceThatGivesNoSchema_IsAskedAgainAndNothingIsKept()
    {
        var provider = new CountingProvider { Fail = true };
        await using var h = await ConfigTestHost.StartAsync(cli => cli.AddDataExplorerProvider(provider, o => { o.Name = "main"; o.Language = DataExplorerLanguage.Sql; }));
        Assert.Equal(404, (int)(await h.Client.GetAsync("/api/qcli/data-explorer/schema?source=main")).StatusCode);
        provider.Fail = false;
        Assert.Equal("t2", await Tables(h));
        Assert.Equal(2, provider.Reads);
    }

    [Fact]
    public async Task TheSharedRead_IsNotBoundToTheFirstCallersRequest()
    {
        var provider = new CountingProvider();
        await using var h = await ConfigTestHost.StartAsync(cli => cli.AddDataExplorerProvider(provider, o => { o.Name = "main"; o.Language = DataExplorerLanguage.Sql; }));
        Assert.Equal("t1", await Tables(h));
        // one read serves every caller: it must not stop because the caller that started it went away
        Assert.False(provider.TokenCanBeCancelled);
    }

    [Fact]
    public async Task TheSchemaNamespaceIsPrivate_TheCacheApiListsTheKeyAndNeverShowsTheValue()
    {
        var provider = new CountingProvider();
        await using var h = await ConfigTestHost.StartAsync(cli => cli.AddDataExplorerProvider(provider, o => { o.Name = "main"; o.Language = DataExplorerLanguage.Sql; }));
        Assert.Equal("t1", await Tables(h));
        var keys = JsonDocument.Parse(await h.Client.GetStringAsync("/api/v1/qcli/cache/keys?namespace=data-explorer")).RootElement.GetProperty("items");
        var key = Assert.Single(keys.EnumerateArray());
        Assert.True(key.GetProperty("private").GetBoolean());
        var name = key.GetProperty("key").GetString()!;
        Assert.StartsWith("data-explorer:schema:main:", name);
        var entry = JsonDocument.Parse(await h.Client.GetStringAsync("/api/v1/qcli/cache/entry?key=" + Uri.EscapeDataString(name))).RootElement;
        Assert.True(entry.GetProperty("private").GetBoolean());
        Assert.Equal("", entry.GetProperty("value").GetString());
        Assert.DoesNotContain("t1", entry.GetProperty("value").GetString());
        Assert.True(entry.GetProperty("size").GetInt32() > 0);
        Assert.True(h.Service<CliCache>().IsPrivate(name));
    }

    private static async Task<string> CommandText(ConfigTestHost h, string line)
    {
        var res = await h.Client.PostAsJsonAsync("/api/v1/qcli/execute", new { command = "data", chainCommands = line.Split(' ').Skip(1).Take(1), rawCommand = line, args = new Dictionary<string, object?>(), positionals = line.Split(' ').Skip(2) });
        return await res.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task TheDataSchemaCommand_AndTheDataSchemaTool_ReadThroughTheSameCache()
    {
        var provider = new CountingProvider();
        await using var h = await ConfigTestHost.StartAsync(cli =>
        {
            cli.AddMcp();
            cli.AddDataExplorerProvider(provider, o => { o.Name = "main"; o.Language = DataExplorerLanguage.Sql; });
        });
        // the route, the command and the tool: one read for the three
        Assert.Equal("t1", await Tables(h));
        Assert.Contains("t1", await CommandText(h, "data schema main"));
        Assert.Contains("t1", Mcp.Text(await Mcp.CallAsync(h.Client, "data_schema", new { source = "main" })));
        Assert.Equal(1, provider.Reads);
        // the other way round: the command fills what the route then reads
        var second = new CountingProvider();
        await using var h2 = await ConfigTestHost.StartAsync(cli =>
        {
            cli.AddMcp();
            cli.AddDataExplorerProvider(second, o => { o.Name = "main"; o.Language = DataExplorerLanguage.Sql; });
        });
        Assert.Contains("t1", await CommandText(h2, "data schema main"));
        Assert.Contains("t1", Mcp.Text(await Mcp.CallAsync(h2.Client, "data_schema", new { source = "main" })));
        Assert.Equal("t1", await Tables(h2));
        Assert.Equal(1, second.Reads);
        Assert.Single((await h2.Service<CliCache>().KeysAsync("data-explorer", "", 1, 10)).Items);
    }

    [Fact]
    public async Task TheCommandAndTheTool_ForAProviderThatFails_ThrowTheSameErrorsAsBeforeAndKeepNothing()
    {
        var provider = new CountingProvider { Fail = true };
        await using var h = await ConfigTestHost.StartAsync(cli =>
        {
            cli.AddMcp();
            cli.AddDataExplorerProvider(provider, o => { o.Name = "main"; o.Language = DataExplorerLanguage.Sql; });
        });
        Assert.Contains("not supported", (await CommandText(h, "data schema main")).ToLowerInvariant());
        Assert.Contains("not_supported", (await Mcp.CallAsync(h.Client, "data_schema", new { source = "main" })).GetRawText());
        provider.Fail = false;
        Assert.Contains("t3", await CommandText(h, "data schema main"));
        Assert.Single((await h.Service<CliCache>().KeysAsync("data-explorer", "", 1, 10)).Items);
    }
}
