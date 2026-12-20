using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.FileSystemGlobbing.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>What the kind of a built-in source is (<c>configuration</c>, <c>files</c>, ...; a custom one is <c>custom</c>).</summary>
internal interface IReportsSourceKind
{
    string Kind { get; }
}

/// <summary>A built-in source that is told where it runs before its first load.</summary>
internal interface IReportsAttachedSource
{
    void Attach(ReportDefinitionLoadContext context);
}

/// <summary>A built-in source that needs the plugin's clock (a refresh timer a test can move).</summary>
internal interface IReportsTimedSource
{
    TimeProvider Time { set; }
}

internal static class ReportsSourceNames
{
    /// <summary>A file-name-safe form of a source id.</summary>
    public static string Safe(string id) => new(id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray());

    /// <summary><c>^[a-z0-9][a-z0-9._-]{0,63}$</c> out of any text (<c>Qodalis.Cli.Tests</c> is <c>qodalis.cli.tests</c>).</summary>
    public static string Sanitize(string text)
    {
        var id = System.Text.RegularExpressions.Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9._-]+", "-").TrimStart('-', '.', '_');
        if (id.Length > 64) id = id[..64];
        return ReportsModel.IdPattern().IsMatch(id) ? id : "source";
    }
}

/// <summary>Definition files by path or glob (<c>*</c>, <c>**</c>); also the <c>directory</c> source (every <c>*.json</c> of a folder). Watched, so an edit reloads.</summary>
internal sealed class FilesDefinitionSource : IReportDefinitionSource, IReportsSourceKind, IReportsAttachedSource, IDisposable
{
    private readonly string[] _patterns;
    private readonly string? _baseDir;
    private readonly Dictionary<string, PhysicalFileProvider> _providers = [];
    private string _root = "";
    private ILogger? _logger;
    private bool _warnedMissing;

    public FilesDefinitionSource(string id, IEnumerable<string> patterns, string? baseDir, ReportDefinitionMode mode, string? title = null)
    {
        Id = id;
        _patterns = [.. patterns.Select(p => p.Trim()).Where(p => p.Length > 0)];
        _baseDir = baseDir;
        Mode = mode;
        Title = title ?? "files";
    }

    public string Id { get; }
    public string? Title { get; }
    public ReportDefinitionMode Mode { get; }
    public string Kind => "files";

    public void Attach(ReportDefinitionLoadContext context)
    {
        _logger = context.Logger;
        _root = Path.GetFullPath(_baseDir ?? context.ContentRoot);
    }

    private sealed record Resolved(string Pattern, string Root, string? Glob, string? Literal);

    private IEnumerable<Resolved> Resolve()
    {
        foreach (var raw in _patterns)
        {
            var pattern = raw.Replace('\\', '/');
            var full = Path.IsPathRooted(pattern) ? pattern : Path.Combine(_root, pattern).Replace('\\', '/');
            var parts = full.Split('/');
            var wild = Array.FindIndex(parts, p => p.IndexOfAny(['*', '?', '[', '{']) >= 0);
            if (wild < 0) yield return new Resolved(raw, Path.GetDirectoryName(full) ?? _root, null, full);
            else yield return new Resolved(raw, string.Join('/', parts.Take(wild)) is { Length: > 0 } r ? r : "/", string.Join('/', parts.Skip(wild)), null);
        }
    }

    /// <summary>The file paths now, in order (relative to the base folder in the messages).</summary>
    private List<(string Full, string Detail, string Pattern)> Files()
    {
        var files = new List<(string, string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in Resolve())
        {
            if (r.Literal != null)
            {
                if (Directory.Exists(r.Literal)) throw new ReportDefinitionSourceException(r.Pattern, "", "is a directory (use a directory source, or a pattern like dir/*.json)");
                if (!File.Exists(r.Literal)) throw new ReportDefinitionSourceException(r.Pattern, "", "file not found");
                if (IsJson(r.Literal) && seen.Add(r.Literal)) files.Add((r.Literal, DetailOf(r.Literal), r.Pattern));
                continue;
            }
            if (!Directory.Exists(r.Root))
            {
                if (!_warnedMissing) _logger?.LogWarning("reports: the folder {Folder} of the definition pattern {Pattern} does not exist", r.Root, r.Pattern);
                _warnedMissing = true;
                continue;
            }
            var matcher = new Matcher(StringComparison.OrdinalIgnoreCase);
            matcher.AddInclude(r.Glob!);
            foreach (var match in matcher.Execute(new DirectoryInfoWrapper(new DirectoryInfo(r.Root))).Files.Select(f => f.Path).OrderBy(p => p, StringComparer.Ordinal))
            {
                var full = Path.GetFullPath(Path.Combine(r.Root, match));
                if (IsJson(full) && seen.Add(full)) files.Add((full, DetailOf(full), r.Pattern));
            }
        }
        return files;
    }

    private static bool IsJson(string path) => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);

    private string DetailOf(string full)
    {
        var relative = Path.GetRelativePath(_root, full);
        return (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? full : relative).Replace('\\', '/');
    }

    public Task<IReadOnlyList<ReportDefinition>> LoadAsync(ReportDefinitionLoadContext context, CancellationToken cancellationToken)
    {
        Attach(context);
        return ReadFilesAsync(Files().Select(f => (f.Full, f.Detail)), cancellationToken);
    }

    /// <summary>Reads definition files (UTF-8 JSON) in order; an id may be in one file only.</summary>
    internal static async Task<IReadOnlyList<ReportDefinition>> ReadFilesAsync(IEnumerable<(string Full, string Detail)> files, CancellationToken cancellationToken)
    {
        var defs = new List<ReportDefinition>();
        var origin = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (full, detail) in files)
        {
            string text;
            try
            {
                text = new UTF8Encoding(false, true).GetString(await File.ReadAllBytesAsync(full, cancellationToken));
            }
            catch (DecoderFallbackException)
            {
                throw new ReportDefinitionSourceException(detail, "", "is not UTF-8 text");
            }
            catch (IOException e)
            {
                throw new ReportDefinitionSourceException(detail, "", $"cannot be read: {e.Message}");
            }
            foreach (var def in ReportsDefinitionContent.Parse(text, detail))
            {
                if (origin.TryGetValue(def.Id, out var first)) throw new ReportDefinitionSourceException(detail, "id", $"duplicate id \"{def.Id}\" (also in {first})");
                origin[def.Id] = detail;
                defs.Add(def);
            }
        }
        return defs;
    }

    public IChangeToken? Watch()
    {
        var tokens = new List<IChangeToken>();
        foreach (var r in Resolve())
        {
            var root = r.Root;
            if (!Directory.Exists(root)) continue;
            if (!_providers.TryGetValue(root, out var provider))
            {
                try
                {
                    provider = _providers[root] = new PhysicalFileProvider(root, Microsoft.Extensions.FileProviders.Physical.ExclusionFilters.None);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    continue;
                }
            }
            tokens.Add(provider.Watch(r.Literal != null ? Path.GetFileName(r.Literal) : r.Glob!));
        }
        return tokens.Count == 0 ? null : new CompositeChangeToken(tokens);
    }

    public void Dispose()
    {
        foreach (var p in _providers.Values) p.Dispose();
        _providers.Clear();
    }
}

/// <summary>Every <c>*.json</c> of a folder (a drop-in folder), also its sub-folders on request. The folder must exist; the files are named relative to it. Watched.</summary>
internal sealed class DirectoryDefinitionSource : IReportDefinitionSource, IReportsSourceKind, IReportsAttachedSource, IDisposable
{
    private readonly string _directory;
    private readonly bool _recursive;
    private readonly string? _baseDir;
    private string _root = "";
    private PhysicalFileProvider? _provider;

    public DirectoryDefinitionSource(string id, string directory, bool recursive, string? baseDir, ReportDefinitionMode mode, string? title = null)
    {
        Id = id;
        _directory = directory;
        _recursive = recursive;
        _baseDir = baseDir;
        Mode = mode;
        Title = title ?? "directory";
    }

    public string Id { get; }
    public string? Title { get; }
    public ReportDefinitionMode Mode { get; }
    public string Kind => "directory";

    public void Attach(ReportDefinitionLoadContext context) => _root = Path.GetFullPath(Path.Combine(_baseDir ?? context.ContentRoot, _directory));

    public Task<IReadOnlyList<ReportDefinition>> LoadAsync(ReportDefinitionLoadContext context, CancellationToken cancellationToken)
    {
        Attach(context);
        if (!Directory.Exists(_root)) throw new ReportDefinitionSourceException(_directory, "", "directory not found");
        var files = Directory.EnumerateFiles(_root, "*.json", _recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Select(f => Path.GetRelativePath(_root, f).Replace('\\', '/')).Order(StringComparer.Ordinal)
            .Select(rel => (Full: Path.Combine(_root, rel), Detail: rel));
        return FilesDefinitionSource.ReadFilesAsync(files, cancellationToken);
    }

    public IChangeToken? Watch()
    {
        if (!Directory.Exists(_root)) return null;
        try
        {
            _provider ??= new PhysicalFileProvider(_root, Microsoft.Extensions.FileProviders.Physical.ExclusionFilters.None);
            return _provider.Watch(_recursive ? "**/*.json" : "*.json");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose() => _provider?.Dispose();
}

/// <summary>Definitions shipped inside an assembly: its manifest resources ending <c>.report.json</c> (optionally those starting with a prefix).</summary>
internal sealed class EmbeddedDefinitionSource(string id, Assembly assembly, string? prefix, ReportDefinitionMode mode) : IReportDefinitionSource, IReportsSourceKind
{
    public string Id => id;
    public string? Title => assembly.GetName().Name;
    public ReportDefinitionMode Mode => mode;
    public string Kind => "embedded";

    public async Task<IReadOnlyList<ReportDefinition>> LoadAsync(ReportDefinitionLoadContext context, CancellationToken cancellationToken)
    {
        var defs = new List<ReportDefinition>();
        var origin = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".report.json", StringComparison.OrdinalIgnoreCase) && (string.IsNullOrEmpty(prefix) || n.StartsWith(prefix, StringComparison.Ordinal))).Order(StringComparer.Ordinal))
        {
            await using var stream = assembly.GetManifestResourceStream(name)!;
            string text;
            try
            {
                using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
                text = await reader.ReadToEndAsync(cancellationToken);
            }
            catch (DecoderFallbackException)
            {
                throw new ReportDefinitionSourceException(name, "", "is not UTF-8 text");
            }
            foreach (var def in ReportsDefinitionContent.Parse(text, name))
            {
                if (origin.TryGetValue(def.Id, out var first)) throw new ReportDefinitionSourceException(name, "id", $"duplicate id \"{def.Id}\" (also in {first})");
                origin[def.Id] = name;
                defs.Add(def);
            }
        }
        return defs;
    }
}

/// <summary>
/// Definitions from an https URL (the address checks of <c>reports import --url</c>), refreshed every <c>refreshMinutes</c> (default 15, at least 1).
/// The last good copy is kept in the plugin's state folder and used when the URL cannot be reached at start.
/// </summary>
internal sealed class UrlDefinitionSource : IReportDefinitionSource, IReportsSourceKind, IReportsAttachedSource, IReportsTimedSource
{
    private readonly string _url;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly string _label;
    private string? _stateDir;
    private string? _memoryCopy;
    private ILogger? _logger;

    public UrlDefinitionSource(string id, string url, TimeSpan refresh, IReadOnlyDictionary<string, string>? headers, ReportDefinitionMode mode)
    {
        Id = id;
        _url = url;
        Refresh = refresh < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : refresh;
        _headers = headers ?? new Dictionary<string, string>();
        Mode = mode;
        Detail = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Path) : url;
        _label = "the url";
    }

    /// <summary>Tests shorten the minimum.</summary>
    internal UrlDefinitionSource WithRefresh(TimeSpan refresh)
    {
        Refresh = refresh;
        return this;
    }

    public string Id { get; }
    public string? Title => Uri.TryCreate(_url, UriKind.Absolute, out var u) ? u.Host : _url;
    public ReportDefinitionMode Mode { get; }
    public string Kind => "url";
    public TimeSpan Refresh { get; private set; }

    /// <summary>The URL without its query (never shows a token that is in it).</summary>
    public string Detail { get; }

    public TimeProvider Time { private get; set; } = TimeProvider.System;

    public void Attach(ReportDefinitionLoadContext context)
    {
        _stateDir = context.StateDir;
        _logger = context.Logger;
    }

    private string? CachePath => _stateDir == null ? null : Path.Combine(_stateDir, "definition-sources", $"url-{ReportsSourceNames.Safe(Id)}-{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_url)))[..8].ToLowerInvariant()}.json");

    public async Task<IReadOnlyList<ReportDefinition>> LoadAsync(ReportDefinitionLoadContext context, CancellationToken cancellationToken)
    {
        Attach(context);
        string text;
        try
        {
            text = await ReportsUrlFetcher.FetchAsync(_url, context.Services, _headers, _label, cancellationToken);
        }
        catch (ReportException e)
        {
            // keeps the answer to use while the URL is down: only at start (nothing loaded yet) the last good copy is used
            if (!_loadedOnce && ReadCopy() is { } copy)
            {
                _logger?.LogWarning("reports: {Url} is not reachable ({Message}); using its last good copy", Detail, e.Message);
                text = copy;
            }
            else throw new ReportDefinitionSourceException(Detail, "", e.Message);
        }
        var defs = ReportsDefinitionContent.Parse(text, Detail);
        WriteCopy(text);
        _loadedOnce = true;
        return defs;
    }

    private bool _loadedOnce;

    private string? ReadCopy()
    {
        try
        {
            return CachePath is { } p && File.Exists(p) ? File.ReadAllText(p) : _memoryCopy;
        }
        catch (IOException)
        {
            return _memoryCopy;
        }
    }

    private void WriteCopy(string text)
    {
        _memoryCopy = text;
        if (CachePath is not { } path) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger?.LogWarning("reports: the copy of {Url} was not kept: {Message}", Detail, e.Message);
        }
    }

    /// <summary>Fires once after the refresh time (a new token each call).</summary>
    public IChangeToken Watch() => new CancellationChangeToken(new CancellationTokenSource(Refresh, Time).Token);
}
