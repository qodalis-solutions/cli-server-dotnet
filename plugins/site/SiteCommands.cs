using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Models;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The <c>site</c> terminal command: everything the Console does to a site, from the terminal (output v2). The commands call <see cref="SiteService"/> as the routes do, with the calling user, so the permissions, the
/// validation and the errors are the routes' (a refusal is one <c>Error:</c> line and the exit code 1). A site is named by its id, name or address; a page by its id or <c>&lt;site&gt;:&lt;path&gt;</c>.
/// The groups live in <c>SiteCommands.*.cs</c>: <c>site sites|pages|parts|menus|media|forms|data|theme|themes|publish|versions|redirects|export|flows</c>, plus <c>site info</c> and <c>site stats</c>.
/// This server never renders, so what publishes or previews answers where to do it (<c>render_on_client</c>).
/// </summary>
public sealed class SiteCommands : CliCommandProcessor, ICliOutputCommandProcessor
{
    public SiteCommands(SiteService service, IServiceProvider services)
    {
        var b = new SiteCommandBuilder(service, services);
        Module = "site";
        Icon = "🌐";
        AcceptsRawInput = true;
        Documentation = "Everything the Console does to a site, from the terminal: sites, pages, parts, menus, media, forms, data, texts, theme, publishing, versions and redirects. The same permissions as the API: site:read, site:edit, site:publish, " +
                        "site:design, site:forms, site:admin. A site is named by its id, name or address, a page by its id or <site>:<path>. Lists are paged (--page n --size n, or --skip n --take n) and print JSON with --json. " +
                        "This server does not render sites: publish from the Console or with `site-engine publish`.";
        Examples = [new CliCommandExample("site pages list shop", "A site is named by its id, name or address")];
        Processors =
        [
            .. b.InfoCommands(), b.SitesGroup(), b.PagesGroup(), b.PartsGroup(), b.MenusGroup(), b.MediaGroup(), b.FormsGroup(), b.DataGroup(), b.TextsGroup(), b.ScriptsGroup(), b.MaintenanceCommand(), b.ThemeGroup(), b.ThemesGroup(), b.BlocksGroup(), b.PublishCommand(), b.VersionsGroup(), b.RedirectsGroup(), b.ExportCommand(), b.FlowsGroup(), b.ActionsGroup(), b.AutomationsGroup(),
        ];
        SiteCommandMarks.Apply(this);
    }

    public override string Command { get; set; } = "site";
    public override string Description { get; set; } = "Site builder: sites, pages, parts, menus, media, forms, data, texts, theme, publishing, versions and redirects";

    public Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        output.Text("Everything the Console does to a site; a site is named by its id, name or address. `site <group>` lists a group, `help site <group>` shows its commands.");
        output.Table(Processors!.Select(p => (object)new object?[] { p.Command, p.Description }).ToList(), [Col.Code("Command"), Col.Text("What it does")]);
        return Task.FromResult(0);
    }
}

/// <summary>The words and flags of one command line: the service, the output, the caller, the targets and the <c>key=value</c> pairs.</summary>
internal sealed class SiteCtx
{
    private static readonly Regex KeyName = new("^[A-Za-z][A-Za-z0-9.-]*\\z", RegexOptions.Compiled);
    internal static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    /// <summary>An id of the plugin (a ULID): a target that looks like one is taken as an id.</summary>
    internal static readonly Regex IdLike = new("^[0-9A-Z]{26}\\z", RegexOptions.Compiled);

    public required SiteService Service { get; init; }
    public required ICliOutput Out { get; init; }
    public required CliProcessCommand Command { get; init; }
    public required SiteCaller Caller { get; init; }
    public CancellationToken Ct { get; init; }

    /// <summary>The words that are not <c>key=value</c> pairs: the targets and other values.</summary>
    public List<string> Plain { get; } = [];

    /// <summary>The <c>key=value</c> words, in order.</summary>
    public List<(string Key, string Value)> Pairs { get; } = [];

    /// <summary><c>--json</c> was given as a flag (an output command).</summary>
    public bool WantsJson { get; private set; }

    /// <summary><c>--yes</c> or <c>-y</c>.</summary>
    public bool Yes { get; private set; }

    public static SiteCtx Make(SiteService service, ICliOutput output, CliProcessCommand command, SiteCaller caller, bool structuredInput, CancellationToken ct)
    {
        var c = new SiteCtx { Service = service, Out = output, Command = command, Caller = caller, Ct = ct };
        foreach (var word in QdValueHelpers.GetPositionals(command))
        {
            var eq = word.IndexOf('=');
            if (eq > 0 && KeyName.IsMatch(word[..eq])) c.Pairs.Add((word[..eq], word[(eq + 1)..]));
            else c.Plain.Add(word);
        }
        var json = c.Raw("json");
        // `--json` takes the next word as its value in some parsers: for an output command that word was a target
        if (!structuredInput && json is string text && text != "true" && c.Plain.Count == 0) c.Plain.Add(text);
        c.WantsJson = !structuredInput && json != null && json is not false && json is not "false";
        var yes = c.Raw("yes") ?? c.Raw("y");
        c.Yes = yes is true or "true";
        // `--yes <word>`: a parser that takes the next word as the value of a flag
        if (yes is string word2 && word2 is not ("true" or "false"))
        {
            c.Yes = true;
            c.Plain.Insert(0, word2);
        }
        return c;
    }

    /// <summary>The argument as a bool or a string (a JSON value is read as what it holds); null when absent.</summary>
    public object? Raw(string name)
    {
        if (!Command.Args.TryGetValue(name, out var v) || v == null) return null;
        return v switch
        {
            JsonElement { ValueKind: JsonValueKind.True } => true,
            JsonElement { ValueKind: JsonValueKind.False } => false,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonElement { ValueKind: JsonValueKind.Number } e => e.GetRawText(),
            JsonElement => null,
            bool b => b,
            string s => s,
            _ => v.ToString(),
        };
    }

    /// <summary>A flag's text value; null when absent or given as a bare flag.</summary>
    public string? Arg(string name) => Raw(name) as string is { } s && s is not ("true" or "false") ? s : null;

    public bool Flag(string name) => Raw(name) is true or "true";

    /// <summary>The target word at <paramref name="index"/>; the usage text when it is missing.</summary>
    public string Need(int index, string usage) => index < Plain.Count && Plain[index] != "" ? Plain[index] : throw Usage(usage);

    public static SiteException Usage(string usage) => new($"usage: {usage}", 400, null, "usage");

    /// <summary><c>--yes</c> guard: false (and a note) when the command was not told to go ahead.</summary>
    public bool Confirmed(string what)
    {
        if (Yes) return true;
        Out.Warning($"Would {what}. Nothing was changed: run it again with --yes.");
        return false;
    }

    public void PrintJson(JsonNode? value) => Out.Text(value?.ToJsonString(Pretty) ?? "null");

    // ------------------------------------------------------------------ paging and lists

    /// <summary>The page the command asks for (<c>--page/--size</c>, else <c>--skip/--take</c>, 20 by default, at most 100) and the service's query for it.</summary>
    public (QdPageRequest Page, Dictionary<string, string?> Query) Paging()
    {
        var size = Arg("size");
        var pageNumber = Arg("page");
        if (size != null || pageNumber != null)
        {
            var take = size == null ? 20 : int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var t) ? t : 0;
            var n = pageNumber == null ? 1 : int.TryParse(pageNumber, NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 0;
            if (take is < 1 or > 100) throw new SiteException("size must be a whole number from 1 to 100", 400, "size");
            if (n < 1) throw new SiteException("page must be a whole number of at least 1", 400, "page");
            return (new QdPageRequest((n - 1) * take, take), PageQuery(n, take));
        }
        var page = QdPaging.From(Command, 20);
        var rows = Math.Min(page.Take, 100);
        return (new QdPageRequest(page.Skip, rows), PageQuery(page.Skip / rows + 1, rows));
    }

    private static Dictionary<string, string?> PageQuery(int page, int size) => new() { ["page"] = page.ToString(CultureInfo.InvariantCulture), ["size"] = size.ToString(CultureInfo.InvariantCulture) };

    /// <summary>The paging query with the text filters the command was given (<c>--q</c> and the like).</summary>
    public Dictionary<string, string?> Query(params string[] filters)
    {
        var query = Paging().Query;
        foreach (var name in filters)
            if (Arg(name) is { Length: > 0 } value) query[name] = value;
        return query;
    }

    /// <summary>Writes a paged list as a table (or the route's JSON with <c>--json</c>, or the empty message).</summary>
    public int List(JsonObject result, string empty, IReadOnlyList<CliColumn> columns, Func<JsonObject, object?[]> row, Func<object?[], string?>? rowCommand = null)
    {
        var (page, _) = Paging();
        var items = (result["items"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        if (WantsJson)
        {
            PrintJson(new JsonObject { ["items"] = result["items"]?.DeepClone(), ["total"] = result["total"]?.DeepClone() });
            return 0;
        }
        if (items.Count == 0)
        {
            Out.Info(empty);
            return 0;
        }
        Out.Table(items.Select(row).Cast<object>().ToList(), columns, new CliTableOptions { Total = result["total"]?.GetValue<int>() ?? items.Count, Page = page, RowCommand = rowCommand == null ? null : r => rowCommand((object?[])r) });
        return 0;
    }

    /// <summary>Every item of a paged list (the lists answer at most 100 a page).</summary>
    public static async Task<List<JsonObject>> AllPages(Func<Dictionary<string, string?>, Task<JsonObject>> read)
    {
        var all = new List<JsonObject>();
        for (var page = 1; page < 1000; page++)
        {
            var result = await read(PageQuery(page, 100));
            var items = (result["items"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
            all.AddRange(items);
            if (all.Count >= (result["total"]?.GetValue<int>() ?? 0) || items.Count == 0) break;
        }
        return all;
    }

    // ------------------------------------------------------------------ targets

    private static string Candidates(IEnumerable<JsonObject> list, Func<JsonObject, string> label) => string.Join("; ", list.Select(label));

    /// <summary>A site by id, name or address (path prefix, host, base URL); several matches are an error that lists them.</summary>
    public async Task<JsonObject> ResolveSite(string reference)
    {
        var sites = await AllPages(q => Service.ListSitesAsync(q));
        if (sites.FirstOrDefault(s => Str(s["id"]) == reference) is { } byId) return byId;
        List<JsonObject>[] tiers =
        [
            [.. sites.Where(s => Str(s["name"]) == reference)],
            [.. sites.Where(s => string.Equals(Str(s["name"]), reference, StringComparison.OrdinalIgnoreCase))],
            [.. sites.Where(s => Str(s["pathPrefix"]) == reference || Str(s["baseUrl"]) == reference || Hosts(s).Contains(reference) || Hosts(s).Any(h => h + Str(s["pathPrefix"]) == reference))],
        ];
        foreach (var tier in tiers)
        {
            if (tier.Count == 1) return tier[0];
            if (tier.Count > 1) throw new SiteException($"\"{reference}\" names more than one site: {Candidates(tier, s => $"{Str(s["name"])} ({Str(s["id"])})")}; use the id", 409, null, "ambiguous");
        }
        throw new SiteException(SiteService.NotFoundWithList("site", reference, "sites", Caller.Can("site:read") ? [.. sites.Select(s => (Str(s["id"]), Str(s["name"])))] : null), 404);
    }

    private static List<string> Hosts(JsonObject site) => (site["hosts"] as JsonArray)?.Select(h => Str(h)).ToList() ?? [];

    /// <summary>A page by id, or <c>&lt;site&gt;:&lt;path&gt;</c> (the site by id, name or address).</summary>
    public async Task<JsonObject> ResolvePage(string reference)
    {
        if (IdLike.IsMatch(reference)) return await Service.GetPageAsync(reference);
        var colon = reference.LastIndexOf(':');
        if (colon <= 0) throw new SiteException($"page not found: {reference} (name a page by its id or as <site>:<path>, like shop:/about)", 404);
        var site = await ResolveSite(reference[..colon]);
        var path = reference[(colon + 1)..];
        var found = await Service.FindPageAsync(Str(site["id"]), path.StartsWith('/') ? path : $"/{path}");
        if (found is not { } hit) throw new SiteException($"page not found: {path} in {Str(site["name"])}", 404);
        return await Service.GetPageAsync(hit.Id);
    }

    /// <summary>An id, or <c>&lt;site&gt;:&lt;name&gt;</c> in the list the <paramref name="read"/> reads for the site (parts, menus, forms: by name; media: by path or file name).</summary>
    public async Task<JsonObject> ResolveNamed(string reference, string what, Func<string, Dictionary<string, string?>, Task<JsonObject>> read, Func<string, Task<JsonObject>> get, Func<JsonObject, string>? label = null)
    {
        label ??= i => $"{Str(i["name"])} ({Str(i["id"])})";
        if (IdLike.IsMatch(reference)) return await get(reference);
        var colon = reference.IndexOf(':');
        if (colon <= 0) throw new SiteException($"{what} not found: {reference} (name it by its id or as <site>:<name>)", 404);
        var site = await ResolveSite(reference[..colon]);
        var name = reference[(colon + 1)..];
        var items = await AllPages(q => read(Str(site["id"]), q));
        var hits = items.Where(i => Str(i["name"]) == name || Str(i["path"]) == name).ToList();
        var matched = hits.Count > 0 ? hits : [.. items.Where(i => string.Equals(Str(i["name"]), name, StringComparison.OrdinalIgnoreCase))];
        if (matched.Count == 1) return await get(Str(matched[0]["id"]));
        if (matched.Count > 1) throw new SiteException($"\"{name}\" names more than one {what} of {Str(site["name"])}: {Candidates(matched, label)}; use the id", 409, null, "ambiguous");
        if (what == "form" && items.Count > 0) throw new SiteException(SiteService.NotFoundWithList("form", name, $"forms of {Str(site["name"])}", [.. items.Select(i => (Str(i["id"]), Str(i["name"])))]), 404);
        throw new SiteException($"{what} not found: {name} in {Str(site["name"])}", 404);
    }

    /// <summary>A resolver of a reference inside one site (for <c>key=value</c> words that name a part, menu or file): an id as it is.</summary>
    public Func<string, Task<string?>> InSite(string siteId, string what, Func<string, Dictionary<string, string?>, Task<JsonObject>> read, Func<string, Task<JsonObject>> get) => async value =>
    {
        if (value is "" or "none") return null;
        if (IdLike.IsMatch(value)) return value;
        return Str((await ResolveNamed($"{siteId}:{value}", what, read, get))["id"]);
    };

    // ------------------------------------------------------------------ values

    /// <summary>The <c>key=value</c> words as a request body; an unknown key is an error naming the allowed ones.</summary>
    public async Task<JsonObject> ReadPairs(IReadOnlyList<KeySpec> allowed, Dictionary<string, Func<string, Task<string?>>>? resolve = null)
    {
        var body = new JsonObject();
        foreach (var (key, raw) in Pairs)
        {
            var spec = allowed.FirstOrDefault(k => k.Key == key) ?? throw new SiteException($"unknown key \"{key}\"; the keys are: {string.Join(", ", allowed.Select(k => k.Key))}", 400, key, "unknown_key");
            JsonNode? value;
            switch (spec.Type)
            {
                case KeyType.Bool:
                    if (raw.ToLowerInvariant() is not ("true" or "false" or "yes" or "no" or "on" or "off")) throw new SiteException($"{key} must be true or false", 400, spec.Field);
                    value = raw.ToLowerInvariant() is "true" or "yes" or "on";
                    break;
                case KeyType.Int:
                    if (!Regex.IsMatch(raw, @"^-?[0-9]+\z") || !long.TryParse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) throw new SiteException($"{key} must be a whole number", 400, spec.Field);
                    value = number;
                    break;
                case KeyType.List:
                    value = new JsonArray([.. (raw == "" ? Array.Empty<string>() : raw.Split(',').Select(x => x.Trim()).Where(x => x != "").ToArray()).Select(x => (JsonNode?)x)]);
                    break;
                case KeyType.Nullable:
                    value = raw is "" or "none" ? null : raw;
                    break;
                default:
                    value = raw;
                    break;
            }
            if (resolve != null && resolve.TryGetValue(key, out var resolver) && value is JsonValue v && v.TryGetValue<string>(out var text)) value = await resolver(text);
            var dot = spec.Field.IndexOf('.');
            if (dot > 0)
            {
                var head = spec.Field[..dot];
                var holder = body[head] as JsonObject ?? new JsonObject();
                holder[spec.Field[(dot + 1)..]] = value;
                body[head] = holder;
            }
            else body[spec.Field] = value;
        }
        return body;
    }

    /// <summary>A file of Files as bytes, read with the caller's <c>files:read</c> (503 when the file service is absent, 400 <c>too_large</c> past <paramref name="max"/> bytes).</summary>
    public async Task<byte[]> ReadFileBytes(string path, long max, string unavailable)
    {
        var files = Service.OpenFiles() ?? throw new SiteException(unavailable, 503, null, "files_unavailable");
        if (!Caller.Can("files:read")) throw new SiteException("forbidden: missing permission files:read", 403);
        try
        {
            var stat = await files.StatAsync(path, Ct);
            if (stat.Type != "file") throw new SiteException($"{path} is a folder", 400, "file");
            if (stat.Size > max) throw new SiteException($"{path} is larger than {max / 1024 / 1024} MB", 400, "file", "too_large");
            return await files.ReadBytesAsync(path, stat.Size, Ct);
        }
        catch (Exception ex) when (ex is not SiteException and not OperationCanceledException)
        {
            if (ex is Qodalis.Server.Plugin.FileSystem.FileStorageNotFoundError or Qodalis.Server.FileSystem.FsApiException { Code: "not_found" }) throw new SiteException($"file not found: {path}", 404, "file");
            if (ex is Qodalis.Server.Plugin.FileSystem.FileStoragePermissionError or Qodalis.Server.FileSystem.FsApiException { Code: "forbidden" }) throw new SiteException($"forbidden: {path} is outside the folders of Files", 403, "file");
            if (ex is Qodalis.Server.Plugin.FileSystem.FileStorageIsADirectoryError or Qodalis.Server.FileSystem.FsApiException { Code: "is_a_directory" }) throw new SiteException($"{path} is a folder", 400, "file");
            throw;
        }
    }

    /// <summary>A JSON file of Files, read with the caller's <c>files:read</c> (503 when the file service is absent).</summary>
    public async Task<JsonNode> ReadJsonFile(string path)
    {
        var bytes = await ReadFileBytes(path, 4 * 1024 * 1024, "the filesystem plugin is not loaded: --file reads a file of Files; use --json with the text instead");
        try
        {
            return JsonNode.Parse(bytes) ?? throw new SiteException($"{path} is not valid JSON", 400, "file", "invalid_json");
        }
        catch (JsonException)
        {
            throw new SiteException($"{path} is not valid JSON", 400, "file", "invalid_json");
        }
    }

    /// <summary>The structured value of <c>--json '&lt;text&gt;'</c> or <c>--file &lt;path in Files&gt;</c>; null when neither is given.</summary>
    public async Task<JsonNode?> Structured()
    {
        var text = Raw("json") as string;
        var file = Arg("file");
        var hasText = text != null && text != "true";
        if (hasText && file != null) throw new SiteException("give --json or --file, not both", 400, null, "usage");
        if (file != null) return await ReadJsonFile(file);
        if (!hasText) return null;
        try
        {
            return JsonNode.Parse(text!) ?? throw new SiteException("the value must be a JSON object", 400, "json", "invalid_json");
        }
        catch (JsonException ex)
        {
            throw new SiteException($"--json is not valid JSON: {ex.Message}", 400, "json", "invalid_json");
        }
    }

    /// <summary>The structured value as an object (empty when none is given); a list or a text is an error.</summary>
    public async Task<JsonObject> StructuredObject()
    {
        var given = await Structured();
        if (given == null) return new JsonObject();
        return given as JsonObject ?? throw new SiteException("the value must be a JSON object", 400, "json");
    }

    /// <summary>The structured value, an error when it is missing or is not an object (or a list: <paramref name="array"/>).</summary>
    public async Task<JsonNode> RequireStructured(string usage, bool array = false)
    {
        var value = await Structured() ?? throw Usage(usage);
        if (array ? value is not JsonArray : value is not JsonObject) throw new SiteException(array ? "the value must be a JSON list" : "the value must be a JSON object", 400, "json", "invalid_json");
        return value;
    }

    /// <summary>The revision to send: <c>--revision</c>, else the one in the value, else the current one.</summary>
    public int? RevisionOf(JsonObject body, JsonObject? current = null)
    {
        var flag = Arg("revision");
        if (flag != null)
        {
            if (!Regex.IsMatch(flag, @"^[0-9]+\z") || !int.TryParse(flag, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) throw new SiteException("revision must be a whole number", 400, "revision");
            return n;
        }
        if (body["revision"] is JsonValue own && own.TryGetValue<int>(out var given)) return given;
        return current?["revision"] is JsonValue cur && cur.TryGetValue<int>(out var now) ? now : null;
    }

    // ------------------------------------------------------------------ JSON helpers

    public static string Str(JsonNode? node) => node is JsonValue ? node.ToString() : node == null ? "" : node.ToJsonString();
    public static long Num(JsonNode? node) => node is JsonValue && long.TryParse(node.ToString(), CultureInfo.InvariantCulture, out var n) ? n : 0;
    public static bool IsTrue(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    public static JsonObject At(JsonNode? node, string name) => node?[name] as JsonObject ?? [];

    public static IEnumerable<JsonObject> Objects(JsonNode? node) => (node as JsonArray)?.OfType<JsonObject>() ?? [];

    /// <summary>A canonical text of a value (object keys sorted): two values that hold the same are the same text.</summary>
    public static string Canonical(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => JsonSerializer.Serialize(p.Key) + ":" + Canonical(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
        _ => node.ToJsonString(),
    };

    /// <summary>True when every key of <paramref name="body"/> that is named in <paramref name="keys"/> already holds the same value in <paramref name="current"/> (so a set would change nothing).</summary>
    public static bool Unchanged(JsonObject body, JsonObject current, IEnumerable<string> keys)
    {
        foreach (var key in keys)
        {
            if (!body.ContainsKey(key)) continue;
            if (key == "seo" && body["seo"] is JsonObject seo)
            {
                var merged = current["seo"] is JsonObject now ? (JsonObject)now.DeepClone() : new JsonObject();
                foreach (var (k, v) in seo) merged[k] = v?.DeepClone();
                if (Canonical(merged) != Canonical(current["seo"])) return false;
                continue;
            }
            if (Canonical(body[key]) != Canonical(current[key])) return false;
        }
        return true;
    }

    /// <summary>The rows of a key-value block.</summary>
    public static List<KeyValuePair<string, object?>> Kv(params (string Key, object? Value)[] entries) => [.. entries.Select(e => new KeyValuePair<string, object?>(e.Key, e.Value is JsonNode n ? Str(n) : e.Value))];
}

internal enum KeyType { Text, Bool, Int, List, Nullable }

/// <summary>A <c>key=value</c> word of a command: the dashed key, the field of the body it sets and how the value is read.</summary>
internal sealed record KeySpec(string Key, string Field, KeyType Type);

/// <summary>A command made of its definition: the usage, the example and the permission are part of its description.</summary>
internal sealed class SiteCmd : CliCommandProcessor, ICliOutputCommandProcessor
{
    private readonly SiteService _service;
    private readonly IServiceProvider _services;
    private readonly Func<SiteCtx, Task<int>> _run;
    private readonly bool _input;

    public SiteCmd(SiteService service, IServiceProvider services, string command, string description, string usage, string example, string? permission, Func<SiteCtx, Task<int>> run, bool input, IEnumerable<CliCommandParameterDescriptor>? parameters)
    {
        _service = service;
        _services = services;
        _run = run;
        _input = input;
        Command = command;
        Description = $"{description} ({usage})";
        AcceptsRawInput = true;
        RequiredPermissions = permission == null ? null : [permission];
        var all = (parameters ?? []).ToList();
        if (input)
        {
            all.Add(SiteParams.JsonIn);
            all.Add(SiteParams.File);
        }
        Parameters = all;
        Examples = [new CliCommandExample(example, description)];
    }

    public override string Command { get; set; }
    public override string Description { get; set; }

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        try
        {
            var caller = SiteHttp.CallerOf(_services.GetService<IHttpContextAccessor>().GetQdPrincipal());
            return await _run(SiteCtx.Make(_service, output, command, caller, _input, cancellationToken));
        }
        catch (Exception ex) when (ex is SiteException or SiteRevisionConflictException or SiteStoreConflictException or ArgumentException or InvalidOperationException)
        {
            output.Error($"Error: {ex.Message}");
            return 1;
        }
    }
}

/// <summary>A group of sub-commands; a bare group runs its fallback (the list) or lists its sub-commands.</summary>
internal sealed class SiteGroup : CliCommandProcessor, ICliOutputCommandProcessor
{
    private readonly ICliOutputCommandProcessor? _fallback;

    public SiteGroup(string command, string description, IEnumerable<ICliCommandProcessor> subs, ICliCommandProcessor? fallback, string? example)
    {
        Command = command;
        Description = description;
        Processors = subs.ToList();
        _fallback = fallback as ICliOutputCommandProcessor;
        AcceptsRawInput = true;
        if (example != null) Examples = [new CliCommandExample(example)];
    }

    public override string Command { get; set; }
    public override string Description { get; set; }

    public async Task<int> HandleOutputAsync(CliProcessCommand command, ICliOutput output, CancellationToken cancellationToken)
    {
        if (_fallback != null) return await _fallback.HandleOutputAsync(command, output, cancellationToken);
        output.Text(Description);
        output.List(Processors!.Select(p => $"{p.Command}: {p.Description}"));
        return 0;
    }
}

internal static class SiteParams
{
    public static CliCommandParameterDescriptor Make(string name, string description, CommandParameterType type = CommandParameterType.String, string[]? aliases = null) =>
        new() { Name = name, Description = description, Type = type, Aliases = aliases };

    public static readonly CliCommandParameterDescriptor JsonOut = Make("json", "Print the result as JSON", CommandParameterType.Boolean);
    public static readonly CliCommandParameterDescriptor JsonIn = Make("json", "The value as JSON text, what `show --json` prints");
    public static readonly CliCommandParameterDescriptor File = Make("file", "The value as a JSON file of Files (needs files:read), what `show --json` prints");
    public static readonly CliCommandParameterDescriptor Yes = Make("yes", "Do it; without it the command only says what it would do", CommandParameterType.Boolean, ["y"]);
    public static readonly CliCommandParameterDescriptor Revision = Make("revision", "The revision the change is based on (default: the current one, the last writer wins)", CommandParameterType.Number);
    public static CliCommandParameterDescriptor Q(string what) => Make("q", $"Part of {what}");

    public static IEnumerable<CliCommandParameterDescriptor> Paging { get; } =
    [
        Make("skip", "Rows to skip", CommandParameterType.Number), Make("take", "Rows to show (at most 100)", CommandParameterType.Number),
        Make("page", "Page number, from 1 (instead of --skip)", CommandParameterType.Number), Make("size", "Rows per page, 1 to 100 (instead of --take)", CommandParameterType.Number),
    ];
}

/// <summary>The groups of the <c>site</c> command (the groups are in the <c>SiteCommands.*.cs</c> files): builds a command from its definition.</summary>
internal sealed partial class SiteCommandBuilder(SiteService service, IServiceProvider services)
{
    private SiteService S => service;

    /// <summary>The output tones of the page and submission states.</summary>
    internal static readonly Dictionary<string, string> StatusTones = new()
    {
        ["published"] = CliTones.Success, ["changed"] = CliTones.Info, ["draft"] = CliTones.Warning, ["new"] = CliTones.Warning, ["read"] = CliTones.Muted, ["spam"] = CliTones.Error, ["approved"] = CliTones.Success,
    };

    internal const string ClientRender = "this server does not render sites: publish from the Console or with `site-engine publish`";

    /// <summary>A command whose work returns the exit code (<c>Cmd</c>), or nothing for 0 (<c>Act</c>). <paramref name="input"/>: <c>--json</c> is a value (a JSON text), not the flag that prints JSON.</summary>
    private ICliCommandProcessor Cmd(string command, string description, string usage, string example, string? permission, Func<SiteCtx, Task<int>> run, bool input = false, params CliCommandParameterDescriptor[] parameters) =>
        new SiteCmd(service, services, command, description, usage, example, permission, run, input, parameters);

    private ICliCommandProcessor Act(string command, string description, string usage, string example, string? permission, Func<SiteCtx, Task> run, bool input = false, params CliCommandParameterDescriptor[] parameters) =>
        Cmd(command, description, usage, example, permission, async c =>
        {
            await run(c);
            return 0;
        }, input, parameters);

    private static ICliCommandProcessor Group(string name, string description, IEnumerable<ICliCommandProcessor> subs, ICliCommandProcessor? fallback = null, string? example = null) =>
        new SiteGroup(name, description, subs, fallback, example);

    private static string KeysHelp(IEnumerable<KeySpec> keys) => $"keys: {string.Join(", ", keys.Select(k => k.Key))}";

    /// <summary>The render-on-client refusal every command that publishes answers: the service checks the permission and the site, then says where to publish.</summary>
    private static SiteException RenderOnClient() => new(ClientRender, 409, null, "render_on_client");

    internal static CliCommandParameterDescriptor Param(string name, string description, CommandParameterType type = CommandParameterType.String) => SiteParams.Make(name, description, type);
}
