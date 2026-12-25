using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;

namespace Qodalis.Cli.Tests.Helpers;

/// <summary>
/// A WebSocket client of the test server that collects the JSON messages it receives and says how the server closed it
/// (the port of the tests' <c>open()</c> helper of cli-server-node).
/// </summary>
public sealed class WsSession : IAsyncDisposable
{
    private readonly WebSocket _socket;
    private readonly List<JsonElement> _messages = [];
    private readonly TaskCompletionSource<(int? Code, string? Reason)> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _loop;

    private WsSession(WebSocket socket)
    {
        _socket = socket;
        _loop = Task.Run(ReadAsync);
    }

    /// <summary>Connects; an upgrade the server refuses throws <see cref="InvalidOperationException"/> (status code in its text).</summary>
    public static async Task<WsSession> OpenAsync(IHost host, string pathAndQuery, string? origin = null, string hostName = "localhost")
    {
        var client = host.GetTestServer().CreateWebSocketClient();
        if (origin != null) client.ConfigureRequest = r => r.Headers["Origin"] = origin;
        return new WsSession(await client.ConnectAsync(new Uri("ws://" + hostName + pathAndQuery), CancellationToken.None));
    }

    public IReadOnlyList<JsonElement> Messages
    {
        get { lock (_messages) return _messages.ToArray(); }
    }

    public Task<(int? Code, string? Reason)> Closed => _closed.Task;

    /// <summary>How the server closed the socket (fails after <paramref name="timeoutMs"/>).</summary>
    public Task<(int? Code, string? Reason)> ClosedAsync(int timeoutMs = 30000) => _closed.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs));

    public static string Type(JsonElement message) => message.GetProperty("type").GetString()!;

    /// <summary>Waits until a received message satisfies <paramref name="predicate"/>.</summary>
    public async Task<JsonElement> UntilAsync(Func<JsonElement, bool> predicate, int timeoutMs = 30000)
    {
        var start = Environment.TickCount64;
        while (true)
        {
            foreach (var m in Messages) if (predicate(m)) return m;
            if (Environment.TickCount64 - start > timeoutMs) throw new TimeoutException("no such message: " + string.Join(" ", Messages.Select(m => m.GetRawText())));
            await Task.Delay(10);
        }
    }

    public Task SendAsync(object message) =>
        _socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message)), WebSocketMessageType.Text, true, CancellationToken.None);

    /// <summary>Closes the client's side.</summary>
    public async Task CloseAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(2000);
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", cts.Token);
        }
        catch (Exception)
        {
            // best effort
        }
    }

    private async Task ReadAsync()
    {
        var buffer = new byte[16 * 1024];
        using var current = new MemoryStream();
        try
        {
            while (true)
            {
                var result = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    try { await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch (Exception) { }
                    _closed.TrySetResult(((int?)result.CloseStatus, result.CloseStatusDescription));
                    return;
                }
                current.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                var message = JsonSerializer.Deserialize<JsonElement>(Encoding.UTF8.GetString(current.GetBuffer(), 0, (int)current.Length));
                current.SetLength(0);
                lock (_messages) _messages.Add(message);
            }
        }
        catch (Exception)
        {
            _closed.TrySetResult((null, null));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        _socket.Dispose();
    }
}
