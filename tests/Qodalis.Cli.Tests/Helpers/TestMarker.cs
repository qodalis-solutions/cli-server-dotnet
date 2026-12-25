using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Extensions;

namespace Qodalis.Cli.Tests;

/// <summary>The <c>marker</c> event the socket tests broadcast to know a socket has seen everything before it: declared like any type, for every signed-in caller.</summary>
internal static class TestMarker
{
    public static CliBuilder Declare(CliBuilder cli) =>
        cli.AddEventsOnce("test-marker", e => e.Add("marker", "A test marker", "Test", audience: CliEventAudienceSpec.Authenticated, schema: CliEventPolicy.Fields("n"), publishable: true));
}
