using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services.DataExplorerPolicyParts;

/// <summary>The Redis checks: the read commands, the keys a command names, repeated scan options.</summary>
internal static class RedisPolicy
{
    /// <summary>The read commands: the ones this policy always allowed, the Redis provider's, and the scans, <c>XRANGE</c>, <c>OBJECT</c> and <c>MEMORY</c> (the last two by subcommand).</summary>
    internal static readonly HashSet<string> Read = new(StringComparer.Ordinal)
    {
        "GET", "MGET", "STRLEN", "GETRANGE", "HGET", "HMGET", "HGETALL", "HKEYS", "HVALS", "HLEN", "HEXISTS", "LRANGE",
        "LLEN", "LINDEX", "SMEMBERS", "SCARD", "SISMEMBER", "ZRANGE", "ZRANGEBYSCORE", "ZREVRANGE", "ZCARD", "ZSCORE",
        "TTL", "PTTL", "EXISTS", "TYPE", "KEYS", "SCAN", "INFO", "DBSIZE", "PING",
        "HSCAN", "SSCAN", "ZSCAN", "XRANGE", "OBJECT", "MEMORY",
        // Added by the final review: what the Python and .NET sources allowed before the three lists were unified
        "SRANDMEMBER", "ZRANGEBYLEX", "ZREVRANGEBYSCORE", "ZRANK", "ZREVRANK", "ZCOUNT", "XREVRANGE", "XREAD", "TIME", "CLIENT", "XLEN",
    };

    /// <summary>
    /// The commands that change data and that a writable Redis source runs. A statement whose command is not here (a command the
    /// provider refuses, a misspelling) runs nothing, so the executor does not ask for a confirmation of it.
    /// </summary>
    internal static readonly HashSet<string> Write = new(StringComparer.Ordinal)
    {
        "SET", "MSET", "INCR", "DECR", "INCRBY", "DECRBY", "APPEND", "HSET", "HMSET", "HDEL", "LPUSH", "RPUSH", "LPOP", "RPOP",
        "SADD", "SREM", "ZADD", "ZREM", "DEL", "EXPIRE",
        "SETEX", "PSETEX", "SETNX", "UNLINK", "RENAME", "PEXPIRE", "EXPIREAT", "PERSIST", "LSET", "LREM", "SMOVE", "ZINCRBY", "INCRBYFLOAT",
    };

    /// <summary>The subcommands of <c>OBJECT</c> and <c>MEMORY</c> that only read.</summary>
    internal static readonly Dictionary<string, string[]> ReadSubcommands = new(StringComparer.Ordinal)
    {
        ["OBJECT"] = ["ENCODING", "IDLETIME", "REFCOUNT", "FREQ"],
        ["MEMORY"] = ["USAGE"],
        ["CLIENT"] = ["ID", "GETNAME", "INFO", "LIST"],
    };

    internal static readonly HashSet<string> NoKeys = new(StringComparer.Ordinal) { "INFO", "DBSIZE", "PING", "TIME" };

    /// <summary>
    /// Commands that touch keys no argument names (every key, a random one, a script's keys, another database): no key can be
    /// told, so a source with <c>AllowedObjects</c> refuses them (<c>FLUSHDB</c> would wipe the keys the patterns exclude,
    /// <c>EVAL</c> reads keys by name inside a script).
    /// </summary>
    internal static readonly HashSet<string> AnyKey = new(StringComparer.Ordinal)
    {
        "FLUSHDB", "FLUSHALL", "RANDOMKEY", "SWAPDB", "SELECT", "EVAL", "EVALSHA", "EVAL_RO", "EVALSHA_RO", "FCALL", "FCALL_RO",
        "SCRIPT", "FUNCTION", "SORT", "SORT_RO", "DEBUG", "MIGRATE", "RESTORE", "DUMP", "WAIT", "BGSAVE", "SAVE", "SHUTDOWN",
        // Two keys, or several streams: the second one is not told
        "RENAME", "SMOVE", "XREAD",
    };

    /// <summary>A pattern holds <c>[</c> (a class that an unclosed bracket turns into a different pattern than the text shows) or <c>\</c>.</summary>
    internal static bool PatternUnsafe(string pattern) => pattern.Contains('[') || pattern.Contains('\\');

    /// <summary>Commands whose every argument is a key.</summary>
    internal static readonly HashSet<string> AllKeys = new(StringComparer.Ordinal) { "MGET", "EXISTS", "DEL", "UNLINK", "TOUCH" };

    /// <summary>The words of a Redis command, split as the provider splits them (the one reader <see cref="RedisWords"/> serves both).</summary>
    internal static List<string> Words(string query) => RedisWords.Of(query);

    /// <summary>Scans and the words before their options: the key (not for <c>SCAN</c>) and the cursor.</summary>
    internal static readonly Dictionary<string, int> ScanLeadingArguments = new(StringComparer.Ordinal) { ["SCAN"] = 1, ["HSCAN"] = 2, ["SSCAN"] = 2, ["ZSCAN"] = 2 };

    internal static readonly HashSet<string> ScanOptions = new(StringComparer.Ordinal) { "MATCH", "COUNT", "TYPE", "NOVALUES" };

    /// <summary>
    /// The option of a scan (<c>MATCH</c>, <c>COUNT</c>, <c>TYPE</c>) given more than once, or null. Redis keeps the last of a repeated
    /// option, a policy reading the first would check another pattern than the one the scan uses
    /// (<c>SCAN 0 MATCH rates:* MATCH *</c> lists every key). A value that spells an option (<c>MATCH match</c>) is counted too:
    /// refused, never wrongly allowed.
    /// </summary>
    internal static string? RepeatedScanOption(string command, IReadOnlyList<string> args)
    {
        if (!ScanLeadingArguments.TryGetValue(command, out var leading)) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = leading; i < args.Count; i++)
        {
            var option = JsText.ToUpper(args[i]);
            if (!ScanOptions.Contains(option)) continue;
            if (!seen.Add(option)) return option;
        }
        return null;
    }

    internal static string? ReadOnlyError(string query)
    {
        var words = Words(query);
        var first = words.Count > 0 ? words[0] : null;
        var second = words.Count > 1 ? words[1] : null;
        var command = first is null ? null : JsText.ToUpper(first);
        if (command is null || !Read.Contains(command)) return $"Read-only source: {command ?? "this command"} is not allowed";
        // [second, ...rest] without the missing ones
        var repeated = RepeatedScanOption(command, words.Skip(1).ToList());
        if (repeated is not null) return $"Read-only source: {command} with {repeated} given twice is not allowed";
        if (ReadSubcommands.TryGetValue(command, out var subcommands) && !subcommands.Contains(second is null ? string.Empty : JsText.ToUpper(second)))
        {
            return $"Read-only source: {command}{(second is not null ? $" {JsText.ToUpper(second)}" : string.Empty)} is not allowed";
        }
        return null;
    }

    /// <summary>The keys (or key patterns) a Redis command names; null when it may touch any key.</summary>
    internal static List<string>? Objects(string query)
    {
        var words = Words(query);
        if (words.Count == 0) return [];
        var cmd = JsText.ToUpper(words[0]);
        var args = words.Skip(1).ToList();
        if (NoKeys.Contains(cmd)) return [];
        if (AnyKey.Contains(cmd)) return null;
        // Not told when an option is repeated: the scan uses the last one, the policy would read the first
        if (RepeatedScanOption(cmd, args) is not null) return null;
        if (cmd == "SCAN")
        {
            var match = args.FindIndex(a => JsText.ToUpper(a) == "MATCH");
            return match >= 0 && match + 1 < args.Count && args[match + 1].Length > 0 && !PatternUnsafe(args[match + 1]) ? [args[match + 1]] : null;
        }
        // The pattern is matched as written, like a key: allowed only when an allowed pattern covers it (`rates:*` covers `rates:usd*`, `*` is not covered)
        if (cmd == "KEYS") return args.Count > 0 && args[0].Length > 0 && !PatternUnsafe(args[0]) ? [args[0]] : null;
        if (AllKeys.Contains(cmd)) return args;
        if (cmd == "MSET") return args.Where((_, i) => i % 2 == 0).ToList();
        // OBJECT <subcommand> <key>, MEMORY USAGE <key>
        if (ReadSubcommands.ContainsKey(cmd)) return args.Count > 1 && args[1].Length > 0 ? [args[1]] : [];
        return args.Count > 0 && args[0].Length > 0 ? [args[0]] : [];
    }
}
