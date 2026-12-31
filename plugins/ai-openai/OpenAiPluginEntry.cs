using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.OpenAi;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(OpenAiPluginEntry), Id = "ai-openai", Order = 67)]

namespace Qodalis.Server.Plugin.Ai.OpenAi;

/// <summary>
/// The OpenAI-compatible model provider for the ai plugin (<c>qd.AddPlugin&lt;OpenAiPluginEntry&gt;()</c> after the ai plugin; it loads after it, order 67, and waits for it): the connection type
/// <c>openai</c> (kind <c>ai</c>: an API key, a base URL and, advanced, an organization and an Azure API version), the tester of that type, and the provider on the shared <c>ai</c> service. It has no
/// settings of its own: the model is chosen in the ai plugin.
/// </summary>
public sealed class OpenAiPluginEntry : IQdPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["ai"] = "*" };

    /// <summary>The form of a connection of type <c>openai</c>.</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> ConnectionFields() =>
    [
        new()
        {
            Key = "apiKey", Label = "API key", Type = QdConfigEntryTypes.Secret, Placeholder = "sk-...",
            Description = "The key of the API (platform.openai.com, or the key of the Azure resource). It is sent to the base URL below. Empty for a local server that takes none",
        },
        new()
        {
            Key = "baseUrl", Label = "Base URL", Type = QdConfigEntryTypes.Url, Default = JsonValue.Create(OpenAiProvider.DefaultBaseUrl), Placeholder = OpenAiProvider.DefaultBaseUrl, Endpoint = true,
            Description = "Where the API is reached. Set it for an endpoint that copies the API (a local server, a gateway) or for Azure OpenAI (the deployment URL, with the API version below)",
        },
        new()
        {
            Key = "organization", Label = "Organization", Type = QdConfigEntryTypes.String, Advanced = true,
            Description = "The OpenAI organization (org-...) the usage is billed to; empty: the default one of the key",
        },
        new()
        {
            Key = "apiVersion", Label = "API version", Type = QdConfigEntryTypes.String, Advanced = true,
            Description = "Azure OpenAI only: the api-version of the requests, for example 2024-10-21. When set the key is sent in the api-key header",
        },
    ];

    public void Register(QdPluginContext context)
    {
        var ai = context.Builder.PluginServices.Get<AiService>(AiConstants.Service) ?? throw new InvalidOperationException("the ai plugin is not loaded: add it before ai-openai");
        var provider = new OpenAiProvider();
        context.Builder.AddConnectionType(new QdConnectionTypeDescriptor { Id = provider.ConnectionType, Title = provider.Title, Kind = "ai", Fields = ConnectionFields() });
        context.Builder.AddConnectionTester(provider.ConnectionType, provider.TestAsync);
        ai.RegisterProvider(provider);
    }
}
