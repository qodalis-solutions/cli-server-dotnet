using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Config;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Plugin.Secrets.Azure;

/// <summary>
/// Azure Key Vault secrets as an external backend of the secrets vault (spec 1b.8). Plain HTTPS calls with <see cref="HttpClient"/>; the token is an
/// OAuth2 client credentials token of an app registration (tenant, client id and secret), cached and renewed before it expires. Key Vault names hold
/// only letters, digits and <c>-</c>, so a folder separator (default <c>--</c>) stands for <c>/</c>: the secret <c>prod--db</c> appears as <c>prod/db</c>.
/// Messages never hold a client secret or a token.
/// </summary>
public sealed class AzureKeyVaultBackend : ICliSecretBackend
{
    public const string BackendId = "azure-key-vault";

    private readonly Func<long> _now;

    /// <param name="now">The clock, ms since the epoch (a test's own).</param>
    public AzureKeyVaultBackend(Func<long>? now = null) => _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public string Id => BackendId;
    public string Title => "Azure Key Vault";
    public string? Description => "The secrets of an Azure Key Vault, read with an app registration (client credentials)";
    public IReadOnlyList<CliConfigSettingDefinition> Settings { get; } = SettingDefinitions();
    public CliSecretBackendCapabilities Capabilities => new(true, true, true);

    public static List<CliConfigSettingDefinition> SettingDefinitions() =>
    [
        new() { Key = "vaultUrl", Label = "Vault URL", Description = "The address of the Key Vault (https://<name>.vault.azure.net)", Type = "string", Default = "", Validation = new() { Required = true, Max = 300 }, Placeholder = "https://my-vault.vault.azure.net", Endpoint = true },
        new() { Key = "tenantId", Label = "Tenant id", Description = "The Microsoft Entra tenant of the app registration", Type = "string", Default = "", Validation = new() { Required = true, Max = 100 }, Placeholder = "00000000-0000-0000-0000-000000000000" },
        new() { Key = "clientId", Label = "Client id", Description = "The application (client) id of the app registration. It needs get and list on the vault secrets (set and delete for a writable mount)", Type = "string", Default = "", Validation = new() { Required = true, Max = 100 }, Placeholder = "00000000-0000-0000-0000-000000000000" },
        new() { Key = "clientSecret", Label = "Client secret", Description = "A client secret of the app registration. Kept as a managed secret, never returned", Type = "secret", Default = null },
        new() { Key = "separator", Label = "Folder separator", Description = "What stands for `/` in the secret names (Key Vault names have no `/`): prod--db appears as prod/db", Type = "string", Default = "--", Validation = new() { Max = 10 }, Advanced = true, Group = "advanced" },
        new() { Key = "authorityHost", Label = "Sign-in address", Description = "The sign-in server of the cloud (https://login.microsoftonline.com; another for sovereign clouds)", Type = "string", Default = "https://login.microsoftonline.com", Validation = new() { Max = 300 }, Advanced = true, Group = "advanced", Endpoint = true },
        new() { Key = "scope", Label = "Token scope", Description = "The scope of the token (https://vault.azure.net/.default; another for sovereign clouds)", Type = "string", Default = "https://vault.azure.net/.default", Validation = new() { Max = 300 }, Advanced = true, Group = "advanced" },
    ];

    public ICliSecretBackendClient Connect(IReadOnlyDictionary<string, JsonNode?> settings, CliSecretBackendContext context) =>
        new AzureClient(AzureConfig.Of(settings), context, _now);
}

internal sealed class AzureConfig
{
    public required Uri Vault { get; init; }
    public required string Tenant { get; init; }
    public required string ClientId { get; init; }
    public required string ClientSecret { get; init; }
    public required string Separator { get; init; }
    public required Uri Authority { get; init; }
    public required string Scope { get; init; }

    public static AzureConfig Of(IReadOnlyDictionary<string, JsonNode?> settings)
    {
        string Text(string key) => settings.TryGetValue(key, out var n) && n is JsonValue v && v.TryGetValue<string>(out var s) ? s.Trim() : "";
        Uri Url(string key, string? fallback = null)
        {
            var raw = Text(key) is { Length: > 0 } t ? t : fallback ?? "";
            if (raw == "") throw new InvalidOperationException($"{key} is required");
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var u)) throw new InvalidOperationException($"{key} is not a valid URL");
            if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) throw new InvalidOperationException($"{key} must be an https:// URL");
            return new UriBuilder(u) { UserName = "", Password = "" }.Uri;
        }
        var vault = Url("vaultUrl");
        var authority = Url("authorityHost", "https://login.microsoftonline.com");
        var tenant = Text("tenantId");
        if (tenant == "") throw new InvalidOperationException("tenantId is required");
        if (!Regex.IsMatch(tenant, @"^[A-Za-z0-9._-]+$")) throw new InvalidOperationException("tenantId is a GUID or a domain name");
        var clientId = Text("clientId");
        if (clientId == "") throw new InvalidOperationException("clientId is required");
        var clientSecret = Text("clientSecret");
        if (clientSecret == "") throw new InvalidOperationException("clientSecret is required");
        var separator = settings.TryGetValue("separator", out var sn) && sn is JsonValue sv && sv.TryGetValue<string>(out var ss) ? ss : "--";
        if (separator != "" && !Regex.IsMatch(separator, "^[A-Za-z0-9-]+$")) throw new InvalidOperationException("separator holds letters, digits and - only");
        return new AzureConfig { Vault = vault, Tenant = tenant, ClientId = clientId, ClientSecret = clientSecret, Separator = separator, Authority = authority, Scope = Text("scope") is { Length: > 0 } sc ? sc : "https://vault.azure.net/.default" };
    }
}

internal sealed class AzureClient : ICliSecretBackendClient
{
    private const string ApiVersion = "7.4";
    private const int MaxSecrets = 5000;
    private const int ReadParallel = 8;
    private const long MaxBody = 4 * 1024 * 1024;
    private const int MaxPages = 200;

    private readonly AzureConfig _config;
    private readonly CliSecretBackendContext _context;
    private readonly Func<long> _now;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _signing = new(1, 1);
    private string? _token;
    private long _tokenFrom;
    private double _tokenFor;

    public AzureClient(AzureConfig config, CliSecretBackendContext context, Func<long> now)
    {
        _config = config;
        _context = context;
        _now = now;
        _http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, ConnectTimeout = context.Timeout }, true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public void Dispose()
    {
        _http.Dispose();
        _signing.Dispose();
    }

    private string Scrub(string message)
    {
        var o = message;
        foreach (var s in new[] { _config.ClientSecret, _token ?? "" }) if (s != "") o = o.Replace(s, "••••");
        o = Regex.Replace(o, @"eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_.-]+", "••••");
        o = Regex.Replace(o, @"\s+", " ");
        return o.Length > 300 ? o[..300] : o;
    }

    /// <summary>The vault name of a secret of the mount (<c>prod/db</c> → <c>prod--db</c>); throws when it has characters a Key Vault name cannot hold.</summary>
    private string VaultName(string name)
    {
        var v = _config.Separator != "" ? name.Replace("/", _config.Separator) : name;
        if (!Regex.IsMatch(v, "^[A-Za-z0-9-]{1,127}$"))
            throw new InvalidOperationException($"the name {name} cannot be a Key Vault name (letters, digits and - only, 127 characters at most; / is written {(_config.Separator != "" ? _config.Separator : "nothing")})");
        return v;
    }

    private string MountName(string vaultName) =>
        _config.Separator != "" ? string.Join('/', vaultName.Split(_config.Separator).Where(s => s != "")) : vaultName;

    private string Origin(Uri u) => u.GetLeftPart(UriPartial.Authority);

    private sealed record Reply(int Status, JsonObject Json);

    private async Task<Reply> SendAsync(HttpMethod method, Uri url, Dictionary<string, string> headers, HttpContent? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, url) { Content = content };
        foreach (var (k, v) in headers) request.Headers.TryAddWithoutValidation(k, v);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_context.Timeout);
        int status;
        string raw;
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
                if (buffer.Length > MaxBody) throw new InvalidOperationException("Azure answered with more than 4 MB");
            }
            raw = Encoding.UTF8.GetString(buffer.ToArray());
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Azure at {Origin(url)} timed out after {(int)Math.Round(_context.Timeout.TotalSeconds)} s");
        }
        catch (HttpRequestException e)
        {
            throw new InvalidOperationException($"Azure at {Origin(url)} cannot be reached ({(e.InnerException as System.Net.Sockets.SocketException)?.SocketErrorCode.ToString() ?? "connection error"})");
        }
        var json = new JsonObject();
        if (raw.Trim() != "")
        {
            try { json = JsonNode.Parse(raw) as JsonObject ?? new JsonObject(); }
            catch (JsonException) { throw new InvalidOperationException($"Azure at {Origin(url)} answered something that is not JSON (HTTP {status})"); }
        }
        return new Reply(status, json);
    }

    /// <summary>The access token, from the cache until 80% of its life (and never in the last minute), else a new one.</summary>
    private async Task<string> BearerAsync(CancellationToken ct)
    {
        bool Due() => _token == null || _now() >= _tokenFrom + Math.Min(_tokenFor * 800, _tokenFor * 1000 - 60_000);
        if (Due())
        {
            await _signing.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Due()) await SignInAsync(ct).ConfigureAwait(false);
            }
            finally { _signing.Release(); }
        }
        return _token!;
    }

    private async Task SignInAsync(CancellationToken ct)
    {
        var url = new Uri($"{Origin(_config.Authority)}{_config.Authority.AbsolutePath.TrimEnd('/')}/{Uri.EscapeDataString(_config.Tenant)}/oauth2/v2.0/token");
        var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["grant_type"] = "client_credentials", ["client_id"] = _config.ClientId, ["client_secret"] = _config.ClientSecret, ["scope"] = _config.Scope });
        var r = await SendAsync(HttpMethod.Post, url, new() { ["accept"] = "application/json" }, form, ct).ConfigureAwait(false);
        if (r.Status != 200 || r.Json["access_token"] is not JsonValue tv || !tv.TryGetValue<string>(out var token))
        {
            var why = r.Json["error_description"] is JsonValue d && d.TryGetValue<string>(out var ds) ? ds.Split('\n')[0].TrimEnd('\r')
                : r.Json["error"] is JsonValue e && e.TryGetValue<string>(out var es) ? es : $"HTTP {r.Status}";
            throw new InvalidOperationException($"Azure refused the sign-in of the app registration: {Scrub(why)}");
        }
        _token = token;
        _tokenFrom = _now();
        _tokenFor = r.Json["expires_in"] is JsonValue x && double.TryParse(x.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var ei) && ei != 0 ? ei : 3600;
    }

    /// <summary>A Key Vault call; a 401 gets one new token. Status 404 is the answer for a missing secret, anything else that is not 2xx throws.</summary>
    private async Task<Reply> CallAsync(HttpMethod method, string path, Dictionary<string, string>? query = null, JsonNode? body = null, Uri? absolute = null, bool retry = true, CancellationToken ct = default)
    {
        Uri url;
        if (absolute != null) url = absolute;
        else
        {
            var q = new List<string> { $"api-version={ApiVersion}" };
            foreach (var (k, v) in query ?? []) q.Add($"{Uri.EscapeDataString(k)}={Uri.EscapeDataString(v)}");
            url = new Uri($"{Origin(_config.Vault)}{_config.Vault.AbsolutePath.TrimEnd('/')}{path}?{string.Join('&', q)}");
        }
        var headers = new Dictionary<string, string> { ["authorization"] = $"Bearer {await BearerAsync(ct).ConfigureAwait(false)}", ["accept"] = "application/json" };
        HttpContent? content = body != null ? new StringContent(body.ToJsonString(PlainJson), Encoding.UTF8, "application/json") : null;
        var r = await SendAsync(method, url, headers, content, ct).ConfigureAwait(false);
        if (r.Status == 401 && retry)
        {
            _token = null;
            return await CallAsync(method, path, query, body, absolute, false, ct).ConfigureAwait(false);
        }
        if (r.Status is >= 200 and < 300) return r;
        if (r.Status == 404) return r;
        var err = r.Json["error"] as JsonObject;
        var code = err?["code"]?.ToString();
        var message = err?["message"]?.ToString();
        var detail = !string.IsNullOrEmpty(message) ? $": {Scrub(message)}" : "";
        if (r.Status == 403) throw new InvalidOperationException($"Azure Key Vault refused the request ({code ?? "Forbidden"}){detail}: give the app registration the permission");
        if (r.Status is 429 or 503) throw new InvalidOperationException($"Azure Key Vault is busy or unavailable (HTTP {r.Status}): try again");
        throw new InvalidOperationException($"Azure Key Vault answered HTTP {r.Status}{(!string.IsNullOrEmpty(code) ? $" ({code})" : "")}{detail}");
    }

    private static readonly JsonSerializerOptions PlainJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public async Task<CliSecretBackendHealth> HealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await CallAsync(HttpMethod.Get, "/secrets", new() { ["maxresults"] = "1" }, ct: cancellationToken).ConfigureAwait(false);
            return new CliSecretBackendHealth(true);
        }
        catch (InvalidOperationException e)
        {
            return new CliSecretBackendHealth(false, Scrub(e.Message));
        }
    }

    private Uri NextLink(string link)
    {
        var next = new Uri(link);
        if (Origin(next) != Origin(_config.Vault)) throw new InvalidOperationException("Azure answered a page link of another host: refused");
        return next;
    }

    public async Task<IReadOnlyList<CliSecretBackendItem>> ListAsync(string prefix, CancellationToken cancellationToken = default)
    {
        var names = new List<string>();
        Uri? next = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var r = next != null
                ? await CallAsync(HttpMethod.Get, "", absolute: next, ct: cancellationToken).ConfigureAwait(false)
                : await CallAsync(HttpMethod.Get, "/secrets", new() { ["maxresults"] = "25" }, ct: cancellationToken).ConfigureAwait(false);
            foreach (var s in r.Json["value"] as JsonArray ?? [])
            {
                if (s is not JsonObject so || so["id"] is not JsonValue idv || !idv.TryGetValue<string>(out var id) || so["attributes"]?["enabled"] is JsonValue en && en.TryGetValue<bool>(out var enabled) && !enabled) continue;
                var parts = id.Split("/secrets/");
                var vaultName = parts.Length > 1 ? Uri.UnescapeDataString(parts[1].Split('/')[0]) : "";
                if (vaultName == "") continue;
                var name = MountName(vaultName);
                if (name != "" && (prefix == "" || name == prefix || name.StartsWith(prefix + "/", StringComparison.Ordinal))) names.Add(name);
            }
            if (names.Count > MaxSecrets) throw new InvalidOperationException($"more than {MaxSecrets} secrets: use a vault of its own for the mount");
            if (r.Json["nextLink"] is not JsonValue nl || !nl.TryGetValue<string>(out var link) || link == "") break;
            next = NextLink(link);
        }
        var items = new CliSecretBackendItem?[names.Count];
        var at = -1;
        async Task Worker()
        {
            int i;
            while ((i = Interlocked.Increment(ref at)) < names.Count) items[i] = await GetAsync(names[i], cancellationToken).ConfigureAwait(false);
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(ReadParallel, names.Count)).Select(_ => Worker())).ConfigureAwait(false);
        return items.Where(i => i != null).Select(i => i!).ToList();
    }

    public Task<CliSecretBackendItem?> GetAsync(string name, CancellationToken cancellationToken = default) => ReadAsync(name, null, cancellationToken);

    private async Task<CliSecretBackendItem?> ReadAsync(string name, string? versionId, CancellationToken ct)
    {
        var r = await CallAsync(HttpMethod.Get, $"/secrets/{Uri.EscapeDataString(VaultName(name))}{(versionId != null ? "/" + Uri.EscapeDataString(versionId) : "")}", ct: ct).ConfigureAwait(false);
        if (r.Status == 404 || r.Json["value"] is not JsonValue v || !v.TryGetValue<string>(out _)) return null;
        return Item(name, r.Json);
    }

    private static string Iso(double seconds) => DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static string AsText(JsonNode? v) => v switch
    {
        null => "",
        JsonValue jv when jv.TryGetValue<string>(out var s) => s,
        _ => v.ToJsonString(),
    };

    private static CliSecretBackendItem Item(string name, JsonObject j)
    {
        var attr = j["attributes"] as JsonObject;
        if (attr?["enabled"] is JsonValue en && en.TryGetValue<bool>(out var enabled) && !enabled) return new CliSecretBackendItem { Name = name, Type = "text", Value = "" };
        var item = new CliSecretBackendItem { Name = name };
        if (attr?["created"] is JsonValue c && c.TryGetValue<double>(out var created)) item.CreatedAt = Iso(created);
        if (attr?["updated"] is JsonValue u && u.TryGetValue<double>(out var updated)) item.UpdatedAt = Iso(updated);
        if (attr?["exp"] is JsonValue x && x.TryGetValue<double>(out var exp)) item.ExpiresAt = Iso(exp);
        var value = j["value"]!.GetValue<string>();
        if (j["contentType"]?.ToString() == "application/json")
        {
            try
            {
                if (JsonNode.Parse(value) is JsonObject parsed && parsed.Count > 0)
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
        }
        item.Type = "text";
        item.Value = value;
        return item;
    }

    public async Task PutAsync(string name, CliSecretBackendItem item, CancellationToken cancellationToken = default)
    {
        if (_context.ReadOnly) throw new NotSupportedException("this mount is read-only");
        var json = item.Type != "text" && item.Fields != null;
        var body = new JsonObject { ["value"] = json ? item.Fields!.ToJsonString(PlainJson) : item.Value ?? "" };
        if (json) body["contentType"] = "application/json";
        var r = await CallAsync(HttpMethod.Put, $"/secrets/{Uri.EscapeDataString(VaultName(name))}", body: body, ct: cancellationToken).ConfigureAwait(false);
        if (r.Status == 404) throw new InvalidOperationException("Azure Key Vault has no such vault");
    }

    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        if (_context.ReadOnly) throw new NotSupportedException("this mount is read-only");
        var r = await CallAsync(HttpMethod.Delete, $"/secrets/{Uri.EscapeDataString(VaultName(name))}", ct: cancellationToken).ConfigureAwait(false);
        // The vault soft-deletes it: it can be recovered there until it is purged
        return r.Status != 404;
    }

    public async Task<IReadOnlyList<CliSecretBackendVersion>> VersionsAsync(string name, CancellationToken cancellationToken = default)
    {
        var all = await VersionListAsync(name, cancellationToken).ConfigureAwait(false);
        return all.Select((v, i) => new CliSecretBackendVersion(i + 1, v.CreatedAt, null, i == all.Count - 1 ? true : null)).ToList();
    }

    public async Task<CliSecretBackendItem?> GetVersionAsync(string name, long version, CancellationToken cancellationToken = default)
    {
        var all = await VersionListAsync(name, cancellationToken).ConfigureAwait(false);
        return version >= 1 && version <= all.Count ? await ReadAsync(name, all[(int)version - 1].Id, cancellationToken).ConfigureAwait(false) : null;
    }

    private sealed record VersionRef(string Id, string? CreatedAt, double Created);

    private async Task<List<VersionRef>> VersionListAsync(string name, CancellationToken ct)
    {
        var list = new List<VersionRef>();
        Uri? next = null;
        for (var page = 0; page < MaxPages; page++)
        {
            var r = next != null
                ? await CallAsync(HttpMethod.Get, "", absolute: next, ct: ct).ConfigureAwait(false)
                : await CallAsync(HttpMethod.Get, $"/secrets/{Uri.EscapeDataString(VaultName(name))}/versions", new() { ["maxresults"] = "25" }, ct: ct).ConfigureAwait(false);
            if (r.Status == 404) return [];
            foreach (var v in r.Json["value"] as JsonArray ?? [])
            {
                if (v is not JsonObject vo || vo["id"] is not JsonValue idv || !idv.TryGetValue<string>(out var full)) continue;
                var id = full.Split('/').Last();
                if (id == "") continue;
                var created = vo["attributes"]?["created"] is JsonValue c && c.TryGetValue<double>(out var cd) ? cd : 0;
                list.Add(new VersionRef(id, created != 0 ? Iso(created) : null, created));
            }
            if (r.Json["nextLink"] is not JsonValue nl || !nl.TryGetValue<string>(out var link) || link == "") break;
            next = NextLink(link);
        }
        return list.OrderBy(v => v.Created).ToList();
    }
}
