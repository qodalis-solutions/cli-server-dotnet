using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Testing;
using Xunit;
using static Qodalis.Server.Tests.AiTestHelpers;

namespace Qodalis.Server.Tests;

/// <summary>The registry of model providers: matching, the models cache and manual models (port of Node's <c>ai-providers.test.ts</c>).</summary>
public class AiProvidersTests
{
    /// <summary>A scripted provider that counts how often it was asked for its models.</summary>
    private sealed class Counting : IQdAiProvider
    {
        private readonly AiScriptedProvider _inner = new();
        public int Calls;
        public string Type => _inner.Type;
        public string Title => _inner.Title;
        public string ConnectionType => _inner.ConnectionType;

        public Task<IReadOnlyList<AiModelInfo>> ModelsAsync(Qodalis.Server.Abstractions.Connections.QdResolvedConnection connection, CancellationToken cancellationToken = default)
        {
            Calls++;
            return _inner.ModelsAsync(connection, cancellationToken);
        }

        public IAsyncEnumerable<AiChatEvent> ChatAsync(AiChatRequest request, Qodalis.Server.Abstractions.Connections.QdResolvedConnection connection, CancellationToken cancellationToken) =>
            _inner.ChatAsync(request, connection, cancellationToken);
    }

    private static AiModelInfo Manual(string id, string? title = null, Action<AiCapabilities>? change = null) => new() { Id = id, Title = title, Capabilities = Caps(change), Listed = "manual" };

    [Fact]
    public void Finds_The_Provider_Of_A_Connection_By_Its_Connection_Type()
    {
        var providers = new AiProviders();
        var p = new AiScriptedProvider();
        providers.Register(p);
        Assert.Same(p, providers.ForConnection(Connection("ai-test")));
        Assert.Null(providers.ForConnection(Connection("ai-other")));
    }

    [Fact]
    public void Refuses_A_Second_Provider_For_One_Connection_Type()
    {
        var providers = new AiProviders();
        providers.Register(new AiScriptedProvider());
        var e = Assert.Throws<InvalidOperationException>(() => providers.Register(new AiScriptedProvider()));
        Assert.Contains("ai-test", e.Message);
    }

    [Fact]
    public async Task Lists_The_Models_Of_The_Provider_A_Manual_Model_With_The_Same_Id_Replaces_The_Provider_One()
    {
        var providers = new AiProviders();
        providers.Register(new AiScriptedProvider());
        var list = await providers.ModelsAsync(Connection(), [Manual("test-model", "Mine", c => c.Tools = false), Manual("extra")]);
        Assert.Equal([("test-model", "manual"), ("extra", "manual")], list.Select(m => (m.Id, m.Listed)));
        Assert.False(list[0].Capabilities.Tools);
        var plain = await providers.ModelsAsync(Connection(), []);
        Assert.Equal([("test-model", "table")], plain.Select(m => (m.Id, m.Listed)));
    }

    [Fact]
    public async Task Asks_The_Provider_Once_Within_Ten_Minutes_Again_After_Them_And_Again_After_Invalidate()
    {
        long now = 1_000_000;
        var providers = new AiProviders(() => now);
        var p = new Counting();
        providers.Register(p);
        await providers.ModelsAsync(Connection(), []);
        now += 9 * 60_000;
        await providers.ModelsAsync(Connection(), []);
        Assert.Equal(1, p.Calls);
        // a manual list is applied on top of the cache, not cached with it
        Assert.Equal(["test-model", "m2"], (await providers.ModelsAsync(Connection(), [Manual("m2")])).Select(m => m.Id));
        Assert.Equal(1, p.Calls);
        now += 2 * 60_000;
        await providers.ModelsAsync(Connection(), []);
        Assert.Equal(2, p.Calls);
        providers.Invalidate();
        await providers.ModelsAsync(Connection(), []);
        Assert.Equal(3, p.Calls);
        // another connection has its own cache entry
        await providers.ModelsAsync(Connection("ai-test", "second"), []);
        Assert.Equal(4, p.Calls);
    }

    [Fact]
    public async Task Answers_Nothing_For_A_Connection_Without_A_Provider()
    {
        Assert.Empty(await new AiProviders().ModelsAsync(Connection("ai-none"), []));
    }

    [Fact]
    public async Task CachedModels_Gives_The_Last_List_Without_Asking()
    {
        var providers = new AiProviders();
        providers.Register(new AiScriptedProvider());
        Assert.Null(providers.CachedModels("main"));
        await providers.ModelsAsync(Connection(), []);
        Assert.Equal(["test-model"], providers.CachedModels("main")!.Select(m => m.Id));
    }

    [Fact]
    public async Task The_Scripted_Provider_Plays_Its_Steps_Keeps_The_Requests_And_Throws_When_The_Script_Ran_Out()
    {
        var p = new AiScriptedProvider([new[] { AiChatEvent.Text("hi"), AiChatEvent.End("stop") }]);
        var request = new AiChatRequest { Model = "m", System = "s", Messages = [], Tools = [] };
        var seen = new List<string>();
        await foreach (var e in p.ChatAsync(request, Connection(), CancellationToken.None)) seen.Add(e.Type);
        Assert.Equal(["text", "end"], seen);
        Assert.Single(p.Requests);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => { await foreach (var _ in p.ChatAsync(request, Connection(), CancellationToken.None)) { } });
        // a cancelled call yields nothing
        p.Push(new[] { AiChatEvent.Text("x") });
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await foreach (var _ in p.ChatAsync(request, Connection(), cts.Token)) Assert.Fail("a cancelled call must not yield");
    }
}
