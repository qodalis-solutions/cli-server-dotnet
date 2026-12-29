using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Secrets;
using StackExchange.Redis;

namespace Qodalis.Server.Plugin.Cache.Redis;

/// <summary>What the cache-redis plugin does with a connection of type <c>redis</c>: the options to connect with, and the tester of the Connections page.</summary>
public static class CacheRedisConnections
{
    private static string Text(JsonNode? value) => value is JsonValue v ? (v.TryGetValue<string>(out var s) ? s : v.ToJsonString().Trim('"')) : "";

    /// <summary>
    /// The options to connect to the Redis a resolved connection describes. Built from the connection's FIELDS (host, port, user name, password, database, TLS), never from a connection
    /// string: the StackExchange string is split on commas, so a user name or password with a comma (or a <c>;</c>, a quote) could not be written in it. An override string (the field
    /// <c>connectionString</c>: a <c>redis://</c> URL or a StackExchange string given in code, an environment variable or an old setting) wins over the fields and is read as the
    /// store reads its url (<see cref="RedisCacheStore.ParseUrl"/>). Connecting does not abort on failure and the client timeouts are short, as for the store.
    /// </summary>
    /// <exception cref="InvalidOperationException">The connection has no host (and no override string), or is a live object without fields.</exception>
    public static ConfigurationOptions ConfigurationOf(QdResolvedConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Opaque) throw new InvalidOperationException($"the connection {connection.Name} is a live object without fields: it cannot be opened by the cache");
        if (connection.Text("connectionString") is { Length: > 0 } given) return RedisCacheStore.ParseUrl(given);
        var host = connection.Text("host").Trim().Trim('[', ']');
        if (host.Length == 0) throw new InvalidOperationException($"the connection {connection.Name} has no host");
        var options = new ConfigurationOptions { Ssl = connection.Settings["tls"] is JsonValue tls && tls.TryGetValue<bool>(out var on) && on };
        options.EndPoints.Add(host, int.TryParse(connection.Text("port"), out var port) && port > 0 ? port : 6379);
        if (connection.Text("username") is { Length: > 0 } user) options.User = user;
        if (connection.Text("password") is { Length: > 0 } password) options.Password = password;
        if (int.TryParse(connection.Text("database"), out var database) && database > 0) options.DefaultDatabase = database;
        return RedisCacheStore.WithShortTimeouts(options);
    }

    /// <summary>
    /// What tries a Redis connection (type <c>redis</c>): connects with <see cref="ConfigurationOf"/> (failing instead of retrying in the background), sends <c>PING</c>, reads
    /// <c>redis_version</c> from <c>INFO server</c> and disposes the connection. A failure is described in a sentence ("connection refused (host:port)", "authentication failed for
    /// user X") and never carries the password or the connection string. StackExchange.Redis is a hard reference of this plugin, so there is no "driver not installed" answer.
    /// </summary>
    public static QdConnectionTester Tester() => async resolved =>
    {
        var secrets = SecretsOf(resolved);
        string Scrub(string? text) => QdLogSafe.Scrub(QdConnectionTesting.ScrubMessage(text, secrets));
        ConfigurationOptions options;
        try
        {
            options = ConfigurationOf(resolved);
        }
        catch (InvalidOperationException ex)
        {
            // The connection has nothing to open (no host)
            return new QdConnectionTestOutcome(false, Scrub(ex.Message));
        }
        options.AbortOnConnectFail = true;
        options.AllowAdmin = true; // INFO is an admin command of the client; the tester sends nothing else of them
        options.ConnectTimeout = 3000;
        options.SyncTimeout = 3000;
        options.AsyncTimeout = 3000;
        ConnectionMultiplexer? multiplexer = null;
        try
        {
            multiplexer = await ConnectionMultiplexer.ConnectAsync(options);
            await multiplexer.GetDatabase().PingAsync();
            return new QdConnectionTestOutcome(true, ServerVersion: await VersionOfAsync(multiplexer));
        }
        catch (Exception ex)
        {
            // The client's own error can be wordy or empty: when the host does not answer, say that
            var reason = await QdConnectionTesting.PreflightAsync(resolved) ?? QdConnectionTesting.DescribeConnectionError(ex, QdConnectionTesting.TargetOf(resolved), 3);
            return new QdConnectionTestOutcome(false, Scrub(reason));
        }
        finally
        {
            if (multiplexer != null)
            {
                try { await multiplexer.DisposeAsync(); }
                catch { /* the result of the test is what counts */ }
            }
        }
    };

    /// <summary><c>redis_version</c> of <c>INFO server</c>; null when the server does not answer it (an ACL user may not run INFO: the connection works all the same).</summary>
    private static async Task<string?> VersionOfAsync(ConnectionMultiplexer multiplexer)
    {
        try
        {
            var info = await multiplexer.GetServer(multiplexer.GetEndPoints()[0]).InfoRawAsync("server");
            var version = Regex.Match(info ?? "", @"redis_version:([^\r\n]+)");
            return version.Success ? version.Groups[1].Value.Trim() : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The connection's own secrets for scrubbing: its password, its override string and its composed string.</summary>
    private static List<string> SecretsOf(QdResolvedConnection resolved)
    {
        var values = new List<string>();
        foreach (var value in new[] { resolved.Text("password"), resolved.Text("connectionString"), resolved.ConnectionString ?? "" })
            if (value.Length > 0) values.Add(value);
        return values;
    }
}
