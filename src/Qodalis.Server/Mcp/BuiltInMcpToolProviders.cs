using Microsoft.Extensions.Logging;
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
/// Filesystem tools (only when the filesystem API is enabled with <c>AddFileSystem()</c>): <c>fs_list</c>, <c>fs_stat</c>, <c>fs_read</c>, <c>fs_search</c>,
/// <c>fs_usage</c> (<c>files:read</c>), <c>fs_write</c>, <c>fs_mkdir</c>, <c>fs_delete</c>, <c>fs_rename</c>, <c>fs_move</c>, <c>fs_copy</c> (<c>files:write</c>).
/// They go through the <see cref="Qodalis.Server.FileSystem.FileService"/> of <c>/api/qd/fs</c> (same storage, path rules, name rules, limits and
/// usage guard); a storage failure answers its generic text, the detail is logged.
/// </summary>
public sealed class FileSystemMcpToolProvider : IMcpToolProvider
{
    /// <summary>Default <c>maxBytes</c> of <c>fs_read</c>.</summary>
    public const int DefaultMaxReadBytes = 262144;

    private readonly Qodalis.Server.FileSystem.FileService? _files;
    private readonly bool _enabled;
    private readonly Microsoft.Extensions.Logging.ILogger? _logger;

    /// <summary>Initializes a new instance; <paramref name="files"/> is the service of the filesystem API (null: no tools).</summary>
    public FileSystemMcpToolProvider(Qodalis.Server.FileSystem.FileService? files, bool enabled, Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        _files = files;
        _enabled = enabled && files != null;
        _logger = logger;
    }

    private Qodalis.Server.FileSystem.FileService Files => _files!;

    private IFileStorageProvider _storage => Files.Provider;

    public string? Feature => "filesystem";

    /// <summary>Runs a tool; a failure is an error result (the generic text of a 500, never the storage's own).</summary>
    private async Task<McpToolResult> RunAsync(Func<Task<McpToolResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var info = Qodalis.Server.FileSystem.FsErrorInfo.Of(ex);
            if (info.Status >= 500) _logger?.LogError("MCP filesystem tool failed: {Failure}", info.Detail);
            return McpToolResult.Error(info.Message, info.Code);
        }
    }

    /// <summary>A batch answer: the per-item results, an error when none worked.</summary>
    private static McpToolResult BatchResult(Qodalis.Server.FileSystem.FsBatchOutcome outcome, string verb)
    {
        var failed = outcome.Results.Count(r => r.Error != null);
        var text = string.Join('\n', outcome.Results.Select(r => r.Error != null ? $"{r.From}: {r.Error} ({r.Code})" : $"{r.From} -> {r.Path}"));
        if (failed == outcome.Results.Count) return McpToolResult.Error(text);
        return McpToolResult.Ok($"{verb} {outcome.Results.Count - failed} of {outcome.Results.Count}\n{text}",
            new JsonObject { ["results"] = JsonSerializer.SerializeToNode(outcome.Results, McpJson.Options) });
    }

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        if (!_enabled) return Task.FromResult<IReadOnlyList<McpToolDefinition>>([]);

        var path = McpSchema.Property("string", "File or directory path");
        JsonObject Paths(string description) => McpSchema.Property("array", description);
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "fs_list",
                Description = "List the entries of a directory",
                InputSchema = McpSchema.Object(new JsonObject { ["path"] = path.DeepClone() }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, _, ct) => RunAsync(() => ListAsync(args, ct)),
            },
            new()
            {
                Name = "fs_stat",
                Description = "Metadata of a file or directory",
                InputSchema = McpSchema.Object(new JsonObject { ["path"] = path.DeepClone() }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, _, ct) => RunAsync(() => StatAsync(args, ct)),
            },
            new()
            {
                Name = "fs_read",
                Description = "Read a UTF-8 text file (at most maxBytes bytes)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["path"] = path.DeepClone(),
                    ["maxBytes"] = McpSchema.Property("integer", "Maximum bytes to read", DefaultMaxReadBytes),
                }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, _, ct) => RunAsync(() => ReadAsync(args, ct)),
            },
            new()
            {
                Name = "fs_search",
                Description = "Find files and directories by name (case-insensitive part of the name) below a directory; stops at the server limits (truncated)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["path"] = McpSchema.Property("string", "Directory to search below"),
                    ["q"] = McpSchema.Property("string", "Part of the name"),
                    ["limit"] = McpSchema.Property("integer", "Most results returned", 100),
                }, "path", "q"),
                RequiredPermissions = [QdRoutePolicy.FilesRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, _, ct) => RunAsync(() => SearchAsync(args, ct)),
            },
            new()
            {
                Name = "fs_usage",
                Description = "Where files are used by other plugins (a site, ...); a directory answers for the files below it",
                InputSchema = McpSchema.Object(new JsonObject { ["paths"] = Paths("File or directory paths") }, "paths"),
                RequiredPermissions = [QdRoutePolicy.FilesRead],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, _, ct) => RunAsync(() => UsageAsync(args, ct)),
            },
            new()
            {
                Name = "fs_write",
                Description = "Create or overwrite a text file. Without ifMatch and createOnly the file is overwritten; with ifMatch (the etag you read) it is written only if unchanged, with createOnly only if it does not exist",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["path"] = path.DeepClone(),
                    ["content"] = McpSchema.Property("string", "UTF-8 file content"),
                    ["ifMatch"] = McpSchema.Property("string", "The etag of the file as you read it: refuse (conflict) when it changed"),
                    ["createOnly"] = McpSchema.Property("boolean", "Refuse (exists) when the file already exists", false),
                }, "path", "content"),
                RequiredPermissions = [QdRoutePolicy.FilesWrite],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = (args, _, ct) => RunAsync(() => WriteAsync(args, ct)),
            },
            new()
            {
                Name = "fs_mkdir",
                Description = "Create a directory (and missing parents)",
                InputSchema = McpSchema.Object(new JsonObject { ["path"] = path.DeepClone() }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesWrite],
                CallAsync = (args, _, ct) => RunAsync(() => MkdirAsync(args, ct)),
            },
            new()
            {
                Name = "fs_delete",
                Description = "Delete a file or directory (recursive for non-empty directories)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["path"] = path.DeepClone(),
                    ["recursive"] = McpSchema.Property("boolean", "Delete non-empty directories", false),
                    ["force"] = McpSchema.Property("boolean", "Delete even a file that is used elsewhere (a site, ...)", false),
                }, "path"),
                RequiredPermissions = [QdRoutePolicy.FilesWrite],
                Annotations = McpToolAnnotations.Destructive,
                CallAsync = (args, _, ct) => RunAsync(() => DeleteAsync(args, ct)),
            },
            new()
            {
                Name = "fs_rename",
                Description = "Rename a file or directory inside its folder (the name has no slash); fails when the name is taken",
                InputSchema = McpSchema.Object(new JsonObject { ["path"] = path.DeepClone(), ["name"] = McpSchema.Property("string", "The new name") }, "path", "name"),
                RequiredPermissions = [QdRoutePolicy.FilesWrite],
                CallAsync = (args, _, ct) => RunAsync(() => RenameAsync(args, ct)),
            },
            new()
            {
                Name = "fs_move",
                Description = "Move files or directories into a directory (per item results; a name clash fails unless overwrite)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["from"] = Paths("Paths to move"),
                    ["to"] = McpSchema.Property("string", "Destination directory"),
                    ["overwrite"] = McpSchema.Property("boolean", "Replace what is at the destination", false),
                }, "from", "to"),
                RequiredPermissions = [QdRoutePolicy.FilesWrite],
                ClassifyAsync = OverwriteClassAsync,
                CallAsync = (args, _, ct) => RunAsync(async () => BatchResult(await Files.MoveAsync(StringList(args, "from"), McpSchema.GetString(args, "to")!, McpSchema.GetBoolean(args, "overwrite") ?? false, ct), "Moved")),
            },
            new()
            {
                Name = "fs_copy",
                Description = "Copy files or directories into a directory (per item results; a name clash gets \" (2)\" before the extension unless overwrite)",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["from"] = Paths("Paths to copy"),
                    ["to"] = McpSchema.Property("string", "Destination directory"),
                    ["overwrite"] = McpSchema.Property("boolean", "Replace what is at the destination", false),
                }, "from", "to"),
                RequiredPermissions = [QdRoutePolicy.FilesWrite],
                ClassifyAsync = OverwriteClassAsync,
                CallAsync = (args, _, ct) => RunAsync(async () => BatchResult(await Files.CopyAsync(StringList(args, "from"), McpSchema.GetString(args, "to")!, McpSchema.GetBoolean(args, "overwrite") ?? false, ct), "Copied")),
            },
        ];
        return Task.FromResult(tools);
    }

    /// <summary>A move or a copy that replaces what is at the destination destroys it: <c>destructive</c> (never covered by a conversation grant); otherwise <c>change</c>.</summary>
    private static Task<Qodalis.Server.Tools.QdToolClass> OverwriteClassAsync(JsonObject args, McpToolContext _, CancellationToken __) =>
        Task.FromResult(McpSchema.GetBoolean(args, "overwrite") == true ? Qodalis.Server.Tools.QdToolClass.Destructive : Qodalis.Server.Tools.QdToolClass.Change);

    private static List<string> StringList(JsonObject args, string key) =>
        args[key] is JsonArray array ? [.. array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "")] : [];

    private async Task<McpToolResult> ListAsync(JsonObject args, CancellationToken ct)
    {
        var path = McpSchema.GetString(args, "path")!;
        var entries = await Files.ListAsync(path, ct: ct);
        var text = entries.Count == 0
            ? "(empty directory)"
            : string.Join('\n', entries.Select(e => $"{(e.Type == "directory" ? "d" : "-")} {e.Size}\t{e.Modified}\t{e.Name}"));
        return McpToolResult.Ok(text, new JsonObject
        {
            ["path"] = path,
            ["entries"] = JsonSerializer.SerializeToNode(entries, McpJson.Options),
        });
    }

    private async Task<McpToolResult> StatAsync(JsonObject args, CancellationToken ct)
    {
        var stat = await Files.StatAsync(McpSchema.GetString(args, "path")!, ct);
        var structured = McpJson.ToObject(stat)!;
        var text = string.Join('\n', structured.Where(kv => kv.Value != null).Select(kv => $"{kv.Key}: {kv.Value}"));
        return McpToolResult.Ok(text, structured);
    }

    private async Task<McpToolResult> ReadAsync(JsonObject args, CancellationToken ct)
    {
        var path = Qodalis.Server.FileSystem.FsPaths.Canonical(McpSchema.GetString(args, "path"));
        var maxBytes = (int)Math.Clamp(McpSchema.GetInt64(args, "maxBytes") ?? DefaultMaxReadBytes, 1, int.MaxValue);
        if ((McpSchema.GetInt64(args, "maxBytes") ?? DefaultMaxReadBytes) < 1) return McpToolResult.Error("maxBytes must be at least 1");

        var stat = await Files.StatAsync(path, ct);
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

    private async Task<McpToolResult> SearchAsync(JsonObject args, CancellationToken ct)
    {
        var found = await Files.SearchAsync(McpSchema.GetString(args, "path")!, McpSchema.GetString(args, "q"), ct);
        var limit = (int)Math.Clamp(McpSchema.GetInt64(args, "limit") ?? 100, 1, 1000);
        var items = found.Items.Take(limit).ToList();
        var text = string.Join('\n', items.Select(e => $"{((string?)e["type"] == "directory" ? "d" : "-")} {e["size"]}\t{e["path"]}"));
        return McpToolResult.Ok(text.Length == 0 ? "No match" : text, new JsonObject
        {
            ["items"] = JsonSerializer.SerializeToNode(items, McpJson.Options),
            ["total"] = found.Items.Count,
            ["truncated"] = found.Truncated || found.Items.Count > limit,
        });
    }

    private async Task<McpToolResult> UsageAsync(JsonObject args, CancellationToken ct)
    {
        var (items, warning) = await Files.UsagesAsync(StringList(args, "paths"), ct);
        var text = string.Join('\n', items.Select(i => $"{i.Path}: {(i.Usages.Count == 0 ? "not used" : string.Join("; ", i.Usages.Select(u => u.Label)))}"));
        var structured = new JsonObject { ["items"] = JsonSerializer.SerializeToNode(items, McpJson.Options) };
        if (warning != null) structured["warning"] = warning;
        return McpToolResult.Ok(text, structured);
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

    private async Task<McpToolResult> WriteAsync(JsonObject args, CancellationToken ct)
    {
        var path = McpSchema.GetString(args, "path")!;
        var content = McpSchema.GetString(args, "content")!;
        var result = await Files.WriteAsync(path, Encoding.UTF8.GetBytes(content), new Qodalis.Server.FileSystem.FsWritePrecondition
        {
            IfMatch = McpSchema.GetString(args, "ifMatch"),
            IfNoneMatch = McpSchema.GetBoolean(args, "createOnly") == true ? "*" : null,
            Unconditional = true,
        }, ct);
        return McpToolResult.Ok($"Wrote {result.Size} bytes to {path}", new JsonObject { ["path"] = path, ["bytes"] = result.Size, ["etag"] = result.Etag });
    }

    private async Task<McpToolResult> MkdirAsync(JsonObject args, CancellationToken ct)
    {
        var path = McpSchema.GetString(args, "path")!;
        await Files.MkdirAsync(path, ct);
        return McpToolResult.Ok($"Created {path}", new JsonObject { ["path"] = path });
    }

    private async Task<McpToolResult> DeleteAsync(JsonObject args, CancellationToken ct)
    {
        var path = McpSchema.GetString(args, "path")!;
        await Files.RemoveAsync(path, McpSchema.GetBoolean(args, "recursive") ?? false, McpSchema.GetBoolean(args, "force") ?? false, ct);
        return McpToolResult.Ok($"Deleted {path}", new JsonObject { ["deleted"] = path });
    }

    private async Task<McpToolResult> RenameAsync(JsonObject args, CancellationToken ct)
    {
        var (renamed, warning) = await Files.RenameAsync(McpSchema.GetString(args, "path")!, McpSchema.GetString(args, "name"), ct);
        var structured = new JsonObject { ["path"] = renamed };
        if (warning != null) structured["warning"] = warning;
        return McpToolResult.Ok($"Renamed to {renamed}", structured);
    }
}
