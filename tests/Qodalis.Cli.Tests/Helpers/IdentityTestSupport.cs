using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Qodalis.Cli.Extensions;
using Qodalis.Cli.Plugin.Identity;
using Qodalis.Cli.Plugin.Identity.GitHub;
using Qodalis.Cli.Plugin.Users;

namespace Qodalis.Cli.Tests.Helpers;

/// <summary>One request the fake GitHub received.</summary>
public sealed record FakeGitHubRequest(string Method, string Url, string Body, Dictionary<string, string> Headers);

/// <summary>A fake GitHub (authorize is a redirect the test follows by hand; token, user, emails and orgs are served here), behind an <see cref="HttpMessageHandler"/>.</summary>
public sealed class FakeGitHub : HttpMessageHandler
{
    public const string BaseUrl = "https://fake.github.test";
    public const string ApiUrl = "https://api.fake.github.test";
    public const string AccessToken = "gho_fake_access_token_9f3a1c";

    public long Id { get; set; } = 1001;
    public string Login { get; set; } = "octocat";
    public string? Name { get; set; } = "The Octocat";
    public string? Avatar { get; set; } = "https://avatars.example/octocat.png";
    public List<(string Email, bool Primary, bool Verified)> Emails { get; set; } = [("octocat@example.com", true, true)];
    public List<string> Orgs { get; set; } = [];
    public int TokenStatus { get; set; } = 200;
    public string? TokenBody { get; set; }
    public int UserStatus { get; set; } = 200;
    public int EmailsStatus { get; set; } = 200;
    public int OrgsStatus { get; set; } = 200;
    public Func<Task>? Delay { get; set; }
    public ConcurrentQueue<FakeGitHubRequest> Requests { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        Requests.Enqueue(new FakeGitHubRequest(request.Method.Method, request.RequestUri!.ToString(), body, headers));
        if (Delay != null) await Delay().WaitAsync(cancellationToken);
        var url = request.RequestUri!;
        if (url.Host == "fake.github.test" && url.AbsolutePath == "/login/oauth/access_token")
        {
            return Json(TokenStatus, TokenBody ?? JsonSerializer.Serialize(new { access_token = AccessToken, token_type = "bearer", scope = "read:user,user:email" }));
        }
        if (url.Host != "api.fake.github.test") return new HttpResponseMessage(HttpStatusCode.NotFound);
        if (headers.GetValueOrDefault("Authorization") != $"Bearer {AccessToken}") return Json(401, "{\"message\":\"Bad credentials\"}");
        switch (url.AbsolutePath)
        {
            case "/user":
                return Json(UserStatus, JsonSerializer.Serialize(new { id = Id, login = Login, name = Name, avatar_url = Avatar }));
            case "/user/emails":
                return Json(EmailsStatus, JsonSerializer.Serialize(Emails.Select(e => new { email = e.Email, primary = e.Primary, verified = e.Verified })));
            case "/user/orgs":
                var page = int.Parse(System.Web.HttpUtility.ParseQueryString(url.Query)["page"] ?? "1");
                return Json(OrgsStatus, JsonSerializer.Serialize(Orgs.Skip((page - 1) * 100).Take(100).Select(o => new { login = o })));
        }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(int status, string body) =>
        new((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}

/// <summary>A provider of another id, to prove a cookie of one provider is refused by another.</summary>
public sealed class OtherProvider : ICliIdentityProvider
{
    public string Id => "other";
    public string Title => "Other";
    public string? Icon => "gitlab";
    public Task<string> AuthorizeUrlAsync(IdentityAuthorizeContext context) => Task.FromResult($"https://other.test/auth?state={context.State}");
    public Task<IdentityProfile> ProfileAsync(IdentityProfileContext context, CancellationToken cancellationToken = default) =>
        Task.FromResult(new IdentityProfile { Subject = "other-1", Login = "other" });
    public bool Configured() => true;
}

/// <summary>The attempt a test started with <c>/start</c>.</summary>
public sealed record IdentityAttemptStarted(HttpResponseMessage Response, string Location, string? CookieValue, string? SetCookie, string State);

/// <summary>The identity plugin on the users test host, with a fake GitHub.</summary>
public sealed class IdentityHarness : IAsyncDisposable
{
    public const string Secret = "identity-test-secret";
    public const string Callback = "/api/v1/qcli/identity/github/callback";

    private IdentityHarness(UsersTestHost host, FakeGitHub github, CapturingLoggerProvider logs)
    {
        Host = host;
        GitHub = github;
        Logs = logs;
    }

    public UsersTestHost Host { get; }
    public FakeGitHub GitHub { get; }
    public CapturingLoggerProvider Logs { get; }
    public byte[] Key => IdentityCookie.DeriveKey(Secret);

    public static async Task<IdentityHarness> StartAsync(Action<IdentityOptions>? identity = null, Action<UsersModuleOptions>? users = null,
        Action<GitHubIdentityOptions>? github = null, FakeGitHub? fake = null, Action<CliBuilder>? cli = null, bool kestrel = false)
    {
        fake ??= new FakeGitHub();
        var logs = new CapturingLoggerProvider();
        var host = await UsersTestHost.StartAsync(users, configureServices: s => s.AddLogging(b => b.AddProvider(logs)), configureCli: c =>
        {
            c.AddIdentity(o =>
            {
                o.Secret = Secret;
                identity?.Invoke(o);
            }).AddGitHub(o =>
            {
                o.ClientId = "client-id-1";
                o.ClientSecret = "client-secret-1";
                o.BaseUrl = FakeGitHub.BaseUrl;
                o.ApiUrl = FakeGitHub.ApiUrl;
                o.HttpClient = new HttpClient(fake);
                github?.Invoke(o);
            });
            cli?.Invoke(c);
        }, kestrel: kestrel);
        return new IdentityHarness(host, fake, logs);
    }

    public ValueTask DisposeAsync() => Host.DisposeAsync();

    public IdentityService Service => Host.Service<IdentityService>();
    public ICliIdentityStore Store => Host.Service<ICliIdentityStore>();

    public Task<HttpResponseMessage> GetAsync(string path, string? cookie = null, string? bearer = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (cookie != null) request.Headers.Add("Cookie", $"qcli_identity={cookie}");
        if (bearer != null) request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", bearer);
        return Host.Client.SendAsync(request);
    }

    public static string? CookieValue(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) && values.FirstOrDefault(v => v.StartsWith("qcli_identity=", StringComparison.Ordinal)) is { } c
            ? c["qcli_identity=".Length..].Split(';')[0]
            : null;

    public static string? SetCookie(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Set-Cookie", out var values) ? values.FirstOrDefault(v => v.StartsWith("qcli_identity=", StringComparison.Ordinal)) : null;

    public static string QueryValue(string url, string key) =>
        System.Web.HttpUtility.ParseQueryString(new Uri(new Uri("http://x"), url).Query)[key] ?? "";

    /// <summary><c>GET /github/start</c>: the redirect, the cookie and the state in the authorize URL.</summary>
    public async Task<IdentityAttemptStarted> StartAsync(string query = "", string provider = "github")
    {
        var res = await GetAsync($"/api/v1/qcli/identity/{provider}/start{(query.Length > 0 ? "?" + query : "")}");
        var location = res.Headers.Location?.OriginalString ?? "";
        return new IdentityAttemptStarted(res, location, CookieValue(res), SetCookie(res), location.Length > 0 ? QueryValue(location, "state") : "");
    }

    /// <summary><c>GET /github/callback</c> with the cookie of <paramref name="attempt"/> and the state it carries.</summary>
    public Task<HttpResponseMessage> CallbackAsync(IdentityAttemptStarted attempt, string code = "code-1", string? state = null, string extra = "") =>
        GetAsync($"{Callback}?code={code}&state={state ?? attempt.State}{extra}", attempt.CookieValue);

    /// <summary>A whole sign-in: start, callback.</summary>
    public async Task<HttpResponseMessage> SignInAsync(string startQuery = "")
    {
        var attempt = await StartAsync(startQuery);
        Assert.Equal(302, (int)attempt.Response.StatusCode);
        return await CallbackAsync(attempt);
    }

    public static string Location(HttpResponseMessage response) => response.Headers.Location?.OriginalString ?? "";

    /// <summary>The session token of a successful sign-in redirect (<c>#token=</c>).</summary>
    public static string TokenOf(HttpResponseMessage response)
    {
        var location = Location(response);
        var i = location.IndexOf("#token=", StringComparison.Ordinal);
        Assert.True(i >= 0, $"no token in {location}");
        return location[(i + "#token=".Length)..];
    }

    public static string ErrorOf(HttpResponseMessage response) => QueryValue(Location(response), "identityError");
}
