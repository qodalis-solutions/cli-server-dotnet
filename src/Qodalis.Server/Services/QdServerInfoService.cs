using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Services;

/// <summary>
/// Default implementation of <see cref="IQdServerInfoService"/> that provides
/// server version, OS/shell capabilities, and command descriptor mapping.
/// </summary>
public class QdServerInfoService : IQdServerInfoService
{
    private readonly QdServerOptions? _options;
    private readonly IServiceProvider? _services;

    /// <summary>Creates the service without server options (shell reported as enabled, no <c>shellAuth</c>).</summary>
    public QdServerInfoService()
    {
    }

    /// <summary>Creates the service reporting the configured shell state and access mode.</summary>
    [ActivatorUtilitiesConstructor]
    public QdServerInfoService(QdServerOptions options, IServiceProvider services)
    {
        _options = options;
        _services = services;
    }

    /// <inheritdoc />
    public string ServerVersion => Qodalis.Server.Config.QdServerConfigProvider.ServerVersion;

    /// <inheritdoc />
    public object GetCapabilities()
    {
        var os = Environment.OSVersion.Platform switch
        {
            PlatformID.Win32NT => "win32",
            PlatformID.Unix => OperatingSystem.IsMacOS() ? "darwin" : "linux",
            _ => "unknown",
        };

        var shell = Environment.OSVersion.Platform == PlatformID.Win32NT
            ? "powershell"
            : "bash";

        var shellPath = Environment.OSVersion.Platform == PlatformID.Win32NT
            ? "C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe"
            : "/bin/bash";

        if (_options == null)
        {
            return new QdServerCapabilities { Shell = true, Os = os, ShellPath = shellPath, Version = ServerVersion };
        }

        var capabilities = BuildCapabilities(os, shellPath);
        return WithPluginFields(capabilities);
    }

    /// <summary>
    /// The server's capabilities plus the fields plugins add (<see cref="IQdCapabilitiesContributor"/>, read now): the server's own fields win.
    /// Without any extra field the typed <see cref="QdServerCapabilities"/> itself.
    /// </summary>
    private object WithPluginFields(QdServerCapabilities capabilities)
    {
        var extra = new Dictionary<string, object?>();
        foreach (var contributor in _services?.GetServices<IQdCapabilitiesContributor>() ?? [])
            foreach (var (name, value) in contributor.GetCapabilities()) extra[name] = value;
        if (extra.Count == 0) return capabilities;
        var merged = JsonSerializer.SerializeToNode(capabilities)!.AsObject();
        foreach (var (name, value) in extra)
            if (!merged.ContainsKey(name)) merged[name] = value == null ? null : JsonSerializer.SerializeToNode(value, value.GetType(), JsonSerializerOptions.Web);
        return merged;
    }

    private QdServerCapabilities BuildCapabilities(string os, string shellPath)
    {
        var options = _options!;

        var enabled = options.EnableShell;
        if (!string.IsNullOrWhiteSpace(options.Shell.Shell)) shellPath = options.Shell.Shell;
        return new QdServerCapabilities
        {
            Shell = enabled,
            Os = os,
            ShellPath = shellPath,
            Version = ServerVersion,
            ShellAuth = enabled
                ? QdShellAccess.ResolveMode(options.Shell, _services?.GetService<IQdAuthBridge>() != null)
                : null,
            Jobs = _services?.GetService<QdJobsCapabilities>() is { } jobs ? new QdJobsCapability { Filters = [.. jobs.Filters] } : null,
        };
    }

    private static List<string>? NonEmpty(IEnumerable<string>? values) =>
        values?.Any() == true ? values.ToList() : null;

    /// <inheritdoc />
    public CliServerCommandDescriptor MapToDescriptor(ICliCommandProcessor processor)
    {
        return new CliServerCommandDescriptor
        {
            Command = processor.Command,
            Description = processor.Description,
            Version = processor.Version,
            Parameters = processor.Parameters?.Select(p => new CliCommandParameterDescriptorDto
            {
                Name = p.Name,
                Aliases = p.Aliases,
                Description = p.Description,
                Required = p.Required,
                Type = p.Type,
                DefaultValue = p.DefaultValue,
                AllowedValues = NonEmpty(p.AllowedValues),
                Examples = NonEmpty(p.Examples),
            }).ToList(),
            Processors = processor.Processors?.Select(MapToDescriptor).ToList(),
            Aliases = NonEmpty(processor.Aliases),
            Examples = processor.Examples?.Any() == true
                ? processor.Examples.Select(e => new CliCommandExampleDto { Command = e.Command, Description = e.Description }).ToList()
                : null,
            Documentation = string.IsNullOrEmpty(processor.Documentation) ? null : processor.Documentation,
            // A command added by a module is listed under the module's name unless it names a module itself
            Module = string.IsNullOrEmpty(processor.Module)
                ? _services?.GetService<CliProcessorModules>()?.Of(processor)
                : processor.Module,
            Icon = string.IsNullOrEmpty(processor.Icon) ? null : processor.Icon,
            // Only the command's own permissions: the parents' and commands:execute are not repeated
            RequiredPermissions = NonEmpty(processor.RequiredPermissions),
        };
    }
}

/// <summary>Response of <c>GET /api/v1/qd/capabilities</c>.</summary>
public sealed class QdServerCapabilities
{
    /// <summary>The shell WebSocket is enabled.</summary>
    [JsonPropertyName("shell")]
    public bool Shell { get; init; }

    [JsonPropertyName("os")]
    public string Os { get; init; } = string.Empty;

    [JsonPropertyName("shellPath")]
    public string ShellPath { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    [JsonPropertyName("streaming")]
    public bool Streaming { get; init; } = true;

    /// <summary>The highest server output version this server writes (2: typed blocks, live updates).</summary>
    [JsonPropertyName("outputVersion")]
    public int OutputVersion { get; init; } = 2;

    /// <summary>Interactive <c>/execute/stream</c> requests can get prompts (<c>event: prompt</c>).</summary>
    [JsonPropertyName("prompts")]
    public bool Prompts { get; init; } = true;

    /// <summary>Commands can ask the client to open an interactive session (output v2 <c>session</c> block) when the request says <c>sessions: true</c>.</summary>
    [JsonPropertyName("sessions")]
    public bool Sessions { get; init; } = true;

    /// <summary>
    /// Shell access mode when the shell is enabled: <c>users</c>, <c>token</c>, <c>custom</c>,
    /// <c>anonymous</c> or <c>locked</c> (see <see cref="QdShellAuthModes"/>).
    /// </summary>
    [JsonPropertyName("shellAuth")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShellAuth { get; init; }

    /// <summary>What the jobs plugin offers, when it is mounted.</summary>
    [JsonPropertyName("jobs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QdJobsCapability? Jobs { get; init; }

    /// <summary>The protocol versions of the events socket (<c>/ws/v1/qd/events</c> is 1, <c>/ws/v2/qd/events</c> is 2).</summary>
    [JsonPropertyName("sockets")]
    public QdSocketsCapability Sockets { get; init; } = new();
}

/// <summary><c>sockets</c> of <see cref="QdServerCapabilities"/>.</summary>
public sealed class QdSocketsCapability
{
    /// <summary>The protocol versions the events socket speaks.</summary>
    [JsonPropertyName("events")]
    public int[] Events { get; init; } = [1, 2];
}

/// <summary><c>jobs</c> of <see cref="QdServerCapabilities"/>.</summary>
public sealed class QdJobsCapability
{
    /// <summary>The job filters the server applies itself on <c>/jobs/stats</c> and <c>/jobs/executions</c>: <c>search</c>, <c>status</c>, <c>tag</c>, <c>group</c>.</summary>
    [JsonPropertyName("filters")]
    public List<string> Filters { get; init; } = [];
}
