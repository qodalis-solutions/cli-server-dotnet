namespace Qodalis.Server.Plugin.FileSystem.EfCore;

/// <summary>A value kept next to the files table (a row per key): today the <see cref="GenerationKey"/>.</summary>
public class FileMetaEntity
{
    /// <summary>The key of the generation row.</summary>
    public const string GenerationKey = "generation";

    /// <summary>Gets or sets the key.</summary>
    public string Key { get; set; } = "";

    /// <summary>Gets or sets the value.</summary>
    public string Value { get; set; } = "";
}
