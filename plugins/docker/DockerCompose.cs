using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>A compose file found by a rule: the path it is known by and its real path (what the CLI is given).</summary>
public sealed record FoundComposeFile(string Path, string Real);

/// <summary>What <see cref="DockerCompose.RunAsync"/> is given.</summary>
public sealed class ComposeRunOptions
{
    /// <summary>The program and its leading words (<c>composeCommand</c> split), then the arguments.</summary>
    public required IReadOnlyList<string> Argv { get; init; }

    public required string Cwd { get; init; }

    /// <summary>The whole environment of the process (nothing is inherited).</summary>
    public IReadOnlyDictionary<string, string> Env { get; init; } = new Dictionary<string, string>();

    public required TimeSpan Timeout { get; init; }

    /// <summary>Called with the last (at most 200) lines whenever there is a new line.</summary>
    public Action<List<string>>? OnLines { get; init; }

    /// <summary>Running processes are added here (killed when the plugin stops).</summary>
    public ComposeProcesses? Registry { get; init; }
}

/// <summary>What <see cref="DockerCompose.RunAsync"/> returns; it never throws.</summary>
/// <param name="ExitCode">The exit code; null when the time limit killed the process or it could not be started.</param>
/// <param name="TimedOut">The time limit killed it.</param>
/// <param name="SpawnError">The CLI could not be started (not found, not executable).</param>
/// <param name="Lines">The last 200 lines of stdout and stderr merged, without ANSI codes, cut at 2000 characters.</param>
/// <param name="Text">The same output as text, at most 64 KB.</param>
public sealed record ComposeRunResult(int? ExitCode, bool TimedOut, Exception? SpawnError, List<string> Lines, string Text);

/// <summary>The compose processes that are running: <see cref="KillAll"/> stops them (the server is stopping).</summary>
public sealed class ComposeProcesses
{
    private readonly HashSet<Process> _running = [];

    internal void Add(Process process)
    {
        lock (_running) _running.Add(process);
    }

    internal void Remove(Process process)
    {
        lock (_running) _running.Remove(process);
    }

    public void KillAll()
    {
        Process[] all;
        lock (_running)
        {
            all = [.. _running];
            _running.Clear();
        }
        foreach (var p in all) DockerCompose.Kill(p);
    }
}

/// <summary>
/// Compose support (contract section 12, cli-server-node's compose.ts): where the compose files are (only under
/// <c>composeRoots</c>) and running the <c>docker compose</c> CLI. Every path is checked here (real paths, regular files,
/// sizes), the CLI is started without a shell from an argument list with a cleared environment, and its output is only
/// ever shown, never interpreted. The label that names a compose file is written by whoever created the container, so
/// it is never trusted: a file is used only when its path is absolute, ends in <c>.yml</c> or <c>.yaml</c>, its real
/// path (symlinks resolved) lies under the real path of one of the roots, and it is a regular file of at most 256 KB
/// (read from the open file, for at most that many bytes). Anything else is null, without an error.
/// </summary>
public static partial class DockerCompose
{
    /// <summary>The files that make a folder a stack, in the order they are looked for.</summary>
    public static readonly string[] FileNames = ["compose.yaml", "compose.yml", "docker-compose.yml", "docker-compose.yaml"];

    public const int FileCap = 256 * 1024;
    private const int MaxFoldersPerRoot = 200;
    private const int MaxLogLines = 200;
    private const int MaxLine = 2000;
    private const int MaxOutput = 64 * 1024;

    [GeneratedRegex(@"\.ya?ml\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YamlName();

    /// <summary>Names of stacks: what a folder under a root must be called to be one.</summary>
    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,62}$")]
    public static partial Regex StackName();

    [GeneratedRegex(@"\x1b\[[0-9;?]*[ -/]*[@-~]|\x1b[@-Z\\-_]|\x1b\][^\x07]*\x07")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"\n|\r(?!\n)")]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"^docker-compose(\.exe)?$", RegexOptions.IgnoreCase)]
    private static partial Regex LegacyName();

    public static string StripAnsi(string text) => Ansi().Replace(text, "");

    // ---------------------------------------------------------------------------------------------------------
    // Where the files are
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>The real paths of the roots that exist (absolute paths only).</summary>
    public static List<string> RealRoots(IEnumerable<string> roots) =>
        roots.Where(r => !string.IsNullOrEmpty(r) && Path.IsPathRooted(r)).Select(RealPath).OfType<string>().ToList();

    /// <summary>Whether <paramref name="real"/> is a root or lies under one (the sibling <c>/data-x</c> of <c>/data</c> does not).</summary>
    public static bool IsUnderRoot(string real, IEnumerable<string> roots) =>
        RealRoots(roots).Any(r => real == r || real.StartsWith(r.EndsWith('/') ? r : r + "/", StringComparison.Ordinal));

    /// <summary>
    /// A compose file that may be used: the real path of an absolute <c>.yml</c>/<c>.yaml</c> path whose real path lies
    /// under a root, a regular file of at most <paramref name="maxBytes"/> bytes; else null (never an error).
    /// </summary>
    public static string? Check(string? path, IReadOnlyList<string> roots, int maxBytes = FileCap)
    {
        if (path == null || !Path.IsPathRooted(path) || !YamlName().IsMatch(path)) return null;
        try
        {
            var real = RealPath(path);
            if (real == null || !YamlName().IsMatch(real) || !IsUnderRoot(real, roots)) return null;
            var info = new FileInfo(real);
            return info.Exists && info.Length <= maxBytes ? real : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The text of a checked compose file, read from the open file for at most <paramref name="maxBytes"/> bytes; null when it fails any check.</summary>
    public static string? Read(string path, IReadOnlyList<string> roots, int maxBytes)
    {
        var real = Check(path, roots, maxBytes);
        if (real == null) return null;
        try
        {
            using var handle = File.OpenHandle(real, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var size = RandomAccess.GetLength(handle);
            if (size > maxBytes) return null;
            var buffer = new byte[maxBytes];
            var length = 0;
            while (length < maxBytes)
            {
                var n = RandomAccess.Read(handle, buffer.AsSpan(length, maxBytes - length), length);
                if (n == 0) break;
                length += n;
            }
            return Encoding.UTF8.GetString(buffer, 0, length);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The stack folder <c>&lt;root&gt;/&lt;name&gt;</c>: a real directory (not a link) directly under the root.</summary>
    private static bool IsStackFolder(string root, string name)
    {
        try
        {
            var info = new DirectoryInfo(Path.Combine(root, name));
            return info.Exists && info.LinkTarget == null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// <c>&lt;root&gt;/&lt;name&gt;/compose.yaml|compose.yml|docker-compose.yml|docker-compose.yaml</c>, the first that passes the
    /// checks, in the order of the roots. The stack folder must be a real folder directly under the root: a link
    /// <c>a -&gt; b</c> is not the stack <c>a</c>.
    /// </summary>
    public static FoundComposeFile? FindRootFile(string name, IReadOnlyList<string> roots)
    {
        if (!StackName().IsMatch(name)) return null;
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(root) || !IsStackFolder(root, name)) continue;
            foreach (var file in FileNames)
            {
                var path = Path.Combine(root, name, file);
                var real = Check(path, roots);
                if (real != null) return new FoundComposeFile(path, real);
            }
        }
        return null;
    }

    /// <summary>The stacks of the roots' immediate sub-folders (at most 200 per root): a valid name and one of the four files.</summary>
    public static List<(string Name, FoundComposeFile File)> Discover(IReadOnlyList<string> roots)
    {
        var found = new Dictionary<string, FoundComposeFile>();
        var order = new List<string>();
        foreach (var root in roots)
        {
            if (string.IsNullOrEmpty(root) || !Path.IsPathRooted(root)) continue;
            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(root).Select(Path.GetFileName).OfType<string>()
                    .OrderBy(n => n, StringComparer.Ordinal).Take(MaxFoldersPerRoot).ToList();
            }
            catch (Exception)
            {
                continue;
            }
            foreach (var name in entries)
            {
                if (found.ContainsKey(name) || !StackName().IsMatch(name)) continue;
                // the order of the roots decides: a folder of an earlier root hides the same name in a later one
                var file = FindRootFile(name, roots);
                if (file == null) continue;
                found[name] = file;
                order.Add(name);
            }
        }
        return order.Select(n => (n, found[n])).ToList();
    }

    /// <summary>A folder that is a real directory (not a link) whose real path is under a root.</summary>
    public static bool IsPlainFolderUnderRoot(string folder, IReadOnlyList<string> roots)
    {
        try
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists || info.LinkTarget != null) return false;
            var real = RealPath(folder);
            return real != null && IsUnderRoot(real, roots);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The program name of a compose command (<c>docker-compose</c> behaves differently from <c>docker compose</c>).</summary>
    public static bool IsLegacy(IReadOnlyList<string> argv) => argv.Count > 0 && LegacyName().IsMatch(Path.GetFileName(argv[0]));

    /// <summary>The path with every symbolic link resolved (like realpath); null when a part does not exist or the links loop.</summary>
    internal static string? RealPath(string path)
    {
        if (OperatingSystem.IsWindows()) return Directory.Exists(path) || File.Exists(path) ? Path.GetFullPath(path) : null;
        var pending = new LinkedList<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries));
        var resolved = new List<string>();
        var links = 0;
        while (pending.Count > 0)
        {
            var segment = pending.First!.Value;
            pending.RemoveFirst();
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (resolved.Count > 0) resolved.RemoveAt(resolved.Count - 1);
                continue;
            }
            var candidate = "/" + string.Join('/', resolved.Append(segment));
            var info = new FileInfo(candidate);
            if (info.LinkTarget is { } target)
            {
                if (++links > 40) return null;
                if (Path.IsPathRooted(target)) resolved.Clear();
                foreach (var part in target.Split('/', StringSplitOptions.RemoveEmptyEntries).Reverse()) pending.AddFirst(part);
                continue;
            }
            if (!info.Exists && !Directory.Exists(candidate)) return null;
            resolved.Add(segment);
        }
        return "/" + string.Join('/', resolved);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Running the CLI
    // ---------------------------------------------------------------------------------------------------------

    /// <summary>Kills a process with its whole tree.</summary>
    internal static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            try { process.Kill(); }
            catch (Exception)
            {
                // already gone
            }
        }
    }

    /// <summary>
    /// Runs the compose CLI without a shell (an argument list, a cleared environment); at the time limit the process and
    /// its children are killed. Never throws. Stdout and stderr are merged line by line; a line that never ends is cut
    /// at 2000 characters and the rest of it dropped. Output that arrives together is ordered stdout first (the two
    /// pipes are read by different threads, so which came first is otherwise left to chance).
    /// </summary>
    public static async Task<ComposeRunResult> RunAsync(ComposeRunOptions options)
    {
        var lines = new List<string>();
        var text = new StringBuilder();
        var partial = new[] { "", "" };
        var dropping = new[] { false, false };
        var settled = false;
        var gate = new object();

        void Push(string line)
        {
            var clean = StripAnsi(line).Replace("\r", "");
            if (string.IsNullOrWhiteSpace(clean)) return;
            var cut = clean.Length > MaxLine ? $"{clean[..MaxLine]}…" : clean;
            lines.Add(cut);
            if (lines.Count > MaxLogLines) lines.RemoveAt(0);
            if (text.Length < MaxOutput) text.Append(cut).Append('\n');
            options.OnLines?.Invoke([.. lines]);
        }

        // a progress display redraws a line with \r: every redraw is a line of its own
        void Feed(int kind, string chunk)
        {
            var parts = LineBreak().Split(partial[kind] + chunk);
            partial[kind] = parts[^1];
            foreach (var part in parts[..^1])
            {
                Push(part);
                dropping[kind] = false;
            }
            if (partial[kind].Length > MaxLine)
            {
                partial[kind] = $"{partial[kind][..MaxLine]}…";
                dropping[kind] = true;
            }
            else if (dropping[kind])
            {
                partial[kind] = "";
            }
        }

        void Flush()
        {
            for (var kind = 0; kind < 2; kind++)
            {
                if (partial[kind].Length > 0) Push(partial[kind]);
                partial[kind] = "";
            }
        }

        ComposeRunResult Result(int? exitCode, bool timedOut, Exception? spawnError = null)
        {
            lock (gate)
            {
                if (!settled) Flush();
                settled = true;
                return new ComposeRunResult(exitCode, timedOut, spawnError, [.. lines], text.ToString());
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = options.Argv[0],
            WorkingDirectory = options.Cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in options.Argv.Skip(1)) psi.ArgumentList.Add(arg);
        psi.Environment.Clear();
        foreach (var (key, value) in options.Env) psi.Environment[key] = value;

        Process process;
        try
        {
            process = Process.Start(psi) ?? throw new InvalidOperationException("the process did not start");
        }
        catch (Exception ex)
        {
            return Result(null, false, ex);
        }

        options.Registry?.Add(process);
        try
        {
            try { process.StandardInput.Close(); }
            catch (Exception)
            {
                // the process did not wait for input
            }

            var channel = Channel.CreateUnbounded<(int Kind, string Chunk)>();
            async Task ReadAsync(int kind, Stream stream)
            {
                var decoder = Encoding.UTF8.GetDecoder();
                var buffer = new byte[4096];
                var chars = new char[4096 + 8];
                try
                {
                    int read;
                    while ((read = await stream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                    {
                        var n = decoder.GetChars(buffer, 0, read, chars, 0);
                        if (n > 0) channel.Writer.TryWrite((kind, new string(chars, 0, n)));
                    }
                }
                catch (Exception)
                {
                    // the pipe closed under a kill
                }
            }
            var readers = Task.WhenAll(ReadAsync(0, process.StandardOutput.BaseStream), ReadAsync(1, process.StandardError.BaseStream))
                .ContinueWith(_ => channel.Writer.TryComplete(), TaskScheduler.Default);

            async Task ConsumeAsync()
            {
                while (await channel.Reader.WaitToReadAsync().ConfigureAwait(false))
                {
                    // let what was written together arrive together, then order it
                    await Task.Delay(3).ConfigureAwait(false);
                    var batch = new List<(int Kind, string Chunk)>();
                    while (channel.Reader.TryRead(out var item)) batch.Add(item);
                    lock (gate)
                    {
                        if (settled) return;
                        foreach (var (kind, chunk) in batch.OrderBy(i => i.Kind)) Feed(kind, chunk);
                    }
                }
            }
            var consumer = ConsumeAsync();

            var finished = Task.WhenAll(process.WaitForExitAsync(), readers, consumer);
            var timeout = Task.Delay(options.Timeout);
            if (await Task.WhenAny(finished, timeout).ConfigureAwait(false) == timeout)
            {
                // the whole tree: a child of the CLI would keep the pipes open
                Kill(process);
                var timedOut = Result(null, true);
                channel.Writer.TryComplete();
                return timedOut;
            }
            await finished.ConfigureAwait(false);
            return Result(process.ExitCode, false);
        }
        finally
        {
            options.Registry?.Remove(process);
            process.Dispose();
        }
    }
}
