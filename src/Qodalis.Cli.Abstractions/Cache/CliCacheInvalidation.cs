using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Cli.Abstractions.Cache;

/// <summary>What a cache change announces (contract 35.3): the full names of the keys, tags and prefixes; <see cref="Pending"/> is the Redis hybrid's mark of a delete Redis refused.</summary>
public sealed record CliCacheChange
{
    public IReadOnlyList<string>? Keys { get; init; }
    public IReadOnlyList<string>? Tags { get; init; }
    public IReadOnlyList<string>? Prefixes { get; init; }
    public bool Pending { get; init; }
}

/// <summary>What a copy that receives <c>cache:invalidated</c> removes.</summary>
public sealed record CliCacheTargets(IReadOnlyList<string> Keys, IReadOnlyList<string> Tags, IReadOnlyList<string> Prefixes);

/// <summary>
/// The data of <c>cache:invalidated</c> (internal, no history, no flow triggers): <c>{ origin, namespace?, keys?, tags?, prefixes?, all?, pending? }</c>. Keys, tags and
/// prefixes are full names (<c>&lt;namespace&gt;:&lt;name&gt;</c>); <c>all</c> with a <c>namespace</c> is every entry of it, without one every entry. Used by the cache
/// service for a store that is not shared and by the Redis hybrid store, so both say the same thing; the same in the Node and Python servers (shared vectors).
/// </summary>
public static class CliCacheInvalidation
{
    /// <summary>At most this many keys in one event; more keys of a namespace become <c>all</c> for that namespace.</summary>
    public const int MaxKeys = 100;

    /// <summary>The events that announce a change: one per namespace it touches.</summary>
    public static IReadOnlyList<Dictionary<string, object?>> Events(string origin, CliCacheChange change)
    {
        var output = new List<Dictionary<string, object?>>();
        Dictionary<string, object?> Event(string? ns)
        {
            var data = new Dictionary<string, object?> { ["origin"] = origin };
            if (ns != null) data["namespace"] = ns;
            return data;
        }
        void Add(Dictionary<string, object?> data)
        {
            if (change.Pending) data["pending"] = true;
            output.Add(data);
        }

        var byNamespace = new List<(string Namespace, List<string> Keys)>();
        foreach (var key in change.Keys ?? [])
        {
            var ns = CliCacheLimitsAndNames.NamespaceOf(key);
            var group = byNamespace.Find(g => g.Namespace == ns);
            if (group.Keys == null) byNamespace.Add(group = (ns, []));
            group.Keys.Add(key);
        }
        foreach (var (ns, keys) in byNamespace)
        {
            if (ns == "default")
            {
                // Keys without a `:` have no prefix to clear: they go in events of at most 100
                for (var i = 0; i < keys.Count; i += MaxKeys)
                {
                    var data = Event(ns);
                    data["keys"] = keys.Skip(i).Take(MaxKeys).ToList();
                    Add(data);
                }
            }
            else if (keys.Count > MaxKeys)
            {
                var data = Event(ns);
                data["all"] = true;
                Add(data);
            }
            else
            {
                var data = Event(ns);
                data["keys"] = keys;
                Add(data);
            }
        }
        foreach (var tag in change.Tags ?? [])
        {
            var data = Event(CliCacheLimitsAndNames.NamespaceOf(tag));
            data["tags"] = new List<string> { tag };
            Add(data);
        }
        foreach (var prefix in change.Prefixes ?? [])
        {
            if (prefix.Length == 0)
            {
                var data = Event(null);
                data["all"] = true;
                Add(data);
            }
            else if (prefix.EndsWith(':') && prefix.IndexOf(':') == prefix.Length - 1 && prefix.Length > 1)
            {
                var data = Event(prefix[..^1]);
                data["all"] = true;
                Add(data);
            }
            else
            {
                var data = Event(prefix.Contains(':') ? CliCacheLimitsAndNames.NamespaceOf(prefix) : null);
                data["prefixes"] = new List<string> { prefix };
                Add(data);
            }
        }
        return output;
    }

    /// <summary>What a copy that receives the event removes: the keys, the tags and the prefixes (<c>all</c> is a prefix: the namespace's, or the empty one).</summary>
    public static CliCacheTargets Targets(IReadOnlyDictionary<string, object?> data)
    {
        var prefixes = List(data, "prefixes");
        if (Flag(data, "all")) prefixes.Add(data.TryGetValue("namespace", out var ns) && Text(ns) is { Length: > 0 } name ? $"{name}:" : "");
        return new CliCacheTargets(List(data, "keys"), List(data, "tags"), prefixes);
    }

    /// <summary>Whether the event is marked <c>pending</c> (a delete Redis refused).</summary>
    public static bool IsPending(IReadOnlyDictionary<string, object?> data) => Flag(data, "pending");

    private static bool Flag(IReadOnlyDictionary<string, object?> data, string name) =>
        data.TryGetValue(name, out var value) && value switch
        {
            bool b => b,
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonNode node => node.GetValueKind() == JsonValueKind.True,
            _ => false,
        };

    private static List<string> List(IReadOnlyDictionary<string, object?> data, string name)
    {
        if (!data.TryGetValue(name, out var value) || value == null) return [];
        return value switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } json => json.EnumerateArray().Select(x => Text(x)).OfType<string>().ToList(),
            JsonArray array => array.Select(x => Text(x)).OfType<string>().ToList(),
            IEnumerable items and not string => items.Cast<object?>().Select(Text).OfType<string>().ToList(),
            _ => [],
        };
    }

    /// <summary>One item: a string as it is, or a JSON string (what a transport that read the event back gives).</summary>
    private static string? Text(object? item) => item switch
    {
        string text => text,
        JsonNode node when node.GetValueKind() == JsonValueKind.String => node.GetValue<string>(),
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString(),
        _ => null,
    };
}
