using Qodalis.Server.Tools;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>Which tools the model gets (spec section 4.5): the visible ones filtered by the settings, then, past 40, a selection. Pure functions; the vectors file (<c>toolList</c>) holds the cases.</summary>
public static class AiToolList
{
    /// <summary>The most tools listed to the model before it has to search for the others.</summary>
    public const int MaxListedTools = 40;

    /// <summary>The shell tools: they are left out of the list unless the setting <c>shell</c> is on.</summary>
    public static readonly IReadOnlyList<string> ShellTools = ["shell_run", "shell_start", "shell_read", "shell_stop"];

    /// <summary>A list entry matches a name when they are equal, or the entry ends in <c>*</c> and is a prefix of the name; case is ignored.</summary>
    public static bool Matches(string name, IEnumerable<string> entries)
    {
        foreach (var entry in entries)
        {
            if (entry.EndsWith('*') ? name.StartsWith(entry[..^1], StringComparison.OrdinalIgnoreCase) : string.Equals(name, entry, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>The visible tools after the settings: the allow-list <c>tools</c> (empty: all), then <c>exclude</c>, and no shell tool unless <c>shell</c>.</summary>
    public static List<QdToolInfo> FilterVisible(IEnumerable<QdToolInfo> tools, AiSettings settings)
    {
        var list = new List<QdToolInfo>();
        foreach (var t in tools)
        {
            if (!settings.Shell && ShellTools.Contains(t.Name)) continue;
            if (settings.Tools.Count > 0 && !Matches(t.Name, settings.Tools)) continue;
            if (Matches(t.Name, settings.Exclude)) continue;
            list.Add(t);
        }
        return list;
    }

    /// <summary>
    /// The tools of one model call. Up to 40 visible: all of them and the built-ins. More: the built-ins, <c>server_info</c>, the tools of the provider that owns the current page, and
    /// the tools the conversation loaded (the ones no longer visible are dropped). Sorted by name (ordinal) so the prompt prefix is stable.
    /// </summary>
    public static List<QdToolInfo> Select(IReadOnlyList<QdToolInfo> visible, IReadOnlyList<QdToolInfo> builtin, string? pagePlugin = null, IReadOnlyCollection<string>? loaded = null)
    {
        var chosen = new Dictionary<string, QdToolInfo>(StringComparer.Ordinal);
        foreach (var t in builtin) chosen.TryAdd(t.Name, t);
        if (visible.Count <= MaxListedTools)
            foreach (var t in visible) chosen.TryAdd(t.Name, t);
        else
            foreach (var t in visible)
                if (t.Name == "server_info" || (pagePlugin is not null && t.Provider == pagePlugin) || (loaded?.Contains(t.Name) ?? false)) chosen.TryAdd(t.Name, t);
        return [.. chosen.Values.OrderBy(t => t.Name, StringComparer.Ordinal)];
    }
}
