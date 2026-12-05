using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Cli.Plugin.Docker;

/// <summary>A login as it is kept.</summary>
public sealed record RegistryEntry(string Server, string Username, string Password, string AddedBy, string AddedAt, string UpdatedAt)
{
    /// <summary>Never shows the password (the generated one would).</summary>
    public override string ToString() => $"RegistryEntry {{ Server = {Server}, Username = {Username}, Password = ***, AddedBy = {AddedBy}, AddedAt = {AddedAt}, UpdatedAt = {UpdatedAt} }}";

    /// <summary>What the routes answer: the entry without its password.</summary>
    public DockerRegistry ToRegistry() => new(Server, Username, AddedBy, AddedAt, UpdatedAt);
}

/// <summary>
/// Registry logins (section 14.1; cli-server-node's registries.ts): the normalized server names, the limits, the store in the plugin's data
/// folder (<c>registries.json</c>, 0600, written through a temporary file and a rename) and the two ways a login reaches the engine or the
/// compose CLI (the <c>X-Registry-Auth</c> header of a pull, the <c>config.json</c> of <c>DOCKER_CONFIG</c>). The password lives only in the
/// store, in those two places and in the memory of the request that checks it: it is never answered, logged, audited or put in an error text.
/// </summary>
public static partial class DockerRegistries
{
    public const int MaxRegistries = 50;
    public const string DockerHub = "docker.io";

    /// <summary>The server name Docker Hub has in the <c>config.json</c> of the docker CLI.</summary>
    public const string DockerHubConfigKey = "https://index.docker.io/v1/";

    private static readonly HashSet<string> HubAliases = ["docker.io", "index.docker.io", "registry-1.docker.io"];

    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Indented = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, WriteIndented = true };

    [GeneratedRegex(@"[\u0000-\u001f\u007f]")]
    private static partial Regex Control();

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9._-]*[a-z0-9])?(:[0-9]{1,5})?\z")]
    private static partial Regex Host();

    [GeneratedRegex(@"^[a-z][a-z0-9+.-]*://")]
    private static partial Regex Scheme();

    /// <summary>
    /// The server of a registry as it is kept: lower case, no scheme, no path, no trailing <c>/</c>; Docker Hub is <c>docker.io</c>
    /// (<c>index.docker.io</c>, <c>registry-1.docker.io</c> and <c>https://index.docker.io/v1/</c> mean the same). 400 for text that is not
    /// a host name with an optional port.
    /// </summary>
    public static string NormalizeServer(object? input)
    {
        if (input is not string value || value.Length < 1 || value.Length > 253) throw new DockerEngineException(400, "server must be 1 to 253 characters");
        if (Control().IsMatch(value)) throw new DockerEngineException(400, "server must not contain control characters");
        var text = Scheme().Replace(value.ToLowerInvariant(), "");
        var slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash];
        if (!Host().IsMatch(text)) throw new DockerEngineException(400, "server must be a registry host name, for example ghcr.io");
        return HubAliases.Contains(text) ? DockerHub : text;
    }

    /// <summary>
    /// The registry an image comes from, by Docker's <c>splitDockerDomain</c>: the part before the first <c>/</c> is a registry host when it
    /// contains a <c>.</c> or <c>:</c>, is <c>localhost</c> or contains an upper-case letter (then matched lower-cased); anything else is Docker Hub.
    /// </summary>
    public static string RegistryOfImage(string imageName)
    {
        var slash = imageName.IndexOf('/');
        if (slash < 0) return DockerHub;
        var first = imageName[..slash];
        if (first.Contains('.') || first.Contains(':') || first == "localhost" || first != first.ToLowerInvariant())
            return HubAliases.Contains(first.ToLowerInvariant()) ? DockerHub : first.ToLowerInvariant();
        return DockerHub;
    }

    public static string CheckUsername(object? value)
    {
        if (value is not string text || text.Length < 1 || text.Length > 255) throw new DockerEngineException(400, "username must be 1 to 255 characters");
        if (Control().IsMatch(text)) throw new DockerEngineException(400, "username must not contain control characters");
        // the username and the password are joined with a colon in the config.json of compose
        if (text.Contains(':')) throw new DockerEngineException(400, "username must not contain ':'");
        return text;
    }

    public static string CheckPassword(object? value)
    {
        if (value is not string text || text.Length < 1 || text.Length > 4096) throw new DockerEngineException(400, "password must be 1 to 4096 characters");
        if (Control().IsMatch(text)) throw new DockerEngineException(400, "password must not contain control characters");
        return text;
    }

    /// <summary><paramref name="text"/> with every occurrence of the secrets replaced by <c>***</c> (an engine's message is never trusted not to echo one).</summary>
    public static string Scrub(string text, params string?[] secrets)
    {
        var result = text;
        foreach (var secret in secrets)
            if (!string.IsNullOrEmpty(secret)) result = result.Replace(secret, "***", StringComparison.Ordinal);
        return result;
    }

    private static string Base64Url(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    /// <summary>The <c>X-Registry-Auth</c> header of a pull: base64url of the JSON <c>{ username, password, serveraddress }</c>.</summary>
    public static string AuthHeader(RegistryEntry entry) =>
        Base64Url(JsonSerializer.Serialize(new JsonObject { ["username"] = entry.Username, ["password"] = entry.Password, ["serveraddress"] = entry.Server }, Compact));

    /// <summary>The <c>config.json</c> of the <c>DOCKER_CONFIG</c> folder of a compose run (Docker Hub as <c>https://index.docker.io/v1/</c>; no credential helper).</summary>
    public static string ConfigJson(IEnumerable<RegistryEntry> entries)
    {
        var auths = new JsonObject();
        foreach (var e in entries.OrderBy(x => x.Server, StringComparer.Ordinal))
            auths[e.Server == DockerHub ? DockerHubConfigKey : e.Server] = new JsonObject { ["auth"] = Base64($"{e.Username}:{e.Password}") };
        return JsonSerializer.Serialize(new JsonObject { ["auths"] = auths }, Compact);
    }

    /// <summary>Every form of the stored passwords a compose line could echo: clear, base64 of the password and of <c>user:password</c> (standard and URL-safe).</summary>
    public static List<string> Secrets(IEnumerable<RegistryEntry> entries)
    {
        var output = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(string text)
        {
            if (text.Length > 0 && seen.Add(text)) output.Add(text);
        }
        foreach (var e in entries)
        {
            foreach (var text in new[] { e.Password, $"{e.Username}:{e.Password}" })
            {
                Add(text);
                Add(Base64(text));
                Add(Base64Url(text));
            }
        }
        return output;
    }

    internal static string StoreJson(IEnumerable<RegistryEntry> sorted) =>
        JsonSerializer.Serialize(
            new JsonObject
            {
                ["registries"] = new JsonArray(sorted.Select(e => (JsonNode)new JsonObject
                {
                    ["server"] = e.Server, ["username"] = e.Username, ["password"] = e.Password,
                    ["addedBy"] = e.AddedBy, ["addedAt"] = e.AddedAt, ["updatedAt"] = e.UpdatedAt,
                }).ToArray()),
            },
            Indented) + "\n";
}

/// <summary>
/// The logins, in <c>&lt;plugin data dir&gt;/registries.json</c> (without a data folder, in memory only). Every change is one
/// read-modify-write run one after the other, written through a temporary file and a rename.
/// </summary>
public sealed class RegistryStore
{
    private readonly string? _dataDir;
    private List<RegistryEntry> _memory = [];
    private readonly object _lock = new();

    public RegistryStore(string? dataDir)
    {
        _dataDir = string.IsNullOrEmpty(dataDir) ? null : dataDir;
        RemoveStaleTemps();
    }

    private string? File_ => _dataDir == null ? null : Path.Combine(_dataDir, "registries.json");

    private static int ByServer(RegistryEntry a, RegistryEntry b) => string.CompareOrdinal(a.Server, b.Server);

    /// <summary>Temporary files of a write that never finished (<c>registries.json.&lt;hex&gt;.tmp</c>) older than an hour are removed.</summary>
    private void RemoveStaleTemps()
    {
        if (_dataDir == null) return;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_dataDir))
            {
                if (!StaleTempName(Path.GetFileName(path))) continue;
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) > TimeSpan.FromHours(1)) File.Delete(path);
            }
        }
        catch (Exception)
        {
            // no folder yet, or not readable: nothing to clean
        }
    }

    private static bool StaleTempName(string name) => Regex.IsMatch(name, @"^registries\.json\.[0-9a-f]+\.tmp\z");

    /// <summary>The entries as the file has them; a file that cannot be read or parsed is a 500 (the credentials are never dropped silently).</summary>
    public List<RegistryEntry> Load()
    {
        var file = File_;
        if (file == null)
        {
            lock (_lock) return [.. _memory];
        }
        string text;
        try
        {
            text = File.ReadAllText(file);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception)
        {
            throw new DockerEngineException(500, "cannot read the registries file");
        }
        try
        {
            var root = JsonNode.Parse(text) as JsonObject;
            if (root?["registries"] is not JsonArray list) throw new FormatException("shape");
            var entries = list.Select(node =>
            {
                if (node is not JsonObject raw || Str(raw["server"]) is not { } server || Str(raw["username"]) is not { } username || Str(raw["password"]) is not { } password)
                    throw new FormatException("entry");
                return new RegistryEntry(server, username, password, Text(raw["addedBy"]), Text(raw["addedAt"]), Text(raw["updatedAt"]));
            }).ToList();
            // a file somebody made readable again is tightened
            try
            {
                if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & (UnixFileMode)0x1FF) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception)
            {
                // the file is read anyway
            }
            entries.Sort(ByServer);
            return entries;
        }
        catch (Exception)
        {
            throw new DockerEngineException(500, "cannot read the registries file");
        }
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string Text(JsonNode? node) => node == null ? "" : Str(node) ?? node.ToJsonString();

    /// <summary>The entry of a server, or null.</summary>
    public RegistryEntry? Find(string server) => Load().FirstOrDefault(e => e.Server == server);

    private void Write(List<RegistryEntry> entries)
    {
        var sorted = entries.ToList();
        sorted.Sort(ByServer);
        var file = File_;
        if (file == null)
        {
            lock (_lock) _memory = [.. sorted];
            return;
        }
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(_dataDir!);
        else Directory.CreateDirectory(_dataDir!, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var temp = $"{file}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant()}.tmp";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(DockerRegistries.StoreJson(sorted)));
                // to disk before the rename, so a crash never leaves a renamed file without its content
                stream.Flush(true);
            }
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, file, true);
        }
        catch (Exception)
        {
            try { File.Delete(temp); } catch (Exception) { /* nothing to remove */ }
            throw;
        }
    }

    /// <summary>Runs a change after the ones before it: <paramref name="change"/> gets the current entries and returns the ones to keep (null for no write) and its result.</summary>
    public T Mutate<T>(Func<List<RegistryEntry>, (List<RegistryEntry>? Entries, T Result)> change)
    {
        lock (_lock)
        {
            var (entries, result) = change(Load());
            if (entries != null) Write(entries);
            return result;
        }
    }
}
