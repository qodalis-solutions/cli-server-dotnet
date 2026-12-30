using System.Text;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Qodalis.Server.Plugin.FileSystem;

namespace Qodalis.Server.FileSystem;

/// <summary>The values of <c>GET /ls</c>'s <c>sort</c>, <c>dir</c> and <c>kind</c>.</summary>
public static class FsListValues
{
    /// <summary>The <c>sort</c> values.</summary>
    public static readonly string[] Sorts = ["name", "size", "modified", "type"];
    /// <summary>The <c>dir</c> values.</summary>
    public static readonly string[] Dirs = ["asc", "desc"];
    /// <summary>The <c>kind</c> values.</summary>
    public static readonly string[] Kinds = ["all", "file", "directory", "image", "video", "audio", "font", "document"];
}

/// <summary>The filters and order of <c>GET /ls</c>; every value is optional.</summary>
public sealed class FsListQuery
{
    /// <summary>Part of the name (case-insensitive).</summary>
    public string? Q { get; set; }
    /// <summary><c>name</c>, <c>size</c>, <c>modified</c> or <c>type</c>.</summary>
    public string? Sort { get; set; }
    /// <summary><c>asc</c> or <c>desc</c>.</summary>
    public string? Dir { get; set; }
    /// <summary>One of <see cref="FsListValues.Kinds"/>.</summary>
    public string? Kind { get; set; }
    /// <summary>Include names starting with <c>.</c>.</summary>
    public bool? Hidden { get; set; }

    /// <summary>True when a sort, direction, kind or hidden choice was given.</summary>
    public bool Explicit => Sort != null || Dir != null || Kind != null || Hidden != null;
}

/// <summary>What a conflict does in an upload.</summary>
public enum FsConflictPolicy
{
    /// <summary>The file is an <c>exists</c> error.</summary>
    Fail,
    /// <summary>The file is overwritten.</summary>
    Replace,
    /// <summary>The file gets the first free numbered name.</summary>
    Rename,
}

/// <summary>The precondition of a write (values without quotes).</summary>
public sealed class FsWritePrecondition
{
    /// <summary>The etag the file must have (<c>*</c>: it must exist).</summary>
    public string? IfMatch { get; set; }
    /// <summary><c>*</c>: only when the file does not exist.</summary>
    public string? IfNoneMatch { get; set; }
    /// <summary>No precondition at all (the MCP tools and flows; the HTTP route answers 428 instead).</summary>
    public bool Unconditional { get; set; }
}

/// <summary>The usages of one file, in an <c>in_use</c> answer and in <c>POST /usage</c>.</summary>
public sealed class FsUsagePath
{
    /// <summary>The used file (or a folder asked for).</summary>
    public string Path { get; set; } = "";
    /// <summary>Where it is used.</summary>
    public List<FileUsage> Usages { get; set; } = [];
}

/// <summary>One item of a batch (<c>move</c>, <c>copy</c>, <c>rm</c>, <c>upload</c>): <see cref="From"/> is what the caller named, <see cref="Path"/> the result path.</summary>
public sealed class FsBatchItem
{
    /// <summary>What the caller named.</summary>
    public string From { get; set; } = "";
    /// <summary>The result path (a failed item has none).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Path { get; set; }
    /// <summary>Bytes (uploads).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public long? Size { get; set; }
    /// <summary>The etag of the stored file (uploads).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Etag { get; set; }
    /// <summary>True for a deleted item.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Deleted { get; set; }
    /// <summary>The error message of a failed item.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Error { get; set; }
    /// <summary>The error code of a failed item.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Code { get; set; }
    /// <summary><c>usage_unknown</c> when a usage provider failed: the operation itself went through.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Warning { get; set; }
    /// <summary><c>in_use</c>: where the file is used.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<FsUsagePath>? Usages { get; set; }
}

/// <summary>The answer of a batch: 200 when at least one item worked, else the status of the first error.</summary>
public sealed class FsBatchOutcome
{
    /// <summary>The HTTP status.</summary>
    public int Status { get; set; } = 200;
    /// <summary>One result per input, in the input order.</summary>
    public List<FsBatchItem> Results { get; set; } = [];
    /// <summary>The items that worked, as paths (<paramref name="field"/> path) or the names sent (from).</summary>
    public List<string> Worked(bool byFrom = false) => [.. Results.Where(r => r.Error == null).Select(r => byFrom ? r.From : r.Path ?? r.From)];
}

/// <summary>A file of an upload, spooled by the caller.</summary>
public sealed class FsUploadFile
{
    /// <summary>The file name of the part.</summary>
    public string Name { get; set; } = "";
    /// <summary>The path of the file below the folder, including its name (folder uploads).</summary>
    public string? RelativePath { get; set; }
    /// <summary>Bytes of the file.</summary>
    public long Size { get; set; }
    /// <summary>A new stream of the bytes (each call reads the file from the start).</summary>
    public Func<Stream> Open { get; set; } = () => Stream.Null;
}

/// <summary>An entry of a zip plan.</summary>
public sealed class FsZipEntry
{
    /// <summary>The name in the zip (<c>/</c>-separated; a trailing <c>/</c> is a folder).</summary>
    public string Name { get; set; } = "";
    /// <summary>The modification time.</summary>
    public DateTime Modified { get; set; }
    /// <summary>The size the plan counted.</summary>
    public long Size { get; set; }
    /// <summary>Opens the bytes of a file (null for a folder).</summary>
    public Func<CancellationToken, Task<Stream>>? Open { get; set; }
}

/// <summary>What <see cref="FileService.PlanZipAsync"/> found.</summary>
public sealed class FsZipPlan
{
    /// <summary>The file name of the archive.</summary>
    public string Name { get; set; } = "files.zip";
    /// <summary>The entries.</summary>
    public List<FsZipEntry> Entries { get; set; } = [];
    /// <summary>The summed size of the files.</summary>
    public long TotalBytes { get; set; }
}

/// <summary>The result of a search page's source.</summary>
public sealed class FsSearchOutcome
{
    /// <summary>The hits (files and folders), sorted by the lower-cased full path.</summary>
    public List<Dictionary<string, object?>> Items { get; set; } = [];
    /// <summary>True when the walk stopped at a limit.</summary>
    public bool Truncated { get; set; }
}

/// <summary>
/// The logic of the filesystem API, shared by the HTTP routes, the MCP <c>fs_*</c> tools and the server commands (the plugin service <c>filesystem.files</c>):
/// path rules, conditional writes, batches, search, zip plans and the file usage registry. The limits are read from the options on every call (the
/// <c>filesystem</c> config provider changes them live).
/// </summary>
public sealed class FileService
{
    /// <summary>The name of the plugin service that shares this service.</summary>
    public const string ServiceName = "filesystem.files";

    /// <summary>The most paths one <c>move</c>, <c>copy</c> or <c>rm</c> call takes.</summary>
    public const int MaxBatchItems = 1000;

    /// <summary>The most hits a search keeps before paging.</summary>
    public const int MaxSearchHits = 10_000;

    private readonly FileUsageRegistry _usage;
    private readonly ILogger? _logger;

    /// <summary>Initializes a new instance.</summary>
    public FileService(IFileStorageProvider provider, FileSystemOptions? options = null, FileUsageRegistry? usage = null, ILogger? logger = null)
    {
        Provider = provider;
        Options = options ?? new FileSystemOptions();
        _usage = usage ?? new FileUsageRegistry();
        _logger = logger;
    }

    /// <summary>The storage.</summary>
    public IFileStorageProvider Provider { get; }

    /// <summary>The limits (live).</summary>
    public FileSystemOptions Options { get; }

    /// <summary>The usage registry.</summary>
    public FileUsageRegistry Usage => _usage;

    /// <summary>Most entries of a zip: the writer has no ZIP64, so a larger setting is cut to what the format holds.</summary>
    public const int ZipMaxEntries = 65_535;

    /// <summary>Most bytes of a zip: 32-bit offsets and sizes, no ZIP64 (4 GiB less 64 MiB of room for the headers).</summary>
    public const long ZipMaxBytes = 4L * 1024 * 1024 * 1024 - 64L * 1024 * 1024;

    // ----- limits (live)
    /// <summary>Most entries of one zip (at most <see cref="ZipMaxEntries"/>).</summary>
    public int MaxZipEntries => Math.Min(Options.MaxZipEntries, ZipMaxEntries);
    /// <summary>Most bytes of one zip (at most <see cref="ZipMaxBytes"/>).</summary>
    public long MaxZipBytes => Math.Min(Options.MaxZipBytes, ZipMaxBytes);
    /// <summary>Largest file of an upload or a write.</summary>
    public long MaxUploadBytes => Options.MaxUploadBytes;
    /// <summary>Largest text file of <c>cat</c>.</summary>
    public long MaxTextBytes => Options.MaxTextBytes;
    /// <summary>Most files of one upload.</summary>
    public int MaxUploadFiles => Options.MaxUploadFiles;
    /// <summary>Largest upload request.</summary>
    public long MaxUploadTotalBytes => Options.MaxUploadTotalBytes;

    // ----- reading
    /// <summary>The top-level folders.</summary>
    public Task<List<FileRoot>> RootsAsync(CancellationToken ct = default) => Provider.RootsAsync(ct);

    /// <summary>Gives a file entry its media type and etag when the storage left them out.</summary>
    public static FileEntry Enrich(FileEntry entry)
    {
        if (entry.Type != "file") return entry;
        entry.Mime ??= FileMime.Of(entry.Name);
        entry.Etag ??= FileStorageDefaults.DefaultEtag(entry.Size, entry.Modified);
        return entry;
    }

    /// <summary>The entries of a folder, with <c>mime</c> and <c>etag</c>, filtered and ordered by <paramref name="query"/>.</summary>
    public async Task<List<FileEntry>> ListAsync(string rawPath, FsListQuery? query = null, bool defaultHidden = true, bool defaultOrder = false, CancellationToken ct = default)
    {
        var path = FsPaths.Canonical(rawPath);
        List<FileEntry> listed;
        try
        {
            listed = await Provider.ListAsync(path, ct);
        }
        catch (FileStorageNotFoundError)
        {
            // some storages answer "not found" for a file: it is there, but not a folder
            if (await Provider.ExistsAsync(path, ct) && (await Provider.StatAsync(path, ct)).Type == "file") throw new FileStorageNotADirectoryError(path);
            throw;
        }
        var entries = listed.Select(Enrich).ToList();
        return ApplyListQuery(entries, query ?? new FsListQuery(), defaultHidden, defaultOrder);
    }

    private static int DirsFirst(FileEntry a, FileEntry b) => a.Type == b.Type ? 0 : a.Type == "directory" ? -1 : 1;

    private static int ByName(string a, string b)
    {
        var order = string.CompareOrdinal(JsText.Lower(a), JsText.Lower(b));
        return order != 0 ? order : string.CompareOrdinal(a, b);
    }

    /// <summary>Applies an <see cref="FsListQuery"/>: filters, then orders (folders always first).</summary>
    public static List<FileEntry> ApplyListQuery(List<FileEntry> entries, FsListQuery query, bool defaultHidden, bool defaultOrder)
    {
        var kind = query.Kind ?? "all";
        var hidden = query.Hidden ?? defaultHidden;
        var result = entries.Where(e =>
        {
            if (!hidden && e.Name.StartsWith('.')) return false;
            if (kind == "file") return e.Type == "file";
            if (kind == "directory") return e.Type == "directory";
            if (kind == "all" || e.Type == "directory") return true;
            return FileMime.KindOf(e.Mime ?? FileMime.Of(e.Name))?.ToString().ToLowerInvariant() == kind;
        }).ToList();
        if (!JsText.IsBlank(query.Q))
        {
            var needle = JsText.Lower(JsText.Trim(query.Q!));
            result = [.. result.Where(e => JsText.Lower(e.Name).Contains(needle, StringComparison.Ordinal))];
        }
        if (!defaultOrder && query.Sort == null && query.Dir == null) return result;
        var sort = query.Sort ?? "name";
        var sign = query.Dir == "desc" ? -1 : 1;
        int Key(FileEntry a, FileEntry b) => sort switch
        {
            "size" => a.Size.CompareTo(b.Size),
            "modified" => string.CompareOrdinal(a.Modified, b.Modified),
            "type" => string.CompareOrdinal(FileMime.ExtensionOf(a.Name), FileMime.ExtensionOf(b.Name)),
            _ => ByName(a.Name, b.Name),
        };
        // a stable sort: folders first, then the key (reversed for desc), then the name ascending
        return [.. result.OrderBy(e => e, Comparer<FileEntry>.Create((a, b) =>
        {
            var d = DirsFirst(a, b);
            if (d != 0) return d;
            var k = sign * Key(a, b);
            return k != 0 ? k : ByName(a.Name, b.Name);
        }))];
    }

    /// <summary>The metadata of a file or folder; files get <c>etag</c> and <c>mime</c>.</summary>
    public async Task<FileStat> StatAsync(string rawPath, CancellationToken ct = default)
    {
        var path = FsPaths.Canonical(rawPath);
        FileStat stat;
        try
        {
            stat = await Provider.StatAsync(path, ct);
        }
        catch (FileStorageNotFoundError) when (FsPaths.Normalize(path) == "/")
        {
            // the root of a virtual storage always exists, even when no row holds it
            return new FileStat { Name = "/", Type = "directory", Modified = DateTime.UtcNow.ToString("o") };
        }
        if (stat.Type != "file") return stat;
        stat.Mime ??= FileMime.Of(stat.Name);
        stat.Etag ??= await Provider.EtagAsync(path, ct);
        return stat;
    }

    /// <summary>A file's stat, refusing a folder (400 <c>is_a_directory</c>).</summary>
    public async Task<FileStat> StatFileAsync(string rawPath, CancellationToken ct = default)
    {
        var path = FsPaths.Canonical(rawPath);
        var stat = await StatAsync(path, ct);
        if (stat.Type == "directory") throw new FileStorageIsADirectoryError(path);
        return stat;
    }

    /// <summary>A text file: 413 <c>too_large</c> over <c>MaxTextBytes</c> (before reading it), 415 <c>not_text</c> when it is not valid UTF-8.</summary>
    public async Task<(string Content, string Etag)> CatAsync(string rawPath, CancellationToken ct = default)
    {
        var path = FsPaths.Canonical(rawPath);
        var stat = await StatFileAsync(path, ct);
        var max = MaxTextBytes;
        if (stat.Size > max) throw FsApiException.TooLarge($"The file is {stat.Size} bytes: at most {max} can be read as text", max);
        var bytes = await Provider.ReadBytesAsync(path, max + 1, ct);
        if (bytes.Length > max) throw FsApiException.TooLarge($"The file is larger than {max} bytes", max);
        try
        {
            // a BOM is kept, NUL is valid
            return (new UTF8Encoding(false, true).GetString(bytes), stat.Etag!);
        }
        catch (DecoderFallbackException)
        {
            throw new FsApiException(415, "not_text", "The file is not valid UTF-8 text");
        }
    }

    /// <summary>The first <paramref name="max"/> bytes of a file.</summary>
    public Task<byte[]> ReadBytesAsync(string path, long max, CancellationToken ct = default) => Provider.ReadBytesAsync(FsPaths.Canonical(path), max, ct);

    // ----- writing
    /// <summary>Creates folders (and missing parents); every segment follows the name rules.</summary>
    public async Task MkdirAsync(string rawPath, CancellationToken ct = default)
    {
        // every segment: the ones that do not exist yet are created with the name given here
        foreach (var segment in FsPaths.Normalize(rawPath).Split('/', StringSplitOptions.RemoveEmptyEntries)) FsPaths.AssertValidName(segment);
        var path = FsPaths.Canonical(rawPath);
        try
        {
            await Provider.MkdirAsync(path, true, ct);
        }
        catch (FileStorageExistsError)
        {
            // the folder is there already; a file of that name is a conflict (409 exists)
            if ((await Provider.StatAsync(path, ct)).Type != "directory") throw;
        }
    }

    /// <summary>Every folder a write would create (the parents that do not exist yet) follows the name rules, as <c>mkdir</c> checks them.</summary>
    private async Task AssertNewParentNamesAsync(string path, CancellationToken ct)
    {
        var missing = new List<string>();
        var folder = FsPaths.ParentOf(path);
        while (folder != "/" && !await Provider.ExistsAsync(folder, ct))
        {
            missing.Add(FsPaths.BaseNameOf(folder));
            folder = FsPaths.ParentOf(folder);
        }
        foreach (var name in missing) FsPaths.AssertValidName(name);
    }

    /// <summary>A write to a path whose parent folders are missing creates them (the names were checked by <see cref="AssertNewParentNamesAsync"/>), on every storage.</summary>
    private async Task EnsureParentsAsync(string path, CancellationToken ct)
    {
        var parent = FsPaths.ParentOf(path);
        if (parent == "/" || await Provider.ExistsAsync(parent, ct)) return;
        try
        {
            await Provider.MkdirAsync(parent, true, ct);
        }
        catch (FileStorageExistsError)
        {
            // created meanwhile
        }
    }

    private static FsApiException PreconditionRequired() =>
        new(428, "precondition_required", "Send If-Match with the etag you read, or If-None-Match: * to create a file");

    /// <summary>
    /// Writes a file. <c>If-Match</c> (an etag): 412 <c>conflict</c> (with the current <c>etag</c>, null when the file is gone) when it differs;
    /// <c>If-None-Match: *</c>: 409 <c>exists</c> when the file is there; neither (and not <c>Unconditional</c>): 428 <c>precondition_required</c>.
    /// </summary>
    public async Task<(string Etag, long Size, string Modified)> WriteAsync(string rawPath, byte[] content, FsWritePrecondition precondition, CancellationToken ct = default)
    {
        FsPaths.AssertValidName(FsPaths.BaseNameOf(rawPath));
        var path = FsPaths.Canonical(rawPath);
        await AssertNewParentNamesAsync(path, ct);
        var max = MaxUploadBytes;
        if (content.Length > max) throw FsApiException.TooLarge($"File too large: the upload limit is {max} bytes", max);
        string etag;
        bool existed;
        if (precondition.Unconditional && precondition.IfMatch == null && precondition.IfNoneMatch == null)
        {
            existed = await Provider.ExistsAsync(path, ct);
            await EnsureParentsAsync(path, ct);
            await Provider.WriteFileAsync(path, content, ct);
            etag = await Provider.EtagAsync(path, ct);
        }
        else
        {
            var ifMatch = precondition.IfMatch;
            if (ifMatch == null && precondition.IfNoneMatch == null) throw PreconditionRequired();
            if (precondition.IfNoneMatch != null && precondition.IfNoneMatch != "*")
                throw FsApiException.BadRequest("If-None-Match must be *", "If-None-Match");
            if (ifMatch == "*")
            {
                // "any existing file": the condition is the etag it has now
                try
                {
                    ifMatch = await Provider.EtagAsync(path, ct);
                }
                catch (FileStorageNotFoundError)
                {
                    ifMatch = "";
                }
            }
            existed = ifMatch != null;
            if (!existed) await EnsureParentsAsync(path, ct);
            etag = await Provider.WriteFileIfAsync(path, content, new WriteCondition { IfMatch = ifMatch, IfNoneMatch = precondition.IfNoneMatch }, ct);
        }
        if (existed) await NotifyAsync([FsPaths.Normalize(path)], ct);
        var stat = await Provider.StatAsync(path, ct);
        return (etag, stat.Size, stat.Modified);
    }

    /// <summary>
    /// <c>Write</c> for a body too large to hold (a spooled file): the condition is checked under the per-path lock of this process, then the stream is
    /// written. (Small bodies go through <see cref="WriteAsync"/>, which uses a storage's native condition, e.g. S3's.)
    /// </summary>
    public async Task<(string Etag, long Size, string Modified)> WriteStreamedAsync(string rawPath, long size, Func<Stream> open, FsWritePrecondition precondition, CancellationToken ct = default)
    {
        FsPaths.AssertValidName(FsPaths.BaseNameOf(rawPath));
        var path = FsPaths.Canonical(rawPath);
        await AssertNewParentNamesAsync(path, ct);
        var max = MaxUploadBytes;
        if (size > max) throw FsApiException.TooLarge($"File too large: the upload limit is {max} bytes", max);
        if (precondition.IfMatch == null && precondition.IfNoneMatch == null && !precondition.Unconditional) throw PreconditionRequired();
        if (precondition.IfNoneMatch != null && precondition.IfNoneMatch != "*") throw FsApiException.BadRequest("If-None-Match must be *", "If-None-Match");
        var existed = await FileStoragePathLocks.RunAsync(Provider, path, async () =>
        {
            string? current = null;
            try
            {
                current = await Provider.EtagAsync(path, ct);
            }
            catch (FileStorageNotFoundError)
            {
                // gone
            }
            if (precondition.IfNoneMatch == "*" && current != null) throw new FsApiException(409, "exists", $"Path already exists: {path}");
            if (precondition.IfMatch != null && (current == null || (precondition.IfMatch != "*" && precondition.IfMatch != current)))
                throw new FsApiException(412, "conflict", "The file changed since it was read", new Dictionary<string, object?> { ["etag"] = current });
            if (current == null) await EnsureParentsAsync(path, ct);
            await using var stream = open();
            await Provider.WriteStreamAsync(path, stream, size, ct);
            return current != null;
        });
        if (existed) await NotifyAsync([FsPaths.Normalize(path)], ct);
        var stat = await Provider.StatAsync(path, ct);
        return (await Provider.EtagAsync(path, ct), stat.Size, stat.Modified);
    }

    // ----- rename, move, copy, remove
    /// <summary>A new name in the same folder (409 <c>exists</c>); a used file's links follow it.</summary>
    public async Task<(string Path, string? Warning)> RenameAsync(string path, object? name, CancellationToken ct = default)
    {
        FsPaths.AssertValidName(name);
        var from = FsPaths.Canonical(path);
        var dest = FsPaths.Join(FsPaths.ParentOf(from), (string)name!);
        if (dest == from) return (dest, null);
        if (await Provider.ExistsAsync(dest, ct)) throw new FsApiException(409, "exists", $"Path already exists: {dest}");
        var warning = await RelocateAsync(from, dest, ct);
        return (dest, warning);
    }

    /// <summary>Moves each of <paramref name="from"/> into the folder <paramref name="to"/> (per item results).</summary>
    public async Task<FsBatchOutcome> MoveAsync(IReadOnlyList<string> from, string to, bool overwrite = false, CancellationToken ct = default)
    {
        var folder = await TargetFolderAsync(to, ct);
        return await BatchAsync(from, async source =>
        {
            var src = FsPaths.Canonical(source, "from");
            var dest = FsPaths.Join(folder, FsPaths.BaseNameOf(src));
            if (src == "/") throw new FsApiException(400, "invalid_target", "The root cannot be moved");
            if (dest == src) return new FsBatchItem { Path = dest };
            var stat = await Provider.StatAsync(src, ct);
            if (stat.Type == "directory" && await IsInsideAsync(src, folder, ct)) throw new FsApiException(400, "invalid_target", "A folder cannot be moved into itself");
            string? overwriteWarning = null;
            if (await Provider.ExistsAsync(dest, ct))
            {
                if (!overwrite) throw new FsApiException(409, "exists", $"Path already exists: {dest}");
                await AssertOverwritableAsync(src, dest, ct);
                overwriteWarning = await ClearDestinationAsync(dest, ct);
            }
            var warning = await RelocateAsync(src, dest, ct) ?? overwriteWarning;
            return new FsBatchItem { Path = dest, Warning = warning };
        }, ct);
    }

    /// <summary>Copies each of <paramref name="from"/> into the folder <paramref name="to"/>; a name clash without <c>overwrite</c> gets <c>(2)</c>, <c>(3)</c> ... before the extension.</summary>
    public async Task<FsBatchOutcome> CopyAsync(IReadOnlyList<string> from, string to, bool overwrite = false, CancellationToken ct = default)
    {
        var folder = await TargetFolderAsync(to, ct);
        return await BatchAsync(from, async source =>
        {
            var src = FsPaths.Canonical(source, "from");
            if (src == "/") throw new FsApiException(400, "invalid_target", "The root cannot be copied");
            var stat = await Provider.StatAsync(src, ct);
            if (stat.Type == "directory" && await IsInsideAsync(src, folder, ct)) throw new FsApiException(400, "invalid_target", "A folder cannot be copied into itself");
            var name = FsPaths.BaseNameOf(src);
            var dest = FsPaths.Join(folder, name);
            string? warning = null;
            if (await Provider.ExistsAsync(dest, ct))
            {
                if (overwrite && dest != src)
                {
                    await AssertOverwritableAsync(src, dest, ct);
                    warning = await ClearDestinationAsync(dest, ct);
                }
                else
                {
                    for (var n = 2; ; n++)
                    {
                        dest = FsPaths.Join(folder, FsPaths.NumberedName(name, n, stat.Type == "file"));
                        if (!await Provider.ExistsAsync(dest, ct)) break;
                        if (n > 10_000) throw new FsApiException(409, "exists", "No free name found");
                    }
                }
            }
            await Provider.CopyAsync(src, dest, ct);
            return new FsBatchItem { Path = dest, Warning = warning };
        }, ct);
    }

    /// <summary>True when <paramref name="inner"/> is <paramref name="outer"/> or below it, also through links or case variants the storage resolves.</summary>
    private async Task<bool> IsInsideAsync(string outer, string inner, CancellationToken ct) =>
        FsPaths.IsSameOrInside(outer, inner)
        || FsPaths.IsSameOrInside(FsPaths.Normalize(await Provider.IdentityOfAsync(outer, ct)), FsPaths.Normalize(await Provider.IdentityOfAsync(inner, ct)));

    /// <summary>An overwrite deletes the destination first: refused (400 <c>invalid_target</c>) when that would delete the source itself.</summary>
    private async Task AssertOverwritableAsync(string src, string dest, CancellationToken ct)
    {
        if (await IsInsideAsync(dest, src, ct))
            throw new FsApiException(400, "invalid_target", "The destination is the source or contains it: overwriting would delete the source");
    }

    /// <summary>
    /// Removes what an overwrite replaces. A file is replaced: a provider that uses it hears <c>OnChanged</c>. A folder is deleted: the delete guard runs
    /// (409 <c>in_use</c> when a used file is inside) and the providers hear <c>OnRemoved</c>. Answers the <c>usage_unknown</c> warning.
    /// </summary>
    private async Task<string?> ClearDestinationAsync(string dest, CancellationToken ct)
    {
        var stat = await Provider.StatAsync(dest, ct);
        if (stat.Type == "directory") return (await RemoveAsync(dest, true, false, ct)).Warning;
        await Provider.RemoveAsync(dest, true, ct);
        return await NotifyAsync([dest], ct);
    }

    /// <summary>
    /// Deletes a file or folder. A used file, or a folder with a used file inside, is refused (409 <c>in_use</c> with the usages) unless <c>force</c>.
    /// <c>recursive</c> defaults to true (what <c>DELETE /rm</c> always did); false: a folder with content is 400 <c>is_a_directory</c>.
    /// </summary>
    public async Task<(string Path, string? Warning)> RemoveAsync(string path, bool recursive = true, bool force = false, CancellationToken ct = default)
    {
        var target = FsPaths.Canonical(path);
        if (target == "/") throw new FsApiException(400, "invalid_target", "The root cannot be deleted");
        var stat = await Provider.StatAsync(target, ct);
        string? warning = null;
        List<(IFileUsageProvider Provider, IReadOnlyDictionary<string, IReadOnlyList<FileUsage>> Map)> used = [];
        if (_usage.Count > 0)
        {
            var found = await UsedUnderAsync(target, stat.Type == "directory", ct);
            used = found.Used;
            if (found.Unknown) warning = "usage_unknown";
            var listed = ListUsages(used);
            if (!force && listed.Count > 0)
                throw new FsApiException(409, "in_use", $"The file is used: {string.Join(", ", listed.Select(u => u.Path))}", new Dictionary<string, object?> { ["usages"] = listed });
        }
        if (!recursive && stat.Type == "directory" && (await Provider.ListAsync(target, ct)).Count > 0)
            throw new FileStorageIsADirectoryError(target);
        await Provider.RemoveAsync(target, recursive, ct);
        foreach (var (provider, map) in used)
        {
            foreach (var usedPath in map.Keys)
            {
                try
                {
                    await provider.OnRemovedAsync(usedPath, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogWarning("File usage provider {Plugin} failed on removal of {Path}: {Failure}", provider.Plugin, usedPath, ex.Message);
                    warning = "usage_unknown";
                }
            }
        }
        return (target, warning);
    }

    /// <summary>Deletes several (per item results; <c>usages</c> on an <c>in_use</c> item).</summary>
    public Task<FsBatchOutcome> RemoveManyAsync(IReadOnlyList<string> paths, bool recursive = true, bool force = false, CancellationToken ct = default) =>
        BatchAsync(paths, async path =>
        {
            var result = await RemoveAsync(path, recursive, force, ct);
            return new FsBatchItem { Path = result.Path, Deleted = true, Warning = result.Warning };
        }, ct);

    // ----- upload
    /// <summary>
    /// Stores the files of a multipart upload below the folder <paramref name="folder"/>: <paramref name="conflict"/> decides what a name clash does. Each file's
    /// <c>RelativePath</c> is checked segment by segment and its folders are created. Per file results.
    /// </summary>
    public async Task<FsBatchOutcome> UploadAsync(string folder, IReadOnlyList<FsUploadFile> files, FsConflictPolicy conflict, CancellationToken ct = default)
    {
        var baseFolder = FsPaths.Canonical(folder);
        // the root of the SQL and JSON storages has no row of its own: it always exists
        if (baseFolder != "/" || await Provider.ExistsAsync(baseFolder, ct))
        {
            var stat = await Provider.StatAsync(baseFolder, ct);
            if (stat.Type != "directory") throw new FileStorageNotADirectoryError(baseFolder);
        }
        var outcome = new FsBatchOutcome();
        int? firstError = null;
        foreach (var file in files)
        {
            var from = file.RelativePath ?? file.Name;
            try
            {
                outcome.Results.Add(await StoreUploadAsync(baseFolder, file, conflict, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var info = FsErrorInfo.Of(ex);
                firstError ??= info.Status;
                if (info.Status >= 500) _logger?.LogError("Upload of {From} failed: {Failure}", from, info.Detail);
                outcome.Results.Add(new FsBatchItem { From = from, Error = info.Message, Code = info.Code });
            }
        }
        if (outcome.Results.Count > 0 && outcome.Results.All(r => r.Error != null)) outcome.Status = firstError ?? 400;
        return outcome;
    }

    private async Task<FsBatchItem> StoreUploadAsync(string baseFolder, FsUploadFile file, FsConflictPolicy conflict, CancellationToken ct)
    {
        var from = file.RelativePath ?? file.Name;
        var segments = file.RelativePath != null ? FsPaths.SplitRelativePath(file.RelativePath) : [file.Name];
        if (file.RelativePath == null) FsPaths.AssertValidName(file.Name);
        var name = segments[^1];
        var max = MaxUploadBytes;
        if (file.Size > max) throw FsApiException.TooLarge($"File too large: the upload limit is {max} bytes", max);
        var folder = baseFolder;
        foreach (var segment in segments[..^1]) folder = FsPaths.Join(folder, segment);
        if (folder != baseFolder) await Provider.MkdirAsync(folder, true, ct);
        var dest = FsPaths.Join(folder, name);
        var replaced = false;
        if (await Provider.ExistsAsync(dest, ct))
        {
            if (conflict == FsConflictPolicy.Fail) throw new FsApiException(409, "exists", $"Path already exists: {dest}");
            if (conflict == FsConflictPolicy.Replace)
            {
                replaced = true;
            }
            else
            {
                for (var n = 2; ; n++)
                {
                    dest = FsPaths.Join(folder, FsPaths.NumberedName(name, n));
                    if (!await Provider.ExistsAsync(dest, ct)) break;
                    if (n > 10_000) throw new FsApiException(409, "exists", "No free name found");
                }
            }
        }
        await using (var stream = file.Open())
            await Provider.WriteStreamAsync(dest, stream, file.Size, ct);
        var warning = replaced ? await NotifyAsync([dest], ct) : null;
        return new FsBatchItem { From = from, Path = dest, Size = file.Size, Etag = await Provider.EtagAsync(dest, ct), Warning = warning };
    }

    /// <summary>The upload of before: the file lands exactly at <paramref name="path"/>, replacing what is there.</summary>
    public async Task<(string Path, long Size)> UploadAtAsync(string rawPath, long size, Func<Stream> open, CancellationToken ct = default)
    {
        var hint = $"'{rawPath}' is a folder: the upload path is the file's full path, folder and file name (e.g. /reports/rates.csv).";
        if (FsPaths.Normalize(rawPath) == "/") throw new FsApiException(400, "is_a_directory", hint);
        FsPaths.AssertValidName(FsPaths.BaseNameOf(rawPath));
        var path = FsPaths.Canonical(rawPath);
        await AssertNewParentNamesAsync(path, ct);
        var max = MaxUploadBytes;
        if (size > max) throw FsApiException.TooLarge($"File too large: the upload limit is {max} bytes", max);
        var existed = _usage.Count > 0 && await Provider.ExistsAsync(path, ct);
        await EnsureParentsAsync(path, ct);
        try
        {
            await using var stream = open();
            await Provider.WriteStreamAsync(path, stream, size, ct);
        }
        catch (FileStorageIsADirectoryError)
        {
            throw new FsApiException(400, "is_a_directory", hint);
        }
        if (existed) await NotifyAsync([path], ct);
        return (path, size);
    }

    // ----- search
    /// <summary>Entries below <paramref name="root"/> whose name contains <paramref name="q"/>: stops at <c>MaxVisited</c> entries or <c>SearchTimeoutMs</c> (<c>truncated</c>).</summary>
    public async Task<FsSearchOutcome> SearchAsync(string root, string? q, CancellationToken ct = default)
    {
        if (JsText.IsBlank(q)) throw FsApiException.BadRequest("Missing required query parameter: q", "q");
        var result = await Provider.SearchAsync(FsPaths.Canonical(root), q, new SearchOptions { Limit = MaxSearchHits, MaxVisited = Options.MaxVisited, TimeoutMs = Options.SearchTimeoutMs }, ct);
        var hits = result.Items.Select(h => (Path: h.Path, Entry: Enrich(h.Entry))).ToList();
        hits.Sort((a, b) => ByName(a.Path, b.Path));
        return new FsSearchOutcome { Items = [.. hits.Select(h => EntryJson(h.Entry, h.Path))], Truncated = result.Truncated };
    }

    /// <summary>An entry as the API answers it, with the full <c>path</c> first.</summary>
    public static Dictionary<string, object?> EntryJson(FileEntry entry, string path)
    {
        var json = new Dictionary<string, object?> { ["path"] = path, ["name"] = entry.Name, ["type"] = entry.Type, ["size"] = entry.Size, ["modified"] = entry.Modified };
        if (entry.Permissions != null) json["permissions"] = entry.Permissions;
        if (entry.Etag != null) json["etag"] = entry.Etag;
        if (entry.Mime != null) json["mime"] = entry.Mime;
        if (entry.Symlink == true) json["symlink"] = true;
        return json;
    }

    // ----- usage
    /// <summary>Where each path is used (a folder: what is used below it).</summary>
    public async Task<(List<FsUsagePath> Items, string? Warning)> UsagesAsync(IReadOnlyList<string> paths, CancellationToken ct = default)
    {
        var items = new List<FsUsagePath>();
        var unknown = false;
        foreach (var path in paths.Select(p => FsPaths.Canonical(p, "paths")))
        {
            var merged = new List<FileUsage>();
            if (_usage.Count > 0)
            {
                var stat = await Provider.StatAsync(path, ct);
                var found = await UsedUnderAsync(path, stat.Type == "directory", ct);
                unknown |= found.Unknown;
                foreach (var (_, map) in found.Used)
                    foreach (var list in map.Values)
                        foreach (var u in list)
                            if (!merged.Any(m => m.Plugin == u.Plugin && m.Label == u.Label && m.Link == u.Link)) merged.Add(u);
            }
            items.Add(new FsUsagePath { Path = path, Usages = merged });
        }
        return (items, unknown ? "usage_unknown" : null);
    }

    // ----- zip
    /// <summary>
    /// The entries of a zip of <paramref name="paths"/>, stored relative to their common folder. Checked here, before any byte is sent: the limits
    /// <c>MaxZipEntries</c> and <c>MaxZipBytes</c> (413 <c>too_large</c>). Symbolic links are skipped, never followed.
    /// </summary>
    public async Task<FsZipPlan> PlanZipAsync(IReadOnlyList<string> paths, string? name, CancellationToken ct = default)
    {
        var selected = paths.Select(p => FsPaths.Canonical(p, "paths")).Distinct().ToList();
        if (selected.Contains("/")) throw new FsApiException(400, "invalid_target", "The root cannot be zipped");
        var archive = "files.zip";
        if (!string.IsNullOrEmpty(name))
        {
            FsPaths.AssertValidName(name);
            archive = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? name : $"{name}.zip";
        }
        else if (selected.Count == 1)
        {
            archive = $"{FsPaths.BaseNameOf(selected[0])}.zip";
        }
        var common = FsPaths.CommonFolder([.. selected.Select(FsPaths.ParentOf)]);
        var maxEntries = MaxZipEntries;
        var maxBytes = MaxZipBytes;
        var plan = new FsZipPlan { Name = archive };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;
        FsApiException TooLarge(string what, long limit) => FsApiException.TooLarge($"The zip would have too many {what}: the limit is {limit}", limit);
        void Add(string rawName, FileEntry entry, string? path)
        {
            var zipName = FsPaths.SafeZipName(rawName);
            if (zipName.Length == 0 || zipName == "/" || !seen.Add(zipName)) return;
            if (plan.Entries.Count >= maxEntries) throw TooLarge("entries", maxEntries);
            if (entry.Type == "file")
            {
                totalBytes += entry.Size;
                if (totalBytes > maxBytes) throw TooLarge("bytes", maxBytes);
            }
            var modified = DateTime.TryParse(entry.Modified, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) ? parsed : DateTime.UtcNow;
            plan.Entries.Add(new FsZipEntry
            {
                Name = zipName,
                Modified = modified,
                Size = entry.Size,
                Open = entry.Type == "file" && path != null ? token => Provider.GetDownloadStreamAsync(path, token) : null,
            });
        }
        string Relative(string path) => common == "/" ? path[1..] : path[(common.Length + 1)..];
        foreach (var path in selected)
        {
            var parentEntries = await Provider.ListAsync(FsPaths.ParentOf(path), ct);
            var entry = parentEntries.FirstOrDefault(e => e.Name == FsPaths.BaseNameOf(path)) ?? throw new FileStorageNotFoundError(path);
            if (entry.Symlink == true) throw new FsApiException(400, "invalid_target", "Symbolic links are not zipped");
            if (entry.Type == "file")
            {
                Add(Relative(path), entry, path);
                continue;
            }
            Add($"{Relative(path)}/", entry, null);
            var queue = new Queue<string>();
            queue.Enqueue(path);
            while (queue.Count > 0)
            {
                var folder = queue.Dequeue();
                foreach (var child in await Provider.ListAsync(folder, ct))
                {
                    if (child.Symlink == true) continue;
                    var childPath = FsPaths.Join(folder, child.Name);
                    if (child.Type == "directory")
                    {
                        Add($"{Relative(childPath)}/", child, null);
                        queue.Enqueue(childPath);
                    }
                    else
                    {
                        Add(Relative(childPath), child, childPath);
                    }
                }
            }
        }
        plan.TotalBytes = totalBytes;
        return plan;
    }

    // ----- internals
    /// <summary>A batch input: a non-empty list of 1 to 1000 non-empty strings.</summary>
    public static List<string> ReadSources(object? value, string field = "from")
    {
        if (value is IEnumerable<string> strings && value is not string)
        {
            var list = strings.ToList();
            if (list.Count is >= 1 and <= MaxBatchItems && list.All(s => s.Length > 0)) return list;
        }
        throw FsApiException.BadRequest($"{field} must be a list of 1 to {MaxBatchItems} paths", field);
    }

    private async Task<string> TargetFolderAsync(string? to, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(to)) throw FsApiException.BadRequest("Missing required field: to", "to");
        var folder = FsPaths.Canonical(to, "to");
        var stat = await Provider.StatAsync(folder, ct);
        if (stat.Type != "directory") throw new FileStorageNotADirectoryError(folder);
        return folder;
    }

    private async Task<FsBatchOutcome> BatchAsync(IReadOnlyList<string> items, Func<string, Task<FsBatchItem>> action, CancellationToken ct)
    {
        var outcome = new FsBatchOutcome();
        int? firstError = null;
        foreach (var from in items)
        {
            try
            {
                var item = await action(from);
                item.From = from;
                outcome.Results.Add(item);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var info = FsErrorInfo.Of(ex);
                firstError ??= info.Status;
                if (info.Status >= 500) _logger?.LogError("Failed on {From}: {Failure}", from, info.Detail);
                var failed = new FsBatchItem { From = from, Error = info.Message, Code = info.Code };
                if (info.Code == "in_use" && info.Extra.TryGetValue("usages", out var usages)) failed.Usages = usages as List<FsUsagePath>;
                outcome.Results.Add(failed);
            }
        }
        outcome.Status = outcome.Results.All(r => r.Error != null) ? firstError ?? 400 : 200;
        return outcome;
    }

    /// <summary>Moves <paramref name="from"/> to <paramref name="dest"/> and tells the usage providers (the files used below <paramref name="from"/> follow).</summary>
    private async Task<string?> RelocateAsync(string from, string dest, CancellationToken ct)
    {
        var stat = await Provider.StatAsync(from, ct);
        var found = _usage.Count > 0 ? await UsedUnderAsync(from, stat.Type == "directory", ct) : (Used: [], Unknown: false);
        await Provider.MoveAsync(from, dest, ct);
        string? warning = found.Unknown ? "usage_unknown" : null;
        foreach (var (provider, map) in found.Used)
        {
            foreach (var usedPath in map.Keys)
            {
                var target = usedPath == from ? dest : dest + usedPath[from.Length..];
                try
                {
                    await provider.OnMovedAsync(usedPath, target, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger?.LogWarning("File usage provider {Plugin} failed on move of {Path}: {Failure}", provider.Plugin, usedPath, ex.Message);
                    warning = "usage_unknown";
                }
            }
        }
        return warning;
    }

    /// <summary>Calls <c>OnChanged</c> of every provider that reports usage for the paths; returns <c>usage_unknown</c> when one failed.</summary>
    private async Task<string?> NotifyAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (_usage.Count == 0) return null;
        string? warning = null;
        foreach (var provider in _usage.List())
        {
            try
            {
                var map = await provider.UsagesAsync(paths, ct);
                foreach (var (path, list) in map)
                    if (list.Count > 0) await provider.OnChangedAsync(path, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning("File usage provider {Plugin} failed: {Failure}", provider.Plugin, ex.Message);
                warning = "usage_unknown";
            }
        }
        return warning;
    }

    /// <summary>The usages at <paramref name="path"/> or (a folder) below it, per provider. A provider that throws is skipped: <c>Unknown</c>.</summary>
    private async Task<(List<(IFileUsageProvider Provider, IReadOnlyDictionary<string, IReadOnlyList<FileUsage>> Map)> Used, bool Unknown)> UsedUnderAsync(string path, bool isFolder, CancellationToken ct)
    {
        var used = new List<(IFileUsageProvider, IReadOnlyDictionary<string, IReadOnlyList<FileUsage>>)>();
        var unknown = false;
        List<string>? below = null;
        foreach (var provider in _usage.List())
        {
            try
            {
                IReadOnlyDictionary<string, IReadOnlyList<FileUsage>>? map;
                if (!isFolder)
                {
                    map = await provider.UsagesAsync([path], ct);
                }
                else
                {
                    map = await provider.UsagesUnderAsync(path, ct);
                    if (map == null)
                    {
                        if (below == null)
                        {
                            var walked = await FilesBelowAsync(path, ct);
                            below = walked.Files;
                            if (walked.Truncated)
                            {
                                // Used files beyond the walk are not seen: the operation goes through and says so, as for a provider that fails
                                _logger?.LogWarning("File usage of {Path} could not be checked below {Max} entries (MaxVisited): usage_unknown", path, Options.MaxVisited);
                                unknown = true;
                            }
                        }
                        map = below.Count > 0 ? await provider.UsagesAsync(below, ct) : new Dictionary<string, IReadOnlyList<FileUsage>>();
                    }
                }
                var filtered = map.Where(kv => kv.Value.Count > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
                if (filtered.Count > 0) used.Add((provider, filtered));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning("File usage provider {Plugin} failed: {Failure}", provider.Plugin, ex.Message);
                unknown = true;
            }
        }
        return (used, unknown);
    }

    private static List<FsUsagePath> ListUsages(List<(IFileUsageProvider Provider, IReadOnlyDictionary<string, IReadOnlyList<FileUsage>> Map)> used)
    {
        var byPath = new Dictionary<string, List<FileUsage>>(StringComparer.Ordinal);
        foreach (var (_, map) in used)
            foreach (var (path, list) in map)
            {
                if (!byPath.TryGetValue(path, out var existing)) byPath[path] = existing = [];
                existing.AddRange(list);
            }
        return [.. byPath.Select(kv => new FsUsagePath { Path = kv.Key, Usages = kv.Value })];
    }

    /// <summary>Every file below a folder (bounded by <c>MaxVisited</c>; symbolic links are not followed).</summary>
    private async Task<(List<string> Files, bool Truncated)> FilesBelowAsync(string folder, CancellationToken ct)
    {
        var files = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(folder);
        var visited = 0;
        while (queue.Count > 0 && visited < Options.MaxVisited)
        {
            var current = queue.Dequeue();
            List<FileEntry> entries;
            try
            {
                entries = await Provider.ListAsync(current, ct);
            }
            catch (Exception ex) when (ex is FileStoragePermissionError or FileStorageNotFoundError)
            {
                continue;
            }
            foreach (var entry in entries)
            {
                visited++;
                if (entry.Symlink == true) continue;
                var path = FsPaths.Join(current, entry.Name);
                if (entry.Type == "directory") queue.Enqueue(path);
                else files.Add(path);
            }
        }
        return (files, queue.Count > 0);
    }
}
