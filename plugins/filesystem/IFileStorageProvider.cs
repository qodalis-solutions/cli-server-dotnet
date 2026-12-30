namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>
/// Defines the contract for a pluggable file storage backend.
/// </summary>
public interface IFileStorageProvider
{
    /// <summary>
    /// Gets the unique name identifying this storage provider.
    /// </summary>
    string Name { get; }

    /// <summary>
    /// Lists entries (files and directories) at the specified path.
    /// </summary>
    /// <param name="path">The directory path to list.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A list of file entries in the directory.</returns>
    Task<List<FileEntry>> ListAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Reads the text content of a file at the specified path.
    /// </summary>
    /// <param name="path">The file path to read.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The file content as a string.</returns>
    Task<string> ReadFileAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Writes text content to a file at the specified path, creating or overwriting it.
    /// </summary>
    /// <param name="path">The file path to write to.</param>
    /// <param name="content">The text content to write.</param>
    /// <param name="ct">Cancellation token.</param>
    Task WriteFileAsync(string path, string content, CancellationToken ct = default);

    /// <summary>
    /// Writes binary content to a file at the specified path, creating or overwriting it.
    /// </summary>
    /// <param name="path">The file path to write to.</param>
    /// <param name="content">The binary content to write.</param>
    /// <param name="ct">Cancellation token.</param>
    Task WriteFileAsync(string path, byte[] content, CancellationToken ct = default);

    /// <summary>
    /// Returns metadata (name, type, size, timestamps) for a file or directory.
    /// </summary>
    /// <param name="path">The path to stat.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>File or directory metadata.</returns>
    Task<FileStat> StatAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Creates a directory at the specified path.
    /// </summary>
    /// <param name="path">The directory path to create.</param>
    /// <param name="recursive">If true, creates intermediate directories as needed.</param>
    /// <param name="ct">Cancellation token.</param>
    Task MkdirAsync(string path, bool recursive = false, CancellationToken ct = default);

    /// <summary>
    /// Removes a file or directory at the specified path.
    /// </summary>
    /// <param name="path">The path to remove.</param>
    /// <param name="recursive">If true, removes directories and their contents recursively.</param>
    /// <param name="ct">Cancellation token.</param>
    Task RemoveAsync(string path, bool recursive = false, CancellationToken ct = default);

    /// <summary>
    /// Copies a file or directory from the source path to the destination path.
    /// </summary>
    /// <param name="src">The source path.</param>
    /// <param name="dest">The destination path.</param>
    /// <param name="ct">Cancellation token.</param>
    Task CopyAsync(string src, string dest, CancellationToken ct = default);

    /// <summary>
    /// Moves (renames) a file or directory from the source path to the destination path.
    /// </summary>
    /// <param name="src">The source path.</param>
    /// <param name="dest">The destination path.</param>
    /// <param name="ct">Cancellation token.</param>
    Task MoveAsync(string src, string dest, CancellationToken ct = default);

    /// <summary>
    /// Checks whether a file or directory exists at the specified path.
    /// </summary>
    /// <param name="path">The path to check.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if the path exists; otherwise false.</returns>
    Task<bool> ExistsAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Opens a readable stream for downloading the file at the specified path.
    /// </summary>
    /// <param name="path">The file path to download.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A readable stream containing the file content.</returns>
    Task<Stream> GetDownloadStreamAsync(string path, CancellationToken ct = default);

    /// <summary>
    /// Uploads binary content to a file at the specified path.
    /// </summary>
    /// <param name="path">The destination file path.</param>
    /// <param name="content">The binary content to upload.</param>
    /// <param name="ct">Cancellation token.</param>
    Task UploadFileAsync(string path, byte[] content, CancellationToken ct = default);

    // ----- Optional members: each has a default (FileStorageDefaults), so a storage with only the members above works.
    // A built-in storage implements the ones it can do cheaper.

    /// <summary>The top-level folders. Default: one root <c>/</c>, writable.</summary>
    Task<List<FileRoot>> RootsAsync(CancellationToken ct = default) => FileStorageDefaults.RootsAsync(this, ct);

    /// <summary>
    /// A value that changes whenever the file's content changes: an opaque token of letters, digits, <c>.</c>, <c>_</c> and <c>-</c>.
    /// Default: the first 32 hex characters of SHA-256 of <c>"&lt;size&gt;:&lt;modified&gt;"</c> (never a hash of the content). The value
    /// <see cref="ListAsync"/> and <see cref="StatAsync"/> put in <c>Etag</c> must be the same. A folder is <see cref="FileStorageIsADirectoryError"/>.
    /// </summary>
    Task<string> EtagAsync(string path, CancellationToken ct = default) => FileStorageDefaults.EtagAsync(this, path, ct);

    /// <summary>
    /// The path as the storage really holds it. Default: the path itself. The OS storage answers the real path (symbolic links resolved, the case the
    /// volume keeps, also when the last segments do not exist yet). Used only to tell that two path strings are one entry (move or copy into itself,
    /// overwrite onto the source).
    /// </summary>
    Task<string> IdentityOfAsync(string path, CancellationToken ct = default) => Task.FromResult(path);

    /// <summary>A stream of the bytes <paramref name="start"/> to <paramref name="end"/> (both inclusive, end &lt; size). Default: the full stream, skipped and cut.</summary>
    Task<Stream> ReadRangeAsync(string path, long start, long end, CancellationToken ct = default) => FileStorageDefaults.ReadRangeAsync(this, path, start, end, ct);

    /// <summary>At most <paramref name="max"/> bytes from the start of a file. Default: from the download stream.</summary>
    Task<byte[]> ReadBytesAsync(string path, long max, CancellationToken ct = default) => FileStorageDefaults.ReadBytesAsync(this, path, max, ct);

    /// <summary>
    /// Writes a file when the condition holds, else throws <see cref="FileStorageWriteConflictError"/> (<c>IfMatch</c> differs, or the file is
    /// gone) or <see cref="FileStorageExistsError"/> (<c>IfNoneMatch: *</c> and the file exists); answers the new etag. Default: compare the
    /// etag, then write, under a per-path lock of this process.
    /// </summary>
    Task<string> WriteFileIfAsync(string path, byte[] content, WriteCondition condition, CancellationToken ct = default) => FileStorageDefaults.WriteFileIfAsync(this, path, content, condition, ct);

    /// <summary>
    /// Writes a file from a stream of exactly <paramref name="size"/> bytes without holding it in memory. Default: the stream is collected
    /// into a buffer and written with <see cref="UploadFileAsync"/>.
    /// </summary>
    Task WriteStreamAsync(string path, Stream content, long size, CancellationToken ct = default) => FileStorageDefaults.WriteStreamAsync(this, path, content, size, ct);

    /// <summary>
    /// Entries below <paramref name="root"/> whose name contains <paramref name="q"/> (case-insensitive), breadth first. Default: a bounded walk
    /// over <see cref="ListAsync"/> that never follows entries marked <see cref="FileEntry.Symlink"/>.
    /// </summary>
    Task<SearchResult> SearchAsync(string root, string q, SearchOptions options, CancellationToken ct = default) => FileStorageDefaults.SearchAsync(this, root, q, options, ct);
}
