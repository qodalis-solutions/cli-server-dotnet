using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Qodalis.Cli.Plugin.Docker;

// Creating and editing containers (contract section 13), as cli-server-node's service.ts.

public sealed partial class DockerService
{
    public static readonly string[] PullPolicies = ["missing", "always", "never"];

    /// <summary>Whether the compose CLI answers and the roots it works under, with the policy the container form needs (<c>bindMounts</c>, <c>allowPrivileged</c>).</summary>
    public async Task<ComposeInfo> ComposeAsync(string? hostName = null, CancellationToken ct = default)
    {
        var status = await ComposeStatusAsync(hostName, ct).ConfigureAwait(false);
        return status with { BindMounts = BindMounts(), AllowPrivileged = Settings.AllowPrivileged };
    }

    /// <summary>The folders created and edited containers may bind-mount (absolute paths, normalized).</summary>
    public List<string> BindMounts()
    {
        var all = (Settings.BindMounts ?? []).Select(p => DockerContainers.NormalizeHostPath((p ?? "").Trim())).OfType<string>().ToList();
        // an entry that covers the server's data folder would let a container read and rewrite the server's own files: ignored
        var dataDir = Options.ServerDataDir;
        var data = dataDir != null ? DockerContainers.NormalizeHostPath(dataDir) : null;
        var real = dataDir != null ? RealOrText(dataDir) : null;
        return all.Where(root =>
        {
            var covers = (data != null && DockerContainers.IsUnder(data, root)) || (real != null && DockerContainers.IsUnder(real, root));
            if (covers && _ignoredBindMounts.TryAdd(root, true))
                Logger?.LogWarning("docker: the bindMounts entry {Root} covers the server's data folder and is ignored", root);
            return !covers;
        }).ToList();
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _ignoredBindMounts = new();

    /// <summary>The real path of a path that exists, else the path normalized as text.</summary>
    private static string RealOrText(string path) => DockerCompose.RealPath(path) ?? DockerContainers.NormalizeHostPath(path) ?? path;

    /// <summary>A new private folder (0700) for the compose files of one check or <c>up</c>: <c>&lt;dataDir&gt;/tmp/c-&lt;random&gt;</c>, never the system temporary folder.</summary>
    private string MakePrivateDir()
    {
        // without a data folder (library use) a fresh 0700 folder straight under the system temporary folder, which only this user can open
        if (string.IsNullOrEmpty(Options.DataDir))
        {
            var fresh = Directory.CreateTempSubdirectory("qcli-docker-");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fresh.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return fresh.FullName;
        }
        var root = Path.Combine(Options.DataDir, "tmp");
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            // the owner is read through libc stat (DockerUnixStat); where that is unavailable the check is skipped
            if (DockerUnixStat.CurrentUid() is { } me && DockerUnixStat.Stat(root) is { IsDirectory: true } stat && stat.Uid != me)
                throw new DockerEngineException(500, $"the private folder {root} is not owned by the server's user");
        }
        string dir;
        do dir = Path.Combine(root, "c-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant());
        while (Directory.Exists(dir));
        var info = Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return info.FullName;
    }

    private static string ImagePath(string reference) =>
        $"/images/{string.Join('/', reference.Split('/').Select(Uri.EscapeDataString))}/json";

    /// <summary>The image's <c>Config</c> (its defaults), or null when the host has no such image.</summary>
    private static async Task<JsonNode?> ImageConfigAsync(DockerHostContext h, string reference, CancellationToken ct = default)
    {
        try
        {
            var image = await h.Client.JsonAsync("GET", ImagePath(reference), null, ct).ConfigureAwait(false);
            return image?["Config"] ?? new JsonObject();
        }
        catch (DockerEngineException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    /// <summary>The spec of a container from its inspect answer (image defaults left out).</summary>
    private static async Task<ContainerSpec> SpecOfAsync(DockerHostContext h, JsonNode inspect, CancellationToken ct = default) =>
        DockerContainers.SpecFromInspect(inspect, Raw.Truthy(inspect["Image"]) ? await ImageConfigAsync(h, Raw.Str(inspect["Image"]), ct).ConfigureAwait(false) : null);

    /// <summary><c>GET /admin/containers/:id/spec</c>: the container's configuration as a spec, secret-like env values masked.</summary>
    public async Task<ContainerSpecResponse> ContainerSpecAsync(string? hostName, string? reference, CancellationToken ct = default)
    {
        var h = Host(hostName);
        var container = Map(await ResolveAsync(h, reference, ct).ConfigureAwait(false));
        var inspect = await InspectAsync(h, container.Id, ct).ConfigureAwait(false);
        var spec = DockerContainers.MaskSpec(await SpecOfAsync(h, inspect, ct).ConfigureAwait(false));
        (DockerStack Stack, FoundComposeFile? Found)? belongs = container.Stack != null ? await StackOfContainerAsync(h, container.Stack, ct).ConfigureAwait(false) : null;
        string? reason = null, warning = null;
        if (container.Protected) reason = $"container {container.Name} is protected";
        else if (belongs?.Found != null) reason = $"container {container.Name} belongs to stack {container.Stack}; edit the stack";
        else if (belongs != null) warning = UnmanagedWarning(container.Name, container.Stack!);
        return new ContainerSpecResponse(h.Name, spec.ToJson(), container.Stack, belongs?.Stack.Editable, reason == null, reason, warning);
    }

    /// <summary>Pulls as asked (<c>missing</c>: only when the host does not have it; <c>never</c> fails without it).</summary>
    private async Task EnsureImageAsync(DockerHostContext h, string image, string pull, Action<Action<DockerOperation>> update)
    {
        var reference = DockerShapes.NormalizeImageRef(image).Ref;
        if (pull != "always")
        {
            if (await ImageConfigAsync(h, reference).ConfigureAwait(false) != null) return;
            if (pull == "never") throw new Exception($"image {reference} is not on host {h.Name}");
        }
        update(o => o.Message = $"pulling {reference}");
        await PullIntoAsync(h, reference, patch =>
        {
            var probe = new DockerOperation();
            patch(probe);
            if (probe.Progress != null) update(o => o.Progress = probe.Progress);
        }).ConfigureAwait(false);
        update(o => o.Progress = null);
    }

    private static async Task ConnectNetworksAsync(DockerHostContext h, string id, IEnumerable<NetworkSpec>? networks)
    {
        foreach (var n in networks ?? [])
            await h.Client.RequestAsync("POST", $"/networks/{Uri.EscapeDataString(n.Name)}/connect", new EngineRequestOptions { Body = DockerContainers.ConnectBody(id, n) }).ConfigureAwait(false);
    }

    private static string PullPolicy(JsonNode? value)
    {
        if (value == null) return "missing";
        if (value is JsonValue v && v.TryGetValue<string>(out var s) && PullPolicies.Contains(s)) return s;
        throw new DockerEngineException(400, "pull must be missing, always or never");
    }

    /// <summary>The rules of section 13 that need the host: settings, hidden or protected names, name conflicts, unknown networks.</summary>
    private async Task CheckSpecRulesAsync(DockerHostContext h, ContainerSpec spec, ContainerSpec? current, string? otherThan, Func<Action, Task> refuse)
    {
        var settings = Settings;
        await refuse(() =>
        {
            DockerContainers.CheckBindMounts(spec, BindMounts(), current);
            DockerContainers.CheckPrivileged(spec, settings.AllowPrivileged, current);
        }).ConfigureAwait(false);
        var labels = spec.Labels ?? [];
        await refuse(() =>
        {
            if (IsHidden(spec.Name ?? "", labels) || IsProtected(spec.Name ?? "", labels))
                throw new DockerEngineException(409, $"container {spec.Name ?? spec.Image} would be hidden or protected");
        }).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(spec.Name))
        {
            var clash = (await AllRawContainersAsync(h).ConfigureAwait(false)).FirstOrDefault(c => DockerShapes.ContainerName(c) == spec.Name && Raw.Str(c["Id"]) != otherThan);
            if (clash != null) throw new DockerEngineException(409, $"a container named {spec.Name} already exists");
        }
        await CheckContainerModesAsync(h, spec, current, refuse).ConfigureAwait(false);
        await CheckVolumesAsync(h, spec, current, otherThan, refuse).ConfigureAwait(false);
        var plan = DockerContainers.NetworkPlan(spec);
        var wanted = (spec.Networks ?? []).Select(n => n.Name).ToList();
        if (plan.Mode != null && (spec.Networks?.Count ?? 0) == 0 && plan.Mode is not ("bridge" or "default" or "host" or "none") && !plan.Mode.StartsWith("container:", StringComparison.Ordinal))
            wanted.Add(plan.Mode);
        if (wanted.Count > 0)
        {
            var known = new HashSet<string>();
            var hostIds = new HashSet<string>();
            var engineNetworks = Arr(await h.Client.JsonAsync("GET", "/networks").ConfigureAwait(false));
            foreach (var n in engineNetworks)
            {
                known.Add(Raw.Str(n["Name"]));
                known.Add(Raw.Str(n["Id"]));
                // the host network by its id is the host network
                if (Raw.Str(n["Driver"]) == "host" || Raw.Str(n["Name"]) == "host")
                {
                    hostIds.Add(Raw.Str(n["Name"]));
                    hostIds.Add(Raw.Str(n["Id"]));
                }
            }
            var missing = wanted.FirstOrDefault(n => !known.Contains(n) && n is not ("bridge" or "host" or "none"));
            if (missing != null) throw new DockerEngineException(404, $"no such network: {missing}");
            bool Had(string n) => (current?.Networks ?? []).Any(x => x.Name == n) || current?.NetworkMode == n;
            var added = wanted.FirstOrDefault(n => hostIds.Contains(n) && !Had(n));
            if (added != null && !settings.AllowPrivileged)
                await refuse(() => throw new DockerEngineException(400, "networkMode needs the allowPrivileged setting")).ConfigureAwait(false);
            // a network of another driver than bridge or overlay (macvlan, ipvlan, plugins) reaches the physical network
            if (!settings.AllowPrivileged)
            {
                foreach (var n in wanted)
                {
                    if (Had(n)) continue;
                    var found = engineNetworks.FirstOrDefault(x => Raw.Str(x["Name"]) == n || Raw.Str(x["Id"]) == n);
                    if (found != null) await refuse(() => RefuseNetworkDriver(n, Raw.Str(found["Driver"]))).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The driver of an engine network by name or id (null when there is none).</summary>
    private async Task<string?> NetworkDriverAsync(DockerHostContext h, string reference)
    {
        var networks = Arr(await h.Client.JsonAsync("GET", "/networks").ConfigureAwait(false));
        var found = networks.FirstOrDefault(n => Raw.Str(n["Name"]) == reference || Raw.Str(n["Id"]) == reference)
            ?? networks.FirstOrDefault(n => Raw.Str(n["Id"]).StartsWith(reference, StringComparison.Ordinal) && reference.Length >= 12);
        return found == null ? null : Raw.Str(found["Driver"]);
    }

    /// <summary>400 <c>network &lt;name&gt;: driver &lt;driver&gt; needs the allowPrivileged setting</c> unless the driver is <c>bridge</c> or <c>overlay</c> (the built-in <c>none</c> network is free).</summary>
    private static void RefuseNetworkDriver(string name, string driver)
    {
        if (name == "none" || driver is "bridge" or "overlay") return;
        throw new DockerEngineException(400, $"network {name}: driver {(driver.Length == 0 ? "unknown" : driver)} needs the allowPrivileged setting");
    }

    /// <summary><c>container:&lt;x&gt;</c>: resolved like a container reference (404 hidden or unknown, 409 protected); a target that (directly or down its <c>container:</c> chain) is privileged or on a host namespace needs <c>allowPrivileged</c>.</summary>
    private async Task CheckContainerModeAsync(DockerHostContext h, string field, string reference, string prefix = "")
    {
        var target = Map(ResolveIn(await RawContainersAsync(h).ConfigureAwait(false), reference));
        AssertNotProtected(target);
        if (Settings.AllowPrivileged) return;
        if (await ChainHasPowerAsync(h, field, target.Id).ConfigureAwait(false))
            throw new DockerEngineException(400, $"{prefix}{field} needs the allowPrivileged setting");
    }

    /// <summary>
    /// Follows <c>container:&lt;y&gt;</c> modes of the same kind from a container (at most 5 steps) and tells whether any container on the way
    /// is privileged or uses a host namespace: the last target's powers count as the container's own. A longer chain counts as powerful.
    /// </summary>
    private async Task<bool> ChainHasPowerAsync(DockerHostContext h, string field, string firstId)
    {
        var key = field switch
        {
            "pidMode" or "pid" => "PidMode",
            "ipcMode" or "ipc" => "IpcMode",
            _ => "NetworkMode",
        };
        string? id = firstId;
        for (var step = 0; step < 5 && id != null; step++)
        {
            var inspect = await InspectAsync(h, id, default).ConfigureAwait(false);
            if (DockerContainers.UsesHostPower(inspect)) return true;
            var next = DockerContainers.ContainerModeRef(inspect["HostConfig"]?[key] is JsonValue kv && kv.TryGetValue<string>(out var modeText) ? modeText : null);
            if (next == null) return false;
            try
            {
                id = Raw.Str(ResolveIn(await AllRawContainersAsync(h).ConfigureAwait(false), next)["Id"]);
            }
            catch (DockerEngineException)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Whether a container's current spec has powers <c>allowPrivileged</c> gates, directly or through a <c>container:</c> target.</summary>
    private async Task<bool> CurrentHasGatedPowersAsync(DockerHostContext h, ContainerSpec current, JsonNode? inspect)
    {
        if (DockerContainers.PrivilegedFields(current).Count > 0 || DockerContainers.HasGatedPowers(inspect)) return true;
        // a bind mount `bindMounts` would not allow is a power too
        if (DockerContainers.HasBindOutside(inspect, BindMounts())) return true;
        foreach (var (field, mode) in new[] { ("networkMode", current.NetworkMode), ("pidMode", current.PidMode), ("ipcMode", current.IpcMode) })
        {
            var reference = DockerContainers.ContainerModeRef(mode);
            if (reference == null) continue;
            string id;
            try
            {
                id = Raw.Str(ResolveIn(await AllRawContainersAsync(h).ConfigureAwait(false), reference)["Id"]);
            }
            catch (DockerEngineException)
            {
                continue;
            }
            if (await ChainHasPowerAsync(h, field, id).ConfigureAwait(false)) return true;
        }
        return false;
    }

    private async Task CheckContainerModesAsync(DockerHostContext h, ContainerSpec spec, ContainerSpec? current, Func<Action, Task> refuse)
    {
        foreach (var (field, mode, had) in new[] { ("networkMode", spec.NetworkMode, current?.NetworkMode), ("pidMode", spec.PidMode, current?.PidMode), ("ipcMode", spec.IpcMode, current?.IpcMode) })
        {
            var reference = DockerContainers.ContainerModeRef(mode);
            // a mode the container already has is kept
            if (reference == null || had == mode) continue;
            try
            {
                await CheckContainerModeAsync(h, field, reference).ConfigureAwait(false);
            }
            catch (DockerEngineException err) when (err.Status != 404)
            {
                await refuse(() => throw err).ConfigureAwait(false);
                throw;
            }
        }
    }

    /// <summary>A volume used by a hidden container is 404 <c>no such volume</c>; one used by a protected container may only be mounted read-only.</summary>
    private void CheckVolumeUse(List<JsonNode> all, string source, bool readOnly, string? exceptId = null)
    {
        var users = all.Where(c => Raw.Str(c["Id"]) != exceptId && Raw.Items(c["Mounts"]).Any(m => Raw.Str(m?["Type"]) == "volume" && Raw.Str(m?["Name"]) == source)).ToList();
        if (users.Any(IsHiddenRaw)) throw new DockerEngineException(404, $"no such volume: {source}");
        var guarded = users.FirstOrDefault(IsProtectedRaw);
        if (guarded != null && !readOnly) throw new DockerEngineException(409, $"volume {source} belongs to protected container {DockerShapes.ContainerName(guarded)}");
    }

    private async Task CheckVolumesAsync(DockerHostContext h, ContainerSpec spec, ContainerSpec? current, string? ownId, Func<Action, Task> refuse)
    {
        var wanted = (spec.Mounts ?? []).Where(m => m.Type == "volume" && !string.IsNullOrEmpty(m.Source)).ToList();
        if (wanted.Count == 0) return;
        var all = await AllRawContainersAsync(h).ConfigureAwait(false);
        foreach (var m in wanted)
        {
            // a mount the container already has (not widened to read-write) is kept
            if ((current?.Mounts ?? []).Any(x => x.Type == "volume" && x.Source == m.Source && x.Destination == m.Destination && (m.ReadOnly == true || x.ReadOnly != true))) continue;
            try
            {
                CheckVolumeUse(all, m.Source!, m.ReadOnly == true, ownId);
            }
            catch (DockerEngineException err) when (err.Status != 404)
            {
                await refuse(() => throw err).ConfigureAwait(false);
                throw;
            }
        }
    }

    private static string SpecName(JsonNode? raw)
    {
        var spec = raw as JsonObject;
        if (spec?["name"] is JsonValue n && n.TryGetValue<string>(out var name) && name.Length > 0) return name;
        if (spec?["image"] is JsonValue i && i.TryGetValue<string>(out var image)) return image;
        return "(unnamed)";
    }

    /// <summary><c>POST /admin/containers</c>: creates (and starts) a container in the background; the operation (202).</summary>
    public async Task<DockerOperation> CreateContainerAsync(string? hostName, JsonObject? body, DockerCaller? caller = null, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.container.create";
        var input = body ?? [];
        var shown = SpecName(input["spec"]);
        await RefusingAsync(caller, hostName, evt, new Target("container", shown), $"create container {shown}", P(), AssertWritable).ConfigureAwait(false);
        var spec = DockerContainers.ResolveMasked(DockerContainers.Validate(input["spec"]), []); // nothing to keep on a create: NAME=•••••• is 400
        if (input.ContainsKey("start") && !(input["start"] is JsonValue sv && sv.TryGetValue<bool>(out _))) throw new DockerEngineException(400, "start must be true or false");
        var start = !(input["start"] is JsonValue st && st.TryGetValue<bool>(out var startValue) && !startValue);
        var pull = PullPolicy(input["pull"]);
        var h = Host(hostName);
        var label = spec.Name ?? spec.Image;
        Task Refuse(Action check) => RefusingAsync(caller, h.Name, evt, new Target("container", label), $"create container {label}", P(("image", spec.Image), ("recreated", false)), check);
        await CheckSpecRulesAsync(h, spec, null, null, Refuse).ConfigureAwait(false);
        var target = new Target("container", label);
        var names = spec.Name != null ? new[] { $"{h.Name}/{spec.Name}" } : null;
        return StartOperation("container-create", $"Create {label}", h.Name, caller, async update =>
        {
            var nameLock = Lock(h.Name, string.IsNullOrEmpty(spec.Name) ? [] : [spec.Name]);
            try
            {
                return await AuditedAsync(caller, h.Name, evt, target, $"create container {label}", P(("image", spec.Image), ("recreated", false)), async () =>
            {
                var mapped = DockerContainers.MapSpec(spec);
                await EnsureImageAsync(h, spec.Image, pull, update).ConfigureAwait(false);
                update(o => o.Message = spec.Name != null ? $"creating {spec.Name}" : "creating the container");
                var created = await h.Client.JsonAsync("POST", "/containers/create", new EngineRequestOptions
                {
                    Query = Q(("name", mapped.Name), ("platform", mapped.Platform)), Body = DockerContainers.CreateBody(mapped), Timeout = TimeSpan.FromSeconds(60),
                }).ConfigureAwait(false);
                var made = await RefreshedAsync(h, Raw.Str(created?["Id"]), default).ConfigureAwait(false);
                nameLock.Add($"#{made.Id}", made.Name);
                target.Name = made.Name;
                try
                {
                    await ConnectNetworksAsync(h, made.Id, mapped.ExtraNetworks).ConfigureAwait(false);
                }
                catch
                {
                    try
                    {
                        await h.Client.RequestAsync("DELETE", $"/containers/{made.Id}", new EngineRequestOptions { Query = Q(("force", 1), ("v", 0)) }).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // the connect error is the one to report
                    }
                    throw;
                }
                update(o => o.Result = new OperationResult(made));
                if (start)
                {
                    update(o => o.Message = $"starting {made.Name}");
                    await RunActionAsync(h, made.Id, "start", default).ConfigureAwait(false);
                    var started = await RefreshedAsync(h, made.Id, default).ConfigureAwait(false);
                    update(o => o.Result = new OperationResult(started));
                }
                return (string?)$"created {made.Name}";
            }).ConfigureAwait(false);
            }
            finally
            {
                nameLock.Release();
            }
        }, null, names);
    }

    /// <summary>
    /// <c>PUT /admin/containers/:id</c>: an in-place update of the few settings the engine can change, else a recreate; the
    /// operation (202). <paramref name="inPlaceOnly"/> (the <c>docker update</c> command) refuses a change that needs a recreate.
    /// </summary>
    public async Task<DockerOperation> UpdateContainerAsync(string? hostName, string? reference, JsonObject? body, DockerCaller? caller = null, bool inPlaceOnly = false, CancellationToken ct = default)
    {
        caller ??= new DockerCaller();
        const string evt = "docker.container.update";
        var input = body ?? [];
        var asked = reference ?? "";
        await RefusingAsync(caller, hostName, evt, new Target("container", asked), $"update container {asked}", P(), AssertWritable).ConfigureAwait(false);
        var submitted = DockerContainers.Validate(input["spec"]);
        var pull = PullPolicy(input["pull"]);
        var h = Host(hostName);
        var container = Map(await ResolveAsync(h, reference, ct).ConfigureAwait(false));
        // a container of a stack whose compose file the plugin manages is changed through the stack; any other is edited like a standalone one
        var managed = container.Stack != null && !container.Protected && (await StackOfContainerAsync(h, container.Stack, ct).ConfigureAwait(false)).Found != null;
        await RefusingAsync(caller, h.Name, evt, new Target("container", container.Name), $"update container {container.Name}", P(("image", submitted.Image), ("recreated", false)), () =>
        {
            AssertNotProtected(container);
            if (managed) throw new DockerEngineException(409, $"container {container.Name} belongs to stack {container.Stack}; edit the stack");
            AssertNotLocked(h.Name, container);
        }).ConfigureAwait(false);
        var inspect = await InspectAsync(h, container.Id, ct).ConfigureAwait(false);
        var current = await SpecOfAsync(h, inspect, ct).ConfigureAwait(false);
        var named = submitted.Clone();
        named.Name ??= container.Name;
        var spec = DockerContainers.ResolveMasked(named, Raw.Items(inspect["Config"]?["Env"]).Select(e => Raw.Str(e)).ToList());
        Task Refuse(Action check) => RefusingAsync(caller, h.Name, evt, new Target("container", container.Name), $"update container {container.Name}", P(("image", submitted.Image), ("recreated", false)), check);
        await CheckSpecRulesAsync(h, spec, current, container.Id, Refuse).ConfigureAwait(false);
        var changed = DockerContainers.ChangedFields(spec, current);
        var inPlace = changed.All(DockerContainers.InPlaceFields.Contains) && !DockerContainers.RemovesLimit(spec, current) && !(changed.Count == 0 && pull == "always");
        if (!inPlace && inspect["HostConfig"]?["AutoRemove"] is JsonValue autoRemove && autoRemove.TryGetValue<bool>(out var removesItself) && removesItself)
            await Refuse(() => throw new DockerEngineException(409, $"container {container.Name} removes itself when stopped (autoRemove); it cannot be recreated")).ConfigureAwait(false);
        if (inPlaceOnly && !inPlace) throw new DockerEngineException(400, "the change cannot be applied in place (the engine cannot remove a limit; edit the container to recreate it)");
        // a container with powers over the host (its own, or through a `container:` target) keeps them: any edit that recreates it needs the setting; in-place updates do not
        if (!inPlace && !Settings.AllowPrivileged && await CurrentHasGatedPowersAsync(h, current, inspect).ConfigureAwait(false))
        {
            var field = changed.FirstOrDefault(k => !DockerContainers.InPlaceFields.Contains(k)) ?? "image";
            await Refuse(() => throw new DockerEngineException(400, $"{field} needs the allowPrivileged setting")).ConfigureAwait(false);
        }
        var finalName = spec.Name!;
        var target = new Target("container", container.Name);
        var names = new[] { $"{h.Name}/{container.Name}", $"{h.Name}/{finalName}" }.Distinct().ToList();
        return StartOperation("container-update", $"Update {container.Name}", h.Name, caller, async update =>
        {
            var nameLock = Lock(h.Name, [container.Name, finalName, $"#{container.Id}"]);
            try
            {
                return await AuditedAsync(caller, h.Name, evt, target, $"update container {container.Name}", P(("image", spec.Image), ("recreated", !inPlace)), async () =>
            {
                if (inPlace)
                {
                    var patch = DockerContainers.UpdateBody(spec, current);
                    if (patch.Count > 0)
                        await h.Client.RequestAsync("POST", $"/containers/{container.Id}/update", new EngineRequestOptions { Body = patch, Timeout = TimeSpan.FromSeconds(60) }).ConfigureAwait(false);
                    var refreshed = await RefreshedAsync(h, container.Id, default).ConfigureAwait(false);
                    update(o => o.Result = new OperationResult(refreshed));
                    return (string?)"updated in place";
                }
                return await RecreateAsync(h, container, inspect, spec, pull, update, nameLock).ConfigureAwait(false);
            }).ConfigureAwait(false);
            }
            finally
            {
                nameLock.Release();
            }
        }, null, names);
    }

    /// <summary>Recreates a container under its name (or a new one) from its own configuration with the spec's fields applied; the old one is put back on a failure.</summary>
    private async Task<string?> RecreateAsync(DockerHostContext h, DockerContainer old, JsonNode inspect, ContainerSpec spec, string pull, Action<Action<DockerOperation>> update, NameLock nameLock)
    {
        var finalName = spec.Name!;
        var hex = (Options.Suffix ?? (() => Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()))();
        var nextName = $"{finalName}-next-{hex}";
        var oldName = $"{old.Name}-old-{hex}";
        var wasRunning = IsLive(old.State);
        var wasPaused = old.State == "paused";
        nameLock.Add(nextName, oldName);
        var mapped = DockerContainers.MapSpec(spec);
        await EnsureImageAsync(h, spec.Image, pull, update).ConfigureAwait(false);
        update(o => o.Message = $"creating {finalName}");
        var created = await h.Client.JsonAsync("POST", "/containers/create", new EngineRequestOptions
        {
            Query = Q(("name", nextName)), Body = DockerContainers.RecreateBody(inspect, mapped), Timeout = TimeSpan.FromSeconds(60),
        }).ConfigureAwait(false);
        var newId = Raw.Str(created?["Id"]);
        nameLock.Add($"#{newId}");
        var stopped = false;
        var renamedOld = false;
        Task Rename(string id, string name) => h.Client.RequestAsync("POST", $"/containers/{id}/rename", new EngineRequestOptions { Query = Q(("name", name)) });
        try
        {
            await ConnectNetworksAsync(h, newId, mapped.ExtraNetworks).ConfigureAwait(false);
            if (wasRunning)
            {
                update(o => o.Message = $"stopping {old.Name}");
                if (old.State == "paused") await RunActionAsync(h, old.Id, "unpause", default).ConfigureAwait(false);
                await RunActionAsync(h, old.Id, "stop", default).ConfigureAwait(false);
                stopped = true;
            }
            await Rename(old.Id, oldName).ConfigureAwait(false);
            renamedOld = true;
            await Rename(newId, finalName).ConfigureAwait(false);
            if (wasRunning)
            {
                update(o => o.Message = $"starting {finalName}");
                await RunActionAsync(h, newId, "start", default).ConfigureAwait(false);
                if (wasPaused) await h.Client.RequestAsync("POST", $"/containers/{newId}/pause").ConfigureAwait(false);
            }
            // reading the new container back is part of the swap: a failure here puts the old one back
            var made = await RefreshedAsync(h, newId, default).ConfigureAwait(false);
            update(o => o.Result = new OperationResult(made));
        }
        catch (Exception err)
        {
            var failures = new List<string>();
            async Task Attempt(Func<Task> step)
            {
                try
                {
                    await step().ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    failures.Add(Message(e));
                }
            }
            await Attempt(() => h.Client.RequestAsync("DELETE", $"/containers/{newId}", new EngineRequestOptions { Query = Q(("force", 1), ("v", 0)) })).ConfigureAwait(false);
            if (renamedOld) await Attempt(() => Rename(old.Id, old.Name)).ConfigureAwait(false);
            if (stopped) await Attempt(() => RunActionAsync(h, old.Id, "start", default)).ConfigureAwait(false);
            if (stopped && wasPaused) await Attempt(() => h.Client.RequestAsync("POST", $"/containers/{old.Id}/pause")).ConfigureAwait(false);
            await Attempt(async () =>
            {
                var back = await RefreshedAsync(h, old.Id, default).ConfigureAwait(false);
                update(o => o.Result = new OperationResult(back));
            }).ConfigureAwait(false);
            if (!stopped && !renamedOld) throw;
            throw new Exception(failures.Count > 0 ? $"{Message(err)}; restoring the old container failed: {string.Join("; ", failures)}" : $"{Message(err)}; the old container was restored");
        }
        update(o => o.Message = "removing the old container");
        try
        {
            await h.Client.RequestAsync("DELETE", $"/containers/{old.Id}", new EngineRequestOptions { Query = Q(("force", 0), ("v", 0)) }).ConfigureAwait(false);
        }
        catch (Exception err)
        {
            throw new Exception($"{Message(err)}; the old container remains as {oldName}");
        }
        return $"recreated {finalName}";
    }
}
