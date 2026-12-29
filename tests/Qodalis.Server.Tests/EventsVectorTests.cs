using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Security;

namespace Qodalis.Server.Tests;

/// <summary>The sections of the shared events vectors that need no server: routing keys, retry delays, CloudEvents, group names, audiences and wire data.</summary>
public class EventsVectorTests
{
    [Fact]
    public void RoutingKeys_TypesAndBindingKeys()
    {
        var section = (JsonObject)EventsVectors.Load()["routingKeys"]!;
        foreach (var c in (JsonArray)section["types"]!) Assert.Equal((string)c!["key"]!, QdEventWire.RoutingKey((string)c["type"]!));
        foreach (var c in (JsonArray)section["patterns"]!) Assert.Equal((string)c!["binding"]!, QdEventWire.BindingKey((string)c["pattern"]!));
    }

    [Fact]
    public void RetryDelays_AreTheFixedOnes()
    {
        foreach (var c in EventsVectors.Section("retryDelays")) Assert.Equal((int)c!["seconds"]!, (int)QdEventGroups.RetryDelay((int)c["attempt"]!).TotalSeconds);
    }

    [Fact]
    public void GroupNames_ValidAndInvalid()
    {
        var section = (JsonObject)EventsVectors.Load()["groupNames"]!;
        foreach (var name in (JsonArray)section["valid"]!) Assert.True(QdEventGroups.IsValidName((string)name!), (string)name!);
        foreach (var name in (JsonArray)section["invalid"]!) Assert.False(QdEventGroups.IsValidName((string)name!), (string)name!);
    }

    [Fact]
    public void CloudEvents_BothDirections_AndRefusedDocuments()
    {
        var section = (JsonObject)EventsVectors.Load()["cloudEvents"]!;
        foreach (var c in (JsonArray)section["toDocument"]!)
        {
            var e = Event((JsonObject)c!["event"]!);
            Assert.True(FlowVectors.Same(c["document"], QdEventWire.ToCloudEvent(e)), $"{e.Id}: {QdEventWire.ToCloudEvent(e).ToJsonString()}");
        }
        foreach (var c in (JsonArray)section["toEvent"]!)
        {
            var e = QdEventWire.FromCloudEvent(c!["document"]);
            Assert.NotNull(e);
            var want = (JsonObject)c["event"]!;
            Assert.Equal((string)want["id"]!, e!.Id);
            Assert.Equal((string)want["type"]!, e.Type);
            Assert.Equal((string)want["timestamp"]!, QdEventWire.FormatTime(e.Timestamp));
            Assert.Equal((string)want["source"]!, e.Source);
            Assert.Equal((int)want["hops"]!, e.Hops);
            Assert.Equal((string?)want["correlationId"], e.CorrelationId);
            Assert.Equal((string?)want["causationId"], e.CausationId);
            Assert.True(FlowVectors.Same(want["data"], QdEventWire.DataToJson(e.Data)), "data");
            Assert.True(FlowVectors.Same(want["audience"], QdEventWire.AudienceToJson(e.Audience)), "audience");
        }
        foreach (var doc in (JsonArray)section["refused"]!) Assert.Null(QdEventWire.FromCloudEvent(doc));
    }

    private static QdEvent Event(JsonObject o) => new()
    {
        Id = (string)o["id"]!, Type = (string)o["type"]!, Timestamp = DateTime.Parse((string)o["timestamp"]!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal),
        Data = ((JsonObject)o["data"]!).ToDictionary(p => p.Key, p => (object?)p.Value?.DeepClone()), Source = (string)o["source"]!, Hops = (int)o["hops"]!,
        CorrelationId = (string?)o["correlationId"], CausationId = (string?)o["causationId"], Audience = QdEventWire.AudienceFromJson((JsonObject)o["audience"]!),
    };

    [Fact]
    public void Audiences_EveryVector()
    {
        foreach (var node in EventsVectors.Section("audiences"))
        {
            var c = (JsonObject)node!;
            var spec = c["declaration"] == null ? null : QdEventAudienceSpec.FromJson(c["declaration"]);
            var publish = c["publish"] is JsonObject p
                ? new QdEventAudience((string?)p["permission"], (string?)p["userId"], p["userIds"] is JsonArray ids ? [.. ids.Select(i => (string)i!)] : null)
                : null;
            var principal = c["principal"] is JsonObject pr ? new QdPrincipal((string)pr["userId"]!, (string)pr["userId"]!, [.. ((JsonArray)pr["permissions"]!).Select(x => (string)x!)]) : null;
            var resolved = QdEventPolicy.Resolve(spec, publish);
            Assert.True((bool)c["delivered"]! == QdEventPolicy.Allows(resolved, principal, (bool)c["signInRequired"]!), (string)c["name"]!);
        }
    }

    [Fact]
    public void WireData_OnlyTheNamedProperties_AndTheSizeLimit()
    {
        foreach (var node in EventsVectors.Section("wireData"))
        {
            var c = (JsonObject)node!;
            var schema = c["schema"] as JsonObject;
            var data = (JsonObject)EventsVectors.Expand(c["data"])!;
            var wire = QdEventPolicy.LimitWireData(schema, data);
            if (c["wire"] != null) Assert.True(FlowVectors.Same(c["wire"], wire), $"{c["name"]}: {wire.ToJsonString()}");
            if (c["wireBytesAtMost"] != null) Assert.True(System.Text.Encoding.UTF8.GetByteCount(wire.ToJsonString(QdEventPolicy.WireJson)) <= (int)c["wireBytesAtMost"]!, (string)c["name"]!);
        }
    }

    [Fact]
    public void SocketFrames_EveryVector()
    {
        var count = 0;
        foreach (var node in EventsVectors.Section("socketFrames"))
        {
            var c = (JsonObject)node!;
            var protocol = new Qodalis.Server.Services.EventSocketProtocol();
            foreach (var stepNode in (JsonArray)c["steps"]!)
            {
                var step = (JsonObject)stepNode!;
                if (step["send"] != null)
                {
                    var text = step["send"] is JsonValue v && v.TryGetValue<string>(out var raw) ? raw : step["send"]!.ToJsonString();
                    var replies = protocol.Handle(text);
                    var expected = (JsonArray)step["replies"]!;
                    Assert.True(expected.Count == replies.Count, $"{c["name"]}: {text}");
                    for (var i = 0; i < replies.Count; i++)
                        Assert.True(FlowVectors.Same(expected[i], replies[i]), $"{c["name"]}: {text} -> {replies[i].ToJsonString()}");
                }
                else
                {
                    var expected = ((JsonArray)step["subs"]!).Select(x => (string)x!).ToArray();
                    Assert.True(expected.SequenceEqual(protocol.Matching((string)step["match"]!)), $"{c["name"]}: match {step["match"]}");
                }
                count++;
            }
        }
        Assert.True(count > 0);
    }

    [Fact]
    public void CustomTypes_EveryVector()
    {
        foreach (var node in EventsVectors.Section("customTypes"))
        {
            var c = (JsonObject)node!;
            var input = EventsVectors.Expand(c["input"]);
            var issues = new List<Qodalis.Server.Events.QdCustomTypeIssue>();
            var declaration = Qodalis.Server.Events.QdEventCustomTypes.Validate(input, issues);
            Assert.True((bool)c["valid"]! == (declaration != null), (string)c["name"]!);
            if (c["fields"] is JsonArray fields)
                Assert.True(fields.Select(f => (string)f!).SequenceEqual(issues.Select(x => x.Field).Distinct()), $"{c["name"]}: {string.Join(",", issues.Select(x => x.Field))}");
        }
    }
}
