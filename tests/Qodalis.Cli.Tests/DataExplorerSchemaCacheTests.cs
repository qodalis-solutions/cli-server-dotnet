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
}
