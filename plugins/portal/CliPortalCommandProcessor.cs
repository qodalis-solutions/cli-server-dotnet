using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Config;
using Qodalis.Server.Models;

namespace Qodalis.Server.Plugin.Portal;

/// <summary>
/// <c>portal</c> (= <c>portal status</c>) <c>[--json]</c>: the portal's path, site, sections and branding. Needs
/// <c>config:read</c> (it shows the portal's settings, as <c>config get portal</c> does); the portal itself stays public.
/// The branding is changed with <c>config set portal.branding.&lt;key&gt;</c>.
/// </summary>
public sealed class CliPortalCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    /// <summary>The module the command belongs to.</summary>
    public const string ModuleName = "portal";

    /// <summary>The last line of the status, and part of the command's description.</summary>
    public const string BrandingHint = "Change the branding with config set portal.branding.<key> <value> (name, logoUrl, themeMode, footerLinks).";

    private static readonly CliCommandParameterDescriptor JsonParam =
        new() { Name = "json", Description = "Print the status as JSON (portal.json and the site)", Type = CommandParameterType.Boolean };

    private readonly StatusProcessor _status;

    public CliPortalCommandProcessor(IServiceProvider services)
    {
        _status = new StatusProcessor(() => services.GetRequiredService<PortalState>());
        Processors = [_status];
    }

    public override string Command { get; set; } = "portal";
    public override string Description { get; set; } = $"Documentation portal: path, site, sections and branding. {BrandingHint}";
    public override string? Module { get; set; } = ModuleName;
    public override string? Icon { get; set; } = "🌐";
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [QdConfigPermissions.Read];
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("portal", "The portal at a glance"),
        new("portal --json", "portal.json and the site as JSON"),
        new("config set portal.branding.name \"RateBell API\"", "Rename the site (no restart)"),
        new("config set portal.branding.themeMode dark", "Open the site in the dark theme"),
    ];

    public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default) =>
        _status.HandleAsync(command, cancellationToken);

    private static bool Flag(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var value) && value?.ToString() is "True" or "true" or "";

    /// <summary>
    /// The status as text (the v1 text of <c>portal status</c> before output v2): the mount, the site, the sections
    /// and the branding. Kept for callers; the command writes <see cref="Write"/>.
    /// </summary>
    public static string Format(JsonObject status)
    {
        var site = status["site"]!.AsObject();
        var lines = new List<string> { $"Portal: {(string?)site["path"]}" };
        var source = (string?)site["source"];
        if ((bool?)site["found"] == true && source != null)
        {
            var dir = (string?)site["dir"];
            lines.Add($"Site: found, {PortalSiteSources.Title(source)}{(dir != null ? $" ({dir})" : "")}");
        }
        else
        {
            lines.Add("Site: not found, the portal is not served (install @qodalis/server-portal or set SitePath)");
        }

        var docs = status["docs"] as JsonObject;
        var api = status["api"] as JsonObject;
        if (docs == null && api == null)
        {
            lines.Add("Sections: none (the site shows \"Nothing published yet\")");
        }
        else
        {
            lines.Add("Sections:");
            if (docs != null)
            {
                var pageCount = (int?)docs["pageCount"];
                var count = pageCount == null ? "" : $", {pageCount} {(pageCount == 1 ? "page" : "pages")}";
                lines.Add($"  docs  {(string?)docs["title"]}{count} ({(string?)docs["pages"]})");
            }
            if (api != null) lines.Add($"  api   {(string?)api["title"]} ({(string?)api["openapi"]})");
        }

        var links = status["footerLinks"]!.AsArray();
        var linksText = links.Count > 0
            ? string.Join(", ", links.Select(l => $"{(string?)l!["label"]} ({(string?)l["url"]})"))
            : "(none)";
        var logo = (string?)status["logo"];
        var logoText = logo == null
            ? "(none)"
            : logo.StartsWith("data:", StringComparison.Ordinal)
                ? $"{logo[..(logo.IndexOf(',') + 1)]}… ({logo.Length} characters)"
                : logo;
        lines.AddRange(
        [
            "Branding:",
            $"  name         {(string?)status["name"]}",
            $"  logoUrl      {logoText}",
            $"  themeMode    {(string?)status["theme"]!["mode"]}",
            $"  footerLinks  {linksText}",
            "",
            BrandingHint,
        ]);
        return string.Join('\n', lines);
    }

    /// <summary>A logo as shown: <c>(none)</c>, a data URL shortened to its header and length, else the URL.</summary>
    private static string DescribeLogo(string? logo) => logo == null
        ? "(none)"
        : logo.StartsWith("data:", StringComparison.Ordinal)
            ? $"{logo[..(logo.IndexOf(',') + 1)]}… ({logo.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)} characters)"
            : logo;

    /// <summary>Footer links as shown: <c>Terms (/terms), Blog (/blog)</c>, <c>(none)</c>.</summary>
    private static string DescribeLinks(JsonArray links) => links.Count > 0
        ? string.Join(", ", links.Select(l => $"{(string?)l!["label"]} ({(string?)l["url"]})"))
        : "(none)";

    /// <summary>
    /// The status as output v2: a key-value Portal, Site (status found / not found), Source and Directory (when
    /// found; no Directory for the embedded copy); a warning callout when the site is missing; a heading Sections and a table Section, Title, Pages, URL
    /// (or an info when there are none); a heading Branding and a key-value name, logoUrl, themeMode, footerLinks; the
    /// branding hint as an info callout; the action Branding -> <c>config get portal.branding</c>.
    /// </summary>
    public static void Write(ICliOutput output, JsonObject status)
    {
        var site = status["site"]!.AsObject();
        var source = (string?)site["source"];
        var found = (bool?)site["found"] == true && source != null;
        var entries = new List<KeyValueEntry>
        {
            new() { Key = "Portal", Value = (string?)site["path"] },
            new()
            {
                Key = "Site", Value = found ? "found" : "not found", Type = CliColumnTypes.Status,
                Tones = new() { ["found"] = CliTones.Success, ["not found"] = CliTones.Error },
            },
        };
        if (found)
        {
            entries.Add(new() { Key = "Source", Value = PortalSiteSources.Title(source!) });
            // the embedded copy has no folder
            if ((string?)site["dir"] is { } dir) entries.Add(new() { Key = "Directory", Value = dir });
        }
        output.KeyValue(entries);
        if (!found) output.Callout("warning", "The portal is not served: install @qodalis/server-portal or set SitePath.");

        output.Heading("Sections", level: 2);
        var docs = status["docs"] as JsonObject;
        var api = status["api"] as JsonObject;
        if (docs == null && api == null)
        {
            output.Info("No sections: the site shows \"Nothing published yet\".");
        }
        else
        {
            var rows = new List<object?[]>();
            if (docs != null) rows.Add(["docs", (string?)docs["title"], (int?)docs["pageCount"], (string?)docs["pages"]]);
            if (api != null) rows.Add(["api", (string?)api["title"], null, (string?)api["openapi"]]);
            output.Table(rows, [Col.Code("Section"), Col.Text("Title"), Col.Number("Pages"), Col.Code("URL", "url")]);
        }

        output.Heading("Branding", level: 2);
        output.KeyValue(new List<KeyValueEntry>
        {
            new() { Key = "name", Value = (string?)status["name"] },
            new() { Key = "logoUrl", Value = DescribeLogo((string?)status["logo"]) },
            new() { Key = "themeMode", Value = (string?)status["theme"]!["mode"] },
            new() { Key = "footerLinks", Value = DescribeLinks(status["footerLinks"]!.AsArray()) },
        });
        output.Callout("info", BrandingHint);
        output.Actions([new CliAction { Label = "Branding", Command = "config get portal.branding" }]);
    }

    /// <summary><c>portal</c> alone: the status.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        _status.HandleOutputAsync(command, output, cancellationToken);

    private sealed class StatusProcessor(Func<PortalState> state) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        private static readonly JsonSerializerOptions Indented = new(PortalState.JsonOptions) { WriteIndented = true };

        public override string Command { get; set; } = "status";
        public override string Description { get; set; } = "The portal: its path, the site, the sections and the branding";
        public override string? Module { get; set; } = ModuleName;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParam];

        public override IEnumerable<CliCommandExample>? Examples { get; set; } =
        [
            new("portal status", "The portal at a glance"),
            new("portal status --json", "portal.json and the site as JSON"),
        ];

        public override Task<string> HandleAsync(CliProcessCommand command, CancellationToken cancellationToken = default)
        {
            var status = state().Document(string.Empty, status: true);
            return Task.FromResult(Flag(command, "json") ? status.ToJsonString(Indented) : Format(status));
        }

        /// <summary>Output v2: see <see cref="Write"/>; <c>--json</c> the status as before.</summary>
        public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
        {
            var status = state().Document(string.Empty, status: true);
            if (Flag(command, "json")) output.Text(status.ToJsonString(Indented));
            else Write(output, status);
            return Task.FromResult(0);
        }
    }
}

/// <summary>
/// The portal module: describes the <c>portal</c> command (registered on its own with dependency injection, joined by
/// its <see cref="ICliCommandProcessor.Module"/>) on the Console's plugins page and in <c>admin plugins</c>.
/// </summary>
public sealed class PortalModule : CliModule
{
    public override string Name => CliPortalCommandProcessor.ModuleName;

    public override string Version { get; } = Qodalis.Server.Models.QdInstalledPlugin.FromAssembly(typeof(PortalModule).Assembly).Version ?? "1.0.0";

    public override string Description => "The documentation portal in the terminal: path, site, sections and branding";

    public override string? Icon => "🌐";

    public override IEnumerable<ICliCommandProcessor> Processors => [];
}
