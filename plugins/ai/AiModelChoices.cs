using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Connections;

namespace Qodalis.Server.Plugin.Ai;

/// <summary>The options of the choices provider <c>ai.models</c> (the pickers of <c>model</c> and <c>smallModel</c>): the models of the connection's provider and the manual ones; a model without tools is shown disabled with a badge.</summary>
public static class AiModelChoices
{
    public const string ProviderId = "ai.models";

    public static async Task<IReadOnlyList<QdConfigChoice>> ListAsync(AiSettings settings, AiProviders providers, QdResolvedConnection? connection)
    {
        IReadOnlyList<AiModelInfo> models = settings.Models;
        if (connection is not null)
        {
            try
            {
                models = await providers.ModelsAsync(connection, settings.Models);
            }
            catch (Exception)
            {
                models = settings.Models;
            }
        }
        return [.. models.Select(m => new QdConfigChoice
        {
            Value = m.Id, Label = m.Title ?? m.Id, Badge = m.Capabilities.Tools ? null : "no tools", Disabled = m.Capabilities.Tools ? null : true,
        })];
    }
}
