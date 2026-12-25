using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Tests;

/// <summary>Contract 22: a narrowing to nobody survives every hop.</summary>
public sealed class Review3WireTests
{
    [Fact]
    public void AnEmptyUserIdsList_IsWrittenAndReadBackAsNobody_NotAsNoNarrowing()
    {
        var audience = new CliEventAudience(UserIds: [], Narrow: new CliEventNarrowing([], null));
        var json = CliEventWire.AudienceToJson(audience);
        Assert.Empty(json["userIds"]!.AsArray());
        Assert.Empty(json["narrow"]!["userIds"]!.AsArray());
        var back = CliEventWire.AudienceFromJson(JsonNode.Parse(json.ToJsonString())!.AsObject());
        Assert.NotNull(back.UserIds);
        Assert.Empty(back.UserIds!);
        Assert.NotNull(back.Narrow!.UserIds);
        Assert.Empty(back.Narrow.UserIds!);
        // delivering copy: declared for every signed-in user, narrowed to nobody: nobody receives it
        var resolved = CliEventPolicy.ResolveCarried(CliEventAudienceSpec.Authenticated, back);
        Assert.False(CliEventPolicy.Allows(resolved, new CliPrincipal("u1", "u1", [])));
    }
}
