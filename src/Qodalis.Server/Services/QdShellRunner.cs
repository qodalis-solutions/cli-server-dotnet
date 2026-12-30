using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Abstractions.Audit;
using Qodalis.Server.Secrets;
using Qodalis.Server.Security;

namespace Qodalis.Server.Services;

/// <summary>A command to run: <paramref name="Cwd"/> is relative to the shell's working directory; <paramref name="Timeout"/> defaults to 60 s, capped by the shell's <c>MaxDuration</c>.</summary>
public sealed record ShellRunRequest(string Command, string? Cwd = null, TimeSpan? Timeout = null);

/// <summary>What <see cref="QdShellRunner.RunAsync"/> returns: <c>ExitCode</c> is null when the command was killed (timeout, abort, shutdown).</summary>
/// <param name="ExitCode">The exit code; null when killed.</param>
/// <param name="Output">stdout and stderr in the order they arrived: UTF-8, no control characters, at most 256 KiB (the first and the last part).</param>
/// <param name="Truncated">The middle of a long output is left out.</param>
/// <param name="TimedOut">The timeout killed it.</param>
public sealed record ShellRunResult(int? ExitCode, string Output, bool Truncated, bool TimedOut);

/// <summary>The output of a background command since an offset, the offset to continue from, and its state.</summary>
public sealed record ShellReadResult(string Output, long Next, bool Running, int? ExitCode);

/// <summary>A refused or failed shell request; <see cref="Code"/> is stable (<c>unavailable</c>, <c>permission_denied</c>, <c>too_many_sessions</c>, <c>invalid_cwd</c>, <c>not_found</c>, <c>spawn_failed</c>).</summary>
public sealed class QdShellRunException(string code, string message) : Exception(message)
{
    /// <summary>The stable error code.</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Runs one shell command without a terminal (no PTY): the configured shell with <c>-c</c>, the minimal environment of the shell options,
/// stdout and stderr in one ring, the whole process tree ended on timeout, cancellation, stop or shutdown. It takes a caller, not a request,
/// so it exists only in the shell's <c>users</c> mode (the caller needs <c>shell:execute</c> and the server access) and <c>anonymous</c> mode.
/// A running command takes a slot of the same registry as an open terminal, so it counts against <c>MaxSessionsPerUser</c> and
/// <c>MaxSessions</c> together with them.
/// </summary>
public sealed class QdShellRunner : IDisposable
{
    /// <summary>What the runner returns and keeps of one command's output: the first and the last part, 256 KiB at most.</summary>
    public const int OutputLimit = 256 * 1024;

    /// <summary>A command run without a timeout ends after this long.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(60);

    /// <summary>A background command ends after this long when the shell has no <c>MaxDuration</c>.</summary>
    public static readonly TimeSpan BackgroundDefault = TimeSpan.FromHours(1);

    /// <summary>A finished background command can be read this long after it ended.</summary>
    public static readonly TimeSpan FinishedKeep = TimeSpan.FromMinutes(10);

    /// <summary>At most this many finished background commands are kept; the oldest go first.</summary>
    public const int FinishedKeepCount = 50;

    // Longest the omission marker can be, kept out of the budget so the whole output stays within OutputLimit
    private const int MarkerReserve = 128;
    private const int PartLimit = (OutputLimit - MarkerReserve) / 2;
    private static readonly TimeSpan PipeCloseWait = TimeSpan.FromMilliseconds(200);

    private readonly QdServerOptions _server;
    private readonly QdShellSessionRegistry _registry;
    private readonly IServiceProvider _services;
    private readonly ILogger<QdShellRunner> _logger;
    private readonly ShellSessionManager _setup;
    private readonly bool _usersMode;
    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly object _slots = new();
    private Func<IQdAuthBridge?> _bridge;
    private int _nextId;
    private int _disposed;

    /// <summary>Initializes a new instance of <see cref="QdShellRunner"/>.</summary>
    public QdShellRunner(QdServerOptions server, QdShellSessionRegistry registry, IServiceProvider services,
        ILogger<QdShellRunner>? logger = null, IHostApplicationLifetime? lifetime = null)
    {
        _server = server;
        _registry = registry;
        _services = services;
        _logger = logger ?? NullLogger<QdShellRunner>.Instance;
        _setup = new ShellSessionManager(NullLogger<ShellSessionManager>.Instance, server, registry);
        _usersMode = services.GetService<IQdAuthBridge>() != null;
        _bridge = () => _services.GetService<IQdAuthBridge>();
        // The server stops: nothing the runner started outlives it
        lifetime?.ApplicationStopping.Register(KillAll);
    }

    /// <summary>Replaces the lookup of the authentication bridge (the server-access check), to prove that a missing one refuses.</summary>
    /// <summary>Runs right after the process started (tests make it fail to prove that nothing is left behind).</summary>
    internal Action? AfterStartForTests { get; set; }

    internal void UseAuthBridgeForTests(Func<IQdAuthBridge?> bridge) => _bridge = bridge;

    /// <summary>Running commands, background and foreground.</summary>
    public int RunningCount => _jobs.Values.Count(j => j.Running);

    /// <summary>Finished background commands that can still be read.</summary>
    public int FinishedCount => _jobs.Values.Count(j => !j.Running);

    /// <summary>
    /// True when the shell is enabled and decides by the caller alone: users mode (and no token or <c>Authorize</c> check on top, which need
    /// a request) or anonymous mode. Never in token, custom and locked mode.
    /// </summary>
    public bool Available()
    {
        if (!_server.EnableShell) return false;
        var options = _server.Shell;
        var mode = QdShellAccess.ResolveMode(options, _usersMode);
        if (mode != QdShellAuthModes.Users && mode != QdShellAuthModes.Anonymous) return false;
        return string.IsNullOrEmpty(options.Token) && options.Authorize == null;
    }

    /// <summary>Runs a command to its end (or to the timeout, the cancellation, the shutdown) and returns what it printed.</summary>
    public async Task<ShellRunResult> RunAsync(ShellRunRequest request, QdPrincipal? caller, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            AssertAllowed(caller);
            return new ShellRunResult(null, string.Empty, false, false);
        }

        var job = Launch(request, caller, background: false);
        try
        {
            using var _ = cancellationToken.Register(() => job.Kill(killed: true));
            await job.Done.ConfigureAwait(false);
        }
        finally
        {
            // A foreground run is never kept to be read: not when it ends, not when it is cancelled
            _jobs.TryRemove(job.Id, out var _);
        }
        var (output, _, truncated) = job.Ring.Read(0);
        return new ShellRunResult(job.ExitCode, output, truncated, job.TimedOut);
    }

    /// <summary>Starts a command in the background; it ends by itself, at <c>MaxDuration</c> (default an hour), by <see cref="StopAsync"/> or at shutdown. Returns its id.</summary>
    public Task<string> StartAsync(ShellRunRequest request, QdPrincipal? caller) => Task.FromResult(Launch(request, caller, background: true).Id);

    /// <summary>The output since byte offset <paramref name="after"/> of a background command, the offset to continue from, and its state.</summary>
    public ShellReadResult Read(string id, QdPrincipal? caller, long after = 0)
    {
        var job = Owned(id, caller);
        var (output, next, _) = job.Ring.Read(after);
        return new ShellReadResult(output, next, job.Running, job.ExitCode);
    }

    /// <summary>Ends a background command (its whole process tree) and waits until it has ended.</summary>
    public async Task StopAsync(string id, QdPrincipal? caller)
    {
        var job = Owned(id, caller);
        if (!job.Running) return;
        await WriteAuditAsync("shell.stop", job, new() { ["id"] = job.Id, ["cwd"] = job.Cwd }).ConfigureAwait(false);
        job.Kill(killed: true);
        await job.Done.ConfigureAwait(false);
    }

    /// <summary>
    /// Ends the running commands that a tool call with this origin started (the assistant's conversation whose identity ended), whoever the caller was, and waits until they have ended.
    /// Returns how many it ended; the commands of other origins are left alone.
    /// </summary>
    public async Task<int> StopStartedByAsync(QdToolOrigin origin)
    {
        var jobs = _jobs.Values.Where(j => j.Running && j.Origin is { } o && o.Kind == origin.Kind && o.Id == origin.Id).ToList();
        foreach (var job in jobs)
        {
            await WriteAuditAsync("shell.stop", job, new() { ["id"] = job.Id, ["cwd"] = job.Cwd }).ConfigureAwait(false);
            job.Kill(killed: true);
        }
        foreach (var job in jobs) await job.Done.ConfigureAwait(false);
        return jobs.Count;
    }

    /// <summary>Ends every running command at once, without a grace period (the server is going away).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        KillAll();
    }

    // ------------------------------------------------------------------------------------------------------- checks

    private string OwnerKeyOf(QdPrincipal? caller) => _usersMode ? "user:" + caller?.UserId : "anonymous";

    /// <summary>Throws unless the shell can run commands for this caller.</summary>
    private void AssertAllowed(QdPrincipal? caller)
    {
        if (!Available()) throw new QdShellRunException("unavailable", "The shell is not available to tools on this server");
        if (!_usersMode) return;
        // The server access comes first: an account the server turns away has no business asking what else it may do.
        // No bridge to ask means no way to tell: refuse, never skip the check.
        var bridge = _bridge();
        if (caller == null || bridge == null)
            throw new QdShellRunException("permission_denied", $"Permission denied: {QdRoutePolicy.ShellExecute} is required");
        if (bridge.ServerAccessPermission is { } access && !QdServerAccess.Holds(caller, access))
            throw new QdShellRunException("permission_denied", "Permission denied: this account cannot use this server (server access)");
        if (!caller.Can(QdRoutePolicy.ShellExecute))
            throw new QdShellRunException("permission_denied", $"Permission denied: {QdRoutePolicy.ShellExecute} is required");
    }

    private string ResolveCwd(string? requested)
    {
        var baseDir = _setup.GetWorkingDirectory();
        var cwd = string.IsNullOrWhiteSpace(requested) ? baseDir : Path.GetFullPath(requested, baseDir);
        if (!Directory.Exists(cwd)) throw new QdShellRunException("invalid_cwd", $"The working directory does not exist: {cwd}");
        return cwd;
    }

    /// <summary>The job of this id when the caller owns it; one that is not theirs answers like one that does not exist.</summary>
    private Job Owned(string id, QdPrincipal? caller)
    {
        AssertAllowed(caller);
        if (!_jobs.TryGetValue(id, out var job) || !job.Background || job.OwnerKey != OwnerKeyOf(caller))
            throw new QdShellRunException("not_found", $"No such background command: {id}");
        return job;
    }

    // ------------------------------------------------------------------------------------------------------- launch

    private Job Launch(ShellRunRequest request, QdPrincipal? caller, bool background)
    {
        AssertAllowed(caller);
        if (string.IsNullOrWhiteSpace(request.Command)) throw new QdShellRunException("spawn_failed", "The command is empty");
        var ownerKey = OwnerKeyOf(caller);
        var cwd = ResolveCwd(request.Cwd);

        var options = _server.Shell;
        var (shell, args) = _setup.GetShellInfo(request.Command);
        var marker = ShellProcessTree.NewMarker();
        var maxDuration = options.MaxDuration is { } m && m > TimeSpan.Zero ? m : (TimeSpan?)null;
        var limit = background
            ? Min(maxDuration ?? BackgroundDefault, MaxTimeout)
            : Min(Min(request.Timeout is { } t && t > TimeSpan.Zero ? t : DefaultTimeout, maxDuration ?? MaxTimeout), MaxTimeout);

        // The slot is taken in the registry the terminals use: the person's limit and the total count both kinds together
        var slot = _registry.TryRegister(ownerKey, options.MaxSessionsPerUser, options.MaxSessions,
            _usersMode ? QdShellAuthModes.Users : QdShellAuthModes.Anonymous, caller, remoteAddress: null);
        if (slot == null) throw new QdShellRunException("too_many_sessions", "Too many shell sessions are running");

        var psi = new ProcessStartInfo
        {
            FileName = shell,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = cwd,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        _setup.BuildEnvironment(psi.Environment, shell, 80, 24, marker);

        var job = new Job($"cmd-{Interlocked.Increment(ref _nextId)}", ownerKey, caller, request.Command, cwd, background, marker, QdToolOriginScope.Current, slot);
        Process? process = null;
        try
        {
            process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.Start();
        }
        catch (Exception ex)
        {
            try { process?.Dispose(); } catch (InvalidOperationException) { }
            slot.Dispose();
            _logger.LogError("Shell command spawn failed: {Failure}", QdLogSafe.Failure(ex));
            throw new QdShellRunException("spawn_failed", "Failed to start the shell");
        }

        try
        {
            AfterStartForTests?.Invoke();
            job.Process = process;
            try { process.StandardInput.Close(); } catch (IOException) { /* it exited already */ }
            // The terminals' registry also ends a command: a session that ends, the server that stops
            slot.OnTerminate = (_, _, _) => job.Kill(killed: true);
            job.Terminator = () => ShellProcessTree.Terminate(process, marker, _logger);
            _jobs[job.Id] = job;
            if (background) _ = WriteAuditAsync("shell.start", job, new() { ["id"] = job.Id, ["cwd"] = cwd });

            job.Done = SuperviseAsync(job, process, limit);
            return job;
        }
        catch (Exception ex)
        {
            // Whatever failed between the start and the wait: never a running process, a taken slot or a job nobody waits for
            ShellProcessTree.KillNow(process, marker, _logger);
            _jobs.TryRemove(job.Id, out var _);
            slot.Dispose();
            try { process.Dispose(); } catch (InvalidOperationException) { }
            _logger.LogError("Shell command setup failed: {Failure}", QdLogSafe.Failure(ex));
            throw new QdShellRunException("spawn_failed", "Failed to start the shell");
        }
    }

    private async Task SuperviseAsync(Job job, Process process, TimeSpan limit)
    {
        var decoders = new[] { new Utf8Reader(job.Ring, 0), new Utf8Reader(job.Ring, 1) };
        var readers = Task.WhenAll(decoders[0].PumpAsync(process.StandardOutput.BaseStream), decoders[1].PumpAsync(process.StandardError.BaseStream));
        CancellationTokenSource? timeout = null;
        CancellationTokenRegistration onTimeout = default;
        try
        {
            timeout = new CancellationTokenSource(limit);
            onTimeout = timeout.Token.Register(() =>
            {
                job.TimedOut = true;
                job.Kill(killed: false);
            });
            await process.WaitForExitAsync().ConfigureAwait(false);
            job.ExitCode = job.Terminated ? null : process.ExitCode;
            // A child the shell left running may hold the pipes: give them a moment, then end what is left
            var closed = await Task.WhenAny(readers, Task.Delay(PipeCloseWait)) == readers;
            if (!closed || ShellProcessTree.AnyMarked(job.Marker)) ShellProcessTree.KillNow(process, job.Marker, _logger);
            await Task.WhenAny(readers, Task.Delay(PipeCloseWait)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError("Shell command failed: {Failure}", QdLogSafe.Failure(ex));
            job.Ring.Write("failed to start the shell\n"u8.ToArray(), 1);
            ShellProcessTree.KillNow(process, job.Marker, _logger);
        }
        finally
        {
            foreach (var d in decoders) d.End();
            onTimeout.Dispose(); // the limit no longer applies; cancelling it here would count as a timeout
            timeout?.Dispose();
            job.FinishedAt = DateTime.UtcNow;
            job.Running = false;
            job.Slot.Dispose();
            try { process.Dispose(); } catch (InvalidOperationException) { }
        }

        await WriteAuditAsync("shell.run", job, new()
        {
            ["cwd"] = job.Cwd,
            ["exitCode"] = job.ExitCode,
            ["timedOut"] = job.TimedOut,
            ["background"] = job.Background,
            ["killed"] = job.Killed,
            ["durationMs"] = (long)(job.FinishedAt - job.StartedAt).TotalMilliseconds,
        }).ConfigureAwait(false);
        if (job.Background) Retire(job);
    }

    /// <summary>Keeps a finished background command readable for a while, and no more than a fixed number of them.</summary>
    private void Retire(Job job)
    {
        _ = Task.Delay(FinishedKeep).ContinueWith(_ => _jobs.TryRemove(job.Id, out var _), TaskScheduler.Default);
        var finished = _jobs.Values.Where(j => !j.Running && j.Background).OrderBy(j => j.FinishedAt).ToList();
        foreach (var old in finished.Take(Math.Max(0, finished.Count - FinishedKeepCount))) _jobs.TryRemove(old.Id, out var _);
    }

    private void KillAll()
    {
        foreach (var job in _jobs.Values.Where(j => j.Running))
        {
            job.Killed = true;
            // The server is going away, maybe before a delayed SIGKILL could run: no grace period
            ShellProcessTree.KillNow(job.Process, job.Marker, _logger);
        }
    }

    /// <summary>The longest a command may run when the shell has no <c>MaxDuration</c> (also the most a tool call can ask for).</summary>
    public static readonly TimeSpan MaxTimeout = TimeSpan.FromDays(1);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    // ------------------------------------------------------------------------------------------------------- audit

    /// <summary>Writes an audit entry as the caller, inside the tool call that started the command, so its origin is stamped even on a later entry.</summary>
    private async Task WriteAuditAsync(string eventName, Job job, Dictionary<string, object?> properties)
    {
        var store = _services.GetService<IAuditStore>();
        if (store == null) return;
        var command = job.Command.Length > 200 ? job.Command[..200] + "…" : job.Command;
        properties["command"] = job.Command.Length > 2000 ? job.Command[..2000] + "…" : job.Command;
        var entry = new AuditEntry
        {
            Event = eventName,
            Username = job.Caller?.UserName ?? "anonymous",
            UserId = job.Caller?.UserId,
            Details = command,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Properties = properties,
            Metadata = job.Caller?.SessionId is { } session ? new AuditMetadata { SessionId = session } : null,
        };
        try
        {
            using var _ = job.Origin is { } origin ? QdToolOriginScope.Begin(origin) : null;
            await store.LogAsync(entry).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError("Shell audit failed: {Failure}", QdLogSafe.Failure(ex));
        }
    }

    // ------------------------------------------------------------------------------------------------------- jobs

    private sealed class Job(string id, string ownerKey, QdPrincipal? caller, string command, string cwd, bool background, string marker, QdToolOrigin? origin, QdShellSessionHandle slot)
    {
        public string Id { get; } = id;
        public string OwnerKey { get; } = ownerKey;
        public QdPrincipal? Caller { get; } = caller;
        public string Command { get; } = command;
        public string Cwd { get; } = cwd;
        public bool Background { get; } = background;
        public string Marker { get; } = marker;
        public QdToolOrigin? Origin { get; } = origin;
        public QdShellSessionHandle Slot { get; } = slot;
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public DateTime FinishedAt { get; set; }
        public OutputRing Ring { get; } = new();
        public Process? Process { get; set; }
        public Action? Terminator { get; set; }
        public volatile bool Running = true;
        public int? ExitCode { get; set; }
        public bool TimedOut { get; set; }

        /// <summary>Ended by <see cref="Kill"/> (timeout, stop, cancellation, shutdown) rather than by itself.</summary>
        public bool Killed { get; set; }
        public bool Terminated => Killed || TimedOut;
        public Task Done { get; set; } = Task.CompletedTask;

        public void Kill(bool killed)
        {
            if (!Running) return;
            if (killed) Killed = true;
            try { Terminator?.Invoke(); }
            catch (Exception) { /* already gone */ }
        }
    }

    // ------------------------------------------------------------------------------------------------------- output

    private static readonly Regex Ansi = new(@"\u001b\[[0-9;?]*[ -/]*[@-~]", RegexOptions.Compiled);
    private static readonly Regex Control = new(@"[\u0000-\u0008\u000b\u000c\u000e-\u001f\u007f]", RegexOptions.Compiled);

    /// <summary>Text that is safe in JSON, a database and a prompt: ANSI sequences gone, other control characters replaced.</summary>
    private static string Sanitize(string text) => Control.Replace(Ansi.Replace(text, string.Empty), "\uFFFD");

    /// <summary>Reads one pipe as UTF-8: a character split across two reads is kept whole.</summary>
    private sealed class Utf8Reader(OutputRing ring, int source)
    {
        public async Task PumpAsync(Stream stream)
        {
            var buffer = new byte[8192];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0) ring.Write(buffer.AsSpan(0, read).ToArray(), source);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // the pipe closed under us
            }
        }

        public void End() => ring.End(source);
    }

    /// <summary>
    /// The output of one command: the first and the last <see cref="PartLimit"/> bytes of the sanitized stream, the middle dropped.
    /// Offsets count bytes of the sanitized stream, so a reader can ask for what is new since the last <c>next</c>.
    /// </summary>
    private sealed class OutputRing
    {
        private readonly object _gate = new();
        private readonly byte[] _head = new byte[PartLimit];
        private int _headLength;
        private List<byte[]> _tail = [];
        private int _tailLength;
        private long _total;
        private readonly Decoder[] _decoders = [new UTF8Encoding(false, false).GetDecoder(), new UTF8Encoding(false, false).GetDecoder()];

        /// <summary>Source 0 is stdout, 1 stderr: each has its own decoder.</summary>
        public void Write(byte[] chunk, int source)
        {
            lock (_gate)
            {
                var chars = new char[Encoding.UTF8.GetMaxCharCount(chunk.Length) + 4];
                var n = _decoders[source].GetChars(chunk, 0, chunk.Length, chars, 0, flush: false);
                PushText(new string(chars, 0, n));
            }
        }

        /// <summary>Flushes what a decoder holds back (an incomplete character at the end of a stream).</summary>
        public void End(int source)
        {
            lock (_gate)
            {
                var chars = new char[8];
                var n = _decoders[source].GetChars([], 0, 0, chars, 0, flush: true);
                if (n > 0) PushText(new string(chars, 0, n));
            }
        }

        private void PushText(string raw)
        {
            var text = Sanitize(raw);
            if (text.Length > 0) Push(Encoding.UTF8.GetBytes(text));
        }

        private void Push(byte[] buf)
        {
            _total += buf.Length;
            var offset = 0;
            if (_headLength < PartLimit)
            {
                var n = Math.Min(PartLimit - _headLength, buf.Length);
                Array.Copy(buf, 0, _head, _headLength, n);
                _headLength += n;
                offset = n;
            }
            if (offset < buf.Length)
            {
                var rest = buf[offset..];
                _tail.Add(rest);
                _tailLength += rest.Length;
                if (_tailLength > PartLimit * 2) Compact();
            }
        }

        private void Compact()
        {
            if (_tailLength <= PartLimit) return;
            var all = _tail.SelectMany(b => b).ToArray();
            var kept = all[^PartLimit..];
            _tail = [kept];
            _tailLength = kept.Length;
        }

        /// <summary>The text from byte offset <paramref name="after"/> of the stream on, and the offset to ask for next time.</summary>
        public (string Output, long Next, bool Truncated) Read(long after)
        {
            lock (_gate)
            {
                Compact();
                var start = after > 0 ? after : 0;
                var tail = _tail.SelectMany(b => b).ToArray();
                var tailStart = _total - tail.Length;
                var omitted = _total - _headLength - _tailLength;
                var gapped = omitted > 0;
                var sb = new StringBuilder();
                if (start < _headLength)
                {
                    ReadOnlySpan<byte> slice = _head.AsSpan((int)start, _headLength - (int)start);
                    if (start > 0) slice = TrimLeadingContinuation(slice);
                    if (gapped) slice = TrimIncompleteEnd(slice);
                    sb.Append(Encoding.UTF8.GetString(slice));
                }
                if (gapped && start < tailStart)
                    sb.Append($"\n[... {tailStart - Math.Max(start, _headLength)} bytes omitted ...]\n");
                if (start < _total && tail.Length > 0)
                {
                    ReadOnlySpan<byte> slice = tail.AsSpan((int)Math.Max(0, start - tailStart));
                    if (start > tailStart || gapped) slice = TrimLeadingContinuation(slice);
                    sb.Append(Encoding.UTF8.GetString(slice));
                }
                return (sb.ToString(), _total, gapped);
            }
        }

        /// <summary>Drops an incomplete UTF-8 character at the end.</summary>
        private static ReadOnlySpan<byte> TrimIncompleteEnd(ReadOnlySpan<byte> buf)
        {
            for (var back = 1; back <= 3 && back <= buf.Length; back++)
            {
                var b = buf[^back];
                if ((b & 0xc0) == 0x80) continue;
                var need = b >= 0xf0 ? 4 : b >= 0xe0 ? 3 : b >= 0xc0 ? 2 : 1;
                return need > back ? buf[..^back] : buf;
            }
            return buf;
        }

        /// <summary>Drops continuation bytes at the start (the rest of a character cut off before it).</summary>
        private static ReadOnlySpan<byte> TrimLeadingContinuation(ReadOnlySpan<byte> buf)
        {
            var i = 0;
            while (i < buf.Length && i < 3 && (buf[i] & 0xc0) == 0x80) i++;
            return buf[i..];
        }
    }
}
