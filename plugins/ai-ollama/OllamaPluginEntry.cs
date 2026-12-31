using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Ollama;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(OllamaPluginEntry), Id = "ai-ollama", Order = 67)]

namespace Qodalis.Server.Plugin.Ai.Ollama;

/// <summary>
/// The Ollama model provider for the ai plugin (<c>qd.AddPlugin&lt;OllamaPluginEntry&gt;()</c> after the ai plugin; it loads after it, order 67, and waits for it): the connection type <c>ollama</c> (kind
/// <c>ai</c>: a base URL, an optional API key and, advanced, a context length), the tester of that type, and the provider on the shared <c>ai</c> service. It has no settings of its own: the model is chosen in
/// the ai plugin.
/// </summary>
public sealed class OllamaPluginEntry : IQdPluginEntry
{
    public IReadOnlyDictionary<string, string>? Requires => new Dictionary<string, string> { ["ai"] = "*" };

    /// <summary>The form of a connection of type <c>ollama</c>.</summary>
    public static IReadOnlyList<QdConfigSettingDefinition> ConnectionFields() =>
    [
        new()
        {
            Key = "baseUrl", Label = "Base URL", Type = QdConfigEntryTypes.Url, Default = JsonValue.Create(OllamaProvider.DefaultBaseUrl), Placeholder = OllamaProvider.DefaultBaseUrl, Endpoint = true,
            Description = "Where Ollama is reached: the address of its server (the default is a server on this machine), or https://ollama.com for the hosted API",
        },
        new()
        {
            Key = "apiKey", Label = "API key", Type = QdConfigEntryTypes.Secret,
            Description = "Only for a protected or hosted endpoint (an Ollama API key, or the token of a proxy in front of Ollama). It is sent to the base URL above as a bearer token. Empty for a local server, which takes none",
        },
        new()
        {
            Key = "contextLength", Label = "Context length", Type = QdConfigEntryTypes.Number, Advanced = true, Validation = new QdConfigValidation { Min = 512 },
            Description = "The context size, in tokens, the assistant may fill and that is sent to Ollama as num_ctx. Empty: the size the Ollama server applies (OLLAMA_CONTEXT_LENGTH, its app setting or the model file) when it says it, else the model's own length up to 32768. Set it when the server does not say its size. A larger size needs more memory, and a size that differs from the one a loaded model uses reloads it",
        },
    ];

    public void Register(QdPluginContext context)
    {
        var ai = context.Builder.PluginServices.Get<AiService>(AiConstants.Service) ?? throw new InvalidOperationException("the ai plugin is not loaded: add it before ai-ollama");
        var provider = new OllamaProvider();
        context.Builder.AddConnectionType(new QdConnectionTypeDescriptor { Id = provider.ConnectionType, Title = provider.Title, Kind = "ai", Fields = ConnectionFields() });
        context.Builder.AddConnectionTester(provider.ConnectionType, provider.TestAsync);
        ai.RegisterProvider(provider);
    }
}
