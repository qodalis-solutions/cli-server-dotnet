using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Qodalis.Cli.Plugin.Docker;

// Section 14 (cli-server-node's registries, stack and network parts of service.ts): registry logins, the folders a stack may
// not live in, what a stack answers about its compose file, the merged logs of a stack and networks connect / disconnect.
public sealed partial class DockerService
{
    /// <summary>The warning of a container of a stack whose compose file the plugin does not manage (section 14.2).</summary>
    public static string UnmanagedWarning(string container, string stack) =>
        $"container {container} belongs to stack {stack}, whose compose file the Console does not manage: docker compose up of that stack will undo these changes";

    private readonly ConcurrentDictionary<string, bool> _warned = new();

    private void WarnOnce(string key, string text)
    {
        if (_warned.TryAdd(key, true)) Logger?.LogWarning("{Message}", text);
    }

    // ---- registries (section 14.1) --------------------------------------------------------------------------------

    /// <summary>The login for the registry an image comes from (used by every Engine API pull); a registries file that cannot be read is warned about once and the pull goes without.</summary>
    private RegistryEntry? RegistryFor(string imageName)
    {
        try
        {
            return _registryStore.Find(DockerRegistries.RegistryOfImage(imageName));
        }
        catch (Exception ex)
        {
            WarnOnce("registries", $"docker: {Message(ex)}; pulls go without registry logins");
            return null;
        }
    }

    private sealed record DockerConfig(string Folder, List<string> Secrets);

    /// <summary>The logins as the engine hands them to compose: <c>&lt;private folder&gt;/docker/config.json</c> (0600) and its folder (0700), or null without any login.</summary>
    private DockerConfig? WriteDockerConfig(string privateDir)
    {
        List<RegistryEntry> entries;
        try
        {
            entries = _registryStore.Load();
        }
        catch (Exception ex)
        {
            WarnOnce("registries", $"docker: {Message(ex)}; compose runs go without registry logins");
            return null;
        }
        if (entries.Count == 0) return null;
        var folder = Path.Combine(privateDir, "docker");
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var file = Path.Combine(folder, "config.json");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(file, options)) stream.Write(new UTF8Encoding(false).GetBytes(DockerRegistries.ConfigJson(entries)));
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        // the docker CLI finds its plugins (compose) under DOCKER_CONFIG: keep the server user's plugins findable through a link in the private folder
        var home = EnvironmentVariable("HOME");
        if (string.IsNullOrEmpty(home)) home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var plugins = Path.Combine(home, ".docker", "cli-plugins");
        if (Directory.Exists(plugins)) Directory.CreateSymbolicLink(Path.Combine(folder, "cli-plugins"), plugins);
        return new DockerConfig(folder, DockerRegistries.Secrets(entries));
    }

    /// <summary>The server of a registry named by a path or an argument; 404 <c>no such registry</c> for text that is not a server.</summary>
    private static string RegistryServer(string? raw)
    {
        try
        {
            return DockerRegistries.NormalizeServer(raw);
        }
        catch (DockerEngineException)
        {
            var text = raw ?? "";
            throw new DockerEngineException(404, $"no such registry: {(text.Length > 253 ? text[..253] : text)}");
        }
    }

    /// <summary>The server a refused or failed change is audited under (a name that is not a server is <c>(invalid)</c>).</summary>
    private static string RegistryLabel(object? raw)
    {
        try
        {
            return DockerRegistries.NormalizeServer(raw);
        }
        catch (DockerEngineException)
        {
            return "(invalid)";
        }
    }

    /// <summary>Checks a login with the engine's <c>POST /auth</c>: its status text, or 400 <c>login to &lt;server&gt; failed: &lt;engine message&gt;</c> (an unreachable engine keeps its 502).</summary>
    private static async Task<string> EngineLoginAsync(DockerHostContext h, string server, string username, string password, CancellationToken ct)
    {
        try
        {
            var res = await h.Client.JsonAsync("POST", "/auth", new EngineRequestOptions { Body = new { username, password, serveraddress = server } }, ct).ConfigureAwait(false);
            return res?["Status"] is JsonValue v && v.TryGetValue<string>(out var status) && status.Length > 0 ? DockerRegistries.Scrub(status, password) : "Login Succeeded";
        }
        catch (DockerEngineException ex) when (!ex.Message.StartsWith("cannot reach Docker at ", StringComparison.Ordinal) && !ex.Message.StartsWith("cannot read the TLS files of ", StringComparison.Ordinal))
        {
            throw new DockerEngineException(400, $"login to {server} failed: {DockerRegistries.Scrub(ex.Message, password)}");
        }
    }

    /// <summary>The logins, without their passwords, sorted by server.</summary>
    public RegistriesResponse Registries() => new([.. _registryStore.Load().Select(e => e.ToRegistry())]);

    /// <summary>One login without its password, or null.</summary>
    public DockerRegistry? Registry(string? server) => _registryStore.Find(RegistryServer(server))?.ToRegistry();

    private static object? Field(JsonObject? body, string key)
    {
        if (body == null || !body.TryGetPropertyValue(key, out var node) || node == null) return null;
        // (a string field is a string, anything else stays a node, so the validators refuse it)
        if (node is JsonValue v && v.TryGetValue<string>(out var text)) return text;
        return node;
    }

    private static bool Has(JsonObject? body, string key) => body != null && body.TryGetPropertyValue(key, out var node) && node != null;

    /// <summary>Adds a login after the engine of the host accepted it; 409 for a server that is already there.</summary>
    public async Task<RegistryResponse> AddRegistryAsync(string? hostName, JsonObject? body, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.registry.add";
        var label = RegistryLabel(Field(body, "server"));
        await RefusingAsync(caller, hostName, evt, new Target("registry", label), $"add the login to registry {label}", P(), AssertWritable).ConfigureAwait(false);
        var server = DockerRegistries.NormalizeServer(Field(body, "server"));
        var username = DockerRegistries.CheckUsername(Field(body, "username"));
        var password = DockerRegistries.CheckPassword(Field(body, "password"));
        var h = Host(hostName);
        var target = new Target("registry", server);
        var details = $"add the login to registry {server}";
        await RefusingAsync(caller, h.Name, evt, target, details, P(("server", server), ("username", username)), () =>
        {
            var entries = _registryStore.Load();
            if (entries.Any(e => e.Server == server)) throw new DockerEngineException(409, $"registry {server} already exists");
            if (entries.Count >= DockerRegistries.MaxRegistries) throw new DockerEngineException(409, $"too many registries ({DockerRegistries.MaxRegistries} at most)");
        }).ConfigureAwait(false);
        var entry = await AuditedAsync(caller, h.Name, evt, target, details, P(("server", server), ("username", username)), async () =>
        {
            await EngineLoginAsync(h, server, username, password, ct).ConfigureAwait(false);
            var at = Iso();
            var created = new RegistryEntry(server, username, password, string.IsNullOrEmpty(caller.Name) ? "anonymous" : caller.Name, at, at);
            return _registryStore.Mutate<RegistryEntry>(entries =>
            {
                if (entries.Any(e => e.Server == server)) throw new DockerEngineException(409, $"registry {server} already exists");
                if (entries.Count >= DockerRegistries.MaxRegistries) throw new DockerEngineException(409, $"too many registries ({DockerRegistries.MaxRegistries} at most)");
                return (new List<RegistryEntry>([.. entries, created]), created);
            });
        }).ConfigureAwait(false);
        return new RegistryResponse(entry.ToRegistry());
    }

    /// <summary>Changes the username or the password of a login, checked with the engine like an add; 404 for an unknown server.</summary>
    public async Task<RegistryResponse> UpdateRegistryAsync(string? hostName, string? rawServer, JsonObject? body, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.registry.update";
        var server = RegistryServer(rawServer);
        await RefusingAsync(caller, hostName, evt, new Target("registry", server), $"update the login to registry {server}", P(), AssertWritable).ConfigureAwait(false);
        if (!Has(body, "username") && !Has(body, "password")) throw new DockerEngineException(400, "username or password is required");
        var username = Has(body, "username") ? DockerRegistries.CheckUsername(Field(body, "username")) : null;
        var password = Has(body, "password") ? DockerRegistries.CheckPassword(Field(body, "password")) : null;
        var h = Host(hostName);
        var current = _registryStore.Find(server) ?? throw new DockerEngineException(404, $"no such registry: {server}");
        var nextUser = username ?? current.Username;
        var nextPassword = password ?? current.Password;
        var entry = await AuditedAsync(caller, h.Name, evt, new Target("registry", server), $"update the login to registry {server}", P(("server", server), ("username", nextUser)), async () =>
        {
            await EngineLoginAsync(h, server, nextUser, nextPassword, ct).ConfigureAwait(false);
            var at = Iso();
            return _registryStore.Mutate<RegistryEntry>(entries =>
            {
                var index = entries.FindIndex(e => e.Server == server);
                if (index < 0) throw new DockerEngineException(404, $"no such registry: {server}");
                var updated = entries[index] with { Username = nextUser, Password = nextPassword, UpdatedAt = at };
                return (entries.Select((e, i) => i == index ? updated : e).ToList(), updated);
            });
        }).ConfigureAwait(false);
        return new RegistryResponse(entry.ToRegistry());
    }

    /// <summary>Removes a login (it applies to every host); 404 for an unknown server.</summary>
    public async Task<OkResponse> RemoveRegistryAsync(string? rawServer, DockerCaller? caller = null)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.registry.remove";
        var server = RegistryServer(rawServer);
        await RefusingAsync(caller, null, evt, new Target("registry", server), $"remove the login to registry {server}", P(), AssertWritable).ConfigureAwait(false);
        var current = _registryStore.Find(server) ?? throw new DockerEngineException(404, $"no such registry: {server}");
        await AuditedAsync<object?>(caller, LocalHost, evt, new Target("registry", server), $"remove the login to registry {server}", P(("server", server), ("username", current.Username)), () =>
        {
            _registryStore.Mutate<object?>(entries =>
            {
                if (!entries.Any(e => e.Server == server)) throw new DockerEngineException(404, $"no such registry: {server}");
                return (entries.Where(e => e.Server != server).ToList(), null);
            });
            return Task.FromResult<object?>(null);
        }).ConfigureAwait(false);
        return new OkResponse();
    }

    /// <summary>Tries a stored login with the engine of the host: <c>ok</c> false with the engine's message for a refused login (never a 4xx for that).</summary>
    public async Task<RegistryTestResponse> TestRegistryAsync(string? hostName, string? rawServer, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        var server = RegistryServer(rawServer);
        var h = Host(hostName);
        var current = _registryStore.Find(server) ?? throw new DockerEngineException(404, $"no such registry: {server}");
        var prefix = $"login to {server} failed: ";
        return await AuditedAsync(caller, h.Name, "docker.registry.test", new Target("registry", server), $"test the login to registry {server}", P(("server", server), ("username", current.Username)), async () =>
        {
            try
            {
                return new RegistryTestResponse(true, await EngineLoginAsync(h, server, current.Username, current.Password, ct).ConfigureAwait(false));
            }
            catch (DockerEngineException ex) when (ex.Status == 400 && ex.Message.StartsWith(prefix, StringComparison.Ordinal))
            {
                return new RegistryTestResponse(false, ex.Message[prefix.Length..]);
            }
        }, r => P(("ok", r.Ok))).ConfigureAwait(false);
    }

    // ---- the folders a stack may not live in (section 14.7) ------------------------------------------------------------

    private readonly ConcurrentDictionary<string, (long At, bool Forbidden)> _folderChecks = new();
    private long _folderCheckHits, _folderCheckMisses;

    /// <summary>The folder checks as a cache on the Cache tab (contract 35.4): their count and hit rate, clearable on this copy.</summary>
    public Qodalis.Cli.Abstractions.Cache.CliLocalCacheRegistration FolderChecksRegistration() => new()
    {
        Name = "docker.folder-checks", Title = "Stack folder checks",
        Stats = () => new(_folderChecks.Count, 0, Interlocked.Read(ref _folderCheckHits), Interlocked.Read(ref _folderCheckMisses)), Clear = _folderChecks.Clear,
    };

    /// <summary>
    /// A stack folder that is the server's data folder or the plugin's, lies inside one, or contains one (found by device and inode,
    /// searching at most 4 levels deep and 2000 entries, so another mount or a link to the same folder is found too) is never used: not
    /// found, not written, not deployed, not taken down. One warning in the log. The answer is kept for 10 s.
    /// </summary>
    private bool ForbiddenFolder(string folder)
    {
        var targets = new[] { Options.ServerDataDir, Options.DataDir }.Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToList();
        if (targets.Count == 0) return false;
        if (_folderChecks.TryGetValue(folder, out var cached) && Environment.TickCount64 - cached.At < 10_000)
        {
            Interlocked.Increment(ref _folderCheckHits);
            return cached.Forbidden;
        }
        Interlocked.Increment(ref _folderCheckMisses);
        var ids = new HashSet<string>();
        var reals = new List<string>();
        foreach (var t in targets)
        {
            if (DockerUnixStat.Stat(t) is { } st) ids.Add($"{st.Device}:{st.Inode}");
            reals.Add(RealOrText(t));
        }
        // where the device and inode cannot be read, the real paths decide
        bool Same(string path)
        {
            if (DockerUnixStat.Stat(path) is { } st) return ids.Contains($"{st.Device}:{st.Inode}");
            return Directory.Exists(path) && reals.Contains(RealOrText(path));
        }
        bool Search()
        {
            if (Same(folder)) return true;
            var real = RealOrText(folder);
            if (reals.Any(r => DockerContainers.IsUnder(real, r))) return true;
            var seen = 0;
            var level = new List<string> { folder };
            for (var depth = 1; depth <= 4 && level.Count > 0; depth++)
            {
                var next = new List<string>();
                foreach (var dir in level)
                {
                    string[] entries;
                    try
                    {
                        entries = [.. Directory.EnumerateFileSystemEntries(dir).Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal)];
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    foreach (var entry in entries)
                    {
                        if (++seen > 2000) return false;
                        var path = Path.Combine(dir, entry);
                        if (Same(path)) return true;
                        // links are compared but not followed
                        if (depth < 4 && IsPlainDirectory(path)) next.Add(path);
                    }
                }
                level = next;
            }
            return false;
        }
        var forbidden = Search();
        _folderChecks[folder] = (Environment.TickCount64, forbidden);
        if (forbidden) WarnOnce($"datafolder:{folder}", $"docker: ignoring the stack folder {folder}: it is, contains or lies inside the server's data folder");
        return forbidden;
    }

    private static bool IsPlainDirectory(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);
            return info.Exists && info.LinkTarget == null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary><see cref="DockerCompose.FindRootFile"/> without the folders the server's data may be in.</summary>
    private FoundComposeFile? RootComposeFile(string name, List<string> roots)
    {
        var found = DockerCompose.FindRootFile(name, roots);
        return found != null && !ForbiddenFolder(Path.GetDirectoryName(found.Path)!) ? found : null;
    }

    /// <summary>Whether a path lies in one of the plugin's private folders (the compose files of a run: <c>&lt;dataDir&gt;/tmp/...</c>, or <c>qcli-docker-*</c> under the system temporary folder).</summary>
    private bool IsPrivatePath(string path)
    {
        var folders = new List<string>();
        var prefixes = new List<string>();
        if (!string.IsNullOrEmpty(Options.DataDir))
        {
            var own = Path.Combine(Options.DataDir, "tmp");
            folders.Add(own);
            folders.Add(RealOrText(own));
        }
        foreach (var b in new[] { Path.GetTempPath(), RealOrText(Path.GetTempPath()) })
            prefixes.Add(Path.Combine(b.Length > 1 ? b.TrimEnd('/') : b, "qcli-docker-"));
        var normalized = DockerContainers.NormalizeHostPath(path) ?? path;
        // `<tmp>/qcli-docker-<random>/...` is a folder named by prefix, the others are folders
        return prefixes.Any(p => normalized.StartsWith(p, StringComparison.Ordinal)) || folders.Any(f => DockerContainers.IsUnder(normalized, f));
    }

    /// <summary>The compose files a label names, as they are shown: a file in the plugin's private folder is replaced by the stack's managed file (rule 2 of section 12) or left out, and a name shows once.</summary>
    private List<string> ShownConfigFiles(List<string> roots, string name, List<string> labelFiles)
    {
        var shown = new List<string>();
        string? managed = null;
        foreach (var file in labelFiles)
        {
            var path = file;
            if (IsPrivatePath(file))
            {
                managed ??= RootComposeFile(name, roots)?.Path ?? "";
                path = managed;
            }
            if (path.Length > 0 && !shown.Contains(path)) shown.Add(path);
        }
        return shown;
    }

    /// <summary>The <c>config_files</c> label as an answer shows it: a file in the plugin's private folder is replaced by the stack's managed file (as <c>Stack.configFiles</c> does) or left out, and the label itself is dropped (null) when nothing is left.</summary>
    private string? CleanConfigFilesLabel(string? stack, string? value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var files = SplitFiles(value);
        if (!files.Any(IsPrivatePath)) return value;
        var shown = ShownConfigFiles(ComposeRoots(), stack ?? "", files);
        return shown.Count > 0 ? string.Join(',', shown) : null;
    }

    // ---- what a stack answers (section 14.3) ---------------------------------------------------------------------------

    /// <summary>The <c>GET /compose</c> error of a host (why no stack can be edited there), or null when compose is available.</summary>
    private async Task<string?> ComposeUnavailableAsync(DockerHostContext h)
    {
        try
        {
            var status = await ComposeStatusAsync(h.Name).ConfigureAwait(false);
            return status.Available ? null : status.Error ?? ComposeNotFound;
        }
        catch (Exception ex)
        {
            return Message(ex);
        }
    }

    /// <summary>Whether a stack may be edited and deployed, and why not (in this order: compose is not available, the compose file is not one the plugin may use, a protected container, a hidden one). <paramref name="raw"/> are the engine's containers of the project, hidden ones included.</summary>
    private (bool Editable, string? Reason) Editability(string name, List<JsonNode> raw, FoundComposeFile? found, string? labelFile, string? unavailable)
    {
        if (unavailable != null) return (false, unavailable);
        if (found == null)
            return (false, !string.IsNullOrEmpty(labelFile) ? $"the compose file of stack {name} is outside the compose folders (composeRoots): {labelFile}" : $"stack {name} has no compose file under composeRoots");
        if (raw.Any(c => Map(c).Protected)) return (false, $"stack {name} has a protected container");
        if (raw.Any(IsHiddenRaw)) return (false, $"stack {name} has containers this plugin may not change");
        return (true, null);
    }

    /// <summary>A stack that has visible containers, with its compose file by the rule of section 12 and its editability.</summary>
    private (DockerStack Stack, FoundComposeFile? Found) StackWithContainers(DockerHostContext h, string name, List<DockerContainer> list, List<JsonNode> raw, string? unavailable)
    {
        var stack = StackOf(h, name, list, null);
        var found = ComposeFileOf(h, name, stack.ConfigFiles);
        var (editable, reason) = Editability(name, raw, found, stack.ConfigFiles.FirstOrDefault(), unavailable);
        return (stack with { ComposeFile = found?.Path, Editable = editable, Reason = reason }, found);
    }

    /// <summary>A stack of a root's folder that has no containers at all.</summary>
    private DockerStack DownStackOf(string name, FoundComposeFile file, string? unavailable)
    {
        var (editable, reason) = Editability(name, [], file, null, unavailable);
        return DownStack(name, file.Path) with { Editable = editable, Reason = reason };
    }

    /// <summary>The compose project of each engine container, hidden ones included.</summary>
    private static Dictionary<string, List<JsonNode>> ByProject(List<JsonNode> all)
    {
        var groups = new Dictionary<string, List<JsonNode>>();
        foreach (var c in all)
        {
            var project = DockerShapes.LabelsOf(c).GetValueOrDefault(DockerShapes.ComposeProject);
            if (string.IsNullOrEmpty(project)) continue;
            if (!groups.TryGetValue(project, out var list)) groups[project] = list = [];
            list.Add(c);
        }
        return groups;
    }

    /// <summary>The stack a container belongs to (visible containers) and the compose file the plugin may use for it (null: the stack is not managed).</summary>
    private async Task<(DockerStack Stack, FoundComposeFile? Found)> StackOfContainerAsync(DockerHostContext h, string name, CancellationToken ct)
    {
        var all = await AllRawContainersAsync(h, ct: ct).ConfigureAwait(false);
        var list = SortBy(Visible(all).Select(Map).Where(c => c.Stack == name), c => c.Name);
        var projects = ByProject(all);
        return StackWithContainers(h, name, list, projects.GetValueOrDefault(name) ?? [], await ComposeUnavailableAsync(h).ConfigureAwait(false));
    }

    private static readonly Regex FractionalZ = new(@"(\.\d*)?Z\z", RegexOptions.CultureInvariant);

    /// <summary>The merged logs of a stack's containers (each one's tail), oldest first: <c>GET /stacks/:name/logs</c>.</summary>
    public async Task<StackLogsResponse> StackLogsAsync(string? hostName, string name, int? tail = null, string? since = null, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var count = tail ?? 100;
        if (count < 1 || count > 2000) throw new DockerEngineException(400, "tail must be a whole number from 1 to 2000");
        var all = await AllRawContainersAsync(h, ct: ct).ConfigureAwait(false);
        var containers = SortBy(Visible(all).Select(Map).Where(c => c.Stack == name), c => c.Name);
        if (containers.Count == 0)
        {
            // a stack of a root's folder has no containers and no logs; any other name does not exist
            var known = !ProjectsOf(all).Contains(name) && RootComposeFile(name, ComposeRootsFor(h)) != null;
            if (!known) throw new DockerEngineException(404, $"no such stack: {name}");
            return new StackLogsResponse(h.Name, []);
        }
        var perContainer = await Task.WhenAll(containers.Select(c => LogsAsync(h.Name, c.Id, count, since, true, ct))).ConfigureAwait(false);
        // the engine's times have nine fractional digits; padded, the text compares like the time
        static string Key(string? time) => string.IsNullOrEmpty(time) ? "" : FractionalZ.Replace(time, m => $".{(m.Groups[1].Success ? m.Groups[1].Value[1..] : "").PadRight(9, '0')}Z");
        var merged = perContainer.SelectMany((r, ci) => r.Lines.Select((line, li) => (ci, li, line))).ToList();
        merged.Sort((a, b) =>
        {
            var byTime = string.CompareOrdinal(Key(a.line.Time), Key(b.line.Time));
            return byTime != 0 ? byTime : a.ci != b.ci ? a.ci.CompareTo(b.ci) : a.li.CompareTo(b.li);
        });
        return new StackLogsResponse(h.Name, [.. merged.Select(m => new DockerStackLogLine(containers[m.ci].Name, containers[m.ci].Service, m.line.Stream, m.line.Time, m.line.Text))]);
    }

    // ---- networks (section 14.4) ---------------------------------------------------------------------------------------

    /// <summary>
    /// Connects a container to a network (<c>POST /admin/networks/:id/connect</c>, body <c>{ container, aliases? }</c>) or takes it off
    /// (<c>.../disconnect</c>, body <c>{ container, force? }</c>). The container is resolved like any reference (hidden: 404), a protected
    /// one is 409, a built-in network other than <c>bridge</c> is 409, and, without <c>allowPrivileged</c>, a network of a driver that
    /// reaches the physical network (macvlan, ipvlan, plugins) is refused for a connect, as for a created container.
    /// </summary>
    public async Task<OkResponse> ChangeNetworkAsync(string? hostName, string id, string action, JsonObject? body, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        var evt = $"docker.network.{action}";
        var connect = action == "connect";
        var shown = id.Length > 255 ? id[..255] : id;
        var toward = connect ? "to" : "from";
        await RefusingAsync(caller, hostName, evt, new Target("network", shown), $"{action} a container {toward} network {shown}", P(), AssertWritable).ConfigureAwait(false);
        var containerRef = body?["container"] is JsonValue cv && cv.TryGetValue<string>(out var text) && text.Trim().Length > 0 ? text : null;
        if (containerRef == null) throw new DockerEngineException(400, "container must be a container name or id");
        List<string>? aliases = null;
        if (connect && Has(body, "aliases"))
        {
            var list = body!["aliases"] as JsonArray;
            if (list == null || list.Count > 20 || list.Any(a => a is not JsonValue v || !v.TryGetValue<string>(out var alias) || !AliasName.IsMatch(alias)))
                throw new DockerEngineException(400, "aliases must be a list of up to 20 names (letters, digits, _ . -)");
            aliases = [.. list.Select(a => a!.GetValue<string>())];
        }
        var force = false;
        if (!connect && Has(body, "force"))
        {
            if (body!["force"] is not JsonValue fv || !fv.TryGetValue<bool>(out force)) throw new DockerEngineException(400, "force must be true or false");
        }
        var h = Host(hostName);
        AssertPathName("network", id);
        var raw = await h.Client.JsonAsync("GET", $"/networks/{Uri.EscapeDataString(id)}", null, ct).ConfigureAwait(false) ?? new JsonObject();
        var network = Raw.Str(raw["Name"]);
        var container = Map(ResolveIn(await RawContainersAsync(h, ct: ct).ConfigureAwait(false), containerRef));
        var details = $"{action} container {container.Name} {toward} network {network}";
        var properties = P(("network", network), ("container", container.Name));
        if (aliases is { Count: > 0 }) properties["aliases"] = aliases;
        if (!connect) properties["force"] = force;
        var target = new Target("network", network);
        await RefusingAsync(caller, h.Name, evt, target, details, properties, () =>
        {
            if (DockerShapes.BuiltinNetworks.Contains(network) && network != "bridge") throw new DockerEngineException(409, $"{network} is a built-in network");
            AssertNotProtected(container);
            AssertNotLocked(h.Name, container);
            if (connect && !Settings.AllowPrivileged) RefuseNetworkDriver(network, Raw.Str(raw["Driver"]));
        }).ConfigureAwait(false);
        await AuditedAsync<object?>(caller, h.Name, evt, target, details, properties, async () =>
        {
            object payload = connect
                ? (aliases is { Count: > 0 } ? new { Container = container.Id, EndpointConfig = new { Aliases = aliases } } : new { Container = container.Id })
                : new { Container = container.Id, Force = force };
            await h.Client.RequestAsync("POST", $"/networks/{Raw.Str(raw["Id"])}/{action}", new EngineRequestOptions { Body = payload }, ct).ConfigureAwait(false);
            return null;
        }).ConfigureAwait(false);
        return new OkResponse();
    }

    private static readonly Regex AliasName = new(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,62}\z", RegexOptions.CultureInvariant);
}
