using System.Globalization;
using System.Text;

namespace Qodalis.Server.Plugin.DataExplorer.Redis;

/// <summary>A reply, whether the command's own answer was cut to fit, and notices for the person.</summary>
internal sealed record RedisBoundedReply(object? Reply, bool Truncated, List<string> Messages);

/// <summary>
/// Bounded replies of the Redis provider. Redis builds a whole reply before it sends it, and the client builds it again in this
/// process, so <c>HGETALL big</c> or <c>LRANGE k 0 -1</c> on a key of millions of members would exhaust the memory before the row cap
/// could cut it. Every command whose reply grows with the data is therefore rewritten into a form that reads at most <c>want</c>
/// elements (the cap plus one, so a cut is seen): the full-reply commands of the collections into their cursor forms
/// (<c>HSCAN</c>, <c>SSCAN</c>, <c>SCAN MATCH</c>), ranges clamped, <c>COUNT</c> and <c>LIMIT</c> added or lowered, a string read
/// through <c>GETRANGE</c> and cut at <see cref="ValueMaxBytes"/>. What cannot be cut (a hash field read with <c>HGET</c>) is
/// refused when it is larger than that.
/// </summary>
internal static class RedisBounded
{
    /// <summary>The most bytes of a string value one reply carries; a longer string is cut and the answer says so.</summary>
    public const int ValueMaxBytes = 1_048_576;

    /// <summary><c>COUNT</c> hint of the scans that stand in for a full reply.</summary>
    public const int ScanStep = 1000;

    /// <summary>The most a client's own <c>COUNT</c> may ask.</summary>
    public const int MaxScanCount = 10_000;

    /// <summary>Round trips of a <c>KEYS</c> stand-in at most.</summary>
    public const int MaxKeysTrips = 2000;

    /// <summary>Streams one <c>XREAD</c> may name.</summary>
    public const int MaxXreadStreams = 20;

    private static long MaxSteps(int want) => Math.Min(Math.Max(10_000L, (long)Math.Ceiling(want / (double)ScanStep) * 4), 5_000_000L);

    private static bool IsInteger(string? value) => value != null && value.Length > 0 && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _) && value.All(c => c == '-' || char.IsAsciiDigit(c));

    private static string Text(object? value) => RedisSupport.AsText(value);

    private static long LengthOf(object? value) =>
        RedisSupport.AsNumber(value) is { } n && n >= 0 ? n : throw new InvalidOperationException("The server did not answer the length of the key");

    /// <summary>Removes a partial multi-byte character a byte cut left at the end, so text that was cut stays text.</summary>
    public static object? TrimPartialUtf8(object? value)
    {
        if (value is not byte[] bytes) return value;
        var strict = new UTF8Encoding(false, true);
        for (var drop = 1; drop <= 3 && drop < bytes.Length; drop++)
        {
            try
            {
                return strict.GetString(bytes, 0, bytes.Length - drop);
            }
            catch (DecoderFallbackException)
            {
                // try one byte less
            }
        }
        return value;
    }

    private static string CutMessage() => $"A string value was cut at {ValueMaxBytes} bytes";

    /// <summary>Index range arguments made absolute and clamped to <paramref name="want"/> elements; <c>null</c> when they are not whole numbers.</summary>
    private static (string From, string To)? ClampRange(string start, string stop, long? length, int want)
    {
        if (!IsInteger(start) || !IsInteger(stop)) return null;
        var from = long.Parse(start, CultureInfo.InvariantCulture);
        var to = long.Parse(stop, CultureInfo.InvariantCulture);
        if (from < 0 || to < 0)
        {
            if (length == null) return null;
            if (from < 0) from = Math.Max(length.Value + from, 0);
            if (to < 0) to = length.Value + to;
        }
        return (from.ToString(CultureInfo.InvariantCulture), Math.Min(to, from + want - 1).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary><c>LIMIT offset count</c> of a range command made to ask for at most <paramref name="want"/> elements (added when absent).</summary>
    private static List<string> LimitArgs(List<string> args, int from, int want)
    {
        var output = args.ToList();
        var at = output.FindIndex(from, a => a.Equals("LIMIT", StringComparison.OrdinalIgnoreCase));
        if (at >= 0 && at + 2 < output.Count && IsInteger(output[at + 1]) && IsInteger(output[at + 2]))
        {
            var count = long.Parse(output[at + 2], CultureInfo.InvariantCulture);
            output[at + 2] = (count < 0 ? want : Math.Min(count, want)).ToString(CultureInfo.InvariantCulture);
            return output;
        }
        if (at >= 0) return output;
        output.AddRange(["LIMIT", "0", want.ToString(CultureInfo.InvariantCulture)]);
        return output;
    }

    /// <summary>The option <c>COUNT n</c> of a command made to ask for at most <paramref name="want"/> entries (added when absent and <paramref name="add"/>).</summary>
    private static List<string> CountArgs(List<string> args, int from, int want, bool add = true)
    {
        var output = args.ToList();
        var at = output.FindIndex(Math.Min(from, output.Count), a => a.Equals("COUNT", StringComparison.OrdinalIgnoreCase));
        if (at >= 0 && at + 1 < output.Count && IsInteger(output[at + 1]))
        {
            output[at + 1] = Math.Max(0, Math.Min(long.Parse(output[at + 1], CultureInfo.InvariantCulture), want)).ToString(CultureInfo.InvariantCulture);
            return output;
        }
        if (at >= 0 || !add) return output;
        output.AddRange(["COUNT", want.ToString(CultureInfo.InvariantCulture)]);
        return output;
    }

    private static async Task<(List<object?[]> Items, bool Cut)> ScanAllAsync(
        Func<string[], Task<object?>> call, string[] lead, string[] tail, int width, int want, long maxTrips)
    {
        var seen = new Dictionary<string, object?[]>(StringComparer.Ordinal);
        var order = new List<string>();
        var cursor = "0";
        long trips = 0;
        do
        {
            var answer = await call([.. lead, cursor, .. tail, "COUNT", ScanStep.ToString(CultureInfo.InvariantCulture)]) as IList<object?>;
            // not a scan reply: nothing more to read
            if (answer is not { Count: > 1 } || answer[1] is not IList<object?> flat) break;
            cursor = Text(answer[0]);
            for (var i = 0; i + width <= flat.Count; i += width)
            {
                var unit = flat.Skip(i).Take(width).ToArray();
                var key = Text(unit[0]);
                if (seen.TryAdd(key, unit)) order.Add(key);
                if (seen.Count >= want) return (order.Select(k => seen[k]).ToList(), true);
            }
            trips++;
        }
        while (cursor != "0" && trips < maxTrips);
        return (order.Select(k => seen[k]).ToList(), cursor != "0");
    }

    /// <summary>
    /// Runs a command with its reply bounded to <paramref name="want"/> elements.
    /// </summary>
    /// <param name="call">Sends one command and answers its plain reply.</param>
    /// <param name="pipeline">Sends several commands in one round trip.</param>
    /// <param name="command">The command, upper case.</param>
    /// <param name="args">Its arguments.</param>
    /// <param name="want">The most elements one reply may carry (the row cap plus one).</param>
    public static async Task<RedisBoundedReply> CallAsync(
        Func<string[], Task<object?>> call,
        Func<IReadOnlyList<string[]>, Task<List<(Exception? Error, object? Value)>>> pipeline,
        string command,
        List<string> args,
        int want)
    {
        RedisBoundedReply Done(object? reply, bool truncated = false, List<string>? messages = null) => new(reply, truncated, messages ?? []);
        async Task<RedisBoundedReply> Plain(List<string>? more = null) => Done(await call([command, .. more ?? args]));
        if (args.Count == 0) return await Plain();
        var key = args[0];
        switch (command)
        {
            case "HGETALL":
            {
                var (items, cut) = await ScanAllAsync(call, ["HSCAN", key], [], 2, want, MaxSteps(want));
                return Done(items.SelectMany(u => u).ToList(), cut && items.Count >= want);
            }
            case "HKEYS" or "HVALS":
            {
                var (items, cut) = await ScanAllAsync(call, ["HSCAN", key], [], 2, want, MaxSteps(want));
                return Done(items.Select(u => u[command == "HKEYS" ? 0 : 1]).ToList(), cut && items.Count >= want);
            }
            case "SMEMBERS":
            {
                var (items, cut) = await ScanAllAsync(call, ["SSCAN", key], [], 1, want, MaxSteps(want));
                return Done(items.Select(u => u[0]).ToList(), cut && items.Count >= want);
            }
            case "KEYS":
            {
                var (items, cut) = await ScanAllAsync(call, ["SCAN"], ["MATCH", key], 1, want, MaxKeysTrips);
                var messages = cut && items.Count < want ? new List<string> { $"Only part of the keyspace was searched ({MaxKeysTrips} scan steps)" } : [];
                return Done(items.Select(u => u[0]).ToList(), cut, messages);
            }
            case "LRANGE":
            {
                var length = args.Count > 2 && (args[1].StartsWith('-') || args[2].StartsWith('-')) ? LengthOf(await call(["LLEN", key])) : (long?)null;
                var range = args.Count > 2 ? ClampRange(args[1], args[2], length, want) : null;
                return await Plain(range is { } r ? [key, r.From, r.To, .. args.Skip(3)] : args);
            }
            case "ZRANGE" or "ZREVRANGE":
            {
                if (args.Skip(3).Any(a => a.Equals("BYSCORE", StringComparison.OrdinalIgnoreCase) || a.Equals("BYLEX", StringComparison.OrdinalIgnoreCase))) return await Plain(LimitArgs(args, 3, want));
                var length = args.Count > 2 && (args[1].StartsWith('-') || args[2].StartsWith('-')) ? LengthOf(await call(["ZCARD", key])) : (long?)null;
                var range = args.Count > 2 ? ClampRange(args[1], args[2], length, want) : null;
                return await Plain(range is { } r ? [key, r.From, r.To, .. args.Skip(3)] : args);
            }
            case "ZRANGEBYSCORE" or "ZREVRANGEBYSCORE" or "ZRANGEBYLEX":
                return await Plain(LimitArgs(args, 3, want));
            case "XRANGE" or "XREVRANGE":
                return await Plain(CountArgs(args, 3, want));
            case "XREAD":
            {
                var upper = args.Select(a => a.ToUpperInvariant()).ToList();
                if (upper.Contains("BLOCK")) throw new InvalidOperationException("XREAD BLOCK is not allowed: a blocking read would hold the connection");
                var streams = upper.IndexOf("STREAMS");
                if (streams >= 0 && (args.Count - streams - 1) / 2 > MaxXreadStreams) throw new InvalidOperationException($"XREAD reads at most {MaxXreadStreams} streams at once");
                return await Plain(streams >= 0 ? [.. CountArgs(args.Take(streams).ToList(), 0, want), .. args.Skip(streams)] : args);
            }
            case "SCAN" or "HSCAN" or "SSCAN" or "ZSCAN":
                return await Plain(CountArgs(args, command == "SCAN" ? 1 : 2, MaxScanCount, add: false));
            case "SRANDMEMBER":
                return await Plain(args.Count > 1 && IsInteger(args[1]) && Math.Abs(long.Parse(args[1], CultureInfo.InvariantCulture)) > want
                    ? [key, (Math.Sign(long.Parse(args[1], CultureInfo.InvariantCulture)) * (long)want).ToString(CultureInfo.InvariantCulture)]
                    : args);
            case "LPOP" or "RPOP":
                if (args.Count > 1 && IsInteger(args[1]) && long.Parse(args[1], CultureInfo.InvariantCulture) >= want)
                    throw new InvalidOperationException($"{command} with a count of {args[1]} is not allowed: at most {want - 1} elements (the row limit) may be taken at once");
                return await Plain();
            case "GET":
                return await StringReadAsync(pipeline, key, 0, ValueMaxBytes - 1, true);
            case "GETRANGE":
            {
                if (args.Count < 3 || !IsInteger(args[1]) || !IsInteger(args[2])) return await Plain();
                var from = long.Parse(args[1], CultureInfo.InvariantCulture);
                var to = long.Parse(args[2], CultureInfo.InvariantCulture);
                // only a negative index needs the length of the string
                if (from < 0 || to < 0)
                {
                    var length = LengthOf(await call(["STRLEN", key]));
                    if (from < 0) from = Math.Max(length + from, 0);
                    if (to < 0) to = length + to;
                    to = Math.Min(to, length - 1);
                    if (to < from) return Done(string.Empty);
                }
                var cut = to - from + 1 > ValueMaxBytes;
                var read = await Plain([key, from.ToString(CultureInfo.InvariantCulture), (cut ? from + ValueMaxBytes - 1 : to).ToString(CultureInfo.InvariantCulture)]);
                return read with { Reply = cut ? TrimPartialUtf8(read.Reply) : read.Reply, Truncated = cut, Messages = cut ? [CutMessage()] : [] };
            }
            case "MGET":
            {
                var keys = args.Take(want).ToList();
                var answers = await pipeline(keys.SelectMany(k => new[] { new[] { "GETRANGE", k, "0", (ValueMaxBytes - 1).ToString(CultureInfo.InvariantCulture) }, ["STRLEN", k], ["EXISTS", k] }).ToList());
                var cut = false;
                var values = new List<object?>();
                for (var i = 0; i < keys.Count; i++)
                {
                    var (value, length, exists) = (answers[i * 3], answers[i * 3 + 1], answers[i * 3 + 2]);
                    // a key of another type or no key answers nil, as MGET does
                    if (value.Error != null || length.Error != null || exists.Error != null || RedisSupport.AsNumber(exists.Value) == 0) { values.Add(null); continue; }
                    var tooLong = (RedisSupport.AsNumber(length.Value) ?? 0) > ValueMaxBytes;
                    cut |= tooLong;
                    values.Add(tooLong ? TrimPartialUtf8(value.Value) : value.Value);
                }
                return Done(values, cut || args.Count > keys.Count, cut ? [CutMessage()] : []);
            }
            case "HGET":
                if (args.Count > 1) await AssertFieldSizeAsync(pipeline, key, [args[1]]);
                return await Plain();
            case "HMGET":
                await AssertFieldSizeAsync(pipeline, key, args.Skip(1).ToList());
                return await Plain();
            default:
                return await Plain();
        }
    }

    private static async Task<RedisBoundedReply> StringReadAsync(Func<IReadOnlyList<string[]>, Task<List<(Exception? Error, object? Value)>>> pipeline, string key, long from, long to, bool whole)
    {
        var answers = await pipeline([["GETRANGE", key, from.ToString(CultureInfo.InvariantCulture), to.ToString(CultureInfo.InvariantCulture)], ["STRLEN", key], ["EXISTS", key]]);
        foreach (var answer in answers) if (answer.Error != null) throw answer.Error;
        if (RedisSupport.AsNumber(answers[2].Value) == 0) return new RedisBoundedReply(null, false, []);
        var cut = whole && (RedisSupport.AsNumber(answers[1].Value) ?? 0) > ValueMaxBytes;
        return new RedisBoundedReply(cut ? TrimPartialUtf8(answers[0].Value) : answers[0].Value, cut, cut ? [CutMessage()] : []);
    }

    /// <summary>A hash field cannot be read in part: one over the limit is refused (<c>HSTRLEN</c> says before it is read).</summary>
    private static async Task AssertFieldSizeAsync(Func<IReadOnlyList<string[]>, Task<List<(Exception? Error, object? Value)>>> pipeline, string key, List<string> fields)
    {
        if (fields.Count == 0) return;
        var answers = await pipeline(fields.Select(f => new[] { "HSTRLEN", key, f }).ToList());
        for (var i = 0; i < answers.Count; i++)
        {
            // a server without HSTRLEN cannot tell: the read goes on
            if (answers[i].Error != null) continue;
            if ((RedisSupport.AsNumber(answers[i].Value) ?? 0) > ValueMaxBytes)
                throw new InvalidOperationException($"The value of field '{fields[i]}' is {answers[i].Value} bytes: at most {ValueMaxBytes} bytes are read at once");
        }
    }
}
