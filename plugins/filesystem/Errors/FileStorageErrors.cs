namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>
/// Thrown when a file or directory is not found at the specified path.
/// </summary>
public class FileStorageNotFoundError : Exception
{
    /// <summary>
    /// Gets the path that was not found.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Initializes a new instance with the path that could not be found.
    /// </summary>
    /// <param name="path">The path that does not exist.</param>
    public FileStorageNotFoundError(string path) : base($"Path not found: {path}") { Path = path; }
}

/// <summary>
/// Thrown when access to a path is denied due to permission or validation restrictions.
/// </summary>
public class FileStoragePermissionError : Exception
{
    /// <summary>
    /// Gets the path for which access was denied.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Initializes a new instance with the path that was denied access.
    /// </summary>
    /// <param name="path">The path that triggered the permission error.</param>
    public FileStoragePermissionError(string path) : base($"Access denied: {path}") { Path = path; }

    /// <summary>Initializes a new instance with its own message.</summary>
    protected FileStoragePermissionError(string path, string message) : base(message) { Path = path; }
}

/// <summary>Thrown by a storage whose settings are not set yet (a plugin that needs configuration).</summary>
public class FileStorageNotConfiguredError(string path, string storage)
    : FileStoragePermissionError(path, $"the {storage} storage needs configuration");

/// <summary>Thrown by a read-only storage on a write.</summary>
public class FileStorageReadOnlyError(string path) : FileStoragePermissionError(path, $"read-only storage: {path}");

/// <summary>
/// Thrown when attempting to create a file or directory at a path that already exists.
/// </summary>
public class FileStorageExistsError : Exception
{
    /// <summary>
    /// Gets the path that already exists.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Initializes a new instance with the path that already exists.
    /// </summary>
    /// <param name="path">The conflicting path.</param>
    public FileStorageExistsError(string path) : base($"Path already exists: {path}") { Path = path; }
}

/// <summary>
/// Thrown when a directory operation is performed on a path that is not a directory.
/// </summary>
public class FileStorageNotADirectoryError : Exception
{
    /// <summary>
    /// Gets the path that is not a directory.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Initializes a new instance with the path that is not a directory.
    /// </summary>
    /// <param name="path">The path that is not a directory.</param>
    public FileStorageNotADirectoryError(string path) : base($"Not a directory: {path}") { Path = path; }
}

/// <summary>
/// Thrown when a file operation is performed on a path that is a directory.
/// </summary>
public class FileStorageIsADirectoryError : Exception
{
    /// <summary>
    /// Gets the path that is a directory.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Initializes a new instance with the path that is a directory.
    /// </summary>
    /// <param name="path">The path that is a directory.</param>
    public FileStorageIsADirectoryError(string path) : base($"Is a directory: {path}") { Path = path; }
}

/// <summary>
/// Thrown by <see cref="IFileStorageProvider.WriteFileIfAsync"/> when <c>IfMatch</c> differs from the current etag or the file is gone
/// (412 <c>conflict</c> from the API).
/// </summary>
public class FileStorageWriteConflictError : Exception
{
    /// <summary>The path that changed.</summary>
    public string Path { get; }

    /// <summary>The current etag; null when the file is gone.</summary>
    public string? Etag { get; }

    /// <summary>Initializes a new instance.</summary>
    public FileStorageWriteConflictError(string path, string? etag) : base($"The file changed or is gone: {path}")
    {
        Path = path;
        Etag = etag;
    }
}

/// <summary>
/// Thrown when the underlying storage refuses a name as too long (an OS file system keeps its own limit, 255 bytes on Linux, even though the API
/// allows 255 code points). The API answers 400 <c>invalid_name</c>.
/// </summary>
public class FileStorageNameTooLongError : Exception
{
    /// <summary>Gets the path whose name is too long.</summary>
    public string Path { get; }

    /// <summary>Initializes a new instance with the path whose name the storage does not take.</summary>
    /// <param name="path">The path with the too long name.</param>
    public FileStorageNameTooLongError(string path) : base("Invalid name: the storage does not take a name this long") { Path = path; }
}
