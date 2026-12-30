namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>A top-level folder of a storage (<c>GET /api/qd/fs/roots</c>).</summary>
public sealed class FileRoot
{
    /// <summary>The path of the folder.</summary>
    public string Path { get; set; } = "/";

    /// <summary>A name for people (the last segment of the path).</summary>
    public string Name { get; set; } = "/";

    /// <summary>False when the storage only reads.</summary>
    public bool Writable { get; set; } = true;
}

/// <summary>The precondition of <see cref="IFileStorageProvider.WriteFileIfAsync"/>. Values are etags without quotes; <see cref="IfNoneMatch"/> may be <c>*</c>.</summary>
public sealed class WriteCondition
{
    /// <summary>The file must exist and have this etag.</summary>
    public string? IfMatch { get; set; }

    /// <summary><c>*</c>: the file must not exist.</summary>
    public string? IfNoneMatch { get; set; }
}

/// <summary>The limits of <see cref="IFileStorageProvider.SearchAsync"/>.</summary>
public sealed class SearchOptions
{
    /// <summary>The most hits returned (the walk stops, the result is truncated).</summary>
    public int Limit { get; set; } = 10_000;

    /// <summary>The most entries looked at.</summary>
    public int MaxVisited { get; set; } = 20_000;

    /// <summary>The longest walk, in milliseconds (0 or less: none).</summary>
    public int TimeoutMs { get; set; }
}

/// <summary>A match of a search: the entry and its full path.</summary>
public sealed class SearchHit(string path, FileEntry entry)
{
    /// <summary>The full path of the match.</summary>
    public string Path { get; } = path;

    /// <summary>The entry (a file with its etag and media type, or a folder).</summary>
    public FileEntry Entry { get; } = entry;
}

/// <summary>The result of <see cref="IFileStorageProvider.SearchAsync"/>.</summary>
public sealed class SearchResult
{
    /// <summary>The matches (files and folders), in walk order.</summary>
    public List<SearchHit> Items { get; set; } = [];

    /// <summary>True when the walk stopped at a limit.</summary>
    public bool Truncated { get; set; }
}
