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
}
