using System.Net;
using System.Net.Sockets;
using System.Text;
using Qodalis.Server.Plugin.Config.Redis;

namespace Qodalis.Server.Tests;

/// <summary>
/// NOT A REAL REDIS. A small TCP server that speaks RESP the way Redis does for the few commands the Redis stores send, so the real StackExchange.Redis client runs its real
/// handshake, its real <c>PING</c> and its real <c>EVAL</c> with several keys, and the reply goes back through the real RESP parser (what the in-memory fakes of the tests skip).
/// <c>EVAL</c> understands exactly one script, <see cref="RedisConfigStore.VersionsScript"/> (an HGET of <c>version</c> per key, 0 for a missing one), by interpreting what it does:
/// the Lua is not run, so a change of the script text makes the fake refuse it, and whether the Lua itself is right is still only known from a real Redis.
/// </summary>
internal sealed class FakeRespRedis : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly List<TcpClient> _clients = [];

    /// <summary>The hashes of the "database": key to field to value.</summary>
    public Dictionary<string, Dictionary<string, string>> Hashes { get; } = new(StringComparer.Ordinal);

    /// <summary>Every command received after the handshake (<c>PING</c>, <c>EVAL</c>), upper-case name and arguments.</summary>
    public List<string> Commands { get; } = [];

    /// <summary>The arguments of every <c>AUTH</c> and <c>HELLO</c> the client sent (after the command name): what proves which user and password it signed in with.</summary>
    public List<string[]> Handshakes { get; } = [];

    /// <summary>When set, <c>PING</c> answers this error instead of <c>PONG</c> (a Redis that cannot serve).</summary>
    public string? PingError { get; set; }

    /// <summary>While true a command is read but its reply is held back (a Redis that hangs); the held replies go out when it turns false.</summary>
    public volatile bool Hang;

    public FakeRespRedis()
    {
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string Url => $"redis://127.0.0.1:{Port}/0";

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                lock (_clients) _clients.Add(client);
                _ = Task.Run(() => ServeAsync(client));
            }
        }
        catch (Exception)
        {
            // stopped
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        try
        {
            using var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.Latin1, false, 4096, leaveOpen: true);
            // Commands are read and noted at once; the replies go out in order, held back while <see cref="Hang"/> is true
            var tail = Task.CompletedTask;
            while (!_stop.IsCancellationRequested)
            {
                var args = await ReadCommandAsync(reader);
                if (args == null) return;
                var bytes = Encoding.Latin1.GetBytes(Handle(args));
                var previous = tail;
                tail = Task.Run(async () =>
                {
                    await previous;
                    while (Hang && !_stop.IsCancellationRequested) await Task.Delay(10);
                    await stream.WriteAsync(bytes, _stop.Token);
                });
            }
        }
        catch (Exception)
        {
            // a closed connection
        }
    }

    private static async Task<List<string>?> ReadCommandAsync(StreamReader reader)
    {
        var head = await reader.ReadLineAsync();
        if (head == null) return null;
        if (!head.StartsWith('*')) return head.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var count = int.Parse(head[1..]);
        var args = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var size = int.Parse((await reader.ReadLineAsync())![1..]);
            var buffer = new char[size];
            var read = 0;
            while (read < size) read += await reader.ReadAsync(buffer, read, size - read);
            await reader.ReadLineAsync();
            args.Add(new string(buffer));
        }
        return args;
    }

    private static string Bulk(string text) => $"${text.Length}\r\n{text}\r\n";

    private string Handle(List<string> args)
    {
        var name = args[0].ToUpperInvariant();
        switch (name)
        {
            case "PING":
                lock (Commands) Commands.Add("PING");
                return PingError != null ? $"-{PingError}\r\n" : args.Count > 1 ? Bulk(args[1]) : "+PONG\r\n";
            case "ECHO":
                return Bulk(args.Count > 1 ? args[1] : "");
            case "INFO":
                lock (Commands) Commands.Add("INFO " + string.Join(' ', args.Skip(1)));
                return Bulk("# Server\r\nredis_version:7.2.4\r\nredis_mode:standalone\r\nrole:master\r\nconnected_slaves:0\r\n");
            case "CLIENT":
            case "SELECT":
            case "AUTH":
            case "HELLO":
                // HELLO is refused as an old Redis does, so the client stays on RESP2
                if (name is "AUTH" or "HELLO") lock (Handshakes) Handshakes.Add([name, .. args.Skip(1)]);
                return name == "HELLO" ? "-ERR unknown command 'HELLO'\r\n" : "+OK\r\n";
            case "SET":
                lock (Commands) Commands.Add("SET");
                return "+OK\r\n";
            case "GET":
                lock (Commands) Commands.Add("GET");
                return "$-1\r\n";
            case "HGETALL":
                lock (Commands) Commands.Add("HGETALL");
                return "*0\r\n";
            case "CONFIG":
                return "*0\r\n";
            case "EVAL":
                return Eval(args);
            default:
                return $"-ERR unknown command '{args[0]}'\r\n";
        }
    }

    private string Eval(List<string> args)
    {
        lock (Commands) Commands.Add("EVAL " + string.Join(' ', args.Skip(2)));
        if (args[1] != RedisConfigStore.VersionsScript) return "-ERR this fake runs the versions script only\r\n";
        var keys = args.Skip(3).Take(int.Parse(args[2])).ToList();
        var reply = new StringBuilder($"*{keys.Count}\r\n");
        lock (Hashes)
            foreach (var key in keys)
                reply.Append(':').Append(Hashes.TryGetValue(key, out var hash) && hash.TryGetValue("version", out var version) ? long.Parse(version) : 0).Append("\r\n");
        return reply.ToString();
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        lock (_clients)
            foreach (var client in _clients) client.Dispose();
    }
}
