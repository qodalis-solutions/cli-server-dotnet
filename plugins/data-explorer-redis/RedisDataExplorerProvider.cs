using System.Globalization;
using Qodalis.Server.Abstractions.DataExplorer;
using StackExchange.Redis;

namespace Qodalis.Server.Plugin.DataExplorer.Redis;

/// <summary>
/// Data explorer provider for Redis using StackExchange.Redis. Parses raw Redis commands and returns tabular results; the workbench
/// operations list keys (<c>SCAN</c>, never <c>KEYS</c>), describe a key, browse its value by cursor and count it. One connection per
/// call, always closed. Commands travel as argument arrays, never as one text. A running command cannot be stopped on the server: a
/// cancel stops the next round trip of a multi-step operation, closes the connection and ends the call.
/// </summary>
public class RedisDataExplorerProvider : IDataExplorerProvider
{
    /// <summary><c>COUNT</c> hint of each <c>SCAN</c> of an object listing.</summary>
    private const string ScanCount = "200";

    /// <summary>Round trips of one listing call at most: a sparse match returns a cursor to continue from.</summary>
    private const int MaxListTrips = 20;

    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;

    /// <summary>The part of a string value a browse reads.</summary>
    private const int StringBrowseBytes = 1048576;

    private readonly string _connectionString;

    /// <summary>
    /// Initializes a new instance of the <see cref="RedisDataExplorerProvider"/> class.
    /// </summary>
    /// <param name="connectionString">The Redis connection string: <c>host:port,password=...</c> or a <c>redis://</c> or <c>rediss://</c> URI.</param>
    public RedisDataExplorerProvider(string connectionString)
    {
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    public DataExplorerCapabilityHints? Capabilities => new()
    {
        Browse = DataExplorerBrowseMode.Cursor,
        BrowseSort = false,
        Cancel = DataExplorerCancelMode.Request,
        Parameters = false,
    };

    // ── Connection and session ──────────────────────────────────────

    /// <summary>
    /// Reads the connection setting: a <c>redis://</c> or <c>rediss://</c> URL (user, password, port, database number, as the Node and Python servers take it)
    /// or a StackExchange.Redis configuration string (<c>host:port,password=...</c>). Unlike the connection itself, which leaves an unreadable database number out,
    /// this refuses a URL whose path is not a database number.
    /// </summary>
    public static ConfigurationOptions ParseConnection(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value.StartsWith("redis://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
        {
            var path = new Uri(value).AbsolutePath.Trim('/');
            if (path.Length > 0 && !int.TryParse(path, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new ArgumentException("invalid Redis URL: the path must be the database number");
        }
        return OptionsOf(value, 5000);
    }

    /// <summary>The configuration of a connection: a <c>redis://</c> or <c>rediss://</c> URI is read here, anything else by StackExchange.Redis.</summary>
    internal static ConfigurationOptions OptionsOf(string connectionString, int timeoutMs)
    {
        ConfigurationOptions options;
        if (connectionString.StartsWith("redis://", StringComparison.OrdinalIgnoreCase) || connectionString.StartsWith("rediss://", StringComparison.OrdinalIgnoreCase))
        {
            var uri = new Uri(connectionString);
            options = new ConfigurationOptions { Ssl = uri.Scheme.Equals("rediss", StringComparison.OrdinalIgnoreCase) };
            options.EndPoints.Add(uri.Host, uri.Port > 0 ? uri.Port : 6379);
            if (!string.IsNullOrEmpty(uri.UserInfo))
            {
                var user = uri.UserInfo.Split(':', 2);
                if (user.Length == 2)
                {
                    if (user[0].Length > 0) options.User = Uri.UnescapeDataString(user[0]);
                    options.Password = Uri.UnescapeDataString(user[1]);
                }
                else options.Password = Uri.UnescapeDataString(user[0]);
            }
            var database = uri.AbsolutePath.Trim('/');
            if (database.Length > 0 && int.TryParse(database, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)) options.DefaultDatabase = number;
        }
        else
        {
            options = ConfigurationOptions.Parse(connectionString);
        }
        // The data explorer's own timeout governs; a long reply may take longer than the client's default 5 s
        options.AsyncTimeout = Math.Max(timeoutMs, 5000);
        options.SyncTimeout = options.AsyncTimeout;
        return options;
    }

    /// <summary>One connection's operations: every round trip checks the token first.</summary>
    private sealed class Session(IDatabase db, CancellationToken cancellationToken)
    {
        /// <summary>Sends one command as an argument array (never as one text); the reply as plain values.</summary>
        public async Task<object?> CallAsync(string command, params string[] args)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var reply = await db.ExecuteAsync(command, args.Cast<object>().ToArray()).WaitAsync(cancellationToken);
            return RedisSupport.Plain(reply);
        }

        /// <summary>Sends several commands in one round trip; each answer is the error or the value.</summary>
        public async Task<List<(Exception? Error, object? Value)>> PipelineAsync(IReadOnlyList<string[]> commands)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = db.CreateBatch();
            var tasks = commands.Select(c => batch.ExecuteAsync(c[0], c.Skip(1).Cast<object>().ToArray())).ToList();
            batch.Execute();
            var answers = new List<(Exception?, object?)>(tasks.Count);
            foreach (var task in tasks)
            {
                try
                {
                    answers.Add((null, RedisSupport.Plain(await task.WaitAsync(cancellationToken))));
                }
                catch (Exception ex) when (ex is RedisServerException)
                {
                    answers.Add((ex, null));
                }
            }
            return answers;
        }
    }

    /// <summary>
    /// Waits for a connection that is being made. When the wait is cancelled the connect goes on: whatever it makes is closed once it
    /// finishes, so no socket or heartbeat timer is left behind.
    /// </summary>
    internal static async Task<T> WaitOrDisposeAsync<T>(Task<T> connecting, CancellationToken cancellationToken)
        where T : IDisposable
    {
        try
        {
            return await connecting.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _ = connecting.ContinueWith(
                static t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); },
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    private async Task<T> ScopedAsync<T>(DataExplorerProviderOptions options, CancellationToken cancellationToken, Func<Session, Task<T>> work)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var multiplexer = await WaitOrDisposeAsync(ConnectionMultiplexer.ConnectAsync(OptionsOf(_connectionString, options.Timeout)), cancellationToken);
        await using (multiplexer)
        {
            return await work(new Session(multiplexer.GetDatabase(), cancellationToken));
        }
    }

    // ── Execute ─────────────────────────────────────────────────────

    private static DataExplorerResult Failure(DataExplorerExecutionContext context, string error) => new()
    {
        Success = false,
        Source = context.Options.Name,
        Language = context.Options.Language,
        DefaultOutputFormat = context.Options.DefaultOutputFormat,
        Error = DataExplorerSecrets.Scrub(error),
        Rows = [],
        Columns = null,
    };

    /// <inheritdoc />
    public async Task<DataExplorerResult> ExecuteAsync(DataExplorerExecutionContext context, CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var parts = RedisSupport.ParseCommandArgs(context.Query);
        if (parts.Count == 0) return Failure(context, "Empty command");
        var command = parts[0].ToUpperInvariant();
        var args = parts.Skip(1).ToList();
        if (RedisSupport.CommandRefusal(command, args) is { } refusal) return Failure(context, refusal);

        var want = context.MaxRows > 0 ? (int)Math.Min((long)context.MaxRows + 1, int.MaxValue) : int.MaxValue;
        RedisBoundedReply bounded;
        try
        {
            bounded = await ScopedAsync(context.Options, cancellationToken, session =>
                RedisBounded.CallAsync(a => session.CallAsync(a[0], a.Skip(1).ToArray()), session.PipelineAsync, command, args, want));
        }
        catch (InvalidOperationException ex)
        {
            return Failure(context, DataExplorerSecrets.Scrub(ex.Message));
        }
        var (columns, rows) = RedisSupport.NormalizeResult(command, args, bounded.Reply);
        var limit = context.MaxRows > 0 ? (long)context.MaxRows + 1 : long.MaxValue;
        var kept = rows.Count > limit ? rows.Take((int)limit).ToList() : rows;
        return new DataExplorerResult
        {
            Success = true,
            Source = context.Options.Name,
            Language = context.Options.Language,
            DefaultOutputFormat = context.Options.DefaultOutputFormat,
            ExecutionTime = started.ElapsedMilliseconds,
            Columns = columns,
            Rows = kept.Select(r => (object)r).ToList(),
            RowCount = kept.Count,
            Truncated = bounded.Truncated,
            Messages = bounded.Messages.Count > 0 ? bounded.Messages : null,
        };
    }

    // ── Objects ─────────────────────────────────────────────────────

    /// <summary>
    /// Lists keys with <c>SCAN &lt;cursor&gt; MATCH &lt;pattern&gt; COUNT 200</c>, repeated until <c>size</c> keys are collected, the cursor
    /// returns to 0 or 20 round trips were made, then one <c>TYPE</c> pipeline. A key <c>SCAN</c> returned twice appears once. One
    /// <c>SCAN</c> may return more keys than are needed (a small keyspace comes back whole): the page keeps <c>size</c> and its
    /// <c>nextCursor</c> is then <c>&lt;scan cursor of that call&gt;:&lt;keys of it already shown&gt;</c>, so the next page repeats that call and
    /// skips what was shown. Otherwise <c>nextCursor</c> is the scan cursor while it is not 0. There is no total.
    /// </summary>
    public async Task<DataExplorerObjectListing?> ListObjectsAsync(DataExplorerObjectsRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var given = System.Text.RegularExpressions.Regex.Match(request.Cursor ?? "0", @"^([0-9]{1,20})(?::([0-9]{1,9}))?\z");
        if (!given.Success && request.Cursor != string.Empty) throw new InvalidOperationException("The cursor is not valid: it is the cursor of a previous answer");
        var size = Math.Min(Math.Max(1, request.Size ?? DefaultPageSize), MaxPageSize);
        var pattern = RedisSupport.ListPattern(request.Q);
        return await ScopedAsync(context.Options, cancellationToken, async session =>
        {
            var cursor = given.Success && given.Groups[1].Value.Length > 0 ? given.Groups[1].Value : "0";
            var skip = given.Success && given.Groups[2].Success ? int.Parse(given.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
            var found = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? nextCursor = null;
            var trips = 0;
            do
            {
                var answer = await session.CallAsync("SCAN", cursor, "MATCH", pattern, "COUNT", ScanCount) as IList<object?>;
                var start = cursor;
                cursor = RedisSupport.AsText(answer is { Count: > 0 } ? answer[0] : null);
                trips++;
                var keys = answer is { Count: > 1 } && answer[1] is IList<object?> list ? list.Select(RedisSupport.AsText).ToList() : [];
                var used = skip;
                skip = 0;
                for (; used < keys.Count && found.Count < size; used++)
                {
                    if (seen.Add(keys[used])) found.Add(keys[used]);
                }
                if (used < keys.Count)
                {
                    nextCursor = $"{start}:{used}";
                    break;
                }
            }
            while (cursor != "0" && found.Count < size && trips < MaxListTrips);
            if (nextCursor == null && cursor != "0") nextCursor = cursor;

            var types = found.Count > 0 ? await session.PipelineAsync(found.Select(k => new[] { "TYPE", k }).ToList()) : [];
            var items = found.Select((key, i) =>
            {
                var (error, type) = i < types.Count ? types[i] : (null, null);
                return new DataExplorerObject { Name = key, Label = key, Type = "key", Subtype = error == null && type is string text ? text : null };
            }).ToList();
            return new DataExplorerObjectListing { Items = items, NextCursor = nextCursor };
        });
    }

    /// <summary>
    /// The account: <c>ACL WHOAMI</c> and <c>ACL GETUSER</c> (flags, key patterns, channels and command rules) and the version from
    /// <c>INFO server</c>. Redis lists no per-object privileges: the key patterns are the grants. A server without ACL (Redis before 6)
    /// answers <c>unknown</c> with a note; a call that fails becomes <c>unknown</c> and a note.
    /// </summary>
    public async Task<DataExplorerAccessResult?> DescribeAccessAsync(DataExplorerAccessRequest request, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var notes = new List<string>();
        return await ScopedAsync(context.Options, cancellationToken, async session =>
        {
            var unsupported = false;
            var whoami = await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the account", cancellationToken, async () =>
            {
                try
                {
                    return RedisSupport.AsText(await session.CallAsync("ACL", "WHOAMI"));
                }
                catch (RedisServerException ex) when (System.Text.RegularExpressions.Regex.IsMatch(ex.Message, "unknown command|unknown subcommand|ERR unknown", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                {
                    unsupported = true;
                    return null;
                }
            });
            var user = whoami != null
                ? await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the account's rules", cancellationToken, async () => RedisAccess.AclUserOf(await session.CallAsync("ACL", "GETUSER", whoami)))
                : null;
            var info = await DataExplorerAccessHelpers.AttemptAccessAsync(notes, "the server version", cancellationToken, async () => RedisSupport.AsText(await session.CallAsync("INFO", "server")));
            return RedisAccess.AclAccessOf(whoami, user, info, notes, unsupported);
        });
    }

    /// <summary>Finds one key by <c>TYPE &lt;name&gt;</c> (no scan): <c>none</c> means it does not exist.</summary>
    public async Task<DataExplorerObjectLookup?> ResolveObjectAsync(string name, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(name)) return new DataExplorerObjectLookup(null);
        return await ScopedAsync(context.Options, cancellationToken, async session =>
        {
            var type = RedisSupport.AsText(await session.CallAsync("TYPE", name));
            return new DataExplorerObjectLookup(type == "none" ? null : new DataExplorerObject { Name = name, Label = name, Type = "key", Subtype = type });
        });
    }

    private static DataExplorerField Text(string name, bool primary = false) => new() { Name = name, Type = "string", Nullable = false, Key = primary ? DataExplorerFieldKey.Primary : null };

    /// <summary>The fields a key's value has, by Redis type, as describe lists them.</summary>
    private static List<DataExplorerField> ValueFields(string type) => type switch
    {
        "string" => [Text("value")],
        "hash" => [Text("field", true), Text("value")],
        "list" => [new DataExplorerField { Name = "index", Type = "integer", Nullable = false, Key = DataExplorerFieldKey.Primary }, Text("value")],
        "set" => [Text("member", true)],
        "zset" => [Text("member", true), new DataExplorerField { Name = "score", Type = "double", Nullable = false }],
        "stream" => [Text("id", true), Text("field"), Text("value")],
        _ => [Text("value")],
    };

    /// <summary>The command that answers how long a key's value is, by type.</summary>
    private static readonly Dictionary<string, string> LengthCommand = new() { ["string"] = "STRLEN", ["hash"] = "HLEN", ["list"] = "LLEN", ["set"] = "SCARD", ["zset"] = "ZCARD", ["stream"] = "XLEN" };

    /// <summary>
    /// Describes a key in one pipeline: <c>TYPE</c>, <c>TTL</c>, <c>PTTL</c>, <c>OBJECT ENCODING</c>, <c>MEMORY USAGE</c> and the length by
    /// type. A command that fails (<c>MEMORY</c> can be disabled on a managed service) leaves its property out.
    /// </summary>
    public async Task<DataExplorerObjectDescription?> DescribeObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        return await ScopedAsync(context.Options, cancellationToken, async session =>
        {
            var key = obj.Name;
            var known = obj.Subtype ?? RedisSupport.AsText(await session.CallAsync("TYPE", key));
            var hasLength = LengthCommand.TryGetValue(known, out var lengthCommand);
            var commands = new List<string[]>
            {
                new[] { "TYPE", key }, new[] { "TTL", key }, new[] { "PTTL", key }, new[] { "OBJECT", "ENCODING", key }, new[] { "MEMORY", "USAGE", key },
            };
            if (hasLength) commands.Add([lengthCommand!, key]);
            var answers = await session.PipelineAsync(commands);
            object? Value(int i) => i < answers.Count && answers[i].Error == null ? answers[i].Value : null;
            var type = Value(0) == null ? known : RedisSupport.AsText(Value(0));
            if (type == "none") throw new InvalidOperationException("The key does not exist");

            var properties = new List<DataExplorerProperty> { new() { Name = "type", Value = type } };
            var ttl = RedisSupport.AsNumber(Value(1));
            var pttl = RedisSupport.AsNumber(Value(2));
            if (ttl != null && ttl != -2)
                properties.Add(new DataExplorerProperty { Name = "ttl", Value = ttl == -1 ? "no expiry" : ttl == 0 && pttl > 0 ? $"{pttl} ms" : $"{ttl} s" });
            if (Value(3) is string encoding) properties.Add(new DataExplorerProperty { Name = "encoding", Value = encoding });
            if (RedisSupport.AsNumber(Value(4)) is { } memory) properties.Add(new DataExplorerProperty { Name = "memory", Value = $"{memory} bytes" });
            var length = hasLength && type == known ? RedisSupport.AsNumber(Value(5)) : null;
            if (length != null) properties.Add(new DataExplorerProperty { Name = "length", Value = length.Value.ToString(CultureInfo.InvariantCulture) });
            return new DataExplorerObjectDescription { Fields = ValueFields(type), Properties = properties };
        });
    }

    // ── Browse and count ────────────────────────────────────────────

    private sealed record Page(List<string> Columns, List<object?[]> Rows, string? NextCursor = null, bool Truncated = false);

    /// <summary>
    /// Reads <c>size</c> items of a key's value, by its type, from <c>cursor</c>: <c>HSCAN</c>, <c>SSCAN</c> and <c>ZSCAN</c> with their own
    /// cursor; <c>LRANGE</c> with the next offset as the cursor; <c>XRANGE</c> with the last id (exclusive, <c>(&lt;id&gt;</c>, Redis 6.2 and
    /// later; on an older server the same page is read from the incremented id); a string is one row, cut at 1 MB.
    /// </summary>
    public async Task<DataExplorerBrowseResult?> BrowseObjectAsync(DataExplorerObject obj, DataExplorerBrowseRequest request, IReadOnlyList<string>? fields, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        var size = Math.Min(Math.Max(1, request.Size ?? DefaultPageSize), MaxPageSize);
        var cursor = string.IsNullOrEmpty(request.Cursor) ? null : request.Cursor;
        return await ScopedAsync(context.Options, cancellationToken, async session =>
        {
            var key = obj.Name;
            var type = obj.Subtype ?? RedisSupport.AsText(await session.CallAsync("TYPE", key));
            var page = await ReadPageAsync(session, key, type, size, cursor);
            var columns = page.Columns;
            var rows = page.Rows;
            if (fields != null)
            {
                var wanted = page.Columns.Select((c, i) => fields.Contains(c) ? i : -1).Where(i => i >= 0).ToList();
                columns = wanted.Select(i => page.Columns[i]).ToList();
                rows = page.Rows.Select(row => wanted.Select(i => row[i]).ToArray()).ToList();
            }
            return new DataExplorerBrowseResult
            {
                Columns = columns,
                Rows = rows.Select(r => (object)r).ToList(),
                RowCount = rows.Count,
                Truncated = page.Truncated,
                ExecutionTime = started.ElapsedMilliseconds,
                Size = size,
                NextCursor = page.NextCursor,
            };
        });
    }

    /// <summary>The number of rows browse returns for a key: a string is one row, the others their length. Never an estimate.</summary>
    public async Task<DataExplorerObjectCount?> CountObjectAsync(DataExplorerObject obj, DataExplorerOperationContext context, CancellationToken cancellationToken = default)
    {
        return await ScopedAsync(context.Options, cancellationToken, async session =>
        {
            var type = obj.Subtype ?? RedisSupport.AsText(await session.CallAsync("TYPE", obj.Name));
            if (!LengthCommand.TryGetValue(type, out var command))
                throw new InvalidOperationException(type == "none" ? "The key does not exist" : $"Counting a {type} key is not supported");
            // A string is one row, as browse returns it; its length stays in describe's properties
            if (type == "string") return new DataExplorerObjectCount(1, false);
            var count = RedisSupport.AsNumber(await session.CallAsync(command, obj.Name)) ?? throw new InvalidOperationException("Redis did not answer a length");
            return new DataExplorerObjectCount(count, false);
        });
    }

    private static string After(object? next) => RedisSupport.AsText(next);

    private static async Task<Page> ReadPageAsync(Session session, string key, string type, int size, string? cursor)
    {
        string ScanCursor()
        {
            if (cursor != null && !System.Text.RegularExpressions.Regex.IsMatch(cursor, @"^[0-9]{1,20}\z")) throw new InvalidOperationException("The cursor is not valid: it is the cursor of a previous answer");
            return cursor ?? "0";
        }
        string? Next(object? next) => After(next) != "0" ? After(next) : null;
        switch (type)
        {
            case "none":
                throw new InvalidOperationException("The key does not exist");
            case "string":
            {
                var answers = await session.PipelineAsync([["GETRANGE", key, "0", (StringBrowseBytes - 1).ToString(CultureInfo.InvariantCulture)], ["STRLEN", key]]);
                if (answers[0].Error != null) throw answers[0].Error!;
                var total = answers[1].Error == null ? RedisSupport.AsNumber(answers[1].Value) : null;
                return new Page(["value"], [[answers[0].Value]], null, total > StringBrowseBytes);
            }
            case "hash":
            {
                var reply = await session.CallAsync("HSCAN", key, ScanCursor(), "COUNT", size.ToString(CultureInfo.InvariantCulture)) as IList<object?> ?? [];
                var flat = reply.Count > 1 ? reply[1] as IList<object?> ?? [] : [];
                var rows = new List<object?[]>();
                for (var i = 0; i + 1 < flat.Count; i += 2) rows.Add([flat[i], flat[i + 1]]);
                return new Page(["field", "value"], rows, Next(reply.Count > 0 ? reply[0] : null));
            }
            case "set":
            {
                var reply = await session.CallAsync("SSCAN", key, ScanCursor(), "COUNT", size.ToString(CultureInfo.InvariantCulture)) as IList<object?> ?? [];
                var flat = reply.Count > 1 ? reply[1] as IList<object?> ?? [] : [];
                return new Page(["member"], flat.Select(m => new object?[] { m }).ToList(), Next(reply.Count > 0 ? reply[0] : null));
            }
            case "zset":
            {
                var reply = await session.CallAsync("ZSCAN", key, ScanCursor(), "COUNT", size.ToString(CultureInfo.InvariantCulture)) as IList<object?> ?? [];
                var flat = reply.Count > 1 ? reply[1] as IList<object?> ?? [] : [];
                var rows = new List<object?[]>();
                for (var i = 0; i + 1 < flat.Count; i += 2) rows.Add([flat[i], RedisSupport.ScoreOf(flat[i + 1])]);
                return new Page(["member", "score"], rows, Next(reply.Count > 0 ? reply[0] : null));
            }
            case "list":
            {
                var offset = ScanCursor() == "0" ? 0L : long.Parse(ScanCursor(), CultureInfo.InvariantCulture);
                // one item more than the page says whether there is a next page
                var items = await session.CallAsync("LRANGE", key, offset.ToString(CultureInfo.InvariantCulture), (offset + size).ToString(CultureInfo.InvariantCulture)) as IList<object?> ?? [];
                var page = items.Take(size).ToList();
                return new Page(["index", "value"], page.Select((v, i) => new object?[] { offset + i, v }).ToList(), items.Count > size ? (offset + size).ToString(CultureInfo.InvariantCulture) : null);
            }
            case "stream":
            {
                if (cursor != null && !System.Text.RegularExpressions.Regex.IsMatch(cursor, @"^\(?[0-9]+(-[0-9]+)?\z")) throw new InvalidOperationException("The cursor is not valid: it is the cursor of a previous answer");
                var entries = await ReadStreamAsync(session, key, cursor, size + 1);
                var page = entries.Take(size).ToList();
                var last = page.Count > 0 ? page[^1] as IList<object?> : null;
                return new Page(["id", "field", "value"], RedisSupport.StreamRows(page), entries.Count > size && last != null ? $"({RedisSupport.AsText(last[0])}" : null);
            }
            default:
                return new Page(["value"], [[$"(unsupported type {type})"]]);
        }
    }

    /// <summary><c>XRANGE key &lt;start&gt; + COUNT n</c>; <c>(id</c> is exclusive on Redis 6.2+, older servers get the incremented id.</summary>
    private static async Task<List<object?>> ReadStreamAsync(Session session, string key, string? cursor, int count)
    {
        var start = cursor ?? "-";
        try
        {
            return (await session.CallAsync("XRANGE", key, start, "+", "COUNT", count.ToString(CultureInfo.InvariantCulture)) as IList<object?> ?? []).ToList();
        }
        catch (RedisServerException ex) when (start.StartsWith('(') && ex.Message.Contains("invalid stream id", StringComparison.OrdinalIgnoreCase))
        {
            return (await session.CallAsync("XRANGE", key, RedisSupport.NextStreamId(start[1..]), "+", "COUNT", count.ToString(CultureInfo.InvariantCulture)) as IList<object?> ?? []).ToList();
        }
    }

    // ── Schema (deprecated: the objects listing lists the keys themselves) ──

    /// <summary>The Redis types as tables, from a bounded <c>SCAN</c> sample (never <c>KEYS</c>).</summary>
    public async Task<DataExplorerSchemaResult?> GetSchemaAsync(DataExplorerProviderOptions options, CancellationToken cancellationToken = default)
    {
        return await ScopedAsync(options, cancellationToken, async session =>
        {
            var all = new List<string>();
            var cursor = "0";
            var iterations = 0;
            do
            {
                var answer = await session.CallAsync("SCAN", cursor, "COUNT", "100") as IList<object?> ?? [];
                cursor = RedisSupport.AsText(answer.Count > 0 ? answer[0] : "0");
                if (answer.Count > 1 && answer[1] is IList<object?> keys) all.AddRange(keys.Select(RedisSupport.AsText));
                iterations++;
            }
            while (cursor != "0" && iterations < 10);

            var byType = new Dictionary<string, int>(StringComparer.Ordinal);
            if (all.Count > 0)
            {
                var types = await session.PipelineAsync(all.Select(k => new[] { "TYPE", k }).ToList());
                foreach (var (error, value) in types)
                {
                    var type = error == null && value is string text ? text : "string";
                    byType[type] = byType.GetValueOrDefault(type) + 1;
                }
            }
            var tables = byType.Keys.Select(type => new DataExplorerSchemaTable
            {
                Name = type,
                Type = type,
                Columns = SchemaColumns(type).Select(name => new DataExplorerSchemaColumn { Name = name, Type = "string", Nullable = true, PrimaryKey = name == "key" }).ToList(),
            }).ToList();
            return new DataExplorerSchemaResult { Source = options.Name, Tables = tables };
        });
    }

    private static string[] SchemaColumns(string type) => type switch
    {
        "string" => ["key", "value"],
        "hash" => ["key", "field", "value"],
        "list" => ["key", "index", "value"],
        "set" => ["key", "member"],
        "zset" => ["key", "member", "score"],
        _ => ["key", "value"],
    };
}
