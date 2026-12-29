using Qodalis.Cli.Abstractions.DataExplorer;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Config;
using Qodalis.Cli.Mcp;

namespace Qodalis.Cli.Extensions;

public partial class CliBuilder
{
    /// <summary>
    /// The choice providers of the settings (<c>Choices = { Provider }</c>; <c>GET /api/v1/qcli/choices/{provider}</c>): the core's and the ones added with
    /// <see cref="AddChoiceProvider(string, Func{CliConfigChoiceRequest, IReadOnlyList{CliConfigChoice}}, CliChoiceProviderOptions?)"/>.
    /// </summary>
    public CliConfigChoices Choices { get; } = new();

    /// <summary>
    /// The connections service's part of the <c>connection</c> setting type (existence and kind checks, <c>resolved</c>); the core sets it once the connections service
    /// exists. Until then a <c>connection</c> setting is checked for syntax only.
    /// </summary>
    public ICliConfigConnectionHook? ConnectionHook { get; set; }

    /// <summary>The server's services, set when the config service is built: what the providers (the core's and a plugin's) read at request time; null before the host is built.</summary>
    public IServiceProvider? RuntimeServices { get; internal set; }

    /// <summary>
    /// Registers a choice provider: the options a setting with <c>Choices = { Provider = id }</c> picks its value from (<c>GET /api/v1/qcli/choices/{id}</c>, also
    /// <c>/config/choices/{id}</c>; the provider answers for the caller, <see cref="CliConfigChoiceRequest.Caller"/>). With <see cref="CliChoiceProviderOptions.Permission"/> a caller
    /// without it gets an empty list. Throws when the id is taken (unless <see cref="CliChoiceProviderOptions.Replace"/>).
    /// </summary>
    public CliBuilder AddChoiceProvider(string id, Func<CliConfigChoiceRequest, IReadOnlyList<CliConfigChoice>> provider, CliChoiceProviderOptions? options = null)
    {
        Choices.Add(id, provider, options);
        return this;
    }

    /// <inheritdoc cref="AddChoiceProvider(string, Func{CliConfigChoiceRequest, IReadOnlyList{CliConfigChoice}}, CliChoiceProviderOptions?)"/>
    public CliBuilder AddChoiceProvider(string id, CliConfigChoiceProvider provider, CliChoiceProviderOptions? options = null)
    {
        Choices.Add(id, provider, options);
        return this;
    }

    /// <summary>The lists settings pick from that the core brings (a plugin cannot take these ids: they are registered first).</summary>
    private void RegisterCoreChoices()
    {
        Choices.Add("permissions", request => _permissions.All
            .Where(p => request.Caller == null || request.Caller.HasPermission(p.Name))
            .Select(p => new CliConfigChoice { Value = p.Name, Description = p.Description, Group = p.Group }).ToList());
        Choices.Add("mcp-tools", async request =>
        {
            if (RuntimeServices?.GetService(typeof(CliMcpServer)) is not CliMcpServer server) return [];
            var (tools, _) = await server.CollectToolsAsync(new McpToolContext(null, RuntimeServices), CancellationToken.None);
            return tools.Select(t => new CliConfigChoice { Value = t.Name, Description = string.IsNullOrEmpty(t.Description) ? null : t.Description }).ToList();
        });
        Choices.Add("cache-namespaces", async request =>
        {
            if (RuntimeServices?.GetService(typeof(Cache.CliCache)) is not Cache.CliCache cache) return [];
            return (await cache.StatisticsAsync()).Namespaces.Select(n => new CliConfigChoice { Value = n.Name }).ToList();
        });
        // UTC is not always in the system's list
        Choices.Add("time-zones", request =>
        {
            var zones = TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (!zones.Contains("UTC")) zones.Insert(0, "UTC");
            return zones.Select(id => new CliConfigChoice { Value = id }).ToList();
        });
        // The event types a trigger, a publish step or a subscriber names: the catalog and the custom types, but not the internal ones; a type only the holders of
        // its permission receive is left out for the rest
        Choices.Add("event-types", request => EventCatalog.All()
            .Where(e => e.Audience.Kind != Abstractions.Events.CliEventAudienceKind.Internal
                && !(e.Audience.Permission is { Length: > 0 } permission && request.Caller != null && !request.Caller.HasPermission(permission)))
            .Select(e => new CliConfigChoice
            {
                Value = e.Type,
                Description = string.IsNullOrEmpty(e.Description) ? null : e.Description,
                Group = e.Source,
                Badge = e.Source == Events.CliEventCatalog.CustomSource ? "custom" : null,
            }).ToList());
        RegisterConnectionChoices();
        // The sources a person may pick (for a setting, a flow step or a report): those of the explorer the caller may query or manage
        Choices.Add("data-sources", request =>
        {
            if (request.Caller != null && !(request.Caller.HasPermission(Security.CliRoutePolicy.DataAdmin) || request.Caller.HasPermission(Security.CliRoutePolicy.DataQuery))) return [];
            var manager = PluginServices.Get<DataSources.DataExplorerSourceManager>(DataExplorerSourceConstants.ServiceId);
            if (manager == null) return [];
            return manager.List().Items.Select(s => new CliConfigChoice
            {
                Value = s.Name,
                Description = string.IsNullOrEmpty(s.Description) ? null : s.Description,
                Badge = string.IsNullOrEmpty(s.Type) ? null : s.Type,
                Disabled = s.State == "error" ? true : null,
            }).ToList();
        });
        // Shared secrets to point a secret setting at; the names are secrets:read business
        Choices.Add("secrets", async request =>
        {
            var vault = Secrets;
            if (vault == null || (request.Caller != null && !request.Caller.HasPermission(Security.CliRoutePolicy.SecretsRead))) return [];
            var page = await vault.ListAsync(new CliSecretFilter { SharedOnly = true, Managed = false });
            return page.Items.Select(s => new CliConfigChoice
            {
                Value = s.Name,
                Description = string.IsNullOrEmpty(s.Description) ? null : s.Description,
                Disabled = s.Readable ? null : true,
                Badge = s.Readable ? null : "unreadable",
            }).ToList();
        });
    }
}
