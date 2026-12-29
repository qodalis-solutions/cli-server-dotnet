using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Models;
using Qodalis.Server.Plugin.FileSystem;
using Qodalis.Server.Security;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>The user cancelled a prompt (nothing is saved).</summary>
internal sealed class WizardCancelled : Exception;

/// <summary>
/// The flags of a command line in the order they were typed (the order matters: <c>--dataset &lt;id&gt;</c> and <c>--block &lt;id&gt;</c> start a group and the flags
/// after them belong to it). A flag may repeat (<c>--column a --column b</c>); a flag with no value is <c>"true"</c>.
/// </summary>
internal sealed class Flags
{
    private readonly List<(string Name, string Value)> _list = [];

    /// <summary>Flags that never take a value (the next word is a positional).</summary>
    public static readonly HashSet<string> Switches = ["yes", "no-preview", "no-blocks", "overwrite", "attach", "stacked", "horizontal", "percent", "compare", "disabled", "required"];

    public static Flags Of(params (string Name, string? Value)[] pairs)
    {
        var f = new Flags();
        foreach (var (name, value) in pairs)
            if (value != null) f.Add(name, value);
        return f;
    }

    /// <summary>The flags of the raw line in order (<c>--name value</c>, <c>--name=value</c>, a lone <c>--name</c>; a switch never swallows the next word), then what the framework parsed that the line did not show (aliases such as <c>-y</c>).</summary>
    public static Flags From(CliProcessCommand command)
    {
        var f = new Flags();
        if (!string.IsNullOrEmpty(command.RawCommand))
        {
            var words = ReportsProcessor.SplitWords(command.RawCommand);
            for (var i = 0; i < words.Count; i++)
            {
                var w = words[i];
                if (!w.StartsWith("--", StringComparison.Ordinal) || w.Length < 3 || !char.IsAsciiLetter(w[2])) continue;
                var eq = w.IndexOf('=');
                if (eq > 2)
                {
                    f.Add(w[2..eq], w[(eq + 1)..]);
                    continue;
                }
                var name = w[2..];
                if (Switches.Contains(name) || i + 1 >= words.Count || words[i + 1].StartsWith("--", StringComparison.Ordinal) && words[i + 1].Length > 2 && char.IsAsciiLetter(words[i + 1][2])) f.Add(name, "true");
                else f.Add(name, words[++i]);
            }
        }
        foreach (var (name, value) in command.Args)
        {
            if (f.Has(name)) continue;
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
        return f;
    }

    public IReadOnlyList<(string Name, string Value)> Items => _list;

    public void Add(string name, string value) => _list.Add((name, value));

    public string? Get(string name)
    {
        for (var i = _list.Count - 1; i >= 0; i--)
            if (_list[i].Name == name) return _list[i].Value;
        return null;
    }

    public IReadOnlyList<string> All(string name) => _list.Where(f => f.Name == name).Select(f => f.Value).ToList();
    public bool Has(string name) => _list.Any(f => f.Name == name);
    public bool Any(params string[] names) => _list.Any(f => names.Contains(f.Name));

    /// <summary>The values of <paramref name="name"/> with comma separated lists split (<c>--column a,b --column c</c>).</summary>
    public List<string> List(string name) => All(name).SelectMany(v => v.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)).ToList();

    /// <summary>Splits the flags at each <paramref name="start"/> flag: what comes before the first one and, per start, its value and the flags that follow it.</summary>
    public (Flags Before, List<(string Id, Flags Flags)> Groups) Group(string start)
    {
        var before = new Flags();
        var groups = new List<(string Id, Flags Flags)>();
        foreach (var (name, value) in _list)
        {
            if (name == start) groups.Add((value == "true" ? "" : value, new Flags()));
            else (groups.Count > 0 ? groups[^1].Flags : before).Add(name, value);
        }
        return (before, groups);
    }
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
    public bool Interactive => Out.Interactive;
    public bool NoPreview { get; set; }

    /// <summary>The same wizard reading its flags from <paramref name="flags"/> (the flags of one <c>--dataset</c> or <c>--block</c> group).</summary>
    public Wizard With(Flags flags) => new(Service, Services, Out, Caller, flags, Ct) { _known = _known, NoPreview = NoPreview };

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
        return await Out.ConfirmAsync(message, def, flag);
    }

    /// <summary>An <c>--yes</c> confirm that does not ask when the line has it.</summary>
    public Task<bool> YesAsync(string message) => ConfirmAsync(message, "yes");

    public static List<CliPromptOption> Options(IEnumerable<string> values) => values.Select(v => new CliPromptOption(v, v)).ToList();

    // ---- lists of the server

    public async Task<List<CliPromptOption>> PermissionOptionsAsync()
    {
        var catalog = Services.GetService<IQdPermissionCatalog>();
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

    /// <summary>The text file at <paramref name="path"/> in the server's file storage (the filesystem plugin's <see cref="IFileStorageProvider"/>, resolved now); refused when the server has none.</summary>
    public Task<string> ReadFileAsync(string path, string flag) => ReadStoredFileAsync(Services, path, flag, Ct);

    internal static async Task<string> ReadStoredFileAsync(IServiceProvider services, string path, string flag, CancellationToken ct)
    {
        var storage = services.GetService<IFileStorageProvider>() ?? throw ReportException.Of("invalid_parameter", $"--{flag} needs the server's file storage and there is no file storage (mount the filesystem plugin)");
        try
        {
            if (!await storage.ExistsAsync(path, ct)) throw ReportException.Of("invalid_parameter", $"--{flag}: the file \"{path}\" does not exist in the file storage");
            return await storage.ReadFileAsync(path, ct);
        }
        catch (Exception ex) when (ex is not (ReportException or OperationCanceledException))
        {
            throw ReportException.Of("invalid_parameter", $"--{flag}: cannot read \"{path}\": {ex.Message}");
        }
    }

    public static string Json(object value) => JsonSerializer.Serialize(value, ReportsJson.Options);
    public static JsonNode Node(object value) => JsonNode.Parse(JsonSerializer.Serialize(value, ReportsJson.Options))!;
}
