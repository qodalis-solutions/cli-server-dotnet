using Microsoft.AspNetCore.Mvc;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>The permissions of the plugin (contract section 3).</summary>
public static class DockerPermissions
{
    public const string Read = "docker:read";
    public const string Manage = "docker:manage";
    public const string Exec = "docker:exec";
    public const string Admin = "docker:admin";
}

/// <summary>
/// The Docker REST API (<c>/api/v1/qcli/docker</c>): <c>docker:read</c> on GET, <c>docker:manage</c> on the other
/// methods, <c>docker:exec</c> under <c>/exec</c> and <c>docker:admin</c> under <c>/admin</c> (route permissions).
/// </summary>
[ApiController]
[Route(Prefix)]
public sealed class DockerController(DockerService docker) : ControllerBase
{
    /// <summary>Where the API is served.</summary>
    public const string Prefix = "/api/v1/qcli/docker";

    /// <summary>The service the routes call.</summary>
    internal DockerService Docker => docker;
}
