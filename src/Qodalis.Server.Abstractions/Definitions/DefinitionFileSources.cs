using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Definitions;

/// <summary>A text file read by a file source: its text (BOM removed), its path relative to the base directory and the SHA-256 of its bytes.</summary>
public sealed record FileItem(string Text, string Detail, string Hash)
{
    /// <summary>Use as <c>ItemFingerprint</c>: an unchanged file is not parsed again.</summary>
    public static string? Fingerprint(FileItem item) => $"{item.Detail}\0{item.Hash}";

    internal static FileItem From(string detail, byte[] bytes)
    {
        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new DefinitionSourceException(detail, "", "is not UTF-8 text");
        }
        return new FileItem(text.Length > 0 && text[0] == '﻿' ? text[1..] : text, detail, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }
}

public class FileSourceOptions
{
    public string? Id { get; init; }
    public string? Title { get; init; }
    public DefinitionMode Mode { get; init; } = DefinitionMode.Code;
    public bool FailOnError { get; init; } = true;

    /// <summary>File name endings read (case-insensitive), e.g. <c>.flow.yaml</c>, <c>.flow.json</c>.</summary>
    public required IReadOnlyList<string> Extensions { get; init; }

    /// <summary>Relative patterns resolve from here (default: the current directory).</summary>
    public string? BaseDir { get; init; }
}

public sealed class DirectorySourceOptions : FileSourceOptions
{
    /// <summary>Also read the sub-directories (default false).</summary>
    public bool Recursive { get; init; }
}

/// <summary>Shared pieces of the file sources: reading, globbing, watching.</summary>
internal static class DefinitionFiles
{
    private static readonly char[] GlobChars = ['*', '?'];

    public static string Posix(string path) => path.Replace('\\', '/');

    public static bool HasGlob(string text) => text.IndexOfAny(GlobChars) >= 0;

    public static bool HasExtension(string file, IReadOnlyList<string> extensions) => extensions.Any(x => file.EndsWith(x, StringComparison.OrdinalIgnoreCase));

    /// <summary>A path pattern (<c>*</c>, <c>**</c>, <c>?</c>) as a regular expression over <c>/</c>-separated paths.</summary>
    public static Regex GlobRegex(string pattern)
    {
        var re = new StringBuilder();
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    if (i + 2 < pattern.Length && pattern[i + 2] == '/')
                    {
                        re.Append("(?:.*/)?");
                        i += 2;
                    }
                    else
                    {
                        re.Append(".*");
                        i += 1;
                    }
                }
                else re.Append("[^/]*");
            }
            else if (c == '?') re.Append("[^/]");
            else re.Append(Regex.Escape(c.ToString()));
        }
        return new Regex($"^{re}$", RegexOptions.CultureInvariant);
    }

    public static string StaticRoot(string absolute)
    {
        var segments = Posix(absolute).Split('/');
        var at = Array.FindIndex(segments, HasGlob);
        return at < 0 ? Posix(Path.GetDirectoryName(absolute) ?? "/") : string.Join('/', segments.Take(at)) is { Length: > 0 } r ? r : "/";
    }

    public static string Absolute(string pattern, string baseDir) => Posix(Path.IsPathRooted(pattern) ? Path.GetFullPath(pattern) : Path.GetFullPath(Path.Combine(baseDir, pattern)));

    public static void Walk(string dir, int maxDepth, List<string> output, int depth = 0, CancellationToken ct = default)
    {
        IEnumerable<FileSystemInfo> entries;
        try
        {
            entries = new DirectoryInfo(dir).EnumerateFileSystemInfos().ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            if (e is DirectoryInfo d)
            {
                if (depth < maxDepth && !d.Attributes.HasFlag(FileAttributes.ReparsePoint)) Walk(d.FullName, maxDepth, output, depth + 1, ct);
            }
            else output.Add(e.FullName);
        }
    }

    /// <summary>The files a pattern names with one of the extensions, absolute and sorted. A path without wildcards must exist; a pattern that matches nothing is fine.</summary>
    public static List<string> ExpandPattern(string pattern, string baseDir, IReadOnlyList<string> extensions, CancellationToken ct)
    {
        var absolute = Absolute(pattern, baseDir);
        if (!HasGlob(pattern))
        {
            if (Directory.Exists(absolute)) throw new DefinitionSourceException(pattern, "", "is a directory (use a directory source, or a pattern like dir/*)");
            if (!File.Exists(absolute)) throw new DefinitionSourceException(pattern, "", "file not found");
            return HasExtension(absolute, extensions) ? [absolute] : [];
        }
        var root = StaticRoot(absolute);
        var rest = absolute[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries);
        var files = new List<string>();
        Walk(root, absolute.Contains("**", StringComparison.Ordinal) ? int.MaxValue : rest.Length - 1, files, 0, ct);
        var re = GlobRegex(absolute);
        return [.. files.Select(Posix).Where(f => re.IsMatch(f) && HasExtension(f, extensions)).Order(StringComparer.Ordinal)];
    }

    public static async Task<IReadOnlyList<FileItem>> ReadFilesAsync(IEnumerable<string> files, string baseDir, CancellationToken ct)
    {
        var output = new List<FileItem>();
        foreach (var file in files)
        {
            var rel = Posix(Path.GetRelativePath(baseDir, file));
            var detail = rel.StartsWith("../", StringComparison.Ordinal) || rel == ".." || Path.IsPathRooted(rel) ? file : rel;
            byte[] bytes;
            try
            {
                bytes = await File.ReadAllBytesAsync(file, ct);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new DefinitionSourceException(detail, "", $"cannot be read: {e.Message}");
            }
            output.Add(FileItem.From(detail, bytes));
        }
        return output;
    }

    /// <summary>Watches directories (recursively where asked); every event calls <paramref name="onChange"/>. A directory that does not exist cannot be watched.</summary>
    public static IDisposable? Watch(IEnumerable<(string Dir, bool Recursive)> roots, Action onChange)
    {
        var watchers = new List<FileSystemWatcher>();
        foreach (var (dir, recursive) in roots)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                var w = new FileSystemWatcher(dir)
                {
                    IncludeSubdirectories = recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                };
                w.Created += (_, _) => onChange();
                w.Changed += (_, _) => onChange();
                w.Deleted += (_, _) => onChange();
                w.Renamed += (_, _) => onChange();
                w.Error += (_, _) => onChange();
                w.EnableRaisingEvents = true;
                watchers.Add(w);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
            {
                // not watchable: loads on demand still work
            }
        }
        return watchers.Count == 0 ? null : new Watchers(watchers);
    }

    private sealed class Watchers(List<FileSystemWatcher> list) : IDisposable
    {
        public void Dispose()
        {
            foreach (var w in list) w.Dispose();
            list.Clear();
        }
    }
}

/// <summary>Text files by path or glob (<c>*</c>, <c>**</c>, <c>?</c>) relative to <c>BaseDir</c>. Watched for changes.</summary>
public sealed class FilesDefinitionTextSource : IDefinitionSource<FileItem>
{
    private readonly string[] _patterns;
    private readonly string _baseDir;
    private readonly FileSourceOptions _options;

    public FilesDefinitionTextSource(IEnumerable<string> patterns, FileSourceOptions options)
    {
        _options = options;
        _baseDir = Path.GetFullPath(options.BaseDir ?? Directory.GetCurrentDirectory());
        _patterns = [.. patterns.Select(p => p.Trim()).Where(p => p.Length > 0)];
    }

    public string Id => _options.Id ?? "files";
    public string? Title => _options.Title ?? "files";
    public DefinitionMode Mode => _options.Mode;
    public string Kind => "files";
    public bool FailOnError => _options.FailOnError;

    public Task<IReadOnlyList<FileItem>> LoadAsync(DefinitionLoadContext context, CancellationToken cancellationToken)
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var pattern in _patterns)
            foreach (var f in DefinitionFiles.ExpandPattern(pattern, _baseDir, _options.Extensions, cancellationToken)) files.Add(f);
        return DefinitionFiles.ReadFilesAsync(files, _baseDir, cancellationToken);
    }

    public IDisposable? Watch(Action onChange)
    {
        var roots = new Dictionary<string, bool>();
        foreach (var pattern in _patterns)
        {
            var absolute = DefinitionFiles.Absolute(pattern, _baseDir);
            var glob = DefinitionFiles.HasGlob(pattern);
            var root = glob ? DefinitionFiles.StaticRoot(absolute) : DefinitionFiles.Posix(Path.GetDirectoryName(absolute) ?? "/");
            var deeper = glob && absolute[root.Length..].Split('/', StringSplitOptions.RemoveEmptyEntries).Length > 1;
            roots[root] = roots.GetValueOrDefault(root) || deeper;
        }
        return DefinitionFiles.Watch(roots.Select(r => (r.Key, r.Value)), onChange);
    }
}

/// <summary>Every file of a directory with one of the extensions (and its sub-directories with <c>Recursive</c>); <c>Detail</c> is relative to the directory. Watched.</summary>
public sealed class DirectoryDefinitionTextSource : IDefinitionSource<FileItem>
{
    private readonly string _dir;
    private readonly string _root;
    private readonly DirectorySourceOptions _options;

    public DirectoryDefinitionTextSource(string directory, DirectorySourceOptions options)
    {
        _options = options;
        _dir = directory;
        _root = Path.GetFullPath(Path.Combine(options.BaseDir ?? Directory.GetCurrentDirectory(), directory));
    }

    public string Id => _options.Id ?? "directory";
    public string? Title => _options.Title ?? "directory";
    public DefinitionMode Mode => _options.Mode;
    public string Kind => "directory";
    public bool FailOnError => _options.FailOnError;

    public Task<IReadOnlyList<FileItem>> LoadAsync(DefinitionLoadContext context, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(_root)) throw new DefinitionSourceException(_dir, "", "directory not found");
        var files = new List<string>();
        DefinitionFiles.Walk(_root, _options.Recursive ? int.MaxValue : 0, files, 0, cancellationToken);
        return DefinitionFiles.ReadFilesAsync(files.Select(DefinitionFiles.Posix).Where(f => DefinitionFiles.HasExtension(f, _options.Extensions)).Order(StringComparer.Ordinal), _root, cancellationToken);
    }

    public IDisposable? Watch(Action onChange) => DefinitionFiles.Watch([(_root, _options.Recursive)], onChange);
}

/// <summary>
/// The <c>folder</c> of a package directory (its <c>folder</c> sub-folder when there is one, else the directory itself), read recursively. Never watched.
/// The default id is <c>embedded.&lt;name&gt;</c>.
/// </summary>
public sealed class FolderDefinitionTextSource : IDefinitionSource<FileItem>
{
    private readonly string _directory;
    private readonly string _folder;
    private readonly FileSourceOptions _options;
    private readonly string _label;

    public FolderDefinitionTextSource(string directory, string folder, FileSourceOptions options)
    {
        _directory = Path.GetFullPath(directory);
        _folder = folder;
        _options = options;
        _label = Path.GetFileName(_directory.TrimEnd('/', '\\'));
    }

    public string Id => _options.Id ?? $"embedded.{DefinitionSourceIds.Sanitize(_label)}";
    public string? Title => _options.Title ?? _label;
    public DefinitionMode Mode => _options.Mode;
    public string Kind => "embedded";
    public bool FailOnError => _options.FailOnError;

    public Task<IReadOnlyList<FileItem>> LoadAsync(DefinitionLoadContext context, CancellationToken cancellationToken)
    {
        var dir = _directory;
        if (Directory.Exists(Path.Combine(dir, _folder))) dir = Path.Combine(dir, _folder);
        if (!Directory.Exists(dir)) throw new DefinitionSourceException(_directory, "", $"the folder \"{_folder}\" does not exist");
        var files = new List<string>();
        DefinitionFiles.Walk(dir, int.MaxValue, files, 0, cancellationToken);
        return DefinitionFiles.ReadFilesAsync(files.Select(DefinitionFiles.Posix).Where(f => DefinitionFiles.HasExtension(f, _options.Extensions)).Order(StringComparer.Ordinal), dir, cancellationToken);
    }
}

/// <summary>Definitions shipped inside an assembly: its manifest resources with one of the extensions (optionally those starting with a prefix); <c>Detail</c> is the resource name. Never watched.</summary>
public sealed class EmbeddedDefinitionTextSource : IDefinitionSource<FileItem>
{
    private readonly Assembly _assembly;
    private readonly string? _prefix;
    private readonly FileSourceOptions _options;

    public EmbeddedDefinitionTextSource(Assembly assembly, string? prefix, FileSourceOptions options)
    {
        _assembly = assembly;
        _prefix = prefix;
        _options = options;
    }

    public string Id => _options.Id ?? $"embedded.{DefinitionSourceIds.Sanitize(_assembly.GetName().Name ?? "assembly")}";
    public string? Title => _options.Title ?? _assembly.GetName().Name;
    public DefinitionMode Mode => _options.Mode;
    public string Kind => "embedded";
    public bool FailOnError => _options.FailOnError;

    public async Task<IReadOnlyList<FileItem>> LoadAsync(DefinitionLoadContext context, CancellationToken cancellationToken)
    {
        var items = new List<FileItem>();
        var names = _assembly.GetManifestResourceNames()
            .Where(n => DefinitionFiles.HasExtension(n, _options.Extensions) && (string.IsNullOrEmpty(_prefix) || n.StartsWith(_prefix, StringComparison.Ordinal)))
            .Order(StringComparer.Ordinal);
        foreach (var name in names)
        {
            await using var stream = _assembly.GetManifestResourceStream(name)!;
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            items.Add(FileItem.From(name, buffer.ToArray()));
        }
        return items;
    }
}
