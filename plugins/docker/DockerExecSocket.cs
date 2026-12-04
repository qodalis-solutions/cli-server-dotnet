using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Services;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>
/// The exec WebSocket (<c>/ws/v1/qcli/docker/exec?host=&amp;container=&amp;cmd=&amp;user=&amp;cols=&amp;rows=&amp;ticket=</c>, also
/// <c>/ws/qcli/docker/exec</c>): an interactive session with a TTY (cli-server-node's exec-socket.ts). The messages are
/// those of <c>/ws/v1/qcli/shell</c>: the client sends <c>{ type: "stdin", data }</c> and <c>{ type: "resize", cols, rows }</c>;
/// the server <c>{ type: "ready", shell, os }</c>, <c>{ type: "stdout", data }</c>, <c>{ type: "exit", code }</c> (the exec's
/// real exit code) and <c>{ type: "error", message }</c>. The server's socket hook answers the sign-in (4401) and
/// <c>docker:exec</c> (4403) before this runs; a browser cannot read the status of a refused upgrade, so once the caller
/// may open a session every refusal (an unknown host or container, a hidden or protected container, read-only mode, a
/// container that is not running, an unreachable engine) is one <c>{ type: "error", message }</c> with the REST error's text,
/// then a normal close (1000). Closing the socket ends the session.
/// </summary>
public static class DockerExecSocket
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The endpoint the plugin registers (<c>docker:exec</c> on a protected server).</summary>
    public static readonly CliPluginSocket Endpoint = new()
    {
        Path = DockerCommands.ExecSocketPath,
        Permission = DockerPermissions.Exec,
        Handle = HandleAsync,
    };

    /// <summary>What the <c>ready</c> message says the shell is: a short label, <c>sh</c> for the default shell, else the first word of the command.</summary>
    public static string ReadyShell(string? cmd, IReadOnlyList<string> command) => string.IsNullOrEmpty(cmd) ? "sh" : command[0];

    private const int MaxUserLength = 256;
    private const int MaxClientMessageBytes = 1024 * 1024;

    private static int Dimension(string? value, int fallback) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 1000 ? n : fallback;

    private static string Message(object message) => JsonSerializer.Serialize(message, Json);

    public static async Task HandleAsync(CliPluginSocketConnection connection)
    {
        var service = connection.HttpContext.RequestServices.GetRequiredService<DockerService>();
        var query = connection.HttpContext.Request.Query;
        var caller = DockerCaller.Of(connection.Principal);

        // The server's hook checks the permission too; a principal without docker:exec never gets a shell, whatever the hook did
        if (connection.Principal != null && !connection.Principal.Can(DockerPermissions.Exec))
        {
            await connection.CloseAsync(4403, "forbidden");
            return;
        }

        // Refusals after the sign-in and permission checks: one error message, then a normal close
        async Task RefuseAsync(string text)
        {
            await connection.SendTextAsync(Message(new { type = "error", message = text }));
            await connection.CloseAsync(1000, "error");
        }

        // The client leaving (or the server ending the session) stops everything, whatever the exec is doing: the receive
        // loop runs from the start, so a client that goes while the session starts does not leave the exec attached
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(connection.Ended);
        DockerExecSession? exec = null;
        var execLock = new object();
        void EndExec()
        {
            lock (execLock) exec?.Stream.Dispose();
        }
        cts.Token.Register(EndExec);

        Task? receive = null;
        try
        {
            try
            {
                service.AssertCaller(caller);
            }
            catch (DockerEngineException)
            {
                await connection.CloseAsync(4401, "login required");
                return;
            }

            // Without a signed-in caller (allowUnprotected) a page of another site may not open a session
            if (connection.Principal == null && DockerCrossSite.IsCrossSite(connection.HttpContext.Request))
            {
                await connection.CloseAsync(4403, DockerCrossSite.Text);
                return;
            }

            receive = ReceiveAsync(connection, () => { lock (execLock) return exec; }, cts);

            var container = query["container"].FirstOrDefault();
            if (string.IsNullOrEmpty(container))
            {
                await RefuseAsync("container is required");
                return;
            }
            var user = query["user"].FirstOrDefault();
            if (user is { Length: > MaxUserLength })
            {
                await RefuseAsync($"user is too long ({MaxUserLength} characters at most)");
                return;
            }
            DockerPreparedExec prepared;
            try
            {
                var cmd = query["cmd"].FirstOrDefault();
                prepared = await service.PrepareExecSessionAsync(query["host"].FirstOrDefault(), container,
                    string.IsNullOrEmpty(cmd) ? null : CliValueHelpers.SplitShellWords(cmd), user, caller, cts.Token);
            }
            catch (Exception ex) when (!cts.IsCancellationRequested)
            {
                await RefuseAsync(ex.Message);
                return;
            }
            if (cts.IsCancellationRequested) return;

            DockerExecSession started;
            try
            {
                started = await service.StartExecSessionAsync(prepared, Dimension(query["cols"].FirstOrDefault(), 80), Dimension(query["rows"].FirstOrDefault(), 24), caller, cts.Token);
            }
            catch (Exception ex) when (!cts.IsCancellationRequested)
            {
                await RefuseAsync(ex.Message);
                return;
            }
            lock (execLock) exec = started;
            if (cts.IsCancellationRequested)
            {
                EndExec();
                return;
            }

            await connection.SendTextAsync(Message(new { type = "ready", shell = ReadyShell(query["cmd"].FirstOrDefault(), prepared.Command), os = "linux" }));
            var code = await PumpAsync(connection, started, cts);
            if (cts.IsCancellationRequested) return;
            await connection.SendTextAsync(Message(new { type = "exit", code }));
            await connection.CloseAsync(1000, "exit");
            // the client answers the close; do not wait forever for it
            await Task.WhenAny(receive, Task.Delay(TimeSpan.FromSeconds(2)));
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            // the client left (or the session was ended) while the exec was being prepared or started
        }
        finally
        {
            cts.Cancel();
            EndExec();
            if (receive != null)
            {
                try { await receive; } catch (Exception) { /* the socket is gone */ }
            }
        }
    }

    /// <summary>Copies the exec's output to the socket; the exit code (the real one) when it ends, 0 once the session was closed.</summary>
    private static async Task<int> PumpAsync(CliPluginSocketConnection connection, DockerExecSession exec, CancellationTokenSource cts)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var buffer = new byte[16 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        try
        {
            while (true)
            {
                var read = await exec.Stream.ReadAsync(buffer, cts.Token);
                if (read == 0) break;
                var count = decoder.GetChars(buffer, 0, read, chars, 0);
                if (count > 0) await connection.SendTextAsync(Message(new { type = "stdout", data = new string(chars, 0, count) }), cts.Token);
            }
        }
        catch (Exception) when (cts.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception)
        {
            return 1;
        }
        // The exit message carries the exec's real exit code (read once the engine says it finished)
        return cts.IsCancellationRequested ? 0 : await exec.ExitCodeAsync();
    }

    /// <summary>Reads the client's messages (stdin, resize) until it closes the socket, then ends the session.</summary>
    private static async Task ReceiveAsync(CliPluginSocketConnection connection, Func<DockerExecSession?> exec, CancellationTokenSource cts)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        try
        {
            while (connection.Socket.State is System.Net.WebSockets.WebSocketState.Open or System.Net.WebSockets.WebSocketState.CloseSent)
            {
                var result = await connection.Socket.ReceiveAsync(buffer, cts.Token);
                if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
                if (message.Length + result.Count > MaxClientMessageBytes)
                {
                    await connection.CloseAsync(1009, "message too big");
                    break;
                }
                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                if (result.MessageType != System.Net.WebSockets.WebSocketMessageType.Text) continue;
                await HandleMessageAsync(exec(), text);
            }
        }
        catch (Exception)
        {
            // the client is gone
        }
        finally
        {
            cts.Cancel();
        }
    }

    private static async Task HandleMessageAsync(DockerExecSession? exec, string text)
    {
        if (exec == null) return;
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)) return;
            switch (type.GetString())
            {
                case "stdin" when root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.String:
                    var bytes = Encoding.UTF8.GetBytes(data.GetString()!);
                    await exec.Stream.WriteAsync(bytes);
                    await exec.Stream.FlushAsync();
                    break;
                case "resize":
                    await exec.ResizeAsync(Dimension(Raw(root, "cols"), 80), Dimension(Raw(root, "rows"), 24));
                    break;
            }
        }
        catch (Exception)
        {
            // not JSON, or the exec ended
        }
    }

    private static string? Raw(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText() : null;
}
