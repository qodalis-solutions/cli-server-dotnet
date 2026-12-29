using System.Globalization;
using System.Numerics;
using System.Text;
using StackExchange.Redis;

namespace Qodalis.Server.Plugin.DataExplorer.Redis;

/// <summary>
/// Pure helpers of the Redis data explorer provider: reading a command line, the command allow-list, turning a raw reply into
/// rows, and the glob pattern of an object listing. Nothing here touches a connection.
/// </summary>
internal static class RedisSupport
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>Parses a Redis command string into its words with redis-cli's quoting rules (the one reader the data explorer policy uses too).</summary>
    public static List<string> ParseCommandArgs(string input) => Qodalis.Server.Abstractions.DataExplorer.RedisWords.Of(input);

    /// <summary>The commands a query may run: the reads the data explorer policy knows, and the writes of a writable source.</summary>
    public static readonly string[] AllowedCommandList =
    [
        "GET", "SET", "SETEX", "PSETEX", "SETNX", "MGET", "MSET", "INCR", "DECR", "INCRBY", "DECRBY", "INCRBYFLOAT", "APPEND", "STRLEN", "GETRANGE",
        "HGET", "HSET", "HMSET", "HGETALL", "HDEL", "HKEYS", "HVALS", "HMGET", "HLEN", "HEXISTS", "HSCAN",
        "LPUSH", "RPUSH", "LPOP", "RPOP", "LSET", "LREM", "LRANGE", "LLEN", "LINDEX",
        "SADD", "SREM", "SMOVE", "SMEMBERS", "SCARD", "SISMEMBER", "SRANDMEMBER", "SSCAN",
        "ZADD", "ZREM", "ZINCRBY", "ZRANGE", "ZRANGEBYSCORE", "ZRANGEBYLEX", "ZREVRANGE", "ZREVRANGEBYSCORE", "ZRANK", "ZREVRANK", "ZCOUNT", "ZCARD", "ZSCORE", "ZSCAN",
        "XRANGE", "XREVRANGE", "XREAD", "XLEN",
        "DEL", "UNLINK", "RENAME", "EXPIRE", "PEXPIRE", "EXPIREAT", "PERSIST", "TTL", "PTTL", "EXISTS", "TYPE", "KEYS", "SCAN", "INFO", "DBSIZE", "TIME", "PING",
        "CLIENT", "OBJECT", "MEMORY",
    ];

    private static readonly HashSet<string> AllowedCommands = new(AllowedCommandList, StringComparer.Ordinal);

    /// <summary>The subcommands of <c>OBJECT</c> and <c>MEMORY</c> that run (the ones that only read).</summary>
    private static readonly Dictionary<string, string[]> AllowedSubcommands = new(StringComparer.Ordinal)
    {
        ["OBJECT"] = ["ENCODING", "IDLETIME", "REFCOUNT", "FREQ"],
        ["MEMORY"] = ["USAGE"],
        ["CLIENT"] = ["ID", "GETNAME", "INFO", "LIST"],
    };

    /// <summary>Commands the provider refuses on every source, writable or not: they act on the whole server or run code.</summary>
    public static readonly HashSet<string> RefusedCommands = new(StringComparer.Ordinal)
    {
        "FLUSHDB", "FLUSHALL", "CONFIG", "DEBUG", "SHUTDOWN", "EVAL", "EVALSHA", "SCRIPT", "MODULE", "REPLICAOF", "SLAVEOF", "MIGRATE", "SELECT",
    };

    /// <summary>Why a command is refused by the provider itself, or <c>null</c> when it may run.</summary>
    public static string? CommandRefusal(string command, IReadOnlyList<string> args)
    {
        if (RefusedCommands.Contains(command)) return $"Command '{command}' is not allowed: it acts on the whole server or runs code";
        if (!AllowedCommands.Contains(command)) return $"Command '{command}' is not allowed. Allowed commands: {string.Join(", ", AllowedCommandList)}";
        if (AllowedSubcommands.TryGetValue(command, out var subcommands) && !subcommands.Contains(args.Count > 0 ? args[0].ToUpperInvariant() : string.Empty))
            return $"Command '{command}{(args.Count > 0 ? " " + args[0].ToUpperInvariant() : string.Empty)}' is not allowed. Allowed: {string.Join(", ", subcommands.Select(s => $"{command} {s}"))}";
        if (command == "KEYS" && args.Count == 0) return "Command 'KEYS' needs a pattern argument";
        return null;
    }

    // ── Replies ─────────────────────────────────────────────────────

    /// <summary>
    /// A reply read as bytes turned into text where it is text: a value that is not valid UTF-8 (a serialised object, an image) stays
    /// bytes, which the engine sends as <c>{ $binary, size }</c>. Read as text, such a value would reach the client as replacement
    /// characters and could not be told from the real thing.
    /// </summary>
    public static object DecodeBytes(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return bytes;
        }
    }

    /// <summary>A reply as plain values: text (or bytes), <c>long</c>, lists, <c>null</c>.</summary>
    public static object? Plain(RedisResult? reply)
    {
        if (reply is null || reply.IsNull) return null;
        switch (reply.Resp2Type)
        {
            case ResultType.Array:
                return ((RedisResult[]?)reply ?? []).Select(Plain).ToList();
            case ResultType.Integer:
                return (long)reply;
            case ResultType.Error:
                throw new RedisServerException(reply.ToString() ?? "Redis answered an error");
            default:
            {
                var bytes = (byte[]?)reply;
                return bytes == null ? null : DecodeBytes(bytes);
            }
        }
    }

    public static string AsText(object? value) => value switch
    {
        null => string.Empty,
        string text => text,
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    public static long? AsNumber(object? value)
    {
        switch (value)
        {
            case long l: return l;
            case int i: return i;
            case string s when s.Length > 0 && long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n): return n;
            default: return null;
        }
    }

    /// <summary>A flat <c>[a1, b1, a2, b2]</c> reply as pairs.</summary>
    private static List<(object? First, object? Second)> PairsOf(object? flat)
    {
        var list = flat as IList<object?> ?? [];
        var pairs = new List<(object?, object?)>();
        for (var i = 0; i + 1 < list.Count; i += 2) pairs.Add((list[i], list[i + 1]));
        return pairs;
    }

    /// <summary>A score as a number when it reads back the same, else as the text Redis sent (<c>inf</c>, a long decimal).</summary>
    public static object? ScoreOf(object? text)
    {
        if (text is not string s) return text;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) && n.ToString("R", CultureInfo.InvariantCulture) == s) return n;
        return s;
    }

    /// <summary>A stream entry list (<c>[[id, [field, value, ...]], ...]</c>) as one row per field.</summary>
    public static List<object?[]> StreamRows(object? entries)
    {
        var rows = new List<object?[]>();
        foreach (var entry in entries as IList<object?> ?? [])
        {
            if (entry is not IList<object?> pair || pair.Count < 2) continue;
            var fields = PairsOf(pair[1]);
            if (fields.Count == 0) rows.Add([pair[0], null, null]);
            foreach (var (field, value) in fields) rows.Add([pair[0], field, value]);
        }
        return rows;
    }

    /// <summary>Converts a raw Redis reply into tabular columns and rows based on the command type.</summary>
    public static (List<string> Columns, List<object?[]> Rows) NormalizeResult(string command, IReadOnlyList<string> args, object? result)
    {
        var cmd = command.ToUpperInvariant();
        var withScores = args.Any(a => a.Equals("WITHSCORES", StringComparison.OrdinalIgnoreCase));
        var list = result as IList<object?> ?? [];
        switch (cmd)
        {
            case "PING":
                return (["property", "value"], [["response", result]]);
            case "DBSIZE":
                return (["property", "value"], [["dbsize", result]]);
            case "INFO":
            {
                var rows = new List<object?[]>();
                if (result is string text)
                {
                    foreach (var line in text.Split('\n'))
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                        var colon = trimmed.IndexOf(':');
                        if (colon == -1) continue;
                        rows.Add([trimmed[..colon].Trim(), trimmed[(colon + 1)..].Trim()]);
                    }
                }
                return (["property", "value"], rows);
            }
            case "HGETALL":
                return (["field", "value"], PairsOf(list).Select(p => new object?[] { p.First, p.Second }).ToList());
            case "HKEYS":
                return (["field"], list.Select(f => new object?[] { f }).ToList());
            case "HVALS":
                return (["value"], list.Select(v => new object?[] { v }).ToList());
            case "HMGET":
                return (["field", "value"], list.Select((v, i) => new object?[] { i + 1 < args.Count ? args[i + 1] : i, v }).ToList());
            case "HEXISTS":
                return (["field", "value"], [[args.Count > 1 ? args[1] : string.Empty, result]]);
            case "LRANGE":
                return (["index", "value"], list.Select((v, i) => new object?[] { (long)i, v }).ToList());
            case "LINDEX":
                return (["index", "value"], [[args.Count > 1 && long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var index) ? index : 0L, result]]);
            case "SISMEMBER":
                return (["member", "value"], [[args.Count > 1 ? args[1] : string.Empty, result]]);
            case "LLEN" or "SCARD" or "HLEN" or "ZCARD" or "XLEN" or "STRLEN" or "ZCOUNT" or "ZRANK" or "ZREVRANK":
                return (["key", "value"], [[args.Count > 0 ? args[0] : string.Empty, result]]);
            case "SMEMBERS" or "SRANDMEMBER" when result is IList<object?>:
                return (["member"], list.Select(m => new object?[] { m }).ToList());
            case "ZRANGE" or "ZRANGEBYSCORE" or "ZREVRANGE" or "ZREVRANGEBYSCORE" or "ZRANGEBYLEX":
                return withScores
                    ? (["member", "score"], PairsOf(list).Select(p => new object?[] { p.First, ScoreOf(p.Second) }).ToList())
                    : (["member"], list.Select(m => new object?[] { m }).ToList());
            case "ZSCORE":
                return (["member", "score"], [[args.Count > 1 ? args[1] : string.Empty, ScoreOf(result)]]);
            case "KEYS":
                return (["key"], list.Select(k => new object?[] { k }).ToList());
            case "SCAN":
            {
                var cursor = list.Count > 0 ? list[0] ?? "0" : "0";
                var keys = list.Count > 1 ? list[1] as IList<object?> ?? [] : [];
                var rows = new List<object?[]> { new[] { cursor, "" } };
                foreach (var key in keys) rows.Add(["", key]);
                return (["cursor", "key"], rows);
            }
            case "HSCAN" or "SSCAN" or "ZSCAN":
            {
                var cursor = list.Count > 0 ? list[0] ?? "0" : "0";
                var elements = list.Count > 1 ? list[1] as IList<object?> ?? [] : [];
                if (cmd == "SSCAN") return (["cursor", "member"], [new object?[] { cursor, "" }, .. elements.Select(m => new object?[] { "", m })]);
                // NOVALUES (Redis 7.4) makes a hash scan answer the fields only
                if (cmd == "HSCAN" && args.Any(a => a.Equals("NOVALUES", StringComparison.OrdinalIgnoreCase)))
                    return (["cursor", "field"], [new object?[] { cursor, "" }, .. elements.Select(f => new object?[] { "", f })]);
                var pairs = PairsOf(elements);
                if (cmd == "HSCAN") return (["cursor", "field", "value"], [new object?[] { cursor, "", "" }, .. pairs.Select(p => new object?[] { "", p.First, p.Second })]);
                return (["cursor", "member", "score"], [new object?[] { cursor, "", "" }, .. pairs.Select(p => new object?[] { "", p.First, ScoreOf(p.Second) })]);
            }
            case "XRANGE" or "XREVRANGE":
                return (["id", "field", "value"], StreamRows(result));
            case "OBJECT" or "MEMORY":
                return (["key", "value"], [[args.Count > 1 ? args[1] : string.Empty, result]]);
            case "MGET":
                return (["key", "value"], list.Select((v, i) => new object?[] { i < args.Count ? args[i] : i, v }).ToList());
            case "DEL" or "EXISTS" or "EXPIRE" or "TTL" or "PTTL" or "INCR" or "DECR" or "INCRBY" or "DECRBY" or "APPEND" or "TYPE" or "HDEL" or "HMSET" or "LPOP" or "RPOP" or "SREM" or "ZREM":
                return (["key", "value"], [[args.Count > 0 ? args[0] : string.Empty, result]]);
            case "HGET":
                return (["key", "value"], [[args.Count > 1 ? args[1] : string.Empty, result]]);
            default:
                return (["key", "value"], [[args.Count > 0 ? args[0] : string.Empty, result]]);
        }
    }

    /// <summary>
    /// The <c>MATCH</c> pattern of an object listing. No text matches every key; text with a glob character (<c>*</c>, <c>?</c>, <c>[</c>)
    /// is the pattern as written; plain text matches keys that contain it (the characters Redis reads as a glob escaped).
    /// </summary>
    public static string ListPattern(string? q)
    {
        var text = q?.Trim();
        if (string.IsNullOrEmpty(text)) return "*";
        if (text.AsSpan().IndexOfAny("*?[") >= 0) return text;
        var escaped = new StringBuilder("*");
        foreach (var c in text)
        {
            if (c is '\\' or '*' or '?' or '[' or ']') escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.Append('*').ToString();
    }

    /// <summary>The next stream id after <paramref name="id"/> (<c>ms-seq</c>, or <c>ms</c> alone): for servers older than 6.2, which have no exclusive range.</summary>
    public static string NextStreamId(string id)
    {
        var parts = id.Split('-');
        var seq = parts.Length > 1 ? BigInteger.Parse(parts[1], CultureInfo.InvariantCulture) : BigInteger.Zero;
        return $"{parts[0]}-{(seq + 1).ToString(CultureInfo.InvariantCulture)}";
    }
}
