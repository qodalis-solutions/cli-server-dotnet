using System.Text.Json.Nodes;

namespace Qodalis.Server.Abstractions.Flows;

/// <summary>
/// The <c>choices</c> keyword of a step's input schema (spec 3c): the options a form offers for the input come from a choice provider of the server
/// (<c>GET /api/v1/qd/choices/{provider}</c>); <c>paramsFrom</c> names the sibling inputs whose values the provider takes as params.
/// </summary>
public static class FlowSchemaChoices
{
    /// <summary>The value of <c>choices</c>: <c>{ provider, params?, paramsFrom?, allowCustom? }</c> (what is not given is left out).</summary>
    public static JsonObject Of(string provider, bool allowCustom = false, IReadOnlyDictionary<string, string>? paramsFrom = null, IReadOnlyDictionary<string, string>? @params = null)
    {
        var choices = new JsonObject { ["provider"] = provider };
        if (@params is { Count: > 0 })
        {
            var p = new JsonObject();
            foreach (var (key, value) in @params) p[key] = value;
            choices["params"] = p;
        }
        if (paramsFrom is { Count: > 0 })
        {
            var from = new JsonObject();
            foreach (var (key, value) in paramsFrom) from[key] = value;
            choices["paramsFrom"] = from;
        }
        if (allowCustom) choices["allowCustom"] = true;
        return choices;
    }
}
