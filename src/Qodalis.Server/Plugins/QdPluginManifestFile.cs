using System.Text.Json;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugins;

/// <summary>
/// The <c>qodalis.json</c> at the root of a server plugin's .nupkg: the same <c>qodalis</c> object a Node package has in its
/// <c>package.json</c>, limited to what the setup wizard reads (<c>order</c>, <c>config.entries</c>, <c>setup</c>). It is read from the
/// .nupkg at install, kept in the plugin's folder with the other files, and read from there afterwards (the plugin has never loaded
/// at that point, so its settings are not known any other way). A package without the file has no setup. This is the one seam the
/// wizard reads a plugin's manifest through.
/// </summary>
public static class QdPluginManifestFile
{
    /// <summary>The file's name, at the root of the package and of the plugin's folder.</summary>
    public const string FileName = "qodalis.json";

    /// <summary>The largest file read (bytes).</summary>
    public const int MaxBytes = 256 * 1024;

    /// <summary>
    /// The manifest in <paramref name="bytes"/>: null for a file that is too large, not JSON or not an object (<paramref name="onIgnored"/> says why, so the
    /// caller can log it). Never throws.
    /// </summary>
    public static JsonObject? Parse(ReadOnlySpan<byte> bytes, Action<string>? onIgnored = null)
    {
        if (bytes.Length > MaxBytes)
        {
            onIgnored?.Invoke($"{FileName} is larger than {MaxBytes / 1024} KiB");
            return null;
        }
        try
        {
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) bytes = bytes[3..];
            if (JsonNode.Parse(bytes, null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) is JsonObject o) return o;
            onIgnored?.Invoke($"{FileName} is not a JSON object");
        }
        catch (JsonException ex)
        {
            onIgnored?.Invoke($"{FileName} is not valid JSON: {ex.Message}");
        }
        return null;
    }

    /// <summary>The manifest in a plugin's folder, or null when there is none or it is unreadable.</summary>
    public static JsonObject? ReadFrom(string dir, Action<string>? onIgnored = null)
    {
        var path = Path.Combine(dir, FileName);
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length > MaxBytes)
            {
                onIgnored?.Invoke($"{FileName} is larger than {MaxBytes / 1024} KiB");
                return null;
            }
            return Parse(File.ReadAllBytes(path), onIgnored);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onIgnored?.Invoke($"{FileName} cannot be read: {ex.Message}");
            return null;
        }
    }

    /// <summary>The manifest's <c>order</c> (the load order a plugin declares), else <see cref="QdPluginOrder.Default"/>.</summary>
    public static int OrderOf(JsonObject? manifest) =>
        manifest?["order"] is JsonValue v && v.TryGetValue<double>(out var n) && double.IsFinite(n) ? (int)n : QdPluginOrder.Default;

    /// <summary>Reads the entry named <see cref="FileName"/> of a package (at its root) into memory: null when it has none or it is larger than the limit.</summary>
    public static byte[]? ReadFrom(System.IO.Compression.ZipArchive zip, Action<string>? onIgnored = null)
    {
        var entry = zip.GetEntry(FileName) ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals(FileName, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return null;
        if (entry.Length > MaxBytes)
        {
            onIgnored?.Invoke($"{FileName} is larger than {MaxBytes / 1024} KiB");
            return null;
        }
        using var stream = entry.Open();
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
