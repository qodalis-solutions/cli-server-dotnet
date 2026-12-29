using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Extensions;
using Qodalis.Server.Plugins;

[assembly: QdPlugin(typeof(Qodalis.Server.Plugin.Messaging.Fcm.FcmPluginEntry), Id = "messaging-fcm", Order = 56)]

namespace Qodalis.Server.Plugin.Messaging.Fcm;

/// <summary>Registers the <c>fcm</c> provider type on the messaging plugin.</summary>
public sealed class FcmPluginEntry : IQdPluginEntry
{
    public void Register(QdPluginContext context) => context.Builder.AddMessagingFcm();
}

public static class QdBuilderFcmExtensions
{
    /// <summary>Adds the <c>fcm</c> provider type (push) to the messaging plugin.</summary>
    public static QdBuilder AddMessagingFcm(this QdBuilder builder)
    {
        builder.AddInstalledPlugin(typeof(FcmProvider).Assembly);
        return builder.AddMessagingProviderType<FcmProviderType>();
    }
}

public sealed record ServiceAccount(string ProjectId, string ClientEmail, string PrivateKey, string? TokenUri);

/// <summary>Sends push notifications through Firebase Cloud Messaging (HTTP v1) with a service account's OAuth token, cached until it expires.</summary>
public sealed class FcmProvider(string id, ServiceAccount account, ProviderDeps deps, string fcmBase = "https://fcm.googleapis.com") : IQdMessageProvider
{
    private const string Scope = "https://www.googleapis.com/auth/firebase.messaging";

    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private (string Value, DateTimeOffset ExpiresAt)? _token;

    public string Id => id;
    public string Type => "fcm";
    public IReadOnlyList<string> Channels { get; } = [MessageChannels.Push];
    public bool HasTest => true;

    /// <summary>Parses the service account: its JSON, or the path of the file.</summary>
    public static ServiceAccount ReadServiceAccount(string value)
    {
        var text = value.TrimStart().StartsWith('{') ? value : File.ReadAllText(value.Trim());
        var json = JsonNode.Parse(text) as JsonObject ?? throw new ArgumentException("the service account is not a JSON object");
        string? Get(string key) => json[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (Get("project_id") is not { Length: > 0 } project || Get("client_email") is not { Length: > 0 } email || Get("private_key") is not { Length: > 0 } key)
            throw new ArgumentException("the service account needs project_id, client_email and private_key");
        return new ServiceAccount(project, email, key, Get("token_uri"));
    }

    private static string B64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<string> AccessTokenAsync(bool force, CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            var now = deps.Time.GetUtcNow();
            if (!force && _token is { } cached && cached.ExpiresAt - TimeSpan.FromMinutes(1) > now) return cached.Value;
            var uri = account.TokenUri ?? "https://oauth2.googleapis.com/token";
            var iat = now.ToUnixTimeSeconds();
            var header = B64Url(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""));
            var claims = B64Url(Encoding.UTF8.GetBytes(new JsonObject { ["iss"] = account.ClientEmail, ["scope"] = Scope, ["aud"] = uri, ["iat"] = iat, ["exp"] = iat + 3600 }.ToJsonString()));
            using var rsa = RSA.Create();
            rsa.ImportFromPem(account.PrivateKey);
            var signature = B64Url(rsa.SignData(Encoding.UTF8.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            using var request = new HttpRequestMessage(HttpMethod.Post, uri)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = $"{header}.{claims}.{signature}" }),
            };
            HttpResponseMessage response;
            try
            {
                response = await deps.Http.SendAsync(request, ct);
            }
            catch (HttpRequestException ex)
            {
                throw new ProviderException($"Google sign-in is unreachable: {ex.Message}", false, "network");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new ProviderException("Google sign-in did not answer in time", false, "network");
            }
            using (response)
            {
                var status = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode) throw new ProviderException($"Google sign-in answered HTTP {status}", status is 400 or 401 ? false : status < 500 && status != 429, $"oauth_{status}");
                var body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject ?? [];
                var token = body["access_token"]?.GetValue<string>() ?? throw new ProviderException("Google sign-in returned no token", false, "oauth");
                _token = (token, now.AddSeconds(body["expires_in"]?.GetValue<int>() ?? 3600));
                return token;
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private static JsonObject Payload(OutboundMessage m, string token)
    {
        var message = new JsonObject { ["token"] = token };
        if (!string.IsNullOrEmpty(m.Subject) || !string.IsNullOrEmpty(m.Text))
        {
            var notification = new JsonObject();
            if (!string.IsNullOrEmpty(m.Subject)) notification["title"] = m.Subject;
            if (!string.IsNullOrEmpty(m.Text)) notification["body"] = m.Text;
            message["notification"] = notification;
        }
        if (m.Data is { Count: > 0 })
        {
            var data = new JsonObject();
            foreach (var (key, value) in m.Data) data[key] = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString() ?? "null";
            message["data"] = data;
        }
        if (m.Priority == MessagePriorities.High) message["android"] = new JsonObject { ["priority"] = "HIGH" };
        return new JsonObject { ["message"] = message };
    }

    /// <summary>One token; throws a <see cref="ProviderException"/>.</summary>
    private async Task<string> SendOneAsync(OutboundMessage m, string token, bool retried, CancellationToken ct)
    {
        var auth = await AccessTokenAsync(retried, ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{fcmBase}/v1/projects/{Uri.EscapeDataString(account.ProjectId)}/messages:send")
        {
            Content = new StringContent(Payload(m, token).ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth);
        HttpResponseMessage response;
        try
        {
            response = await deps.Http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new ProviderException($"FCM is unreachable: {ex.Message}", false, "network");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException("FCM did not answer in time", false, "network");
        }
        using (response)
        {
            JsonObject body = [];
            try
            {
                body = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject ?? [];
            }
            catch (JsonException)
            {
            }
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode && body["name"]?.GetValue<string>() is { } name) return name;
            var error = body["error"] as JsonObject;
            var state = error?["status"]?.GetValue<string>() ?? "";
            var details = error?["details"] as JsonArray;
            var code = details?.OfType<JsonObject>().Select(d => d["errorCode"]?.GetValue<string>()).FirstOrDefault(c => c != null) ?? state;
            var errorMessage = error?["message"]?.GetValue<string>();
            var message = $"FCM answered HTTP {status} {code}{(errorMessage != null ? $": {errorMessage}" : "")}";
            if (status == 401 && !retried) return await SendOneAsync(m, token, true, ct);
            if (code == "UNREGISTERED") throw new ProviderException(message, true, "UNREGISTERED", null, [token]);
            if (code == "INVALID_ARGUMENT" || status == 400)
            {
                // Only a complaint about the token marks it invalid; a bad payload is the message's fault
                var aboutToken = details?.OfType<JsonObject>().Any(d => (d["fieldViolations"] as JsonArray)?.OfType<JsonObject>().Any(v => (v["field"]?.GetValue<string>() ?? "").Contains("token", StringComparison.OrdinalIgnoreCase)) == true) == true
                    || System.Text.RegularExpressions.Regex.IsMatch(errorMessage ?? "", "registration token|not a valid FCM", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                throw new ProviderException(message, true, "INVALID_ARGUMENT", null, aboutToken ? [token] : null);
            }
            int? retryAfter = response.Headers.RetryAfter?.Delta is { } d && d > TimeSpan.Zero ? (int)d.TotalSeconds : null;
            // a 403 or 404 without UNREGISTERED (wrong project, sender mismatch) is the server's configuration: temporary, the token is not blamed
            if (status is 429 or 408 or 401 or 403 or 404 || status >= 500) throw new ProviderException(message, false, code.Length > 0 ? code : $"http_{status}", retryAfter);
            throw new ProviderException(message, true, code.Length > 0 ? code : $"http_{status}");
        }
    }

    public async Task<ProviderSendResult> SendAsync(OutboundMessage m, CancellationToken ct = default)
    {
        var names = new List<string>();
        var invalid = new List<string>();
        ProviderException? last = null;
        foreach (var token in m.To)
        {
            try
            {
                names.Add(await SendOneAsync(m, token, false, ct));
            }
            catch (ProviderException ex) when (ex.Permanent)
            {
                invalid.AddRange(ex.InvalidAddresses ?? []);
                last = ex;
            }
        }
        if (names.Count == 0 && last != null) throw new ProviderException(last.Message, true, last.Code, null, invalid);
        return new ProviderSendResult(names[0], MessageStatuses.Sent, invalid.Count > 0 ? invalid : null);
    }

    public async Task TestAsync(CancellationToken ct = default) => await AccessTokenAsync(true, ct);
}

public sealed class FcmProviderType : MessageProviderType
{
    public override string Type => "fcm";
    public override string Title => "Firebase Cloud Messaging (push)";
    public override IReadOnlyList<string> Channels { get; } = [MessageChannels.Push];

    public override IReadOnlyList<ProviderSettingDefinition> Settings { get; } =
    [
        new() { Key = "serviceAccount", Label = "Service account", Type = "text", Required = true, Secret = true, Description = "The JSON of the service account key, or the path of its file" },
    ];

    public override IQdMessageProvider Create(string id, JsonObject settings, ProviderDeps deps)
    {
        // Settings reach here from the API: the key is JSON text, never a path (a path would read a file of the server on a caller's word). Code reads a file with FcmProvider.ReadServiceAccount.
        var text = (settings["serviceAccount"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Trim();
        if (!text.StartsWith('{')) throw new ArgumentException("the service account must be the JSON of the key", "serviceAccount");
        try
        {
            return new FcmProvider(id, FcmProvider.ReadServiceAccount(text), deps);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or FormatException)
        {
            throw new ArgumentException("the service account is not valid", "serviceAccount");
        }
    }
}
