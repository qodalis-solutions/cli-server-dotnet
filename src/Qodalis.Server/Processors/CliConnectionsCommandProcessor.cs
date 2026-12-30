using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Connections;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Connections;
using Qodalis.Server.Security;

namespace Qodalis.Server.Processors;

/// <summary>
/// <c>connections</c>: <c>list</c>, <c>show</c>, <c>add</c>, <c>set</c>, <c>rm</c>, <c>test</c>, <c>default</c> and <c>types</c>. Each sub-command needs the permission of its API route (an anonymous caller of a
/// server without sign-in is refused the administrator ones unless the host allows anonymous administration), also when nothing ran the executor's check first (a terminal), and no output
/// carries a secret value. A secret field comes with <c>--set key=value</c> or, in an interactive terminal, <c>--ask key</c> (no echo).
/// </summary>
public sealed partial class CliConnectionsCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    private readonly ListSub _list;

    internal CliConnectionsCommandProcessor(Func<QdConnectionsApi> api)
    {
        _list = new ListSub(api);
        Processors = [_list, new ShowSub(api), new AddSub(api), new SetSub(api), new RmSub(api), new TestSub(api), new DefaultSub(api), new TypesSub(api)];
    }

    public override string Command { get; set; } = "connections";
    public override string Description { get; set; } = "Connections to databases, Redis and other systems that settings and plugins pick by name";
    public override string? Module { get; set; } = "connections";
    public override string? Icon { get; set; } = "🔌";
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>Without a sub-command: the list (the root has no permission of its own, so it is checked there).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => _list.HandleOutputAsync(command, output, cancellationToken);

    private static int Fail(ICliOutput output, string message)
    {
        output.Error($"Error: {message}");
        return 1;
    }

    private static string? Text(CliProcessCommand command, string name) => CliEventsCommandProcessor.Arg(command, name) is { Length: > 0 } v && v != "true" ? v : null;

    private static string Printable(string? value) => ControlCharacters().Replace(value ?? "", " ");

    [GeneratedRegex("[\\u0000-\\u001f\\u007f-\\u009f]")]
    private static partial Regex ControlCharacters();

    private static CliCommandParameterDescriptor P(string name, string description, bool required = false, CommandParameterType type = CommandParameterType.String) =>
        new() { Name = name, Description = description, Required = required, Type = type };

    private static readonly CliCommandParameterDescriptor NameParameter = P("name", "The connection name", true);
    private static readonly CliCommandParameterDescriptor SetParameter = P("set", "A field: key=value (repeat it); secret://<name> points a secret field at a shared secret; key= clears the field");
    private static readonly CliCommandParameterDescriptor AskParameter = P("ask", "A secret field to ask for without echo (repeat it)");

    /// <summary>The values of an argument that may repeat: one text or a list.</summary>
    private static List<string> Many(CliProcessCommand command, string name)
    {
        if (!command.Args.TryGetValue(name, out var raw) || raw == null) return [];
        return raw switch
        {
            JsonElement { ValueKind: JsonValueKind.Array } e => [.. e.EnumerateArray().Select(i => i.ValueKind == JsonValueKind.String ? i.GetString()! : i.GetRawText())],
            JsonElement { ValueKind: JsonValueKind.String } e => [e.GetString()!],
            JsonElement => [],
            string s => [s],
            System.Collections.IEnumerable list => [.. list.Cast<object?>().Select(i => Convert.ToString(i, System.Globalization.CultureInfo.InvariantCulture) ?? "")],
            _ => [],
        };
    }

    /// <summary>The pairs of a repeated <c>--set key=value</c>, or the error text.</summary>
    private static (List<(string Key, string Value)>? Pairs, string? Error) SetPairs(CliProcessCommand command)
    {
        // `--set a=1 --set b=2` may arrive as a list; a terminal that keeps only the last `--set` still gets the rest as words after it (`--set a=1 b=2`)
        var extra = QdValueHelpers.GetPositionals(command).Skip(1).Where(w => w.Contains('='));
        var list = Many(command, "set").Concat(extra).ToList();
        var pairs = new List<(string, string)>();
        foreach (var item in list)
        {
            var at = item.IndexOf('=');
            if (at < 1) return (null, $"{Printable(item)} is not key=value");
            pairs.Add((item[..at], item[(at + 1)..]));
        }
        return (pairs, null);
    }

    /// <summary>A typed value of a field from the text of <c>--set key=value</c> (<c>secret://name</c> points a secret field at a shared secret; empty clears).</summary>
    private static JsonNode? FieldValue(QdConnectionTypeDescriptor? d, string key, string raw)
    {
        var f = d?.Fields.FirstOrDefault(x => x.Key == key);
        if (raw == "") return null;
        if (f?.Type == "secret" && QdSecretReferences.IsReference(raw)) return new JsonObject { ["secretRef"] = QdSecretReferences.NameOf(raw) };
        if (f?.Type == "number")
        {
            if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n) || double.IsInfinity(n)) return JsonValue.Create(raw);
            return n == Math.Floor(n) && Math.Abs(n) < 9e15 ? JsonValue.Create((long)n) : JsonValue.Create(n);
        }
        if (f?.Type == "boolean") return raw == "true" ? JsonValue.Create(true) : raw == "false" ? JsonValue.Create(false) : JsonValue.Create(raw);
        return JsonValue.Create(raw);
    }

    private static string? NameOf(CliProcessCommand command, ICliOutput output, string usage)
    {
        var name = Text(command, "name") ?? QdValueHelpers.GetPositionals(command).FirstOrDefault();
        if (string.IsNullOrEmpty(name))
        {
            Fail(output, $"usage: {usage}");
            return null;
        }
        if (!QdConnectionConstants.NamePattern.IsMatch(name))
        {
            Fail(output, $"{Printable(name)} is not a valid connection name");
            return null;
        }
        return name;
    }

    /// <summary>The patch of <c>--set</c> pairs, with the secret fields named by <c>--ask</c> asked without echo when the terminal can; null when it failed (the error is printed).</summary>
    private static async Task<JsonObject?> Patch(CliProcessCommand command, ICliOutput output, QdConnectionTypeDescriptor? d)
    {
        var (pairs, error) = SetPairs(command);
        if (pairs == null)
        {
            Fail(output, error!);
            return null;
        }
        var settings = new JsonObject();
        foreach (var (key, raw) in pairs) settings[key] = FieldValue(d, key, raw);
        foreach (var key in Many(command, "ask").Where(k => k.Length > 0))
        {
            var f = d?.Fields.FirstOrDefault(x => x.Key == key);
            if (f == null || f.Type != "secret")
            {
                Fail(output, $"{Printable(key)} is not a secret field of this type");
                return null;
            }
            if (!output.Interactive)
            {
                Fail(output, $"this terminal cannot ask for {Printable(key)}: pass --set {Printable(key)}=<value> (the terminal history keeps it)");
                return null;
            }
            var value = await output.PasswordAsync(f.Label ?? key);
            if (!string.IsNullOrEmpty(value)) settings[key] = value;
        }
        return settings;
    }

    /// <summary>A sub-command: the service must be started and the caller must hold the permission of the route.</summary>
    private abstract class Sub(Func<QdConnectionsApi> api, string command, string description, string permission) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = command;
        public override string Description { get; set; } = description;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [permission];

        public async Task<int> HandleOutputAsync(CliProcessCommand cmd, ICliOutput output, CancellationToken cancellationToken)
        {
            var a = api();
            if (a.Connections == null) return Fail(output, "the connections service is not started yet");
            // The rule of the route, also when nothing ran the executor's check first (a terminal)
            if (!a.Can(permission)) return Fail(output, $"forbidden: missing permission {permission}");
            try
            {
                return await Run(cmd, output, a, a.Connections);
            }
            catch (Exception e) when (e is QdConnectionException or QdSecretException)
            {
                return Fail(output, Printable(e.Message));
            }
        }

        protected abstract Task<int> Run(CliProcessCommand command, ICliOutput output, QdConnectionsApi api, QdConnections connections);
    }

    private sealed class ListSub(Func<QdConnectionsApi> api) : Sub(api, "list", "Lists the connections: name, type, kind, origin and which one is the default of its kind", QdRoutePolicy.ConnectionsRead)
    {
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [P("kind", "Only this kind (sql, redis, ...)")];

        protected override Task<int> Run(CliProcessCommand command, ICliOutput output, QdConnectionsApi api, QdConnections connections)
        {
            var (items, total) = connections.List(kind: Text(command, "kind"));
            if (items.Count == 0)
            {
                output.Info("No connections.");
                return Task.FromResult(0);
            }
            output.Table(
                items.Select(c => new object?[] { Printable(c.Name), c.Type, c.Kind, c.Origin, c.IsDefault ? "default" : "", c.LastTest != null ? (c.LastTest.Ok ? "ok" : "failed") : "", Printable(c.Description) }),
                [Col.Code("Name"), Col.Text("Type"), Col.Text("Kind"), Col.Text("Origin"), Col.Text("Default"), Col.Text("Last test"), Col.Text("Description")]);
            output.Info($"{total} connection(s)");
            return Task.FromResult(0);
        }
    }

    private sealed class ShowSub(Func<QdConnectionsApi> api) : Sub(api, "show", "Shows a connection and where it is used (never a secret value)", QdRoutePolicy.ConnectionsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [NameParameter];

        protected override Task<int> Run(CliProcessCommand command, ICliOutput output, QdConnectionsApi api, QdConnections connections)
        {
            var name = NameOf(command, output, "connections show <name>");
            if (name == null) return Task.FromResult(1);
            var c = connections.Get(name);
            if (c == null) return Task.FromResult(Fail(output, $"no connection {Printable(name)}"));
            var fields = new List<KeyValuePair<string, object?>>
            {
                new("Name", Printable(c.Name)), new("Type", c.Type), new("Kind", c.Kind), new("Origin", c.Origin), new("Default", c.IsDefault ? "yes" : "no"), new("Version", c.Version.ToString()),
            };
            foreach (var (key, value) in c.Settings)
                fields.Add(new(Printable(key), Printable(value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString() ?? "null")));
            foreach (var (key, s) in c.Secrets)
                fields.Add(new(Printable(key), s.IsSet ? (s.SecretRef != null ? $"(shared secret {Printable(s.SecretRef)})" : "(set)") : "(not set)"));
            output.KeyValue(fields);
            var uses = connections.UsedBy(name);
            if (uses.Count > 0)
            {
                output.Info("Used by:");
                output.List(uses.Select(u => u.Kind == "setting" ? $"setting {u.Provider}.{u.Section}.{u.Key}{(u.RequiresRestart ? " (needs a restart)" : "")}" : u.Kind == "source" ? $"source {u.Source}" : $"plugin {u.Plugin}"));
            }
            return Task.FromResult(0);
        }
    }

    private sealed class AddSub(Func<QdConnectionsApi> api) : Sub(api, "add", "Creates a connection of a type (see `connections types`); the first of a kind becomes its default", QdRoutePolicy.ConnectionsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            NameParameter, P("type", "The connection type (postgres, redis, ...)", true), P("description", "What the connection is for"), SetParameter, AskParameter,
            P("default", "Make it the default of its kind", type: CommandParameterType.Boolean),
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdConnectionsApi api, QdConnections connections)
        {
            var name = NameOf(command, output, "connections add <name> --type <type> [--set key=value ...] [--default]");
            if (name == null) return 1;
            var type = Text(command, "type");
            if (type == null) return Fail(output, "give --type <type> (see `connections types`)");
            var d = connections.Types().FirstOrDefault(t => t.Id == type);
            var settings = await Patch(command, output, d);
            if (settings == null) return 1;
            var record = await connections.CreateAsync(new QdConnectionInput
            {
                Name = name, Type = type, Description = Text(command, "description"), Settings = settings, Default = CliEventsCommandProcessor.Arg(command, "default") == "true" ? true : null,
            }, api.Person());
            api.Audit("connections.create", record.Name);
            output.Success($"Created {Printable(record.Name)}{(record.IsDefault ? $" (the default {record.Kind} connection)" : "")}.");
            return 0;
        }
    }

    private sealed class SetSub(Func<QdConnectionsApi> api) : Sub(api, "set", "Changes fields of a connection: a field left out stays, key= clears it", QdRoutePolicy.ConnectionsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [NameParameter, P("description", "What the connection is for"), SetParameter, AskParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdConnectionsApi api, QdConnections connections)
        {
            var name = NameOf(command, output, "connections set <name> --set key=value ...");
            if (name == null) return 1;
            var current = connections.Get(name);
            if (current == null) return Fail(output, $"no connection {Printable(name)}");
            var d = connections.Types().FirstOrDefault(t => t.Id == current.Type);
            var settings = await Patch(command, output, d);
            if (settings == null) return 1;
            var description = CliEventsCommandProcessor.Arg(command, "description");
            if (settings.Count == 0 && description == null) return Fail(output, "nothing to change: give --set key=value");
            var (_, restartNeeded) = await connections.UpdateAsync(name, description, settings, current.Version, api.Person());
            api.Audit("connections.update", name);
            output.Success($"Updated {Printable(name)}.");
            if (restartNeeded.Count > 0) output.Warning($"{restartNeeded.Count} setting(s) that use it need a restart to take it.");
            return 0;
        }
    }

    private sealed class RmSub(Func<QdConnectionsApi> api) : Sub(api, "rm", "Deletes a connection (refused while a setting or source uses it, unless --force)", QdRoutePolicy.ConnectionsWrite)
    {
        public override bool? Destructive { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [NameParameter, P("force", "Delete although it is used", type: CommandParameterType.Boolean)];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdConnectionsApi api, QdConnections connections)
        {
            var name = NameOf(command, output, "connections rm <name> [--force]");
            if (name == null) return 1;
            try
            {
                var uses = connections.UsedBy(name).Count;
                if (!await connections.DeleteAsync(name, CliEventsCommandProcessor.Arg(command, "force") == "true")) return Fail(output, $"no connection {Printable(name)}");
                api.Audit("connections.delete", uses > 0 ? $"{name} (forced, used by {uses})" : name);
                output.Success($"Deleted {Printable(name)}.");
                return 0;
            }
            catch (QdConnectionException e) when (e.Code == "in_use")
            {
                return Fail(output, $"{Printable(name)} is used by {e.UsedBy?.Count ?? 0} setting(s) or source(s): add --force to delete it anyway");
            }
        }
    }

    private sealed class TestSub(Func<QdConnectionsApi> api) : Sub(api, "test", "Tries a connection: with its plugin's driver, else only whether the host answers", QdRoutePolicy.ConnectionsWrite)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [NameParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdConnectionsApi api, QdConnections connections)
        {
            var name = NameOf(command, output, "connections test <name>");
            if (name == null) return 1;
            var result = await connections.TestAsync(name);
            api.Audit("connections.test", name);
            var detail = $"{(result.Message != null ? $" {Printable(result.Message)}" : "")}{(result.ServerVersion != null ? $" (server {Printable(result.ServerVersion)})" : "")} [{result.LatencyMs} ms]";
            if (!result.Ok) return Fail(output, $"{Printable(name)} failed:{detail}");
            if (result.Level == "reachable") output.Warning($"{Printable(name)} is reachable.{detail}");
            else output.Success($"{Printable(name)} works.{detail}");
            return 0;
        }
    }

    private sealed class DefaultSub(Func<QdConnectionsApi> api) : Sub(api, "default", "Makes a connection the default of its kind", QdRoutePolicy.ConnectionsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [NameParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdConnectionsApi api, QdConnections connections)
        {
            var name = NameOf(command, output, "connections default <name>");
            if (name == null) return 1;
            await connections.SetDefaultAsync(name);
            api.Audit("connections.default", name);
            output.Success($"{Printable(name)} is the default {connections.Get(name)?.Kind ?? ""} connection.");
            return 0;
        }
    }

    private sealed class TypesSub(Func<QdConnectionsApi> api) : Sub(api, "types", "Lists the connection types and their fields (a field marked * is a secret)", QdRoutePolicy.ConnectionsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        protected override Task<int> Run(CliProcessCommand command, ICliOutput output, QdConnectionsApi api, QdConnections connections)
        {
            output.Table(
                connections.Types().Select(t => new object?[]
                {
                    t.Id, t.Title, t.Kind,
                    string.Join(", ", t.Fields.Select(f => $"{f.Key}{(f.Type == "secret" ? "*" : "")}{(f.Validation?.Required == true ? " (required)" : "")}")),
                    connections.Testable(t.Id) ? "yes" : "host only",
                }),
                [Col.Code("Type"), Col.Text("Title"), Col.Text("Kind"), Col.Text("Fields"), Col.Text("Testable")]);
            return Task.FromResult(0);
        }
    }
}
