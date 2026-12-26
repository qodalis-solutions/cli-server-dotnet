using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Events;
using Qodalis.Cli.Plugin.Databases.EfCore;
using Qodalis.Cli.Plugin.Flows;
using Qodalis.Cli.Security;
using Qodalis.Cli.Services;
using Qodalis.Cli.Tests.Helpers;

namespace Qodalis.Cli.Tests;

/// <summary>The last alignments of contract 33: the audience of a released event, a full group that fails nobody, the 200 undeclared types of summed copies, encoded flow links.</summary>
public sealed class EventAlignmentTests
{
    private static CliEventCatalog Catalog(CliEventAudienceSpec audience)
    {
        var catalog = new CliEventCatalog();
        var builder = new CliEventCatalogBuilder();
        builder.Add("plug:note", "n", "T", audience: audience, schema: CliEventPolicy.Fields());
        catalog.Add("plug", builder.Entries);
        return catalog;
    }

    public static IEnumerable<object[]> ReleasedAudienceCases()
    {
        using var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("events-vectors.2026-12-26-review5-vectors.json")!;
        foreach (var c in JsonNode.Parse(stream)!["releasedAudience"]!["cases"]!.AsArray())
            yield return [c!["name"]!.GetValue<string>(), c["change"]!.GetValue<string>(), c["readerSees"]!.GetValue<bool>()];
    }

    [Theory]
    [MemberData(nameof(ReleasedAudienceCases))]
    public async Task AReleasedEvent_HasTheAudienceOfAnImmediatePublishNow_AlsoWhenTheTypeWasNarrowedOrDeleted(string name, string change, bool readerSees)
    {
        _ = name;
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-26T10:00:00Z"));
        var catalog = Catalog(CliEventAudienceSpec.Authenticated);
        var bus = new CliEventBus(null, time, new CliEventBusOptions { Catalog = () => catalog, Transport = new MemoryEventTransport(new MemoryEventTransportOptions { Time = time }) });
        var seen = new List<CliEvent>();
        bus.Subscribe("plug:*", (e, _) => { lock (seen) seen.Add(e); return Task.CompletedTask; });
        await bus.StartAsync();
        await bus.PublishCheckedAsync("plug:note", null, null, new CliEventPublishOptions(Source: "plug", ServerTime: true, NotBefore: time.GetUtcNow().AddSeconds(30)));
        if (change == "narrow")
        {
            var builder = new CliEventCatalogBuilder();
            builder.Add("plug:note", "n", "T", audience: CliEventAudienceSpec.WithPermission("secret:read"), schema: CliEventPolicy.Fields());
            catalog.ReplaceSource("plug", builder.Entries);
        }
        if (change == "delete") catalog.Remove("plug");
        // The sweep's own timer releases it (a manual sweep can lose the race to a tick that is running)
        for (var i = 0; i < 3000; i++)
        {
            time.Advance(TimeSpan.FromSeconds(31));
            lock (seen) if (seen.Count > 0) break;
            await Task.Delay(10);
        }
        await bus.IdleAsync();
        var e = Assert.Single(seen);
        var reader = new CliPrincipal("reader", "reader", ["events:read"]);
        Assert.Equal(readerSees, CliEventPolicy.Allows(e.Audience, reader));
        Assert.Equal(change == "delete", e.Audience.Internal);
        await bus.DisposeAsync();
    }
}
