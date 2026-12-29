using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Processors;

/// <summary>
/// <c>secrets</c>: <c>list</c>, <c>status</c>, <c>set</c>, <c>rm</c>, <c>reveal</c>, <c>versions</c>, <c>restore</c>, <c>migrate</c> and <c>rekey</c>. Each sub-command applies the rule of its API route (its permission;
/// an anonymous caller of a server without sign-in is refused the administrator ones unless the host allows anonymous administration), also when nothing ran the
/// executor's check first (a terminal). Only <c>reveal</c> prints a value; <c>set</c> asks for the value without echo when the terminal can, otherwise <c>--value</c>.
/// </summary>
public sealed partial class CliSecretsCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    private readonly StatusSub _status;

    internal CliSecretsCommandProcessor(Func<CliSecretsApi> api)
    {
        _status = new StatusSub(api);
        Processors =
        [
            new ListSub(api), _status, new SetSub(api), new RmSub(api), new RevealSub(api), new VersionsSub(api), new RestoreSub(api), new MigrateSub(api), new RekeySub(api),
        ];
    }

    public override string Command { get; set; } = "secrets";
    public override string Description { get; set; } = "Encrypted secrets that settings and connections refer to (the secrets vault)";
    public override string? Module { get; set; } = "secrets";
    public override string? Icon { get; set; } = "🔐";
    public override IEnumerable<ICliCommandProcessor>? Processors { get; set; }

    /// <summary>Without a sub-command: the status (which applies its own permission).</summary>
    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken) => _status.HandleOutputAsync(command, output, cancellationToken);

    private static int Fail(ICliOutput output, string message)
    {
        output.Error($"Error: {message}");
        return 1;
    }

    private static string? Text(CliProcessCommand command, string name) => CliEventsCommandProcessor.Arg(command, name) is { Length: > 0 } v && v != "true" ? v : null;

    private static int Int(CliProcessCommand command, string name, int fallback, int max) =>
        int.TryParse(CliEventsCommandProcessor.Arg(command, name), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= max ? n : fallback;

    private static string Printable(string? value) => ControlCharacters().Replace(value ?? "", " ");

    [GeneratedRegex("[\\u0000-\\u001f\\u007f-\\u009f]")]
    private static partial Regex ControlCharacters();

    private static CliCommandParameterDescriptor P(string name, string description, bool required = false, CommandParameterType type = CommandParameterType.String, object? defaultValue = null) =>
        new() { Name = name, Description = description, Required = required, Type = type, DefaultValue = defaultValue };

    private static readonly CliCommandParameterDescriptor NameParameter = P("name", "The secret name (a path such as prod/db/password)", true);
    private static readonly CliCommandParameterDescriptor JsonParameter = P("json", "Print the answer as JSON (what the API answers)", type: CommandParameterType.Boolean);

    private static bool Flag(CliProcessCommand command, string name) => CliEventsCommandProcessor.Flag(command, name);

    /// <summary>A secret as the JSON of <c>--json</c>: the metadata the API lists, never a value.</summary>
    private static JsonObject InfoJson(CliSecretsApi api, CliSecretInfo info)
    {
        var o = CliSecretsApi.InfoJson(info);
        var uses = api.UsedBy(info.Name);
        o["usedBy"] = new JsonObject { ["settings"] = uses.Count(u => u.Kind == "setting"), ["connections"] = uses.Count(u => u.Kind == "connection") };
        return o;
    }

    /// <summary>A file the commands read a value from: a name inside <c>&lt;dataDir&gt;/secrets-input</c>, never a path elsewhere on the server.</summary>
    internal static byte[] ReadInputFile(CliSecretsApi api, string name)
    {
        const string Outside = "the file is a name inside the secrets-input folder of the data folder (no absolute path, no ..)";
        var dir = api.InputDir ?? throw new CliSecretValueException("reading a file is not available on this server");
        if (string.IsNullOrEmpty(name) || Path.IsPathRooted(name) || name.Split('/', '\\').Contains("..") || name.Contains('\0')) throw new CliSecretValueException(Outside);
        var baseDir = Directory.Exists(dir) ? (Directory.ResolveLinkTarget(dir, true)?.FullName ?? Path.GetFullPath(dir)) : null;
        var file = baseDir == null ? null : Path.Combine(baseDir, name);
        if (baseDir == null || file == null || !File.Exists(file)) throw new CliSecretValueException($"no file {Printable(name)} in the secrets-input folder");
        var real = File.ResolveLinkTarget(file, true)?.FullName ?? Path.GetFullPath(file);
        if (real != baseDir && !real.StartsWith(baseDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new CliSecretValueException(Outside);
        var info = new FileInfo(real);
        if (info.Length > CliSecretConstants.MaxLargeBytes * 2L) throw new CliSecretValueException($"{Printable(name)} is not a file of a size a secret can hold");
        return File.ReadAllBytes(real);
    }

    /// <summary>The <c>--field</c> entries: names (asked without echo) or <c>name=@file</c>; several with commas.</summary>
    private static List<(string Name, string? File)> FieldSpecs(CliProcessCommand command)
    {
        var raw = CliEventsCommandProcessor.Arg(command, "field");
        var list = (raw ?? "").Split(',').Select(v => v.Trim()).Where(v => v.Length > 0);
        return [.. list.Select(entry => entry.IndexOf("=@", StringComparison.Ordinal) is var at and >= 0 ? (entry[..at], (string?)entry[(at + 2)..]) : (entry, null))];
    }

    private static string? NameOf(CliProcessCommand command, ICliOutput output, string usage)
    {
        var name = Text(command, "name") ?? CliValueHelpers.GetPositionals(command).FirstOrDefault();
        if (string.IsNullOrEmpty(name))
        {
            Fail(output, $"usage: {usage}");
            return null;
        }
        if (!CliSecretConstants.IsValidName(name))
        {
            Fail(output, $"{Printable(name)} is not a valid secret name");
            return null;
        }
        return name;
    }

    /// <summary>A sub-command: the vault must be started and the caller must hold the permission of the route.</summary>
    private abstract class Sub(Func<CliSecretsApi> api, string command, string description, string permission) : CliCommandProcessor, ICliOutputCommandProcessor
    {
        public override string Command { get; set; } = command;
        public override string Description { get; set; } = description;
        public override IEnumerable<string>? RequiredPermissions { get; set; } = [permission];

        public async Task<int> HandleOutputAsync(CliProcessCommand cmd, ICliOutput output, CancellationToken cancellationToken)
        {
            var a = api();
            if (a.Vault == null) return Fail(output, "the secrets vault is not started yet");
            // The rule of the route, also when nothing ran the executor's check first (a terminal)
            if (!a.Can(permission)) return Fail(output, $"forbidden: missing permission {permission}");
            try
            {
                return await Run(cmd, output, a, a.Vault);
            }
            catch (CliSecretException e)
            {
                return Fail(output, e.Message);
            }
        }

        protected abstract Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault);
    }

    private sealed class ListSub(Func<CliSecretsApi> api) : Sub(api, "list", "Lists the secrets: names, types, owners and state, never values", CliRoutePolicy.SecretsRead)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            P("folder", "Only the secrets in this folder and below (`$settings` and `$connections`: the managed ones)"),
            P("type", $"Only secrets of this type ({string.Join(", ", CliSecretTypes.All)})"),
            P("owner", "Only the secrets of this plugin (`none`: the shared ones)"), P("q", "Only names or descriptions containing this text"),
            P("page", "Page, from 1", type: CommandParameterType.Number, defaultValue: 1), P("size", "Rows per page (1 to 100)", type: CommandParameterType.Number, defaultValue: 20),
            JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var owner = Text(command, "owner");
            var type = Text(command, "type");
            if (type != null && !CliSecretTypes.All.Contains(type)) return Fail(output, $"type is one of {string.Join(", ", CliSecretTypes.All)}");
            var result = await vault.ListAsync(new CliSecretFilter
            {
                Page = Int(command, "page", 1, 1_000_000), Size = Int(command, "size", 20, 100), Q = Text(command, "q"),
                SharedOnly = owner == "none", Owner = owner == "none" ? null : owner, Type = type,
                Folder = CliEventsCommandProcessor.Arg(command, "folder") is { } folder && folder != "true" ? folder.Trim('/') : null,
            });
            if (Flag(command, "json"))
            {
                output.Text(new JsonObject { ["items"] = new JsonArray([.. result.Items.Select(i => (JsonNode?)InfoJson(api, i))]), ["total"] = result.Total }.ToJsonString());
                return 0;
            }
            if (result.Items.Count == 0)
            {
                output.Info("No secrets.");
                return 0;
            }
            output.Table(
                result.Items.Select(s => new object?[] { Printable(s.Name), s.Type, s.Owner ?? "(shared)", s.Managed ? "yes" : "", s.Version, s.RotatedAt, s.Readable ? "" : $"unreadable (needs {s.Kid})", Printable(s.Description) }),
                [Col.Code("Name"), Col.Text("Type"), Col.Text("Owner"), Col.Text("Managed"), Col.Number("Version"), Col.Text("Rotated"), Col.Text("State"), Col.Text("Description")]);
            output.Info($"{result.Total} secret(s)");
            return 0;
        }
    }

    private sealed class StatusSub(Func<CliSecretsApi> api) : Sub(api, "status", "The vault: where the master key comes from, unreadable secrets, plain-text settings", CliRoutePolicy.SecretsRead)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var s = vault.Status();
            var plain = await api.PlainTextSettings();
            if (Flag(command, "json"))
            {
                var j = new JsonObject { ["backend"] = api.Backend, ["keySource"] = s.KeySource };
                if (s.Kid != null) j["kid"] = s.Kid;
                j["previousKids"] = new JsonArray([.. s.PreviousKids.Select(k => (JsonNode?)JsonValue.Create(k))]);
                j["unreadable"] = s.Unreadable;
                j["needsRekey"] = s.NeedsRekey;
                j["writable"] = s.Writable;
                j["plainTextSettings"] = new JsonArray([.. plain.Select(p => (JsonNode?)new JsonObject { ["provider"] = p.Provider, ["section"] = p.Section, ["key"] = p.Key })]);
                output.Text(j.ToJsonString());
                return 0;
            }
            output.KeyValue(new List<KeyValuePair<string, object?>>
            {
                new("Backend", api.Backend),
                new("Key source", s.KeySource),
                new("Key id", s.Kid ?? "(none yet)"),
                new("Previous keys", s.PreviousKids.Count > 0 ? string.Join(", ", s.PreviousKids) : "(none)"),
                new("Writable", s.Writable ? "yes" : "no"),
                new("Unreadable", s.Unreadable.ToString()),
                new("Need a rekey", s.NeedsRekey.ToString()),
                new("Plain-text settings", plain.Count.ToString()),
            });
            if (s.KeySource == "generated") output.Warning("The master key is kept in secrets.key next to the data it protects: set QCLI_SECRETS_KEY to keep it elsewhere.");
            if (!s.Writable) output.Warning("The vault is read-only: set QCLI_SECRETS_KEY.");
            if (s.Unreadable > 0) output.Warning($"{s.Unreadable} secret(s) cannot be read with this server's keys (QCLI_SECRETS_KEY_PREVIOUS may hold the key they need).");
            return 0;
        }
    }

    private sealed class SetSub(Func<CliSecretsApi> api) : Sub(api, "set", "Creates or changes a secret; the value is asked for without echo or read from a file, never taken from an argument", CliRoutePolicy.SecretsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            NameParameter,
            P("type", $"The type of a new secret: {string.Join(", ", CliSecretTypes.All)} (default text)"),
            P("field", "A field of a login, keyvalue or certificate secret: its name (asked without echo) or name=@file (a file of the secrets-input folder); several with commas"),
            P("file", "Read the value (text), the document (json) or the content (file) from this file of the secrets-input folder of the data folder"),
            P("description", "What the secret is for"),
            P("comment", "Why the value changes (kept with the version)"),
            P("value", "Text secrets only. WARNING: the terminal history keeps it. Leave it out to be asked without echo or give --file"),
            JsonParameter,
        ];

        /// <summary>The content of the write: from <c>--field</c>s, <c>--file</c>, <c>--value</c> or a prompt. Null: an error was printed.</summary>
        private static async Task<(string? Value, JsonObject? Fields)?> Content(CliProcessCommand command, ICliOutput output, CliSecretsApi api, string name, string type)
        {
            var file = Text(command, "file");
            var specs = FieldSpecs(command);
            if (type == CliSecretTypes.Text)
            {
                if (specs.Count > 0) { Fail(output, "a text secret has one value: use --file or a prompt, not --field"); return null; }
                if (file != null) return (System.Text.Encoding.UTF8.GetString(ReadInputFile(api, file)), null);
                var given = CliEventsCommandProcessor.Arg(command, "value");
                if (given != null) return (given, null);
                if (!output.Interactive) { Fail(output, "this terminal cannot ask for the value: pass --file <name> (a file of the secrets-input folder) or --value (the terminal history keeps it)"); return null; }
                var value = await output.PasswordAsync($"Value of {Printable(name)}");
                if (string.IsNullOrEmpty(value)) { Fail(output, "no value given"); return null; }
                return (value, null);
            }
            if (type == CliSecretTypes.Json)
            {
                if (file == null) { Fail(output, "a json secret is read from a file: pass --file <name> (a file of the secrets-input folder)"); return null; }
                try { return (null, new JsonObject { ["$"] = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(ReadInputFile(api, file))) }); }
                catch (JsonException) { Fail(output, $"{Printable(file)} does not hold a JSON document"); return null; }
            }
            if (type == CliSecretTypes.File)
            {
                if (file == null) { Fail(output, "a file secret is read from a file: pass --file <name> (a file of the secrets-input folder)"); return null; }
                return (null, new JsonObject { ["content"] = Convert.ToBase64String(ReadInputFile(api, file)), ["fileName"] = Path.GetFileName(file) });
            }
            if (specs.Count == 0)
            {
                Fail(output, $"give the fields: --field <name>[,<name>...] (asked without echo) or --field <name>=@<file> (a {type} secret)");
                return null;
            }
            var fields = new JsonObject();
            foreach (var spec in specs)
            {
                if (spec.File != null) { fields[spec.Name] = System.Text.Encoding.UTF8.GetString(ReadInputFile(api, spec.File)); continue; }
                if (!output.Interactive) { Fail(output, $"this terminal cannot ask for {Printable(spec.Name)}: pass --field {Printable(spec.Name)}=@<file> (a file of the secrets-input folder)"); return null; }
                var value = await output.PasswordAsync($"{Printable(name)}: {Printable(spec.Name)}");
                if (string.IsNullOrEmpty(value)) { Fail(output, $"no value given for {Printable(spec.Name)}"); return null; }
                fields[spec.Name] = value;
            }
            return (null, fields);
        }

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var name = NameOf(command, output, "secrets set <name> [--type <type>] [--field <name>[,<name>]] [--file <name>] [--description <text>]");
            if (name == null) return 1;
            var existing = await vault.DescribeAsync(name);
            if (existing?.Managed == true) return Fail(output, $"{Printable(name)} is managed by the server: change the setting or connection it belongs to");
            try
            {
                var askedType = Text(command, "type");
                if (askedType != null && !CliSecretTypes.All.Contains(askedType)) return Fail(output, $"type is one of {string.Join(", ", CliSecretTypes.All)}");
                var type = askedType ?? existing?.Type ?? CliSecretTypes.Text;
                var content = await Content(command, output, api, name, type);
                if (content == null) return 1;
                var info = await vault.PutAsync(name, new CliSecretPut
                {
                    Value = content.Value.Value, Fields = content.Value.Fields,
                    Type = askedType != null || existing == null ? type : null,
                    Description = Text(command, "description"), Comment = Text(command, "comment"), By = api.Actor,
                });
                api.AuditQuietly(existing != null ? "secrets.set" : "secrets.create", name);
                if (Flag(command, "json")) output.Text(InfoJson(api, info).ToJsonString());
                else output.Success($"{(existing != null ? "Replaced" : "Created")} {Printable(name)}.");
            }
            catch (CliSecretFieldsException e)
            {
                return Fail(output, string.Join("; ", e.Fields.Select(f => $"{Printable(f.Key)}: {f.Value}")));
            }
            return 0;
        }
    }

    private sealed class RmSub(Func<CliSecretsApi> api) : Sub(api, "rm", "Deletes a secret (refused while a setting or connection uses it, unless --force)", CliRoutePolicy.SecretsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
            [NameParameter, P("force", "Delete although it is used", type: CommandParameterType.Boolean)];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var name = NameOf(command, output, "secrets rm <name> [--force]");
            if (name == null) return 1;
            var existing = await vault.DescribeAsync(name);
            if (existing == null) return Fail(output, $"no secret {Printable(name)}");
            if (existing.Managed) return Fail(output, $"{Printable(name)} is managed by the server: it is removed with the setting or connection it belongs to");
            var uses = api.UsedBy(name);
            if (uses.Count > 0 && !CliEventsCommandProcessor.Flag(command, "force"))
                return Fail(output, $"{Printable(name)} is used by {uses.Count} setting(s) or connection(s): add --force to delete it anyway");
            await vault.DeleteAsync(name);
            api.AuditQuietly("secrets.delete", uses.Count > 0 ? $"{name} (forced, used by {uses.Count})" : name);
            output.Success($"Deleted {Printable(name)}.");
            return 0;
        }
    }

    private sealed class RevealSub(Func<CliSecretsApi> api) : Sub(api, "reveal", "Shows the value of a secret, or of one field (needs a reason; audited)", CliRoutePolicy.SecretsReveal)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            NameParameter, P("reason", "Why the value is needed (3 to 200 characters)", true),
            P("field", "One field of a typed secret (a json secret takes a dot path)"), JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var name = NameOf(command, output, "secrets reveal <name> --reason <text> [--field <name>]");
            if (name == null) return 1;
            var reason = (Text(command, "reason") ?? "").Trim();
            if (reason.Length < 3 || reason.Length > 200) return Fail(output, "give --reason <text>: 3 to 200 characters");
            var field = Text(command, "field");
            var info = await vault.DescribeAsync(name);
            if (info == null) return Fail(output, $"no secret {Printable(name)}");
            var value = vault.Get(name, field);
            if (value == null) return Fail(output, info.Readable ? $"{Printable(name)} has no field {Printable(field)}" : $"{Printable(name)} cannot be read with this server's keys (it needs {info.Kid})");
            api.AuditQuietly("secrets.reveal", $"{name}{(field != null ? $"#{field}" : "")}: {reason}");
            output.Text(Flag(command, "json") ? new JsonObject { ["value"] = value }.ToJsonString() : value);
            return 0;
        }
    }

    private sealed class VersionsSub(Func<CliSecretsApi> api) : Sub(api, "versions", "Lists the versions of a secret: who changed it, when and which fields, never values", CliRoutePolicy.SecretsRead)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            NameParameter, P("page", "Page, from 1", type: CommandParameterType.Number, defaultValue: 1), P("size", "Rows per page (1 to 100)", type: CommandParameterType.Number, defaultValue: 20), JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var name = NameOf(command, output, "secrets versions <name>");
            if (name == null) return 1;
            var result = await vault.VersionsAsync(name, Int(command, "page", 1, 1_000_000), Int(command, "size", 20, 100));
            if (Flag(command, "json"))
            {
                output.Text(new JsonObject { ["items"] = new JsonArray([.. result.Items.Select(v => (JsonNode?)VersionJson(v))]), ["total"] = result.Total }.ToJsonString());
                return 0;
            }
            output.Table(
                result.Items.Select(v => new object?[] { v.Version, v.Current ? "current" : "", v.CreatedAt, Printable(v.CreatedBy), string.Join(", ", v.ChangedFields), v.Readable ? "" : "unreadable", Printable(v.Comment) }),
                [Col.Number("Version"), Col.Text("State"), Col.Text("When"), Col.Text("By"), Col.Text("Fields changed"), Col.Text("Readable"), Col.Text("Comment")]);
            output.Info($"{result.Total} version(s)");
            return 0;
        }

        internal static JsonObject VersionJson(CliSecretVersionInfo v)
        {
            var o = new JsonObject { ["version"] = v.Version, ["createdAt"] = v.CreatedAt };
            if (!string.IsNullOrEmpty(v.CreatedBy)) o["createdBy"] = v.CreatedBy;
            if (!string.IsNullOrEmpty(v.Comment)) o["comment"] = v.Comment;
            o["current"] = v.Current;
            o["fields"] = new JsonArray([.. v.Fields.Select(f => (JsonNode?)JsonValue.Create(f))]);
            o["changedFields"] = new JsonArray([.. v.ChangedFields.Select(f => (JsonNode?)JsonValue.Create(f))]);
            o["readable"] = v.Readable;
            return o;
        }
    }

    private sealed class RestoreSub(Func<CliSecretsApi> api) : Sub(api, "restore", "Makes an old version of a secret the current one again, as a new version", CliRoutePolicy.SecretsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [NameParameter, P("version", "The version to restore", true, CommandParameterType.Number), JsonParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var name = NameOf(command, output, "secrets restore <name> --version <n>");
            if (name == null) return 1;
            if (!long.TryParse(CliEventsCommandProcessor.Arg(command, "version"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version) || version < 1)
                return Fail(output, "give --version <n>: the version to restore");
            var existing = await vault.DescribeAsync(name);
            if (existing == null) return Fail(output, $"no secret {Printable(name)}");
            if (existing.Managed) return Fail(output, $"{Printable(name)} is managed by the server");
            var info = await vault.RestoreAsync(name, version, new CliSecretSetOptions { By = api.Actor });
            api.AuditQuietly("secrets.restore", $"{name} v{version}");
            if (Flag(command, "json")) output.Text(InfoJson(api, info).ToJsonString());
            else output.Success($"Restored {Printable(name)} from version {version} as version {info.Version}.");
            return 0;
        }
    }

    private sealed class MigrateSub(Func<CliSecretsApi> api) : Sub(api, "migrate", "Moves the secret settings that hold plain text into the vault (safe to repeat)", CliRoutePolicy.SecretsAdmin)
    {
        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var (moved, failed) = await api.Migrate();
            api.AuditQuietly("secrets.migrate", $"{moved} moved, {failed} failed");
            if (failed > 0) output.Warning($"{moved} setting(s) moved, {failed} failed (see the server log).");
            else output.Success($"{moved} setting(s) moved into the vault.");
            return failed > 0 ? 1 : 0;
        }
    }

    private sealed class RekeySub(Func<CliSecretsApi> api) : Sub(api, "rekey", "Wraps the data keys of the secrets under the current master key (values are not re-encrypted)", CliRoutePolicy.SecretsAdmin)
    {
        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var result = await vault.RekeyAsync();
            api.AuditQuietly("secrets.rekey", $"{result.Rewrapped} re-wrapped, {result.Unreadable} unreadable");
            output.Success($"{result.Rewrapped} secret(s) re-wrapped{(result.Unreadable > 0 ? $", {result.Unreadable} unreadable (their key is not known)" : "")}.");
            return 0;
        }
    }
}
