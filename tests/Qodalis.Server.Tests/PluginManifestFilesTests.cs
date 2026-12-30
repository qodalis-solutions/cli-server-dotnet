using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Plugins;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>
/// <c>plugins/&lt;name&gt;/qodalis.json</c> is what a plugin tells the Plugin store and the server before its assembly loads (its settings, its load order, its
/// setup wizard). The settings and the order come from the plugin's C# (<c>Settings</c> of its entry, <c>[QdPlugin(Order = ...)]</c>); a hand-written
/// <c>setup</c> block stays. These tests fail when a file is behind its code; <c>scripts/sync-plugin-manifests.sh</c> (<c>QD_SYNC_PLUGIN_MANIFESTS=1</c>) writes them.
/// The equivalent of server-node's <c>plugin-config-manifest</c> test. A plugin whose settings are only built inside <c>Register</c> (no static <c>Settings</c>
/// on its entry) cannot be generated without running it: it keeps no generated file.
/// </summary>
public class PluginManifestFilesTests
{
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed record Plugin(string Directory, string Id, Type Entry, IReadOnlyList<QdConfigSettingDefinition> Settings, int Order, IReadOnlyList<string> SetupRequired);

    private static string PluginsRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (Directory.Exists(Path.Combine(dir.FullName, "plugins")) && Directory.Exists(Path.Combine(dir.FullName, "src", "Qodalis.Server"))) return Path.Combine(dir.FullName, "plugins");
        throw new InvalidOperationException("the plugins folder was not found above " + AppContext.BaseDirectory);
    }

    /// <summary>Every plugin of the repository that has an entry point with static settings.</summary>
    private static List<Plugin> Plugins()
    {
        var root = PluginsRoot();
        var found = new List<Plugin>();
        foreach (var dir in Directory.GetDirectories(root).OrderBy(d => d, StringComparer.Ordinal))
        {
            var csproj = Directory.GetFiles(dir, "*.csproj").FirstOrDefault();
            if (csproj == null) continue;
            Assembly assembly;
            try
            {
                assembly = Assembly.Load(Path.GetFileNameWithoutExtension(csproj));
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            var attribute = assembly.GetCustomAttribute<QdPluginAttribute>();
            if (attribute == null) continue;
            var settings = SettingsOf(attribute.EntryType);
            found.Add(new Plugin(dir, attribute.Id ?? assembly.GetName().Name!, attribute.EntryType, settings ?? [], attribute.Order,
                attribute.EntryType.GetProperty("SetupRequired", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IReadOnlyList<string> ?? []));
        }
        return found;
    }

    /// <summary>The settings an entry declares: its static <c>Settings</c> property, or its static <c>Settings(apply)</c> method (called without the apply callback).</summary>
    private static IReadOnlyList<QdConfigSettingDefinition>? SettingsOf(Type entry)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        if (entry.GetProperty("Settings", flags)?.GetValue(null) is IEnumerable<QdConfigSettingDefinition> declared) return [.. declared];
        var method = entry.GetMethod("Settings", flags);
        if (method == null) return null;
        var args = method.GetParameters().Select(p => p.HasDefaultValue ? p.DefaultValue : null).ToArray();
        return method.Invoke(null, args) is IEnumerable<QdConfigSettingDefinition> built ? [.. built] : null;
    }

    /// <summary>The file a plugin should have: the order when it is not the default, the settings, and the hand-written <c>setup</c> block of the current file.</summary>
    private static JsonObject? Expected(Plugin plugin, JsonObject? current)
    {
        var setup = current?["setup"];
        if (plugin.Settings.Count == 0 && setup == null) return null;
        var next = new JsonObject();
        if (plugin.Order != QdPluginOrder.Default) next["order"] = plugin.Order;
        if (plugin.Settings.Count > 0) next["config"] = QdPluginManifestEntries.ConfigOf(plugin.Settings, plugin.SetupRequired);
        if (setup != null) next["setup"] = setup.DeepClone();
        return next;
    }

    private static string Text(JsonObject manifest) => manifest.ToJsonString(Indented) + "\n";

    private static JsonObject? Current(string file)
    {
        if (!File.Exists(file)) return null;
        return JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
    }

    [Fact]
    public void Plugins_were_found()
    {
        var plugins = Plugins();
        Assert.True(plugins.Count > 30, $"found {plugins.Count} plugins");
        Assert.Contains(plugins, p => p.Id == "weather" && p.Settings.Count == 1);
    }

    [Fact]
    public void Every_plugins_qodalis_json_matches_its_code()
    {
        var sync = Environment.GetEnvironmentVariable("QD_SYNC_PLUGIN_MANIFESTS") == "1";
        var behind = new List<string>();
        foreach (var plugin in Plugins())
        {
            var file = Path.Combine(plugin.Directory, QdPluginManifestFile.FileName);
            var current = Current(file);
            var expected = Expected(plugin, current);
            if (expected == null)
            {
                if (current != null && sync && current["setup"] == null) File.Delete(file);
                else if (current != null && !sync && current["setup"] == null) behind.Add($"{plugin.Id}: {QdPluginManifestFile.FileName} should not exist (it declares nothing)");
                continue;
            }
            var wanted = Text(expected);
            if (File.Exists(file) && File.ReadAllText(file) == wanted) continue;
            if (sync) File.WriteAllText(file, wanted);
            else behind.Add($"{plugin.Id}: {QdPluginManifestFile.FileName} is behind its settings; run scripts/sync-plugin-manifests.sh");
        }
        Assert.True(behind.Count == 0, string.Join("\n", behind));
    }

    [Fact]
    public void A_required_setting_without_a_default_sets_needsConfiguration()
    {
        var config = QdPluginManifestEntries.ConfigOf(
        [
            new QdConfigSettingDefinition { Key = "name", Type = QdConfigEntryTypes.String, Default = "x", Validation = new QdConfigValidation { Required = true } },
            new QdConfigSettingDefinition { Key = "apiKey", Type = QdConfigEntryTypes.Secret, Required = true },
        ]);
        Assert.True(config["needsConfiguration"]!.GetValue<bool>());
        var entries = config["entries"]!.AsArray();
        Assert.Null(entries[1]!["default"]);
        Assert.True(entries[1]!["sensitive"]!.GetValue<bool>());
        Assert.True(entries[0]!["required"]!.GetValue<bool>());

        var plain = QdPluginManifestEntries.ConfigOf([new QdConfigSettingDefinition { Key = "name", Type = QdConfigEntryTypes.String, Default = "x" }]);
        Assert.Null(plain["needsConfiguration"]);
    }

    [Fact]
    public void An_entry_round_trips_through_its_definition()
    {
        var definition = new QdConfigSettingDefinition
        {
            Key = "mode", Label = "Mode", Type = QdConfigEntryTypes.String, Default = "a", RequiresRestart = true, Advanced = true,
            Choices = new QdConfigChoicesDeclaration { Provider = "connections" },
        };
        var entry = (JsonObject)QdPluginManifestEntries.ConfigOf([definition])["entries"]!.AsArray()[0]!;
        var back = QdPluginManifestEntries.DefinitionOf(entry)!;
        Assert.Equal("mode", back.Key);
        Assert.Equal("Mode", back.Label);
        Assert.True(back.RequiresRestart);
        Assert.True(back.Advanced);
        Assert.Equal("connections", back.Choices!.Provider);
    }
}
