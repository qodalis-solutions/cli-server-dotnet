using System.Text;
using Microsoft.EntityFrameworkCore;
using Qodalis.Server.Plugin.Databases.EfCore;

namespace Qodalis.Server.Plugin.FileSystem.EfCore;

/// <summary>
/// File storage provider backed by Entity Framework Core, supporting any EF-compatible database.
/// </summary>
public class EfCoreFileStorageProvider : IFileStorageProvider, IDisposable
{
    /// <inheritdoc />
    public string Name => "efcore";

    private readonly FileStorageDbContext _db;

    // One context serves every call: they run one at a time
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// Initializes a new instance. Nothing touches the database here: the schema (the <c>files</c> table of
    /// 1.0.0-beta.29 and older is renamed first when <paramref name="renames"/> names it, as <see cref="EfCoreFileSystemExtensions.UseEfCore"/> does)
    /// is made by the first operation, under the gate, and made again by the next one when it failed.
    /// </summary>
    /// <param name="db">The EF Core database context to use for storage.</param>
    /// <param name="renames">Previous release's table → its new name; none when not given.</param>
    public EfCoreFileStorageProvider(FileStorageDbContext db, IReadOnlyDictionary<string, string>? renames = null)
    {
        _db = db;
        _renames = renames ?? new Dictionary<string, string>();
    }

    private readonly IReadOnlyDictionary<string, string> _renames;

    /// <summary>True once the schema step succeeded; a failure leaves it false so the next operation retries (nothing is cached).</summary>
    private bool _ready;

    /// <summary>The database's generation: made once with the database, so a database made again never repeats an etag. Read with the schema step.</summary>
    private string _generation = "";

    /// <summary>Takes the gate and, on the first call (or after a failed one), runs the schema step; a failure releases the gate and reaches the caller.</summary>
    private async Task EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        if (_ready)
            return;
        try
        {
            await QdEfStoreSchema.EnsureAsync(_db, _renames);
            // a table made by an earlier release has no revision column yet
            await QdEfStoreSchema.EnsureColumnsAsync(_db, _db.Model.FindEntityType(typeof(FileEntity))!.GetTableName()!, [nameof(FileEntity.Revision)]);
            // the binary collation of the paths (SQL Server, MySQL) and the generation of the database, as the databases plugin's step 2 does
            await FileStorageSchema.UpAsync(_db);
            _generation = await FileStorageSchema.EnsureGenerationAsync(_db);
            _ready = true;
        }
        catch
        {
            _gate.Release();
            throw;
        }
    }

    /// <summary>
    /// Disposes the underlying database context.
    /// </summary>
    public void Dispose()
    {
        _db.Dispose();
    }

    /// <inheritdoc />
    public async Task<List<FileEntry>> ListAsync(string path, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var normalizedPath = NormalizePath(path);

            if (normalizedPath != "/")
            {
                var node = await _db.Files.FirstOrDefaultAsync(f => f.Path == normalizedPath, ct);
                if (node == null)
                    throw new FileStorageNotFoundError(path);
                if (node.Type != "directory")
                    throw new FileStorageNotADirectoryError(path);
            }

            var rows = await _db.Files
                .Where(f => f.ParentPath == normalizedPath)
                .OrderBy(f => f.Name)
                .Select(f => new { f.Name, f.Type, f.Size, f.ModifiedAt, f.Permissions, f.Id, f.Revision })
                .ToListAsync(ct);
            var entries = rows.Select(f => new FileEntry
            {
                Name = f.Name,
                Type = f.Type,
                Size = f.Size,
                Modified = f.ModifiedAt.ToString("o"),
                Permissions = f.Permissions,
                Etag = f.Type == "file" ? EtagOf(f.Id, f.Revision) : null,
            }).ToList();

            return entries;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<string> ReadFileAsync(string path, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var normalizedPath = NormalizePath(path);
            var node = await _db.Files.FirstOrDefaultAsync(f => f.Path == normalizedPath, ct);
            if (node == null)
                throw new FileStorageNotFoundError(path);
            if (node.Type != "file")
                throw new FileStorageIsADirectoryError(path);

            var content = node.Content != null ? Encoding.UTF8.GetString(node.Content) : "";
            return content;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task WriteFileAsync(string path, string content, CancellationToken ct = default)
    {
        return WriteFileAsync(path, Encoding.UTF8.GetBytes(content), ct);
    }

    /// <inheritdoc />
    public async Task WriteFileAsync(string path, byte[] content, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            await WriteCoreAsync(path, content, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteCoreAsync(string path, byte[] content, CancellationToken ct)
    {
        var normalizedPath = NormalizePath(path);
        var parentPath = GetParentPath(normalizedPath);
        var fileName = GetName(normalizedPath);

        if (parentPath != "/")
        {
            var parent = await _db.Files.FirstOrDefaultAsync(f => f.Path == parentPath, ct);
            if (parent == null)
                throw new FileStorageNotFoundError(path);
            if (parent.Type != "directory")
                throw new FileStorageNotADirectoryError(parentPath);
        }

        var existing = await _db.Files.FirstOrDefaultAsync(f => f.Path == normalizedPath, ct);
        if (existing != null)
        {
            if (existing.Type == "directory")
                throw new FileStorageIsADirectoryError(path);

            existing.Content = content;
            existing.Size = content.Length;
            existing.ModifiedAt = DateTime.UtcNow;
            existing.Revision++;
        }
        else
        {
            _db.Files.Add(new FileEntity
            {
                Path = normalizedPath,
                Name = fileName,
                Type = "file",
                Content = content,
                Size = content.Length,
                CreatedAt = DateTime.UtcNow,
                ModifiedAt = DateTime.UtcNow,
                ParentPath = parentPath,
            });
        }

        await _db.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task<FileStat> StatAsync(string path, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var normalizedPath = NormalizePath(path);
            var node = await _db.Files.FirstOrDefaultAsync(f => f.Path == normalizedPath, ct);
            if (node == null)
                throw new FileStorageNotFoundError(path);

            return new FileStat
            {
                Name = node.Name,
                Type = node.Type,
                Size = node.Size,
                Created = node.CreatedAt.ToString("o"),
                Modified = node.ModifiedAt.ToString("o"),
                Permissions = node.Permissions,
                Etag = node.Type == "file" ? EtagOf(node.Id, node.Revision) : null,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task MkdirAsync(string path, bool recursive = false, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var normalizedPath = NormalizePath(path);
            if (normalizedPath == "/")
                return;

            if (recursive)
            {
                var parts = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var currentPath = "";
                foreach (var part in parts)
                {
                    var parentForThis = currentPath == "" ? "/" : "/" + currentPath;
                    currentPath = currentPath == "" ? part : currentPath + "/" + part;
                    var fullPath = "/" + currentPath;

                    var existing = await _db.Files.FirstOrDefaultAsync(f => f.Path == fullPath, ct);
                    if (existing != null)
                    {
                        if (existing.Type != "directory")
                            throw new FileStorageNotADirectoryError(part);
                        continue;
                    }

                    _db.Files.Add(new FileEntity
                    {
                        Path = fullPath,
                        Name = part,
                        Type = "directory",
                        Size = 0,
                        CreatedAt = DateTime.UtcNow,
                        ModifiedAt = DateTime.UtcNow,
                        ParentPath = parentForThis,
                    });
                }
            }
            else
            {
                var parentPath = GetParentPath(normalizedPath);
                var dirName = GetName(normalizedPath);

                if (parentPath != "/")
                {
                    var parent = await _db.Files.FirstOrDefaultAsync(f => f.Path == parentPath, ct);
                    if (parent == null)
                        throw new FileStorageNotFoundError(path);
                    if (parent.Type != "directory")
                        throw new FileStorageNotADirectoryError(parentPath);
                }

                var existing = await _db.Files.FirstOrDefaultAsync(f => f.Path == normalizedPath, ct);
                if (existing != null)
                    throw new FileStorageExistsError(path);

                _db.Files.Add(new FileEntity
                {
                    Path = normalizedPath,
                    Name = dirName,
                    Type = "directory",
                    Size = 0,
                    CreatedAt = DateTime.UtcNow,
                    ModifiedAt = DateTime.UtcNow,
                    ParentPath = parentPath,
                });
            }

            await _db.SaveChangesAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var normalizedPath = NormalizePath(path);
            if (normalizedPath == "/")
                throw new FileStoragePermissionError(path);

            var node = await _db.Files.FirstOrDefaultAsync(f => f.Path == normalizedPath, ct);
            if (node == null)
                throw new FileStorageNotFoundError(path);

            if (node.Type == "directory" && !recursive)
            {
                var hasChildren = await _db.Files.AnyAsync(f => f.ParentPath == normalizedPath, ct);
                if (hasChildren)
                    throw new FileStoragePermissionError(path);
            }

            if (recursive)
            {
                var prefix = normalizedPath + "/";
                var descendants = (await _db.Files
                    .Where(f => f.Path == normalizedPath || f.Path.StartsWith(prefix))
                    .ToListAsync(ct))
                    .Where(f => f.Path == normalizedPath || f.Path.StartsWith(prefix, StringComparison.Ordinal))
                    .ToList();
                _db.Files.RemoveRange(descendants);
            }
            else
            {
                _db.Files.Remove(node);
            }

            await _db.SaveChangesAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task CopyAsync(string src, string dest, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var srcPath = NormalizePath(src);
            var destPath = NormalizePath(dest);

            var srcNode = await _db.Files.FirstOrDefaultAsync(f => f.Path == srcPath, ct);
            if (srcNode == null)
                throw new FileStorageNotFoundError(src);

            var destParent = GetParentPath(destPath);
            var destName = GetName(destPath);

            if (destParent != "/")
            {
                var parent = await _db.Files.FirstOrDefaultAsync(f => f.Path == destParent, ct);
                if (parent == null)
                    throw new FileStorageNotFoundError(dest);
                if (parent.Type != "directory")
                    throw new FileStorageNotADirectoryError(destParent);
            }

            var now = DateTime.UtcNow;

            var existingDest = await _db.Files.FirstOrDefaultAsync(f => f.Path == destPath, ct);
            if (existingDest != null)
                _db.Files.Remove(existingDest);

            _db.Files.Add(new FileEntity
            {
                Path = destPath,
                Name = destName,
                Type = srcNode.Type,
                Content = srcNode.Content != null ? (byte[])srcNode.Content.Clone() : null,
                Size = srcNode.Size,
                Permissions = srcNode.Permissions,
                CreatedAt = now,
                ModifiedAt = now,
                ParentPath = destParent,
            });

            if (srcNode.Type == "directory")
            {
                var srcPrefix = srcPath + "/";
                // StartsWith is a LIKE in SQL (case-insensitive on some providers, `%` and `_` are pattern characters when escaped badly): the exact test is made on the rows
                var descendants = (await _db.Files
                    .Where(f => f.Path.StartsWith(srcPrefix))
                    .ToListAsync(ct))
                    .Where(f => f.Path.StartsWith(srcPrefix, StringComparison.Ordinal))
                    .ToList();

                foreach (var descendant in descendants)
                {
                    var relativePath = descendant.Path[srcPath.Length..];
                    var newPath = destPath + relativePath;
                    var newParent = GetParentPath(newPath);

                    _db.Files.Add(new FileEntity
                    {
                        Path = newPath,
                        Name = descendant.Name,
                        Type = descendant.Type,
                        Content = descendant.Content != null ? (byte[])descendant.Content.Clone() : null,
                        Size = descendant.Size,
                        Permissions = descendant.Permissions,
                        CreatedAt = now,
                        ModifiedAt = now,
                        ParentPath = newParent,
                    });
                }
            }

            await _db.SaveChangesAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task MoveAsync(string src, string dest, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var srcPath = NormalizePath(src);
            var destPath = NormalizePath(dest);

            var srcNode = await _db.Files.FirstOrDefaultAsync(f => f.Path == srcPath, ct);
            if (srcNode == null)
                throw new FileStorageNotFoundError(src);

            var destParent = GetParentPath(destPath);
            var destName = GetName(destPath);

            if (destParent != "/")
            {
                var parent = await _db.Files.FirstOrDefaultAsync(f => f.Path == destParent, ct);
                if (parent == null)
                    throw new FileStorageNotFoundError(dest);
                if (parent.Type != "directory")
                    throw new FileStorageNotADirectoryError(destParent);
            }

            if (srcNode.Type == "directory")
            {
                var srcPrefix = srcPath + "/";
                // StartsWith is a LIKE in SQL (case-insensitive on some providers, `%` and `_` are pattern characters when escaped badly): the exact test is made on the rows
                var descendants = (await _db.Files
                    .Where(f => f.Path.StartsWith(srcPrefix))
                    .ToListAsync(ct))
                    .Where(f => f.Path.StartsWith(srcPrefix, StringComparison.Ordinal))
                    .ToList();

                foreach (var descendant in descendants)
                {
                    var relativePath = descendant.Path[srcPath.Length..];
                    descendant.Path = destPath + relativePath;
                    descendant.ParentPath = GetParentPath(descendant.Path);
                    descendant.ModifiedAt = DateTime.UtcNow;
                }
            }

            srcNode.Path = destPath;
            srcNode.Name = destName;
            srcNode.ParentPath = destParent;
            srcNode.ModifiedAt = DateTime.UtcNow;

            await _db.SaveChangesAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExistsAsync(string path, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var normalizedPath = NormalizePath(path);
            return await _db.Files.AnyAsync(f => f.Path == normalizedPath, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<Stream> GetDownloadStreamAsync(string path, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var normalizedPath = NormalizePath(path);
            var node = await _db.Files.FirstOrDefaultAsync(f => f.Path == normalizedPath, ct);
            if (node == null)
                throw new FileStorageNotFoundError(path);
            if (node.Type != "file")
                throw new FileStorageIsADirectoryError(path);

            return new MemoryStream(node.Content ?? []);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public Task UploadFileAsync(string path, byte[] content, CancellationToken ct = default)
    {
        return WriteFileAsync(path, content, ct);
    }

    /// <summary>The etag of a file: <c>&lt;generation&gt;-&lt;row id hex&gt;-&lt;revision hex&gt;</c>.</summary>
    private string EtagOf(int id, long revision) =>
        $"{_generation}-{id.ToString("x", System.Globalization.CultureInfo.InvariantCulture)}-{revision.ToString("x", System.Globalization.CultureInfo.InvariantCulture)}";

    /// <inheritdoc />
    public async Task<string> EtagAsync(string path, CancellationToken ct = default)
    {
        await EnterAsync(ct);
        try
        {
            var normalizedPath = NormalizePath(path);
            var node = await _db.Files.AsNoTracking().FirstOrDefaultAsync(f => f.Path == normalizedPath, ct);
            if (node == null)
                throw new FileStorageNotFoundError(path);
            if (node.Type != "file")
                throw new FileStorageIsADirectoryError(path);
            return EtagOf(node.Id, node.Revision);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<string> WriteFileIfAsync(string path, byte[] content, WriteCondition condition, CancellationToken ct = default)
    {
        // The check and the write happen under the one gate of this storage
        await EnterAsync(ct);
        try
        {
            var normalizedPath = NormalizePath(path);
            var node = await _db.Files.FirstOrDefaultAsync(f => f.Path == normalizedPath, ct);
            if (node is { Type: "directory" })
                throw new FileStorageIsADirectoryError(path);
            FileStorageDefaults.Check(path, node == null ? null : EtagOf(node.Id, node.Revision), condition);
            await WriteCoreAsync(path, content, ct);
            var written = await _db.Files.FirstAsync(f => f.Path == normalizedPath, ct);
            return EtagOf(written.Id, written.Revision);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string NormalizePath(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return "/";
        return "/" + string.Join("/", parts);
    }

    private static string GetParentPath(string normalizedPath)
    {
        var lastSlash = normalizedPath.LastIndexOf('/');
        if (lastSlash <= 0)
            return "/";
        return normalizedPath[..lastSlash];
    }

    private static string GetName(string normalizedPath)
    {
        var lastSlash = normalizedPath.LastIndexOf('/');
        return normalizedPath[(lastSlash + 1)..];
    }
}
