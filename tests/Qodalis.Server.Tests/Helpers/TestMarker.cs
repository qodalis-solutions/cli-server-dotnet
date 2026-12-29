using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Extensions;

namespace Qodalis.Server.Tests;

/// <summary>The <c>marker</c> event the socket tests broadcast to know a socket has seen everything before it: declared like any type, for every signed-in caller.</summary>
internal static class TestMarker
{
    public static QdBuilder Declare(QdBuilder qd) =>
        qd.AddEventsOnce("test-marker", e => e.Add("marker", "A test marker", "Test", audience: QdEventAudienceSpec.Authenticated, schema: QdEventPolicy.Fields("n"), publishable: true));
}
