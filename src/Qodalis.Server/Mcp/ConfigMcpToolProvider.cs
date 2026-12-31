using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Extensions;
using Qodalis.Server.Models;
using Qodalis.Server.Tools;
using Qodalis.Server.Security;

namespace Qodalis.Server.Mcp;

/// <summary>
/// <c>config_list</c>, <c>config_get</c> (read-only, <c>config:read</c>) and <c>config_set</c> (<c>config:write</c>, not
/// read-only: hidden by the endpoint's <see cref="McpOptions.ReadOnly"/> and the MCP client's <c>QD_READ_ONLY</c>).
/// Secrets are never returned.
/// </summary>
public sealed class ConfigMcpToolProvider : IMcpToolProvider
{
    private readonly IQdConfigService _service;
    private readonly QdServerOptions _serverOptions;

    public ConfigMcpToolProvider(IQdConfigService service, QdServerOptions serverOptions)
    {
        _service = service;
        _serverOptions = serverOptions;
    }

    public string? Feature => "config";

    private QdConfigContext Context(McpToolContext context)
    {
        var principal = context.Principal;
        if (principal == null) return QdConfigContexts.Anonymous(_serverOptions, "mcp");
        return new QdConfigContext(new QdConfigCaller(principal.UserId, principal.UserName, principal.Permissions, principal.Groups, principal.TokenId),
            principal.Can, "mcp");
    }

    private static McpToolResult Json(object value)
    {
        var node = JsonSerializer.SerializeToNode(value, value.GetType(), McpJson.Options) as JsonObject ?? new JsonObject();
        return McpToolResult.Ok(McpJson.Pretty(node), node);
    }

    private static async Task<McpToolResult> RunAsync(Func<Task<McpToolResult>> call)
    {
        try
        {
            return await call();
        }
        catch (QdConfigException ex)
        {
            var body = ex.ToJson();
            return new McpToolResult { Text = McpJson.Pretty(body), Structured = body, IsError = true };
        }
    }

    /// <summary>
    /// The preview of <c>config_set</c>: the permission the call asks first (<see cref="IQdConfigService.CheckWrite"/>), then the setting as it is now and as it would be: a
    /// secret is the mask on both sides, a reset the default, and a setting that takes effect after a restart says so. Changes nothing.
    /// </summary>
    private async Task<QdToolPreview> PreviewSetAsync(JsonObject args, McpToolContext context, CancellationToken ct)
    {
        static QdToolPreview Danger(string value) => new([new CalloutOutput { Tone = "danger", Value = value }]);
        try
        {
            var ctx = Context(context);
            _service.CheckWrite(ctx);
            var provider = await _service.GetAsync(McpSchema.GetString(args, "provider") ?? string.Empty, ctx, ct);
            var sectionId = McpSchema.GetString(args, "section");
            var section = provider.Sections.FirstOrDefault(s => s.Id == sectionId);
            if (section == null) return Danger($"unknown config section: {provider.Id}.{sectionId}");
            if (!section.Mutable) return Danger($"the section {provider.Id}.{section.Id} cannot be changed");
            if (McpSchema.GetString(args, "version") is { } version && section.Version != null && section.Version != version)
                return Danger($"the section was changed since version {version}; read it again with config_get");
            var rows = new List<object?[]>();
            var problems = new List<string>();
            var restart = false;
            static string Text(JsonNode? value) => value == null ? "(not set)" : value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();
            foreach (var (key, next) in args["changes"] as JsonObject ?? [])
            {
                var entry = section.Entries.FirstOrDefault(e => e.Key == key);
                if (entry == null)
                {
                    if (!section.AllowCustomKeys) problems.Add($"unknown setting: {provider.Id}.{section.Id}.{key}");
                    else rows.Add([key, "(not set)", Text(next)]);
                    continue;
                }
                if (!entry.Mutable)
                {
                    problems.Add($"{key} cannot be changed");
                    continue;
                }
                restart |= entry.RequiresRestart;
                if (entry.Type == QdConfigEntryTypes.Secret || entry.Sensitive)
                    rows.Add([key, entry.IsSet == true ? QdConfigConstants.SecretMask : "(not set)",
                        next == null || (next is JsonValue sv && sv.TryGetValue<string>(out var text) && text.Length == 0) ? "(cleared)" : QdConfigConstants.SecretMask]);
                else rows.Add([key, Text(entry.Value), next == null ? $"{Text(entry.Default)} (default)" : Text(next)]);
            }
            if (problems.Count > 0) return Danger(string.Join('\n', problems));
            var blocks = new List<CliServerOutput> { new TableOutput { Headers = ["Setting", "Now", "New"], Rows = [.. rows] } };
            if (restart) blocks.Add(new CalloutOutput { Tone = "warning", Title = "Restart required", Value = "At least one of these settings takes effect after the server restarts." });
            return new QdToolPreview(blocks);
        }
        catch (QdConfigException ex)
        {
            return Danger(ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A preview never throws: whatever refused is shown as the reason
            return Danger(ex.Message);
        }
    }

    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        IReadOnlyList<McpToolDefinition> tools =
        [
            new()
            {
                Name = "config_list",
                Description = "The server's config providers (where each reads its settings from, and the store a stored one saves changes to), the default store, and their sections (ids, titles, whether writable, versions); read a section with config_get",
                InputSchema = McpSchema.Object(),
                RequiredPermissions = [QdConfigPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (_, ctx, ct) => RunAsync(async () =>
                {
                    var providers = await _service.ListAsync(Context(ctx), ct);
                    return Json(new
                    {
                        defaultStore = _service.DescribeDefaultStore(),
                        providers = providers.Select(p =>
                        {
                            var summary = McpJson.ToObject(new
                            {
                                id = p.Id,
                                title = p.Title,
                                description = p.Description,
                                writable = p.Writable,
                                storage = p.Storage,
                                store = p.Store,
                                sections = p.Sections.Select(s => new { id = s.Id, title = s.Title, mutable = s.Mutable, version = s.Version, keys = s.Entries.Count }),
                            })!;
                            if (p.Store == null) summary.Remove("store");
                            return summary;
                        }),
                    });
                }),
            },
            new()
            {
                Name = "config_get",
                Description = "A config provider, one of its sections, or one setting (provider, section, key): values, defaults, sources and validation rules; secrets show only isSet",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["provider"] = McpSchema.Property("string", "Provider id (config_list)"),
                    ["section"] = McpSchema.Property("string", "Section id (optional)"),
                    ["key"] = McpSchema.Property("string", "Setting key (optional, with section)"),
                }, "provider"),
                RequiredPermissions = [QdConfigPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, ctx, ct) => RunAsync(async () =>
                {
                    var provider = await _service.GetAsync(McpSchema.GetString(args, "provider") ?? string.Empty, Context(ctx), ct);
                    var sectionId = McpSchema.GetString(args, "section");
                    if (sectionId == null) return Json(new { provider });
                    var section = provider.Sections.FirstOrDefault(s => s.Id == sectionId);
                    if (section == null) return McpToolResult.Error($"unknown config section: {provider.Id}.{sectionId}");
                    var key = McpSchema.GetString(args, "key");
                    if (key == null) return Json(new { provider = provider.Id, section });
                    var entry = section.Entries.FirstOrDefault(e => e.Key == key);
                    if (entry == null) return McpToolResult.Error($"unknown setting: {provider.Id}.{section.Id}.{key}");
                    return Json(new { provider = provider.Id, section = section.Id, version = section.Version, entry });
                }),
            },
            new()
            {
                Name = "config_set",
                Description = "Changes settings of a config section: changes maps keys to new values (null resets to the default, clears a secret); pass the version from config_get to refuse a stale change. Answers per-key errors when invalid",
                InputSchema = McpSchema.Object(new JsonObject
                {
                    ["provider"] = McpSchema.Property("string", "Provider id"),
                    ["section"] = McpSchema.Property("string", "Section id"),
                    ["changes"] = McpSchema.Property("object", "Key to new value (null resets)"),
                    ["version"] = McpSchema.Property("string", "The section version the change is based on (optional)"),
                }, "provider", "section", "changes"),
                RequiredPermissions = [QdConfigPermissions.Write],
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true },
                PreviewAsync = PreviewSetAsync,
                CallAsync = (args, ctx, ct) => RunAsync(async () =>
                {
                    var changes = (args["changes"] as JsonObject ?? []).ToDictionary(p => p.Key, p => p.Value?.DeepClone());
                    var result = await _service.UpdateAsync(
                        McpSchema.GetString(args, "provider") ?? string.Empty,
                        McpSchema.GetString(args, "section") ?? string.Empty,
                        new QdConfigUpdateRequest { Changes = changes, Version = McpSchema.GetString(args, "version") },
                        Context(ctx), ct);
                    return Json(result);
                }),
            },
        ];
        return Task.FromResult(tools);
    }
}
