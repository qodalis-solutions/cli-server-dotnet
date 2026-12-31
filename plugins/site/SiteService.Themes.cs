using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Qodalis.Server.Plugin.Site;

/// <summary>What an install may do beyond the default (Node: <c>InstallFlags</c>).</summary>
public sealed record ThemeInstallFlags
{
    /// <summary>An installed theme of the same id is replaced (otherwise 409 <c>theme_exists</c>).</summary>
    public bool Replace { get; init; }
    /// <summary>An older version than the installed one may replace it.</summary>
    public bool Downgrade { get; init; }
    /// <summary>No audit entry and no event (the install of the bundled themes at start is not a person's action).</summary>
    public bool Silent { get; init; }
    public string Source { get; init; } = ThemeSources.Upload;
    /// <summary>The npm name of a package from the Plugin store.</summary>
    public string? Package { get; init; }
    /// <summary>The caller already holds the lock of this theme id (the reinstall of a bundled theme inside <see cref="SiteService.RemoveThemeAsync"/>).</summary>
    public bool Held { get; init; }
    /// <summary>
    /// Decides the trust of a store install from the record it replaces (read under the lock of the theme id) and the scripts it installs; the note is audited (<c>site.theme.trust</c>) when a decision was dropped.
    /// Only the Plugin store install sets it.
    /// </summary>
    public Func<ThemeRecord?, IReadOnlyList<ThemeScriptHash>, (ThemeTrust Trust, string? Note)>? TrustFor { get; init; }
}

/// <summary>Themes: install, check, list, show, files, download and remove (Node: <c>themes.ts</c>; the rules are in "Themes rules" of its <c>CHOICES.md</c>). The engine does the format and the checks (<see cref="SiteThemePackage"/>); the service stores the files and never runs anything of a package.</summary>
public sealed partial class SiteService
{
    /// <summary>The built-in look: no files, never removed, never stored.</summary>
    public const string BaseThemeId = "base";

    /// <summary>The ids of the installed themes (filled at the start of the bundled themes and kept as themes come and go): a block pack may not take one.</summary>
    private readonly HashSet<string> _knownThemeIds = new(StringComparer.Ordinal);

    /// <summary>The ids of the themes packaged with the server (from the file names), reserved for good: removing a bundled theme leaves its id taken.</summary>
    private readonly HashSet<string> _bundledIds = new(StringComparer.Ordinal);

    private static readonly Regex BundledFileName = new(@"^([a-z][a-z0-9-]{1,39})-[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?\.zip\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    /// <summary>The most a packed theme may be (the engine's limit, 20 MB); the upload route reads at most this.</summary>
    public const int MaxThemeUploadBytes = SiteThemePackage.PackedBytes;
    /// <summary>The first path segments the server always answers under (the API, the sockets, the Console, the plugin's assets); the server's own mounts are added (<see cref="SiteServiceOptions.ServerSegments"/>).</summary>
    public static readonly string[] ReservedAddressSegments = ["api", "ws", "qd", "assets"];

    /// <summary>Ids the server's own routes use under <c>/themes</c> (<c>store</c>, <c>check</c>, <c>upload</c>): no theme has one.</summary>
    public static readonly IReadOnlySet<string> ReservedThemeIds = new HashSet<string>(StringComparer.Ordinal) { "store", "check", "upload" };

    private static readonly Regex ThemeIdPattern = new(@"^[a-z][a-z0-9-]{1,39}\z", RegexOptions.Compiled);
    private static readonly Regex ThemeCoverPattern = new(@"^screenshots/cover\.(png|jpg|webp)\z", RegexOptions.Compiled);
    private static readonly Regex ThemeDocumentName = new(@"^[a-z0-9-]{1,64}\z", RegexOptions.Compiled);
    private static readonly Regex ThemeDocumentPath = new(@"^(pages|parts|sections)/[^/]+\.json\z", RegexOptions.Compiled);
    /// <summary>Folders of a package whose files may be sent to a browser (the Console's preview, a published site); nothing else of a package is ever served.</summary>
    private static readonly string[] ServedFolders = ["screenshots/", "assets/", "fonts/", "css/", "js/"];

    private static readonly Dictionary<string, string> ThemeContentTypes = new(StringComparer.Ordinal)
    {
        ["json"] = "application/json", ["css"] = "text/css; charset=utf-8", ["js"] = "text/javascript; charset=utf-8", ["html"] = "text/html; charset=utf-8", ["svg"] = "image/svg+xml",
        ["png"] = "image/png", ["jpg"] = "image/jpeg", ["jpeg"] = "image/jpeg", ["webp"] = "image/webp", ["avif"] = "image/avif", ["gif"] = "image/gif", ["woff2"] = "font/woff2",
        ["md"] = "text/markdown; charset=utf-8", ["txt"] = "text/plain; charset=utf-8",
    };

    /// <summary>The result of reading a packed theme: its files, the manifest as written (null when none), the errors and the warnings.</summary>
    private sealed record ThemeEvaluation(IReadOnlyList<ThemePackageFile> Files, JsonObject? Manifest, IReadOnlyList<SiteThemeIssue> Errors, IReadOnlyList<SiteThemeIssue> Warnings);

    /// <summary>A theme shipped in the package: read and checked once, installed on start when the server has none or an older one.</summary>
    private sealed record BundledTheme(JsonObject Manifest, IReadOnlyList<ThemePackageFile> Files, byte[] Bytes);

    private readonly object _themesGate = new();
    private Task? _themesStart;
    private readonly Dictionary<string, BundledTheme> _bundled = new(StringComparer.Ordinal);

    // ---------------------------------------------------------------- pure rules

    /// <summary>The content type a package file is sent with, by its extension (never by what the file claims).</summary>
    public static string ThemeContentType(string path)
    {
        var dot = path.LastIndexOf('.');
        return dot > path.LastIndexOf('/') && ThemeContentTypes.TryGetValue(path[(dot + 1)..].ToLowerInvariant(), out var type) ? type : "application/octet-stream";
    }

    /// <summary>Whether a file of a package may be sent to a browser.</summary>
    public static bool IsServedThemePath(string path) => ServedFolders.Any(f => path.StartsWith(f, StringComparison.Ordinal)) && !path.Contains("..", StringComparison.Ordinal);

    /// <summary>Semantic version precedence (<c>1.2.3</c>, <c>1.2.3-rc.1</c>; build metadata ignored): negative when <paramref name="a"/> is lower than <paramref name="b"/>.</summary>
    public static int CompareVersions(string a, string b)
    {
        static (double[] Nums, string[] Pre) Parse(string s)
        {
            var plain = s.Split('+')[0];
            var dash = plain.IndexOf('-');
            var core = dash < 0 ? plain : plain[..dash];
            var pre = dash < 0 ? "" : plain[(dash + 1)..];
            // Number(n) || 0
            var nums = core.Split('.').Select(n => double.TryParse(n, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && !double.IsNaN(v) ? v : 0).ToArray();
            return (nums, pre.Length > 0 ? pre.Split('.') : []);
        }
        static bool Digits(string s) => s.Length > 0 && s.All(c => c is >= '0' and <= '9');
        var (xn, xp) = Parse(a);
        var (yn, yp) = Parse(b);
        for (var i = 0; i < 3; i++)
        {
            double p = i < xn.Length ? xn[i] : 0, q = i < yn.Length ? yn[i] : 0;
            if (p != q) return p < q ? -1 : 1;
        }
        if (xp.Length == 0 || yp.Length == 0) return xp.Length == yp.Length ? 0 : xp.Length > 0 ? -1 : 1;
        for (var i = 0; i < Math.Max(xp.Length, yp.Length); i++)
        {
            if (i >= xp.Length) return -1;
            if (i >= yp.Length) return 1;
            string p = xp[i], q = yp[i];
            bool pn = Digits(p), qn = Digits(q);
            if (pn && qn)
            {
                double x = double.Parse(p, CultureInfo.InvariantCulture), y = double.Parse(q, CultureInfo.InvariantCulture);
                if (x != y) return x < y ? -1 : 1;
            }
            else if (pn != qn) return pn ? -1 : 1;
            else if (p != q) return string.CompareOrdinal(p, q) < 0 ? -1 : 1;
        }
        return 0;
    }

    /// <summary>Whether a path of this server (<c>/api/...</c>) is under a reserved prefix. Query and fragment are ignored; only paths that start with a single <c>/</c> count.</summary>
    public static bool IsReservedAddress(string path, IReadOnlyCollection<string>? extra = null)
    {
        var trimmed = SiteValidation.JsTrim(path);
        var first = FirstAddressSegment(trimmed);
        // an address that still holds a dot segment after one decode, or does not decode, is refused too: a browser would resolve it somewhere else
        if (first == null) return trimmed.Length > 0 && trimmed[0] == '/' && (trimmed.Length == 1 || trimmed[1] != '/');
        return ReservedAddressSegments.Contains(first) || (extra?.Contains(first) ?? false);
    }

    /// <summary>
    /// The first segment of a path as a browser would reach it: the address is cut at <c>?</c> or <c>#</c>, backslashes read as slashes, percent escapes decoded once, <c>.</c> and <c>..</c> resolved
    /// and slashes collapsed, then lower-cased. Null for an address that is not a root path, or whose segments still hold a dot segment after the decode (<c>%252e</c>).
    /// </summary>
    public static string? FirstAddressSegment(string path)
    {
        if (path.Length == 0 || path[0] is not ('/' or '\\') || (path.Length > 1 && path[1] is '/' or '\\')) return null;
        var cut = path.IndexOfAny(['?', '#']);
        var raw = (cut < 0 ? path : path[..cut]).Replace('\\', '/');
        if (!TryDecodeUriComponent(raw, out raw)) return null;
        var parts = new List<string>();
        foreach (var part in raw.Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else parts.Add(part);
        }
        // a dot segment hidden under a second layer of escapes is not resolved here: refuse it as reserved
        if (parts.Any(p => Regex.IsMatch(p, @"^(%2e|\.)+\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && Regex.IsMatch(p, "%2e", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))) return null;
        return parts.Count > 0 ? parts[0].ToLowerInvariant() : "";
    }

    /// <summary>JavaScript's <c>decodeURIComponent</c>: false for a malformed escape or a sequence that is not UTF-8.</summary>
    private static bool TryDecodeUriComponent(string text, out string decoded)
    {
        decoded = text;
        if (!text.Contains('%')) return true;
        var bytes = new List<byte>(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '%')
            {
                if (i + 3 > text.Length) return false;
                if (!byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b)) return false;
                bytes.Add(b);
                i += 3;
                continue;
            }
            Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var used);
            bytes.AddRange(Encoding.UTF8.GetBytes(rune.ToString()));
            i += used;
        }
        try
        {
            decoded = new UTF8Encoding(false, true).GetString(bytes.ToArray());
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The link targets (<c>{ "type": "url", "url": "/api/x" }</c>) anywhere in a JSON value that point under a reserved prefix of the server.</summary>
    public static List<string> ReservedTargets(JsonNode? value, List<string>? found = null, IReadOnlyCollection<string>? extra = null)
    {
        found ??= [];
        switch (value)
        {
            case JsonArray array:
                foreach (var item in array) ReservedTargets(item, found, extra);
                break;
            case JsonObject o:
                if (o["type"] is JsonValue t && t.TryGetValue<string>(out var type) && type == "url" && o["url"] is JsonValue u && u.TryGetValue<string>(out var url) && IsReservedAddress(url, extra)) found.Add(url);
                foreach (var (_, item) in o) ReservedTargets(item, found, extra);
                break;
        }
        return found;
    }

    private IReadOnlyCollection<string> ServerSegments() => _options.ServerSegments?.Invoke() ?? [];

    // ---------------------------------------------------------------- scripts policy

    /// <summary>Whether the scripts of an installed theme run on the sites that use it: <c>allow</c> always, <c>deny</c> never, <c>official</c> only for bundled and Plugin store themes.</summary>
    public bool ThemeScriptsActive(ThemeRecord theme)
    {
        if (!theme.HasScripts) return false;
        var mode = _options.ThemeScripts;
        return mode == "allow" || (mode == "official" && IsTrustedTheme(theme));
    }

    private string? ScriptsNote(ThemeRecord theme) =>
        theme.HasScripts && !ThemeScriptsActive(theme) ? $"this server does not run the scripts of this theme (themeScripts: {_options.ThemeScripts}); its pages are built without them" : null;

    // ---------------------------------------------------------------- bundled themes

    /// <summary>
    /// Installs the bundled themes (<see cref="SiteServiceOptions.BundledThemes"/>, else the embedded ones) that the server does not have, or has in an older version, with source <c>bundled</c>
    /// (an upload of the same or a newer version stays), once. A pack that is not a valid theme, or a theme that fails to install, is logged and skipped: the server always starts.
    /// Every theme read waits for it. Called by the host at start; the first read starts it otherwise.
    /// </summary>
    public Task StartBundledThemesAsync()
    {
        lock (_themesGate) return _themesStart ??= Task.Run(InstallBundledThemesAsync);
    }

    /// <summary>A bundled theme that could not be installed is a <c>failing</c> entry <c>site</c> ("Site builder") in the health list.</summary>
    private void ReportBundledFailure(string message)
    {
        try
        {
            var health = _options.Health?.Invoke();
            health?.Register("site", "Site builder", "Sites, pages and themes");
            health?.ReportFailure("site", message);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("site: the health list could not be told: {Message}", ex.Message);
        }
    }

    private async Task InstallBundledThemesAsync()
    {
        try
        {
            foreach (var pack in (_options.BundledThemes ?? SiteBundledThemes.Embedded()).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                try
                {
                    var read = EvaluateTheme(pack.Bytes);
                    if (read.Errors.Count > 0 || read.Manifest == null) throw new InvalidOperationException(read.Errors.Count > 0 ? read.Errors[0].Message : "no theme.json");
                    _bundled[ThemeText(read.Manifest, "id")] = new BundledTheme(read.Manifest, read.Files, pack.Bytes);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning("site: the bundled theme {Name} is not valid and was left out: {Message}", pack.Name, ex.Message);
                }
            }
            foreach (var (id, bundled) in _bundled.ToList())
            {
                // The store may not be ready yet (the migrations run in the background of the start): a failed install is tried again, twice at most, after a wait
                for (var attempt = 1; ; attempt++)
                {
                    try
                    {
                        var installed = await Store.GetThemeAsync(id);
                        if (installed != null && CompareVersions(installed.Version, ThemeText(bundled.Manifest, "version")) >= 0) break;
                        await InstallThemeAsync(bundled.Manifest, bundled.Files, bundled.Bytes, SiteCaller.System, new ThemeInstallFlags { Source = ThemeSources.Bundled, Replace = true, Downgrade = true, Silent = true });
                        break;
                    }
                    catch (Exception ex)
                    {
                        // another copy of the server installed it at the same moment (409): nothing to do. Any other failure (its id taken by a block pack, say) is an error: in the log and in the health list
                        if (ex is SiteException { Status: 409 } same && same.Code != "pack_id") break;
                        _logger?.LogWarning("site: installing the bundled theme {Id} failed{Again}: {Message}", id, attempt < 3 ? " (trying again)" : "", ex.Message);
                        if (attempt >= 3 || ex is SiteException { Code: "pack_id" })
                        {
                            ReportBundledFailure($"site: installing the bundled theme {id} failed: {ex.Message}");
                            break;
                        }
                        await Task.Delay(Math.Max(0, _options.BundledRetryMs) * attempt);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning("site: the bundled themes were not installed: {Message}", ex.Message);
        }
        finally
        {
            try
            {
                foreach (var t in await Store.AllThemesAsync()) lock (_knownThemeIds) _knownThemeIds.Add(t.Id);
            }
            catch (Exception)
            {
                // the store failed: the ids are added as themes are installed
            }
        }
    }

    // ---------------------------------------------------------------- reading a package

    private static string ThemeText(JsonObject manifest, string key) => manifest[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static byte[] BytesOf(ThemePackageFile file) => file.Bytes ?? Encoding.UTF8.GetBytes(file.Text ?? "");

    private static JsonObject IssueJson(SiteThemeIssue i)
    {
        var o = new JsonObject { ["path"] = i.Path, ["code"] = i.Code, ["message"] = i.Message };
        if (!string.IsNullOrEmpty(i.Field)) o["field"] = i.Field;
        if (i.Line is > 0) o["line"] = i.Line;
        return o;
    }

    private static JsonArray IssuesJson(IEnumerable<SiteThemeIssue> issues) => new(issues.Select(i => (JsonNode?)IssueJson(i)).ToArray());

    /// <summary>Reads and checks a packed theme. A file that is not a zip is an error of the package (code from the zip reader), never an exception, so a check can show it.</summary>
    private ThemeEvaluation EvaluateTheme(byte[] bytes)
    {
        IReadOnlyList<ThemePackageFile> files;
        int packedSize;
        try
        {
            files = SiteThemeZip.Read(bytes, out packedSize);
        }
        catch (SiteThemeZipException ex)
        {
            return new ThemeEvaluation([], null, [new SiteThemeIssue("", ex.Code, ex.Message)], []);
        }
        var result = SiteThemePackage.Read(files, packedSize);
        var reservedId = result.Manifest != null && ReservedThemeIds.Contains(ThemeText(result.Manifest, "id"))
            ? new List<SiteThemeIssue> { new("theme.json", "reserved_id", $"The id \"{ThemeText(result.Manifest, "id")}\" is reserved by the server (a route of /themes has it)", "id") }
            : [];
        var errors = (result.Errors.Count > 0 ? result.Errors : ReservedProblems(files)).Concat(reservedId).ToList();
        return new ThemeEvaluation(files, result.Manifest, errors, result.Warnings);
    }

    /// <summary>A page of a theme whose address, or a link in a page, part or section whose target, is under a prefix the server answers itself (<c>/api</c>, <c>/ws</c>, <c>/qd</c>, <c>/assets</c>, a mount of another plugin) is an error of the package (<c>reserved_address</c>).</summary>
    private List<SiteThemeIssue> ReservedProblems(IEnumerable<ThemePackageFile> files)
    {
        var problems = new List<SiteThemeIssue>();
        var extra = ServerSegments();
        foreach (var file in files)
        {
            if (!ThemeDocumentPath.IsMatch(file.Path)) continue;
            JsonNode? json;
            try { json = SiteDocuments.Parse(Encoding.UTF8.GetString(BytesOf(file))); }
            catch (System.Text.Json.JsonException) { continue; }
            if (file.Path.StartsWith("pages/", StringComparison.Ordinal) && json is JsonObject page && page["slug"] is JsonValue s && s.TryGetValue<string>(out var slug)
                && IsReservedAddress("/" + (slug.StartsWith('/') ? slug[1..] : slug), extra))
                problems.Add(new SiteThemeIssue(file.Path, "reserved_address", $"The page address \"{slug}\" is under a prefix this server answers itself (/api, /ws, /qd, /assets or a mount of another plugin).", "slug"));
            foreach (var url in ReservedTargets(json, null, extra))
                problems.Add(new SiteThemeIssue(file.Path, "reserved_address", $"A link goes to \"{url}\", which is under a prefix this server answers itself (/api, /ws, /qd, /assets)."));
        }
        return problems;
    }

    private static byte[] ThemeUploadBytes(SiteUpload? file) =>
        file?.Bytes ?? throw new SiteException("file is required: send the theme package as the multipart field \"file\"", 400, "file", "required");

    /// <summary>What an upload of this package would replace, with the rule that decides whether it may (the 409s of the upload).</summary>
    private async Task<(ThemeRecord? Installed, SiteException? Refusal, bool Same)> ThemeConflictAsync(JsonObject manifest, ThemeInstallFlags flags, string integrity)
    {
        var id = ThemeText(manifest, "id");
        var version = ThemeText(manifest, "version");
        var installed = await Store.GetThemeAsync(id);
        if (installed == null) return (null, null, false);
        JsonObject Info() => new() { ["id"] = installed.Id, ["version"] = installed.Version, ["source"] = installed.Source };
        SiteException Refuse(string message, string field, string code, bool withInstalled = true) =>
            new(message, 409, field, code, withInstalled ? new Dictionary<string, JsonNode?> { ["installed"] = Info() } : null);
        if (!flags.Replace) return (installed, Refuse($"the theme \"{installed.Id}\" is installed (version {installed.Version}); send replace=1 to replace it", "id", "theme_exists"), false);
        var order = CompareVersions(version, installed.Version);
        var lower = order < 0;
        if (flags.Source != ThemeSources.Bundled)
        {
            // The server bundles this theme: nothing at or below the bundled version is installed over it, whoever installed the copy that is there now (an upload of a newer version first would otherwise let a package pin the bundled version)
            if (_bundled.TryGetValue(id, out var bundled) && CompareVersions(version, ThemeText(bundled.Manifest, "version")) <= 0)
                return (installed, Refuse($"the theme \"{installed.Id}\" is bundled with the server (version {ThemeText(bundled.Manifest, "version")}); only a newer version can replace it", "version", "theme_builtin"), false);
            // A package of the same id and version is the same package: the same bytes are a no-op, other bytes need a new version number
            if (order == 0 && installed.Integrity == integrity) return (installed, null, true);
            // Only a newer version replaces a bundled theme (and removing the upload brings the bundled copy back)
            if (installed.Source == ThemeSources.Bundled && order <= 0)
                return (installed, Refuse($"the theme \"{installed.Id}\" is bundled with the server (version {installed.Version}); only a newer version can replace it", "version", "theme_builtin"), false);
            if (order == 0)
                return (installed, Refuse($"the theme \"{installed.Id}\" {installed.Version} is installed with other contents: give the package a new version number", "version", "theme_version_exists"), false);
        }
        if (lower && installed.Source == ThemeSources.Bundled)
            return (installed, Refuse($"the theme \"{installed.Id}\" is bundled with the server (version {installed.Version}); an older version cannot replace it", "version", "theme_builtin"), false);
        if (lower && !flags.Downgrade)
            return (installed, Refuse($"the installed version {installed.Version} is newer than {version}; send downgrade=1 to install the older one", "version", "theme_newer"), false);
        return (installed, null, false);
    }

    // ---------------------------------------------------------------- routes

    /// <summary><c>POST /themes/check</c> (<c>site:themes</c>): reads and checks a file, installs nothing. A bad package is an answer (<c>ok: false</c>), not an error.</summary>
    public async Task<JsonObject> CheckThemeAsync(SiteUpload? file, SiteCaller caller)
    {
        Require(caller, SitePermissions.Themes);
        await StartBundledThemesAsync();
        var read = EvaluateTheme(ThemeUploadBytes(file));
        var result = new JsonObject
        {
            ["ok"] = read.Errors.Count == 0, ["manifest"] = read.Manifest?.DeepClone(), ["errors"] = IssuesJson(read.Errors), ["warnings"] = IssuesJson(read.Warnings),
        };
        if (read.Manifest != null && ThemeText(read.Manifest, "id") is var id && ThemeIdPattern.IsMatch(id) && await Store.GetThemeAsync(id) is { } installed)
            result["replaces"] = new JsonObject { ["id"] = installed.Id, ["version"] = installed.Version, ["source"] = installed.Source, ["usedBy"] = (await Store.SitesUsingThemeAsync(installed.Id)).Count };
        return result;
    }

    /// <summary><c>POST /themes/upload</c> (<c>site:themes</c>): installs, or with <c>replace</c> updates, a theme. 201 for a new theme, 200 for a replaced one. The source is always <c>upload</c>.</summary>
    public async Task<(JsonObject Theme, bool Created)> UploadThemeAsync(SiteUpload? file, SiteCaller caller, bool replace = false, bool downgrade = false)
    {
        Require(caller, SitePermissions.Themes);
        await StartBundledThemesAsync();
        var bytes = ThemeUploadBytes(file);
        var read = EvaluateTheme(bytes);
        if (read.Errors.Count > 0 || read.Manifest == null)
            throw new SiteException($"the theme package is not valid ({read.Errors.Count} problem{(read.Errors.Count == 1 ? "" : "s")}): {(read.Errors.Count > 0 ? read.Errors[0].Message : "no theme.json")}", 400, "file", "invalid_package",
                new Dictionary<string, JsonNode?> { ["errors"] = IssuesJson(read.Errors), ["warnings"] = IssuesJson(read.Warnings) });
        return await InstallThemeAsync(read.Manifest, read.Files, bytes, caller, new ThemeInstallFlags { Replace = replace, Downgrade = downgrade, Source = ThemeSources.Upload }, read.Warnings);
    }

    /// <summary>Stores a checked package (an upload, a bundled theme at start). 409 for the conflicts of <see cref="ThemeConflictAsync"/>.</summary>
    internal async Task<(JsonObject Theme, bool Created)> InstallThemeAsync(JsonObject manifest, IReadOnlyList<ThemePackageFile> files, byte[] packed, SiteCaller caller, ThemeInstallFlags flags, IReadOnlyList<SiteThemeIssue>? warnings = null)
    {
        warnings ??= [];
        var id = ThemeText(manifest, "id");
        if (ReservedThemeIds.Contains(id)) throw new SiteException($"the id \"{id}\" is reserved by the server", 400, "id", "reserved_id");
        // a pack and a theme never share an id: their block types share the prefix
        if (Blocks.Registered(id)) throw new SiteException($"the id \"{id}\" is taken by a block pack of a plugin: a theme cannot have it", 409, null, "pack_id");
        var stored = files.Select(f =>
        {
            var data = BytesOf(f);
            return new ThemeFileRecord(f.Path, ThemeContentType(f.Path), data.Length, Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant(), Convert.ToBase64String(data));
        }).ToList();
        var scripts = ThemeScripts(manifest["js"] as JsonArray, stored);
        string? trustNote = null;
        var record = new ThemeRecord
        {
            Id = id, Version = ThemeText(manifest, "version"), Name = ThemeText(manifest, "name"), Author = ThemeText(manifest, "author"), Description = ThemeText(manifest, "description"),
            Source = flags.Source, Package = flags.Package, Integrity = "sha512-" + Convert.ToBase64String(SHA512.HashData(packed)), Manifest = (JsonObject)manifest.DeepClone(),
            HasScripts = manifest["js"] is JsonArray js && js.Count > 0, Size = packed.Length, InstalledAt = Iso(), InstalledBy = ActorName(caller),
        };
        async Task<(bool Created, ThemeRecord? Previous, bool Same)> Save()
        {
            var (installed, refusal, same) = await ThemeConflictAsync(manifest, flags, record.Integrity);
            if (refusal != null) throw refusal;
            if (flags.TrustFor != null)
            {
                var decided = flags.TrustFor(installed, scripts);
                record = record with { Trust = decided.Trust };
                trustNote = decided.Note;
            }
            if (same)
            {
                // Store trust is only for a record that came from the store: the same bytes installed some other way (an upload of the downloaded zip) stay what they are
                if (flags.TrustFor != null && installed != null && installed.Source != ThemeSources.Store)
                    throw new SiteException($"the theme \"{installed.Id}\" {installed.Version} is installed from {(installed.Source == ThemeSources.Bundled ? "the server" : "an upload")}, not from the Plugin store: remove it to install it from the store", 409, "id", "theme_exists");
                // The same bytes again: the trust is still refreshed from what the store said now
                if (flags.TrustFor != null && installed != null && installed.Trust?.ToText() != record.Trust?.ToText())
                {
                    await Store.SetThemeTrustAsync(installed.Id, record.Trust);
                    installed = installed with { Trust = record.Trust };
                    ForgetBuiltTheme(installed.Id);
                }
                return (false, installed, true);
            }
            try
            {
                await Store.SaveThemeAsync(record, stored, installed != null);
            }
            catch (SiteStoreConflictException)
            {
                throw new SiteException("the theme was installed at the same moment; try again", 409, null, "conflict");
            }
            lock (_knownThemeIds) _knownThemeIds.Add(id);
            return (installed == null, installed, false);
        }
        var (created, previous, isSame) = flags.Held ? await Save() : await LockedAsync($"theme:{id}", Save);
        if (trustNote != null) await AuditAsync("site.theme.trust", caller, $"theme:{record.Id}", trustNote, new() { ["themeId"] = record.Id, ["trusted"] = record.Trust?.Trusted == true });
        // The same package again changes nothing
        if (isSame)
        {
            var unchanged = await ThemeItemAsync(previous!);
            unchanged["previousVersion"] = previous!.Version;
            unchanged["warnings"] = IssuesJson(warnings);
            unchanged["unchanged"] = true;
            return (unchanged, false);
        }
        if (!flags.Silent) await ThemeInstalledAsync(record, previous, created, caller);
        var item = await ThemeItemAsync(record);
        if (!created) item["previousVersion"] = previous!.Version;
        item["warnings"] = IssuesJson(warnings);
        if (ScriptsNote(record) is { } note) item["notes"] = new JsonArray(note);
        return (item, created);
    }

    /// <summary>Called after a theme was installed or updated by a person or a route (not for the bundled install at start): audits <c>site.theme.install</c> or <c>site.theme.update</c> and raises <c>site:theme-installed</c>.</summary>
    private async Task ThemeInstalledAsync(ThemeRecord record, ThemeRecord? previous, bool created, SiteCaller caller)
    {
        var properties = new Dictionary<string, object?> { ["themeId"] = record.Id, ["version"] = record.Version, ["source"] = record.Source };
        if (record.Package != null) properties["package"] = record.Package;
        if (record.Trust != null) { properties["trusted"] = record.Trust.Trusted; if (record.Trust.Verified != null) properties["verified"] = record.Trust.Verified; }
        if (previous != null) properties["previousVersion"] = previous.Version;
        await AuditAsync(created ? "site.theme.install" : "site.theme.update", caller, $"theme:{record.Id}",
            created ? $"Theme \"{record.Name}\" {record.Version} installed{(record.Package != null ? $" from the Plugin store ({record.Package})" : "")}" : $"Theme \"{record.Name}\" updated from {previous!.Version} to {record.Version}", properties);
        var data = new JsonObject { ["themeId"] = record.Id, ["name"] = record.Name, ["version"] = record.Version, ["source"] = record.Source, ["updated"] = !created };
        if (previous != null) data["previousVersion"] = previous.Version;
        await EmitServerAsync(SiteConstants.ThemeInstalledEvent, data);
    }

    /// <summary>Called after a theme was removed: audits <c>site.theme.remove</c> and raises <c>site:theme-removed</c>.</summary>
    private async Task ThemeRemovedAsync(ThemeRecord record, SiteCaller caller)
    {
        await AuditAsync("site.theme.remove", caller, $"theme:{record.Id}", $"Theme \"{record.Name}\" {record.Version} removed",
            new() { ["themeId"] = record.Id, ["version"] = record.Version, ["source"] = record.Source });
        await EmitServerAsync(SiteConstants.ThemeRemovedEvent, new JsonObject { ["themeId"] = record.Id, ["name"] = record.Name, ["version"] = record.Version, ["source"] = record.Source });
    }

    /// <summary><c>GET /themes?q&amp;page&amp;size</c> (<c>site:read</c>): <c>{ items, total }</c>.</summary>
    public async Task<JsonObject> ListThemesAsync(IReadOnlyDictionary<string, string?>? query)
    {
        await StartBundledThemesAsync();
        var (_, size, skip) = SiteValidation.PageParams(query);
        var page = await Store.ListThemesAsync(SiteValidation.QueryString(query, "q"), skip, size);
        var usage = await Store.ThemeUsageAsync();
        var items = new List<JsonNode?>();
        foreach (var theme in page.Items) items.Add(ThemeItemOf(theme, usage.GetValueOrDefault(theme.Id), await Store.ListThemeFilesAsync(theme.Id)));
        return new JsonObject { ["items"] = Arr(items), ["total"] = page.Total };
    }

    /// <summary><c>GET /themes/{id}</c>: the item, what the package brings and the first ten sites that use it.</summary>
    public async Task<JsonObject> GetThemeAsync(string id)
    {
        var theme = await RequireThemeAsync(id);
        var files = await Store.ListThemeFilesAsync(id);
        var sites = await Store.SitesUsingThemeAsync(id);
        var m = theme.Manifest;
        int Count(string key) => m[key] is JsonArray a ? a.Count : 0;
        var json = ThemeItemOf(theme, sites.Count, files);
        json["license"] = Clone(m["license"]);
        json["homepage"] = Clone(m["homepage"]);
        json["demo"] = Clone(m["demo"]);
        if (m["engine"] != null) json["engine"] = Clone(m["engine"]);
        json["integrity"] = theme.Integrity;
        json["package"] = theme.Package;
        json["installedBy"] = theme.InstalledBy;
        json["contents"] = new JsonObject
        {
            ["pages"] = Count("pages"), ["sections"] = Count("sections"), ["parts"] = Count("parts"), ["blocks"] = Count("blocks"),
            ["schemes"] = Arr((m["schemes"] as JsonArray ?? []).OfType<JsonObject>().Select(s => (JsonNode?)new JsonObject { ["id"] = Clone(s["id"]), ["name"] = Clone(s["name"]) })),
        };
        json["screenshots"] = Arr(files.Where(f => f.Path.StartsWith("screenshots/", StringComparison.Ordinal)).Select(f => ThemeFileUrl(id, f.Path)));
        json["pagesList"] = await ListedThemeDocumentsAsync(id, "pages", m["pages"] as JsonArray);
        json["sectionsList"] = await ListedThemeDocumentsAsync(id, "sections", m["sections"] as JsonArray);
        json["manifest"] = m.DeepClone();
        json["files"] = Arr(files.Select(f => (JsonNode?)new JsonObject { ["path"] = f.Path, ["contentType"] = f.ContentType, ["size"] = f.Size, ["hash"] = f.Hash }));
        json["sites"] = Arr(sites.Take(10).Select(s => (JsonNode?)new JsonObject { ["id"] = s.Id, ["name"] = s.Name }));
        json["usedBy"] = sites.Count;
        return json;
    }

    /// <summary>The ready pages or sections of a theme as the Console lists them: <c>{ id, title, slug | description? }</c>, read from the package.</summary>
    private async Task<JsonArray> ListedThemeDocumentsAsync(string id, string folder, JsonArray? names)
    {
        var list = new JsonArray();
        foreach (var name in (names ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>())
        {
            JsonNode? json = null;
            try { json = await ReadThemeJsonAsync(id, folder, name); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // a document that cannot be used (or cannot be read now) is listed by its id, as in the Node plugin; the cause is logged unless it is the package's own fault
                if (ex is not (SiteException or System.Text.Json.JsonException or FormatException)) _logger?.LogWarning("site: reading {Folder}/{Name} of the theme {Id} failed: {Error}", folder, name, id, Qodalis.Server.Secrets.QdLogSafe.Failure(ex));
            }
            var title = json?["name"] is JsonValue t && t.TryGetValue<string>(out var n) ? n : name;
            if (folder == "pages")
                list.Add(new JsonObject { ["id"] = name, ["title"] = title, ["slug"] = json?["slug"] is JsonValue sl && sl.TryGetValue<string>(out var slug) ? slug : name });
            else
            {
                var item = new JsonObject { ["id"] = name, ["title"] = title };
                if (json?["description"] is JsonValue d && d.TryGetValue<string>(out var description) && description.Length > 0) item["description"] = description;
                list.Add(item);
            }
        }
        return list;
    }

    /// <summary><c>GET /themes/{id}/sites?page&amp;size</c>: the sites that use the theme, paged.</summary>
    public async Task<JsonObject> ListThemeSitesAsync(string id, IReadOnlyDictionary<string, string?>? query)
    {
        await RequireThemeAsync(id);
        var all = await Store.SitesUsingThemeAsync(id);
        return Paged(all, query, s => new JsonObject { ["id"] = s.Id, ["name"] = s.Name });
    }

    private async Task<JsonObject> ThemeItemAsync(ThemeRecord theme) =>
        ThemeItemOf(theme, (await Store.SitesUsingThemeAsync(theme.Id)).Count, await Store.ListThemeFilesAsync(theme.Id));

    /// <summary>The item of a list: what a card shows.</summary>
    private JsonObject ThemeItemOf(ThemeRecord theme, int usedBy, IReadOnlyList<ThemeFileInfo> files)
    {
        var cover = files.FirstOrDefault(f => ThemeCoverPattern.IsMatch(f.Path));
        var baseColors = (theme.Manifest["tokens"] as JsonObject)?["colors"] as JsonObject;
        var schemes = new JsonArray();
        foreach (var scheme in (theme.Manifest["schemes"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var colors = new JsonObject();
            if (baseColors != null) foreach (var (k, v) in baseColors) colors[k] = v?.DeepClone();
            if ((scheme["tokens"] as JsonObject)?["colors"] is JsonObject own) foreach (var (k, v) in own) colors[k] = v?.DeepClone();
            schemes.Add(new JsonObject { ["id"] = Clone(scheme["id"]), ["name"] = Clone(scheme["name"]), ["primary"] = Clone(colors["primary"]), ["background"] = Clone(colors["background"]) });
        }
        var item = new JsonObject
        {
            ["id"] = theme.Id, ["name"] = theme.Name, ["version"] = theme.Version, ["author"] = theme.Author, ["description"] = theme.Description, ["source"] = theme.Source,
            ["builtin"] = theme.Source == ThemeSources.Bundled, ["schemes"] = schemes, ["hasScripts"] = theme.HasScripts, ["integrity"] = theme.Integrity, ["scriptsActive"] = ThemeScriptsActive(theme),
            ["cover"] = cover != null ? ThemeFileUrl(theme.Id, cover.Path) : null, ["usedBy"] = usedBy, ["update"] = UpdateOf(theme), ["trusted"] = IsTrustedTheme(theme), ["size"] = theme.Size, ["installedAt"] = theme.InstalledAt,
        };
        if (theme.Package != null) item["package"] = theme.Package;
        // only the fields that are set (nothing is sent as null)
        if (theme.Trust is { } t)
        {
            var trust = new JsonObject();
            void Set(string key, JsonNode? value) { if (value != null) trust[key] = value; }
            Set("givenBy", t.GivenBy); Set("unconfirmedSince", t.UnconfirmedSince); Set("withdrawnAt", t.WithdrawnAt); Set("publisher", t.Publisher);
            Set("verified", t.Verified); Set("storeReviewed", t.StoreReviewed); Set("by", t.By); Set("at", t.At);
            item["trust"] = trust;
        }
        return item;
    }

    private static string ThemeFileUrl(string id, string path) => $"{SiteConstants.AdminPrefix}/themes/{id}/files/{path}";

    private async Task<ThemeRecord> RequireThemeAsync(string id)
    {
        await StartBundledThemesAsync();
        var theme = ThemeIdPattern.IsMatch(id) ? await Store.GetThemeAsync(id) : null;
        return theme ?? throw new SiteException("theme not found", 404, null, "not_found");
    }

    /// <summary><c>GET /themes/{id}/files/{path}</c>: a file the browser may be sent (screenshots, assets, fonts, styles, scripts); any other path of the package is 404.</summary>
    public async Task<(string ContentType, byte[] Bytes, string Hash)> GetThemeFileAsync(string id, string path)
    {
        await RequireThemeAsync(id);
        if (!IsServedThemePath(path)) throw new SiteException("file not found", 404, null, "not_found");
        var file = await Store.GetThemeFileAsync(id, path) ?? throw new SiteException("file not found", 404, null, "not_found");
        return (file.ContentType, Convert.FromBase64String(file.Content), file.Hash);
    }

    /// <summary><c>GET /themes/{id}/download</c> (<c>site:themes</c>): the package packed again from the stored files (same contents; the bytes of the zip are this server's, not those uploaded).</summary>
    public async Task<SiteExport> DownloadThemeAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Themes);
        var theme = await RequireThemeAsync(id);
        return new SiteExport($"{theme.Id}-{theme.Version}.zip", await RepackThemeAsync(id));
    }

    /// <summary>Packs the stored files of a theme again: sorted by path, stored, one fixed timestamp, so the same files give the same bytes.</summary>
    public async Task<byte[]> RepackThemeAsync(string id)
    {
        var files = await Store.ReadThemeFilesAsync(id);
        return SiteZip.Zip(files.OrderBy(f => f.Path, StringComparer.Ordinal).Select(f => new SiteZipEntry(f.Path, Convert.FromBase64String(f.Content))).ToList());
    }

    /// <summary><c>DELETE /themes/{id}</c> (<c>site:themes</c>): refused (409) for a bundled theme and while a site uses it.</summary>
    public async Task RemoveThemeAsync(string id, SiteCaller caller)
    {
        Require(caller, SitePermissions.Themes);
        if (id == BaseThemeId) throw new SiteException("the built-in look cannot be removed", 409, null, "theme_builtin");
        // Before the lock: the start installs the bundled themes under this lock, so waiting for it while holding it is a deadlock
        await StartBundledThemesAsync();
        await LockedAsync($"theme:{id}", async () =>
        {
            var theme = await RequireThemeAsync(id);
            if (theme.Source == ThemeSources.Bundled)
                throw new SiteException($"the theme \"{id}\" is bundled with the server and cannot be removed; install a newer version over it to replace it", 409, null, "theme_builtin");
            SiteException InUse(IReadOnlyList<ThemeSiteRef> sites) => new(
                $"the theme \"{id}\" is used by {sites.Count} site{(sites.Count == 1 ? "" : "s")}: {string.Join(", ", sites.Take(10).Select(s => s.Name))}{(sites.Count > 10 ? ", ..." : "")}", 409, null, "theme_in_use",
                new Dictionary<string, JsonNode?> { ["total"] = sites.Count, ["sites"] = Arr(sites.Take(10).Select(s => (JsonNode?)new JsonObject { ["id"] = s.Id, ["name"] = s.Name })) });
            var used = await Store.SitesUsingThemeAsync(id);
            if (used.Count > 0) throw InUse(used);
            // decided again in the same transaction as the delete: a site that took the theme meanwhile (another copy of the server) keeps it
            if (!await Store.DeleteThemeAsync(id, unlessUsed: true)) throw InUse(await Store.SitesUsingThemeAsync(id));
            lock (_knownThemeIds) if (!_bundledIds.Contains(id)) _knownThemeIds.Remove(id);
            await ThemeRemovedAsync(theme, caller);
            // A bundled theme that an upload replaced goes back to the bundled copy (in the same lock: an upload cannot slip in between)
            if (_bundled.TryGetValue(id, out var bundled))
            {
                try
                {
                    await InstallThemeAsync(bundled.Manifest, bundled.Files, bundled.Bytes, SiteCaller.System, new ThemeInstallFlags { Source = ThemeSources.Bundled, Silent = true, Held = true });
                }
                catch (SiteException ex) when (ex.Status == 409)
                {
                    // installed again at the same moment by another copy
                }
            }
            return true;
        });
    }

    /// <summary>A JSON file of a theme's <c>parts/</c>, <c>pages/</c> or <c>sections/</c> folder (read as the check saw it at install time); null when there is none. 409 <c>reserved_address</c> when a theme stored by an older server has a page or link under a reserved prefix.</summary>
    internal async Task<JsonNode?> ReadThemeJsonAsync(string id, string folder, string name)
    {
        var file = ThemeDocumentName.IsMatch(name) ? await Store.GetThemeFileAsync(id, $"{folder}/{name}.json") : null;
        if (file == null) return null;
        var bytes = Convert.FromBase64String(file.Content);
        var json = SiteDocuments.Parse(Encoding.UTF8.GetString(bytes));
        // Checked at install too; the second check keeps a theme stored by an older server from putting a page or link under a reserved prefix at apply
        var problem = ReservedProblems([ThemePackageFile.OfBytes($"{folder}/{name}.json", bytes)]).FirstOrDefault();
        if (problem != null) throw new SiteException($"the theme \"{id}\" cannot be used: {problem.Message}", 409, "themeId", "reserved_address");
        return json;
    }
}
