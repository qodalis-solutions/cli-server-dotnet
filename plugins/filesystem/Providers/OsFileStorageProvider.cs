using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>
/// File storage provider backed by the host operating system's filesystem.
/// All paths are validated against a configurable allowlist to prevent unauthorized access.
/// </summary>
public class OsFileStorageProvider : IFileStorageProvider
{
    /// <inheritdoc />
    public string Name => "os";

    private readonly OsProviderOptions _options;

    /// <summary>
    /// Initializes a new instance with the specified options.
    /// </summary>
    /// <param name="options">Options controlling allowed paths and provider behavior.</param>
    public OsFileStorageProvider(OsProviderOptions options)
    {
        _options = options;
    }

    /// <inheritdoc />
    public Task<List<FileEntry>> ListAsync(string path, CancellationToken ct = default)
    {
        string resolved;
        try
        {
            resolved = ValidatePath(path);
        }
        catch (FileStoragePermissionError) when (TowardRoots(path) is { Count: > 0 } toward)
        {
            // A folder above allowed roots (the Files page opens at "/"): only the folders leading toward them
            return Task.FromResult(toward);
        }
        if (!Directory.Exists(resolved))
            throw new FileStorageNotFoundError(path);

        var dirInfo = new DirectoryInfo(resolved);
        var entries = dirInfo.EnumerateFileSystemInfos()
            .Select(entry => new FileEntry
            {
                Name = entry.Name,
                Type = entry is DirectoryInfo ? "directory" : "file",
                Size = entry is FileInfo fi ? fi.Length : 0L,
                Modified = entry.LastWriteTimeUtc.ToString("o"),
                Permissions = GetPermissions(entry),
                Etag = entry is FileInfo etagged ? EtagOf(etagged) : null,
                Symlink = entry.LinkTarget != null ? true : null,
            })
            .ToList();

        return Task.FromResult(entries);
    }

    /// <inheritdoc />
    public async Task<string> ReadFileAsync(string path, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        if (!File.Exists(resolved))
        {
            if (Directory.Exists(resolved))
                throw new FileStorageIsADirectoryError(path);
            throw new FileStorageNotFoundError(path);
        }

        return await File.ReadAllTextAsync(resolved, ct);
    }

    /// <inheritdoc />
    public async Task WriteFileAsync(string path, string content, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        var dir = Path.GetDirectoryName(resolved);
        if (dir != null && !Directory.Exists(dir))
            throw new FileStorageNotFoundError(Path.GetDirectoryName(path) ?? path);

        if (Directory.Exists(resolved))
            throw new FileStorageIsADirectoryError(path);
        EnsureNotLink(resolved, path);

        await ReplaceAsync(path, resolved, output => output.WriteAsync(new System.Text.UTF8Encoding(false).GetBytes(content), ct).AsTask(), ct);
    }

    /// <inheritdoc />
    public async Task WriteFileAsync(string path, byte[] content, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        var dir = Path.GetDirectoryName(resolved);
        if (dir != null && !Directory.Exists(dir))
            throw new FileStorageNotFoundError(Path.GetDirectoryName(path) ?? path);

        if (Directory.Exists(resolved))
            throw new FileStorageIsADirectoryError(path);
        EnsureNotLink(resolved, path);

        await ReplaceAsync(path, resolved, output => output.WriteAsync(content, ct).AsTask(), ct);
    }

    /// <inheritdoc />
    public Task<FileStat> StatAsync(string path, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);

        if (File.Exists(resolved))
        {
            var fi = new FileInfo(resolved);
            return Task.FromResult(new FileStat
            {
                Name = fi.Name,
                Type = "file",
                Size = fi.Length,
                Created = fi.CreationTimeUtc.ToString("o"),
                Modified = fi.LastWriteTimeUtc.ToString("o"),
                Permissions = GetPermissions(fi),
                Etag = EtagOf(fi),
            });
        }

        if (Directory.Exists(resolved))
        {
            var di = new DirectoryInfo(resolved);
            return Task.FromResult(new FileStat
            {
                Name = di.Name,
                Type = "directory",
                Size = 0L,
                Created = di.CreationTimeUtc.ToString("o"),
                Modified = di.LastWriteTimeUtc.ToString("o"),
                Permissions = GetPermissions(di),
            });
        }

        throw new FileStorageNotFoundError(path);
    }

    /// <inheritdoc />
    public Task MkdirAsync(string path, bool recursive = false, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);

        if (Directory.Exists(resolved) || File.Exists(resolved))
            throw new FileStorageExistsError(path);

        if (recursive)
        {
            NameGuard(path, () => Directory.CreateDirectory(resolved));
        }
        else
        {
            var parent = Path.GetDirectoryName(resolved);
            if (parent != null && !Directory.Exists(parent))
                throw new FileStorageNotFoundError(path);
            NameGuard(path, () => Directory.CreateDirectory(resolved));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        EnsureNotAllowedRoot(path, resolved);

        if (File.Exists(resolved))
        {
            File.Delete(resolved);
            return Task.CompletedTask;
        }

        if (Directory.Exists(resolved))
        {
            Directory.Delete(resolved, recursive);
            return Task.CompletedTask;
        }

        throw new FileStorageNotFoundError(path);
    }

    /// <inheritdoc />
    public Task CopyAsync(string src, string dest, CancellationToken ct = default)
    {
        var resolvedSrc = ValidatePath(src);
        var resolvedDest = ValidatePath(dest);

        var parent = Path.GetDirectoryName(resolvedDest);
        if (parent != null && !Directory.Exists(parent))
            throw new FileStorageNotFoundError(Path.GetDirectoryName(dest) ?? dest);

        if (Directory.Exists(resolvedSrc))
        {
            NameGuard(dest, () => CopyDirectory(new DirectoryInfo(resolvedSrc), resolvedDest));
            return Task.CompletedTask;
        }

        if (!File.Exists(resolvedSrc))
            throw new FileStorageNotFoundError(src);

        NameGuard(dest, () => File.Copy(resolvedSrc, resolvedDest, overwrite: true));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task MoveAsync(string src, string dest, CancellationToken ct = default)
    {
        var resolvedSrc = ValidatePath(src);
        var resolvedDest = ValidatePath(dest);
        EnsureNotAllowedRoot(src, resolvedSrc);

        if (File.Exists(resolvedSrc))
        {
            NameGuard(dest, () => File.Move(resolvedSrc, resolvedDest, overwrite: true));
            return Task.CompletedTask;
        }

        if (Directory.Exists(resolvedSrc))
        {
            NameGuard(dest, () => Directory.Move(resolvedSrc, resolvedDest));
            return Task.CompletedTask;
        }

        throw new FileStorageNotFoundError(src);
    }

    /// <inheritdoc />
    public Task<bool> ExistsAsync(string path, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        return Task.FromResult(File.Exists(resolved) || Directory.Exists(resolved));
    }

    /// <inheritdoc />
    public Task<Stream> GetDownloadStreamAsync(string path, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        if (!File.Exists(resolved))
        {
            if (Directory.Exists(resolved))
                throw new FileStorageIsADirectoryError(path);
            throw new FileStorageNotFoundError(path);
        }

        Stream stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Task.FromResult(stream);
    }

    /// <inheritdoc />
    public async Task UploadFileAsync(string path, byte[] content, CancellationToken ct = default)
    {
        await WriteFileAsync(path, content, ct);
    }

    /// <summary>
    /// For a refused folder above one or more allowed roots, the next folder of the way down to each (<c>ls /</c> with
    /// <c>/srv/files</c> allowed: <c>srv</c>), as directories without size or date; empty for any other path (a folder
    /// above no root, a file).
    /// </summary>
    private static void CopyDirectory(DirectoryInfo source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            // a link inside a folder is not followed (it could lead outside the allowed folders)
            if (entry.LinkTarget != null) continue;
            var target = Path.Combine(dest, entry.Name);
            if (entry is DirectoryInfo directory) CopyDirectory(directory, target);
            else File.Copy(entry.FullName, target, overwrite: true);
        }
    }

    /// <summary>The etag of a file on disk: its size and its modification time to the finest the file system keeps (not only to the millisecond).</summary>
    private static string EtagOf(FileInfo file) =>
        FileStorageDefaults.DefaultEtag(file.Length, file.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <inheritdoc />
    public Task<List<FileRoot>> RootsAsync(CancellationToken ct = default) =>
        Task.FromResult(_options.AllowedPaths
            .Select(p =>
            {
                var trimmed = Path.TrimEndingDirectorySeparator(p);
                var name = Path.GetFileName(trimmed);
                return new FileRoot { Path = p, Name = string.IsNullOrEmpty(name) ? p : name, Writable = true };
            })
            .ToList());

    /// <inheritdoc />
    public Task<string> EtagAsync(string path, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        if (File.Exists(resolved)) return Task.FromResult(EtagOf(new FileInfo(resolved)));
        if (Directory.Exists(resolved)) throw new FileStorageIsADirectoryError(path);
        throw new FileStorageNotFoundError(path);
    }

    /// <inheritdoc />
    public Task<Stream> ReadRangeAsync(string path, long start, long end, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        if (!File.Exists(resolved))
        {
            if (Directory.Exists(resolved)) throw new FileStorageIsADirectoryError(path);
            throw new FileStorageNotFoundError(path);
        }
        var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Task.FromResult(FileStorageDefaults.Slice(stream, start, end - start + 1));
    }

    /// <inheritdoc />
    public async Task<byte[]> ReadBytesAsync(string path, long max, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        if (!File.Exists(resolved))
        {
            if (Directory.Exists(resolved)) throw new FileStorageIsADirectoryError(path);
            throw new FileStorageNotFoundError(path);
        }
        await using var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return await FileStorageDefaults.ReadUpToAsync(stream, max, ct);
    }

    /// <inheritdoc />
    public async Task WriteStreamAsync(string path, Stream content, long size, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        var dir = Path.GetDirectoryName(resolved);
        if (dir != null && !Directory.Exists(dir))
            throw new FileStorageNotFoundError(Path.GetDirectoryName(path) ?? path);
        if (Directory.Exists(resolved))
            throw new FileStorageIsADirectoryError(path);
        await ReplaceAsync(path, resolved, output => content.CopyToAsync(output, ct), ct);
    }

    /// <summary>
    /// Writes a new file beside <paramref name="resolved"/> (same device, so the rename is atomic) and renames it over the target: a reader never sees half a file, a failed or aborted write leaves nothing
    /// behind, and a link that appeared at the path since it was checked is replaced, never followed (the old file keeps its permissions on Unix).
    /// </summary>
    private static async Task ReplaceAsync(string path, string resolved, Func<FileStream, Task> write, CancellationToken ct)
    {
        // a short name beside the target: a target name of 255 bytes leaves no room for a suffix on it
        var temp = Path.Combine(Path.GetDirectoryName(resolved) ?? "", $".{Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}.qdtmp");
        try
        {
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await write(output);
            ct.ThrowIfCancellationRequested();
            if (!OperatingSystem.IsWindows() && File.Exists(resolved) && new FileInfo(resolved).LinkTarget == null)
            {
                try { File.SetUnixFileMode(temp, File.GetUnixFileMode(resolved)); }
                catch (IOException) { /* the new file keeps the default mode */ }
            }
            File.Move(temp, resolved, overwrite: true);
        }
        catch (Exception error) when (IsNameTooLong(error))
        {
            try { File.Delete(temp); } catch (IOException) { }
            throw new FileStorageNameTooLongError(path);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { }
            throw;
        }
    }

    /// <summary>
    /// True when the file system refused a name as too long: .NET raises <see cref="PathTooLongException"/> for ENAMETOOLONG, and an
    /// <see cref="IOException"/> with that errno (36 on Linux, 63 on macOS) or the text "File name too long" for the same refusal elsewhere.
    /// The API allows 255 code points, an OS file system 255 bytes (or its own limit).
    /// </summary>
    internal static bool IsNameTooLong(Exception error) =>
        error is PathTooLongException
        || (error is IOException io && (io.HResult is 36 or 63 || io.Message.Contains("File name too long", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Runs a call that creates a name; a refusal as too long becomes <see cref="FileStorageNameTooLongError"/> (the API answers 400, never 500).</summary>
    private static T NameGuard<T>(string path, Func<T> call)
    {
        try { return call(); }
        catch (Exception error) when (IsNameTooLong(error)) { throw new FileStorageNameTooLongError(path); }
    }

    private static void NameGuard(string path, Action call) => NameGuard<object?>(path, () => { call(); return null; });

    private List<FileEntry> TowardRoots(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || _options.AllowedPaths.Count == 0) return [];
        var folder = Path.GetFullPath(path);
        var names = new List<string>();
        foreach (var allowed in _options.AllowedPaths)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowed));
            if (AllowedPathMatcher.IsAllowed(root, _options.DeniedPaths) || !AllowedPathMatcher.IsAllowed(root, [folder])) continue;
            var relative = Path.GetRelativePath(folder, root);
            if (relative == "." || relative.StartsWith("..", StringComparison.Ordinal)) continue;
            var next = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)[0];
            if (!names.Contains(next, StringComparer.Ordinal)) names.Add(next);
        }
        if (names.Count > 0 && File.Exists(folder)) return [];
        return names.Select(name => new FileEntry { Name = name, Type = "directory", Size = 0, Modified = "" }).ToList();
    }

    private string ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new FileStoragePermissionError(path ?? "");

        if (_options.AllowedPaths.Count == 0)
            throw new FileStoragePermissionError("No allowed paths configured.");

        var fullPath = Path.GetFullPath(path);
        // The real path (links resolved) is what is operated on: reading, deleting or moving a working link acts on its target. A link that
        // points at nothing cannot be checked against the allowed paths and a write would follow it out of them: refused.
        var real = AllowedPathMatcher.ResolveReal(fullPath, out var dangling);
        if (real == null || dangling) throw new FileStoragePermissionError(path);
        if (AllowedPathMatcher.IsAllowed(real, _options.AllowedPaths) && !AllowedPathMatcher.IsAllowed(real, _options.DeniedPaths))
            return real;

        throw new FileStoragePermissionError(path);
    }

    /// <summary>Refuses to write onto a link (one that appeared since the path was validated): a write never follows a link.</summary>
    private static void EnsureNotLink(string resolved, string path)
    {
        if (new FileInfo(resolved).LinkTarget != null) throw new FileStoragePermissionError(path);
    }

    /// <inheritdoc />
    public Task<string> IdentityOfAsync(string path, CancellationToken ct = default)
    {
        var resolved = ValidatePath(path);
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux)) return Task.FromResult(resolved);
        // case-insensitive volumes: every existing segment in the case the volume keeps
        var root = Path.GetPathRoot(resolved) ?? "";
        var current = root;
        foreach (var part in resolved[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            var actual = Directory.Exists(current)
                ? Directory.EnumerateFileSystemEntries(current).Select(Path.GetFileName).FirstOrDefault(n => string.Equals(n, part, StringComparison.OrdinalIgnoreCase))
                : null;
            current = Path.Combine(current, actual ?? part);
        }
        return Task.FromResult(current);
    }

    /// <summary>
    /// Refuses to delete or move an allowed root itself (e.g. <c>rm /tmp</c> with <c>/tmp</c> allowed):
    /// its contents stay manageable, the root does not. Paths are compared after full normalization
    /// (<c>.</c>/<c>..</c>, trailing separators) and symlink resolution, so <c>/tmp/./</c>,
    /// <c>/tmp/x/..</c> or a link pointing at a root are refused too.
    /// </summary>
    private void EnsureNotAllowedRoot(string path, string resolved)
    {
        var target = RealPath(resolved);
        foreach (var allowedPath in _options.AllowedPaths)
        {
            if (string.Equals(target, RealPath(Path.GetFullPath(allowedPath)), StringComparison.OrdinalIgnoreCase))
                throw new FileStoragePermissionError(path);
        }
    }

    /// <summary>
    /// Equivalent of <c>realpath</c>: the full path with every existing symlink component resolved and
    /// trailing separators removed. Components that do not exist are kept as they are.
    /// </summary>
    private static string RealPath(string path, int depth = 0)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (depth > 32) return full; // symlink loop

        var root = Path.GetPathRoot(full) ?? string.Empty;
        var current = root;
        var parts = full[root.Length..].Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);

        for (var i = 0; i < parts.Length; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists || info.LinkTarget == null) continue;

            var target = info.ResolveLinkTarget(returnFinalTarget: true);
            if (target == null) continue;
            var rest = string.Join(Path.DirectorySeparatorChar, parts[(i + 1)..]);
            var resolved = rest.Length == 0 ? target.FullName : Path.Combine(target.FullName, rest);
            return RealPath(resolved, depth + 1);
        }
        return Path.TrimEndingDirectorySeparator(current.Length == 0 ? full : current);
    }

    private static string GetPermissions(FileSystemInfo entry)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                return entry.UnixFileMode.ToString();
            }
            catch
            {
                // Unix file mode not available on this platform; fall through to attributes.
            }
        }

        return entry.Attributes.ToString();
    }
}
