using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugin.Docker;
using Qodalis.Server.Plugin.Identity;
using Qodalis.Server.Plugin.Jobs;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Reports;
using Qodalis.Server.Plugin.Tasks;
using Qodalis.Server.Plugin.Users;
using Qodalis.Server.Plugins;
using Xunit;

namespace Qodalis.Server.Tests.Settings;

/// <summary>
/// "Nothing a person stored changes meaning" (spec 3b; the counterpart of Node's <c>settings-forms.test.ts</c> against <c>fixtures/settings-beta59.json</c>): the key, type, default, restart rule, writability and
/// validation of every setting of the plugins whose forms were reworked, taken from the branch BEFORE the forms were reworked (<c>settings-pinned-before-forms.json</c>, written by this test class with
/// <c>QD_WRITE_SETTINGS_PIN=&lt;path&gt;</c> on that code and never edited since). A form change adds hints and choices; it never changes one of these.
/// </summary>
public sealed class SettingsPinTests
{
    internal static Dictionary<string, IReadOnlyList<QdConfigSettingDefinition>> Now() => new()
    {
        ["docker"] = DockerSettingsReader.Definitions,
        ["tasks"] = TasksPluginEntry.Settings,
        ["flows"] = Qodalis.Server.Plugin.Flows.FlowsPluginEntry.Settings,
        ["jobs"] = JobsPluginEntry.Settings,
        ["reports"] = ReportsPluginEntry.Settings,
        ["data-explorer"] = DataExplorerPluginEntry.Settings,
        ["messaging"] = MessagingPluginEntry.Settings,
        ["content"] = Qodalis.Server.Plugin.Content.ContentPluginEntry.Settings,
        ["identity"] = IdentitySettings.Definitions(new IdentityOptions()),
        ["users"] = UsersPluginEntry.Settings,
    };

    private static JsonObject Describe(QdConfigSettingDefinition d)
    {
        var o = new JsonObject
        {
            ["type"] = d.Type,
            ["default"] = d.Default?.DeepClone(),
            ["requiresRestart"] = d.RequiresRestart,
            ["mutable"] = d.Mutable,
            ["validation"] = d.Validation == null ? null : JsonSerializer.SerializeToNode(d.Validation),
        };
        return o;
    }

    [Fact]
    public void WriteThePin_WhenAsked()
    {
        var path = Environment.GetEnvironmentVariable("QD_WRITE_SETTINGS_PIN");
        if (string.IsNullOrEmpty(path)) return;
        var root = new JsonObject();
        foreach (var (plugin, defs) in Now().OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            var o = new JsonObject();
            foreach (var d in defs) o[d.Key] = Describe(d);
            root[plugin] = o;
        }
        File.WriteAllText(path, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    private static JsonObject Pin() => (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "connections-and-secrets-fixtures", "settings-pinned-before-forms.json")))!;

    /// <summary>The two settings that changed type on purpose in Node (a secret is no longer returned; a development provider is a choice): see <see cref="Retyped"/>.</summary>
    internal static readonly Dictionary<string, Dictionary<string, string>> Retyped = new()
    {
        ["messaging"] = new() { ["secret"] = "secret", ["devProvider"] = "enum" },
    };

    public static IEnumerable<object[]> Plugins() => Now().Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(Plugins))]
    public void EveryKeyOfTheBranchBeforeTheFormsIsStillThere_WithItsDefaultRestartRuleWritabilityAndValidation(string plugin)
    {
        var pin = (JsonObject)Pin()[plugin]!;
        var current = Now()[plugin].ToDictionary(d => d.Key);
        Assert.Equal(pin.Select(kv => kv.Key).Order(StringComparer.Ordinal), current.Keys.Order(StringComparer.Ordinal));
        foreach (var (key, was) in pin)
        {
            var c = current[key];
            var retyped = Retyped.GetValueOrDefault(plugin)?.GetValueOrDefault(key);
            Assert.True(retyped != null ? c.Type == retyped : c.Type == was!["type"]!.GetValue<string>(), $"{plugin}.{key} type {c.Type}");
            Assert.True(JsonNode.DeepEquals(was!["default"], c.Default), $"{plugin}.{key} default: was {was["default"]?.ToJsonString()} is {c.Default?.ToJsonString()}");
            Assert.Equal(was["requiresRestart"]!.GetValue<bool>(), c.RequiresRestart);
            Assert.Equal(was["mutable"]!.GetValue<bool>(), c.Mutable);
            if (retyped == null)
            {
                var now = c.Validation == null ? null : JsonSerializer.SerializeToNode(c.Validation);
                Assert.True(JsonNode.DeepEquals(was["validation"], now), $"{plugin}.{key} validation: was {was["validation"]?.ToJsonString()} is {now?.ToJsonString()}");
            }
        }
    }
}
