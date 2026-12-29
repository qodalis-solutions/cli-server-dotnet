using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Redis;

/// <summary>What <c>ACL GETUSER</c> says about the account: its flags, key patterns, channels and command rules.</summary>
/// <param name="Flags">The flags (<c>on</c>, <c>off</c>, <c>allkeys</c>, <c>allcommands</c>, ...).</param>
/// <param name="Keys">The key patterns, each with its <c>~</c> or <c>%R~</c> prefix.</param>
/// <param name="Commands">The command rules as one text.</param>
/// <param name="Channels">The channel patterns as one text.</param>
/// <param name="Selectors">How many selectors (Redis 7) the user has.</param>
internal sealed record RedisAclUser(List<string> Flags, List<string> Keys, string Commands, string Channels, int Selectors);

/// <summary>The access report of the Redis provider: <c>ACL WHOAMI</c>, <c>ACL GETUSER</c> and <c>INFO server</c>, shaped into the summary and grants.</summary>
internal static class RedisAccess
{
    private static readonly HashSet<string> ReadCommands = ["get", "mget", "strlen", "getrange", "hget", "hgetall", "hkeys", "hvals", "hmget", "hlen", "hexists", "hscan", "lrange", "llen", "lindex", "smembers", "scard", "sismember", "sscan", "zrange", "zrangebyscore", "zrevrange", "zcard", "zscore", "zscan", "xrange", "xlen", "exists", "ttl", "pttl", "type", "keys", "scan"];
    private static readonly HashSet<string> WriteCommands = ["set", "mset", "incr", "decr", "incrby", "decrby", "append", "hset", "hmset", "hdel", "lpush", "rpush", "lpop", "rpop", "sadd", "srem", "zadd", "zrem", "del", "expire", "xadd"];

    private static readonly Regex KeyPrefix = new(@"^(%[A-Za-z]+~|~|allkeys)", RegexOptions.CultureInvariant);
    private static readonly Regex WhitespaceRun = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Regex WildcardKey = new(@"^%[A-Z]+~\*$", RegexOptions.CultureInvariant);
    private static readonly Regex ReadScopeKey = new(@"^%(R|RW|WR)~", RegexOptions.CultureInvariant);
    private static readonly Regex WriteScopeKey = new(@"^%(W|RW|WR)~", RegexOptions.CultureInvariant);

    private static List<string> ListOf(object? value) => value switch
    {
        IList<object?> items => items.Select(RedisSupport.AsText).ToList(),
        string text when text.Trim().Length > 0 => WhitespaceRun.Split(text.Trim()).ToList(),
        _ => [],
    };

    /// <summary>Reads the flat reply of <c>ACL GETUSER</c> (alternating field names and values). Keys come as one text (<c>~a* ~b*</c>) or a list.</summary>
    public static RedisAclUser AclUserOf(object? reply)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (reply is IList<object?> list)
            for (var i = 0; i + 1 < list.Count; i += 2) fields[RedisSupport.AsText(list[i])] = list[i + 1];
        object? Get(string key) => fields.TryGetValue(key, out var v) ? v : null;
        var keys = ListOf(Get("keys")).Select(k => KeyPrefix.IsMatch(k) ? k : $"~{k}").ToList();
        string Joined(string key) => Get(key) is IList<object?> items ? string.Join(' ', items.Select(RedisSupport.AsText)) : RedisSupport.AsText(Get(key));
        return new RedisAclUser(ListOf(Get("flags")), keys, Joined("commands"), Joined("channels"), Get("selectors") is IList<object?> selectors ? selectors.Count : 0);
    }

    /// <summary>What a command rule list allows: everything but what it switched off, by category and by command.</summary>
    private sealed record CommandRules(bool All, Dictionary<string, bool> Categories, Dictionary<string, bool> Individual)
    {
        public bool Allows(string category) => Categories.TryGetValue(category, out var allowed) ? allowed : All;

        public bool Individually(IEnumerable<string> commands) => commands.Any(c => Individual.TryGetValue(c, out var on) && on);

        public bool Unrestricted => All && !Categories.Values.Contains(false);
    }

    private static CommandRules Evaluate(string rules, List<string> flags)
    {
        var all = flags.Contains("allcommands");
        var categories = new Dictionary<string, bool>(StringComparer.Ordinal);
        var individual = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var token in WhitespaceRun.Split(rules).Where(t => t.Length > 0))
        {
            var lower = token.ToLowerInvariant();
            if (lower is "+@all" or "allcommands")
            {
                all = true;
                categories.Clear();
            }
            else if (lower is "-@all" or "nocommands")
            {
                all = false;
                categories.Clear();
                individual.Clear();
            }
            else if (lower.StartsWith("+@", StringComparison.Ordinal) || lower.StartsWith("-@", StringComparison.Ordinal))
            {
                var allowed = lower[0] == '+';
                categories[lower[2..]] = allowed;
                // the administrative commands are a part of the dangerous ones
                if (lower is "+@dangerous" or "-@dangerous") categories["admin"] = allowed;
            }
            else if (lower.StartsWith('+')) individual[lower[1..].Split('|')[0]] = true;
            else if (lower.StartsWith('-')) individual[lower[1..].Split('|')[0]] = false;
        }
        return new CommandRules(all, categories, individual);
    }

    /// <summary>The key scope of one kind of access: <c>all</c> with a <c>*</c> pattern, <c>some</c> with other patterns, <c>none</c> without.</summary>
    private static DataExplorerAccessLevel KeyScope(RedisAclUser user, bool read)
    {
        var patterns = user.Keys.Where(k => k == "allkeys" || k.StartsWith('~') || (read ? ReadScopeKey.IsMatch(k) : WriteScopeKey.IsMatch(k))).ToList();
        if (user.Flags.Contains("allkeys") || patterns.Any(k => k is "allkeys" or "~*" || WildcardKey.IsMatch(k))) return DataExplorerAccessLevel.All;
        return patterns.Count > 0 ? DataExplorerAccessLevel.Some : DataExplorerAccessLevel.None;
    }

    /// <summary>
    /// The access answer from <c>ACL WHOAMI</c>, <c>ACL GETUSER</c> and <c>INFO server</c>. How the summary is decided:
    /// <list type="bullet">
    /// <item><description>read: the category <c>@read</c> allowed by the command rules (evaluated in order: <c>+@all</c>, <c>-@dangerous</c>, ...): <c>all</c> when the key patterns hold <c>*</c> (or the flag <c>allkeys</c>), <c>some</c> with other key patterns (<c>%R~</c> counts for reads, <c>%W~</c> for writes), <c>none</c> without keys; without the category but with some read commands switched on one by one it is <c>some</c>.</description></item>
    /// <item><description>write: the same with <c>@write</c>.</description></item>
    /// <item><description>ddl: always <c>no</c> (Redis has no schema).</description></item>
    /// <item><description>admin: <c>yes</c> when <c>@admin</c> or <c>@dangerous</c> is allowed, else <c>no</c>.</description></item>
    /// <item><description>superuser: all commands and all keys.</description></item>
    /// </list>
    /// Without ACL support (Redis before 6) the words are <c>unknown</c>. Selectors (Redis 7) are not evaluated: a note says so.
    /// </summary>
    /// <param name="whoami">The account's name, or <c>null</c> when it could not be read.</param>
    /// <param name="user">The account's rules, or <c>null</c>.</param>
    /// <param name="info">The text of <c>INFO server</c>.</param>
    /// <param name="notes">The notes so far.</param>
    /// <param name="unsupported">Whether the server answered that it has no ACL commands.</param>
    public static DataExplorerAccessResult AclAccessOf(string? whoami, RedisAclUser? user, string? info, List<string> notes, bool unsupported = false)
    {
        var text = info ?? string.Empty;
        var version = Regex.Match(text, @"^redis_version:(.+)$", RegexOptions.Multiline).Groups[1] is { Success: true } r && r.Value.Trim().Length > 0
            ? r.Value.Trim()
            : Regex.Match(text, @"^valkey_version:(.+)$", RegexOptions.Multiline) is { Success: true } v ? v.Groups[1].Value.Trim() : string.Empty;
        var product = Regex.IsMatch(text, @"^server_name:valkey", RegexOptions.Multiline) ? "Valkey" : "Redis";
        var server = new DataExplorerAccessServer { Product = product, Version = version };
        if (user == null)
        {
            var unknownNotes = unsupported ? [.. notes, "This server has no ACL support (Redis 6 or later): who the connection is and what it may do cannot be told."] : notes;
            return new DataExplorerAccessResult
            {
                Account = new DataExplorerAccessAccount { Name = whoami ?? "(unknown)" },
                Server = server,
                Summary = new DataExplorerAccessSummary { Read = DataExplorerAccessLevel.Unknown, Write = DataExplorerAccessLevel.Unknown, Ddl = DataExplorerAccessFlag.Unknown, Admin = DataExplorerAccessFlag.Unknown },
                Notes = unknownNotes,
            };
        }
        var commands = Evaluate(user.Commands, user.Flags);
        DataExplorerAccessLevel LevelOf(string category, bool read, HashSet<string> known) =>
            !commands.Allows(category) ? commands.Individually(known) ? DataExplorerAccessLevel.Some : DataExplorerAccessLevel.None : KeyScope(user, read);
        var superuser = commands.Unrestricted && KeyScope(user, true) == DataExplorerAccessLevel.All && KeyScope(user, false) == DataExplorerAccessLevel.All;
        var all = new List<string>(notes);
        if (user.Selectors > 0) all.Add("The user has selectors (Redis 7), which are not evaluated: the summary reflects its root permissions only.");
        if (user.Flags.Contains("off")) all.Add("The user is disabled (flag off).");
        all.Add("Redis has no per-object list: the key patterns the account may use are in the grants.");
        return new DataExplorerAccessResult
        {
            Account = new DataExplorerAccessAccount { Name = whoami ?? "(unknown)", Superuser = superuser },
            Server = server,
            Summary = new DataExplorerAccessSummary
            {
                Read = LevelOf("read", true, ReadCommands),
                Write = LevelOf("write", false, WriteCommands),
                Ddl = DataExplorerAccessFlag.No,
                Admin = commands.Allows("admin") || commands.Allows("dangerous") ? DataExplorerAccessFlag.Yes : DataExplorerAccessFlag.No,
            },
            Grants = [$"flags: {string.Join(' ', user.Flags)}", $"keys: {string.Join(' ', user.Keys)}", $"channels: {user.Channels}", $"commands: {user.Commands}"],
            Notes = all,
        };
    }
}
