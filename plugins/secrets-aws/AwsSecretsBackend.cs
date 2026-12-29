using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Plugin.Secrets.Aws;

/// <summary>What a SigV4 signature is made of. <see cref="AmzDate"/> is <c>YYYYMMDDTHHMMSSZ</c>.</summary>
public sealed record SigV4Input(string Method, Uri Url, IReadOnlyDictionary<string, string> Headers, string Body, string Region, string Service, string AccessKey, string SecretKey, string? SessionToken, string AmzDate);

public sealed record SigV4Output(string SignedHeaders, string PayloadHash, string CanonicalRequest, string Signature, string Authorization);

/// <summary>AWS Signature Version 4, by hand (<c>System.Security.Cryptography</c>; no SDK).</summary>
public static class SigV4
{
    private static string Sha256(string data) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(data)));
    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    /// <summary>RFC 3986 percent-encoding, uppercase hex.</summary>
    private static string Rfc3986(string v)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(v))
        {
            var c = (char)b;
            if (b < 128 && (char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~')) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>The query as a URLSearchParams reads it: <c>+</c> is a space, everything else percent-decoded.</summary>
    private static IEnumerable<(string Key, string Value)> QueryOf(Uri url)
    {
        var q = url.Query.TrimStart('?');
        if (q == "") yield break;
        foreach (var pair in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var i = pair.IndexOf('=');
            var k = i < 0 ? pair : pair[..i];
            var v = i < 0 ? "" : pair[(i + 1)..];
            yield return (Uri.UnescapeDataString(k.Replace('+', ' ')), Uri.UnescapeDataString(v.Replace('+', ' ')));
        }
    }

    /// <summary>The AWS Signature Version 4 of a request: the headers it signs are <c>host</c>, <c>x-amz-date</c>, the session token when given and those in <c>Headers</c>.</summary>
    public static SigV4Output Sign(SigV4Input input)
    {
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in input.Headers) headers[k.ToLowerInvariant()] = Regex.Replace(v.Trim(), @"\s+", " ");
        headers["host"] = input.Url.Authority;
        headers["x-amz-date"] = input.AmzDate;
        if (!string.IsNullOrEmpty(input.SessionToken)) headers["x-amz-security-token"] = input.SessionToken;
        var names = headers.Keys.OrderBy(n => n, StringComparer.Ordinal).ToList();
        var signedHeaders = string.Join(';', names);
        var payloadHash = Sha256(input.Body);
        var query = string.Join('&', QueryOf(input.Url).Select(p => (Key: Rfc3986(p.Key), Value: Rfc3986(p.Value)))
            .OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
        var path = input.Url.AbsolutePath is { Length: > 0 } ap ? ap : "/";
        var canonicalRequest = string.Join('\n', input.Method, path, query, string.Concat(names.Select(n => $"{n}:{headers[n]}\n")), signedHeaders, payloadHash);
        var date = input.AmzDate[..8];
        var scope = $"{date}/{input.Region}/{input.Service}/aws4_request";
        var stringToSign = string.Join('\n', "AWS4-HMAC-SHA256", input.AmzDate, scope, Sha256(canonicalRequest));
        var key = Hmac(Encoding.UTF8.GetBytes("AWS4" + input.SecretKey), date);
        foreach (var part in new[] { input.Region, input.Service, "aws4_request" }) key = Hmac(key, part);
        var signature = Convert.ToHexStringLower(Hmac(key, stringToSign));
        return new SigV4Output(signedHeaders, payloadHash, canonicalRequest, signature, $"AWS4-HMAC-SHA256 Credential={input.AccessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
    }
}

/// <summary>
/// AWS Secrets Manager as an external backend of the secrets vault (spec 1b.8). Plain HTTPS calls with <see cref="HttpClient"/>, signed with AWS
/// Signature Version 4 (no SDK). The credentials are an access key id and secret (managed secrets of the mount) or, when the mount says so
/// (<c>useServerCredentials</c>), the standard environment variables. Throttling is retried a few times; messages never hold a key.
/// </summary>
public sealed class AwsSecretsBackend : ICliSecretBackend
{
    public const string BackendId = "aws-secrets-manager";

    private readonly Func<long> _now;
    private readonly Func<int, Task> _sleep;
    private readonly IReadOnlyDictionary<string, string?>? _env;

    /// <param name="now">The clock, ms since the epoch (a test's own).</param>
    /// <param name="sleep">Waits between the attempts of a throttled call (a test's own).</param>
    /// <param name="env">The environment the standard variables are read from (default: the process environment).</param>
    public AwsSecretsBackend(Func<long>? now = null, Func<int, Task>? sleep = null, IReadOnlyDictionary<string, string?>? env = null)
    {
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _sleep = sleep ?? (ms => Task.Delay(ms));
        _env = env;
    }

    public string Id => BackendId;
    public string Title => "AWS Secrets Manager";
    public string? Description => "The secrets of an AWS account and region, signed with an access key or the environment";
    public IReadOnlyList<CliConfigSettingDefinition> Settings { get; } = SettingDefinitions();
    public CliSecretBackendCapabilities Capabilities => new(true, true, true);

    public static List<CliConfigSettingDefinition> SettingDefinitions()
    {
        // The keys are for a mount that signs with its own: with the server's credentials on they are not asked (a switch never set counts as off)
        static CliConfigVisibleWhen NotServerCredentials() => new()
        {
            Key = "useServerCredentials",
            AnyOf = [new() { Key = "useServerCredentials", EqualsValue = JsonValue.Create(false) }, new() { Key = "useServerCredentials", EqualsNull = true }],
        };
        return
        [
            new() { Key = "region", Label = "Region", Description = "The AWS region of the secrets (eu-north-1)", Type = "string", Default = "", Validation = new() { Required = true, Max = 40 }, Placeholder = "eu-north-1", Endpoint = true },
            new() { Key = "accessKeyId", Label = "Access key id", Description = "The access key of an IAM user or role. Leave it empty only with \"Use the server's AWS credentials\"", Type = "string", Default = "", Validation = new() { Max = 128 }, Placeholder = "AKIA…", VisibleWhen = NotServerCredentials() },
            new() { Key = "useServerCredentials", Label = "Use the server's AWS credentials", Description = "Sign with the credentials the server itself runs with (the environment variables AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY), so this mount can reach everything the server's account can. Off: the keys above are required", Type = "boolean", Default = false },
            new() { Key = "secretAccessKey", Label = "Secret access key", Description = "Its secret. Kept as a managed secret, never returned", Type = "secret", Default = null, VisibleWhen = NotServerCredentials() },
            new() { Key = "sessionToken", Label = "Session token", Description = "The token of temporary credentials (STS). Kept as a managed secret, never returned", Type = "secret", Default = null, Advanced = true, Group = "advanced" },
            new() { Key = "namePrefix", Label = "Name prefix", Description = "Only the secrets whose name starts with this appear, and the prefix is dropped from the names (prod/)", Type = "string", Default = "", Validation = new() { Max = 200 }, Placeholder = "prod/", Group = "advanced" },
            new() { Key = "endpoint", Label = "Endpoint", Description = "A different endpoint (a VPC endpoint, LocalStack); empty for https://secretsmanager.<region>.amazonaws.com", Type = "string", Default = "", Validation = new() { Max = 500 }, Advanced = true, Group = "advanced", Endpoint = true, Placeholder = "https://secretsmanager.eu-north-1.amazonaws.com" },
        ];
    }

    public ICliSecretBackendClient Connect(IReadOnlyDictionary<string, JsonNode?> settings, CliSecretBackendContext context) =>
        new AwsClient(AwsConfig.Of(settings, _env), context, _now, _sleep);
}

internal sealed class AwsConfig
{
    public required string Region { get; init; }
    public required Uri Endpoint { get; init; }
    public required string AccessKey { get; init; }
    public required string SecretKey { get; init; }
    public string SessionToken { get; init; } = "";
    public string Prefix { get; init; } = "";

    private static string EnvVar(IReadOnlyDictionary<string, string?>? env, string name) =>
        (env != null ? (env.TryGetValue(name, out var v) ? v : null) : Environment.GetEnvironmentVariable(name))?.Trim() ?? "";

    public static AwsConfig Of(IReadOnlyDictionary<string, JsonNode?> settings, IReadOnlyDictionary<string, string?>? env)
    {
        string Text(string key) => settings.TryGetValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        var region = Text("region");
        if (region == "") throw new InvalidOperationException("region is required");
        if (!Regex.IsMatch(region, @"^[a-z]{2}(-[a-z]+)+-\d$")) throw new InvalidOperationException("region is not an AWS region (eu-north-1)");
        // The server's own credentials are used only when the form says so: empty keys never fall back to them silently
        var useServer = settings.TryGetValue("useServerCredentials", out var u) && u is JsonValue uv && uv.TryGetValue<bool>(out var ub) && ub && Text("accessKeyId") == "";
        var accessKey = Text("accessKeyId") != "" ? Text("accessKeyId") : useServer ? EnvVar(env, "AWS_ACCESS_KEY_ID") : "";
        var secretKey = Text("accessKeyId") != "" ? Text("secretAccessKey") : useServer ? EnvVar(env, "AWS_SECRET_ACCESS_KEY") : "";
        // A mount stored before "Use the server's credentials" existed has no keys: it says so, it never signs with the server's own
        if (accessKey == "") throw new InvalidOperationException(useServer ? "the server has no AWS_ACCESS_KEY_ID" : "no credentials: enter keys or turn on 'Use the server's credentials'");
        if (secretKey == "") throw new InvalidOperationException(useServer ? "the server has no AWS_SECRET_ACCESS_KEY" : "secretAccessKey is required");
        var rawEndpoint = Text("endpoint") is { Length: > 0 } e ? e : $"https://secretsmanager.{region}.amazonaws.com";
        if (!Uri.TryCreate(rawEndpoint, UriKind.Absolute, out var endpoint)) throw new InvalidOperationException("endpoint is not a valid URL");
        if (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp) throw new InvalidOperationException("endpoint must be an http:// or https:// URL");
        endpoint = new UriBuilder(endpoint) { UserName = "", Password = "" }.Uri;
        return new AwsConfig
        {
            Region = region,
            Endpoint = endpoint,
            AccessKey = accessKey,
            SecretKey = secretKey,
            SessionToken = Text("sessionToken") is { Length: > 0 } st ? st : useServer ? EnvVar(env, "AWS_SESSION_TOKEN") : "",
            Prefix = Text("namePrefix"),
        };
    }
}

internal sealed class AwsClient : ICliSecretBackendClient
{
    private const int MaxSecrets = 5000;
    private const int ReadParallel = 8;
    private const long MaxBody = 4 * 1024 * 1024;
    private const int MaxAttempts = 4;

    private readonly AwsConfig _config;
    private readonly CliSecretBackendContext _context;
    private readonly Func<long> _now;
    private readonly Func<int, Task> _sleep;
    private readonly HttpClient _http;

    public AwsClient(AwsConfig config, CliSecretBackendContext context, Func<long> now, Func<int, Task> sleep)
    {
        _config = config;
        _context = context;
        _now = now;
        _sleep = sleep;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = context.Timeout }, true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose() => _http.Dispose();

    private sealed class AwsException(string message, string type) : InvalidOperationException(message)
    {
        public string AwsType { get; } = type;
    }

    private string Scrub(string message)
    {
        var o = message;
        foreach (var s in new[] { _config.AccessKey, _config.SecretKey, _config.SessionToken }) if (s != "") o = o.Replace(s, "••••");
        o = Regex.Replace(o, @"\b(?:AKIA|ASIA)[A-Z0-9]{12,}\b", "••••");
        o = Regex.Replace(o, @"\s+", " ");
        return o.Length > 300 ? o[..300] : o;
    }

    private static string AmzDateOf(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'");

    /// <summary>One API call (<paramref name="target"/>: <c>ListSecrets</c>); throttling is retried; anything else that is not 200 throws a short message.</summary>
    private async Task<JsonObject> CallAsync(string target, JsonObject body, CancellationToken ct)
    {
        var payload = body.ToJsonString();
        for (var attempt = 1; ; attempt++)
        {
            var url = _config.Endpoint;
            var headers = new Dictionary<string, string> { ["Content-Type"] = "application/x-amz-json-1.1", ["X-Amz-Target"] = $"secretsmanager.{target}" };
            // One reading of the clock: the time that is signed is the time that is sent
            var amzDate = AmzDateOf(_now());
            var signed = SigV4.Sign(new SigV4Input("POST", url, headers, payload, _config.Region, "secretsmanager", _config.AccessKey, _config.SecretKey, _config.SessionToken != "" ? _config.SessionToken : null, amzDate));
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            request.Headers.TryAddWithoutValidation("X-Amz-Target", headers["X-Amz-Target"]);
            request.Headers.TryAddWithoutValidation("X-Amz-Date", amzDate);
            request.Headers.TryAddWithoutValidation("Authorization", signed.Authorization);
            if (_config.SessionToken != "") request.Headers.TryAddWithoutValidation("X-Amz-Security-Token", _config.SessionToken);
            request.Content = new StringContent(payload, Encoding.UTF8);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/x-amz-json-1.1");
            int status;
            string raw;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_context.Timeout);
            try
            {
                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                status = (int)response.StatusCode;
                var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                using var buffer = new MemoryStream();
                var chunk = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
                {
                    buffer.Write(chunk, 0, read);
                    if (buffer.Length > MaxBody) throw new InvalidOperationException("AWS answered with more than 4 MB");
                }
                raw = Encoding.UTF8.GetString(buffer.ToArray());
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException($"AWS Secrets Manager timed out after {(int)Math.Round(_context.Timeout.TotalSeconds)} s");
            }
            catch (HttpRequestException e)
            {
                throw new InvalidOperationException($"AWS Secrets Manager at {url.GetLeftPart(UriPartial.Authority)} cannot be reached ({(e.InnerException as System.Net.Sockets.SocketException)?.SocketErrorCode.ToString() ?? "connection error"})");
            }
            var json = new JsonObject();
            if (raw.Trim() != "")
            {
                try { json = JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
                catch (JsonException) { throw new InvalidOperationException($"AWS Secrets Manager answered something that is not JSON (HTTP {status})"); }
            }
            if (status is >= 200 and < 300) return json;
            var rawType = (json["__type"] ?? json["code"])?.ToString() ?? "";
            var type = rawType.Contains('#') ? rawType[(rawType.LastIndexOf('#') + 1)..] : rawType;
            var message = Scrub((json["Message"] ?? json["message"])?.ToString() ?? "");
            if ((type is "ThrottlingException" or "TooManyRequestsException" || status is 429 or 503) && attempt < MaxAttempts)
            {
                await _sleep(Math.Min(2000, 100 * (1 << attempt))).ConfigureAwait(false);
                continue;
            }
            throw new AwsException($"AWS Secrets Manager refused the call ({(type != "" ? type : $"HTTP {status}")}){(message != "" ? ": " + message : "")}", type);
        }
    }

    private string Full(string name) => _config.Prefix + name;

    private string? Rel(string vaultName) => vaultName.StartsWith(_config.Prefix, StringComparison.Ordinal) ? vaultName[_config.Prefix.Length..] : null;

    public async Task<CliSecretBackendHealth> HealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await CallAsync("ListSecrets", new JsonObject { ["MaxResults"] = 1 }, cancellationToken).ConfigureAwait(false);
            return new CliSecretBackendHealth(true);
        }
        catch (InvalidOperationException e)
        {
            return new CliSecretBackendHealth(false, Scrub(e.Message));
        }
    }

    public async Task<IReadOnlyList<CliSecretBackendItem>> ListAsync(string prefix, CancellationToken cancellationToken = default)
    {
        var wanted = Full(prefix);
        var names = new List<string>();
        string? token = null;
        do
        {
            var request = new JsonObject { ["MaxResults"] = 100 };
            if (token != null) request["NextToken"] = token;
            if (wanted != "") request["Filters"] = new JsonArray(new JsonObject { ["Key"] = "name", ["Values"] = new JsonArray(wanted) });
            var page = await CallAsync("ListSecrets", request, cancellationToken).ConfigureAwait(false);
            foreach (var s in page["SecretList"] as JsonArray ?? [])
            {
                if (s is not JsonObject so || so["Name"] is not JsonValue nv || !nv.TryGetValue<string>(out var name) || (so["DeletedDate"] != null)) continue;
                var rel = Rel(name);
                if (rel == null || rel == "" || !(rel == prefix || rel.StartsWith(prefix != "" ? prefix + "/" : "", StringComparison.Ordinal) || prefix == "")) continue;
                names.Add(rel);
            }
            if (names.Count > MaxSecrets) throw new InvalidOperationException($"more than {MaxSecrets} secrets: narrow the mount with a name prefix");
            token = page["NextToken"] is JsonValue t && t.TryGetValue<string>(out var ts) ? ts : null;
        } while (token != null);
        var items = new CliSecretBackendItem?[names.Count];
        var next = -1;
        async Task Worker()
        {
            int at;
            while ((at = Interlocked.Increment(ref next)) < names.Count) items[at] = await GetAsync(names[at], cancellationToken).ConfigureAwait(false);
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(ReadParallel, names.Count)).Select(_ => Worker())).ConfigureAwait(false);
        return items.Where(i => i != null).Select(i => i!).ToList();
    }

    public Task<CliSecretBackendItem?> GetAsync(string name, CancellationToken cancellationToken = default) => ReadAsync(name, null, cancellationToken);

    private async Task<CliSecretBackendItem?> ReadAsync(string name, string? versionId, CancellationToken ct)
    {
        try
        {
            var request = new JsonObject { ["SecretId"] = Full(name) };
            if (versionId != null) request["VersionId"] = versionId;
            return Item(name, await CallAsync("GetSecretValue", request, ct).ConfigureAwait(false));
        }
        catch (AwsException e) when (e.AwsType == "ResourceNotFoundException") { return null; }
        // A secret scheduled for deletion cannot be read: it is gone as far as the vault goes
        catch (AwsException e) when (e.AwsType == "InvalidRequestException" && Regex.IsMatch(e.Message, "marked for deletion|scheduled for deletion", RegexOptions.IgnoreCase)) { return null; }
    }

    private static string Iso(double seconds) => DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static string AsText(JsonNode? v) => v switch
    {
        null => "",
        JsonValue jv when jv.TryGetValue<string>(out var s) => s,
        _ => v.ToJsonString(),
    };

    private static CliSecretBackendItem Item(string name, JsonObject r)
    {
        var item = new CliSecretBackendItem { Name = name };
        if (r["CreatedDate"] is JsonValue c && c.TryGetValue<double>(out var created)) item.CreatedAt = Iso(created);
        if (r["SecretString"] is JsonValue ss && ss.TryGetValue<string>(out var s))
        {
            try
            {
                if (JsonNode.Parse(s) is JsonObject parsed && parsed.Count > 0)
                {
                    item.Type = "keyvalue";
                    item.Fields = new JsonObject();
                    foreach (var (k, v) in parsed) item.Fields[k] = AsText(v);
                    return item;
                }
            }
            catch (JsonException)
            {
                // plain text
            }
            item.Type = "text";
            item.Value = s;
            return item;
        }
        if (r["SecretBinary"] is JsonValue sb && sb.TryGetValue<string>(out var binary))
        {
            item.Type = "file";
            item.Fields = new JsonObject { ["content"] = binary, ["fileName"] = name.Split('/').Last() is { Length: > 0 } f ? f : "secret", ["contentType"] = "application/octet-stream" };
            return item;
        }
        item.Type = "text";
        item.Value = "";
        return item;
    }

    public async Task PutAsync(string name, CliSecretBackendItem item, CancellationToken cancellationToken = default)
    {
        if (_context.ReadOnly) throw new NotSupportedException("this mount is read-only");
        var binary = item.Type == "file" && item.Fields?["content"] is JsonValue cv && cv.TryGetValue<string>(out _);
        var content = new JsonObject();
        if (binary) content["SecretBinary"] = item.Fields!["content"]!.GetValue<string>();
        else content["SecretString"] = item.Type == "text" || item.Fields == null ? item.Value ?? "" : item.Fields.ToJsonString(PlainJson);
        try
        {
            await CallAsync("PutSecretValue", With(new JsonObject { ["SecretId"] = Full(name) }, content), cancellationToken).ConfigureAwait(false);
        }
        catch (AwsException e) when (e.AwsType == "ResourceNotFoundException")
        {
            await CallAsync("CreateSecret", With(new JsonObject { ["Name"] = Full(name) }, content), cancellationToken).ConfigureAwait(false);
        }
    }

    private static readonly JsonSerializerOptions PlainJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonObject With(JsonObject head, JsonObject content)
    {
        foreach (var (k, v) in content) head[k] = v?.DeepClone();
        return head;
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        if (_context.ReadOnly) throw new NotSupportedException("this mount is read-only");
        if (await ReadAsync(name, null, cancellationToken).ConfigureAwait(false) == null) return false;
        // With the default recovery window of Secrets Manager: it can be restored there for 30 days
        await CallAsync("DeleteSecret", new JsonObject { ["SecretId"] = Full(name) }, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<CliSecretBackendVersion>> VersionsAsync(string name, CancellationToken cancellationToken = default)
    {
        var all = await VersionIdsAsync(name, cancellationToken).ConfigureAwait(false);
        return all.Select((v, i) => new CliSecretBackendVersion(i + 1, v.CreatedAt, null, v.Stages.Contains("AWSCURRENT") ? true : null)).ToList();
    }

    public async Task<CliSecretBackendItem?> GetVersionAsync(string name, long version, CancellationToken cancellationToken = default)
    {
        var all = await VersionIdsAsync(name, cancellationToken).ConfigureAwait(false);
        return version >= 1 && version <= all.Count ? await ReadAsync(name, all[(int)version - 1].Id, cancellationToken).ConfigureAwait(false) : null;
    }

    private sealed record VersionRef(string Id, string? CreatedAt, double Created, List<string> Stages);

    private async Task<List<VersionRef>> VersionIdsAsync(string name, CancellationToken ct)
    {
        try
        {
            var r = await CallAsync("ListSecretVersionIds", new JsonObject { ["SecretId"] = Full(name), ["IncludeDeprecated"] = true }, ct).ConfigureAwait(false);
            var list = new List<VersionRef>();
            foreach (var v in r["Versions"] as JsonArray ?? [])
            {
                if (v is not JsonObject vo || vo["VersionId"] is not JsonValue idv || !idv.TryGetValue<string>(out var id)) continue;
                var created = vo["CreatedDate"] is JsonValue cd && cd.TryGetValue<double>(out var c) ? c : 0;
                var stages = vo["VersionStages"] is JsonArray sa ? sa.Select(x => x?.ToString() ?? "").ToList() : [];
                list.Add(new VersionRef(id, vo["CreatedDate"] is JsonValue ? Iso(created) : null, created, stages));
            }
            return list.OrderBy(v => v.Created).ToList();
        }
        catch (AwsException e) when (e.AwsType == "ResourceNotFoundException") { return []; }
    }
}
