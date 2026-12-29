using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// How the Console signs users in: <c>password</c> (the Console's own form, backed by the
/// users plugin or the static admin credentials) or <c>external</c> (the users plugin delegates
/// authentication to the host application through an external auth adapter).
/// </summary>
public sealed class AdminAuthMode
{
    /// <summary>Mode name for the Console's own username/password form.</summary>
    public const string Password = "password";

    /// <summary>Mode name for sign-in through the host application.</summary>
    public const string External = "external";

    private readonly QdServerOptions _serverOptions;

    /// <summary>Initializes a new instance of the <see cref="AdminAuthMode"/> class.</summary>
    public AdminAuthMode(QdServerOptions serverOptions)
    {
        _serverOptions = serverOptions;
    }

    /// <summary>
    /// True when the host application signs users in (<see cref="QdServerOptions.ExternalAuthentication"/>,
    /// set by the users plugin's <c>UseExternalAuth</c>).
    /// </summary>
    public bool IsExternal => _serverOptions.ExternalAuthentication;

    /// <summary><see cref="External"/> or <see cref="Password"/>.</summary>
    public string Mode => IsExternal ? External : Password;
}
