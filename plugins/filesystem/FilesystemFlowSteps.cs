using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.FileSystem;

/// <summary>
/// The flow steps <c>filesystem.read</c> and <c>filesystem.write</c>, shared with the flows plugin as an <see cref="IFlowStepProvider"/> (this plugin does not reference flows):
/// they go through the server's file storage, so its own path rules (allowed folders, read-only storage) apply as for the API. The flow must grant <c>files:read</c> /
/// <c>files:write</c>.
/// </summary>
/// <param name="storage">The file storage.</param>
/// <param name="writer">
/// Writes through the server's file service (name rules, canonical paths, usage hooks): path, bytes, overwrite. Without it the step writes straight
/// to the storage (the storage's own path rules only).
/// </param>
/// <param name="canonical">
/// The path of a read as the file service takes it (<c>.</c> and <c>..</c> refused on every storage); it throws a <see cref="FlowStepException"/> for a path it refuses.
/// Without it the read passes the path to the storage as it is.
/// </param>
public sealed class FilesystemFlowSteps(Func<IFileStorageProvider> storage, Func<string, byte[], bool, CancellationToken, Task>? writer = null, Func<string, string>? canonical = null) : IFlowStepProvider
{
    /// <summary>The most a <c>filesystem.read</c> returns.</summary>
    public const int MaxReadBytes = 1024 * 1024;

    /// <summary>The most a <c>filesystem.write</c> writes.</summary>
    public const int MaxWriteBytes = 10 * 1024 * 1024;

    private const string ReadPermission = "files:read", WritePermission = "files:write";

    public string PluginId => "filesystem";

    public IEnumerable<FlowStepType> Steps => [Read, Write];

    private static JsonObject Str(string title, string? description = null, params (string Key, JsonNode? Value)[] more)
    {
        var o = new JsonObject { ["type"] = "string", ["title"] = title };
        if (description != null) o["description"] = description;
        foreach (var (k, v) in more) o[k] = v;
        return o;
    }

    private static JsonArray Encodings => new("utf8", "base64");

    private FlowStepType Read => new()
    {
        Type = "filesystem.read",
        Title = "Read a file",
        Group = "Files",
        Icon = "📄",
        Description = "Reads a file of the server's file storage (at most 1 MB). The storage's own path rules apply.",
        Ports = ["out"],
        RequiredPermissions = [ReadPermission],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = Str("Path"),
                ["encoding"] = Str("Encoding", "base64 for binary files", ("enum", Encodings), ("default", "utf8")),
            },
            ["required"] = new JsonArray("path"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["content"] = new JsonObject { ["type"] = "string" }, ["size"] = new JsonObject { ["type"] = "integer" } } },
        Execute = ReadAsync,
    };

    private FlowStepType Write => new()
    {
        Type = "filesystem.write",
        Title = "Write a file",
        Group = "Files",
        Icon = "💾",
        Description = "Writes a file of the server's file storage; an existing file is kept unless `overwrite` is on. The storage's own path rules apply.",
        Ports = ["out"],
        RequiredPermissions = [WritePermission],
        ConfigSchema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["path"] = Str("Path"),
                ["content"] = Str("Content", null, ("format", "multiline")),
                ["encoding"] = Str("Encoding", "base64 when the content is binary data written as text", ("enum", Encodings), ("default", "utf8")),
                ["overwrite"] = new JsonObject { ["type"] = "boolean", ["title"] = "Overwrite", ["default"] = false },
            },
            ["required"] = new JsonArray("path", "content"),
        },
        OutputSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject { ["size"] = new JsonObject { ["type"] = "integer" } } },
        Execute = WriteAsync,
    };

    private static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        var other => other.ToJsonString(),
    };

    private static bool IsBase64(JsonNode? value)
    {
        var text = Text(value);
        if (text is "" or "utf8") return false;
        if (text == "base64") return true;
        throw new FlowStepException("config_error", "encoding must be utf8 or base64");
    }

    private static void Needs(FlowStepContext ctx, string permission)
    {
        if (!ctx.Caller.Can(permission)) throw new FlowStepException("permission_denied", $"needs {permission}");
    }

    /// <summary>
    /// A storage failure as a step failure: the provider's path rules (outside the allowed folders, read-only storage) are <c>permission_denied</c>. The provider's own errors name only the path
    /// the flow gave; anything else (a database error, a system error with absolute paths) is not shown: the step says the storage failed.
    /// </summary>
    private static FlowStepException Failure(Exception ex) => ex switch
    {
        FileStoragePermissionError => new FlowStepException("permission_denied", ex.Message),
        FileStorageNotFoundError or FileNotFoundException or DirectoryNotFoundException => new FlowStepException("step_error", ex.Message, new JsonObject { ["code"] = "not_found" }),
        UnauthorizedAccessException => new FlowStepException("permission_denied", "access denied"),
        FileStorageExistsError or FileStorageNotADirectoryError or FileStorageIsADirectoryError or FileStorageWriteConflictError => new FlowStepException("step_error", ex.Message),
        _ => new FlowStepException("step_error", "the file storage could not complete the request"),
    };

    private async Task<FlowStepResult> ReadAsync(FlowStepContext ctx, CancellationToken ct)
    {
        Needs(ctx, ReadPermission);
        var path = Text(ctx.Config["path"]);
        if (canonical != null) path = canonical(path);
        var base64 = IsBase64(ctx.Config["encoding"]);
        try
        {
            var files = storage();
            var stat = await files.StatAsync(path, ct);
            if (stat.Type == "directory") throw new FlowStepException("config_error", $"{path} is a directory");
            if (stat.Size > MaxReadBytes) throw new FlowStepException("step_error", $"the file is {stat.Size} bytes: at most {MaxReadBytes} can be read");
            await using var stream = await files.GetDownloadStreamAsync(path, ct);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            var bytes = buffer.ToArray();
            return FlowStepResult.Next("out", new JsonObject
            {
                ["content"] = base64 ? Convert.ToBase64String(bytes) : Encoding.UTF8.GetString(bytes),
                ["size"] = bytes.Length,
            });
        }
        catch (Exception ex) when (ex is not (FlowStepException or OperationCanceledException))
        {
            throw Failure(ex);
        }
    }

    private async Task<FlowStepResult> WriteAsync(FlowStepContext ctx, CancellationToken ct)
    {
        Needs(ctx, WritePermission);
        var path = Text(ctx.Config["path"]);
        var base64 = IsBase64(ctx.Config["encoding"]);
        byte[] bytes;
        try
        {
            bytes = base64 ? Convert.FromBase64String(Text(ctx.Config["content"])) : Encoding.UTF8.GetBytes(Text(ctx.Config["content"]));
        }
        catch (FormatException)
        {
            throw new FlowStepException("config_error", "the content is not valid base64");
        }
        if (bytes.Length > MaxWriteBytes) throw new FlowStepException("config_error", $"at most {MaxWriteBytes} bytes can be written");
        try
        {
            var files = storage();
            var overwrite = ctx.Config["overwrite"] is JsonValue o && o.TryGetValue<bool>(out var on) && on;
            if (writer != null)
            {
                await writer(path, bytes, overwrite, ct);
                return FlowStepResult.Next("out", new JsonObject { ["size"] = bytes.Length });
            }
            if (!overwrite && await files.ExistsAsync(path, ct)) throw new FlowStepException("step_error", $"{path} exists (set overwrite to replace it)", new JsonObject { ["code"] = "exists" });
            await files.WriteFileAsync(path, bytes, ct);
            return FlowStepResult.Next("out", new JsonObject { ["size"] = bytes.Length });
        }
        catch (Exception ex) when (ex is not (FlowStepException or OperationCanceledException))
        {
            throw Failure(ex);
        }
    }
}
