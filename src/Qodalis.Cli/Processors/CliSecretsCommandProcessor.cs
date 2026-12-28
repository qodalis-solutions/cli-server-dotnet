using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Abstractions.Helpers;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Processors;

/// <summary>
/// <c>secrets</c>: <c>list</c>, <c>status</c>, <c>set</c>, <c>rm</c>, <c>reveal</c>, <c>migrate</c> and <c>rekey</c>. Each sub-command applies the rule of its API route (its permission;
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
            new ListSub(api), _status, new SetSub(api), new RmSub(api), new RevealSub(api), new MigrateSub(api), new RekeySub(api),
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

    private static readonly CliCommandParameterDescriptor NameParameter = P("name", "The secret name", true);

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

    private sealed class ListSub(Func<CliSecretsApi> api) : Sub(api, "list", "Lists the secrets: names, owners and state, never values", CliRoutePolicy.SecretsRead)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            P("owner", "Only the secrets of this plugin (`none`: the shared ones)"), P("q", "Only names or descriptions containing this text"),
            P("page", "Page, from 1", type: CommandParameterType.Number, defaultValue: 1), P("size", "Rows per page (1 to 100)", type: CommandParameterType.Number, defaultValue: 20),
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var owner = Text(command, "owner");
            var result = await vault.ListAsync(new CliSecretFilter
            {
                Page = Int(command, "page", 1, 1_000_000), Size = Int(command, "size", 20, 100), Q = Text(command, "q"),
                SharedOnly = owner == "none", Owner = owner == "none" ? null : owner,
            });
            if (result.Items.Count == 0)
            {
                output.Info("No secrets.");
                return 0;
            }
            output.Table(
                result.Items.Select(s => new object?[] { Printable(s.Name), s.Owner ?? "(shared)", s.Managed ? "yes" : "", s.Version, s.RotatedAt, s.Readable ? "" : $"unreadable (needs {s.Kid})", Printable(s.Description) }),
                [Col.Code("Name"), Col.Text("Owner"), Col.Text("Managed"), Col.Number("Version"), Col.Text("Rotated"), Col.Text("State"), Col.Text("Description")]);
            output.Info($"{result.Total} secret(s)");
            return 0;
        }
    }

    private sealed class StatusSub(Func<CliSecretsApi> api) : Sub(api, "status", "The vault: where the master key comes from, unreadable secrets, plain-text settings", CliRoutePolicy.SecretsRead)
    {
        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var s = vault.Status();
            var plain = await api.PlainTextSettings();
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

    private sealed class SetSub(Func<CliSecretsApi> api) : Sub(api, "set", "Creates or replaces a secret; asks for the value without echoing it", CliRoutePolicy.SecretsWrite)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } =
        [
            NameParameter, P("description", "What the secret is for"),
            P("value", "The value; WARNING: the terminal history keeps it. Leave it out to be asked without echo"),
        ];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var name = NameOf(command, output, "secrets set <name> [--description <text>]");
            if (name == null) return 1;
            var existing = await vault.DescribeAsync(name);
            if (existing?.Managed == true) return Fail(output, $"{Printable(name)} is managed by the server: change the setting or connection it belongs to");
            var value = CliEventsCommandProcessor.Arg(command, "value");
            if (value == null)
            {
                if (!output.Interactive) return Fail(output, "this terminal cannot ask for the value: pass --value (the terminal history keeps it)");
                value = await output.PasswordAsync($"Value of {Printable(name)}");
                if (string.IsNullOrEmpty(value)) return Fail(output, "no value given");
            }
            await vault.SetAsync(name, value, new CliSecretSetOptions { Description = Text(command, "description") });
            api.AuditQuietly(existing != null ? "secrets.set" : "secrets.create", name);
            output.Success($"{(existing != null ? "Replaced" : "Created")} {Printable(name)}.");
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

    private sealed class RevealSub(Func<CliSecretsApi> api) : Sub(api, "reveal", "Shows the value of a secret (needs a reason; audited)", CliRoutePolicy.SecretsReveal)
    {
        public override IEnumerable<ICliCommandParameterDescriptor>? Parameters { get; set; } = [NameParameter, P("reason", "Why the value is needed (3 to 200 characters)", true)];

        protected override async Task<int> Run(CliProcessCommand command, ICliOutput output, CliSecretsApi api, CliSecrets vault)
        {
            var name = NameOf(command, output, "secrets reveal <name> --reason <text>");
            if (name == null) return 1;
            var reason = (Text(command, "reason") ?? "").Trim();
            if (reason.Length < 3 || reason.Length > 200) return Fail(output, "give --reason <text>: 3 to 200 characters");
            var info = await vault.DescribeAsync(name);
            if (info == null) return Fail(output, $"no secret {Printable(name)}");
            var value = vault.Get(name);
            if (value == null) return Fail(output, $"{Printable(name)} cannot be read with this server's keys (it needs {info.Kid})");
            api.AuditQuietly("secrets.reveal", $"{name}: {reason}");
            output.Text(value);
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
