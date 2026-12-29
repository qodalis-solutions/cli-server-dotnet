using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Formatters;

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>
/// Writes the controller's objects with the plugin's own JSON options (camelCase, nulls kept) whatever the host configured
/// (<c>AddJsonOptions</c> may drop nulls or rename properties): the API's shape is the same on every server.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
internal sealed class MessagingJsonAttribute : ResultFilterAttribute
{
    private static readonly SystemTextJsonOutputFormatter Formatter = new(Options());

    private static JsonSerializerOptions Options() => new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    public override void OnResultExecuting(ResultExecutingContext context)
    {
        if (context.Result is ObjectResult result)
        {
            result.Formatters.Clear();
            result.Formatters.Add(Formatter);
        }
        else if (context.Result is JsonResult json) json.SerializerSettings = Options();
    }
}
