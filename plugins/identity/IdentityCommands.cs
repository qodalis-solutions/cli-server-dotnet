using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.Users.Services;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Identity;

/// <summary>The <c>identity</c> terminal command: <c>providers</c>, <c>links [--user &lt;name&gt;]</c>, <c>unlink &lt;provider&gt; [--user &lt;name&gt;]</c>.</summary>
public sealed class IdentityCommands : IdentityProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public IdentityCommands(IdentityService service, IServiceProvider services) : base(service, services, "identity", "Sign-in providers and the accounts linked to a user")
    {
        Module = "identity";
        Icon = "🪪";
        Processors = [new IdentityProviders_(service, services), new IdentityLinks(service, services), new IdentityUnlink(service, services)];
    }

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal? caller, CancellationToken ct) =>
        new IdentityProviders_(Service, Services).HandleOutputAsync(command, output, ct);
}

public abstract class IdentityProcessor : CliCommandProcessor, ICliOutputCommandProcessor
{
    protected IdentityProcessor(IdentityService service, IServiceProvider services, string command, string description)
    {
        Service = service;
        Services = services;
        Command = command;
        Description = description;
    }

    protected IdentityService Service { get; }
    protected IServiceProvider Services { get; }

    public override string Command { get; set; }
    public override string Description { get; set; }

    protected abstract Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal? caller, CancellationToken ct);

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            return await RunAsync(command, output, Services.GetService<IHttpContextAccessor>().GetQdPrincipal(), cancellationToken);
        }
        catch (IdentityApiException ex)
        {
            output.Error($"Error: {ex.Message}");
            return 1;
        }
    }

    protected static string? Text(CliProcessCommand command, string name) =>
        command.Args.TryGetValue(name, out var v) ? v switch { string s => s, JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(), _ => null } : null;

    protected static readonly CliCommandParameterDescriptor UserParam = new()
    {
        Name = "user",
        Description = "The user (default: you); another user needs the users:read permission (users:update to unlink)",
        Type = CommandParameterType.String,
    };

    protected static int Fail(ICliOutput output, string message)
    {
        output.Error($"Error: {message}");
        return 1;
    }

    /// <summary>
    /// The user the command is about: <c>--user</c>, else the signed-in caller. Another user needs the permission (and, to change them, the users routes'
    /// "can act on" rule). Without a caller everything is allowed only on an unprotected server (decided from the configuration).
    /// </summary>
    protected async Task<(string Id, string Name, bool Own)?> SubjectAsync(CliProcessCommand command, QdPrincipal? caller, string permission, ICliOutput output, bool changes = false)
    {
        var named = Text(command, "user")?.Trim() ?? "";
        if (named.Length == 0 || (caller != null && (named == caller.UserName || named == caller.UserId)))
        {
            if (caller == null)
            {
                Fail(output, "sign in first, or name a user with --user");
                return null;
            }
            return (caller.UserId, caller.UserName, true);
        }
        if (caller == null && Service.ServerProtected)
        {
            Fail(output, "sign in first");
            return null;
        }
        if (caller != null && !caller.Can(permission))
        {
            Fail(output, $"forbidden: missing permission {permission}");
            return null;
        }
        var user = await Service.FindUserAsync(named);
        if (user == null)
        {
            Fail(output, $"user not found: {named}");
            return null;
        }
        if (changes && caller != null) await Service.EnsureCanActOnAsync(caller.UserId, caller.Permissions, user);
        return (user.Id, user.Name, false);
    }

    protected static string When(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyy-MM-dd HH:mm");
}

internal sealed class IdentityProviders_ : IdentityProcessor
{
    public IdentityProviders_(IdentityService service, IServiceProvider services) : base(service, services, "providers", "Lists the sign-in providers: id, title, configured, enabled") => Parameters = [];

    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal? caller, CancellationToken ct)
    {
        var providers = Service.Registered();
        if (providers.Count == 0)
        {
            output.Info("No sign-in providers are registered.");
            return Task.FromResult(0);
        }
        output.Table(providers.Select(p => new object?[] { p.Id, p.Title, p.Configured() ? "yes" : "no", p.Enabled() ? "yes" : "no" }).ToList(),
            [Col.Code("Id"), Col.Text("Title"), Col.Text("Configured"), Col.Text("Enabled")]);
        return Task.FromResult(0);
    }
}

internal sealed class IdentityLinks : IdentityProcessor
{
    public IdentityLinks(IdentityService service, IServiceProvider services) : base(service, services, "links", "Lists the accounts linked to you (or to --user)")
    {
        Parameters = [UserParam];
        Examples = [new CliCommandExample("identity links", "Your linked sign-in accounts")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal? caller, CancellationToken ct)
    {
        if (await SubjectAsync(command, caller, UsersPermissions.UsersRead, output) is not { } who) return 1;
        var view = await Service.LinksViewAsync(who.Id);
        output.KeyValue([new KeyValueEntry { Key = "User", Value = who.Name }, new KeyValueEntry { Key = "Password", Value = view.HasPassword ? "set" : "not set" }]);
        if (view.Links.Count == 0)
        {
            output.Info("No linked accounts.");
            return 0;
        }
        output.Table(view.Links.Select(l => new object?[] { l.Provider, l.Login ?? "", l.Email ?? "", When(l.CreatedAt), When(l.LastUsedAt) }).ToList(),
            [Col.Code("Provider"), Col.Text("Login"), Col.Text("Email"), Col.Text("Linked"), Col.Text("Last used")]);
        return 0;
    }
}

internal sealed class IdentityUnlink : IdentityProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public IdentityUnlink(IdentityService service, IServiceProvider services) : base(service, services, "unlink", "Unlinks a provider from you (or from --user)")
    {
        AcceptsRawInput = true;
        ValueRequired = true;
        Parameters = [UserParam];
        Examples = [new CliCommandExample("identity unlink github", "Stop signing in with GitHub")];
    }

    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, QdPrincipal? caller, CancellationToken ct)
    {
        var provider = QdValueHelpers.GetPositionals(command).FirstOrDefault();
        if (string.IsNullOrEmpty(provider)) return Fail(output, "name the provider: identity unlink <provider>");
        if (await SubjectAsync(command, caller, UsersPermissions.UsersUpdate, output, changes: true) is not { } who) return 1;
        // Removing your own sign-in method is a session only: an API token never changes sign-in methods
        if (who.Own && caller?.TokenId != null) return Fail(output, "API tokens cannot change sign-in methods");
        await Service.UnlinkAsync(who.Id, provider, caller?.UserName ?? "terminal", caller?.UserId, who.Own);
        output.Success($"Unlinked {provider} from {who.Name}.");
        return 0;
    }
}
