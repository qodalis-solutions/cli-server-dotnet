using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>
/// Reading of a stack's compose file (contract section 4). The label that names the file is written by whoever created the
/// container, so it is never trusted: the file is read only when its path is absolute, ends in <c>.yml</c> or <c>.yaml</c>,
/// its real path (symlinks resolved) lies under the real path of one of the <c>composeRoots</c>, and it is a regular file
/// of at most the given size (checked on the open file, which is read for at most that many bytes). Anything else is null,
/// without an error.
/// </summary>
public static partial class DockerCompose
{
    [GeneratedRegex(@"\.ya?ml\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex YamlName();

    /// <summary>The text of the compose file, or null when it may not be shown.</summary>
    public static string? Read(string path, IReadOnlyList<string> roots, int maxBytes)
    {
        if (!Path.IsPathRooted(path) || !YamlName().IsMatch(path)) return null;
        try
        {
            var real = RealPath(path);
            if (real == null || !YamlName().IsMatch(real)) return null;
            var inside = roots
                .Where(r => !string.IsNullOrEmpty(r) && Path.IsPathRooted(r))
                .Select(RealPath)
                .Any(r => r != null && (real == r || real.StartsWith(r.EndsWith('/') ? r : r + "/", StringComparison.Ordinal)));
            if (!inside) return null;
            if ((File.GetAttributes(real) & (FileAttributes.Directory | FileAttributes.Device)) != 0) return null;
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
}
