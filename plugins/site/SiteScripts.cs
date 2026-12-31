using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A file the site's scripts are built into: <c>/assets/site.&lt;first 20 hex of the SHA-256 of the body&gt;.js</c> (without the site's base path) and the id of the entry it belongs to (<c>qs-consent</c>: the engine's consent file).</summary>
public sealed record SiteScriptFile(string Address, string Body, string EntryId);

/// <summary>The exact <c>&lt;script&gt;</c> tags of the site's own list (and the engine's files) a built page may hold, by placement.</summary>
public sealed record SiteScriptTags(IReadOnlyList<string> Head, IReadOnlyList<string> BodyEnd);

/// <summary>What the site's scripts write: files, the tags per page and placement, the outside hosts (the engine's <c>planSiteScripts</c>). <paramref name="BasePath"/> is the site's.</summary>
public sealed class SiteScriptPlan
{
    internal SiteScriptPlan(List<(string Path, string Body)> files, List<string> hosts, List<string> addresses, List<(JsonObject Script, string Tag)> entries, string basePath, string consentAddress, string consentTag, string formsTag)
    {
        Files = files;
        Hosts = hosts;
        Addresses = addresses;
        _entries = entries;
        _consentTag = consentTag;
        _formsTag = formsTag;
        _consentAddress = consentAddress;
        BasePath = basePath;
    }

    private readonly List<(JsonObject Script, string Tag)> _entries;
    private readonly string _consentTag, _formsTag, _consentAddress;

    public string BasePath { get; }
    /// <summary>The files of the site's scripts (path without the base path, body), sorted by path.</summary>
    public IReadOnlyList<(string Path, string Body)> Files { get; }
    /// <summary>The outside hosts, sorted.</summary>
    public IReadOnlyList<string> Hosts { get; }
    /// <summary>Every address a page may link.</summary>
    public IReadOnlyList<string> Addresses { get; }

    private static bool Applies(JsonObject script, string pageId)
    {
        var pages = script["pages"];
        if (SiteValidation.AsString(pages) == "all") return true;
        if (pages is not JsonObject o) return true;
        if (o["only"] is JsonArray only) return only.Any(x => SiteValidation.AsString(x) == pageId);
        return !(o["except"] is JsonArray except && except.Any(x => SiteValidation.AsString(x) == pageId));
    }

    /// <summary>The tags a page gets at a placement, in list order; the consent file is last at <c>bodyEnd</c>.</summary>
    public List<string> Tags(string pageId, string placement)
    {
        var mine = _entries.Where(e => SiteValidation.AsString(e.Script["placement"]) == placement && Applies(e.Script, pageId)).Select(e => e.Tag).ToList();
        if (placement == "bodyEnd" && _entries.Any(e => SiteValidation.AsString(e.Script["consent"]) != "none" && Applies(e.Script, pageId))) mine.Add(_consentTag);
        return mine;
    }

    /// <summary>The exact tags allowed on a page: <c>bodyEnd</c> starts with the forms script's tag, which only pages with an action button write (each planned tag is optional and counts once).</summary>
    public SiteScriptTags PageTags(string pageId) => new(Tags(pageId, "head"), [_formsTag, .. Tags(pageId, "bodyEnd")]);
}

/// <summary>
/// The owner's own scripts of a site (<c>site.scripts</c>) and the consent banner texts (<c>site.consent</c>): port of the engine's <c>site-scripts.ts</c> and <c>site-script-presets.ts</c>
/// (<c>vectors/site-scripts</c>). Validation, the presets of the catalogue, the files and tags a build writes (this server does not render: it checks a client's build against them), the hosts
/// the page policy names, and the identity of a script (what activating an old version compares).
/// </summary>
public static class SiteScripts
{
    public const int MaxScripts = 20;
    public const int MaxCodeBytes = 64 * 1024;
    public static readonly string[] Categories = ["analytics", "marketing", "preferences"];

    private static readonly Regex Id = new(@"^[A-Za-z0-9_-]{1,32}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex PageIdPattern = new(@"^[A-Za-z0-9_-]{1,64}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex HttpsSrc = new(
        @"^https://[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]{0,61}[A-Za-z0-9])?)+(:(?:[1-9][0-9]{0,3}|[1-5][0-9]{4}|6[0-4][0-9]{3}|65[0-4][0-9]{2}|655[0-2][0-9]|6553[0-5]))?([/?#][^" + SiteJsText.WsChars + @"""'<>\\`\u0000-\u001f\u007f]*)?\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Credentials = new(@"^https://[^/?#]*@", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private const string Hash = "(?:sha256-[A-Za-z0-9+/]{43}=|sha384-[A-Za-z0-9+/]{64}|sha512-[A-Za-z0-9+/]{86}==)";
    private static readonly Regex Integrity = new($"^{Hash}(?: {Hash})*\\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex DataName = new(@"^data-(?!qs-)[a-z][a-z0-9-]{0,63}\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Control = new(@"[\u0000-\u001f\u007f]", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static SiteValidationError Error(string path, string code, string message) => new(path, null, code, message);

    /// <summary>The text of a string node; <paramref name="lone"/> true when it is a string that holds a lone surrogate (a parsed .NET node cannot give such a text out). Null for any other node.</summary>
    private static string? Str(JsonNode? node, out bool lone)
    {
        lone = false;
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return null;
        try
        {
            return v.GetValue<string>();
        }
        catch (InvalidOperationException)
        {
            lone = true;
            return null;
        }
    }

    private static string? Str(JsonNode? node) => Str(node, out _);

    private static bool HasLoneSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) i++;
            else if (char.IsSurrogate(s[i])) return true;
        }
        return false;
    }

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n];

    // ---------------------------------------------------------------- the catalogue

    /// <summary>The presets of the catalogue (<c>siteScriptPresets</c>), as the engine wrote them.</summary>
    public static JsonArray Presets => SiteService.CatalogNode()["siteScriptPresets"] as JsonArray ?? [];

    private static JsonObject? PresetOf(string? id) => id == null ? null : Presets.OfType<JsonObject>().FirstOrDefault(p => Str(p["id"]) == id);

    /// <summary>The engine's own script files (<c>engineScripts</c> of the catalogue): name (<c>consent</c>, <c>forms</c>), address without the site's prefix, and body.</summary>
    public static IEnumerable<(string Name, string Address, string Body)> EngineScripts()
    {
        if (SiteService.CatalogNode()["engineScripts"] is not JsonObject scripts) yield break;
        foreach (var (name, node) in scripts)
            if (node is JsonObject o && Str(o["address"]) is { } address && Str(o["body"]) is { } body) yield return (name, address, body);
    }

    private static (string Address, string Body) Engine(string name) => EngineScripts().Where(e => e.Name == name).Select(e => (e.Address, e.Body)).First();

    // ---------------------------------------------------------------- validation

    /// <summary>Whether <paramref name="src"/> is an address a site script may load from: absolute https, at most 2000 characters, no credentials, white space, quote or angle bracket.</summary>
    public static bool IsSrc(string? src) => src != null && src.Length <= 2000 && HttpsSrc.IsMatch(src) && !HasLoneSurrogate(src);

    /// <summary>The problem with an attribute of an external script, or null: <c>async</c> and <c>defer</c> (no value), <c>type</c> = <c>module</c>, <c>crossorigin</c>, <c>integrity</c> and <c>data-*</c> (not <c>data-qs-*</c>, <c>data-src</c>, <c>data-type</c>).</summary>
    public static string? AttributeProblem(string name, JsonNode? value)
    {
        if (name is "async" or "defer")
        {
            var kind = SiteValidation.Kind(value);
            return kind == JsonValueKind.True || Str(value) == "" ? null : $"{name} takes no value";
        }
        var text = Str(value, out var lone);
        if (text == null && !lone) return $"{name} must be text";
        if (name == "type") return text == "module" ? null : "type may only be \"module\"";
        if (name == "crossorigin") return text is "" or "anonymous" ? null : "crossorigin is empty or \"anonymous\" (a built page may not ask for credentials)";
        if (name == "integrity") return text != null && Integrity.IsMatch(text) ? null : "integrity is one or more sha256-, sha384- or sha512- hashes, base64, separated by a space";
        if (name is "data-src" or "data-type") return $"{name} belongs to the engine (it writes it on a script that waits for consent)";
        if (DataName.IsMatch(name))
            return text != null && SiteDocuments.CodePointLength(text) <= 500 && text.Length <= 500 && !Control.IsMatch(text) ? null : $"{name} is text of at most 500 characters without control characters or lone surrogates";
        return $"the attribute {Cut(name, 30)} is not allowed (async, defer, type, crossorigin, integrity and data-* are)";
    }

    /// <summary>Whether <paramref name="value"/> is a good value of a preset's field (the whole value; a trailing line break does not match).</summary>
    public static bool PresetValueOk(JsonObject field, string value)
    {
        var pattern = Str(field["pattern"]) ?? "";
        if (pattern.EndsWith('$') && !pattern.EndsWith("\\$", StringComparison.Ordinal)) pattern = pattern[..^1] + "\\z";
        return Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Checks the <c>scripts</c> of a site (the engine's <c>validateSiteScripts</c>). <paramref name="pageIds"/>: the ids of the site's pages (a page filter may only name those; without it the ids are only checked for their form).
    /// Errors have a <c>path</c> like <c>scripts[2].values.measurementId</c>. <paramref name="absent"/>: the value was not given (valid).
    /// </summary>
    public static IReadOnlyList<SiteValidationError> Validate(JsonNode? scripts, IEnumerable<string>? pageIds = null, bool absent = false)
    {
        var errors = new List<SiteValidationError>();
        if (absent) return errors;
        if (scripts is not JsonArray list)
        {
            errors.Add(Error("scripts", "invalid_type", "scripts must be a list."));
            return errors;
        }
        if (list.Count > MaxScripts) errors.Add(Error("scripts", "too_many_scripts", $"A site has at most {MaxScripts} scripts."));
        var known = pageIds == null ? null : new HashSet<string>(pageIds, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < Math.Min(list.Count, MaxScripts + 1); i++) ValidateOne(list[i], i, known, seen, errors);
        return errors;
    }

    private static void ValidateOne(JsonNode? node, int i, HashSet<string>? known, HashSet<string> seen, List<SiteValidationError> errors)
    {
        var at = $"scripts[{i}]";
        void Add(string path, string code, string message) => errors.Add(Error(path, code, message));
        if (node is not JsonObject raw)
        {
            Add(at, "invalid_script", "A script must be an object.");
            return;
        }
        var id = Str(raw["id"]);
        if (id == null || !Id.IsMatch(id)) Add($"{at}.id", "invalid_script_id", "The id has 1 to 32 characters of A-Z, a-z, 0-9, _ and -.");
        else if (!seen.Add(id)) Add($"{at}.id", "duplicate_script_id", $"The id {id} is used twice.");
        var name = Str(raw["name"], out var nameLone);
        if (name == null || nameLone || SiteDocuments.CodePointLength(SiteValidation.JsTrim(name)) < 1 || SiteDocuments.CodePointLength(name) > 80 || Control.IsMatch(name) || HasLoneSurrogate(name))
            Add($"{at}.name", "invalid_script_name", "The name has 1 to 80 characters.");
        if (SiteValidation.AsBool(raw["enabled"]) == null) Add($"{at}.enabled", "invalid_type", "enabled must be true or false.");
        var placement = Str(raw["placement"]);
        if (placement is not ("head" or "bodyEnd")) Add($"{at}.placement", "invalid_placement", "placement is \"head\" or \"bodyEnd\".");
        var consent = Str(raw["consent"]);
        if (consent != "none" && !(consent != null && Categories.Contains(consent))) Add($"{at}.consent", "invalid_consent", "consent is \"none\", \"analytics\", \"marketing\" or \"preferences\".");
        if (Str(raw["pages"]) != "all")
        {
            JsonArray? filter = raw["pages"] is JsonObject p
                ? p["only"] is JsonArray only && !p.ContainsKey("except") ? only : p["except"] is JsonArray except && !p.ContainsKey("only") ? except : null
                : null;
            var texts = filter?.Select(x => Str(x)).ToList();
            if (filter == null || filter.Count > 500 || texts!.Any(x => x == null || !PageIdPattern.IsMatch(x)))
                Add($"{at}.pages", "invalid_pages", "pages is \"all\", { \"only\": [page ids] } or { \"except\": [page ids] }.");
            else if (known != null)
                foreach (var pageId in texts!)
                    if (!known.Contains(pageId!)) Add($"{at}.pages", "unknown_page", $"The page {pageId} does not exist.");
        }
        void Unexpected(string kind, params string[] fields)
        {
            foreach (var f in fields)
                if (raw.ContainsKey(f)) Add($"{at}.{f}", "unexpected_field", $"{f} does not belong to a script of kind {kind}.");
        }
        switch (Str(raw["kind"]))
        {
            case "preset":
                Unexpected("preset", "src", "attributes", "code");
                var presetId = Str(raw["preset"]);
                var preset = presetId == null ? null : PresetOf(presetId);
                if (preset == null)
                {
                    Add($"{at}.preset", "unknown_preset", "The preset does not exist: see siteScriptPresets.");
                    return;
                }
                var values = raw.ContainsKey("values") ? raw["values"] : new JsonObject();
                if (values is not JsonObject given)
                {
                    Add($"{at}.values", "invalid_type", "values must be an object.");
                    return;
                }
                var fields = preset["values"] as JsonArray ?? [];
                foreach (var key in given.Select(p => p.Key))
                    if (!fields.OfType<JsonObject>().Any(f => Str(f["name"]) == key)) Add($"{at}.values.{Cut(key, 30)}", "unknown_preset_value", $"The preset {presetId} has no value {Cut(key, 30)}.");
                foreach (var f in fields.OfType<JsonObject>())
                {
                    var fieldName = Str(f["name"])!;
                    var label = Str(f["label"]) ?? fieldName;
                    var v = given.ContainsKey(fieldName) ? given[fieldName] : null;
                    var text = Str(v, out var vLone);
                    if (v == null || text == "")
                    {
                        if (SiteValidation.AsBool(f["required"]) == true) Add($"{at}.values.{fieldName}", "missing_preset_value", $"{label} is required.");
                    }
                    else if (text == null || vLone || !PresetValueOk(f, text)) Add($"{at}.values.{fieldName}", "invalid_preset_value", $"{label} is not valid (for example {Str(f["example"])}).");
                }
                break;
            case "external":
                Unexpected("external", "preset", "values", "code");
                var src = Str(raw["src"]);
                if (!IsSrc(src)) Add($"{at}.src", "invalid_src", "src is an absolute https address of at most 2000 characters, without credentials.");
                else if (Credentials.IsMatch(src!)) Add($"{at}.src", "invalid_src", "src has no user name or password.");
                if (raw.ContainsKey("attributes"))
                {
                    if (raw["attributes"] is not JsonObject attributes) Add($"{at}.attributes", "invalid_type", "attributes must be an object.");
                    else
                        foreach (var (key, value) in attributes)
                            if (AttributeProblem(key, value) is { } problem)
                                Add($"{at}.attributes.{Cut(key, 30)}", key == "integrity" ? "invalid_integrity" : "invalid_script_attribute", $"{problem}.");
                }
                break;
            case "code":
                Unexpected("code", "preset", "values", "src", "attributes");
                var code = Str(raw["code"], out var codeLone);
                if (codeLone) Add($"{at}.code", "invalid_code", "The code is not empty, has no NUL character, no lone surrogate (a half of a pair has no UTF-8 form) and does not start with a byte order mark.");
                else if (code == null) Add($"{at}.code", "invalid_code", "code is JavaScript text.");
                else if (Encoding.UTF8.GetByteCount(code) > MaxCodeBytes) Add($"{at}.code", "code_too_large", $"The code is at most {MaxCodeBytes / 1024} KB.");
                else if (SiteValidation.JsTrim(code) == "" || code.Contains('\0') || code.StartsWith('\uFEFF'))
                    Add($"{at}.code", "invalid_code", "The code is not empty, has no NUL character, no lone surrogate (a half of a pair has no UTF-8 form) and does not start with a byte order mark.");
                break;
            default:
                Add($"{at}.kind", "invalid_kind", "kind is \"preset\", \"external\" or \"code\".");
                break;
        }
    }

    /// <summary>The valid scripts of a list (an entry with an error is dropped), at most 20, as the build uses them.</summary>
    public static List<JsonObject> Usable(JsonNode? scripts)
    {
        var output = new List<JsonObject>();
        if (scripts is not JsonArray list) return output;
        for (var i = 0; i < Math.Min(list.Count, MaxScripts); i++)
        {
            var errors = Validate(new JsonArray(list[i]?.DeepClone())).Where(e => e.Code != "unknown_page").ToList();
            if (errors.Count == 0 && list[i] is JsonObject o && !output.Any(s => Str(s["id"]) == Str(o["id"]))) output.Add(o);
        }
        return output;
    }

    // ---------------------------------------------------------------- presets

    private static readonly Regex Template = new(@"\{\{([A-Za-z]+)\}\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string Fill(string template, IReadOnlyDictionary<string, string> values) =>
        Template.Replace(template, m => values.TryGetValue(m.Groups[1].Value, out var v) ? v : "");

    /// <summary>The values of a script with the preset's defaults filled in (assumes they are valid).</summary>
    public static Dictionary<string, string> PresetValues(JsonObject preset, JsonObject? given)
    {
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in (preset["values"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var name = Str(f["name"])!;
            var v = given != null && given.ContainsKey(name) ? Str(given[name]) : null;
            if (!string.IsNullOrEmpty(v)) output[name] = v;
            else if (Str(f["default"]) is { } d) output[name] = d;
        }
        return output;
    }

    /// <summary>One thing a preset writes: an external script (<c>Src</c> and attributes, a null value being the bare attribute) or inline code.</summary>
    public sealed record PresetPart(string Kind, string? Src, IReadOnlyList<(string Name, string? Value)> Attributes, string? Code);

    /// <summary>What the preset writes: the external part, then the inline part (the body of the entry's one file).</summary>
    public static List<PresetPart> RenderPreset(string id, JsonObject? given)
    {
        var parts = new List<PresetPart>();
        if (PresetOf(id) is not { } preset) return parts;
        var values = PresetValues(preset, given);
        if (preset["external"] is JsonObject external)
        {
            var attributes = new List<(string, string?)>();
            if (external["attributes"] is JsonObject a)
                foreach (var (k, v) in a) attributes.Add((k, SiteValidation.Kind(v) == JsonValueKind.True ? null : Fill(Str(v) ?? "", values)));
            parts.Add(new PresetPart("external", Fill(Str(external["src"]) ?? "", values), attributes, null));
        }
        if (Str(preset["inline"]) is { } inline) parts.Add(new PresetPart("code", null, [], Fill(inline, values)));
        return parts;
    }

    internal static string? HostOf(string? address)
    {
        if (address == null || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
    }

    /// <summary>The hosts a preset with these values talks to: its own and the host of the address of its <c>hostFrom</c> value (a self-hosted Matomo or Umami).</summary>
    public static List<string> PresetHosts(string id, JsonObject? values)
    {
        if (PresetOf(id) is not { } preset) return [];
        var hosts = (preset["hosts"] as JsonArray ?? []).Select(h => Str(h)!).ToList();
        var from = Str(preset["hostFrom"]);
        if (from != null && PresetValues(preset, values).TryGetValue(from, out var v) && HostOf(v) is { } host) hosts.Add(host);
        return hosts;
    }

    // ---------------------------------------------------------------- the files and tags of a build

    private static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static string AddressOf(string body) => $"/assets/site.{Sha256Hex(body)[..20]}.js";

    /// <summary>The inline part of the preset or code of an entry (what its one file holds); null when it has no file.</summary>
    private static string? EntryBody(JsonObject script) => Str(script["kind"]) switch
    {
        "code" => Str(script["code"]),
        "preset" => RenderPreset(Str(script["preset"]) ?? "", script["values"] as JsonObject).FirstOrDefault(p => p.Kind == "code")?.Code,
        _ => null,
    };

    /// <summary>
    /// Every file the site's scripts need, one per entry that has inline code, plus the engine's consent file when an enabled entry has a category. A server accepts exactly these
    /// <c>/assets/site.*.js</c> files (and the forms file) in a build. Only enabled, valid entries count.
    /// </summary>
    public static List<SiteScriptFile> Files(JsonNode? scripts)
    {
        var files = new List<SiteScriptFile>();
        var consent = false;
        foreach (var script in Usable(scripts).Where(s => SiteValidation.AsBool(s["enabled"]) == true))
        {
            if (EntryBody(script) is { } body) files.Add(new SiteScriptFile(AddressOf(body), body, Str(script["id"])!));
            consent = consent || Str(script["consent"]) != "none";
        }
        if (consent) files.Add(new SiteScriptFile(Engine("consent").Address, Engine("consent").Body, "qs-consent"));
        return files;
    }

    /// <summary>The files a build may hold for the site's own scripts, by address (without the site's prefix) with their exact body, and the two files of the engine (consent, forms).</summary>
    public static Dictionary<string, string> Bodies(JsonNode? scripts)
    {
        var output = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in Files(scripts)) output[f.Address] = f.Body;
        foreach (var (_, address, body) in EngineScripts()) output[address] = body;
        return output;
    }

    private static readonly Dictionary<string, (string Text, string Accept, string Reject)> ConsentDefaults = new(StringComparer.Ordinal)
    {
        ["en"] = ("This site uses scripts that set cookies or measure visits. Do you accept them?", "Accept", "Reject"),
        ["de"] = ("Diese Website verwendet Skripte, die Cookies setzen oder Besuche messen. Akzeptieren Sie diese?", "Akzeptieren", "Ablehnen"),
        ["es"] = ("Este sitio usa scripts que guardan cookies o miden las visitas. ¿Los aceptas?", "Aceptar", "Rechazar"),
        ["fr"] = ("Ce site utilise des scripts qui déposent des cookies ou mesurent les visites. Les acceptez-vous ?", "Accepter", "Refuser"),
        ["it"] = ("Questo sito usa script che salvano cookie o misurano le visite. Li accetti?", "Accetta", "Rifiuta"),
        ["ja"] = ("このサイトは、Cookie を設定したり訪問数を計測したりするスクリプトを使用します。許可しますか？", "許可する", "拒否する"),
        ["ko"] = ("이 사이트는 쿠키를 저장하거나 방문을 측정하는 스크립트를 사용합니다. 허용하시겠습니까?", "허용", "거부"),
        ["pt"] = ("Este site usa scripts que guardam cookies ou medem as visitas. Aceita-os?", "Aceitar", "Recusar"),
        ["ro"] = ("Acest site folosește scripturi care salvează cookie-uri sau măsoară vizitele. Le accepți?", "Accept", "Refuz"),
        ["ru"] = ("Этот сайт использует скрипты, которые сохраняют cookie или измеряют посещения. Вы согласны?", "Принять", "Отклонить"),
        ["zh"] = ("本网站使用会设置 Cookie 或统计访问的脚本。您是否接受？", "接受", "拒绝"),
    };

    /// <summary>The banner texts: the site's own (when not empty), else the default of its language.</summary>
    public static (string Text, string Accept, string Reject) ConsentTexts(string? language, JsonObject? own)
    {
        var primary = (language ?? "").Split('-')[0].ToLowerInvariant();
        var d = ConsentDefaults.TryGetValue(primary, out var found) ? found : ConsentDefaults["en"];
        static string Pick(JsonObject? o, string key, string fallback) => Str(o?[key]) is { Length: > 0 } s ? s : fallback;
        return (Pick(own, "text", d.Text), Pick(own, "accept", d.Accept), Pick(own, "reject", d.Reject));
    }

    private static string Esc(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&#39;");

    private static string AttributeText(IReadOnlyList<(string Name, string? Value)> attributes, bool skipType)
    {
        var sb = new StringBuilder();
        foreach (var (name, value) in attributes)
        {
            if (skipType && name == "type") sb.Append($" data-type=\"{Esc(value ?? "")}\"");
            else if (value == null || value == "") sb.Append(' ').Append(name);
            else sb.Append($" {name}=\"{Esc(value)}\"");
        }
        return sb.ToString();
    }

    private static List<(string Name, string? Value)> AttributesOf(JsonNode? node)
    {
        var output = new List<(string, string?)>();
        if (node is JsonObject o)
            foreach (var (k, v) in o) output.Add((k, SiteValidation.Kind(v) == JsonValueKind.True ? null : Str(v) ?? ""));
        return output;
    }

    /// <summary>The tag of the engine's forms script, as the build writes it (<paramref name="basePath"/> is the site's).</summary>
    public static string FormsScriptTag(string basePath) => $"<script src=\"{Esc(basePath + Engine("forms").Address)}\" defer></script>";

    /// <summary>What the site's scripts write: files, tags per page and placement, hosts (the engine's <c>planSiteScripts</c>). Pass the usable scripts (see <see cref="Usable"/>).</summary>
    public static SiteScriptPlan Plan(JsonNode? scripts, string basePath, string language, JsonObject? consent, string siteId = "")
    {
        var hosts = new SortedSet<string>(StringComparer.Ordinal);
        var addresses = new SortedSet<string>(StringComparer.Ordinal);
        var entries = new List<(JsonObject, string)>();
        var anyCategory = false;
        var list = scripts as JsonArray ?? [];
        foreach (var script in list.OfType<JsonObject>().Where(s => SiteValidation.AsBool(s["enabled"]) == true))
        {
            var parts = new List<(string Address, IReadOnlyList<(string Name, string? Value)> Attributes)>();
            var kind = Str(script["kind"]);
            if (kind == "external") parts.Add((Str(script["src"])!, AttributesOf(script["attributes"])));
            else if (kind == "preset")
            {
                foreach (var p in RenderPreset(Str(script["preset"]) ?? "", script["values"] as JsonObject))
                    if (p.Kind == "external") parts.Add((p.Src!, p.Attributes));
                foreach (var h in PresetHosts(Str(script["preset"]) ?? "", script["values"] as JsonObject)) hosts.Add(h);
            }
            if (EntryBody(script) is { } body) parts.Add((basePath + AddressOf(body), []));
            var category = Str(script["consent"]) ?? "none";
            foreach (var (address, attributes) in parts)
            {
                addresses.Add(address);
                if (address.StartsWith("https:", StringComparison.Ordinal) && HostOf(address) is { } host) hosts.Add(host);
                var categorised = category != "none";
                anyCategory = anyCategory || categorised;
                entries.Add((script, categorised
                    ? $"<script type=\"text/plain\" data-qs-consent=\"{category}\" data-src=\"{Esc(address)}\"{AttributeText(attributes, true)}></script>"
                    : $"<script src=\"{Esc(address)}\"{AttributeText(attributes, false)}></script>"));
            }
        }
        var texts = ConsentTexts(language, consent);
        var consentAddress = basePath + Engine("consent").Address;
        if (anyCategory) addresses.Add(consentAddress);
        addresses.Add(basePath + Engine("forms").Address);
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in Files(scripts)) files[f.Address] = f.Body;
        var consentTag = $"<script src=\"{Esc(consentAddress)}\" defer data-qs-site=\"{Esc(siteId)}\" data-qs-text=\"{Esc(texts.Text)}\" data-qs-accept=\"{Esc(texts.Accept)}\" data-qs-reject=\"{Esc(texts.Reject)}\"></script>";
        return new SiteScriptPlan(files.Select(f => (f.Key, f.Value)).ToList(), hosts.ToList(), addresses.ToList(), entries, basePath, consentAddress, consentTag, FormsScriptTag(basePath));
    }

    /// <summary>The plan of a bundle's <c>site</c> (<c>id</c>, <c>scripts</c>, <c>basePath</c>, <c>language</c>, <c>consent</c>): the engine's <c>siteScriptTags</c> is <c>PlanOf(site).PageTags(pageId)</c>.</summary>
    public static SiteScriptPlan PlanOf(JsonNode? site) =>
        Plan(new JsonArray(Usable(site?["scripts"]).Select(s => (JsonNode?)s.DeepClone()).ToArray()), Str(site?["basePath"]) ?? "", Str(site?["language"]) ?? "en", site?["consent"] as JsonObject, Str(site?["id"]) ?? "");

    // ---------------------------------------------------------------- hosts, identity, audit

    /// <summary>What the engine's check lets through that a URL reader refuses (a port above 65535 in <c>https://a.example.com:99999/x</c>): the address of an external script and the address a preset is given. One error per problem.</summary>
    public static List<(string Code, string Message, string Field)> UnreadableAddresses(JsonNode? scripts)
    {
        var errors = new List<(string, string, string)>();
        void Check(JsonNode? address, string field)
        {
            if (Str(address) is not { } text || !text.StartsWith("https:", StringComparison.OrdinalIgnoreCase)) return;
            if (!Uri.TryCreate(text, UriKind.Absolute, out _)) errors.Add(("invalid_address", $"The address \"{Cut(text, 100)}\" is not a usable address (check its port: 1 to 65535).", field));
        }
        var list = scripts as JsonArray ?? [];
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is not JsonObject s) continue;
            var kind = Str(s["kind"]);
            if (kind == "external") Check(s["src"], $"scripts[{i}].src");
            if (kind == "preset" && PresetOf(Str(s["preset"])) is { } preset && Str(preset["hostFrom"]) is { } from) Check((s["values"] as JsonObject)?[from], $"scripts[{i}].values.{from}");
        }
        return errors;
    }

    /// <summary>The outside hosts the owner's scripts talk to: the host of an <c>external</c> address, what a preset always uses and the host of the address a preset is given (a self-hosted Matomo).</summary>
    public static SortedSet<string> HostsOf(JsonNode? scripts)
    {
        var output = new SortedSet<string>(StringComparer.Ordinal);
        if (scripts is not JsonArray list) return output;
        foreach (var s in list.OfType<JsonObject>().Where(s => SiteValidation.AsBool(s["enabled"]) == true))
        {
            var kind = Str(s["kind"]);
            if (kind == "external" && HostOf(Str(s["src"])) is { } host) output.Add(host);
            if (kind != "preset" || PresetOf(Str(s["preset"])) is not { } preset) continue;
            foreach (var h in (preset["hosts"] as JsonArray ?? []).Select(h => Str(h)!)) output.Add(h);
            // the value that names the host, or the preset's own default when it is left out (Umami without scriptUrl uses the engine's default host)
            if (Str(preset["hostFrom"]) is { } from && PresetValues(preset, s["values"] as JsonObject).TryGetValue(from, out var fromValue) && HostOf(fromValue) is { } fromHost) output.Add(fromHost);
        }
        return output;
    }

    /// <summary>The identity of a script: a hash of everything that makes it run differently (kind, address, integrity, crossorigin and other attributes, code, preset and values, placement, pages, consent); not its label, id or whether it is on.</summary>
    public static string Identity(JsonObject script)
    {
        var o = new JsonObject();
        foreach (var key in new[] { "kind", "preset", "values", "src", "attributes", "code", "placement", "pages", "consent" })
            if (script[key] is { } v) o[key] = v.DeepClone();
        return Sha256Hex(SiteBundles.CanonicalJson(o))[..20];
    }

    /// <summary>The identities of the scripts that are on, sorted.</summary>
    public static List<string> EnabledIds(JsonNode? scripts) =>
        (scripts as JsonArray ?? []).OfType<JsonObject>().Where(s => SiteValidation.AsBool(s["enabled"]) == true).Select(Identity).Order(StringComparer.Ordinal).ToList();

    /// <summary>What an audit entry says about a script: its name, kind, state and a hash of what it runs, never the code.</summary>
    public static JsonObject Summary(JsonObject s)
    {
        var kind = Str(s["kind"]);
        var what = kind == "code" ? Str(s["code"]) ?? "" : kind == "external" ? Str(s["src"]) ?? "" : new JsonObject { ["preset"] = s["preset"]?.DeepClone(), ["values"] = s["values"]?.DeepClone() ?? new JsonObject() }.ToJsonString();
        return new JsonObject
        {
            ["id"] = s["id"]?.DeepClone(), ["name"] = s["name"]?.DeepClone(), ["kind"] = s["kind"]?.DeepClone(), ["enabled"] = s["enabled"]?.DeepClone(), ["placement"] = s["placement"]?.DeepClone(),
            ["consent"] = s["consent"]?.DeepClone(), ["hash"] = Sha256Hex(what)[..16],
        };
    }

    /// <summary><c>consent</c>: the banner texts <c>{ text?, accept?, reject? }</c>, each at most 300 characters without control characters; an unknown key is refused (400).</summary>
    public static JsonObject ReadConsent(JsonNode? value)
    {
        if (value is not JsonObject o) throw new SiteException("consent must be an object: text, accept, reject", 400, "consent");
        var output = new JsonObject();
        foreach (var key in new[] { "text", "accept", "reject" })
        {
            if (!o.ContainsKey(key) || o[key] == null || Str(o[key]) == "") continue;
            var text = Str(o[key], out var lone);
            if (text == null || lone || SiteDocuments.CodePointLength(text) > 300 || Control.IsMatch(text) || HasLoneSurrogate(text)) throw new SiteException($"consent.{key} must be text of at most 300 characters", 400, $"consent.{key}");
            output[key] = text;
        }
        if (o.Select(p => p.Key).FirstOrDefault(k => k is not ("text" or "accept" or "reject")) is { } extra) throw new SiteException($"consent has an unknown key: {extra}", 400, "consent");
        return output;
    }
}
