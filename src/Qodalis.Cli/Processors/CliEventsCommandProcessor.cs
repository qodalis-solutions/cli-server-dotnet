using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Events;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Processors;

/// <summary>
/// <c>events</c>: the event catalog and publishing from the terminal. <c>events catalog [--q] [--page] [--size] [--json]</c>
/// needs <c>events:read</c>, <c>events publish &lt;type&gt; [--data &lt;json&gt;]</c> needs <c>events:publish</c>; the published
/// event's source is <c>manual</c> and its audience the catalog entry's permission, else everyone. Registered by the server
/// (unless the host registered its own <c>events</c>).
/// </summary>
public sealed class CliEventsCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <summary>See the catalog: <c>events:read</c>.</summary>
    public const string ReadPermission = "events:read";

    /// <summary>Publish an event by hand: <c>events:publish</c>.</summary>
    public const string PublishPermission = "events:publish";

    private readonly CatalogProcessor _catalog;
    private readonly Func<CliPrincipal?> _caller;

    /// <param name="catalog">The event catalog.</param>
    /// <param name="bus">The server's bus (null: <c>publish</c> fails).</param>
    /// <param name="caller">The command's caller (the signed-in user of the request or the ambient caller); null: not signed in.</param>
    public CliEventsCommandProcessor(ICliEventCatalog catalog, Func<ICliEventBus?> bus, Func<CliPrincipal?>? caller = null)
    {
        _caller = caller ?? (() => null);
        _catalog = new CatalogProcessor(catalog);
        Processors = [_catalog, new PublishProcessor(catalog, bus)];
    }

    /// <inheritdoc />
    public override string Command { get; set; } = "events";
    /// <inheritdoc />
    public override string Description { get; set; } = "Server events: the catalog of event types, and publishing one";
    /// <inheritdoc />
    public override string? Module { get; set; } = "events";
    /// <inheritdoc />
    public override string? Icon { get; set; } = "📣";

    /// <summary>Without a sub-command: the catalog (the root has no permission of its own, so it is checked here).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        if (_caller() is { } principal && !principal.Can(ReadPermission))
        {
            output.Error($"Error: forbidden: missing permission {ReadPermission}");
            return Task.FromResult(1);
        }
        return _catalog.HandleOutputAsync(command, output, cancellationToken);
    }

    /// <summary>The text of an argument whatever its source (the web CLI sends JSON values, the plugin executor strings).</summary>
    internal static string? Arg(CliProcessCommand command, string name)
    {
        if (!command.Args.TryGetValue(name, out var value)) return null;
        return value switch
        {
            null => null,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonElement e => e.GetRawText(),
            bool b => b ? "true" : "false",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
        };
    }

    private static bool Flag(CliProcessCommand command, string name) => Arg(command, name) is "true" or "True" or "";

    private static int Int(CliProcessCommand command, string name, int fallback, int min, int max) =>
        int.TryParse(Arg(command, name), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n : fallback;

    private sealed class CatalogProcessor(ICliEventCatalog catalog) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = "catalog";
        public override string Description { get; set; } = "Lists the event types the server and its plugins publish, sorted by type";
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [ReadPermission];

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor { Name = "q", Description = "Text in the type or the description", Type = CommandParameterType.String },
            new CliCommandParameterDescriptor { Name = "page", Description = "Page, from 1", Type = CommandParameterType.Number, DefaultValue = 1 },
            new CliCommandParameterDescriptor { Name = "size", Description = "Rows per page (1 to 100)", Type = CommandParameterType.Number, DefaultValue = 20 },
            new CliCommandParameterDescriptor { Name = "json", Description = "Print the result as JSON", Type = CommandParameterType.Boolean },
        ];

        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var q = Arg(command, "q");
            var page = Int(command, "page", 1, 1, 1_000_000);
            var size = Int(command, "size", 20, 1, 100);
            var all = catalog.Search(q is "true" ? null : q);
            var items = all.Skip((page - 1) * size).Take(size).ToList();
            if (Flag(command, "json"))
            {
                output.Text(JsonSerializer.Serialize(new { items, total = all.Count }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
                return Task.FromResult(0);
            }
            if (items.Count == 0)
            {
                output.Info("No events.");
                return Task.FromResult(0);
            }
            output.Table(items.Select(e => new object?[] { e.Type, e.Group, e.Source, e.Permission ?? "", e.Description }),
                [Col.Code("Type"), Col.Text("Group"), Col.Text("Source"), Col.Code("Permission"), Col.Text("Description")],
                new CliTableOptions { Page = new CliPageRequest((page - 1) * size, size), Total = all.Count });
            return Task.FromResult(0);
        }
    }

    private sealed class PublishProcessor(ICliEventCatalog catalog, Func<ICliEventBus?> bus) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        private static readonly Regex TypePattern = new(@"^[^\s:*]+:[^\s*]+$", RegexOptions.CultureInvariant);

        public override string Command { get; set; } = "publish";
        public override string Description { get; set; } =
            "Publishes an event (events publish <type> [--data <json>]); the audience is the catalog entry's permission, else everyone";
        public override bool? ValueRequired { get; set; } = true;
        public override bool? AcceptsRawInput { get; set; } = true;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [PublishPermission];

        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            new CliCommandParameterDescriptor { Name = "data", Description = "The event data, a JSON object", Type = CommandParameterType.String },
        ];

        public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            static int Fail(ICliOutput o, string text)
            {
                o.Error($"Error: {text}");
                return 1;
            }
            var type = CliValueHelpers.GetPositionals(command).FirstOrDefault();
            if (string.IsNullOrEmpty(type)) return Fail(output, "usage: events publish <type> [--data <json>]");
            if (!TypePattern.IsMatch(type)) return Fail(output, $"invalid event type: {type} (namespace:name)");
            JsonElement data = default;
            var hasData = false;
            if (command.Args.TryGetValue("data", out var rawValue) && rawValue is not null)
            {
                var raw = rawValue is JsonElement { ValueKind: JsonValueKind.Object } obj ? obj.GetRawText() : Arg(command, "data");
                if (!string.IsNullOrEmpty(raw) && raw != "true")
                {
                    try
                    {
                        data = JsonDocument.Parse(raw).RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        return Fail(output, "--data is not valid JSON");
                    }
                    if (data.ValueKind != JsonValueKind.Object) return Fail(output, "--data must be a JSON object");
                    hasData = true;
                }
            }
            var events = bus();
            if (events == null) return Fail(output, "the event bus is not available");
            var declared = catalog.Find(type);
            // A type another plugin declares is its own unless it says publishable: nobody forges it by hand
            if (declared is { Publishable: false }) return Fail(output, $"the event type {type} is reserved: only the {declared.Source} plugin publishes it");
            var permission = declared?.Permission;
            await events.PublishAsync(type, hasData ? data : null,
                string.IsNullOrEmpty(permission) ? null : CliEventAudience.WithPermission(permission),
                new CliEventPublishOptions(Source: CliEventPublishOptions.ManualSource), cancellationToken);
            output.Success($"Published {type}.");
            return 0;
        }
    }
}
