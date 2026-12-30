using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Plugins;

namespace Qodalis.Server.Plugins;

/// <summary>
/// The answers of the setup wizard kept for server plugins that have not loaded yet, in <c>&lt;data dir&gt;/server-plugins/setup-answers.json</c>
/// (mode 0600 on Unix, written atomically), by plugin id, each under its manifest key; the same layout as the Node server
/// (<c>{ "plugins": { id: { key: { "value": ... } | { "secret": name } | { "secretRef": name } } } }</c>), so a data folder is portable.
/// A secret typed as a value is never in the file: it holds the name of the vault secret <c>setup:&lt;id&gt;:&lt;key&gt;</c>.
/// </summary>
public sealed class QdSetupAnswers(string dir, ILogger? logger = null) : IQdPluginSetupAnswers
{
    /// <summary>The file of the kept answers, in the server plugins folder.</summary>
    public const string FileName = "setup-answers.json";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly object _lock = new();
    private readonly ILogger _logger = logger ?? NullLogger.Instance;

    /// <summary>The file's path.</summary>
    public string File => Path.Combine(dir, FileName);

    private static bool IsAnswer(JsonNode? node, out QdPluginSetupAnswer answer)
    {
        answer = null!;
        if (node is not JsonObject o) return false;
        if (o.ContainsKey("secret"))
        {
            if (o["secret"] is JsonValue v && v.TryGetValue<string>(out var name) && name != "") answer = QdPluginSetupAnswer.OfSecret(name);
            return answer != null;
        }
        if (o.ContainsKey("secretRef"))
        {
            if (o["secretRef"] is JsonValue v && v.TryGetValue<string>(out var name) && name != "") answer = QdPluginSetupAnswer.OfSecretRef(name);
            return answer != null;
        }
        if (!o.ContainsKey("value")) return false;
        answer = QdPluginSetupAnswer.OfValue(o["value"]?.DeepClone());
        return true;
    }

    private static JsonNode ToJson(QdPluginSetupAnswer a) =>
        a.Secret != null ? new JsonObject { ["secret"] = a.Secret }
        : a.SecretRef != null ? new JsonObject { ["secretRef"] = a.SecretRef }
        : new JsonObject { ["value"] = a.Value?.DeepClone() };

    private Dictionary<string, Dictionary<string, QdPluginSetupAnswer>> Read()
    {
        var result = new Dictionary<string, Dictionary<string, QdPluginSetupAnswer>>(StringComparer.Ordinal);
        if (!System.IO.File.Exists(File)) return result;
        JsonNode? plugins;
        try
        {
            plugins = (JsonNode.Parse(System.IO.File.ReadAllText(File)) as JsonObject)?["plugins"];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("{File} is not readable JSON: {Error}", File, ex.Message);
            return result;
        }
        if (plugins is not JsonObject map) return result;
        foreach (var (plugin, answers) in map)
        {
            if (answers is not JsonObject o) continue;
            var kept = new Dictionary<string, QdPluginSetupAnswer>(StringComparer.Ordinal);
            foreach (var (key, node) in o) if (IsAnswer(node, out var answer)) kept[key] = answer;
            if (kept.Count > 0) result[plugin] = kept;
        }
        return result;
    }

    private void Write(Dictionary<string, Dictionary<string, QdPluginSetupAnswer>> plugins)
    {
        if (plugins.Count == 0)
        {
            if (System.IO.File.Exists(File)) System.IO.File.Delete(File);
            return;
        }
        Directory.CreateDirectory(dir);
        var root = new JsonObject();
        var map = new JsonObject();
        foreach (var (plugin, answers) in plugins)
        {
            var o = new JsonObject();
            foreach (var (key, answer) in answers) o[key] = ToJson(answer);
            map[plugin] = o;
        }
        root["plugins"] = map;
        var temp = $"{File}.{Environment.ProcessId}.{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4))}.tmp";
        try
        {
            // Created with the final mode: the answers are never readable by others, not even for a moment
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false))) writer.Write(root.ToJsonString(Indented) + "\n");
            System.IO.File.Move(temp, File, overwrite: true);
        }
        catch
        {
            try
            {
                System.IO.File.Delete(temp);
            }
            catch (IOException)
            {
            }
            throw;
        }
    }

    private void Change(Action<Dictionary<string, Dictionary<string, QdPluginSetupAnswer>>> change)
    {
        lock (_lock)
        {
            var plugins = Read();
            change(plugins);
            Write(plugins);
        }
    }

    public IReadOnlyDictionary<string, QdPluginSetupAnswer> Get(string plugin)
    {
        lock (_lock) return Read().TryGetValue(plugin, out var kept) ? new Dictionary<string, QdPluginSetupAnswer>(kept, StringComparer.Ordinal) : new Dictionary<string, QdPluginSetupAnswer>(StringComparer.Ordinal);
    }

    /// <summary>The plugins that have kept answers.</summary>
    public IReadOnlyList<string> Plugins()
    {
        lock (_lock) return [.. Read().Keys];
    }

    public Task PutAsync(string plugin, IReadOnlyDictionary<string, QdPluginSetupAnswer?> answers)
    {
        Change(plugins =>
        {
            var kept = plugins.TryGetValue(plugin, out var existing) ? new Dictionary<string, QdPluginSetupAnswer>(existing, StringComparer.Ordinal) : new Dictionary<string, QdPluginSetupAnswer>(StringComparer.Ordinal);
            foreach (var (key, answer) in answers)
            {
                if (answer == null) kept.Remove(key);
                else kept[key] = answer;
            }
            if (kept.Count > 0) plugins[plugin] = kept;
            else plugins.Remove(plugin);
        });
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string plugin)
    {
        Change(plugins => plugins.Remove(plugin));
        return Task.CompletedTask;
    }
}
