using System.Text;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Connections;
using Qodalis.Server.Secrets;
using RabbitMQ.Client;

namespace Qodalis.Server.Plugin.Events.RabbitMq;

/// <summary>What the events-rabbitmq plugin does with a connection of type <c>rabbitmq</c>: the URI to connect with, and the tester of the Connections page.</summary>
public static class RabbitMqConnections
{
    /// <summary>
    /// The <c>amqp(s)://user:password@host:port/vhost</c> URI of a resolved connection: composed from its fields with the user name, password and virtual host percent-encoded
    /// (<see cref="Uri.EscapeDataString"/>, so <c>@ : / , ? #</c> and <c>%</c> in them survive the trip through the client's URI parsing), or its override string as written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The connection has no host (and no override string), or is a live object without fields.</exception>
    public static string UriOf(QdResolvedConnection connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.Opaque) throw new InvalidOperationException($"the connection {connection.Name} is a live object without fields: it cannot be opened by the events");
        if (string.IsNullOrEmpty(connection.ConnectionString)) throw new InvalidOperationException($"the connection {connection.Name} has no host");
        return connection.ConnectionString;
    }

    /// <summary>
    /// What tries a RabbitMQ connection (type <c>rabbitmq</c>): opens an AMQP connection with <see cref="UriOf"/>, reads the broker's version (else its product) from the server
    /// properties and closes it. A failure is described in a sentence ("connection refused (host:port)", "authentication failed for user X") and never carries the password or the URI.
    /// RabbitMQ.Client is a hard reference of this plugin, so there is no "driver not installed" answer.
    /// </summary>
    /// <param name="connect">How the AMQP connection is opened (default: the client's <see cref="ConnectionFactory"/> with a timeout of 5 seconds, no recovery); a test passes its own.</param>
    public static QdConnectionTester Tester(Func<Uri, CancellationToken, Task<IConnection>>? connect = null)
    {
        connect ??= async (uri, ct) => await new ConnectionFactory
        {
            Uri = uri, AutomaticRecoveryEnabled = false, TopologyRecoveryEnabled = false,
            RequestedConnectionTimeout = TimeSpan.FromSeconds(5), SocketReadTimeout = TimeSpan.FromSeconds(5), SocketWriteTimeout = TimeSpan.FromSeconds(5),
        }.CreateConnectionAsync(ct);
        return async resolved =>
        {
            var secrets = new List<string>();
            foreach (var value in new[] { resolved.Text("password"), resolved.Text("connectionString"), resolved.ConnectionString ?? "" })
                if (value.Length > 0) secrets.Add(value);
            string Scrub(string? text) => QdLogSafe.Scrub(QdConnectionTesting.ScrubMessage(text, secrets));
            Uri uri;
            try
            {
                uri = new Uri(UriOf(resolved));
            }
            catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
            {
                return new QdConnectionTestOutcome(false, Scrub(ex is UriFormatException ? "the connection's address is not a valid amqp URI" : ex.Message));
            }
            IConnection? connection = null;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                connection = await connect(uri, timeout.Token);
                return new QdConnectionTestOutcome(true, ServerVersion: ServerVersionOf(connection));
            }
            catch (Exception ex)
            {
                // The client's own error wraps the socket error and can be wordy: when the host does not answer, say that
                var reason = await QdConnectionTesting.PreflightAsync(resolved) ?? QdConnectionTesting.DescribeConnectionError(ex, QdConnectionTesting.TargetOf(resolved), 10);
                return new QdConnectionTestOutcome(false, Scrub(reason));
            }
            finally
            {
                if (connection != null)
                {
                    try { await connection.CloseAsync(); }
                    catch { /* the result of the test is what counts */ }
                    try { await connection.DisposeAsync(); }
                    catch { /* ditto */ }
                }
            }
        };
    }

    private static string? ServerVersionOf(IConnection connection)
    {
        static string? Text(IDictionary<string, object?>? properties, string key) =>
            properties != null && properties.TryGetValue(key, out var value) ? value switch { byte[] bytes => Encoding.UTF8.GetString(bytes), string s => s, _ => null } : null;
        var properties = connection.ServerProperties;
        var version = Text(properties, "version");
        if (!string.IsNullOrWhiteSpace(version)) return version.Trim();
        return Text(properties, "product") is { Length: > 0 } product ? product.Trim() : null;
    }
}
