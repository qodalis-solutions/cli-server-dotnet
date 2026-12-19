using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Cli.Abstractions;
using Qodalis.Cli.Models;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Reports;

/// <summary>The user cancelled a prompt (nothing is saved).</summary>
internal sealed class WizardCancelled : Exception;

/// <summary>
/// The flags of a command line, a flag may repeat (<c>--column a --column b</c>). The values come from the command's args and, for repeats, from its raw
/// line (the args keep the last). A flag with no value is <c>"true"</c>.
/// </summary>
internal sealed class Flags
{
    private readonly Dictionary<string, List<string>> _map = new(StringComparer.Ordinal);

    public static Flags Of(params (string Name, string? Value)[] pairs)
    {
        var f = new Flags();
        foreach (var (name, value) in pairs)
            if (value != null) f.Add(name, value);
        return f;
    }

    public static Flags From(CliProcessCommand command)
    {
        var f = new Flags();
        foreach (var (name, value) in command.Args)
        {
            var text = value switch
            {
                string s => s,
                bool b => b ? "true" : "false",
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                JsonElement { ValueKind: JsonValueKind.True } => "true",
                JsonElement { ValueKind: JsonValueKind.False } => "false",
                JsonElement { ValueKind: JsonValueKind.Number } e => e.GetRawText(),
                _ => null,
            };
            if (text != null) f.Add(name, text);
        }
        if (string.IsNullOrEmpty(command.RawCommand)) return f;
        var words = ReportsProcessor.SplitWords(command.RawCommand);
        var seen = new Dictionary<string, List<string>>();
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (!w.StartsWith("--", StringComparison.Ordinal) || w.Length < 3) continue;
            var eq = w.IndexOf('=');
            string name, value;
            if (eq > 2)
            {
                name = w[2..eq];
                value = w[(eq + 1)..];
            }
            else
            {
                name = w[2..];
                if (i + 1 < words.Count && !words[i + 1].StartsWith("--", StringComparison.Ordinal)) value = words[++i];
                else value = "true";
            }
            if (!seen.TryGetValue(name, out var list)) seen[name] = list = [];
            list.Add(value);
        }
        foreach (var (name, list) in seen) f._map[name] = list;
        return f;
    }

    public void Add(string name, string value)
    {
        if (!_map.TryGetValue(name, out var list)) _map[name] = list = [];
        list.Add(value);
    }

    public string? Get(string name) => _map.TryGetValue(name, out var l) ? l[^1] : null;
    public IReadOnlyList<string> All(string name) => _map.TryGetValue(name, out var l) ? l : [];
    public bool Has(string name) => _map.ContainsKey(name);
    public bool Any(params string[] names) => names.Any(Has);

    /// <summary>The values of <paramref name="name"/> with comma separated lists split (<c>--column a,b --column c</c>).</summary>
    public List<string> List(string name) => All(name).SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToList();
}

/// <summary>
/// The prompts of the report wizards. Every value is a flag first; a missing one is asked when the client can answer, else it takes its default, else the
/// command ends with the framework's error naming the flag (<see cref="CliPromptUnavailableException"/>).
/// </summary>
internal sealed partial class Wizard
{
    public const string NoneValue = "__none__";
    public const string NewValue = "__new__";

    public Wizard(ReportsService service, IServiceProvider services, ICliOutput output, ReportsCaller caller, Flags flags, CancellationToken ct)
    {
        Service = service;
        Services = services;
        Out = output;
        Caller = caller;
        F = flags;
        Ct = ct;
    }

    public ReportsService Service { get; }
    public IServiceProvider Services { get; }
    public ICliOutput Out { get; }
    public ReportsCaller Caller { get; }
    public Flags F { get; private set; }
    public CancellationToken Ct { get; }
    /// <summary>A step fed only by flags (a shorthand such as <c>--dataset</c>): it never asks.</summary>
    public bool Quiet { get; set; }
    public bool Interactive => Out.Interactive && !Quiet;
    public bool NoPreview { get; set; }

    /// <summary>The same wizard reading its flags from <paramref name="flags"/> (a <c>--dataset</c> shorthand).</summary>
    public Wizard With(Flags flags, bool quiet = false) => new(Service, Services, Out, Caller, flags, Ct) { _known = _known, NoPreview = NoPreview, Quiet = quiet };

    /// <summary>A text: the flag, else asked, else <paramref name="def"/>. An empty answer of an optional text is <c>""</c> (clears it); not given and not asked is <c>null</c> (unchanged).</summary>
    public async Task<string?> TextAsync(string flag, string message, string? def = null, bool required = false, string? placeholder = null)
    {
        if (F.Get(flag) is { } given) return given;
        if (!Interactive)
        {
            if (required && def == null) throw new CliPromptUnavailableException(message, flag);
            return def;
        }
        while (true)
        {
            var answer = (await Out.InputAsync(message, def, placeholder) ?? throw new WizardCancelled()).Trim();
            if (answer != "") return answer;
            if (!required) return "";
            Out.Warning("A value is required.");
        }
    }

    /// <summary>One choice of a list: the flag, else asked (<paramref name="none"/> adds an option that answers <c>""</c>), else the default.</summary>
    public async Task<string?> SelectAsync(string flag, string message, IReadOnlyList<CliPromptOption> options, string? def = null, bool required = true, string? none = null)
    {
        if (F.Get(flag) is { } given) return given;
        if (!Interactive)
        {
            if (def != null) return def;
            if (required) throw new CliPromptUnavailableException(message, flag);
            return null;
        }
        var all = none == null ? options : [new CliPromptOption(none, NoneValue), .. options];
        if (all.Count == 0) throw new ArgumentException($"there is nothing to choose for \"{message}\"");
        var answer = await Out.SelectAsync(message, all, def ?? (none != null ? NoneValue : null)) ?? throw new WizardCancelled();
        return answer == NoneValue ? "" : answer;
    }

    /// <summary>Several choices (the flag is a comma separated list, or repeats).</summary>
    public async Task<List<string>?> MultiAsync(string flag, string message, IReadOnlyList<CliPromptOption> options, IReadOnlyList<string>? def = null, bool required = true)
    {
        if (F.Has(flag)) return F.List(flag);
        if (!Interactive)
        {
            if (def != null) return def.ToList();
            if (required) throw new CliPromptUnavailableException(message, flag);
            return null;
        }
        return (await Out.MultiSelectAsync(message, options, def) ?? throw new WizardCancelled()).ToList();
    }

    public async Task<bool> ConfirmAsync(string message, string flag, bool? def = null)
    {
        if (F.Get(flag) is { } given) return given is "true" or "yes";
        if (flag == "yes" && F.Get("y") is "true") return true;
        if (Quiet) return def ?? false;
        return await Out.ConfirmAsync(message, def, flag);
    }

    /// <summary>An <c>--yes</c> confirm that does not ask when the line has it.</summary>
    public Task<bool> YesAsync(string message) => ConfirmAsync(message, "yes");

    public static List<CliPromptOption> Options(IEnumerable<string> values) => values.Select(v => new CliPromptOption(v, v)).ToList();

    // ---- lists of the server

    public async Task<List<CliPromptOption>> PermissionOptionsAsync()
    {
        var catalog = Services.GetService<ICliPermissionCatalog>();
        await Task.CompletedTask;
        return catalog == null ? [] : catalog.All.Select(p => new CliPromptOption($"{p.Group}: {p.Description} ({p.Name})", p.Name)).ToList();
    }

    /// <summary>The permission of a report (<c>--required-permission</c>): one select of the server's catalog, a value outside it only by the flag.</summary>
    public async Task<string?> PermissionAsync(string? current)
    {
        if (F.Has("required-permission"))
        {
            var given = F.Get("required-permission")!.Trim();
            return given is "none" or "-" ? "" : given;
        }
        if (!Interactive) return null;
        var options = await PermissionOptionsAsync();
        if (options.Count == 0) return null;
        var keep = current != null && options.All(o => o.Value != current);
        if (keep) options.Insert(0, new CliPromptOption($"Keep {current} (not in the catalog)", current!));
        return await SelectAsync("required-permission", "Permission needed to see and run the report", options, current, required: false, none: "No extra permission (reports:read is enough)");
    }

    public async Task<string?> CategoryAsync(string? current)
    {
        if (F.Has("category")) return F.Get("category");
        if (!Interactive) return current;
        var existing = await Service.CategoriesAsync(Caller, Ct);
        var options = existing.Select(c => new CliPromptOption(c, c)).ToList();
        options.Add(new CliPromptOption("A new category...", NewValue));
        var choice = await SelectAsync("category", "Category", options, current != null && existing.Contains(current) ? current : null, required: false, none: "No category");
        if (choice != NewValue) return choice;
        return await TextAsync("category", "New category", required: true);
    }

    public static readonly string[] CronPresets = ["0 8 * * *", "0 8 * * 1-5", "0 8 * * 1", "0 8 1 * *", "0 * * * *", "*/15 * * * *"];

    public static List<CliPromptOption> CronOptions() =>
    [
        new("Every day at 08:00", "0 8 * * *"),
        new("Every weekday at 08:00", "0 8 * * 1-5"),
        new("Every Monday at 08:00", "0 8 * * 1"),
        new("The first of every month at 08:00", "0 8 1 * *"),
        new("Every hour", "0 * * * *"),
        new("Every 15 minutes", "*/15 * * * *"),
        new("A custom cron expression...", NewValue),
    ];

    /// <summary>The IANA zones of this machine (a Windows id is turned into its IANA id).</summary>
    public static List<CliPromptOption> TimeZoneOptions()
    {
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var z in TimeZoneInfo.GetSystemTimeZones())
        {
            var id = z.Id;
            if (!z.HasIanaId && TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out var iana) && iana != null) id = iana;
            if (id.Contains('/') && ReportsTime.IsValidTimeZone(id)) ids.Add(id);
        }
        return [new CliPromptOption("UTC", "UTC"), .. ids.Select(i => new CliPromptOption(i, i))];
    }

    // ---- shared helpers

    public static string Slug(string text, int max = 40)
    {
        var chars = text.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray();
        var slug = System.Text.RegularExpressions.Regex.Replace(new string(chars), "-+", "-").Trim('-');
        if (slug.Length > max) slug = slug[..max].TrimEnd('-');
        return slug;
    }

    public static string Unique(string wanted, IEnumerable<string> taken)
    {
        var set = taken.ToHashSet(StringComparer.Ordinal);
        if (!set.Contains(wanted)) return wanted;
        for (var n = 2; ; n++)
            if (!set.Contains($"{wanted}{n}")) return $"{wanted}{n}";
    }

    public static string Titleize(string key)
    {
        var spaced = System.Text.RegularExpressions.Regex.Replace(key.Replace('_', ' ').Replace('-', ' '), "(?<=[a-z])(?=[A-Z])", " ").Trim();
        return spaced.Length == 0 ? key : char.ToUpperInvariant(spaced[0]) + spaced[1..].ToLowerInvariant();
    }

    /// <summary>A number or a boolean from text typed on a command line, else the text.</summary>
    public static JsonNode? Literal(string text)
    {
        if (System.Text.RegularExpressions.Regex.IsMatch(text, @"^-?(0|[1-9][0-9]*)(\.[0-9]+)?$")) return JsonValue.Create(double.Parse(text, System.Globalization.CultureInfo.InvariantCulture));
        if (text is "true" or "false") return JsonValue.Create(text == "true");
        return JsonValue.Create(text);
    }

    /// <summary>The file at <paramref name="path"/> when the filesystem plugin's whitelist allows it.</summary>
    public async Task<string> ReadFileAsync(string path, string flag)
    {
        var validator = Services.GetService<Qodalis.Cli.FileSystem.FileSystemPathValidator>();
        var full = validator?.Validate(path) ?? throw new ArgumentException($"--{flag}: the path \"{path}\" is not allowed (the filesystem plugin whitelists the paths files may be read from)");
        if (!File.Exists(full)) throw new ArgumentException($"--{flag}: the file \"{path}\" does not exist");
        return await File.ReadAllTextAsync(full, Ct);
    }

    public static string Json(object value) => JsonSerializer.Serialize(value, ReportsJson.Options);
    public static JsonNode Node(object value) => JsonNode.Parse(JsonSerializer.Serialize(value, ReportsJson.Options))!;
}
