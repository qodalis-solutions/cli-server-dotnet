using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Tests.Helpers;

/// <summary>What several copies share in a test: who is connected, and the groups the shared transport reports.</summary>
internal sealed class CopiesHub
{
    public List<CopiesHubTransport> Members { get; } = [];

    /// <summary>Overrides the groups <c>StatsAsync</c> answers (the backlog of the shared transport).</summary>
    public IReadOnlyList<CliEventGroupStats>? Groups { get; set; }

    /// <summary>Copies cut off from the hub: they neither send nor receive.</summary>
    public HashSet<CopiesHubTransport> Cut { get; } = [];

    /// <summary>The transport answers its statistics with an error.</summary>
    public bool StatsFail { get; set; }
}

/// <summary>A transport named <c>shared</c> (so the copies publish heartbeats): the groups are the memory transport's, a broadcast reaches every other copy of the hub as it came over the wire.</summary>
internal sealed class CopiesHubTransport(CopiesHub hub, TimeProvider? time = null) : ICliEventTransport
{
    private readonly MemoryEventTransport _inner = new(new MemoryEventTransportOptions { Time = time ?? TimeProvider.System });
    private ICliEventTransportHost? _host;

    public string Name => "shared";
    public bool Durable => false;

    public async Task StartAsync(ICliEventTransportHost host, CancellationToken ct = default)
    {
        _host = host;
        lock (hub.Members) hub.Members.Add(this);
        await _inner.StartAsync(host, ct);
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        lock (hub.Members) hub.Members.Remove(this);
        await _inner.StopAsync(ct);
    }

    public async Task PublishAsync(IReadOnlyList<CliEvent> events, CancellationToken ct = default)
    {
        await _inner.PublishAsync(events, ct);
        if (hub.Cut.Contains(this)) return;
        CopiesHubTransport[] members;
        lock (hub.Members) members = [.. hub.Members];
        foreach (var member in members)
        {
            if (member == this || hub.Cut.Contains(member)) continue;
            foreach (var e in events)
            {
                // Over the wire: as a CloudEvents document
                var onTheWire = CliEventWire.FromCloudEvent(JsonNode.Parse(CliEventWire.ToCloudEvent(e).ToJsonString()))!;
                await member._host!.DeliverBroadcastAsync(onTheWire, ct);
            }
        }
    }

    public Task AddGroupAsync(CliEventGroup group, CancellationToken ct = default) => _inner.AddGroupAsync(group, ct);
    public Task RemoveGroupAsync(string name, CancellationToken ct = default) => _inner.RemoveGroupAsync(name, ct);

    public async Task<CliEventTransportStats> StatsAsync(CancellationToken ct = default)
    {
        if (hub.StatsFail) throw new InvalidOperationException("the transport does not answer");
        var own = await _inner.StatsAsync(ct);
        int members;
        lock (hub.Members) members = hub.Members.Count;
        return own with { Name = Name, Instances = members, Groups = hub.Groups ?? own.Groups };
    }

    public Task<(IReadOnlyList<CliEventDeadLetter> Items, int Total)> DeadLettersAsync(string group, int page, int size, CancellationToken ct = default) => _inner.DeadLettersAsync(group, page, size, ct);
    public Task<int> ReplayAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => _inner.ReplayAsync(group, ids, ct);
    public Task<int> DiscardAsync(string group, IReadOnlyList<string>? ids = null, CancellationToken ct = default) => _inner.DiscardAsync(group, ids, ct);
}
