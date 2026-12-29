using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>The step registry: the built-in metadata against the contract's table (section 7), ports, and the signature.</summary>
public sealed class FlowRegistryTests
{
    private static readonly FlowStepRegistry Registry = Build();

    private static FlowStepRegistry Build(Func<bool>? schedule = null)
    {
        var r = new FlowStepRegistry();
        FlowBuiltInSteps.Register(r, schedule);
        return r;
    }

    private static readonly Dictionary<string, (string Group, string[] Ports, string[] Required, string[] Permissions)> Table = new()
    {
        ["trigger.manual"] = ("trigger", ["out"], [], []),
        ["trigger.event"] = ("trigger", ["out"], ["event"], []),
        ["trigger.schedule"] = ("trigger", ["out"], ["cron"], []),
        ["trigger.webhook"] = ("trigger", ["out"], [], []),
        ["control.set"] = ("control", ["out"], ["values"], []),
        ["control.if"] = ("control", ["true", "false"], ["condition"], []),
        ["control.switch"] = ("control", ["default"], ["value", "cases"], []),
        ["control.wait"] = ("control", ["out"], [], []),
        ["control.end"] = ("control", [], [], []),
        ["control.fail"] = ("control", [], ["message"], []),
        ["control.assert"] = ("control", ["out"], ["condition"], []),
        ["control.subflow"] = ("control", ["out"], ["flow"], ["flows:run"]),
        ["control.loop"] = ("control", ["each", "done"], ["items"], []),
        ["control.waitForEvent"] = ("control", ["out", "timeout"], ["event", "timeout"], []),
        ["action.log"] = ("action", ["out"], ["message"], []),
        ["action.command"] = ("action", ["out"], ["command"], ["commands:execute"]),
        ["action.http"] = ("action", ["out"], ["url"], ["http:request"]),
        ["action.publishEvent"] = ("action", ["out"], ["event"], ["events:publish"]),
        ["action.notify"] = ("action", ["out"], ["title", "message"], []),
        ["cache.invalidate"] = ("action", ["out"], ["namespace"], ["flows:cache"]),
    };

    public static IEnumerable<object[]> Types() => Table.Keys.Select(k => new object[] { k });

    [Fact]
    public void RegistersExactlyTheTypesOfTheContract() =>
        Assert.Equal(Table.Keys.OrderBy(k => k, StringComparer.Ordinal), Registry.Catalog().Select(e => e.Type).OrderBy(k => k, StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(Types))]
    public void BuiltIn_GroupPortsRequiredFieldsAndPermissions(string type)
    {
        var expected = Table[type];
        var entry = Registry.Catalog().Single(e => e.Type == type);
        Assert.Equal(expected.Group, entry.Group);
        Assert.Equal(expected.Ports, entry.Ports);
        Assert.Equal(expected.Required, (entry.ConfigSchema["required"] as JsonArray)?.Select(r => (string)r!) ?? []);
        Assert.Equal(expected.Permissions, entry.RequiredPermissions);
        Assert.True(entry.Available);
        Assert.Equal("flows", entry.Plugin);
        Assert.NotEmpty(entry.Title);
        Assert.Equal("object", (string)entry.ConfigSchema["type"]!);
    }

    [Fact]
    public void ControlStepsAreInline_ActionsAreNot()
    {
        foreach (var type in new[] { "control.set", "control.if", "control.switch", "control.end", "control.fail", "control.assert", "control.loop", "action.log" }) Assert.True(Registry.Get(type)!.Inline, type);
        foreach (var type in new[] { "control.wait", "control.subflow", "control.waitForEvent", "action.command", "action.http", "action.publishEvent", "action.notify" }) Assert.False(Registry.Get(type)!.Inline, type);
    }

    [Fact]
    public void TriggerSchedule_IsAvailableOnlyWhenTheJobsPluginSaysSo()
    {
        var without = Build(() => false);
        Assert.False(without.Catalog().Single(e => e.Type == "trigger.schedule").Available);
        Assert.False(without.IsAvailable("trigger.schedule"));
        Assert.True(without.IsAvailable("trigger.manual"));
    }

    private static JsonObject Config(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void ControlSwitch_HasACasePortPerCaseInOrder_ThenDefault()
    {
        Assert.Equal(["case:a", "case:b", "default"], Registry.Ports("control.switch", Config("""{"cases":["a","b"]}""")));
        Assert.Equal(["default"], Registry.Ports("control.switch", Config("{}")));
        Assert.Equal(["case:a", "default"], Registry.Ports("control.switch", Config("""{"cases":["a","a",5]}""")));
    }

    [Fact]
    public void ANodeAlsoHasThePortError_ExceptTriggersControlEndAndControlFail()
    {
        Assert.Equal(["out", "error"], Registry.NodePorts("action.http"));
        Assert.Equal(["true", "false", "error"], Registry.NodePorts("control.if"));
        Assert.Equal(["case:x", "default", "error"], Registry.NodePorts("control.switch", Config("""{"cases":["x"]}""")));
        Assert.Equal(["out"], Registry.NodePorts("trigger.event"));
        Assert.Empty(Registry.NodePorts("control.end"));
        Assert.Empty(Registry.NodePorts("control.fail"));
        Assert.Empty(Registry.NodePorts("nope"));
    }

    private static FlowStepType Demo(string type, string title, string group = "demo") => new() { Type = type, Title = title, Group = group, ConfigSchema = new JsonObject() };

    [Fact]
    public void TheCatalog_AnswersThePluginThatAddedAType_AndSortsByGroupThenType()
    {
        var mine = Build();
        mine.Register(Demo("demo.echo", "Echo"), "demo");
        var catalog = mine.Catalog();
        Assert.Equal("demo", catalog.Single(e => e.Type == "demo.echo").Plugin);
        var keys = catalog.Select(e => $"{e.Group}/{e.Type}").ToList();
        Assert.Equal(keys.OrderBy(k => k.Split('/')[0], StringComparer.Ordinal).ThenBy(k => k.Split('/')[1], StringComparer.Ordinal), keys);
        mine.Unregister("demo.echo");
        Assert.False(mine.Has("demo.echo"));
    }

    [Fact]
    public void Register_ReplacesATypeOfTheSameName()
    {
        var mine = new FlowStepRegistry();
        mine.Register(Demo("demo.a", "A"));
        mine.Register(Demo("demo.a", "A2"), "demo");
        Assert.Equal("A2", mine.Get("demo.a")!.Title);
        Assert.Equal("demo", mine.PluginOf("demo.a"));
    }

    [Fact]
    public void Signature_ChangesWithRegistrationsAndAvailability()
    {
        var up = true;
        var mine = new FlowStepRegistry();
        var s0 = mine.Signature();
        mine.Register(new FlowStepType { Type = "demo.a", Title = "A", Group = "demo", ConfigSchema = new JsonObject(), Available = () => up });
        var s1 = mine.Signature();
        up = false;
        var s2 = mine.Signature();
        Assert.Equal(3, new[] { s0, s1, s2 }.Distinct().Count());
        Assert.Equal(s2, mine.Signature());
    }
}
