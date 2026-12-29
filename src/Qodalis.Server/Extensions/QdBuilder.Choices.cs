using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Config;
using Qodalis.Server.Mcp;
using Qodalis.Server.Secrets;

namespace Qodalis.Server.Extensions;

public partial class QdBuilder
{
    /// <summary>
    /// The choice providers of the settings (<c>Choices = { Provider }</c>; <c>GET /api/v1/qd/choices/{provider}</c>): the core's and the ones added with
    /// <see cref="AddChoiceProvider(string, Func{QdConfigChoiceRequest, IReadOnlyList{QdConfigChoice}}, QdChoiceProviderOptions?)"/>.
    /// </summary>
    public QdConfigChoices Choices { get; } = new();

    /// <summary>
    /// The connections service's part of the <c>connection</c> setting type (existence and kind checks, <c>resolved</c>); the core sets it once the connections service
    /// exists. Until then a <c>connection</c> setting is checked for syntax only.
    /// </summary>
    public IQdConfigConnectionHook? ConnectionHook { get; set; }

    /// <summary>The server's services, set when the config service is built: what the providers (the core's and a plugin's) read at request time; null before the host is built.</summary>
    public IServiceProvider? RuntimeServices { get; internal set; }

    /// <summary>
    /// Registers a choice provider: the options a setting with <c>Choices = { Provider = id }</c> picks its value from (<c>GET /api/v1/qd/choices/{id}</c>, also
    /// <c>/config/choices/{id}</c>; the provider answers for the caller, <see cref="QdConfigChoiceRequest.Caller"/>). With <see cref="QdChoiceProviderOptions.Permission"/> a caller
    /// without it gets an empty list. Throws when the id is taken (unless <see cref="QdChoiceProviderOptions.Replace"/>).
    /// </summary>
    public QdBuilder AddChoiceProvider(string id, Func<QdConfigChoiceRequest, IReadOnlyList<QdConfigChoice>> provider, QdChoiceProviderOptions? options = null)
    {
        Choices.Add(id, provider, options);
        return this;
    }

    /// <inheritdoc cref="AddChoiceProvider(string, Func{QdConfigChoiceRequest, IReadOnlyList{QdConfigChoice}}, QdChoiceProviderOptions?)"/>
    public QdBuilder AddChoiceProvider(string id, QdConfigChoiceProvider provider, QdChoiceProviderOptions? options = null)
    {
        Choices.Add(id, provider, options);
        return this;
    }

    /// <summary>The lists settings pick from that the core brings (a plugin cannot take these ids: they are registered first).</summary>
    private void RegisterCoreChoices()
    {
        Choices.Add("permissions", request => _permissions.All
            .Where(p => request.Caller == null || request.Caller.HasPermission(p.Name))
            .Select(p => new QdConfigChoice { Value = p.Name, Description = p.Description, Group = p.Group }).ToList());
        // The plugins a secret rule can name (the subject `plugin:<id>`): the server plugins by name, and the installed packages
        Choices.Add("plugins", request =>
        {
            var seen = new Dictionary<string, QdConfigChoice>(StringComparer.Ordinal);
            if (_serverPlugins != null)
                foreach (var s in _serverPlugins.States()) seen[s.Name] = new QdConfigChoice { Value = s.Name, Description = s.Package };
            foreach (var p in InstalledPlugins)
                if (!seen.ContainsKey(p.Id)) seen[p.Id] = new QdConfigChoice { Value = p.Id, Label = p.Name, Description = string.IsNullOrEmpty(p.Description) ? null : p.Description };
            return (IReadOnlyList<QdConfigChoice>)[.. seen.Values.OrderBy(c => c.Value, StringComparer.Ordinal)];
        }, new QdChoiceProviderOptions { Permission = [Security.QdRoutePolicy.SecretsRead, Security.QdRoutePolicy.SecretsAdmin, "config:read"] });
        Choices.Add("mcp-tools", async request =>
        {
            if (RuntimeServices?.GetService(typeof(QdMcpServer)) is not QdMcpServer server) return [];
            var (tools, _) = await server.CollectToolsAsync(new McpToolContext(null, RuntimeServices), CancellationToken.None);
            return tools.Select(t => new QdConfigChoice { Value = t.Name, Description = string.IsNullOrEmpty(t.Description) ? null : t.Description }).ToList();
        });
        Choices.Add("cache-namespaces", async request =>
        {
            if (RuntimeServices?.GetService(typeof(Cache.QdCache)) is not Cache.QdCache cache) return [];
            return (await cache.StatisticsAsync()).Namespaces.Select(n => new QdConfigChoice { Value = n.Name }).ToList();
        });
        // UTC is not always in the system's list
        Choices.Add("time-zones", request =>
        {
            var zones = TimeZoneInfo.GetSystemTimeZones().Select(z => z.Id).Where(id => id.Length > 0).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (!zones.Contains("UTC")) zones.Insert(0, "UTC");
            return zones.Select(id => new QdConfigChoice { Value = id }).ToList();
        });
        // The event types a trigger, a publish step or a subscriber names: the catalog and the custom types, but not the internal ones; a type only the holders of
        // its permission receive is left out for the rest
        Choices.Add("event-types", request => EventCatalog.All()
            .Where(e => e.Audience.Kind != Abstractions.Events.QdEventAudienceKind.Internal
                && !(e.Audience.Permission is { Length: > 0 } permission && request.Caller != null && !request.Caller.HasPermission(permission)))
            .Select(e => new QdConfigChoice
            {
                Value = e.Type,
                Description = string.IsNullOrEmpty(e.Description) ? null : e.Description,
                Group = e.Source,
                Badge = e.Source == Events.QdEventCatalog.CustomSource ? "custom" : null,
            }).ToList());
        RegisterConnectionChoices();
        // The sources a person may pick (for a setting, a flow step or a report): those of the explorer the caller may query or manage
        Choices.Add("data-sources", request =>
        {
            if (request.Caller != null && !(request.Caller.HasPermission(Security.QdRoutePolicy.DataAdmin) || request.Caller.HasPermission(Security.QdRoutePolicy.DataQuery))) return [];
            var manager = PluginServices.Get<DataSources.DataExplorerSourceManager>(DataExplorerSourceConstants.ServiceId);
            if (manager == null) return [];
            return manager.List().Items.Select(s => new QdConfigChoice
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
            var vault = Secrets as QdSecrets;
            if (vault == null || (request.Caller != null && !request.Caller.HasPermission(Security.QdRoutePolicy.SecretsRead))) return [];
            // Only what the caller may read (the rules of the vault); a caller with no identity (no sign-in) sees all
            var caller = request.Caller?.Caller;
            var person = request.Caller != null
                ? new QdSecretPerson { UserId = caller?.UserId, UserName = caller?.UserName, Groups = caller?.Groups, TokenId = caller?.TokenId, Admin = request.Caller.HasPermission(Security.QdRoutePolicy.SecretsAdmin) }
                : new QdSecretPerson { Admin = true };
            var page = await vault.ForCaller(person).ListAsync(new QdSecretFilter { SharedOnly = true, Managed = false });
            return page.Items.Select(s => new QdConfigChoice
            {
                Value = s.Name,
                Description = string.IsNullOrEmpty(s.Description) ? null : s.Description,
                Disabled = s.Readable ? null : true,
                Badge = s.Readable ? null : "unreadable",
            }).ToList();
        });
    }
}
