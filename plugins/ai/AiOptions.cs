using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>How often the event stream of a conversation reads the store and writes a comment line.</summary>
public sealed class AiStreamOptions
{
    /// <summary>Every Nth millisecond of silence a comment line keeps the connection open (spec: 20 seconds).</summary>
    public int CommentMs { get; set; } = 20_000;

    /// <summary>How often the stored events are read again for the ones another copy of the server wrote.</summary>
    public int PollMs { get; set; } = 1000;
}

/// <summary>What a host gives the plugin in code (<see cref="QdBuilderAiExtensions.AddAi"/>); the settings of the plugin stay in its settings. The timings and the store are for tests and hosts with their own.</summary>
public sealed class AiOptions
{
    /// <summary>A store the host made (a test, a host with its own); it wins over the setting <c>database</c>.</summary>
    public IAiStore? Store { get; set; }

    public AiStreamOptions Stream { get; } = new();

    /// <summary>The clock (default: the system's).</summary>
    public Func<DateTimeOffset>? Now { get; set; }

    /// <summary>How long a provider may say nothing before the turn gives up (default 2 minutes).</summary>
    public int? IdleTimeoutMs { get; set; }

    /// <summary>How long a shutdown lets a running tool finish before the turn is left <c>restarting</c> (default 10 seconds).</summary>
    public int? ShutdownGraceMs { get; set; }

    /// <summary>How long a shutdown waits for a tool that ignores its signal, after the grace (default 10 seconds).</summary>
    public int? ForceMs { get; set; }

    /// <summary>The wait before try <c>attempt + 1</c> of a model call (default: what the provider says, else 1 s, 2 s...).</summary>
    public Func<int, AiProviderError, long>? RetryDelayMs { get; set; }
}

/// <summary>Registers the AI assistant.</summary>
public static class QdBuilderAiExtensions
{
    /// <summary>
    /// Adds the AI assistant core plugin (the same as <c>qd.AddPlugin&lt;AiPluginEntry&gt;(settings)</c>): its API at <c>/api/v1/qd/ai</c>, the service <c>ai</c> the provider plugins join, the
    /// permissions <c>ai:use</c>, <c>ai:admin</c> and <c>ai:audit</c> and the Console's assistant page when the package carries its build. <paramref name="settings"/> are the defaults of the plugin's
    /// settings (<c>{ connection, model, ... }</c>); a setting saved from the Console overrides them. Without a connection and a model it is <c>needs-configuration</c>. Once per builder.
    /// </summary>
    /// <example>
    /// <code>
    /// qd.AddAi(settings: new { connection = "anthropic", model = "claude-sonnet-4-5" });
    /// </code>
    /// </example>
    public static QdBuilder AddAi(this QdBuilder builder, Action<AiOptions>? configure = null, object? settings = null)
    {
        if (builder.Services.Any(d => d.ServiceType == typeof(AiOptions))) return builder;
        var options = new AiOptions();
        configure?.Invoke(options);
        builder.Services.AddSingleton(options);
        return builder.AddPlugin<AiPluginEntry>(settings);
    }
}
