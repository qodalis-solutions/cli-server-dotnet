using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Abstractions.Secrets;
using Qodalis.Server.Secrets;
using Qodalis.Server.Security;

namespace Qodalis.Server.Processors;

/// <summary>
/// <c>secrets</c>: <c>list</c>, <c>status</c>, <c>set</c>, <c>rm</c>, <c>reveal</c>, <c>versions</c>, <c>restore</c>, <c>migrate</c> and <c>rekey</c>. Each sub-command applies the rule of its API route (its permission;
/// an anonymous caller of a server without sign-in is refused the administrator ones unless the host allows anonymous administration), also when nothing ran the
/// executor's check first (a terminal). Only <c>reveal</c> prints a value; <c>set</c> asks for the value without echo when the terminal can, otherwise <c>--value</c>.
/// </summary>
public sealed partial class CliSecretsCommandProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    private readonly StatusSub _status;

    internal CliSecretsCommandProcessor(Func<QdSecretsApi> api)
    {
        _status = new StatusSub(api);
        Processors =
        [
            new ListSub(api), _status, new SetSub(api), new RmSub(api), new RevealSub(api), new VersionsSub(api), new RestoreSub(api), new RotateSub(api), new GenerateSub(api), new ActivitySub(api),
            new FoldersSub(api), new FolderSub(api, false), new FolderSub(api, true), new FolderRmSub(api), new FolderRenameSub(api), new RulesSub(api, false), new RulesSub(api, true), new AccessSub(api), new EnvsSub(api),
            new MountsSub(api), new MountBackendsSub(api), new MountAddSub(api), new MountTestSub(api), new MountRefreshSub(api), new MountRmSub(api),
            new ImportSub(api), new ExportSub(api), new RestoreFileSub(api),
            new MigrateSub(api), new RekeySub(api),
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
    private static JsonObject InfoJson(QdSecretsApi api, QdSecretInfo info)
    {
        var o = QdSecretsApi.InfoJson(info);
        var uses = api.UsedBy(info.Name);
        o["usedBy"] = new JsonObject { ["settings"] = uses.Count(u => u.Kind == "setting"), ["connections"] = uses.Count(u => u.Kind == "connection") };
        return o;
    }

    /// <summary>A file the commands read a value from: a name inside <c>&lt;dataDir&gt;/secrets-input</c>, never a path elsewhere on the server.</summary>
    internal static byte[] ReadInputFile(QdSecretsApi api, string name)
    {
        const string Outside = "the file is a name inside the secrets-input folder of the data folder (no absolute path, no ..)";
        var dir = api.InputDir ?? throw new QdSecretValueException("reading a file is not available on this server");
        if (string.IsNullOrEmpty(name) || Path.IsPathRooted(name) || name.Split('/', '\\').Contains("..") || name.Contains('\0')) throw new QdSecretValueException(Outside);
        var baseDir = Directory.Exists(dir) ? (Directory.ResolveLinkTarget(dir, true)?.FullName ?? Path.GetFullPath(dir)) : null;
        var file = baseDir == null ? null : Path.Combine(baseDir, name);
        if (baseDir == null || file == null || !File.Exists(file)) throw new QdSecretValueException($"no file {Printable(name)} in the secrets-input folder");
        var real = File.ResolveLinkTarget(file, true)?.FullName ?? Path.GetFullPath(file);
        if (real != baseDir && !real.StartsWith(baseDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) throw new QdSecretValueException(Outside);
        var info = new FileInfo(real);
        if (info.Length > QdSecretConstants.MaxLargeBytes * 2L) throw new QdSecretValueException($"{Printable(name)} is not a file of a size a secret can hold");
        return File.ReadAllBytes(real);
    }

    /// <summary>The <c>--field</c> entries: names (asked without echo) or <c>name=@file</c>; several with commas.</summary>
    private static List<(string Name, string? File)> FieldSpecs(CliProcessCommand command)
    {
        var raw = CliEventsCommandProcessor.Arg(command, "field");
        var list = (raw ?? "").Split(',').Select(v => v.Trim()).Where(v => v.Length > 0);
        return [.. list.Select(entry => entry.IndexOf("=@", StringComparison.Ordinal) is var at and >= 0 ? (entry[..at], (string?)entry[(at + 2)..]) : (entry, null))];
    }

    private static string? NameOf(CliProcessCommand command, ICliOutput output, string usage, bool allowEnv = true)
    {
        var name = Text(command, "name") ?? QdValueHelpers.GetPositionals(command).FirstOrDefault();
        if (string.IsNullOrEmpty(name))
        {
            Fail(output, $"usage: {usage}");
            return null;
        }
        if (!QdSecretConstants.IsValidName(name))
        {
            Fail(output, $"{Printable(name)} is not a valid secret name");
            return null;
        }
        var (env, bad) = EnvArg(command, output);
        if (bad) return null;
        if (env != null && !allowEnv)
        {
            Fail(output, "rules belong to the secret, not to one of its environments");
            return null;
        }
        return QdSecretRuleKinds.KeyOf(name, env);
    }

    /// <summary><c>--env &lt;name&gt;</c>: none without it, an error line (and Bad) when it is not an environment name.</summary>
    private static (string? Env, bool Bad) EnvArg(CliProcessCommand command, ICliOutput output)
    {
        var raw = CliEventsCommandProcessor.Arg(command, "env");
        if (string.IsNullOrEmpty(raw) || raw == "false") return (null, false);
        if (raw == "true" || !QdSecretRuleKinds.IsValidEnvironment(raw))
        {
            Fail(output, "env is an environment name: lower case letters, digits and - (1 to 32 characters)");
            return (null, true);
        }
        return (raw, false);
    }

    private static readonly CliCommandParameterDescriptor EnvParameter = P("env", "The value of this environment (dev, staging, prod, ...) instead of the base value");

    /// <summary>A sub-command: the vault must be started and the caller must hold the permission of the route.</summary>
    private abstract class Sub(Func<QdSecretsApi> api, string command, string description, string permission) : CliCommandProcessor, ICliOutputCommandProcessor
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
            catch (QdSecretException e)
            {
                return Fail(output, e.Message);
            }
        }

        protected abstract Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault);
    }

    private sealed class ListSub(Func<QdSecretsApi> api) : Sub(api, "list", "Lists the secrets: names, types, owners and state, never values", QdRoutePolicy.SecretsRead)
    {
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            EnvParameter,
            P("folder", "Only the secrets in this folder and below (`$settings` and `$connections`: the managed ones)"),
            P("type", $"Only secrets of this type ({string.Join(", ", QdSecretTypes.All)})"),
            P("owner", "Only the secrets of this plugin (`none`: the shared ones)"),
            P("status", $"Only secrets in this state ({string.Join(", ", QdSecretStatuses.All)})"),
            P("never-used", "Only secrets nothing used in the last 90 days", type: CommandParameterType.Boolean),
            P("q", "Only names or descriptions containing this text"),
            P("page", "Page, from 1", type: CommandParameterType.Number, defaultValue: 1), P("size", "Rows per page (1 to 100)", type: CommandParameterType.Number, defaultValue: 20),
            JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var owner = Text(command, "owner");
            var type = Text(command, "type");
            if (type != null && !QdSecretTypes.All.Contains(type)) return Fail(output, $"type is one of {string.Join(", ", QdSecretTypes.All)}");
            var status = Text(command, "status");
            if (status != null && !QdSecretStatuses.All.Contains(status)) return Fail(output, $"status is one of {string.Join(", ", QdSecretStatuses.All)}");
            var (env, badEnv) = EnvArg(command, output);
            if (badEnv) return 1;
            var result = await api.View().ListAsync(new QdSecretFilter
            {
                Environment = env,
                Page = Int(command, "page", 1, 1_000_000), Size = Int(command, "size", 20, 100), Q = Text(command, "q"),
                SharedOnly = owner == "none", Owner = owner == "none" ? null : owner, Type = type, Status = status, NeverUsed = Flag(command, "never-used"),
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
                result.Items.Select(s => new object?[] { Printable(s.Name), s.Type, s.Owner ?? "(shared)", s.Managed ? "yes" : "", s.Version, s.RotatedAt, s.Status == QdSecretStatuses.Ok ? "" : s.Status, s.Readable ? "" : $"unreadable (needs {s.Kid})", Printable(s.Description) }),
                [Col.Code("Name"), Col.Text("Type"), Col.Text("Owner"), Col.Text("Managed"), Col.Number("Version"), Col.Text("Rotated"), Col.Text("Expiry"), Col.Text("State"), Col.Text("Description")]);
            output.Info($"{result.Total} secret(s)");
            return 0;
        }
    }

    private sealed class StatusSub(Func<QdSecretsApi> api) : Sub(api, "status", "The vault: where the master key comes from, unreadable secrets, plain-text settings", QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            // What the route tells: the unreadable secrets this person may see
            var s = api.View().Status();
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
            if (s.KeySource == "generated") output.Warning("The master key is kept in secrets.key next to the data it protects: set QD_SECRETS_KEY to keep it elsewhere.");
            if (!s.Writable) output.Warning("The vault is read-only: set QD_SECRETS_KEY.");
            if (s.Unreadable > 0) output.Warning($"{s.Unreadable} secret(s) cannot be read with this server's keys (QD_SECRETS_KEY_PREVIOUS may hold the key they need).");
            return 0;
        }
    }

    private sealed class SetSub(Func<QdSecretsApi> api) : Sub(api, "set", "Creates or changes a secret; the value is asked for without echo or read from a file, never taken from an argument", QdRoutePolicy.SecretsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            EnvParameter,
            NameParameter,
            P("type", $"The type of a new secret: {string.Join(", ", QdSecretTypes.All)} (default text)"),
            P("field", "A field of a login, keyvalue or certificate secret: its name (asked without echo) or name=@file (a file of the secrets-input folder); several with commas"),
            P("file", "Read the value (text), the document (json) or the content (file) from this file of the secrets-input folder of the data folder"),
            P("description", "What the secret is for"),
            P("comment", "Why the value changes (kept with the version)"),
            P("expires", "When the secret expires (2027-01-31 or 2027-01-31T12:00:00Z); none removes the date"),
            P("rotate-every-days", "It should be rotated at least this often (1 to 3650); none removes it"),
            P("on-expiry", $"What an expired secret does: {string.Join(" (still resolves) or ", QdSecretOnExpiry.All)} (unresolved)"),
            P("value", "Text secrets only. WARNING: the terminal history keeps it. Leave it out to be asked without echo or give --file"),
            JsonParameter,
        ];

        /// <summary>The content of the write: from <c>--field</c>s, <c>--file</c>, <c>--value</c> or a prompt. Null: an error was printed.</summary>
        private static async Task<(string? Value, JsonObject? Fields)?> Content(CliProcessCommand command, ICliOutput output, QdSecretsApi api, string name, string type)
        {
            var file = Text(command, "file");
            var specs = FieldSpecs(command);
            if (type == QdSecretTypes.Text)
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
            if (type == QdSecretTypes.Json)
            {
                if (file == null) { Fail(output, "a json secret is read from a file: pass --file <name> (a file of the secrets-input folder)"); return null; }
                try { return (null, new JsonObject { ["$"] = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(ReadInputFile(api, file))) }); }
                catch (JsonException) { Fail(output, $"{Printable(file)} does not hold a JSON document"); return null; }
            }
            if (type == QdSecretTypes.File)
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

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var name = NameOf(command, output, "secrets set <name> [--type <type>] [--field <name>[,<name>]] [--file <name>] [--description <text>]");
            if (name == null) return 1;
            var view = api.View();
            var existing = await view.DescribeAsync(name);
            if (existing?.Managed == true) return Fail(output, $"{Printable(name)} is managed by the server: change the setting or connection it belongs to");
            try
            {
                var askedType = Text(command, "type");
                if (askedType != null && !QdSecretTypes.All.Contains(askedType)) return Fail(output, $"type is one of {string.Join(", ", QdSecretTypes.All)}");
                var type = askedType ?? existing?.Type ?? QdSecretTypes.Text;
                var expires = Text(command, "expires");
                var every = Text(command, "rotate-every-days");
                var onExpiry = Text(command, "on-expiry");
                if (onExpiry != null && !QdSecretOnExpiry.All.Contains(onExpiry)) return Fail(output, $"on-expiry is one of {string.Join(", ", QdSecretOnExpiry.All)}");
                if (every != null && every != "none" && !every.All(char.IsAsciiDigit)) return Fail(output, "rotate-every-days is a whole number of days (1 to 3650) or none");
                var dates = expires != null || every != null || onExpiry != null
                    ? new QdSecretDates
                    {
                        ExpiresAtSet = expires != null, ExpiresAt = expires is null or "none" ? null : expires,
                        RotateEveryDaysSet = every != null, RotateEveryDays = every is null or "none" ? null : double.Parse(every, System.Globalization.CultureInfo.InvariantCulture),
                        OnExpiry = onExpiry,
                    }
                    : null;
                var hasContent = CliEventsCommandProcessor.Arg(command, "file") != null || CliEventsCommandProcessor.Arg(command, "field") != null || CliEventsCommandProcessor.Arg(command, "value") != null || existing == null;
                (string? Value, JsonObject? Fields)? content = (null, null);
                if (hasContent || dates == null)
                {
                    content = await Content(command, output, api, name, type);
                    if (content == null) return 1;
                }
                var info = await view.PutAsync(name, new QdSecretPut
                {
                    Dates = dates,
                    Value = content.Value.Value, Fields = content.Value.Fields,
                    Type = askedType != null || existing == null ? type : null,
                    Description = Text(command, "description"), Comment = Text(command, "comment"), By = api.Actor,
                });
                api.AuditQuietly(existing != null ? "secrets.set" : "secrets.create", name);
                if (Flag(command, "json")) output.Text(InfoJson(api, info).ToJsonString());
                else output.Success($"{(existing != null ? "Replaced" : "Created")} {Printable(name)}.");
            }
            catch (QdSecretFieldsException e)
            {
                return Fail(output, string.Join("; ", e.Fields.Select(f => $"{Printable(f.Key)}: {f.Value}")));
            }
            return 0;
        }
    }

    private sealed class RmSub(Func<QdSecretsApi> api) : Sub(api, "rm", "Deletes a secret (refused while a setting or connection uses it, unless --force)", QdRoutePolicy.SecretsWrite)
    {
        public override bool? Destructive { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
            [EnvParameter, NameParameter, P("force", "Delete although it is used", type: CommandParameterType.Boolean)];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var name = NameOf(command, output, "secrets rm <name> [--force]");
            if (name == null) return 1;
            var view = api.View();
            var existing = await view.DescribeAsync(name);
            if (existing == null) return Fail(output, $"no secret {Printable(name)}");
            if (existing.Managed) return Fail(output, $"{Printable(name)} is managed by the server: it is removed with the setting or connection it belongs to");
            var uses = api.UsedBy(name);
            if (uses.Count > 0 && !CliEventsCommandProcessor.Flag(command, "force"))
                return Fail(output, $"{Printable(name)} is used by {uses.Count} setting(s) or connection(s): add --force to delete it anyway");
            await view.DeleteAsync(name);
            api.AuditQuietly("secrets.delete", uses.Count > 0 ? $"{name} (forced, used by {uses.Count})" : name);
            output.Success($"Deleted {Printable(name)}.");
            return 0;
        }
    }

    private sealed class RevealSub(Func<QdSecretsApi> api) : Sub(api, "reveal", "Shows the value of a secret, or of one field (needs a reason; audited)", QdRoutePolicy.SecretsReveal)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            EnvParameter, NameParameter, P("reason", "Why the value is needed (3 to 200 characters)", true),
            P("field", "One field of a typed secret (a json secret takes a dot path)"), JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var name = NameOf(command, output, "secrets reveal <name> --reason <text> [--field <name>]");
            if (name == null) return 1;
            var reason = (Text(command, "reason") ?? "").Trim();
            if (reason.Length < 3 || reason.Length > 200) return Fail(output, "give --reason <text>: 3 to 200 characters");
            var field = Text(command, "field");
            var view = api.View();
            var info = await view.DescribeAsync(name);
            if (info == null) return Fail(output, $"no secret {Printable(name)}");
            if (!view.Can(name, QdSecretRuleKinds.Reveal)) return Fail(output, $"you may not reveal {Printable(QdSecretRuleKinds.SplitKey(name).Name)}");
            // The slot of the limit the routes share
            if (api.Reveals.Reserve(api.Actor) == null) return Fail(output, "too many reveals: wait a moment");
            var value = await view.GetAsync(name, field, exact: true);
            if (value == null) return Fail(output, info.Readable ? $"{Printable(name)} has no field {Printable(field)}" : $"{Printable(name)} cannot be read with this server's keys (it needs {info.Kid})");
            // The value leaves only when the reveal is on record
            try { await api.AuditAsync("secrets.reveal", $"{name}{(field != null ? $"#{field}" : "")}: {reason}"); }
            catch (Exception) { return Fail(output, "the reveal could not be audited, so the value is not returned"); }
            output.Text(Flag(command, "json") ? new JsonObject { ["value"] = value }.ToJsonString() : value);
            return 0;
        }
    }

    private sealed class VersionsSub(Func<QdSecretsApi> api) : Sub(api, "versions", "Lists the versions of a secret: who changed it, when and which fields, never values", QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            EnvParameter, NameParameter, P("page", "Page, from 1", type: CommandParameterType.Number, defaultValue: 1), P("size", "Rows per page (1 to 100)", type: CommandParameterType.Number, defaultValue: 20), JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var name = NameOf(command, output, "secrets versions <name>");
            if (name == null) return 1;
            var result = await api.View().VersionsAsync(name, Int(command, "page", 1, 1_000_000), Int(command, "size", 20, 100));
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

        internal static JsonObject VersionJson(QdSecretVersionInfo v)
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

    private sealed class RestoreSub(Func<QdSecretsApi> api) : Sub(api, "restore", "Makes an old version of a secret the current one again, as a new version", QdRoutePolicy.SecretsWrite)
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [EnvParameter, NameParameter, P("version", "The version to restore", true, CommandParameterType.Number), JsonParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var name = NameOf(command, output, "secrets restore <name> --version <n>");
            if (name == null) return 1;
            if (!long.TryParse(CliEventsCommandProcessor.Arg(command, "version"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var version) || version < 1)
                return Fail(output, "give --version <n>: the version to restore");
            var view = api.View();
            var existing = await view.DescribeAsync(name);
            if (existing == null) return Fail(output, $"no secret {Printable(name)}");
            if (existing.Managed) return Fail(output, $"{Printable(name)} is managed by the server");
            var info = await view.RestoreAsync(name, version, new QdSecretSetOptions { By = api.Actor });
            api.AuditQuietly("secrets.restore", $"{name} v{version}");
            if (Flag(command, "json")) output.Text(InfoJson(api, info).ToJsonString());
            else output.Success($"Restored {Printable(name)} from version {version} as version {info.Version}.");
            return 0;
        }
    }

    /// <summary>The options of a generated value from the arguments of a command (a flag given as <c>false</c> turns a class off).</summary>
    private static JsonObject GenerateOptions(CliProcessCommand command, string kind)
    {
        var o = new JsonObject { ["kind"] = kind };
        foreach (var key in new[] { "length", "words" })
        {
            var raw = CliEventsCommandProcessor.Arg(command, key);
            if (raw == null) continue;
            o[key] = !string.IsNullOrWhiteSpace(raw) && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? JsonValue.Create(d) : JsonValue.Create(double.NaN);
        }
        foreach (var (arg, key) in new[] { ("upper", "upper"), ("lower", "lower"), ("digits", "digits"), ("symbols", "symbols"), ("exclude-ambiguous", "excludeAmbiguous") })
        {
            var raw = CliEventsCommandProcessor.Arg(command, arg);
            if (raw == null) continue;
            o[key] = raw is "true" ? JsonValue.Create(true) : raw is "false" ? JsonValue.Create(false) : JsonValue.Create(raw);
        }
        return o;
    }

    private sealed class RotateSub(Func<QdSecretsApi> api) : Sub(api, "rotate", "Gives a secret a new value as a new version: generated here, read from a file or asked without echo (the value is not printed; the service itself is not changed)", QdRoutePolicy.SecretsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            EnvParameter,
            NameParameter,
            P("generate", $"Generate the new value: {string.Join(", ", QdSecretGenerator.Kinds)}"),
            P("length", "Characters of a generated password, bytes of a token, hex or base64 value", type: CommandParameterType.Number),
            P("words", "Words of a generated passphrase", type: CommandParameterType.Number),
            P("field", "The field of a login (default password) or keyvalue secret to change"),
            P("file", "Read the new value from this file of the secrets-input folder of the data folder"),
            P("comment", "Why (kept with the version)"),
            JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var name = NameOf(command, output, "secrets rotate <name> [--generate <kind>] [--field <name>] [--file <name>] [--comment <text>]");
            if (name == null) return 1;
            var view = api.View();
            var existing = await view.DescribeAsync(name);
            if (existing == null) return Fail(output, $"no secret {Printable(name)}");
            if (existing.Managed) return Fail(output, $"{Printable(name)} is managed by the server");
            try
            {
                var kind = Text(command, "generate");
                var file = Text(command, "file");
                string? value = null;
                if (kind == null)
                {
                    if (file != null) value = System.Text.Encoding.UTF8.GetString(ReadInputFile(api, file));
                    else if (output.Interactive) value = await output.PasswordAsync($"New value of {Printable(name)}");
                    if (string.IsNullOrEmpty(value)) return Fail(output, "give the new value: --generate <kind>, --file <name> (a file of the secrets-input folder) or answer the prompt");
                }
                var info = await view.RotateAsync(name, new QdSecretRotate
                {
                    Generate = kind != null ? GenerateOptions(command, kind) : null, Value = kind == null ? value : null, Field = Text(command, "field"), Comment = Text(command, "comment"), By = api.Actor,
                });
                api.AuditQuietly("secrets.rotate", name);
                if (Flag(command, "json")) output.Text(InfoJson(api, info).ToJsonString());
                else output.Success($"Rotated {Printable(name)} to version {info.Version}. The password or key of the service itself is not changed.");
                return 0;
            }
            catch (QdSecretFieldsException e)
            {
                return Fail(output, string.Join("; ", e.Fields.Select(f => $"{Printable(f.Key)}: {f.Value}")));
            }
        }
    }

    private sealed class GenerateSub(Func<QdSecretsApi> api) : Sub(api, "generate", "Makes a random value (password, token, hex, base64, uuid or passphrase) and prints it; nothing is stored", QdRoutePolicy.SecretsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            P("kind", $"The kind: {string.Join(", ", QdSecretGenerator.Kinds)}", true),
            P("length", "Characters of a password, bytes of a token, hex or base64 value", type: CommandParameterType.Number),
            P("words", "Words of a passphrase (2 to 32, default 5)", type: CommandParameterType.Number),
            P("upper", "Upper-case letters in a password (default true)", type: CommandParameterType.Boolean),
            P("lower", "Lower-case letters in a password (default true)", type: CommandParameterType.Boolean),
            P("digits", "Digits in a password (default true)", type: CommandParameterType.Boolean),
            P("symbols", "Symbols in a password (default true)", type: CommandParameterType.Boolean),
            P("exclude-ambiguous", "Leave out 0 O 1 l I", type: CommandParameterType.Boolean),
            JsonParameter,
        ];

        protected override Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var kind = Text(command, "kind") ?? QdValueHelpers.GetPositionals(command).FirstOrDefault();
            if (string.IsNullOrEmpty(kind)) return Task.FromResult(Fail(output, $"usage: secrets generate <kind> ({string.Join(", ", QdSecretGenerator.Kinds)})"));
            try
            {
                var (value, bits) = QdSecretGenerator.Generate(GenerateOptions(command, kind));
                if (Flag(command, "json")) output.Text(new JsonObject { ["value"] = value, ["entropyBits"] = bits }.ToJsonString());
                else
                {
                    output.Text(value);
                    output.Info($"{bits} bits of entropy");
                }
                return Task.FromResult(0);
            }
            catch (QdSecretFieldsException e)
            {
                return Task.FromResult(Fail(output, string.Join("; ", e.Fields.Select(f => $"{Printable(f.Key)}: {f.Value}"))));
            }
        }
    }

    private sealed class ActivitySub(Func<QdSecretsApi> api) : Sub(api, "activity", "Shows who changed or revealed a secret (the audit) and which consumers used it, never values", QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            EnvParameter,
            NameParameter,
            P("kind", "Only audit entries or only usage (audit, usage)"),
            P("page", "Page, from 1", type: CommandParameterType.Number, defaultValue: 1),
            P("size", "Rows per page (1 to 100)", type: CommandParameterType.Number, defaultValue: 20),
            JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var name = NameOf(command, output, "secrets activity <name> [--kind audit|usage]");
            if (name == null) return 1;
            var kind = Text(command, "kind");
            if (kind != null && kind is not ("audit" or "usage")) return Fail(output, "kind is audit or usage");
            if (await api.View().DescribeAsync(name) == null) return Fail(output, $"no secret {Printable(name)}");
            var items = new List<(string At, JsonObject Item)>();
            if (kind != "audit")
                foreach (var u in vault.UsageOf(QdSecretRuleKinds.SplitKey(name).Name))
                    items.Add((u.LastUsedAt, new JsonObject { ["kind"] = "usage", ["at"] = u.LastUsedAt, ["consumer"] = u.Consumer, ["firstUsedAt"] = u.FirstUsedAt, ["lastUsedAt"] = u.LastUsedAt, ["count"] = u.Count }));
            if (kind != "usage")
            {
                items.AddRange(await api.SecretAuditActivityAsync(name, api.Person()));
            }
            var ordered = items.OrderByDescending(i => i.At, StringComparer.Ordinal).Select(i => i.Item).ToList();
            var size = Int(command, "size", 20, 100);
            var page = Int(command, "page", 1, 1_000_000);
            var slice = ordered.Skip((page - 1) * size).Take(size).ToList();
            if (Flag(command, "json"))
            {
                output.Text(new JsonObject { ["items"] = new JsonArray([.. slice.Select(i => (JsonNode?)i)]), ["total"] = ordered.Count }.ToJsonString());
                return 0;
            }
            if (slice.Count == 0)
            {
                output.Info("No activity.");
                return 0;
            }
            string S(JsonObject i, string key) => Printable(i[key]?.GetValue<string>() ?? "");
            output.Table(
                slice.Select(i => new object?[]
                {
                    S(i, "at"), S(i, "kind"), i["kind"]!.GetValue<string>() == "usage" ? S(i, "consumer") : S(i, "event"),
                    i["kind"]!.GetValue<string>() == "usage" ? $"{i["count"]} use(s)" : S(i, "actor"), i["kind"]!.GetValue<string>() == "audit" ? S(i, "details") : "",
                }),
                [Col.Text("When"), Col.Text("Kind"), Col.Text("Who or what"), Col.Text("Detail"), Col.Text("Details")]);
            output.Info($"{ordered.Count} entr{(ordered.Count == 1 ? "y" : "ies")}");
            return 0;
        }
    }

    // ---- folders, rules, access and environments (spec 1b.4, 1b.6)

    private static string PathArg(CliProcessCommand command) => (Text(command, "path") ?? QdValueHelpers.GetPositionals(command).FirstOrDefault() ?? "").Trim('/');

    private static readonly CliCommandParameterDescriptor[] RuleParameters =
    [
        P("rule", $"A rule kind:id=action[,action] (kind: {string.Join(", ", QdSecretRuleKinds.Subjects)}; actions: {string.Join(", ", QdSecretRuleKinds.Actions)}); several separated by ; (or repeated); replaces the rules"),
        P("clear", "Remove all rules", type: CommandParameterType.Boolean),
        P("inherit", "The rules of the folders above still count (default)", type: CommandParameterType.Boolean),
        P("no-inherit", "Only these rules count: the rules above are cut off", type: CommandParameterType.Boolean),
    ];

    /// <summary><c>--rule user:ann=read,write</c> (repeatable): who and which actions. Null (after an error line) for a malformed one; none without the flag.</summary>
    private static (List<QdSecretRule>? Rules, bool Bad) ParseRules(CliProcessCommand command, ICliOutput output)
    {
        // A repeated flag arrives as a list, a single one as text
        IEnumerable<string> raw = command.Args.TryGetValue("rule", out var given)
            ? given switch
            {
                JsonElement { ValueKind: JsonValueKind.Array } a => a.EnumerateArray().Select(e => e.ToString()),
                IEnumerable<object> many when given is not string => many.Select(e => Convert.ToString(e, System.Globalization.CultureInfo.InvariantCulture) ?? ""),
                _ => [CliEventsCommandProcessor.Arg(command, "rule") ?? ""],
            }
            : [];
        var list = raw.SelectMany(v => v.Split(';')).Select(v => v.Trim()).Where(v => v.Length > 0).ToList();
        if (list.Count == 0) return (null, false);
        var rules = new List<QdSecretRule>();
        foreach (var entry in list)
        {
            var eq = entry.LastIndexOf('=');
            var colon = entry.IndexOf(':');
            if (eq < 0 || colon < 1 || colon > eq)
            {
                Fail(output, $"a rule is kind:id=action[,action] (for example user:ann=read,write), not {Printable(entry)}");
                return (null, true);
            }
            rules.Add(new QdSecretRule
            {
                Subject = new QdSecretRuleSubject { Kind = entry[..colon], Id = entry[(colon + 1)..eq] },
                Actions = [.. entry[(eq + 1)..].Split(',').Select(a => a.Trim()).Where(a => a.Length > 0)],
            });
        }
        return (rules, false);
    }

    private static bool ChangesRules(CliProcessCommand command, List<QdSecretRule>? rules) =>
        rules != null || Flag(command, "clear") || Flag(command, "no-inherit") || Flag(command, "inherit");

    private static void RulesText(ICliOutput output, bool inherit, IEnumerable<QdSecretOriginRule> rules)
    {
        var list = rules.ToList();
        if (list.Count == 0) output.Info(inherit ? "No rules apply: the permissions decide." : "No rules apply, and the rules above are cut off.");
        else
            output.Table(
                list.Select(r => new object?[] { $"{r.Subject.Kind}:{Printable(r.Subject.Id)}", string.Join(", ", r.Actions), $"{r.Origin.Kind} {Printable(r.Origin.Path)}" }),
                [Col.Code("Who"), Col.Text("Actions"), Col.Text("From")]);
        if (!inherit) output.Info("The rules of the folders above do not apply here.");
    }

    private static JsonArray RulesJson(IEnumerable<QdSecretRule> rules) =>
        new([.. rules.Select(r => (JsonNode?)new JsonObject
        {
            ["subject"] = new JsonObject { ["kind"] = r.Subject.Kind, ["id"] = r.Subject.Id },
            ["actions"] = new JsonArray([.. r.Actions.Select(a => (JsonNode?)JsonValue.Create(a))]),
        })]);

    private static JsonArray OriginRulesJson(IEnumerable<QdSecretOriginRule> rules) =>
        new([.. rules.Select(r => (JsonNode?)new JsonObject
        {
            ["subject"] = new JsonObject { ["kind"] = r.Subject.Kind, ["id"] = r.Subject.Id },
            ["actions"] = new JsonArray([.. r.Actions.Select(a => (JsonNode?)JsonValue.Create(a))]),
            ["origin"] = new JsonObject { ["kind"] = r.Origin.Kind, ["path"] = r.Origin.Path },
        })]);

    private static JsonObject AccessJson(QdSecretAccessExplanation access)
    {
        var o = new JsonObject { ["inherit"] = access.Inherit, ["rules"] = OriginRulesJson(access.Rules), ["effective"] = new JsonArray([.. access.Effective.Select(e => (JsonNode?)JsonValue.Create(e))]) };
        if (access.CutAt != null) o["cutAt"] = access.CutAt;
        return o;
    }

    private sealed class FoldersSub(Func<QdSecretsApi> api) : Sub(api, "folders", "Lists the folders: how many secrets each holds (only what you may read)", QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParameter];

        protected override Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var managed = vault.ManagedCounts();
            var items = api.View().Folders().Select(f => (f.Path, f.Count, f.Description, f.Explicit, f.Mount)).ToList();
            items.Add(("$settings", managed.Settings, null, false, null));
            items.Add(("$connections", managed.Connections, null, false, null));
            if (Flag(command, "json"))
            {
                output.Text(new JsonArray([.. items.Select(f =>
                {
                    var o = new JsonObject { ["path"] = f.Path, ["count"] = f.Count };
                    if (f.Description != null) o["description"] = f.Description;
                    if (f.Explicit) o["explicit"] = true;
                    if (f.Mount != null) o["mount"] = f.Mount;
                    if (f.Path == "$settings") o["builtin"] = "settings";
                    if (f.Path == "$connections") o["builtin"] = "connections";
                    return (JsonNode?)o;
                })]).ToJsonString());
                return Task.FromResult(0);
            }
            output.Table(items.Select(f => new object?[] { Printable(f.Path), f.Count, Printable(f.Description) }), [Col.Code("Folder"), Col.Number("Secrets"), Col.Text("Description")]);
            return Task.FromResult(0);
        }
    }

    /// <summary>What a folder is, as the API shows it (no labels: a command names no subject).</summary>
    private static JsonObject? FolderDetail(QdSecretsApi api, string path)
    {
        var vault = api.Vault!;
        var record = vault.FolderRecords().FirstOrDefault(f => f.Path == path);
        var listed = api.View().Folders().FirstOrDefault(f => f.Path == path);
        if (record == null && listed == null) return null;
        if (record != null && listed == null && !vault.PermitFolder(path, api.Person(), QdSecretRuleKinds.Read).Allowed) return null;
        var o = new JsonObject { ["path"] = path };
        if (!string.IsNullOrEmpty(record?.Description)) o["description"] = record!.Description;
        o["rules"] = RulesJson(record?.Rules ?? []);
        o["inherit"] = record?.Inherit != false;
        o["count"] = listed?.Count ?? 0;
        if (record != null) o["explicit"] = true;
        return o;
    }

    private sealed class FolderSub(Func<QdSecretsApi> api, bool writes)
        : Sub(api, writes ? "folder-set" : "folder", writes ? "Makes or changes a folder: a description and the rules of everything below it (rules need secrets:admin or the admin right)" : "Shows a folder: its description, rules and how many secrets it holds",
            writes ? QdRoutePolicy.SecretsWrite : QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = !writes ? true : null;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
            [P("path", "The folder (a path such as prod/db)", true), P("description", "What the folder is for (none removes it)"), .. RuleParameters, JsonParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var path = PathArg(command);
            if (path == "") return Fail(output, "usage: secrets folder <path> [--description <text>] [--rule kind:id=actions] [--clear] [--no-inherit]");
            var (rules, bad) = ParseRules(command, output);
            if (bad) return 1;
            var description = Text(command, "description");
            var person = api.Person();
            var changesRules = ChangesRules(command, rules);
            if (!writes && (description != null || changesRules)) return Fail(output, "to change a folder use folder-set");
            if (!writes)
            {
                var detail = FolderDetail(api, path);
                if (detail == null) return Fail(output, $"no folder {Printable(path)}");
                if (Flag(command, "json")) output.Text(detail.ToJsonString());
                else
                {
                    output.Info($"{Printable(path)}{(detail["description"] != null ? $": {Printable(detail["description"]!.GetValue<string>())}" : "")} ({detail["count"]} secret(s))");
                    var own = vault.FolderRecords().FirstOrDefault(f => f.Path == path);
                    RulesText(output, detail["inherit"]!.GetValue<bool>(), (own?.Rules ?? []).Select(r => new QdSecretOriginRule(r.Subject, r.Actions, new QdSecretRuleOrigin("folder", path))));
                }
                return 0;
            }
            if (api.View().FolderChangeRefusal(path, changesRules) is var (refusedStatus, refusedMessage))
                return Fail(output, refusedStatus == 404 ? $"no folder {Printable(path)}" : refusedMessage.Replace(path, Printable(path)));
            await vault.PutFolderAsync(path, new QdSecretFolderPut
            {
                Description = description == "none" ? "" : description,
                Rules = rules ?? (Flag(command, "clear") ? [] : null),
                Inherit = Flag(command, "no-inherit") ? false : Flag(command, "inherit") ? true : null,
            });
            api.AuditQuietly("secrets.folder.put", changesRules ? $"{path} (rules)" : path);
            if (Flag(command, "json")) output.Text(FolderDetail(api, path)!.ToJsonString());
            else output.Success($"Saved the folder {Printable(path)}.");
            return 0;
        }
    }

    private sealed class FolderRmSub(Func<QdSecretsApi> api) : Sub(api, "folder-rm", "Deletes an empty folder (no secret and no folder below it)", QdRoutePolicy.SecretsWrite)
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [P("path", "The folder", true)];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var path = PathArg(command);
            if (path == "") return Fail(output, "usage: secrets folder-rm <path>");
            var person = api.Person();
            if (!vault.FolderRecords().Any(f => f.Path == path) || !vault.PermitFolder(path, person, QdSecretRuleKinds.Read).Allowed) return Fail(output, $"no folder {Printable(path)}");
            if (!vault.PermitFolder(path, person, QdSecretRuleKinds.Admin).Allowed) return Fail(output, $"you may not delete the folder {Printable(path)}");
            await vault.DeleteFolderAsync(path);
            api.AuditQuietly("secrets.folder.delete", path);
            output.Success($"Deleted the folder {Printable(path)}.");
            return 0;
        }
    }

    private sealed class FolderRenameSub(Func<QdSecretsApi> api) : Sub(api, "folder-rename", "Renames a folder: its secrets move with it and the settings and connections that refer to them are rewritten", QdRoutePolicy.SecretsAdmin)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [P("path", "The folder", true), P("to", "The new path", true), JsonParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var path = PathArg(command);
            var to = (Text(command, "to") ?? "").Trim('/');
            if (path == "" || to == "") return Fail(output, "usage: secrets folder-rename <path> --to <new path>");
            var result = await vault.RenameFolderAsync(path, to);
            api.AuditQuietly("secrets.folder.rename", $"{path} -> {to} ({result.Renamed} renamed)");
            if (Flag(command, "json"))
            {
                output.Text(RenameJson(result).ToJsonString());
                return 0;
            }
            output.Success($"Renamed {Printable(path)} to {Printable(to)}: {result.Renamed} secret(s) moved, {result.References.Updated} reference(s) rewritten.");
            foreach (var u in result.Unrewritten) output.Info($"{u.Kind} {Printable(u.Name)} still mentions an old name: change it by hand.");
            return 0;
        }
    }

    internal static JsonObject RenameJson(QdSecretFolderRename result)
    {
        var references = new JsonObject { ["updated"] = result.References.Updated };
        if (result.References.Settings != null) references["settings"] = result.References.Settings;
        if (result.References.Connections != null) references["connections"] = result.References.Connections;
        return new JsonObject
        {
            ["renamed"] = result.Renamed, ["from"] = result.From, ["to"] = result.To, ["references"] = references,
            ["unrewritten"] = new JsonArray([.. result.Unrewritten.Select(u =>
            {
                var o = new JsonObject { ["kind"] = u.Kind, ["name"] = u.Name };
                if (u.Id != null) o["id"] = u.Id;
                return (JsonNode?)o;
            })]),
        };
    }

    private sealed class RulesSub(Func<QdSecretsApi> api, bool writes)
        : Sub(api, writes ? "rules-set" : "rules", writes ? "Sets who may use, read, reveal, change and administer a secret (needs secrets:admin or the admin right on it)" : "Shows who may use, read, reveal, change and administer a secret",
            writes ? QdRoutePolicy.SecretsWrite : QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = !writes ? true : null;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [NameParameter, .. RuleParameters, JsonParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var name = NameOf(command, output, "secrets rules <name> [--rule kind:id=actions] [--clear] [--no-inherit]", allowEnv: false);
            if (name == null) return 1;
            var (rules, bad) = ParseRules(command, output);
            if (bad) return 1;
            var changes = ChangesRules(command, rules);
            if (!writes && changes) return Fail(output, "to change the rules use rules-set");
            if (writes && !changes) return Fail(output, "give --rule kind:id=actions, --clear or --no-inherit");
            var existing = await api.View().DescribeAsync(name);
            if (existing == null) return Fail(output, $"no secret {Printable(name)}");
            if (changes)
            {
                if (existing.Managed) return Fail(output, $"{Printable(name)} is managed by the server and takes no rules");
                if (!vault.ExplicitlyGranted(name, api.Person(), QdSecretRuleKinds.Admin, false)) return Fail(output, "changing the rules of a secret needs secrets:admin or the admin right on it");
                await vault.SetRulesAsync(name, rules ?? [], Flag(command, "no-inherit") ? false : Flag(command, "inherit") ? true : null);
                api.AuditQuietly("secrets.rules", $"{name}: {(rules ?? []).Count} rule(s){(Flag(command, "no-inherit") ? ", not inherited" : "")}");
            }
            // What the route tells: only the folders this person may read
            var access = api.View().ReadableAccess(name, vault.ExplainAccess(name));
            if (Flag(command, "json")) output.Text(AccessJson(access).ToJsonString());
            else RulesText(output, access.Inherit, access.Rules);
            return 0;
        }
    }

    private sealed class AccessSub(Func<QdSecretsApi> api) : Sub(api, "access", "Who can do what with a secret: the rules that apply, or --check <kind:id> --action <action> for one subject", QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            EnvParameter,
            NameParameter,
            P("check", "Ask for one subject: user:ann, group:dev, token:<id>, plugin:<id>, flow:<id>"),
            P("action", $"The action asked about: {string.Join(", ", QdSecretRuleKinds.Actions)} (default read)"),
            JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var name = NameOf(command, output, "secrets access <name> [--check <kind:id>] [--action <action>]");
            if (name == null) return 1;
            var check = Text(command, "check");
            if (check != null)
            {
                var action = Text(command, "action") ?? "read";
                if (!QdSecretRuleKinds.Actions.Contains(action)) return Fail(output, $"action is one of {string.Join(", ", QdSecretRuleKinds.Actions)}");
                // The route's decision: not found for a secret that is hidden or not there (an administrator may check a name that is not there yet)
                if (api.View().CheckAccess(name, check, action) is not var (decision, kind, id)) return Fail(output, $"no secret {Printable(name)}");
                if (Flag(command, "json"))
                {
                    output.Text(new JsonObject
                    {
                        ["name"] = name, ["action"] = action, ["allowed"] = decision.Allowed, ["reason"] = decision.Reason,
                        ["effective"] = new JsonArray([.. decision.Effective.Select(e => (JsonNode?)JsonValue.Create(e))]),
                        ["subject"] = new JsonObject { ["kind"] = kind, ["id"] = id },
                    }.ToJsonString());
                }
                else output.Info($"{check} {(decision.Allowed ? "may" : "may not")} {action} {Printable(name)} ({decision.Reason})");
                return 0;
            }
            var access = await api.View().ExplainAccessAsync(name);
            if (access == null) return Fail(output, $"no secret {Printable(name)}");
            if (Flag(command, "json")) output.Text(AccessJson(access).ToJsonString());
            else RulesText(output, access.Inherit, access.Rules);
            return 0;
        }
    }

    private sealed class EnvsSub(Func<QdSecretsApi> api) : Sub(api, "envs", "The environment this server runs in and the environments a secret can have a value for", QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParameter];

        protected override Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var known = vault.KnownEnvironments();
            if (Flag(command, "json"))
            {
                output.Text(new JsonObject { ["environment"] = vault.Environment, ["environments"] = new JsonArray([.. known.Select(e => (JsonNode?)JsonValue.Create(e))]) }.ToJsonString());
                return Task.FromResult(0);
            }
            output.Info(vault.Environment != null ? $"This server runs in {vault.Environment}." : "This server has no environment: it reads the base values.");
            output.Info($"Environments: {(known.Count == 0 ? "(none)" : string.Join(", ", known))}");
            return Task.FromResult(0);
        }
    }

    private static string FieldsText(IReadOnlyList<string> fields) => string.Join(", ", fields.Select(Printable));

    private static void RowsTable(ICliOutput output, QdSecretTransferPlan plan)
    {
        output.Table(
            plan.Rows.Select(r => new object?[] { Printable(r.OriginalName != null ? $"{r.Name} (was {r.OriginalName})" : r.Name), r.Environment ?? "", r.Action, r.Type, FieldsText(r.Fields), Printable(r.Reason ?? "") }),
            [Col.Code("Name"), Col.Text("Env"), Col.Text("Action"), Col.Text("Type"), Col.Text("Fields"), Col.Text("Reason")]);
        var c = plan.Counts();
        output.Info($"{c.Create} to create, {c.Update} to change, {c.Same} unchanged, {c.Invalid} invalid");
    }

    private static List<string>? NamesArg(CliProcessCommand command) =>
        Text(command, "names") is { } raw ? [.. raw.Split(',').Select(n => n.Trim()).Where(n => n.Length > 0)] : null;

    /// <summary>The passphrase of an export or a restore: from a file of the secrets-input folder or a prompt, never an argument.</summary>
    private static async Task<string?> PassphraseOf(CliProcessCommand command, ICliOutput output, QdSecretsApi api)
    {
        if (Text(command, "passphrase-file") is { } file) return System.Text.RegularExpressions.Regex.Replace(System.Text.Encoding.UTF8.GetString(ReadInputFile(api, file)), "\r?\n$", "");
        if (!output.Interactive)
        {
            Fail(output, "this terminal cannot ask for the passphrase: pass --passphrase-file <name> (a file of the secrets-input folder); a passphrase is never taken from an argument");
            return null;
        }
        var value = await output.PasswordAsync("Passphrase");
        if (string.IsNullOrEmpty(value))
        {
            Fail(output, "no passphrase given");
            return null;
        }
        return value;
    }

    private static string TransferProblem(QdSecretException e) => e is QdSecretTransferRequestException t ? string.Join("; ", t.Fields.Select(f => $"{f.Key}: {f.Value}")) : e.Message;

    /// <summary>A slot of a limit the API shares with the routes; false (after an error line) when there is none.</summary>
    private static bool Slot(ICliOutput output, QdSecretsApi api, Qodalis.Server.Connections.QdActorRateLimit limit, string what)
    {
        if (limit.Reserve(api.Actor) != null) return true;
        Fail(output, $"too many {what}: try again in {Math.Max(1, (int)Math.Ceiling(limit.RetryAfterMs(api.Actor) / 60_000.0))} minute(s)");
        return false;
    }

    private sealed class ImportSub(Func<QdSecretsApi> api) : Sub(api, "import", "Imports a .env or JSON file of the secrets-input folder: a preview of what would be created or changed, and with --apply the writing", QdRoutePolicy.SecretsWrite)
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            P("file", "The file, a name inside the secrets-input folder of the data folder", true),
            P("format", "env or json (default: json for a .json file, else env)"),
            P("folder", "Put the secrets in this folder"),
            EnvParameter,
            P("type", "text (one secret per entry, default) or keyvalue (the whole file is one secret, named by --name)"),
            P("name", "The name of the secret for --type keyvalue"),
            P("keep-names", "Keep the keys as they are (default: lower case, _ becomes -)", type: CommandParameterType.Boolean),
            P("names", "Only these rows (names, comma separated); default every row that is new or changed"),
            P("comment", "Why (kept with the versions)"),
            P("apply", "Write the rows; without it only the preview is shown", type: CommandParameterType.Boolean),
            JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var file = Text(command, "file");
            if (file == null) return Fail(output, "usage: secrets import --file <name> [--format env|json] [--folder <path>] [--env <name>] [--apply]");
            var (env, badEnv) = EnvArg(command, output);
            if (badEnv) return 1;
            try
            {
                var content = System.Text.Encoding.UTF8.GetString(ReadInputFile(api, file));
                var format = Text(command, "format") ?? (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "json" : "env");
                var body = new JsonObject { ["format"] = format, ["content"] = content, ["keepNames"] = Flag(command, "keep-names") };
                if (Text(command, "folder") is { } folder) body["folder"] = folder;
                if (env != null) body["env"] = env;
                if (Text(command, "type") is { } type) body["type"] = type;
                if (Text(command, "name") is { } name) body["name"] = name;
                var view = api.View();
                var plan = await QdSecretsTransferPlans.BuildImportAsync(view, QdSecretImportRequest.Of(body), api.Actor, Text(command, "comment"));
                if (!Flag(command, "apply"))
                {
                    if (Flag(command, "json")) output.Text(new JsonObject { ["items"] = new JsonArray([.. plan.Rows.Select(r => (JsonNode?)r.ToJson())]), ["counts"] = plan.Counts().ToJson() }.ToJsonString());
                    else RowsTable(output, plan);
                    return 0;
                }
                var result = await QdSecretsTransferPlans.ApplyAsync(view, plan, NamesArg(command));
                api.AuditQuietly("secrets.import", $"{result.Created} created, {result.Updated} updated, {result.Same} unchanged");
                api.AuditWrittenItemsQuietly("secrets.import.item", result);
                if (Flag(command, "json")) output.Text(result.ToJson().ToJsonString());
                else output.Success($"Imported: {result.Created} created, {result.Updated} changed, {result.Same} unchanged.");
                return 0;
            }
            catch (QdSecretException e)
            {
                return Fail(output, TransferProblem(e));
            }
        }
    }

    private sealed class ExportSub(Func<QdSecretsApi> api) : Sub(api, "export", "Exports secrets as a file encrypted with a passphrase (written to the secrets-input folder); there is no plain export", QdRoutePolicy.SecretsAdmin)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            P("passphrase-file", "A file of the secrets-input folder that holds the passphrase (at least 12 characters); without it you are asked"),
            P("paths", "Only these secrets and folders (comma separated); default all"),
            P("history", "Include the older versions", type: CommandParameterType.Boolean),
            JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var dir = api.InputDir;
            if (dir == null) return Fail(output, "exporting to a file is not available on this server");
            var passphrase = await PassphraseOf(command, output, api);
            if (passphrase == null) return 1;
            if (passphrase.Length < QdSecretTransfer.ExportMinPassphrase) return Fail(output, $"the passphrase needs at least {QdSecretTransfer.ExportMinPassphrase} characters");
            var paths = Text(command, "paths")?.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
            if (paths != null && paths.Any(p => !QdSecretConstants.IsValidName(p.Trim('/')))) return Fail(output, "paths are secret names or folders");
            if (!Slot(output, api, api.Exports, "exports")) return 1;
            var history = Flag(command, "history");
            var (items, skipped) = api.View().ExportItems(paths is { Count: > 0 } ? paths : null, history);
            if (items.Count == 0) return Fail(output, "there is nothing to export");
            var plain = new JsonObject { ["format"] = 1, ["exportedAt"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture), ["items"] = new JsonArray([.. items.Select(i => (JsonNode?)i.ToJson())]) };
            var file = await QdSecretTransfer.SealExportFileAsync(plain.ToJsonString(), passphrase);
            var details = $"{items.Count} secret(s){(skipped > 0 ? $", {skipped} unreadable left out" : "")}{(paths is { Count: > 0 } ? $", paths {string.Join(' ', paths)}" : "")}{(history ? ", with history" : "")}";
            try
            {
                await api.AuditAsync("secrets.export", details);
                await QdSecretsApi.AuditTransferItemsAsync(api.AuditAsync, "secrets.export.item", items.Select(i => (i.Name, i.Environment, "exported")));
            }
            catch (Exception) { return Fail(output, "the export could not be audited, so the file is not written"); }
            Directory.CreateDirectory(dir);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var day = DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var name = $"secrets-{day}.qd";
            for (var i = 2; File.Exists(Path.Combine(dir, name)); i++) name = $"secrets-{day}-{i}.qd";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var stream = new FileStream(Path.Combine(dir, name), options)) await stream.WriteAsync(System.Text.Encoding.UTF8.GetBytes(file));
            if (Flag(command, "json")) output.Text(new JsonObject { ["count"] = items.Count, ["skipped"] = skipped, ["file"] = name }.ToJsonString());
            else output.Success($"Exported {items.Count} secret(s) to {name} in the secrets-input folder. Keep the passphrase: without it the file cannot be opened.");
            return 0;
        }
    }

    private sealed class RestoreFileSub(Func<QdSecretsApi> api) : Sub(api, "restore-file", "Restores secrets from an export file of the secrets-input folder: a preview (what would be created or overwritten), and with --apply the writing, all or nothing", QdRoutePolicy.SecretsAdmin)
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            P("file", "The export file, a name inside the secrets-input folder of the data folder", true),
            P("passphrase-file", "A file of the secrets-input folder that holds the passphrase; without it you are asked"),
            P("names", "Only these secrets (names, comma separated; their environments come along); default all"),
            P("comment", "Why (kept with the versions)"),
            P("apply", "Write the rows; without it only the preview is shown", type: CommandParameterType.Boolean),
            JsonParameter,
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var file = Text(command, "file");
            if (file == null) return Fail(output, "usage: secrets restore-file --file <name> [--passphrase-file <name>] [--apply]");
            try
            {
                var content = System.Text.Encoding.UTF8.GetString(ReadInputFile(api, file));
                var passphrase = await PassphraseOf(command, output, api);
                if (passphrase == null) return 1;
                if (!Slot(output, api, api.Openings, "tries at opening a file")) return 1;
                string plain;
                try { plain = await QdSecretTransfer.OpenExportFileAsync(content, passphrase); }
                catch (QdSecretExportFileException e) { return Fail(output, e.Message); }
                var view = api.View();
                var plan = await QdSecretsTransferPlans.BuildRestoreAsync(view, QdSecretsTransferPlans.ItemsOfExport(plain).Items, api.Actor, Text(command, "comment"));
                if (!Flag(command, "apply"))
                {
                    var counts = plan.Counts();
                    if (Flag(command, "json"))
                        output.Text(new JsonObject { ["items"] = new JsonArray([.. plan.Rows.Select(r => (JsonNode?)r.ToJson())]), ["counts"] = counts.ToJson(), ["overwrites"] = counts.Update, ["total"] = plan.Rows.Count, ["historyRestored"] = false }.ToJsonString());
                    else
                    {
                        RowsTable(output, plan);
                        if (counts.Update > 0) output.Info($"{counts.Update} existing secret(s) would be overwritten.");
                    }
                    return 0;
                }
                var result = await QdSecretsTransferPlans.ApplyAsync(view, plan, NamesArg(command));
                api.AuditQuietly("secrets.restore.file", $"{result.Created} created, {result.Updated} overwritten, {result.Same} unchanged");
                api.AuditWrittenItemsQuietly("secrets.restore.file.item", result);
                if (Flag(command, "json")) { var o = result.ToJson(); o["historyRestored"] = false; output.Text(o.ToJsonString()); }
                else output.Success($"Restored: {result.Created} created, {result.Updated} overwritten, {result.Same} unchanged. The older versions in the file are not restored.");
                return 0;
            }
            catch (QdSecretException e)
            {
                return Fail(output, TransferProblem(e));
            }
        }
    }

    // Mounts of external backends (spec 1b.8)

    private static QdSecretMounts? MountsOf(QdSecretsApi api, ICliOutput output)
    {
        if (api.Mounts is { } mounts) return mounts;
        Fail(output, "this server has no mounts");
        return null;
    }

    private static string FieldProblems(QdSecretMountException e) =>
        e.Fields is { Count: > 0 } fields ? string.Join("; ", fields.Select(f => $"{Printable(f.Key)} {f.Value}")) : e.Message;

    private sealed class MountsSub(Func<QdSecretsApi> api) : Sub(api, "mounts", "Lists the mounts: folders of the vault that hold the secrets of an external backend, with their state", QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            if (MountsOf(api, output) is not { } mounts) return 1;
            // What the route tells: the mounts under folders this person may read, without their addresses and credentials
            var items = new List<QdSecretMountInfo>();
            foreach (var info in mounts.List().Items)
                if (await api.View().MountSeenAsync(info) is { } mine) items.Add(mine);
            var total = items.Count;
            if (Flag(command, "json"))
            {
                output.Text(new JsonObject { ["items"] = new JsonArray([.. items.Select(i => (JsonNode?)i.Json.DeepClone())]), ["total"] = total }.ToJsonString());
                return 0;
            }
            output.Table(
                items.Select(m => new object?[] { Printable(m.Id), Printable(m.Path), Printable(m.Backend), m.State, m.Count, m.ReadOnly || !m.Writable ? "read-only" : "read-write", Printable(m.LastRefreshAt ?? ""), Printable(m.LastError ?? "") }),
                [Col.Code("Mount"), Col.Code("Path"), Col.Text("Backend"), Col.Text("State"), Col.Number("Secrets"), Col.Text("Access"), Col.Text("Last read"), Col.Text("Last error")]);
            return 0;
        }
    }

    private sealed class MountBackendsSub(Func<QdSecretsApi> api) : Sub(api, "mount-backends", "Lists the kinds of external vault this server can mount, with what each takes", QdRoutePolicy.SecretsRead)
    {
        /// <inheritdoc />
        public override bool? ReadOnly { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [JsonParameter];

        protected override Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            if (MountsOf(api, output) is not { } mounts) return Task.FromResult(1);
            var items = mounts.Backends();
            if (Flag(command, "json"))
            {
                output.Text(new JsonArray([.. items.Select(b => (JsonNode?)new JsonObject
                {
                    ["id"] = b.Id, ["title"] = b.Title, ["capabilities"] = b.Capabilities.ToJson(),
                    ["fields"] = new JsonArray([.. b.Settings.Select(f => (JsonNode?)new JsonObject { ["key"] = f.Key, ["type"] = f.Type, ["required"] = f.Validation?.Required == true })]),
                })]).ToJsonString());
                return Task.FromResult(0);
            }
            if (items.Count == 0) output.Info("No backend is installed: add a plugin such as secrets-hashicorp, secrets-aws or secrets-azure.");
            else
                output.Table(
                    items.Select(b => new object?[] { Printable(b.Id), Printable(b.Title), b.Capabilities.Write ? "yes" : "no", b.Capabilities.Versions ? "yes" : "no", Printable(string.Join(", ", b.Settings.Select(f => $"{f.Key}{(f.Validation?.Required == true ? "*" : "")}"))) }),
                    [Col.Code("Backend"), Col.Text("Title"), Col.Text("Write"), Col.Text("Versions"), Col.Text("Settings")]);
            return Task.FromResult(0);
        }
    }

    private static readonly CliCommandParameterDescriptor[] MountParameters =
    [
        P("id", "The name of the mount (default: the path with - for /)"),
        P("setting", "A setting of the backend as key=value (several with commas): addresses, regions, names; never a credential"),
        P("secret", "A credential of the backend: its key (asked without echo), key=@file (a file of the secrets-input folder) or key=secret://name (a shared secret)"),
        P("refresh-seconds", "How often the secrets are read again (30 to 86400, default 300)"),
        P("max-stale-seconds", "How long the last values are served when the backend cannot be reached (default 86400)"),
        P("read-only", "Never write to the backend", type: CommandParameterType.Boolean),
        P("description", "What the mount is for"),
        JsonParameter,
    ];

    /// <summary>The repeated or comma-separated entries of an argument.</summary>
    private static List<string> ListArg(CliProcessCommand command, string name)
    {
        var raw = new List<string>();
        if (command.Args.TryGetValue(name, out var value))
        {
            if (value is JsonElement { ValueKind: JsonValueKind.Array } array) raw.AddRange(array.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText()));
            else if (value is System.Collections.IEnumerable list and not string) raw.AddRange(list.Cast<object?>().Select(o => o?.ToString() ?? ""));
            else if (CliEventsCommandProcessor.Arg(command, name) is { } one) raw.Add(one);
        }
        return [.. raw.SelectMany(v => v.Split(',')).Select(v => v.Trim()).Where(v => v.Length > 0)];
    }

    /// <summary>The settings of a mount from <c>--setting</c> and <c>--secret</c> (a credential is asked for without echo or read from a file, never taken from an argument). Null: an error was printed.</summary>
    private static async Task<JsonObject?> MountSettings(CliProcessCommand command, ICliOutput output, QdSecretsApi api)
    {
        var settings = new JsonObject();
        foreach (var entry in ListArg(command, "setting"))
        {
            var at = entry.IndexOf('=');
            if (at <= 0)
            {
                Fail(output, $"--setting is key=value (got {Printable(entry)})");
                return null;
            }
            var value = entry[(at + 1)..];
            settings[entry[..at]] = value == "true" ? true : value == "false" ? false : Regex.IsMatch(value, "^-?\\d+$") ? long.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : value;
        }
        foreach (var entry in ListArg(command, "secret"))
        {
            var at = entry.IndexOf('=');
            var key = at < 0 ? entry : entry[..at];
            var source = at < 0 ? null : entry[(at + 1)..];
            if (source != null && source.StartsWith('@')) settings[key] = Regex.Replace(System.Text.Encoding.UTF8.GetString(ReadInputFile(api, source[1..])), "\r?\n$", "");
            else if (source != null && source.StartsWith("secret://", StringComparison.Ordinal)) settings[key] = new JsonObject { ["secretRef"] = source["secret://".Length..] };
            else if (source == null)
            {
                if (!output.Interactive)
                {
                    Fail(output, $"this terminal cannot ask for {Printable(key)}: pass --secret {Printable(key)}=@<file> (a file of the secrets-input folder)");
                    return null;
                }
                var asked = await output.PasswordAsync(Printable(key));
                if (string.IsNullOrEmpty(asked))
                {
                    Fail(output, $"no value given for {Printable(key)}");
                    return null;
                }
                settings[key] = asked;
            }
            else
            {
                Fail(output, "--secret is a key (asked without echo), key=@file or key=secret://name: a credential is never taken from an argument");
                return null;
            }
        }
        return settings;
    }

    /// <summary>A whole number argument: null when it is not given, -1 when it is not a whole number.</summary>
    private static long? NumberArg(CliProcessCommand command, string name)
    {
        var raw = CliEventsCommandProcessor.Arg(command, name);
        if (raw == null || raw == "false") return null;
        return long.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : -1;
    }

    private sealed class MountAddSub(Func<QdSecretsApi> api) : Sub(api, "mount-add", "Mounts an external vault at a folder of the vault: its secrets appear there (read at start and on its interval, kept in memory only)", QdRoutePolicy.SecretsAdmin)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
            [P("path", "The folder to mount at (vault/prod)", true), P("backend", "The kind of vault (see mount-backends)", true), .. MountParameters];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            if (MountsOf(api, output) is not { } mounts) return 1;
            var path = (Text(command, "path") ?? QdValueHelpers.GetPositionals(command).FirstOrDefault() ?? "").Trim('/');
            var backend = Text(command, "backend");
            if (path.Length == 0 || backend == null) return Fail(output, "usage: secrets mount-add <path> --backend <id> [--setting key=value] [--secret key] [--read-only]");
            try
            {
                if (await MountSettings(command, output, api) is not { } settings) return 1;
                var input = new JsonObject { ["path"] = path, ["backend"] = backend, ["settings"] = settings };
                if (Text(command, "id") is { } id) input["id"] = id;
                if (Text(command, "description") is { } description) input["description"] = description;
                if (NumberArg(command, "refresh-seconds") is { } refresh) input["refreshSeconds"] = refresh;
                if (NumberArg(command, "max-stale-seconds") is { } stale) input["maxStaleSeconds"] = stale;
                if (Flag(command, "read-only")) input["readOnly"] = true;
                var info = await mounts.CreateAsync(input);
                api.AuditQuietly("secrets.mount.create", $"{info.Id} ({info.Path})");
                if (Flag(command, "json")) output.Text(info.Json.ToJsonString());
                else output.Success($"Mounted {Printable(info.Backend)} at {Printable(info.Path)} as {Printable(info.Id)}: {info.State}, {info.Count} secret(s){(info.LastError != null ? $" ({Printable(info.LastError)})" : "")}.");
                return 0;
            }
            catch (QdSecretMountException e) when (e.Fields is { Count: > 0 })
            {
                return Fail(output, FieldProblems(e));
            }
        }
    }

    private sealed class MountTestSub(Func<QdSecretsApi> api) : Sub(api, "mount-test", "Tries a saved mount (its id), or a backend with settings before saving it (--backend); a message never holds a credential", QdRoutePolicy.SecretsAdmin)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
            [P("mount", "The id of a saved mount"), P("backend", "Without a saved mount: the kind of vault to try"), .. MountParameters];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            if (MountsOf(api, output) is not { } mounts) return 1;
            var id = Text(command, "mount") ?? QdValueHelpers.GetPositionals(command).FirstOrDefault();
            var backend = Text(command, "backend");
            if (id == null && backend == null) return Fail(output, "usage: secrets mount-test <id>  or  secrets mount-test --backend <id> [--setting key=value] [--secret key]");
            if (api.MountTests.Reserve(api.Actor) == null) return Fail(output, "too many tests: try again in a minute");
            try
            {
                QdSecretMountTestResult result;
                if (id != null) result = await mounts.TestAsync(id);
                else
                {
                    if (await MountSettings(command, output, api) is not { } settings) return 1;
                    result = await mounts.TestAsync(new JsonObject { ["backend"] = backend, ["settings"] = settings });
                }
                api.AuditQuietly("secrets.mount.test", id ?? $"(unsaved {backend})");
                if (Flag(command, "json")) output.Text(result.ToJson().ToJsonString());
                else if (result.Ok) output.Success($"OK{(result.ServerVersion != null ? $", {Printable(result.ServerVersion)}" : "")}{(result.Secrets != null ? $", {result.Secrets} secret(s)" : "")} ({result.LatencyMs} ms).");
                else output.Error($"Failed: {Printable(result.Message ?? "no answer")}");
                return result.Ok ? 0 : 1;
            }
            catch (QdSecretMountException e) when (e.Fields is { Count: > 0 })
            {
                return Fail(output, FieldProblems(e));
            }
        }
    }

    private sealed class MountRefreshSub(Func<QdSecretsApi> api) : Sub(api, "mount-refresh", "Reads a mount's backend now instead of at the next interval", QdRoutePolicy.SecretsAdmin)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [P("mount", "The id of the mount", true), JsonParameter];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            if (MountsOf(api, output) is not { } mounts) return 1;
            var id = Text(command, "mount") ?? QdValueHelpers.GetPositionals(command).FirstOrDefault();
            if (id == null) return Fail(output, "usage: secrets mount-refresh <id>");
            var info = await mounts.RefreshAsync(id);
            api.AuditQuietly("secrets.mount.refresh", id);
            if (Flag(command, "json")) output.Text(info.Json.ToJsonString());
            else if (info.State == QdSecretMountStates.Ok) output.Success($"Read {info.Count} secret(s) from {Printable(info.Backend)}.");
            else output.Error($"{Printable(info.Id)} is {info.State}: {Printable(info.LastError ?? "the backend did not answer")}");
            return info.State == QdSecretMountStates.Ok ? 0 : 1;
        }
    }

    private sealed class MountRmSub(Func<QdSecretsApi> api) : Sub(api, "mount-rm", "Removes a mount: its secrets leave the vault (the backend is not touched); its credentials are deleted", QdRoutePolicy.SecretsAdmin)
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [P("mount", "The id of the mount", true)];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            if (MountsOf(api, output) is not { } mounts) return 1;
            var id = Text(command, "mount") ?? QdValueHelpers.GetPositionals(command).FirstOrDefault();
            if (id == null) return Fail(output, "usage: secrets mount-rm <id>");
            var was = mounts.Get(id);
            if (!await mounts.DeleteAsync(id)) return Fail(output, $"there is no mount {Printable(id)}");
            api.AuditQuietly("secrets.mount.delete", $"{id} ({was?.Path ?? "?"})");
            output.Success($"Removed the mount {Printable(id)}.");
            return 0;
        }
    }

    private sealed class MigrateSub(Func<QdSecretsApi> api) : Sub(api, "migrate", "Moves the secret settings that hold plain text into the vault (safe to repeat)", QdRoutePolicy.SecretsAdmin)
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var (moved, failed) = await api.Migrate();
            api.AuditQuietly("secrets.migrate", $"{moved} moved, {failed} failed");
            if (failed > 0) output.Warning($"{moved} setting(s) moved, {failed} failed (see the server log).");
            else output.Success($"{moved} setting(s) moved into the vault.");
            return failed > 0 ? 1 : 0;
        }
    }

    private sealed class RekeySub(Func<QdSecretsApi> api) : Sub(api, "rekey", "Wraps the data keys of the secrets under the current master key (values are not re-encrypted)", QdRoutePolicy.SecretsAdmin)
    {
        /// <inheritdoc />
        public override bool? Destructive { get; set; } = true;
        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, QdSecretsApi api, QdSecrets vault)
        {
            var result = await vault.RekeyAsync();
            api.AuditQuietly("secrets.rekey", $"{result.Rewrapped} re-wrapped, {result.Unreadable} unreadable");
            output.Success($"{result.Rewrapped} secret(s) re-wrapped{(result.Unreadable > 0 ? $", {result.Unreadable} unreadable (their key is not known)" : "")}.");
            return 0;
        }
    }
}
