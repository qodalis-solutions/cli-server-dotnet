using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Qodalis.Server.Plugin.Admin.Services;

/// <summary>
/// Admin configuration: the credentials, JWT settings, appearance and sign-in URL; reads the credentials from
/// environment variables. The Console's Settings page is served by the config providers (<c>auth</c> and <c>logs</c>
/// here, the server's built-in ones and the plugins').
/// </summary>
public class AdminConfig
{
    /// <summary>
    /// Keeps the <c>logs</c> (the log buffer) and <c>console</c> config providers' changes in this store (its own) instead of the server's
    /// default one; the host's store for the provider's id (<c>qd.SetConfigStore(store, "logs")</c>) still wins.
    /// </summary>
    public Qodalis.Server.Abstractions.Config.IQdConfigStore? LogsConfigStore { get; set; }

    /// <summary>
    /// Console plugins (and server plugins) from the marketplace (on by default): the marketplace's URL, who may install
    /// (<c>verified</c>, <c>listed</c>, <c>off</c>), where installed Console plugins are kept (default
    /// <c>&lt;data dir&gt;/console-plugins</c>) and the HTTP handler. <c>Enabled = false</c> turns it off.
    /// </summary>
    public ConsoleMarketplaceOptions Marketplace { get; set; } = new();

    /// <summary>
    /// The periodic check for updates while the marketplace is on (marketplace plugins, plugins added in code, the server
    /// package): <c>Enabled</c> (default true), <c>Interval</c> (6 hours; a job of the jobs plugin when it is mounted),
    /// <c>InitialDelay</c> (60 s after a start). <c>Enabled = false</c> turns the periodic check off; "Check now"
    /// (<c>POST /api/v1/qd/updates/check</c>) still works.
    /// </summary>
    public AdminUpdateCheckOptions UpdateChecks { get; set; } = new();

    /// <summary>
    /// Whether the server's root address redirects to the Console when nothing is stored in the setting <c>address.redirectRoot</c> of the <c>console</c> config provider
    /// (a stored value wins). Set it with <see cref="RedirectRoot"/>.
    /// </summary>
    public bool RedirectRootByDefault { get; private set; }

    /// <summary>
    /// For an app that serves only the Console: <c>GET</c> and <c>HEAD</c> of exactly <c>/</c> answer 302 to the Console (<c>/qd/admin/</c>, behind the path base). This is the default of the
    /// setting <c>address.redirectRoot</c> (editable in the Console); a stored setting wins. Off unless called.
    /// </summary>
    /// <param name="value">Whether the redirect is on by default.</param>
    public AdminConfig RedirectRoot(bool value = true)
    {
        RedirectRootByDefault = value;
        return this;
    }

    /// <summary>The builder's default pages of the server's own error pages, by status (404, 403, 500, 503); a stored setting wins.</summary>
    public IReadOnlyDictionary<int, string> ErrorPageDefaults => _errorPages;

    private readonly Dictionary<int, string> _errorPages = [];

    /// <summary>
    /// The default HTML of a page the server answers itself (404, 403, 500 or 503; setting <c>errorPages</c> of the <c>console</c> provider): a value stored from the Console wins over it.
    /// The tokens <c>{{path}}</c>, <c>{{status}}</c>, <c>{{serverName}}</c> and <c>{{homeUrl}}</c> are filled in escaped; at most 256 KB; no script, iframe, object, embed, base,
    /// http-equiv or on... attributes (such a page throws here). <c>null</c> takes the default back.
    /// </summary>
    public AdminConfig SetErrorPage(int status, string? html)
    {
        if (status is not (404 or 403 or 500 or 503)) throw new ArgumentException($"no error page for status {status}", nameof(status));
        if (html == null) _errorPages.Remove(status);
        else
        {
            if (Qodalis.Server.ErrorPages.QdErrorPageText.Refusal(html) is { } refusal) throw new ArgumentException($"the {status} page {refusal}", nameof(html));
            _errorPages[status] = html;
        }
        return this;
    }

    private readonly ILogger<AdminConfig> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="AdminConfig"/> class.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    public AdminConfig(ILogger<AdminConfig> logger)
    {
        _logger = logger;
    }

    /// <summary>Admin username for login.</summary>
    /// <summary>
    /// Origins that may embed the Console in a frame (<c>https://host.example</c>). Default none: only the Console's own origin
    /// (<c>frame-ancestors 'self'</c>, <c>X-Frame-Options: SAMEORIGIN</c>). When set, <c>frame-ancestors</c> lists them after
    /// <c>'self'</c> and <c>X-Frame-Options</c> is not sent.
    /// </summary>
    public List<string> AllowFraming { get; set; } = [];

    public string Username { get; set; } = "admin";
    /// <summary>Admin password for login.</summary>
    public string Password { get; set; } = "admin";
    /// <summary>Secret key used for signing JWT tokens.</summary>
    public string JwtSecret { get; set; } = string.Empty;
    /// <summary>Duration before JWT tokens expire.</summary>
    public TimeSpan JwtExpiry { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Optional explicit path to the Qodalis Console's dist directory.</summary>
    public string? ConsolePath { get; set; }

    /// <summary>
    /// Color scheme of the Console: the mode and per-scheme color overrides.
    /// Served at <c>/qd/admin/theme.json</c>; values are validated at startup.
    /// </summary>
    public AdminTheme Theme { get; set; } = new();

    /// <summary>
    /// The Console's name and icon and its terminal's branding, for applications that ship the Console under
    /// their own name. Served with the color scheme at <c>/qd/admin/theme.json</c>; values are validated at
    /// startup. Unset: Qodalis Cli Admin with the Qodalis Solutions logo.
    /// </summary>
    public AdminBranding Branding { get; set; } = new();

    /// <summary>
    /// Where the host application signs users in, shown by the Console in external sign-in mode
    /// (users plugin with an external auth adapter) and returned by <c>GET /api/v1/qd/auth/mode</c>.
    /// An absolute <c>http(s)</c> URL or a root-relative path (<c>/sign-in</c>). Null: the Console
    /// tells users to sign in through the host application.
    /// </summary>
    /// <remarks>
    /// The Console sends users back: it fills <c>{returnTo}</c> in the URL, or appends <c>returnTo=</c>, with the
    /// Console page they were on (e.g. a terminal link's approval page); after signing in, the host opens that URL
    /// with <c>#token=&lt;bearer token&gt;</c>.
    /// </remarks>
    public string? SignInUrl { get; set; }

    /// <summary>
    /// Validates the options set by the host. Throws <see cref="ArgumentException"/> on an invalid
    /// <see cref="SignInUrl"/> or <see cref="Marketplace"/> option.
    /// </summary>
    internal void Validate()
    {
        (Marketplace ?? throw new ArgumentException("AdminConfig.Marketplace must be set", nameof(Marketplace))).Validate();
        (UpdateChecks ?? throw new ArgumentException("AdminConfig.UpdateChecks must be set", nameof(UpdateChecks))).Validate();
        if (SignInUrl != null && !IsValidSignInUrl(SignInUrl))
        {
            throw new ArgumentException(
                $"AdminConfig.SignInUrl must be an absolute http(s) URL or a root-relative path, got '{SignInUrl}'.",
                nameof(SignInUrl));
        }
    }

    /// <summary>
    /// True for an absolute <c>http</c>/<c>https</c> URL with a host, or a root-relative path
    /// (<c>/sign-in</c>; not protocol-relative <c>//host</c>). Rejects other schemes such as
    /// <c>javascript:</c>, and control characters or whitespace.
    /// </summary>
    public static bool IsValidSignInUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            return false;

        if (value.StartsWith('/'))
            return value.Length == 1 || (value[1] != '/' && value[1] != '\\');

        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrEmpty(uri.Host);
    }

    /// <summary>
    /// Resolves configuration from environment variables, falling back to configured defaults.
    /// </summary>
    internal void ResolveFromEnvironment()
    {
        var envUser = Environment.GetEnvironmentVariable("QD_ADMIN_USERNAME");
        if (!string.IsNullOrEmpty(envUser)) Username = envUser;

        var envPass = Environment.GetEnvironmentVariable("QD_ADMIN_PASSWORD");
        if (!string.IsNullOrEmpty(envPass)) Password = envPass;

        var envSecret = Environment.GetEnvironmentVariable("QD_ADMIN_JWT_SECRET");
        if (!string.IsNullOrEmpty(envSecret))
        {
            JwtSecret = envSecret;
        }
        else if (string.IsNullOrEmpty(JwtSecret))
        {
            // Generate a random 256-bit secret
            var bytes = new byte[32];
            using var rng = RandomNumberGenerator.Create();
            rng.GetBytes(bytes);
            JwtSecret = Convert.ToBase64String(bytes);
        }

        if (Username == "admin" && Password == "admin")
        {
            _logger.LogWarning("Using default admin credentials. Set QD_ADMIN_USERNAME and QD_ADMIN_PASSWORD environment variables.");
        }
    }

    /// <summary>
    /// Validates the provided credentials against the configured admin username and password using constant-time comparison.
    /// </summary>
    /// <param name="username">The username to validate.</param>
    /// <param name="password">The password to validate.</param>
    /// <returns>True if both username and password match.</returns>
    public bool ValidateCredentials(string username, string password)
    {
        var usernameMatch = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(username),
            Encoding.UTF8.GetBytes(Username));
        var passwordMatch = CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(password),
            Encoding.UTF8.GetBytes(Password));
        return usernameMatch && passwordMatch;
    }

    /// <summary>True while the well-known <c>admin</c> / <c>admin</c> credentials are in effect.</summary>
    public bool UsesDefaultCredentials() => Username == "admin" && Password == "admin";
}
