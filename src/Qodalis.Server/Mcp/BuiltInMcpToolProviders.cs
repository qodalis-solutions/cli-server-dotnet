using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Security;
using Qodalis.Server.Services;

namespace Qodalis.Server.Mcp;

/// <summary>Shared JSON helpers of the built-in providers.</summary>
internal static class McpJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Compact output with the same (relaxed) escaping, for JSON-RPC messages.</summary>
    public static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web)
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static JsonObject? ToObject(object? value) =>
        value == null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), Options) as JsonObject;

    public static string Pretty(JsonNode? node) => node?.ToJsonString(Options) ?? "null";
}

/// <summary>
/// Filesystem tools (only when the filesystem API is enabled with <c>AddFileSystem()</c>): <c>fs_list</c>,
/// <c>fs_stat</c>, <c>fs_read</c> (<c>files:read</c>), <c>fs_write</c>, <c>fs_mkdir</c>, <c>fs_delete</c>
/// (<c>files:write</c>). They use the same <see cref="IFileStorageProvider"/> as <c>/api/qd/fs</c>, so its
/// allowed-paths restrictions apply.
/// </summary>
public sealed class FileSystemMcpToolProvider : IMcpToolProvider
{
    /// <summary>Default <c>maxBytes</c> of <c>fs_read</c>.</summary>
    public const int DefaultMaxReadBytes = 262144;

    private readonly IFileStorageProvider _storage;
    private readonly bool _enabled;

    public FileSystemMcpToolProvider(IFileStorageProvider storage, bool enabled)
    {
        _storage = storage;
        _enabled = enabled;
    }

    public string? Feature => "filesystem";

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        if (!_enabled) return Task.FromResult<IReadOnlyList<McpToolDefinition>>([]);

        var path = McpSchema.Property("string", "Path of the file or directory");
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "fs_list",
                Description = "List the entries of a directory on the server's file system",
                InputSchema = McpSchema.Object(new JsonObject { ["path"] = path.DeepClone() }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = ListAsync,
            },
            new()
            {
                Name = "fs_stat",
                Description = "Show metadata (type, size, timestamps) of a file or directory",
                InputSchema = McpSchema.Object(new JsonObject { ["path"] = path.DeepClone() }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = StatAsync,
            },
            new()
            {
                Name = "fs_read",
                Description = "Read a UTF-8 text file (at most maxBytes bytes)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["path"] = path.DeepClone(),
                    ["maxBytes"] = McpSchema.Property("integer", "Maximum number of bytes to read", DefaultMaxReadBytes),
                }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = ReadAsync,
            },
            new()
            {
                Name = "fs_write",
                Description = "Create or overwrite a text file",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["path"] = path.DeepClone(),
                    ["content"] = McpSchema.Property("string", "Text content"),
                }, "path", "content"),
                RequiredPermissions = [QdRoutePolicy.FilesWrite],
                CallAsync = WriteAsync,
            },
            new()
            {
                Name = "fs_mkdir",
                Description = "Create a directory (and missing parents)",
                InputSchema = McpSchema.Object(new JsonObject { ["path"] = path.DeepClone() }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesWrite],
                CallAsync = MkdirAsync,
            },
            new()
            {
                Name = "fs_delete",
                Description = "Delete a file or directory (directories with contents need recursive: true)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["path"] = path.DeepClone(),
                    ["recursive"] = McpSchema.Property("boolean", "Delete directories with their contents", false),
                }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesWrite],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = DeleteAsync,
            },
        ];
        return Task.FromResult(tools);
    }

    private async Task<McpToolResult> ListAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        var path = McpSchema.GetString(args, "path")!;
        var entries = await _storage.ListAsync(path, ct);
        var text = entries.Count == 0
            ? "(empty directory)"
            : string.Join('\n', entries.Select(e => e.Type == "directory" ? $"{e.Name}/" : $"{e.Name} ({e.Size} bytes)"));
        return McpToolResult.Ok(text, new JsonObject
        {
            ["path"] = path,
            ["entries"] = JsonSerializer.SerializeToNode(entries, McpJson.Options),
        });
    }

    private async Task<McpToolResult> StatAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        var stat = await _storage.StatAsync(McpSchema.GetString(args, "path")!, ct);
        var structured = McpJson.ToObject(stat)!;
        var text = string.Join('\n', structured.Where(kv => kv.Value != null).Select(kv => $"{kv.Key}: {kv.Value}"));
        return McpToolResult.Ok(text, structured);
    }

    private async Task<McpToolResult> ReadAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        var path = McpSchema.GetString(args, "path")!;
        var maxBytes = (int)Math.Clamp(McpSchema.GetInt64(args, "maxBytes") ?? DefaultMaxReadBytes, 1, int.MaxValue);

        var stat = await _storage.StatAsync(path, ct);
        if (stat.Type == "directory") return McpToolResult.Error($"{path} is a directory");

        await using var stream = await _storage.GetDownloadStreamAsync(path, ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        var truncated = false;
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            var take = (int)Math.Min(read, maxBytes - buffer.Length);
            buffer.Write(chunk, 0, take);
            if (buffer.Length >= maxBytes)
            {
                truncated = take < read || stream.ReadByte() >= 0;
                break;
            }
        }

        var bytes = buffer.ToArray();
        var total = Math.Max(stat.Size, bytes.Length);
        if (!TryDecodeText(bytes, truncated, out var text))
            return McpToolResult.Error($"binary file, {total} bytes");
        if (truncated)
            text += $"\n[truncated: {bytes.Length} of {total} bytes]";
        return McpToolResult.Ok(text);
    }

    /// <summary>Strict UTF-8 decode; no NUL bytes. A multi-byte sequence cut by truncation is dropped.</summary>
    private static bool TryDecodeText(byte[] bytes, bool truncated, out string text)
    {
        text = string.Empty;
        if (Array.IndexOf(bytes, (byte)0) >= 0) return false;
        var length = bytes.Length;
        if (truncated)
        {
            // Drop an incomplete trailing UTF-8 sequence (at most 3 continuation bytes).
            var i = length - 1;
            var continuation = 0;
            while (i >= 0 && continuation < 3 && (bytes[i] & 0xC0) == 0x80) { i--; continuation++; }
            if (i >= 0 && bytes[i] >= 0xC0)
            {
                var needed = bytes[i] >= 0xF0 ? 3 : bytes[i] >= 0xE0 ? 2 : 1;
                if (continuation < needed) length = i;
            }
        }
        try
        {
            text = new UTF8Encoding(false, true).GetString(bytes, 0, length);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private async Task<McpToolResult> WriteAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        var path = McpSchema.GetString(args, "path")!;
        var content = McpSchema.GetString(args, "content")!;
        await _storage.WriteFileAsync(path, content, ct);
        return McpToolResult.Ok($"Wrote {Encoding.UTF8.GetByteCount(content)} bytes to {path}");
    }

    private async Task<McpToolResult> MkdirAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        var path = McpSchema.GetString(args, "path")!;
        if (await _storage.ExistsAsync(path, ct)) return McpToolResult.Ok($"Directory already exists: {path}");
        await _storage.MkdirAsync(path, recursive: true, ct);
        return McpToolResult.Ok($"Created directory {path}");
    }

    private async Task<McpToolResult> DeleteAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        var path = McpSchema.GetString(args, "path")!;
        var recursive = McpSchema.GetBoolean(args, "recursive") ?? false;
        var stat = await _storage.StatAsync(path, ct);
        await _storage.RemoveAsync(path, recursive, ct);
        return McpToolResult.Ok($"Deleted {stat.Type} {path}");
    }
}
