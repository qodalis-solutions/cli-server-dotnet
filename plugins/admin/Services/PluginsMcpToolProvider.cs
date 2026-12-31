using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Extensions;
using Qodalis.Server.Mcp;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Admin.Commands;
using Qodalis.Server.Plugins;
using Qodalis.Server.Security;
using Qodalis.Server.Tools;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// The plugin tools of the admin plugin: <c>plugins_search</c>, <c>plugins_info</c>, <c>plugins_installed</c>, <c>plugins_plan</c> (read), <c>plugins_install</c>,
/// <c>plugins_update</c>, <c>plugins_settings_set</c> (change), <c>plugins_remove</c> (destructive) and <c>plugins_settings_get</c> (read). Each calls the service
/// the <c>admin plugins</c> command uses; the three that change code have a preview that shows the plan and installs nothing. A secret setting is read as
/// <c>{ secret, set }</c> and written only with a <c>secret://</c> reference. The four changes fail closed: a call with no caller is refused unless the server
/// is open and <see cref="QdServerOptions.AllowAnonymousAdmin"/> is on, and a host that cannot say refuses it.
/// </summary>
internal sealed class PluginsMcpToolProvider(IServiceProvider services) : IMcpToolProvider
{
    private const string RestartText = "Restart the server to apply it: it runs after a restart.";
    private const string RestartTitle = "Restart required";
    private const string SecretMessage = "is a secret: pass a secret:// reference to a secret of the vault (for example secret://db-password), never the value";
    private static readonly Regex AssistantProvider = new("^ai(-.+)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly string[] Read = [QdRoutePolicy.AdminAccess];
    private static readonly string[] Change = [QdRoutePolicy.AdminAccess, QdRoutePolicy.PluginsInstall];

    /// <inheritdoc />
    public string? Feature => "plugins";

    // -- who is asking, and the rule for a caller who is not signed in -----------------------------------------------------------

    private static QdPrincipal? CallerOf(McpToolContext context) => context.Principal ?? QdCallerScope.Current;

    /// <summary>
    /// Why a call with these permissions may not go on, or null. A signed-in caller is let through (the tool service already checked its permissions).
    /// Without a caller: refused on a protected server, refused when the host's options are not there to say, else the server's own rule for a server
    /// without sign-in (<see cref="CliCommandPermissions.RefusedAnonymously"/>).
    /// </summary>
    private static string? Refusal(McpToolContext context, params string[] permissions)
    {
        if (CallerOf(context) != null) return null;
        var options = context.Services.GetService<QdServerOptions>();
        if (options == null) return CliCommandPermissions.SignInRequiredMessage(permissions) + "; this server does not say what a caller who is not signed in may do";
        if (options.RequireAuthentication) return CliCommandPermissions.SignInRequiredMessage(permissions);
        var refused = CliCommandPermissions.RefusedAnonymously(options, permissions);
        return refused.Count == 0 ? null : CliCommandPermissions.SignInRequiredMessage(refused);
    }

    private static ConsoleMarketplaceActor ActorOf(McpToolContext context) =>
        CallerOf(context) is { } p ? new ConsoleMarketplaceActor(p.UserId, p.UserName) : ConsoleMarketplaceActor.Anonymous;

    private static QdConfigContext ConfigContextOf(McpToolContext context)
    {
        if (CallerOf(context) is not { } p) return QdConfigContexts.Anonymous(context.Services.GetService<QdServerOptions>() ?? new QdServerOptions(), "mcp");
        return new QdConfigContext(new QdConfigCaller(p.UserId, p.UserName, p.Permissions, p.Groups, p.TokenId), p.Can, "mcp");
    }

    // -- results -----------------------------------------------------------------------------------------------------------------

    private static string? Str(JsonObject args, string key) => McpSchema.GetString(args, key) is { } s && s.Trim() != "" ? s.Trim() : null;

    private static JsonObject Node(object value) => JsonSerializer.SerializeToNode(value, value.GetType(), Json) as JsonObject ?? [];

    private static McpToolResult Done(JsonObject structured, string text, IReadOnlyList<CliServerOutput>? blocks = null) =>
        new() { Text = text, Structured = structured, Blocks = blocks };

    private static McpToolResult Refused(string reason) => McpToolResult.Error(reason);

    private static CalloutOutput Callout(string tone, string value, string? title = null) => new() { Tone = tone, Value = value, Title = title };

    private static McpToolResult StoreRefusal(ConsoleMarketplaceException ex)
    {
        var extra = new JsonObject { ["status"] = ex.Status };
        foreach (var (k, v) in ex.Details ?? []) extra[k] = v?.DeepClone();
        return McpToolResult.Error(ex.Message, null, extra);
    }

    /// <summary>Runs a store call: a refusal of the plugin store or of the install is an error result, anything else is thrown.</summary>
    private static async Task<McpToolResult> Guarded(Func<Task<McpToolResult>> call)
    {
        try
        {
            return await call();
        }
        catch (ConsoleMarketplaceException ex)
        {
            return StoreRefusal(ex);
        }
    }

    private static McpToolResult ConfigError(QdConfigException ex)
    {
        var body = ex.ToJson();
        return new McpToolResult { Text = body.ToJsonString(), Structured = body, IsError = true };
    }

    private static IReadOnlyList<CliServerOutput> RestartBlocks(bool restart) => restart ? [Callout("warning", RestartText, RestartTitle)] : [];

    /// <summary>The plan as a table block; a callout when it cannot be carried out, and one when the change needs a restart.</summary>
    private static List<CliServerOutput> PlanBlocks(ServerPluginPlan plan, string? from, IEnumerable<string>? notes = null)
    {
        var blocks = new List<CliServerOutput>
        {
            new TableOutput { Headers = ["Plugin", "Action", "Version", "From", "Detail"], Rows = CliAdminCommandProcessor.PlanRows(plan, from).ToArray() },
        };
        blocks.AddRange((notes ?? []).Select(n => (CliServerOutput)Callout("info", n)));
        if (!plan.Ok) blocks.Add(Callout("danger", CliAdminCommandProcessor.PlanProblems(plan), "The plan cannot be carried out as is"));
        // A restart applies the change: not when the plan cannot be carried out, nor when an update changes nothing
        else if (!(plan.Action == "update" && from == plan.Plugin.Version)) blocks.Add(Callout("warning", RestartText, RestartTitle));
        return blocks;
    }

    private static JsonObject EntryView(string section, QdConfigEntryView e)
    {
        var view = new JsonObject { ["key"] = $"{section}.{e.Key}", ["type"] = e.Type };
        if (!string.IsNullOrEmpty(e.Description)) view["description"] = e.Description;
        if (!e.Mutable) view["mutable"] = false;
        if (e.RequiresRestart) view["requiresRestart"] = true;
        if (e.Type == QdConfigEntryTypes.Secret || e.Sensitive)
        {
            view["secret"] = true;
            view["set"] = e.IsSet == true;
            if (e.SecretRef != null) view["secretRef"] = e.SecretRef;
            return view;
        }
        view["value"] = (e.Value ?? e.Default)?.DeepClone();
        view["default"] = e.Default?.DeepClone();
        if (!string.IsNullOrEmpty(e.Source)) view["source"] = e.Source;
        return view;
    }

    private static JsonObject Schema(JsonObject properties, params string[] required) => McpSchema.Object(properties, required);

    // -- the tools ---------------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public Task<IReadOnlyList<McpToolDefinition>> GetToolsAsync(McpToolContext context, CancellationToken cancellationToken)
    {
        if (services.GetService<ServerPluginMarketplace>() is not { } market) return Task.FromResult<IReadOnlyList<McpToolDefinition>>([]);
        var config = services.GetService<IQdConfigService>();

        JsonObject NameArg() => new() { ["name"] = McpSchema.Property("string", "The plugin: its name in the Plugin store (for example weather)") };
        JsonObject VersionArg() => new() { ["version"] = McpSchema.Property("string", "A version; the newest compatible one when left out") };
        static JsonObject Merge(params JsonObject[] parts)
        {
            var all = new JsonObject();
            foreach (var part in parts)
                foreach (var (k, v) in part) all[k] = v?.DeepClone();
            return all;
        }

        string? InstalledVersion(string name) => market.Plugins.Records().FirstOrDefault(r => r.Name == name)?.Version;

        Task<ServerPluginPlan> PlanOf(string action, JsonObject args, CancellationToken ct) =>
            market.PlanAsync(action, Str(args, "name"), action == "remove" ? null : Str(args, "version"), ct);

        // The plan as the call will really carry it out: force turns the plugins an update or a removal breaks from a refusal into what will happen (named in a note,
        // they wait for their dependencies); withDependencies false leaves the required plugins out, and the note says which
        static List<string> AsCarriedOut(string action, JsonObject args, ServerPluginPlan plan)
        {
            if (action == "install" && McpSchema.GetBoolean(args, "withDependencies") == false)
            {
                var left = plan.Install.Concat(plan.Update).Select(i => $"{i.Name} {i.Version}")
                    .Concat(plan.Conflicts.Where(c => c.Kind != "dependent").Select(c => c.Id)).Distinct().ToList();
                plan.Ok = true;
                plan.Install.Clear();
                plan.Update.Clear();
                plan.Satisfied.Clear();
                plan.Capabilities.Clear();
                plan.Optional.Clear();
                plan.Conflicts.Clear();
                plan.Dependents = [];
                return [$"withDependencies is false: only {plan.Plugin.Name} is installed{(left.Count > 0 ? "; left out: " + string.Join(", ", left) : "")}. It shows needs-dependencies until the plugins it requires are there."];
            }
            if (action == "update" && McpSchema.GetBoolean(args, "force") == true)
            {
                var breaking = plan.Conflicts.Where(c => c.Reason == "breaks-dependent").ToList();
                if (breaking.Count == 0) return [];
                plan.Conflicts.RemoveAll(c => c.Reason == "breaks-dependent");
                plan.Ok = plan.Conflicts.Count == 0;
                return breaking.Select(c => $"force is true: {c.Message}; it is updated anyway and {c.Id} waits for its dependencies (needs-dependencies).").ToList();
            }
            if (action == "remove" && McpSchema.GetBoolean(args, "force") == true && plan.Dependents.Count > 0)
            {
                plan.Ok = true;
                return plan.Dependents.Select(d => $"force is true: {d.Name} requires {plan.Plugin.Name} ({d.Range}); it is removed anyway and {d.Name} waits for its dependencies (needs-dependencies).").ToList();
            }
            return [];
        }

        // A preview: the plan as blocks; a refusal of the store becomes a callout, nothing is installed
        Func<JsonObject, McpToolContext, CancellationToken, Task<QdToolPreview>> Preview(string action) =>
            async (args, ctx, ct) =>
            {
                if (Refusal(ctx, QdRoutePolicy.PluginsInstall) is { } refused) return new QdToolPreview([Callout("danger", refused, "Not allowed")]);
                try
                {
                    var plan = await PlanOf(action, args, ct);
                    var notes = AsCarriedOut(action, args, plan);
                    return new QdToolPreview(PlanBlocks(plan, action == "update" ? InstalledVersion(plan.Plugin.Name) : null, notes));
                }
                catch (ConsoleMarketplaceException ex)
                {
                    return new QdToolPreview([Callout("danger", ex.Message, "The plugin store refuses it")]);
                }
            };

        // The config provider that holds a plugin's settings: the one it registered, else a provider named like it (plugins added in code)
        async Task<string?> SettingsProvider(string plugin, McpToolContext ctx, CancellationToken ct)
        {
            var installed = (await market.InstalledAsync(false, ct)).FirstOrDefault(p => p.Name == plugin);
            if (installed?.Settings != null) return installed.Settings;
            return (await config!.ListAsync(ConfigContextOf(ctx), ct)).FirstOrDefault(p => p.Id == plugin)?.Id;
        }

        var tools = new List<McpToolDefinition>
        {
            new()
            {
                Name = "plugins_search",
                Description = "Search the Plugin store's server plugins by words (this server's package, version, whether it can be installed); platform: this (default), all, node, python or dotnet",
                InputSchema = Schema(new JsonObject
                {
                    ["query"] = McpSchema.Property("string", "Words to search for; empty lists plugins"),
                    ["platform"] = McpSchema.Property("string", "this (default), all, node, python or dotnet"),
                }),
                RequiredPermissions = Read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, _, ct) => Guarded(async () =>
                {
                    var result = await market.SearchAsync(Str(args, "query"), pageSize: 50, platform: Str(args, "platform"), cancellationToken: ct);
                    var items = new JsonArray();
                    var lines = new List<string>();
                    foreach (var p in (result["items"] as JsonArray)?.OfType<JsonObject>() ?? [])
                    {
                        var (status, detail) = CliAdminCommandProcessor.ServerStoreStatus(p);
                        var platform = p["platform"] as JsonObject;
                        var publisher = p["publisher"] as JsonObject;
                        var name = McpSchema.GetString(p, "name");
                        var latest = McpSchema.GetString(platform ?? [], "latest");
                        items.Add(new JsonObject
                        {
                            ["status"] = status, ["detail"] = detail, ["name"] = name, ["title"] = McpSchema.GetString(p, "title") ?? name,
                            ["package"] = McpSchema.GetString(platform ?? [], "package"), ["latest"] = latest,
                            ["publisher"] = McpSchema.GetString(publisher ?? [], "name"), ["verified"] = McpSchema.GetBoolean(publisher ?? [], "verified") == true,
                        });
                        lines.Add($"{name} {latest ?? ""} ({status})");
                    }
                    var total = result["total"] is JsonValue t && t.TryGetValue<int>(out var n) ? n : items.Count;
                    return Done(new JsonObject { ["items"] = items, ["total"] = total },
                        $"{items.Count} of {total} plugin(s){(lines.Count > 0 ? "\n" + string.Join('\n', lines) : "")}");
                }),
            },
            new()
            {
                Name = "plugins_info",
                Description = "One server plugin of the Plugin store: this server's package, its versions with what each needs, the publisher, whether it is installed",
                InputSchema = Schema(NameArg(), "name"),
                RequiredPermissions = Read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, _, ct) => Guarded(async () =>
                {
                    var p = await market.DetailsAsync(Str(args, "name"), ct);
                    var (status, detail) = CliAdminCommandProcessor.ServerStoreStatus(p);
                    var platform = p["platform"] as JsonObject;
                    var publisher = p["publisher"] as JsonObject;
                    var versions = new JsonArray((p["versions"] as JsonArray)?.OfType<JsonObject>()
                        .Where(v => (McpSchema.GetString(v, "platform") ?? ServerPluginMarketplace.Platform) == ServerPluginMarketplace.Platform)
                        .Select(v => (JsonNode)v.DeepClone()).ToArray() ?? []);
                    var name = McpSchema.GetString(p, "name");
                    var title = McpSchema.GetString(p, "title") ?? name;
                    var latest = McpSchema.GetString(platform ?? [], "latest");
                    var info = new JsonObject
                    {
                        ["name"] = name, ["title"] = title, ["description"] = McpSchema.GetString(p, "description"), ["status"] = status, ["detail"] = detail,
                        ["package"] = McpSchema.GetString(platform ?? [], "package"), ["latest"] = latest, ["installed"] = p["installed"]?.DeepClone(),
                        ["publisher"] = McpSchema.GetString(publisher ?? [], "name"), ["verified"] = McpSchema.GetBoolean(publisher ?? [], "verified") == true,
                        ["versions"] = versions,
                    };
                    return Done(info, $"{title} ({name}): {status}{(detail.Length > 0 ? ", " + detail : "")}; latest {latest ?? "none"}; {versions.Count} version(s)");
                }),
            },
            new()
            {
                Name = "plugins_installed",
                Description = "The server plugins installed from the Plugin store: package, version, status (loaded, pending restart, needs configuration, failed), whether an update is available. The plugins built into this server's code are not listed here: server_info names every loaded plugin.",
                InputSchema = Schema([]),
                RequiredPermissions = Read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (_, _, ct) => Guarded(async () =>
                {
                    var plugins = (await market.InstalledAsync(true, ct)).ToList();
                    var lines = plugins.Select(p => $"{p.Name} {p.Version} ({p.Status}{(p.UpdateAvailable == true ? ", update available" : "")})");
                    return Done(new JsonObject { ["plugins"] = JsonSerializer.SerializeToNode(plugins, Json) },
                        $"{plugins.Count} plugin(s) installed{(plugins.Count > 0 ? "\n" + string.Join('\n', lines) : "")}");
                }),
            },
            new()
            {
                Name = "plugins_plan",
                Description = "What installing, updating or removing a plugin does: the plugins installed or updated with it, those already there, the conflicts and the plugins that need it; changes nothing",
                InputSchema = Schema(Merge(NameArg(), VersionArg(), new JsonObject
                {
                    ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("install", "update", "remove"), ["description"] = "install, update or remove" },
                }), "name", "action"),
                RequiredPermissions = Read,
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, _, ct) => Guarded(async () =>
                {
                    var plan = await PlanOf(McpSchema.GetString(args, "action")!, args, ct);
                    return Done(Node(plan),
                        $"{(plan.Ok ? "Can be done" : "Cannot be done as is")}: {plan.Action} {plan.Plugin.Name}{(plan.Plugin.Version != null ? " " + plan.Plugin.Version : "")}; " +
                        $"{plan.Install.Count} to install, {plan.Update.Count} to update, {plan.Dependents.Count} dependent(s), {plan.Conflicts.Count} conflict(s)" +
                        (plan.Ok ? "" : "\n" + CliAdminCommandProcessor.PlanProblems(plan)));
                }),
            },
            new()
            {
                Name = "plugins_install",
                Description = "Install a server plugin from the Plugin store with the plugins it requires (withDependencies false: alone); refused when the plan has conflicts; it runs after a restart. Show the plan to the person first (the preview)",
                InputSchema = Schema(Merge(NameArg(), VersionArg(), new JsonObject
                {
                    ["withDependencies"] = McpSchema.Property("boolean", "Install the plugins it requires too (default true)", true),
                }), "name"),
                RequiredPermissions = Change,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false },
                PreviewAsync = Preview("install"),
                CallAsync = (args, ctx, ct) => Guarded(async () =>
                {
                    if (Refusal(ctx, QdRoutePolicy.PluginsInstall) is { } refused) return Refused(refused);
                    var r = await market.InstallPluginAsync(Str(args, "name"), Str(args, "version"), ActorOf(ctx),
                        new ServerPluginChangeOptions { Dependencies = McpSchema.GetBoolean(args, "withDependencies") != false }, ct);
                    var withIt = (r.Installed ?? []).Where(i => i.Name != r.Name).ToList();
                    var text = $"Installed {r.Name} {r.Version}{(withIt.Count > 0 ? " with " + string.Join(", ", withIt.Select(i => $"{i.Name} {i.Version}")) : "")}. " +
                               (r.RestartRequired == true ? RestartText : "No restart needed.");
                    return Done(Node(r), text, RestartBlocks(r.RestartRequired == true));
                }),
            },
            new()
            {
                Name = "plugins_update",
                Description = "Update an installed server plugin to the newest compatible version (or version) with what it requires; refused when installed plugins need the current version, unless force; it runs after a restart",
                InputSchema = Schema(Merge(NameArg(), VersionArg(), new JsonObject
                {
                    ["force"] = McpSchema.Property("boolean", "Update even when installed plugins require the current version"),
                }), "name"),
                RequiredPermissions = Change,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false },
                PreviewAsync = Preview("update"),
                CallAsync = (args, ctx, ct) => Guarded(async () =>
                {
                    if (Refusal(ctx, QdRoutePolicy.PluginsInstall) is { } refused) return Refused(refused);
                    var r = await market.UpdatePluginAsync(Str(args, "name"), Str(args, "version"), ActorOf(ctx),
                        new ServerPluginChangeOptions { Force = McpSchema.GetBoolean(args, "force") == true }, ct);
                    if (r.Changed == false) return Done(Node(r), $"{r.Name} is already at {r.Version}.");
                    return Done(Node(r), $"Updated {r.Name} from {r.PreviousVersion} to {r.Version}. {(r.RestartRequired == true ? RestartText : "No restart needed.")}",
                        RestartBlocks(r.RestartRequired == true));
                }),
            },
            new()
            {
                Name = "plugins_remove",
                Description = "Remove a server plugin installed from the Plugin store; refused while installed plugins require it, unless force; it runs until a restart. Cannot be undone",
                InputSchema = Schema(Merge(NameArg(), new JsonObject
                {
                    ["force"] = McpSchema.Property("boolean", "Remove it even when installed plugins require it"),
                }), "name"),
                RequiredPermissions = Change,
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = true },
                PreviewAsync = Preview("remove"),
                CallAsync = (args, ctx, ct) => Guarded(async () =>
                {
                    if (Refusal(ctx, QdRoutePolicy.PluginsInstall) is { } refused) return Refused(refused);
                    var r = await market.RemovePluginAsync(Str(args, "name"), ActorOf(ctx), new ServerPluginChangeOptions { Force = McpSchema.GetBoolean(args, "force") == true });
                    return Done(Node(r), $"Removed {r.Name} ({r.Package}@{r.Version}). {(r.RestartRequired == true ? RestartText : "No restart needed.")}",
                        RestartBlocks(r.RestartRequired == true));
                }),
            },
        };

        if (config != null)
        {
            tools.Add(new McpToolDefinition
            {
                Name = "plugins_settings_get",
                Description = "The settings of a plugin as <section>.<key>: value, default, type; a secret shows only { secret: true, set } and never its value",
                InputSchema = Schema(new JsonObject
                {
                    ["plugin"] = McpSchema.Property("string", "The plugin (plugins_installed)"),
                    ["section"] = McpSchema.Property("string", "Only this section (optional)"),
                }, "plugin"),
                RequiredPermissions = [QdRoutePolicy.AdminAccess, QdConfigPermissions.Read],
                Annotations = McpToolAnnotations.ReadOnly,
                CallAsync = (args, ctx, ct) => Guarded(async () =>
                {
                    var plugin = Str(args, "plugin") ?? "";
                    try
                    {
                        var provider = await SettingsProvider(plugin, ctx, ct);
                        if (provider == null) return McpToolResult.Error($"{plugin} has no settings (not installed, not loaded, or it registers none)");
                        var view = await config.GetAsync(provider, ConfigContextOf(ctx), ct);
                        var section = Str(args, "section");
                        var settings = view.Sections.Where(s => section == null || s.Id == section).SelectMany(s => s.Entries.Select(e => EntryView(s.Id, e))).ToList();
                        var values = new JsonObject();
                        foreach (var s in settings)
                            values[s["key"]!.GetValue<string>()] = s["secret"] != null ? new JsonObject { ["secret"] = true, ["set"] = s["set"]!.GetValue<bool>() } : s["value"]?.DeepClone();
                        var lines = settings.Select(s => $"{s["key"]} = {(s["secret"] != null ? (s["set"]!.GetValue<bool>() ? "(secret, set)" : "(secret, not set)") : s["value"]?.ToJsonString() ?? "null")}");
                        return Done(new JsonObject { ["plugin"] = plugin, ["provider"] = provider, ["values"] = values, ["settings"] = new JsonArray(settings.Select(s => (JsonNode)s).ToArray()) },
                            $"{plugin}: {settings.Count} setting(s)\n{string.Join('\n', lines)}");
                    }
                    catch (QdConfigException ex)
                    {
                        return ConfigError(ex);
                    }
                }),
            });
            tools.Add(new McpToolDefinition
            {
                Name = "plugins_settings_set",
                Description = "Change settings of a plugin: values maps <section>.<key> to the new value (null resets to the default). A secret setting takes only a secret:// reference to a secret of the vault, never the value; answers per-key errors when invalid",
                InputSchema = Schema(new JsonObject
                {
                    ["plugin"] = McpSchema.Property("string", "The plugin (plugins_installed)"),
                    ["values"] = McpSchema.Property("object", "<section>.<key> to the new value"),
                }, "plugin", "values"),
                RequiredPermissions = [QdRoutePolicy.AdminAccess, QdConfigPermissions.Write],
                Annotations = new McpToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = true },
                CallAsync = (args, ctx, ct) => Guarded(async () =>
                {
                    if (Refusal(ctx, QdConfigPermissions.Write) is { } refused) return Refused(refused);
                    var plugin = Str(args, "plugin") ?? "";
                    try
                    {
                        var provider = await SettingsProvider(plugin, ctx, ct);
                        if (provider == null) return McpToolResult.Error($"{plugin} has no settings (not installed, not loaded, or it registers none)");
                        // The assistant's own settings: the provider the plugin resolves to counts, not only the name it was asked by
                        if (AssistantProvider.IsMatch(provider)) return McpToolResult.Error("The assistant cannot change its own settings.");
                        var values = args["values"] as JsonObject ?? [];
                        var context = ConfigContextOf(ctx);
                        var view = await config.GetAsync(provider, context, ct);
                        var bySection = new Dictionary<string, Dictionary<string, JsonNode?>>();
                        var problems = new Dictionary<string, string>();
                        foreach (var (path, value) in values)
                        {
                            var dot = path.IndexOf('.');
                            var sectionId = dot > 0 ? path[..dot] : view.Sections.Count == 1 ? view.Sections[0].Id : null;
                            var key = dot > 0 ? path[(dot + 1)..] : path;
                            var entry = view.Sections.FirstOrDefault(s => s.Id == sectionId)?.Entries.FirstOrDefault(e => e.Key == key);
                            if (sectionId == null || entry == null)
                            {
                                problems[path] = $"unknown setting of {plugin}: write <section>.<key>";
                                continue;
                            }
                            var next = value?.DeepClone();
                            if (entry.Type == QdConfigEntryTypes.Secret || entry.Sensitive)
                            {
                                if (value == null) next = null;
                                else if (value is JsonValue v && v.TryGetValue<string>(out var text) && QdSecretReferences.IsReference(text))
                                    next = new JsonObject { ["secretRef"] = text[QdSecretConstants.ReferencePrefix.Length..] };
                                else
                                {
                                    problems[path] = $"{key} {SecretMessage}";
                                    continue;
                                }
                            }
                            if (!bySection.TryGetValue(sectionId, out var changes)) bySection[sectionId] = changes = [];
                            changes[key] = next;
                        }
                        if (problems.Count > 0)
                            return McpToolResult.Error($"nothing changed: {string.Join("; ", problems.Select(p => $"{p.Key}: {p.Value}"))}", null,
                                new JsonObject { ["errors"] = JsonSerializer.SerializeToNode(problems) });
                        if (bySection.Count == 0) return McpToolResult.Error("nothing to change: values is empty");
                        var changed = new List<string>();
                        var restart = false;
                        foreach (var (sectionId, changes) in bySection)
                        {
                            var result = await config.UpdateAsync(provider, sectionId, new QdConfigUpdateRequest { Changes = changes }, context, ct);
                            changed.AddRange(changes.Keys.Select(k => $"{sectionId}.{k}"));
                            restart |= result.RequiresRestart;
                        }
                        var structured = new JsonObject { ["plugin"] = plugin, ["provider"] = provider, ["changed"] = new JsonArray(changed.Select(c => (JsonNode)c).ToArray()) };
                        if (restart) structured["requiresRestart"] = true;
                        return Done(structured, $"Changed {string.Join(", ", changed)}{(restart ? ". A restart is needed to apply it." : ".")}");
                    }
                    catch (QdConfigException ex)
                    {
                        return ConfigError(ex);
                    }
                }),
            });
        }
        return Task.FromResult<IReadOnlyList<McpToolDefinition>>(tools);
    }
}
