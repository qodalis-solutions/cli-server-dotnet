namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>
/// Configuration options for the file system plugin, including provider selection and path restrictions.
/// </summary>
public class FileSystemOptions
{
    /// <summary>
    /// Gets or sets the list of allowed filesystem paths for path validation and access control.
    /// </summary>
    public List<string> AllowedPaths { get; set; } = [];

    /// <summary>
    /// Paths never served, even below an allowed one (the server adds its data directory: installed plugins, their
    /// file manifests and the plugins' settings).
    /// </summary>
    public List<string> DeniedPaths { get; set; } = [];

    /// <summary>
    /// Gets or sets the file storage provider to use for file operations.
    /// </summary>
    public IFileStorageProvider? Provider { get; set; }

    // ----- Limits of the filesystem API. Read on every request, so the filesystem config provider can change them at runtime.

    /// <summary>Largest file accepted by <c>POST /upload</c> and <c>PUT /write</c>, in bytes (default 100 MiB); larger: 413 <c>too_large</c>.</summary>
    public long MaxUploadBytes { get; set; } = DefaultMaxUploadBytes;

    /// <summary>Largest text file <c>GET /cat</c> answers, in bytes (default 2 MiB); larger: 413 <c>too_large</c>.</summary>
    public long MaxTextBytes { get; set; } = DefaultMaxTextBytes;

    /// <summary>Most <c>file</c> parts in one <c>POST /upload</c> (default 50).</summary>
    public int MaxUploadFiles { get; set; } = DefaultMaxUploadFiles;

    /// <summary>Largest <c>POST /upload</c> request, all its files together, in bytes (default 1 GiB), counted on the bytes while they stream.</summary>
    public long MaxUploadTotalBytes { get; set; } = DefaultMaxUploadTotalBytes;

    /// <summary>Most entries (files and folders) of one zip (default 10 000); more: 413 <c>too_large</c>, before the first byte.</summary>
    public int MaxZipEntries { get; set; } = DefaultMaxZipEntries;

    /// <summary>Most bytes of one zip (default 1 GiB); more: 413 <c>too_large</c>, before the first byte.</summary>
    public long MaxZipBytes { get; set; } = DefaultMaxZipBytes;

    /// <summary>Most entries one search looks at (default 20 000); then it stops with <c>truncated: true</c>.</summary>
    public int MaxVisited { get; set; } = DefaultMaxVisited;

    /// <summary>Longest search, in milliseconds (default 5000); then it stops with <c>truncated: true</c>.</summary>
    public int SearchTimeoutMs { get; set; } = DefaultSearchTimeoutMs;

    /// <summary>Default of <see cref="MaxUploadBytes"/>: 100 MiB.</summary>
    public const long DefaultMaxUploadBytes = 100L * 1024 * 1024;
    /// <summary>Default of <see cref="MaxTextBytes"/>: 2 MiB.</summary>
    public const long DefaultMaxTextBytes = 2L * 1024 * 1024;
    /// <summary>Default of <see cref="MaxUploadFiles"/>.</summary>
    public const int DefaultMaxUploadFiles = 50;
    /// <summary>Default of <see cref="MaxUploadTotalBytes"/>: 1 GiB.</summary>
    public const long DefaultMaxUploadTotalBytes = 1024L * 1024 * 1024;
    /// <summary>Default of <see cref="MaxZipEntries"/>.</summary>
    public const int DefaultMaxZipEntries = 10_000;
    /// <summary>Default of <see cref="MaxZipBytes"/>: 1 GiB.</summary>
    public const long DefaultMaxZipBytes = 1024L * 1024 * 1024;
    /// <summary>Default of <see cref="MaxVisited"/>.</summary>
    public const int DefaultMaxVisited = 20_000;
    /// <summary>Default of <see cref="SearchTimeoutMs"/>.</summary>
    public const int DefaultSearchTimeoutMs = 5_000;
}
