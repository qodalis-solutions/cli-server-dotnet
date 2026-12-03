using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Models;

namespace Qodalis.Cli.Config;

/// <summary>
/// <c>config</c>: the server's configuration from the terminal. <c>list</c>, <c>get &lt;provider&gt;[.&lt;section&gt;[.&lt;key&gt;]]</c>,
/// <c>set &lt;provider&gt;.&lt;section&gt;.&lt;key&gt; &lt;value&gt; [--expected-version v]</c>, <c>reset &lt;provider&gt;.&lt;section&gt;.&lt;key&gt;</c>.
/// <c>config:read</c> for the command, <c>config:write</c> for set and reset; secrets are accepted, never printed.
/// </summary>
public sealed class CliConfigCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    private readonly ConfigListProcessor _list;

    /// <param name="service">The server's configuration.</param>
    /// <param name="context">The caller of the command (protected servers), as a config context.</param>
    public CliConfigCommandProcessor(ICliConfigService service, Func<CliConfigContext> context)
    {
        _list = new ConfigListProcessor(service, context);
        Processors =
        [
            _list,
            new ConfigGetProcessor(service, context),
            new ConfigSetProcessor(service, context),
            new ConfigResetProcessor(service, context),
        ];
    }

    public override string Command { get; set; } = "config";
    public override string Description { get; set; } = "The server's configuration: list providers, show, change and reset settings";
    public override string? Module { get; set; } = "config";
    public override string? Icon { get; set; } = "⚙️";
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [CliConfigPermissions.Read];

    /// <summary><c>config</c> alone: the list.</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) =>
        _list.HandleOutputAsync(command, output, cancellationToken);

    /// <summary>A value as printed: strings as they are, anything else as JSON; secrets as set / not set.</summary>
    public static string FormatValue(JsonNode? value, bool sensitive = false, bool? isSet = null)
    {
        if (sensitive) return isSet == true ? "(set)" : "(not set)";
        if (value == null) return "(none)";
        return CliConfigValues.AsString(value) ?? value.ToJsonString();
    }

    internal static string FormatValue(CliConfigEntryView entry) => FormatValue(entry.Value, entry.Sensitive, entry.IsSet);

    internal static string ErrorText(Exception ex)
    {
        if (ex is CliConfigException config)
        {
            var lines = new List<string> { $"Error: {config.Message}{(config.Version != null ? $" (current version {config.Version})" : "")}" };
            foreach (var (key, message) in config.Errors ?? new Dictionary<string, string>()) lines.Add($"  {key}: {message}");
            return string.Join('\n', lines);
        }
        return $"Error: {ex.Message}";
    }

    internal static string? ExpectedVersionOf(CliProcessCommand command)
    {
        // --expected-version: not --version, which the web CLI answers itself; raw API callers may still send it
        foreach (var name in new[] { "expected-version", "version" })
        {
            if (command.Args == null || !command.Args.TryGetValue(name, out var value) || value == null) continue;
            var text = value switch
            {
                JsonElement { ValueKind: JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null } => null,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                JsonElement e => e.GetRawText(),
                bool => null,
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString(),
            };
            if (!string.IsNullOrEmpty(text)) return text;
        }
        return null;
    }

    internal sealed record ConfigPath(CliConfigProviderView Provider, CliConfigSectionView? Section, string? Key);

    /// <summary>
    /// Resolves <c>provider[.section[.key]]</c>: the provider id has no dots; the section is the longest section id the
    /// rest starts with (ids and keys may contain dots).
    /// </summary>
    internal static async Task<ConfigPath> ResolvePathAsync(ICliConfigService service, CliConfigContext context, string path,
        CancellationToken cancellationToken)
    {
        var parts = path.Split('.');
        var provider = await service.GetAsync(parts[0], context, cancellationToken);
        var rest = string.Join('.', parts.Skip(1));
        if (rest.Length == 0) return new ConfigPath(provider, null, null);
        var section = provider.Sections
            .Where(s => rest == s.Id || rest.StartsWith(s.Id + ".", StringComparison.Ordinal))
            .OrderByDescending(s => s.Id.Length)
            .FirstOrDefault() ?? throw new InvalidOperationException($"unknown config section: {parts[0]}.{rest}");
        var key = rest.Length > section.Id.Length ? rest[(section.Id.Length + 1)..] : null;
        return new ConfigPath(provider, section, string.IsNullOrEmpty(key) ? null : key);
    }

    /// <summary>A section's title: <c>cors.cors  CORS  (version 3)</c>, <c>(read-only)</c> without a version.</summary>
    internal static string SectionTitle(string provider, CliConfigSectionView section) =>
        $"{provider}.{section.Id}{(section.Title != section.Id ? $"  {section.Title}" : "")}{(section.Version != null ? $"  (version {section.Version})" : "  (read-only)")}";

    /// <summary>
    /// A section as a panel: a table Key, Value, Type, Source, Mutable (bool), Restart (bool), each row opening
    /// <c>config get</c>; <c>(no settings)</c> when empty.
    /// </summary>
    internal static void WriteSection(ICliOutput output, string provider, CliConfigSectionView section)
    {
        output.Panel(SectionTitle(provider, section), inner =>
        {
            if (section.Entries.Count == 0)
            {
                inner.Text("(no settings)");
                return;
            }
            inner.Table(section.Entries.Select(e => new object?[] { e.Key, FormatValue(e), e.Type, e.Source, e.Mutable, e.RequiresRestart }),
                [Col.Code("Key"), Col.Text("Value"), Col.Text("Type"), Col.Text("Source"), Col.Bool("Mutable"), Col.Bool("Restart")],
                new CliTableOptions { RowCommand = row => $"config get {provider}.{section.Id}.{((object?[])row)[0]}" });
        });
    }

    /// <summary>One setting: a heading (its path), a typed key-value, the action Reset when it can change.</summary>
    internal static void WriteEntry(ICliOutput output, string provider, CliConfigSectionView section, CliConfigEntryView e)
    {
        var path = $"{provider}.{section.Id}.{e.Key}";
        output.Heading(path, icon: e.Sensitive ? CliIcons.Key : null);
        var rules = new List<string>();
        if (e.Validation is { } v)
        {
            if (v.Required == true) rules.Add("required");
            if (v.Min is { } min) rules.Add($"min {min.ToString(CultureInfo.InvariantCulture)}");
            if (v.Max is { } max) rules.Add($"max {max.ToString(CultureInfo.InvariantCulture)}");
            if (v.Pattern != null) rules.Add($"pattern {v.Pattern}");
            if (v.Options is { Count: > 0 } options) rules.Add($"one of {string.Join(", ", options)}");
        }
        var entries = new List<KeyValuePair<string, object?>> { new("Label", e.Label) };
        if (!string.IsNullOrEmpty(e.Description)) entries.Add(new("Description", e.Description));
        entries.Add(new("Type", e.Type));
        entries.Add(new("Value", FormatValue(e)));
        if (!e.Sensitive) entries.Add(new("Default", FormatValue(e.Default)));
        entries.Add(new("Source", e.Source));
        entries.Add(new("Origin", e.Origin ?? "default"));
        entries.Add(new("Mutable", CliTyped.Bool(e.Mutable)));
        entries.Add(new("Restart required", CliTyped.Bool(e.RequiresRestart)));
        if (rules.Count > 0) entries.Add(new("Validation", string.Join("; ", rules)));
        if (section.Version != null) entries.Add(new("Version", section.Version));
        output.KeyValue(entries);
        if (e.Mutable && section.Version != null)
            output.Actions([new CliAction { Label = "Reset", Command = $"config reset {path}" }]);
    }

    /// <summary>A config error as one error text (exit code 1).</summary>
    internal static int WriteError(ICliOutput output, Exception ex)
    {
        output.Error(ErrorText(ex));
        return 1;
    }

    /// <summary>An error text (exit code 1).</summary>
    internal static int WriteError(ICliOutput output, string text)
    {
        output.Error(text);
        return 1;
    }

    internal static CliCommandParameterDescriptor ExpectedVersionParameter() => new()
    {
        Name = "expected-version",
        Description = "The section version the change is based on (refused when stale)",
        Required = false,
        Type = CommandParameterType.String,
    };
}

internal sealed class ConfigListProcessor(ICliConfigService service, Func<CliConfigContext> context) : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "list";
    public override string Description { get; set; } = "Lists the config providers, the store each saves changes to, and their sections";
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [CliConfigPermissions.Read];

    /// <summary>
    /// Output v2: a key-value Default store, then a table Provider, Title, Section, Settings (number), Version, Writable
    /// (bool), Store, From; one row per section (a provider without sections has one row), each opening <c>config get</c>.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var providers = await service.ListAsync(context(), cancellationToken);
            output.KeyValue([new KeyValuePair<string, object?>("Default store", CliConfigStoreHelpers.DescribeLine(service.DescribeDefaultStore()))]);
            if (providers.Count == 0)
            {
                output.Info("No config providers.");
                return 0;
            }
            var rows = new List<object?[]>();
            var commands = new List<string>();
            foreach (var p in providers)
            {
                var store = p.Store != null ? CliConfigStoreHelpers.DescribeName(p.Store) : "";
                var from = p.Storage.Sources.Count > 0 ? string.Join(", ", p.Storage.Sources) : "";
                if (p.Sections.Count == 0)
                {
                    rows.Add([p.Id, p.Title, "", null, "", p.Writable, store, from]);
                    commands.Add($"config get {p.Id}");
                }
                foreach (var s in p.Sections)
                {
                    rows.Add([p.Id, p.Title, s.Id, s.Entries.Count, s.Version ?? "", p.Writable, store, from]);
                    commands.Add($"config get {p.Id}.{s.Id}");
                }
            }
            var index = 0;
            output.Table(rows,
                [Col.Text("Provider"), Col.Text("Title"), Col.Text("Section"), Col.Number("Settings"), Col.Text("Version"), Col.Bool("Writable"), Col.Text("Store"), Col.Text("From")],
                new CliTableOptions { RowCommand = _ => commands[index++] });
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CliConfigCommandProcessor.WriteError(output, ex);
        }
    }
}

internal sealed class ConfigGetProcessor(ICliConfigService service, Func<CliConfigContext> context) : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "get";
    public override string Description { get; set; } = "Shows a provider, a section or one setting: config get <provider>[.<section>[.<key>]]";
    public override bool? ValueRequired { get; set; } = true;
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [CliConfigPermissions.Read];
    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("config get cors", "Every section of the cors provider"),
        new("config get cors.cors.allowedOrigins", "One setting with its default, source and rules"),
    ];

    /// <summary>
    /// Output v2: a provider: a heading (id and title), its description, a panel per section; a section: its panel;
    /// a setting: a heading, a typed key-value and the action Reset.
    /// </summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var path = CliValueHelpers.GetPositionals(command).FirstOrDefault();
            if (string.IsNullOrEmpty(path)) return CliConfigCommandProcessor.WriteError(output, "Error: usage: config get <provider>[.<section>[.<key>]]");
            var (provider, section, key) = await CliConfigCommandProcessor.ResolvePathAsync(service, context(), path, cancellationToken);
            if (section == null)
            {
                output.Heading($"{provider.Id}  {provider.Title}");
                if (!string.IsNullOrEmpty(provider.Description)) output.Text(provider.Description);
                foreach (var s in provider.Sections) CliConfigCommandProcessor.WriteSection(output, provider.Id, s);
                return 0;
            }
            if (key == null)
            {
                CliConfigCommandProcessor.WriteSection(output, provider.Id, section);
                return 0;
            }
            var entry = section.Entries.FirstOrDefault(e => e.Key == key);
            if (entry == null) return CliConfigCommandProcessor.WriteError(output, $"Error: unknown setting: {provider.Id}.{section.Id}.{key}");
            CliConfigCommandProcessor.WriteEntry(output, provider.Id, section, entry);
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CliConfigCommandProcessor.WriteError(output, ex);
        }
    }
}

internal sealed class ConfigSetProcessor(ICliConfigService service, Func<CliConfigContext> context) : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "set";
    public override string Description { get; set; } = "Changes a setting: config set <provider>.<section>.<key> <value> [--expected-version v]";
    public override bool? ValueRequired { get; set; } = true;
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [CliConfigPermissions.Write];
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [CliConfigCommandProcessor.ExpectedVersionParameter()];
    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("config set cors.cors.allowedOrigins https://app.example.com,http://localhost:*", "A list: comma-separated or a JSON array"),
        new("config set mcp.mcp.readOnly true --expected-version 3", "Refused when the section changed since version 3"),
        new("config set custom.custom.motd \"Hello there\"", "A free key of the custom provider"),
    ];

    /// <summary>Output v2: a success text, and a callout warning when the change needs a restart.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var positionals = CliValueHelpers.GetPositionals(command);
            if (positionals.Count < 2 || string.IsNullOrEmpty(positionals[0]))
                return CliConfigCommandProcessor.WriteError(output, "Error: usage: config set <provider>.<section>.<key> <value> [--expected-version v]");
            var ctx = context();
            var (provider, section, key) = await CliConfigCommandProcessor.ResolvePathAsync(service, ctx, positionals[0], cancellationToken);
            if (section == null || key == null) return CliConfigCommandProcessor.WriteError(output, "Error: name a setting: <provider>.<section>.<key>");
            var text = string.Join(' ', positionals.Skip(1));
            var entry = section.Entries.FirstOrDefault(e => e.Key == key);
            JsonNode? value;
            try
            {
                if (entry != null)
                {
                    value = CliConfigValues.ParseInput(entry.Type, text);
                }
                else
                {
                    // A new key of a free section: JSON when it parses (numbers, booleans, lists), else the text
                    try
                    {
                        value = JsonNode.Parse(text);
                    }
                    catch (JsonException)
                    {
                        value = JsonValue.Create(text);
                    }
                }
            }
            catch (FormatException ex)
            {
                return CliConfigCommandProcessor.WriteError(output, $"Error: validation failed\n  {key}: {ex.Message}");
            }
            var result = await service.UpdateAsync(provider.Id, section.Id, new CliConfigUpdateRequest
            {
                Changes = new Dictionary<string, JsonNode?> { [key] = value },
                Version = CliConfigCommandProcessor.ExpectedVersionOf(command),
            }, ctx, cancellationToken);
            var updated = result.Section.Entries.FirstOrDefault(e => e.Key == key);
            var shown = updated != null ? CliConfigCommandProcessor.FormatValue(updated) : "";
            output.Success($"Updated {provider.Id}.{section.Id}.{key}{(shown != "" ? $" = {shown}" : "")} (version {result.Version})");
            if (result.RequiresRestart) output.Callout("warning", "Restart the server for the change to take effect.");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CliConfigCommandProcessor.WriteError(output, ex);
        }
    }
}

internal sealed class ConfigResetProcessor(ICliConfigService service, Func<CliConfigContext> context) : CliCommandProcessor, ICliOutputCommandProcessor
{
    public override string Command { get; set; } = "reset";
    public override string Description { get; set; } = "Resets a setting to its default (clears a secret, removes a free key): config reset <provider>.<section>.<key>";
    public override bool? ValueRequired { get; set; } = true;
    public override IEnumerable<string>? RequiredPermissions { get; set; } = [CliConfigPermissions.Write];
    public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [CliConfigCommandProcessor.ExpectedVersionParameter()];
    public override IEnumerable<CliCommandExample>? Examples { get; set; } =
    [
        new("config reset cors.cors.allowedOrigins", "Back to the origins the server was started with"),
    ];

    /// <summary>Output v2: a success text, and a callout warning when the change needs a restart.</summary>
    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var path = CliValueHelpers.GetPositionals(command).FirstOrDefault();
            if (string.IsNullOrEmpty(path)) return CliConfigCommandProcessor.WriteError(output, "Error: usage: config reset <provider>.<section>.<key>");
            var ctx = context();
            var (provider, section, key) = await CliConfigCommandProcessor.ResolvePathAsync(service, ctx, path, cancellationToken);
            if (section == null || key == null) return CliConfigCommandProcessor.WriteError(output, "Error: name a setting: <provider>.<section>.<key>");
            var result = await service.UpdateAsync(provider.Id, section.Id, new CliConfigUpdateRequest
            {
                Changes = new Dictionary<string, JsonNode?> { [key] = null },
                Version = CliConfigCommandProcessor.ExpectedVersionOf(command),
            }, ctx, cancellationToken);
            var updated = result.Section.Entries.FirstOrDefault(e => e.Key == key);
            output.Success($"Reset {provider.Id}.{section.Id}.{key}{(updated != null ? $" = {CliConfigCommandProcessor.FormatValue(updated)}" : "")} (version {result.Version})");
            if (result.RequiresRestart) output.Callout("warning", "Restart the server for the change to take effect.");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CliConfigCommandProcessor.WriteError(output, ex);
        }
    }
}
