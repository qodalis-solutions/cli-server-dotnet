using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Upgrade;

/// <summary>An official plugin installed at run time by 3.0.0 that 3.1.0 reinstalls under its new package name.</summary>
public sealed record QdPendingPluginUpgrade(string Name, string OldPackage, string OldVersion, string NewPackage);

/// <summary>
/// The plugins installed at run time, at the first start after the upgrade (spec 2026-12-29-qd-rename-design): an installed OFFICIAL plugin
/// (<c>Qodalis.Cli.Plugin.&lt;X&gt;</c>) is taken out of <c>installed.json</c> and its old folder removed, and recorded in <c>upgrade-pending.json</c> in the plugins folder;
/// the admin plugin installs it again under its new name (<c>Qodalis.Server.Plugin.&lt;X&gt;</c>, 3.1.0) with its settings kept (they are keyed by the plugin's id,
/// which does not change). A registry that cannot be reached leaves the entry for the next start. A plugin of anyone else built for 3.0 is left on disk, not loaded
/// (<see cref="BuiltForPreviousVersion"/>), and the usual "failed to load" notification names it, once.
/// </summary>
public static class QdPluginUpgrade
{
    /// <summary>The list of official plugins waiting for their reinstall, in the plugins folder.</summary>
    public const string PendingFile = "upgrade-pending.json";

    /// <summary>The new package of an official package of 3.0.0, or null for any other package.</summary>
    public static string? NewOfficialPackage(string package) =>
        package.StartsWith(QdPreviousNames.Package + ".Plugin.", StringComparison.Ordinal) ? QdPreviousNames.OfficialPackage(package) : null;

    /// <summary>
    /// Moves the official plugins of <paramref name="pluginsDir"/>'s <c>installed.json</c> to <see cref="PendingFile"/> (idempotent); answers the whole pending list.
    /// </summary>
    public static IReadOnlyList<QdPendingPluginUpgrade> Prepare(string pluginsDir, Action<string>? log = null)
    {
        var installed = Path.Combine(pluginsDir, "installed.json");
        log ??= line => Console.Error.WriteLine(line);
        var pending = ReadPending(pluginsDir).ToList();
        if (File.Exists(installed))
        {
            JsonNode? root;
            try
            {
                root = JsonNode.Parse(File.ReadAllText(installed));
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // Not read: the file and the plugins in it stay as they are, and the next start tries again
                log($"[qd-upgrade] {installed} could not be read ({ex.Message}); the installed plugins are left as they are and the upgrade of them waits for a start that can read it");
                return pending;
            }
            if (root?["plugins"] is JsonArray plugins)
            {
                var moved = false;
                for (var i = plugins.Count - 1; i >= 0; i--)
                {
                    var package = plugins[i]?["package"]?.GetValue<string>();
                    if (package == null || NewOfficialPackage(package) is not { } renamed) continue;
                    var name = plugins[i]!["name"]?.GetValue<string>() ?? package;
                    var version = plugins[i]!["version"]?.GetValue<string>() ?? "";
                    if (!pending.Any(p => p.Name == name)) pending.Add(new QdPendingPluginUpgrade(name, package, version, renamed));
                    plugins.RemoveAt(i);
                    moved = true;
                    var folder = Path.Combine(pluginsDir, package);
                    if (Directory.Exists(folder))
                    {
                        try
                        {
                            Directory.Delete(folder, recursive: true);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            // left for the sweep of stale folders at the next start
                        }
                    }
                    log($"[qd-upgrade] the official plugin {name} ({package} {version}) is reinstalled as {renamed} (3.1.0)");
                }
                if (moved)
                {
                    WritePending(pluginsDir, pending);
                    WriteAtomically(installed, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
                }
            }
        }
        return pending;
    }

    /// <summary>The official plugins waiting for their reinstall.</summary>
    public static IReadOnlyList<QdPendingPluginUpgrade> ReadPending(string pluginsDir)
    {
        var file = Path.Combine(pluginsDir, PendingFile);
        if (!File.Exists(file)) return [];
        try
        {
            return JsonNode.Parse(File.ReadAllText(file))?["plugins"]?.AsArray()
                .Select(n => new QdPendingPluginUpgrade(n!["name"]!.GetValue<string>(), n["oldPackage"]!.GetValue<string>(), n["oldVersion"]?.GetValue<string>() ?? "",
                    n["newPackage"]!.GetValue<string>())).ToList() ?? [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException or NullReferenceException)
        {
            return [];
        }
    }

    /// <summary>Writes the pending list (deletes the file when it is empty).</summary>
    public static void WritePending(string pluginsDir, IReadOnlyList<QdPendingPluginUpgrade> pending)
    {
        var file = Path.Combine(pluginsDir, PendingFile);
        if (pending.Count == 0)
        {
            File.Delete(file);
            return;
        }
        Directory.CreateDirectory(pluginsDir);
        var plugins = new JsonArray(pending.Select(p => (JsonNode?)new JsonObject
        {
            ["name"] = p.Name, ["oldPackage"] = p.OldPackage, ["oldVersion"] = p.OldVersion, ["newPackage"] = p.NewPackage,
        }).ToArray());
        WriteAtomically(file, new JsonObject { ["plugins"] = plugins }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    /// <summary>Writes <paramref name="text"/> to a temporary file in the same folder and moves it over <paramref name="file"/>: a crash leaves the old file or the new one, never half of one.</summary>
    private static void WriteAtomically(string file, string text)
    {
        var temp = $"{file}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    /// <summary>
    /// True when an assembly in <paramref name="folder"/> references <c>Qodalis.Cli</c> or <c>Qodalis.Cli.Abstractions</c>: a plugin built for server 3.0 (it cannot bind to this one).
    /// </summary>
    public static bool BuiltForPreviousVersion(string folder)
    {
        if (!Directory.Exists(folder)) return false;
        foreach (var dll in Directory.EnumerateFiles(folder, "*.dll", SearchOption.AllDirectories))
        {
            try
            {
                using var stream = File.OpenRead(dll);
                using var pe = new PEReader(stream);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                foreach (var handle in reader.AssemblyReferences)
                {
                    var name = reader.GetString(reader.GetAssemblyReference(handle).Name);
                    if (name is QdPreviousNames.Package or QdPreviousNames.Package + ".Abstractions") return true;
                }
            }
            catch (Exception ex) when (ex is BadImageFormatException or IOException or InvalidOperationException)
            {
                // not a managed assembly
            }
        }
        return false;
    }
}
