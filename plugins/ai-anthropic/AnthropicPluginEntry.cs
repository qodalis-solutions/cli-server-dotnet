using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Anthropic;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(AnthropicPluginEntry), Id = "ai-anthropic", Order = 67)]

namespace Qodalis.Server.Plugin.Ai.Anthropic;

/// <summary>
/// The Anthropic model provider for the ai plugin (<c>qd.AddPlugin&lt;AnthropicPluginEntry&gt;()</c> after the ai plugin; it loads after it, order 67, and waits for it): the connection type
/// <c>anthropic</c> (kind <c>ai</c>: an API key and, advanced, a base URL), the tester of that type, and the provider on the shared <c>ai</c> service. It has no settings of its own: the model is chosen in
/// the ai plugin.
/// </summary>
public sealed class AnthropicPluginEntry : IQdPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["ai"] = "*" };

    /// <summary>The form of a connection of type <c>anthropic</c>.</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> ConnectionFields() =>
    [
        new()
        {
            Key = "apiKey", Label = "API key", Type = QdConfigEntryTypes.Secret, Required = true, Placeholder = "sk-ant-...",
            Description = "The key of the Anthropic API (console.anthropic.com). It is sent to the base URL below",
        },
        new()
        {
            Key = "baseUrl", Label = "Base URL", Type = QdConfigEntryTypes.Url, Advanced = true, Endpoint = true, Placeholder = AnthropicProvider.DefaultBaseUrl,
            Description = $"Where the API is reached; empty: {AnthropicProvider.DefaultBaseUrl}. Set it for a gateway or proxy that speaks the same API",
        },
    ];

    public void Register(QdPluginContext context)
    {
        var ai = context.Builder.PluginServices.Get<AiService>(AiConstants.Service) ?? throw new InvalidOperationException("the ai plugin is not loaded: add it before ai-anthropic");
        var provider = new AnthropicProvider();
        context.Builder.AddConnectionType(new QdConnectionTypeDescriptor { Id = provider.ConnectionType, Title = provider.Title, Kind = "ai", Fields = ConnectionFields() });
        context.Builder.AddConnectionTester(provider.ConnectionType, provider.TestAsync);
        ai.RegisterProvider(provider);
    }
}
