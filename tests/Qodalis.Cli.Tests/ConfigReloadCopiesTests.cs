using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Health;
using Qodalis.Cli.Config;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>Settings reach every copy (contract 35.2): a section saved on one copy is read again by the others on <c>config:changed</c>.</summary>
public sealed class ConfigReloadCopiesTests : IAsyncLifetime
{
    private readonly List<CopyServer> _open = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var s in _open) await s.DisposeAsync();
    }

    /// <summary>One store of the settings that every copy shares; a copy's view of it can be broken.</summary>
    private sealed class SharedStore(ICliConfigStore inner) : ICliConfigStore
    {
        public bool Broken;
        public string Source => "database";
        public Task<CliConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default) =>
            Broken ? Task.FromException<CliConfigStoredSection>(new InvalidOperationException("the store is down")) : inner.ReadAsync(provider, section, cancellationToken);
        public Task<CliConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
            inner.WriteAsync(provider, section, changes, expectedVersion, cancellationToken);
        public Task<IReadOnlyList<long>?> VersionsAsync(IReadOnlyList<(string Provider, string Section)> sections, CancellationToken cancellationToken = default) =>
            Broken ? Task.FromException<IReadOnlyList<long>?>(new InvalidOperationException("the store is down")) : inner.VersionsAsync(sections, cancellationToken);
    }

    /// <summary>The store of the settings with its data swappable for an empty one: a store that lost everything (Redis without persistence, an expired key).</summary>
    internal sealed class ResettableStore : ICliConfigStore
    {
        private InMemoryConfigStore _inner = new();
        public string Source => "database";
        public void Reset() => Interlocked.Exchange(ref _inner, new InMemoryConfigStore());
        public Task<CliConfigStoredSection> ReadAsync(string provider, string section, CancellationToken cancellationToken = default) => _inner.ReadAsync(provider, section, cancellationToken);
        public Task<CliConfigStoredSection> WriteAsync(string provider, string section, IReadOnlyDictionary<string, JsonNode?> changes, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
            _inner.WriteAsync(provider, section, changes, expectedVersion, cancellationToken);
        public Task<IReadOnlyList<long>?> VersionsAsync(IReadOnlyList<(string Provider, string Section)> sections, CancellationToken cancellationToken = default) => _inner.VersionsAsync(sections, cancellationToken);
    }

    private sealed record Copy(CopyServer Server, SharedStore Store, CliStoredConfigProvider Provider, List<int> Applied);

    private async Task<Copy> MakeAsync(CopiesHub hub, ICliConfigStore data, string id, Func<int, bool>? refuse = null, bool catchUp = false)
    {
        var store = new SharedStore(data);
        var applied = new List<int>();
        var provider = new CliStoredConfigProvider(new CliStoredConfigProviderOptions
        {
            Id = "billing",
            Title = "Billing",
            Sections = [new CliConfigSectionDefinition { Id = "invoices", Settings = [new CliConfigSettingDefinition
            {
                Key = "dueDays", Type = CliConfigEntryTypes.Number, Default = 30,
                Apply = v =>
                {
                    var n = (int)v!;
                    if (refuse?.Invoke(n) == true) throw new InvalidOperationException("refused");
                    lock (applied) applied.Add(n);
                },
            }] }],
        });
        var server = await CopyServer.StartAsync(hub, id, cli =>
        {
            cli.SetConfigStore(store);
            cli.AddConfigProvider(provider);
            if (catchUp)
                cli.ConfigureConfig(o =>
                {
                    o.CatchUp.RetryBase = TimeSpan.FromMilliseconds(20);
                    o.CatchUp.CheckInterval = TimeSpan.FromMilliseconds(40);
                });
        });
        _open.Add(server);
        await server.Service<CliConfigService>().ReadyAsync();
        return new Copy(server, store, provider, applied);
    }

    private static int? Due(Copy c) => (int?)c.Provider.GetValue("invoices", "dueDays");

    private static async Task Save(Copy c, int days) =>
        await c.Server.Service<CliConfigService>().UpdateAsync("billing", "invoices",
            new CliConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["dueDays"] = days } }, CliConfigContext.For(null, "api"));

    [Fact]
    public async Task ASectionSavedOnA_IsSeenOnB_WhoseApplyRuns_AndADoesNotReloadItsOwnChange()
    {
        var hub = new CopiesHub();
        var data = new InMemoryConfigStore();
        var a = await MakeAsync(hub, data, "copy-a");
        var b = await MakeAsync(hub, data, "copy-b");
        await Save(a, 45);
        Assert.True(await CopyServer.UntilAsync(() => Due(b) == 45));
        Assert.Equal([45], b.Applied);
        // A applied its own save once; the event it published itself did not make it read the section again
        // a marker event published after the save reached both copies: what the save published is complete by then
        var marker = $"marker-{Guid.NewGuid():N}";
        var seen = new List<string>();
        using var watchA = a.Server.Service<ICliEventBus>().Subscribe("config:changed", (e, _) => { lock (seen) seen.Add($"a:{e.Data["provider"]}"); return Task.CompletedTask; });
        using var watchB = b.Server.Service<ICliEventBus>().Subscribe("config:changed", (e, _) => { lock (seen) seen.Add($"b:{e.Data["provider"]}"); return Task.CompletedTask; });
        await a.Server.Service<ICliEventBus>().PublishAsync("config:changed", new Dictionary<string, object?> { ["provider"] = marker, ["section"] = "m", ["keys"] = new List<string>() });
        Assert.True(await CopyServer.UntilAsync(() => { lock (seen) return seen.Contains($"a:{marker}") && seen.Contains($"b:{marker}"); }));
        Assert.Equal([45], a.Applied);
        Assert.Equal(45, Due(a));
    }

    [Fact]
    public async Task ConfigChanged_CarriesTheSectionAndTheKeys_NeverTheValues_AndTheOrigin()
    {
        var hub = new CopiesHub();
        var a = await MakeAsync(hub, new InMemoryConfigStore(), "copy-a");
        var seen = new List<CliEvent>();
        using var _ = a.Server.Service<ICliEventBus>().Subscribe("config:changed", (e, _) => { lock (seen) seen.Add(e); return Task.CompletedTask; });
        await Save(a, 77);
        Assert.True(await CopyServer.UntilAsync(() => seen.Count == 1));
        var data = seen[0].Data;
        Assert.Equal("billing", data["provider"]);
        Assert.Equal("invoices", data["section"]);
        Assert.Equal("copy-a", data["origin"]);
        Assert.DoesNotContain("77", JsonSerializer.Serialize(data));
    }

    [Fact]
    public async Task ASectionThatCannotBeRead_KeepsItsOldValue_IsWarnedAbout_AndRaisesConfigReload_UntilALaterReloadWorks()
    {
        var hub = new CopiesHub();
        var data = new InMemoryConfigStore();
        var a = await MakeAsync(hub, data, "copy-a");
        var b = await MakeAsync(hub, data, "copy-b");
        await Save(a, 40);
        Assert.True(await CopyServer.UntilAsync(() => Due(b) == 40));
        b.Store.Broken = true;
        await Save(a, 50);
        var health = b.Server.Service<ICliServiceHealth>();
        Assert.True(await CopyServer.UntilAsync(() => health.GetAll().Any(s => s.Id == "config:reload" && s.State == CliServiceStates.Failing)));
        Assert.Equal(40, Due(b));
        Assert.Equal([40], b.Applied);
        b.Store.Broken = false;
        await Save(a, 60);
        Assert.True(await CopyServer.UntilAsync(() => Due(b) == 60));
        Assert.True(await CopyServer.UntilAsync(() => health.GetAll().First(s => s.Id == "config:reload").State == CliServiceStates.Ok));
    }

    [Fact]
    public async Task AFailedReload_IsTriedAgainWithNoNewEvent_AndALostConfigChanged_IsRepairedByTheComparisonOfVersions()
    {
        var hub = new CopiesHub();
        var data = new InMemoryConfigStore();
        var a = await MakeAsync(hub, data, "copy-a", catchUp: true);
        var b = await MakeAsync(hub, data, "copy-b", catchUp: true);
        var health = b.Server.Service<ICliServiceHealth>();
        b.Store.Broken = true;
        await Save(a, 41);
        Assert.True(await CopyServer.UntilAsync(() => health.GetAll().Any(s => s.Id == "config:reload" && s.State == CliServiceStates.Failing)));
        b.Store.Broken = false; // no other event: the retry reads it
        Assert.True(await CopyServer.UntilAsync(() => Due(b) == 41));
        Assert.True(await CopyServer.UntilAsync(() => health.GetAll().First(s => s.Id == "config:reload").State == CliServiceStates.Ok));
        // A write that no event announced (a lost announcement): the comparison finds it
        await data.WriteAsync("billing", "invoices", new Dictionary<string, JsonNode?> { ["dueDays"] = 77 });
        Assert.True(await CopyServer.UntilAsync(() => Due(b) == 77));
        Assert.Equal([41, 77], b.Applied);
    }

    [Fact]
    public async Task AStoreWhoseVersionsWentBack_IsFollowedOnTheEventAndOnThePeriodicComparison_AndASaveOnTheCopyWorks()
    {
        var hub = new CopiesHub();
        var data = new ResettableStore();
        var a = await MakeAsync(hub, data, "copy-a", catchUp: true);
        var b = await MakeAsync(hub, data, "copy-b", catchUp: true);
        long Held() => b.Provider.HeldVersions().Sections.Single().Version;
        foreach (var days in new[] { 31, 32, 33 })
        {
            await Save(a, days);
            Assert.True(await CopyServer.UntilAsync(() => Due(b) == days));
        }
        Assert.Equal(3, Held());
        data.Reset(); // the store lost its data: the next version is 1
        // The event path: a save on A announces version 1
        await Save(a, 50);
        Assert.True(await CopyServer.UntilAsync(() => Due(b) == 50));
        Assert.Equal(1, Held());
        // The periodic path: B is brought back to version 3, the store goes back again and a write nobody announced makes version 1
        foreach (var days in new[] { 51, 52 })
        {
            await Save(a, days);
            Assert.True(await CopyServer.UntilAsync(() => Due(b) == days));
        }
        Assert.Equal(3, Held());
        data.Reset();
        await data.WriteAsync("billing", "invoices", new Dictionary<string, JsonNode?> { ["dueDays"] = 60 });
        Assert.True(await CopyServer.UntilAsync(() => Due(b) == 60));
        // A save on B with the version its Console shows
        await b.Server.Service<CliConfigService>().UpdateAsync("billing", "invoices",
            new CliConfigUpdateRequest { Changes = new Dictionary<string, JsonNode?> { ["dueDays"] = 61 }, Version = Held().ToString() }, CliConfigContext.For(null, "api"));
        Assert.Equal(61, (int)(await data.ReadAsync("billing", "invoices")).Values["dueDays"]!);
    }

    [Fact]
    public async Task ASectionWhoseApplyThrows_KeepsItsOldValue_AndFailsTheSameEntry()
    {
        var hub = new CopiesHub();
        var data = new InMemoryConfigStore();
        var a = await MakeAsync(hub, data, "copy-a");
        var b = await MakeAsync(hub, data, "copy-b", refuse: n => n == 99);
        await Save(a, 99);
        var health = b.Server.Service<ICliServiceHealth>();
        Assert.True(await CopyServer.UntilAsync(() => health.GetAll().Any(s => s.Id == "config:reload" && s.State == CliServiceStates.Failing)));
        Assert.Equal(30, Due(b));
    }

    [Fact]
    public async Task TheReload_IsASystemSubscriptionWithItsTitle_ListedOnEveryCopy()
    {
        var hub = new CopiesHub();
        var b = await MakeAsync(hub, new InMemoryConfigStore(), "copy-b");
        var res = await b.Server.Client.GetFromJsonAsync<JsonElement>("/api/v1/qcli/events/subscribers?size=100");
        var items = res.TryGetProperty("items", out var i) ? i : res;
        var mine = items.EnumerateArray().Where(s => s.TryGetProperty("title", out var t) && t.GetString() == "Reloads changed settings").ToList();
        Assert.Single(mine);
        Assert.Equal("config:changed", mine[0].GetProperty("pattern").GetString());
        Assert.Equal("core", mine[0].GetProperty("source").GetString());
        Assert.True(mine[0].GetProperty("system").GetBoolean());
    }
}
