using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Plugin.Secrets.HashiCorp;

/// <summary>
/// HashiCorp Vault as an external backend of the secrets vault (spec 1b.8): a KV engine (version 2, or 1) attached to a folder by a mount.
/// Plain <see cref="HttpClient"/> calls (no SDK, no dependency). Auth by token or AppRole (the token of a login is replaced at 70% of its lease
/// and after a 403). Every error message is short and holds neither a token, a role secret nor a response body that echoes one.
/// </summary>
public sealed class HashicorpVaultBackend : ICliSecretBackend
{
    public const string BackendId = "hashicorp-vault";

    private readonly Func<long> _now;

    /// <param name="now">The clock, ms since the epoch (a test's own).</param>
    public HashicorpVaultBackend(Func<long>? now = null) => _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public string Id => BackendId;
    public string Title => "HashiCorp Vault";
    public string? Description => "A KV secrets engine (version 2 or 1) of a HashiCorp Vault server, signed in with a token or an AppRole";
    public IReadOnlyList<CliConfigSettingDefinition> Settings { get; } = SettingDefinitions();
    public CliSecretBackendCapabilities Capabilities => new(true, true, true);

    /// <summary>The form of a mount of this backend (key, type, default and meaning; the hints draw it).</summary>
    public static List<CliConfigSettingDefinition> SettingDefinitions()
    {
        static CliConfigVisibleWhen When(string key, string value) => new() { Key = key, EqualsValue = JsonValue.Create(value) };
        return
        [
            new() { Key = "address", Label = "Address", Description = "The Vault server: scheme, host and port (https://vault.example.com:8200)", Type = "string", Default = "", Validation = new() { Required = true, Max = 500 }, Placeholder = "https://vault.example.com:8200", Endpoint = true },
            new() { Key = "namespace", Label = "Namespace", Description = "A Vault Enterprise namespace (X-Vault-Namespace); empty for none", Type = "string", Default = "", Validation = new() { Max = 200 }, Placeholder = "admin/team1", Advanced = true, Group = "advanced" },
            new() { Key = "mountPath", Label = "KV mount path", Description = "Where the KV secrets engine is mounted in Vault (`secret` by default)", Type = "string", Default = "secret", Validation = new() { Required = true, Max = 200 }, Placeholder = "secret" },
            new() { Key = "kvVersion", Label = "KV version", Description = "The version of the KV engine: 2 (versioned) or 1", Type = "enum", Default = "2", Validation = new() { Options = ["2", "1"] } },
            new() { Key = "pathPrefix", Label = "Folder in the engine", Description = "Only this folder of the engine appears under the mount; empty for all of it", Type = "string", Default = "", Validation = new() { Max = 500 }, Placeholder = "apps/prod", Group = "advanced" },
            new() { Key = "auth", Label = "Authentication", Description = "How the server signs in to Vault: a token, or an AppRole (a role id and a secret id)", Type = "enum", Default = "token", Validation = new() { Options = ["token", "approle"] } },
            new() { Key = "token", Label = "Token", Description = "A Vault token that can read (and write, for a writable mount) the engine. Kept as a managed secret, never returned", Type = "secret", Default = null, VisibleWhen = When("auth", "token") },
            new() { Key = "roleId", Label = "Role id", Description = "The role id of the AppRole", Type = "string", Default = "", Validation = new() { Max = 200 }, VisibleWhen = When("auth", "approle") },
            new() { Key = "secretId", Label = "Secret id", Description = "The secret id of the AppRole. Kept as a managed secret, never returned", Type = "secret", Default = null, VisibleWhen = When("auth", "approle") },
            new() { Key = "approleMount", Label = "AppRole mount", Description = "Where the AppRole auth method is mounted (`approle` by default)", Type = "string", Default = "approle", Validation = new() { Max = 200 }, VisibleWhen = When("auth", "approle"), Advanced = true, Group = "advanced" },
            new() { Key = "caCert", Label = "CA certificate", Description = "PEM of the certificate authority that signed the Vault certificate, for a private CA", Type = "string", Default = "", Validation = new() { Max = 20000 }, Editor = "textarea", Advanced = true, Group = "advanced", Endpoint = true, Placeholder = "-----BEGIN CERTIFICATE-----" },
            new() { Key = "skipTlsVerify", Label = "Skip TLS verification", Description = "Trust any certificate. For a test Vault only: it removes the protection of the connection", Type = "boolean", Default = false, Advanced = true, Group = "advanced", Endpoint = true },
        ];
    }

    public ICliSecretBackendClient Connect(IReadOnlyDictionary<string, JsonNode?> settings, CliSecretBackendContext context) =>
        new VaultClient(VaultConfig.Of(settings), context, _now);
}

internal sealed class VaultConfig
{
    public required Uri Base { get; init; }
    public string Namespace { get; init; } = "";
    public string Mount { get; init; } = "secret";
    public int Kv { get; init; } = 2;
    public string Prefix { get; init; } = "";
    public string Auth { get; init; } = "token";
    public string Token { get; init; } = "";
    public string RoleId { get; init; } = "";
    public string SecretId { get; init; } = "";
    public string ApproleMount { get; init; } = "approle";
    public string? Ca { get; init; }
    public bool Insecure { get; init; }

    internal static string Trim(string v) => v.Trim('/');

    /// <summary>The settings of a mount as a validated config; throws a message about the setting (never its value).</summary>
    public static VaultConfig Of(IReadOnlyDictionary<string, JsonNode?> settings)
    {
        string Text(string key) => settings.TryGetValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        var address = Text("address");
        if (address == "") throw new InvalidOperationException("address is required");
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)) throw new InvalidOperationException("address is not a valid URL");
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("address must be an http:// or https:// URL");
        var baseUri = new UriBuilder(uri) { UserName = "", Password = "", Query = "", Fragment = "" }.Uri;
        var kvRaw = settings.TryGetValue("kvVersion", out var k) && k != null ? (k is JsonValue kv && kv.TryGetValue<string>(out var ks) ? ks : k.ToJsonString()).Trim() : "2";
        if (kvRaw != "1" && kvRaw != "2") throw new InvalidOperationException("kvVersion is 1 or 2");
        var mount = Trim(Text("mountPath") is { Length: > 0 } m ? m : "secret");
        if (mount == "") throw new InvalidOperationException("mountPath is required");
        var auth = Text("auth") is { Length: > 0 } a ? a : "token";
        if (auth != "token" && auth != "approle") throw new InvalidOperationException("auth is token or approle");
        var token = Text("token");
        var roleId = Text("roleId");
        var secretId = Text("secretId");
        if (auth == "token" && token == "") throw new InvalidOperationException("token is required with the authentication token");
        if (auth == "approle" && roleId == "") throw new InvalidOperationException("roleId is required with the authentication approle");
        if (auth == "approle" && secretId == "") throw new InvalidOperationException("secretId is required with the authentication approle");
        return new VaultConfig
        {
            Base = baseUri,
            Namespace = Trim(Text("namespace")),
            Mount = mount,
            Kv = kvRaw == "1" ? 1 : 2,
            Prefix = Trim(Text("pathPrefix")),
            Auth = auth,
            Token = token,
            RoleId = roleId,
            SecretId = secretId,
            ApproleMount = Trim(Text("approleMount") is { Length: > 0 } am ? am : "approle"),
            Ca = Text("caCert") is { Length: > 0 } ca ? ca : null,
            Insecure = settings.TryGetValue("skipTlsVerify", out var s) && s is JsonValue sv && sv.TryGetValue<bool>(out var b) && b,
        };
    }
}

internal sealed class VaultClient : ICliSecretBackendClient
{
    private const int MaxDepth = 12;
    private const int MaxSecrets = 5000;
    private const int ReadParallel = 8;
    private const long MaxBody = 4 * 1024 * 1024;

    private readonly VaultConfig _config;
    private readonly CliSecretBackendContext _context;
    private readonly Func<long> _now;
    private readonly List<string> _hide;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private string? _token;
    private long _tokenAt;
    private long _lease;

    public VaultClient(VaultConfig config, CliSecretBackendContext context, Func<long> now)
    {
        _config = config;
        _context = context;
        _now = now;
        _hide = new[] { config.Token, config.SecretId }.Where(v => v.Length > 0).ToList();
        if (config.Auth == "token") _token = config.Token;
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = context.Timeout };
        if (config.Base.Scheme == Uri.UriSchemeHttps)
        {
            handler.SslOptions.RemoteCertificateValidationCallback = Validator(config.Ca, config.Insecure);
        }
        _http = new HttpClient(handler, true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    internal static RemoteCertificateValidationCallback? Validator(string? caPem, bool insecure)
    {
        if (insecure) return (_, _, _, _) => true;
        if (caPem == null) return null;
        var ca = X509Certificate2.CreateFromPem(caPem);
        return (_, cert, _, errors) =>
        {
            // The given CA replaces the roots of the machine (as Node's `ca`): a certificate the system trusts is not enough, and the host name must match
            if (cert == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            return chain.Build(new X509Certificate2(cert));
        };
    }

    public void Dispose()
    {
        _http.Dispose();
        _loginLock.Dispose();
    }

    private string Origin => _config.Base.GetLeftPart(UriPartial.Authority);

    /// <summary>A message without anything that could be a credential.</summary>
    private string Scrub(string message)
    {
        var o = message;
        foreach (var secret in _hide) o = o.Replace(secret, "••••");
        o = Regex.Replace(o, @"\b(?:hv[sbr]\.|s\.)[A-Za-z0-9_-]{8,}", "••••");
        o = Regex.Replace(o, @"\s+", " ");
        return o.Length > 300 ? o[..300] : o;
    }

    private static string Encode(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    private sealed record Reply(int Status, JsonObject Json);

    private async Task<(int Status, string Text)> SendAsync(HttpMethod method, string path, Dictionary<string, string> headers, string? body, CancellationToken ct)
    {
        var basePath = _config.Base.AbsolutePath.TrimEnd('/');
        var url = new Uri(_config.Base, basePath + path);
        using var request = new HttpRequestMessage(method, url);
        foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (body != null) request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_context.Timeout);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > MaxBody) throw new InvalidOperationException("Vault answered with more than 4 MB");
            }
            return ((int)response.StatusCode, Encoding.UTF8.GetString(buffer.ToArray()));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Vault at {Origin} timed out after {(int)Math.Round(_context.Timeout.TotalSeconds)} s");
        }
        catch (HttpRequestException e)
        {
            for (Exception? inner = e; inner != null; inner = inner.InnerException)
            {
                if (inner is AuthenticationException)
                    throw new InvalidOperationException($"the TLS certificate of Vault at {Origin} is not trusted: add its CA certificate");
            }
            throw new InvalidOperationException($"Vault at {Origin} cannot be reached ({(e.InnerException as System.Net.Sockets.SocketException)?.SocketErrorCode.ToString() ?? "connection error"})");
        }
    }

    /// <summary>One call: the JSON answer, status 404 for a missing path; any other failure throws.</summary>
    private async Task<Reply> CallAsync(HttpMethod method, string path, JsonNode? body = null, bool authed = true, bool retry = true, CancellationToken ct = default)
    {
        var headers = new Dictionary<string, string>();
        if (_config.Namespace != "") headers["x-vault-namespace"] = _config.Namespace;
        if (authed) headers["x-vault-token"] = await EnsureTokenAsync(ct).ConfigureAwait(false);
        var (status, text) = await SendAsync(method, path, headers, body?.ToJsonString(), ct).ConfigureAwait(false);
        var json = new JsonObject();
        if (text.Trim() != "")
        {
            try { json = JsonNode.Parse(text) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { throw new InvalidOperationException($"Vault at {Origin} answered something that is not JSON (HTTP {status}): is the address the Vault server?"); }
        }
        var first = json["errors"] is JsonArray errors ? errors.Select(e => e is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).FirstOrDefault(s => s != null) : null;
        if (status is >= 200 and < 300) return new Reply(status, json);
        if (status == 404) return new Reply(status, json);
        if (status == 403 && authed && _config.Auth == "approle" && retry)
        {
            // The token was revoked or expired early: sign in again once
            _token = null;
            return await CallAsync(method, path, body, authed, false, ct).ConfigureAwait(false);
        }
        if (status == 403) throw new InvalidOperationException($"Vault refused the request (HTTP 403): {Scrub(first ?? "permission denied")}");
        if (status == 503 || json["sealed"]?.GetValue<bool>() == true) throw new InvalidOperationException("Vault is sealed or not ready (HTTP 503): unseal it first");
        throw new InvalidOperationException($"Vault answered HTTP {status}{(first != null ? ": " + Scrub(first) : "")}");
    }

    /// <summary>The token of the next call: the static one, or the AppRole's, signed in again at 70% of its lease.</summary>
    private async Task<string> EnsureTokenAsync(CancellationToken ct)
    {
        if (_config.Auth == "token") return _config.Token;
        var due = _token == null || (_lease > 0 && _now() >= _tokenAt + _lease * 700);
        if (due)
        {
            await _loginLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_token == null || (_lease > 0 && _now() >= _tokenAt + _lease * 700)) await SignInAsync(ct).ConfigureAwait(false);
            }
            finally { _loginLock.Release(); }
        }
        return _token!;
    }

    private async Task SignInAsync(CancellationToken ct)
    {
        Reply reply;
        try
        {
            reply = await CallAsync(HttpMethod.Post, $"/v1/auth/{Encode(_config.ApproleMount)}/login", new JsonObject { ["role_id"] = _config.RoleId, ["secret_id"] = _config.SecretId }, false, true, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException e)
        {
            throw new InvalidOperationException($"Vault refused the AppRole login: {Scrub(e.Message)}");
        }
        var auth = reply.Json["auth"] as JsonObject;
        var token = auth?["client_token"] is JsonValue t && t.TryGetValue<string>(out var ts) ? ts : null;
        if (reply.Status != 200 || string.IsNullOrEmpty(token)) throw new InvalidOperationException("Vault refused the AppRole login: no token in the answer");
        _token = token;
        _hide.Add(token);
        _tokenAt = _now();
        _lease = auth?["lease_duration"] is JsonValue l && l.TryGetValue<double>(out var ld) ? (long)ld : 0;
    }

    private string Full(string name) => string.Join('/', new[] { _config.Prefix, VaultConfig.Trim(name) }.Where(p => p != ""));

    private string DataPath(string name, long? version = null)
    {
        var path = _config.Kv == 2 ? $"/v1/{Encode(_config.Mount)}/data/{Encode(Full(name))}" : $"/v1/{Encode(_config.Mount)}/{Encode(Full(name))}";
        return version != null ? $"{path}?version={version}" : path;
    }

    public async Task<CliSecretBackendHealth> HealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var sys = await CallAsync(HttpMethod.Get, "/v1/sys/health?standbyok=true&perfstandbyok=true", null, false, true, cancellationToken).ConfigureAwait(false);
            if (sys.Json["sealed"]?.GetValue<bool>() == true) return new CliSecretBackendHealth(false, "Vault is sealed: unseal it first");
            await CallAsync(HttpMethod.Get, "/v1/auth/token/lookup-self", null, true, true, cancellationToken).ConfigureAwait(false);
            var version = sys.Json["version"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            return new CliSecretBackendHealth(true, null, version);
        }
        catch (InvalidOperationException e)
        {
            return new CliSecretBackendHealth(false, Scrub(e.Message));
        }
    }

    private async Task<List<string>> KeysAsync(string folder, CancellationToken ct)
    {
        var path = $"/v1/{Encode(_config.Mount)}/{(_config.Kv == 2 ? "metadata/" : "")}{(folder != "" ? Encode(folder) + "/" : "")}?list=true";
        var reply = await CallAsync(HttpMethod.Get, path, null, true, true, ct).ConfigureAwait(false);
        if (reply.Status == 404) return [];
        return reply.Json["data"]?["keys"] is JsonArray keys ? keys.Select(k => k is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").Where(s => s.Length > 0).ToList() : [];
    }

    public async Task<IReadOnlyList<CliSecretBackendItem>> ListAsync(string prefix, CancellationToken cancellationToken = default)
    {
        var leaves = new List<string>();
        async Task Walk(string folder, int depth)
        {
            if (depth > MaxDepth) throw new InvalidOperationException($"the Vault folders are nested deeper than {MaxDepth} levels: mount a deeper folder");
            foreach (var key in await KeysAsync(folder, cancellationToken).ConfigureAwait(false))
            {
                if (key.EndsWith('/')) await Walk(string.Join('/', new[] { folder, key[..^1] }.Where(p => p != "")), depth + 1).ConfigureAwait(false);
                else leaves.Add(string.Join('/', new[] { folder, key }.Where(p => p != "")));
                if (leaves.Count > MaxSecrets) throw new InvalidOperationException($"the Vault folder holds more than {MaxSecrets} secrets: mount a deeper folder (the setting Folder in the engine)");
            }
        }
        await Walk(Full(prefix), 0).ConfigureAwait(false);
        var strip = _config.Prefix != "" ? _config.Prefix.Length + 1 : 0;
        var items = new CliSecretBackendItem?[leaves.Count];
        var next = -1;
        async Task Worker()
        {
            int at;
            while ((at = Interlocked.Increment(ref next)) < leaves.Count) items[at] = await ReadAsync(leaves[at][strip..], null, cancellationToken).ConfigureAwait(false);
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(ReadParallel, leaves.Count)).Select(_ => Worker())).ConfigureAwait(false);
        return items.Where(i => i != null).Select(i => i!).ToList();
    }

    public Task<CliSecretBackendItem?> GetAsync(string name, CancellationToken cancellationToken = default) => ReadAsync(name, null, cancellationToken);

    public Task<CliSecretBackendItem?> GetVersionAsync(string name, long version, CancellationToken cancellationToken = default) =>
        _config.Kv == 2 ? ReadAsync(name, version, cancellationToken) : throw new NotSupportedException("this backend keeps no versions");

    private async Task<CliSecretBackendItem?> ReadAsync(string name, long? version, CancellationToken ct)
    {
        var reply = await CallAsync(HttpMethod.Get, DataPath(name, version), null, true, true, ct).ConfigureAwait(false);
        if (reply.Status == 404) return null;
        var data = reply.Json["data"] as JsonObject;
        if (_config.Kv == 1) return data != null ? Item(name, data, null) : null;
        var map = data?["data"] as JsonObject;
        if (map == null) return null;
        var meta = data!["metadata"] as JsonObject;
        var destroyed = meta?["destroyed"] is JsonValue d && d.TryGetValue<bool>(out var db) && db;
        var deletion = meta?["deletion_time"] is JsonValue dt && dt.TryGetValue<string>(out var dts) ? dts : "";
        if (destroyed || deletion != "") return null;
        return Item(name, map, meta);
    }

    private static string AsText(JsonNode? v) => v switch
    {
        null => "",
        JsonValue jv when jv.TryGetValue<string>(out var s) => s,
        JsonValue jv => jv.ToJsonString(),
        _ => v.ToJsonString(),
    };

    /// <summary>A KV map as a typed secret: only a <c>value</c> is <c>text</c>; anything else is a <c>keyvalue</c> whose values are text.</summary>
    private static CliSecretBackendItem Item(string name, JsonObject map, JsonObject? meta)
    {
        var item = new CliSecretBackendItem { Name = name };
        if (meta?["version"] is JsonValue v && v.TryGetValue<double>(out var ver)) item.Version = (long)ver;
        if (meta?["created_time"] is JsonValue c && c.TryGetValue<string>(out var cs) && cs != "") item.CreatedAt = cs;
        if (meta?["custom_metadata"] is JsonObject custom && custom["description"] is JsonValue dv && dv.TryGetValue<string>(out var desc)) item.Description = desc;
        if (map.Count == 1 && map.ContainsKey("value") && map["value"] is JsonValue vv && vv.TryGetValue<string>(out var text))
        {
            item.Type = "text";
            item.Value = text;
            return item;
        }
        item.Type = "keyvalue";
        item.Fields = new JsonObject();
        foreach (var (k, val) in map) item.Fields[k] = AsText(val);
        return item;
    }

    public async Task PutAsync(string name, CliSecretBackendItem item, CancellationToken cancellationToken = default)
    {
        if (_context.ReadOnly) throw new NotSupportedException("this mount is read-only");
        JsonObject data = item.Type == "text" || (item.Fields == null && item.Value != null)
            ? new JsonObject { ["value"] = item.Value ?? "" }
            : (item.Fields?.DeepClone() as JsonObject ?? new JsonObject());
        var reply = await CallAsync(HttpMethod.Post, DataPath(name), _config.Kv == 2 ? new JsonObject { ["data"] = data } : data, true, true, cancellationToken).ConfigureAwait(false);
        if (reply.Status == 404) throw new InvalidOperationException($"Vault has no engine at {_config.Mount}: check the KV mount path");
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        if (_context.ReadOnly) throw new NotSupportedException("this mount is read-only");
        if (await ReadAsync(name, null, cancellationToken).ConfigureAwait(false) == null) return false;
        // KV 2: deletes the latest version (it can be undeleted in Vault); KV 1 deletes the key
        await CallAsync(HttpMethod.Delete, DataPath(name), null, true, true, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public async Task<IReadOnlyList<CliSecretBackendVersion>> VersionsAsync(string name, CancellationToken cancellationToken = default)
    {
        if (_config.Kv != 2) throw new NotSupportedException("this backend keeps no versions");
        var reply = await CallAsync(HttpMethod.Get, $"/v1/{Encode(_config.Mount)}/metadata/{Encode(Full(name))}", null, true, true, cancellationToken).ConfigureAwait(false);
        if (reply.Status == 404) return [];
        var data = reply.Json["data"] as JsonObject;
        var current = data?["current_version"] is JsonValue cv && cv.TryGetValue<double>(out var cd) ? (long)cd : -1;
        var list = new List<CliSecretBackendVersion>();
        if (data?["versions"] is JsonObject versions)
        {
            foreach (var (key, node) in versions)
            {
                if (!long.TryParse(key, out var version) || node is not JsonObject v) continue;
                var created = v["created_time"] is JsonValue c && c.TryGetValue<string>(out var cs) && cs != "" ? cs : null;
                var deletion = v["deletion_time"] is JsonValue dt && dt.TryGetValue<string>(out var dts) && dts != "";
                var destroyed = v["destroyed"] is JsonValue d && d.TryGetValue<bool>(out var db) && db;
                list.Add(new CliSecretBackendVersion(version, created, null, version == current ? true : null, destroyed || deletion ? true : null));
            }
        }
        return list.OrderBy(v => v.Version).ToList();
    }
}
