using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Plugins;
using Qodalis.Server.Abstractions.Secrets;

namespace Qodalis.Server.Plugins;

/// <summary>What applying the kept setup answers needs of the server.</summary>
public sealed class QdSetupApplyHost
{
    /// <summary>The config service the answers are written through; null where a <see cref="Write"/> is given instead.</summary>
    public IQdConfigService? Config { get; init; }

    /// <summary>
    /// Writes one section of one provider (replaces <see cref="Config"/>): how a plugin's boot settings are filled while the services are registered,
    /// before any config service exists. It throws <see cref="QdConfigException"/> for a change that does not validate.
    /// </summary>
    public Func<string, string, IReadOnlyDictionary<string, JsonNode?>, Task>? Write { get; init; }

    /// <summary>The vault is not readable yet: an answer typed as a secret is left in the file for the apply after the server started.</summary>
    public bool SkipTypedSecrets { get; init; }

    /// <summary>The unscoped vault (typed answers of <c>secret</c> settings wait in it as <c>setup:&lt;id&gt;:&lt;key&gt;</c>); null without a vault.</summary>
    public IQdSecrets? Secrets { get; init; }

    public required IQdPluginSetupAnswers Answers { get; init; }
    public required ILogger Logger { get; init; }
}

/// <summary>
/// Applies the setup wizard's kept answers to an installed plugin's settings once the config stores are loaded (before the plugin's own
/// check of its required settings). Ported from the Node server (<c>setup-apply.ts</c>); the answers are written through the config
/// service, so its validation, secret handling and audit hold.
/// </summary>
public static class QdSetupApply
{
    /// <summary>The identity the kept answers are written as (the audit entry names it).</summary>
    public static QdConfigContext Context { get; } = new(new QdConfigCaller(null, "plugin setup", null), _ => true, "api");

    private static async Task Forget(QdSetupApplyHost host, QdPluginSetupAnswer? answer)
    {
        if (answer?.Secret == null || host.Secrets == null) return;
        try
        {
            await host.Secrets.DeleteAsync(answer.Secret);
        }
        catch (Exception)
        {
            // already gone, or the vault is read-only: nothing to do
        }
    }

    private static async Task<(JsonNode? Value, string? Problem)> ValueOf(QdSetupApplyHost host, QdPluginSetupAnswer answer)
    {
        if (answer.SecretRef != null) return (new JsonObject { ["secretRef"] = answer.SecretRef }, null);
        if (answer.Secret == null) return (answer.Value?.DeepClone(), null);
        if (host.Secrets == null) return (null, "the secrets vault is not available");
        string? typed = null;
        try
        {
            typed = await host.Secrets.GetAsync(answer.Secret);
        }
        catch (Exception)
        {
            // treated as gone
        }
        return typed == null ? (null, "the secret kept for it is gone") : (JsonValue.Create(typed), null);
    }

    private static Task Drop(QdSetupApplyHost host, string plugin, string key) =>
        host.Answers.PutAsync(plugin, new Dictionary<string, QdPluginSetupAnswer?> { [key] = null });

    /// <summary>
    /// Applies the answers kept for a plugin to one settings provider: every kept answer whose key the provider declares in exactly one section is
    /// written to that section through the config service, as the person who set it up. A key declared in two sections is ambiguous and dropped.
    /// Applied and dropped answers leave the file. Returns the keys the provider claimed.
    /// </summary>
    public static async Task<IReadOnlyList<string>> ApplyAsync(QdSetupApplyHost host, string plugin, string providerId, IReadOnlyList<QdConfigSectionDefinition> sections)
    {
        var kept = host.Answers.Get(plugin);
        var claimed = new List<string>();
        var bySection = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var key in kept.Keys)
        {
            var declaring = sections.Where(s => s.Settings.Any(x => x.Key == key)).ToList();
            if (declaring.Count == 0) continue;
            claimed.Add(key);
            if (declaring.Count > 1)
            {
                host.Logger.LogWarning("{Plugin}: the setup answer for {Key} is dropped: {Provider} declares it in {Count} sections ({Sections})", plugin, key, providerId, declaring.Count, string.Join(", ", declaring.Select(s => s.Id)));
                await Forget(host, kept[key]);
                await Drop(host, plugin, key);
                continue;
            }
            if (!bySection.TryGetValue(declaring[0].Id, out var list)) bySection[declaring[0].Id] = list = [];
            list.Add(key);
        }
        foreach (var (sectionId, keys) in bySection)
        {
            var changes = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                if (host.SkipTypedSecrets && kept[key].Secret != null) continue;
                var (value, problem) = await ValueOf(host, kept[key]);
                if (problem != null)
                {
                    host.Logger.LogWarning("{Plugin}: the setup answer for {Provider}.{Section}.{Key} is dropped: {Problem}", plugin, providerId, sectionId, key, problem);
                    await Drop(host, plugin, key);
                }
                else changes[key] = value;
            }
            // A rejected key is dropped and the rest written (the service rejects a section as a whole)
            for (var attempt = 0; attempt < 2 && changes.Count > 0; attempt++)
            {
                try
                {
                    if (host.Write != null) await host.Write(providerId, sectionId, changes);
                    else await host.Config!.UpdateAsync(providerId, sectionId, new QdConfigUpdateRequest { Changes = changes }, Context);
                    foreach (var key in changes.Keys)
                    {
                        await Forget(host, kept[key]);
                        await Drop(host, plugin, key);
                    }
                    host.Logger.LogInformation("{Plugin}: applied the setup answers for {Provider}.{Section}: {Keys}", plugin, providerId, sectionId, string.Join(", ", changes.Keys));
                    break;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var errors = (ex as QdConfigException)?.Errors;
                    var bad = errors?.Keys.Where(changes.ContainsKey).ToList() ?? [];
                    if (bad.Count == 0 || attempt == 1)
                    {
                        host.Logger.LogWarning("{Plugin}: the setup answers for {Provider}.{Section} were not applied: {Error}", plugin, providerId, sectionId, ex.Message);
                        foreach (var key in changes.Keys.ToList())
                        {
                            await Forget(host, kept[key]);
                            await Drop(host, plugin, key);
                        }
                        break;
                    }
                    foreach (var key in bad)
                    {
                        host.Logger.LogWarning("{Plugin}: the setup answer for {Provider}.{Section}.{Key} is dropped: {Error}", plugin, providerId, sectionId, key, errors![key]);
                        await Forget(host, kept[key]);
                        await Drop(host, plugin, key);
                        changes.Remove(key);
                    }
                }
            }
        }
        return claimed;
    }

    /// <summary>
    /// At the end of a plugin's load: whatever no provider claimed is dropped (logged), the vault secrets of the dropped ones deleted, the entry removed.
    /// </summary>
    public static async Task FinishAsync(QdSetupApplyHost host, string plugin, string? reason = null)
    {
        foreach (var (key, answer) in host.Answers.Get(plugin))
        {
            host.Logger.LogWarning("{Plugin}: the setup answer for {Key} is dropped: {Reason}", plugin, key, reason ?? "the plugin declares no such setting");
            await Forget(host, answer);
        }
        await host.Answers.DeleteAsync(plugin);
    }
}
