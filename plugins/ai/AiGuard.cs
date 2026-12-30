using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>
/// The own-settings guard (spec section 4.5): a call whose target is the configuration of the plugins <c>ai</c> or <c>ai-*</c> is refused before any approval. It keeps the
/// assistant from loosening its own lists by mistake or because a tool result told it to; it is not the security boundary (the person's permissions and the approval are).
/// </summary>
public static partial class AiGuard
{
    /// <summary>What the model gets for a refused call.</summary>
    public const string OwnSettingsMessage = AiSentences.OwnSettings;

    [GeneratedRegex(@"^ai(-.+)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OwnId();

    [GeneratedRegex(@"_(get|list|show|read|schema|info)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Reads();

    [GeneratedRegex(@"^(config_|plugins_settings|admin_plugins_settings)", RegexOptions.CultureInvariant)]
    private static partial Regex SettingsTool();

    private static bool IsSettingsTool(string tool) => SettingsTool().IsMatch(tool) && !Reads().IsMatch(tool);

    private static string? Text(JsonObject args, string key) => args[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// True when the call targets the settings of an <c>ai</c> plugin: the argument <c>provider</c>, <c>section</c>, <c>plugin</c> or <c>id</c> names one, or the first word of
    /// <c>value</c> / <c>path</c> (a command tool's positional input, <c>&lt;provider&gt;.&lt;section&gt;.&lt;key&gt; &lt;value&gt;</c> or <c>&lt;plugin&gt; ...</c>) starts its path with one.
    /// Only the provider and section parts of a path count, never the key.
    /// </summary>
    public static bool TargetsOwnSettings(string tool, JsonObject args)
    {
        if (!IsSettingsTool(tool)) return false;
        var targets = new List<string>();
        foreach (var key in new[] { "provider", "section", "plugin", "id" })
            if (Text(args, key) is { } v) targets.Add(v.Trim());
        foreach (var key in new[] { "value", "path" })
        {
            if (Text(args, key) is not { } v) continue;
            var words = v.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            targets.AddRange((words.Length > 0 ? words[0] : "").Split('.').Take(2));
        }
        return targets.Any(t => OwnId().IsMatch(t));
    }
}
