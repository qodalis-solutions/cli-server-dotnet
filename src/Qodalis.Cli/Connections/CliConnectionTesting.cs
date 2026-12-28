using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Connections;
using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Connections;

/// <summary>Where a connection points: what a test message names.</summary>
public sealed record CliConnectionTarget(string Host, int Port, string? User);

/// <summary>What a failed attempt says in a sentence, and the core's TCP test for a type no installed plugin can test.</summary>
public static class CliConnectionTesting
{
    private static readonly Dictionary<string, int> DefaultPorts = new()
    {
        ["postgres"] = 5432, ["mysql"] = 3306, ["mssql"] = 1433, ["mongodb"] = 27017, ["redis"] = 6379, ["elasticsearch"] = 9200, ["rabbitmq"] = 5672,
    };

    /// <summary>The message with every credential gone: the connection's own secret values (as typed and percent-encoded), then what the scrubber finds.</summary>
    public static string ScrubMessage(string? message, IEnumerable<string> secretValues)
    {
        var text = message ?? "";
        foreach (var value in secretValues.Where(v => v.Length > 0).OrderByDescending(v => v.Length))
            foreach (var form in new[] { value, Uri.EscapeDataString(value) }.Distinct())
                text = text.Replace(form, "***", StringComparison.Ordinal);
        return CliSecretRedaction.Redact(DataExplorerSecrets.Scrub(text));
    }

    private static string Text(JsonNode? v) => v is JsonValue jv ? (jv.TryGetValue<string>(out var s) ? s : jv.ToString()) : "";

    /// <summary>The host, port and user of a resolved connection: its fields, else the URL of its connection string or <c>node</c>. Null for a file (sqlite).</summary>
    public static CliConnectionTarget? TargetOf(CliResolvedConnection connection, int? defaultPort = null)
    {
        var s = connection.Settings;
        var user = Text(s["username"]) is { Length: > 0 } u ? u : Text(s["user"]) is { Length: > 0 } u2 ? u2 : null;
        var fallback = DefaultPorts.TryGetValue(connection.Type, out var known) ? known : defaultPort ?? 0;
        var host = Text(s["host"]);
        if (host.Length > 0)
            return new CliConnectionTarget(host.Trim('[', ']'), int.TryParse(Text(s["port"]), out var p) && p > 0 ? p : fallback, user);
        foreach (var candidate in new[] { connection.ConnectionString ?? "", Text(s["node"]), Text(s["connectionString"]) })
        {
            if (candidate.Length == 0 || !Uri.TryCreate(candidate, UriKind.Absolute, out var url) || string.IsNullOrEmpty(url.Host)) continue;
            var scheme = url.Scheme == "https" ? 443 : url.Scheme == "http" ? 80 : 0;
            var fromUrl = Uri.UnescapeDataString(url.UserInfo.Split(':')[0]);
            var who = user ?? (fromUrl.Length > 0 ? fromUrl : null);
            return new CliConnectionTarget(url.Host.Trim('[', ']'), !url.IsDefaultPort ? url.Port : fallback > 0 ? fallback : scheme, who);
        }
        return null;
    }

    private static readonly System.Text.RegularExpressions.Regex Auth = new(
        @"password authentication failed|access denied|login failed|authentication failed|authentication error|wrongpass|invalid password|invalid username-password|access_refused|unauthori[sz]ed|status code 401|\b401\b|auth.*required|noauth",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex TimedOut = new(@"timed? ?out|timeout", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// What a failed connection attempt says, in a sentence: "connection refused (localhost:5432)", "host not found (name)", "timed out after N s", "authentication failed for user X".
    /// Never the text of a connection string or a password: only what the error's kind and a few known driver phrasings tell; any other message is kept (callers scrub it).
    /// </summary>
    public static string DescribeConnectionError(Exception? error, CliConnectionTarget? target = null, int? timeoutSeconds = null)
    {
        var where = target == null ? "" : $"{target.Host}{(target.Port > 0 ? ":" + target.Port : "")}";
        var socket = FindSocketError(error);
        var message = error?.Message ?? "";
        switch (socket)
        {
            case SocketError.ConnectionRefused:
                return where.Length > 0 ? $"connection refused ({where})" : "connection refused";
            case SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData:
                return target != null ? $"host not found ({target.Host})" : "host not found";
            case SocketError.HostUnreachable or SocketError.NetworkUnreachable:
                return where.Length > 0 ? $"host unreachable ({where})" : "host unreachable";
            case SocketError.ConnectionReset or SocketError.Shutdown:
                return where.Length > 0 ? $"connection closed by the server ({where})" : "connection closed by the server";
        }
        if (socket == SocketError.TimedOut || FindInner<TimeoutException>(error) != null || FindInner<OperationCanceledException>(error) != null || TimedOut.IsMatch(message))
            return timeoutSeconds is > 0 ? $"timed out after {timeoutSeconds} s" : "timed out";
        if (Auth.IsMatch(message)) return target?.User is { Length: > 0 } user ? $"authentication failed for user {user}" : "authentication failed";
        return message.Trim() is { Length: > 0 } text ? text : "the connection could not be opened";
    }

    private static T? FindInner<T>(Exception? e) where T : Exception
    {
        for (var current = e; current != null; current = current.InnerException)
        {
            if (current is T match) return match;
            if (current is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions) if (FindInner<T>(inner) is { } found) return found;
        }
        return null;
    }

    private static SocketError? FindSocketError(Exception? e)
    {
        for (var current = e; current != null; current = current.InnerException)
        {
            if (current is SocketException s) return s.SocketErrorCode;
            if (current is AggregateException aggregate)
                foreach (var inner in aggregate.InnerExceptions) if (FindSocketError(inner) is { } found) return found;
        }
        return null;
    }

    /// <summary>Opens a TCP connection to the host and port and answers the readable reason when it fails (null: the host answers, or there is no host to try).</summary>
    public static async Task<string?> PreflightAsync(CliResolvedConnection connection, int timeoutMs = 5000)
    {
        var target = TargetOf(connection);
        if (target == null || target.Port <= 0) return null;
        var seconds = Math.Max(1, (int)Math.Round(timeoutMs / 1000.0));
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(target.Host, target.Port, cts.Token);
            return null;
        }
        catch (OperationCanceledException)
        {
            return DescribeConnectionError(new TimeoutException(), target, seconds);
        }
        catch (Exception e)
        {
            return DescribeConnectionError(e, target, seconds);
        }
    }

    /// <summary>
    /// What the core does for a type no installed plugin can test: opens a TCP connection to the host and port and closes it. Sign-in is not checked, which the result says
    /// (<c>level: reachable</c>). A <c>sqlite</c> file is not opened either.
    /// </summary>
    public static async Task<CliConnectionTestOutcome> TestReachableAsync(CliResolvedConnection connection, CliConnectionTypeDescriptor? descriptor, int timeoutMs)
    {
        const string note = "The host answers; sign-in was not checked: no installed plugin can test this type";
        if (connection.Type == "sqlite")
            return new CliConnectionTestOutcome(true, "The file path is set; the file was not opened: no installed plugin can test this type", Level: "reachable");
        var target = TargetOf(connection, descriptor?.DefaultPort);
        if (target == null || target.Port <= 0) return new CliConnectionTestOutcome(false, "No host and port to try, and no installed plugin can test this type");
        var seconds = Math.Max(1, (int)Math.Round(timeoutMs / 1000.0));
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(target.Host, target.Port, cts.Token);
            return new CliConnectionTestOutcome(true, note, Level: "reachable");
        }
        catch (OperationCanceledException)
        {
            return new CliConnectionTestOutcome(false, $"timed out after {seconds} s ({target.Host}:{target.Port})");
        }
        catch (Exception e)
        {
            return new CliConnectionTestOutcome(false, DescribeConnectionError(e, target, seconds));
        }
    }
}
