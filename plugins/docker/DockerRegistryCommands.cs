using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using static Qodalis.Server.Plugin.Docker.DockerCommandSupport;

namespace Qodalis.Server.Plugin.Docker;

// The registry commands (section 14.1; server-node's RegistriesProcessor, LoginProcessor and LogoutProcessor): all docker:admin.

internal sealed class RegistriesProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? ReadOnly { get; set; } = true;
    public RegistriesProcessor(DockerService service) : base(service, "registries", "Lists the registry logins", [JsonParam()])
    {
        Aliases = ["registry"];
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a table Server, Username, Added by, Updated (datetime); empty: info <c>No registries.</c> <c>--json</c>: the route's answer.</summary>
    protected override Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        var result = Service.Registries();
        if (Flag(command, "json")) return Task.FromResult(PrintJson(output, result));
        if (result.Registries.Count == 0)
        {
            output.Info("No registries.");
            return Task.FromResult(0);
        }
        output.Table(result.Registries.Select(r => new object?[] { r.Server, r.Username, r.AddedBy, r.UpdatedAt }).ToList(),
            [Col.Text("Server"), Col.Text("Username"), Col.Text("Added by", "addedBy"), Col.DateTime("Updated")]);
        return Task.FromResult(0);
    }
}

internal sealed class LoginProcessor : DockerProcessor
{
    public LoginProcessor(DockerService service) : base(service, "login", "Saves the login to a private registry (the password is asked)",
    [
        HostParam(),
        Param("username", "The user name (asked when missing)", CommandParameterType.String),
    ])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>
    /// Output v2: asks the user name (when <c>--username</c> is missing) and the password (a password prompt), checks the login with the engine of the host and adds or
    /// updates the entry: success <c>Logged in to &lt;server&gt; as &lt;username&gt;</c>. There is no flag that takes a password.
    /// </summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } raw) return Fail(output, "name a registry: docker login <server>");
        if (Arg(command, "password") is not null) return Fail(output, "docker login has no --password flag: it asks for the password");
        var server = DockerRegistries.NormalizeServer(raw);
        Service.AssertWritable();
        if (!output.Interactive) return Fail(output, "docker login needs an interactive terminal");
        var username = Text(command, "username") is { Length: > 0 } given ? given : await output.InputAsync("Username");
        if (string.IsNullOrEmpty(username)) return Fail(output, "a username is required");
        var password = await output.PasswordAsync("Password");
        if (string.IsNullOrEmpty(password)) return Fail(output, "a password is required");
        var body = new System.Text.Json.Nodes.JsonObject { ["username"] = username, ["password"] = password };
        if (Service.Registry(server) != null) await Service.UpdateRegistryAsync(HostOf(command), server, body, Caller, ct);
        else
        {
            body["server"] = server;
            await Service.AddRegistryAsync(HostOf(command), body, Caller, ct);
        }
        output.Success($"Logged in to {server} as {username}");
        return 0;
    }
}

internal sealed class LogoutProcessor : DockerProcessor
{
    /// <inheritdoc />
    public override bool? Destructive { get; set; } = true;
    public LogoutProcessor(DockerService service) : base(service, "logout", "Removes the login to a registry", [YesParam()])
    {
        TakesValue();
        RequiredPermissions = [DockerPermissions.Admin];
    }

    /// <summary>Output v2: a confirm <c>Remove the login to &lt;server&gt;?</c>; declined: info <c>Not removed.</c>; a success <c>Removed the login to &lt;server&gt;</c>.</summary>
    protected override async Task<int> RunAsync(CliProcessCommand command, ICliOutput output, CancellationToken ct)
    {
        if (First(command) is not { } raw) return Fail(output, "name a registry: docker logout <server>");
        Service.AssertWritable();
        var found = Service.Registry(raw) ?? throw new DockerEngineException(404, $"no such registry: {raw}");
        if (!await ConfirmedAsync(command, output, $"Remove the login to {found.Server}?"))
        {
            output.Info("Not removed.");
            return 0;
        }
        await Service.RemoveRegistryAsync(found.Server, Caller);
        output.Success($"Removed the login to {found.Server}");
        return 0;
    }
}
