using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Config;

namespace Qodalis.Cli.Plugin.Identity.GitHub;

/// <summary>The options of <c>AddGitHub(o =&gt; ...)</c>. Code values are the defaults of the settings (provider <c>identity-github</c>).</summary>
public sealed class GitHubIdentityOptions
{
    /// <summary>Of the GitHub OAuth app (callback: <c>&lt;server&gt;/api/v1/qcli/identity/github/callback</c>).</summary>
    public string? ClientId { get; set; }

    /// <summary>Of the GitHub OAuth app (kept as a secret, never returned).</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Default <c>read:user user:email</c>; <c>read:org</c> is added with <see cref="AllowedOrganizations"/>.</summary>
    public List<string> Scopes { get; set; } = ["read:user", "user:email"];

    /// <summary><c>https://github.com</c>; a GitHub Enterprise server (or the fake of a test).</summary>
    public string BaseUrl { get; set; } = "https://github.com";

    /// <summary><c>https://api.github.com</c>.</summary>
    public string ApiUrl { get; set; } = "https://api.github.com";

    /// <summary>The person must be a member of one of these organizations (<c>GET /user/orgs</c>), else <c>not_allowed</c>.</summary>
    public List<string> AllowedOrganizations { get; set; } = [];

    /// <summary>Per request, default 10000.</summary>
    public int TimeoutMs { get; set; } = 10_000;

    /// <summary>Default true; the setting <c>enabled</c> changes it.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>The HTTP client of the calls to GitHub (default: a shared one); tests hand one with a fake handler.</summary>
    public HttpClient? HttpClient { get; set; }

    /// <summary>The live settings (the plugin entry hands the server's); by default a provider of its own is built and registered.</summary>
    public CliStoredConfigProvider? SettingsProvider { get; set; }
}

/// <summary>The GitHub sign-in provider: OAuth authorization code with PKCE.</summary>
public sealed class GitHubIdentityProvider : ICliIdentityProvider
{
    public const string ProviderId = "github";
    public const string SettingsId = "identity-github";
    private const string UserAgent = "qodalis-cli-server";
    private static readonly HttpClient Shared = new();

    private readonly GitHubIdentityOptions _options;
    private readonly string _base;
    private readonly string _api;
    private readonly HttpClient _http;

    public GitHubIdentityProvider(GitHubIdentityOptions? options = null)
    {
        _options = options ?? new GitHubIdentityOptions();
        OwnSettings = _options.SettingsProvider == null ? CreateSettingsProvider(_options) : null;
        Settings = _options.SettingsProvider ?? OwnSettings!;
        _base = _options.BaseUrl.TrimEnd('/');
        _api = _options.ApiUrl.TrimEnd('/');
        _http = _options.HttpClient ?? Shared;
    }

    /// <summary>The live settings (<c>clientId</c>, <c>clientSecret</c>, <c>enabled</c>, <c>allowedOrganizations</c>).</summary>
    public CliStoredConfigProvider Settings { get; }

    /// <summary>The settings provider this provider built (null when the entry handed the server's), to register with the server.</summary>
    public CliStoredConfigProvider? OwnSettings { get; }

    public string Id => ProviderId;
    public string Title => "GitHub";
    public string? Icon => "github";

    /// <summary>The settings of the provider; options given in code are the defaults.</summary>
    public static List<CliConfigSettingDefinition> SettingDefinitions(GitHubIdentityOptions options) =>
    [
        new()
        {
            Key = "clientId", Label = "Client ID", Description = "Of the GitHub OAuth app (callback: <server>/api/v1/qcli/identity/github/callback)", Type = CliConfigEntryTypes.String,
            Default = options.ClientId ?? "", Source = string.IsNullOrEmpty(options.ClientId) ? null : "code",
        },
        new()
        {
            Key = "clientSecret", Label = "Client secret", Description = "Of the GitHub OAuth app (kept as a secret, never returned)", Type = CliConfigEntryTypes.Secret,
            Default = string.IsNullOrEmpty(options.ClientSecret) ? null : JsonValue.Create(options.ClientSecret), Sensitive = true, Source = string.IsNullOrEmpty(options.ClientSecret) ? null : "code",
        },
        new() { Key = "enabled", Label = "Enabled", Description = "Offer \"Continue with GitHub\"", Type = CliConfigEntryTypes.Boolean, Default = options.Enabled },
        new()
        {
            Key = "allowedOrganizations", Label = "Allowed organizations", Type = CliConfigEntryTypes.StringList, Default = IdentitySettings.ToArray(options.AllowedOrganizations),
            Description = "Only members of these GitHub organizations may sign in; empty: anyone with a GitHub account",
        },
    ];

    /// <summary>A settings provider (id <c>identity-github</c>, order 73), for the host that did not get the server's.</summary>
    public static CliStoredConfigProvider CreateSettingsProvider(GitHubIdentityOptions options) => new(new CliStoredConfigProviderOptions
    {
        Id = SettingsId,
        Title = "Identity: GitHub",
        Description = "Sign in with GitHub",
        Order = 73,
        Sections = [new CliConfigSectionDefinition { Id = "settings", Title = "GitHub", Settings = SettingDefinitions(options) }],
    });

    private string Text(string key) => Settings.GetValue("settings", key) is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
    private string ClientId => Text("clientId");
    private string ClientSecret => Text("clientSecret");
    private List<string> Organizations => IdentitySettings.List(Settings.GetValue("settings", "allowedOrganizations"));

    public bool Configured() => ClientId.Length > 0 && ClientSecret.Length > 0;

    public bool Enabled() => !(Settings.GetValue("settings", "enabled") is JsonValue v && v.TryGetValue<bool>(out var on) && !on);

    private List<string> Scopes()
    {
        var scopes = new List<string>(_options.Scopes);
        if (Organizations.Count > 0 && !scopes.Contains("read:org")) scopes.Add("read:org");
        return scopes;
    }

    /// <summary>Form-encodes like <c>URLSearchParams</c>: space as <c>+</c>, only <c>A-Za-z0-9*-._</c> left as they are.</summary>
    internal static string Encode(string value)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '*' or '-' or '.' or '_') sb.Append(c);
            else if (c == ' ') sb.Append('+');
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    public Task<string> AuthorizeUrlAsync(IdentityAuthorizeContext context)
    {
        (string, string)[] query =
        [
            ("client_id", ClientId), ("redirect_uri", context.RedirectUri), ("state", context.State), ("scope", string.Join(' ', Scopes())),
            ("code_challenge", context.CodeChallenge), ("code_challenge_method", "S256"), ("allow_signup", "true"),
        ];
        return Task.FromResult($"{_base}/login/oauth/authorize?{string.Join('&', query.Select(p => $"{Encode(p.Item1)}={Encode(p.Item2)}"))}");
    }

    private async Task<HttpResponseMessage> CallAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.TimeoutMs);
        try
        {
            // The body is read inside the timeout too: buffer it
            var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token);
            return response;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new IdentityProviderException(IdentityErrorCodes.ProviderError, "GitHub could not be reached");
        }
    }

    private Task<HttpResponseMessage> ApiGetAsync(string path, string token, CancellationToken cancellationToken)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{_api}{path}");
        request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return CallAsync(request, cancellationToken);
    }

    private static async Task<JsonElement?> ReadJsonAsync(HttpResponseMessage response)
    {
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<IdentityProfile> ProfileAsync(IdentityProfileContext context, CancellationToken cancellationToken = default)
    {
        if (!context.Query.TryGetValue("code", out var code) || code.Length == 0) throw new IdentityProviderException(IdentityErrorCodes.ProviderError, "GitHub sent no code");
        var tokenRequest = new HttpRequestMessage(HttpMethod.Post, $"{_base}/login/oauth/access_token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret,
                ["code"] = code,
                ["redirect_uri"] = context.RedirectUri,
                ["code_verifier"] = context.CodeVerifier,
            }),
        };
        tokenRequest.Headers.TryAddWithoutValidation("Accept", "application/json");
        string? token = null;
        using (var tokenResponse = await CallAsync(tokenRequest, cancellationToken))
        {
            if (tokenResponse.IsSuccessStatusCode && await ReadJsonAsync(tokenResponse) is { ValueKind: JsonValueKind.Object } body
                && !(body.TryGetProperty("error", out var error) && Truthy(error))
                && body.TryGetProperty("access_token", out var access) && access.ValueKind == JsonValueKind.String && access.GetString() is { Length: > 0 } t)
                token = t;
        }
        if (token == null) throw new IdentityProviderException(IdentityErrorCodes.ProviderError, "GitHub did not issue an access token");

        // The token is used for these calls and dropped: never stored, never logged
        JsonElement user;
        using (var userResponse = await ApiGetAsync("/user", token, cancellationToken))
        {
            if (!userResponse.IsSuccessStatusCode) throw new IdentityProviderException(IdentityErrorCodes.ProviderError, $"GitHub answered {(int)userResponse.StatusCode} for the profile");
            if (await ReadJsonAsync(userResponse) is not { ValueKind: JsonValueKind.Object } parsed
                || !parsed.TryGetProperty("id", out var id) || id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
                throw new IdentityProviderException(IdentityErrorCodes.ProviderError, "GitHub returned no profile");
            user = parsed;
        }

        var wanted = Organizations.Select(o => o.ToLowerInvariant()).ToList();
        if (wanted.Count > 0)
        {
            var member = new HashSet<string>();
            for (var page = 1; page <= 5; page++)
            {
                using var orgs = await ApiGetAsync($"/user/orgs?per_page=100&page={page}", token, cancellationToken);
                if (!orgs.IsSuccessStatusCode) throw new IdentityProviderException(IdentityErrorCodes.ProviderError, $"GitHub answered {(int)orgs.StatusCode} for the organizations");
                var rows = await ReadJsonAsync(orgs);
                var count = 0;
                if (rows is { ValueKind: JsonValueKind.Array } array)
                {
                    foreach (var row in array.EnumerateArray())
                    {
                        count++;
                        if (row.ValueKind == JsonValueKind.Object && row.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String) member.Add(login.GetString()!.ToLowerInvariant());
                    }
                }
                if (count < 100) break;
            }
            if (!wanted.Any(member.Contains)) throw new IdentityProviderException(IdentityErrorCodes.NotAllowed, "the account is not a member of an allowed organization");
        }

        // The primary address, only when GitHub says it is verified (a failure here means no email, not a failed sign-in)
        string? email = null;
        using (var emails = await ApiGetAsync("/user/emails", token, cancellationToken))
        {
            if (emails.IsSuccessStatusCode && await ReadJsonAsync(emails) is { ValueKind: JsonValueKind.Array } rows)
            {
                foreach (var row in rows.EnumerateArray())
                {
                    if (row.ValueKind == JsonValueKind.Object && IsTrue(row, "primary") && IsTrue(row, "verified")
                        && row.TryGetProperty("email", out var address) && address.ValueKind == JsonValueKind.String)
                    {
                        email = address.GetString()!.ToLowerInvariant();
                        break;
                    }
                }
            }
        }

        static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String && p.GetString() is { Length: > 0 } s ? s : null;
        var subjectElement = user.GetProperty("id");
        return new IdentityProfile
        {
            Subject = subjectElement.ValueKind == JsonValueKind.String ? subjectElement.GetString()! : subjectElement.GetRawText(),
            Login = Str(user, "login"),
            Email = email,
            Name = Str(user, "name"),
            AvatarUrl = Str(user, "avatar_url") is { } avatar && avatar.StartsWith("https://", StringComparison.Ordinal) ? avatar : null,
        };
    }

    private static bool Truthy(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() is { Length: > 0 },
        JsonValueKind.True => true,
        JsonValueKind.Number => e.GetRawText() != "0",
        JsonValueKind.Object or JsonValueKind.Array => true,
        _ => false,
    };

    private static bool IsTrue(JsonElement row, string name) => row.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.True;
}
