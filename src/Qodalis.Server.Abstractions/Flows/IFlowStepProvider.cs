namespace Qodalis.Server.Abstractions.Flows;

/// <summary>
/// Step types a plugin shares with the flows plugin, without referencing it: register an implementation in DI
/// (<c>services.AddSingleton&lt;IFlowStepProvider, MyFlowSteps&gt;()</c>). The flows plugin collects every provider when it starts and again when
/// plugins change (<c>server:plugins-changed</c>). Each type is named <c>&lt;PluginId&gt;.&lt;name&gt;</c>: the id is lowercase letters, digits and
/// <c>-</c> (at most 40), the name up to three parts joined by dots (<c>publish</c>, <c>page.unpublish</c>), each a letter, then letters, digits and <c>_</c> (at most 40), and <c>trigger</c>, <c>control</c> and <c>action</c> are reserved.
/// </summary>
public interface IFlowStepProvider
{
    /// <summary>The plugin's id, the prefix of every type it shares.</summary>
    string PluginId { get; }

    /// <summary>The step types (read at every collection, so a provider may change its list).</summary>
    IEnumerable<FlowStepType> Steps { get; }
}
