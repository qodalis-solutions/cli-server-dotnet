using System.Text.Json.Serialization;

namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>
/// Represents a file or directory entry returned by a directory listing.
/// </summary>
public class FileEntry
{
    /// <summary>
    /// Gets or sets the name of the file or directory.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Gets or sets the entry type ("file" or "directory").
    /// </summary>
    public string Type { get; set; } = "file";

    /// <summary>
    /// Gets or sets the size in bytes (0 for directories).
    /// </summary>
    public long Size { get; set; }

    /// <summary>
    /// Gets or sets the last modification timestamp in ISO 8601 format.
    /// </summary>
    public string Modified { get; set; } = "";

    /// <summary>
    /// Gets or sets the file permissions string, if available.
    /// </summary>
    public string? Permissions { get; set; }

    /// <summary>
    /// Files only: an opaque token that changes whenever the content changes (see <see cref="IFileStorageProvider.EtagAsync"/>).
    /// The API fills it with the default rule when the storage leaves it out.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Etag { get; set; }

    /// <summary>Files only: the media type from the file name (<see cref="FileMime.Of"/>); filled by the API.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mime { get; set; }

    /// <summary>True for a symbolic link (OS storage): zip and search never follow it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Symlink { get; set; }
}
