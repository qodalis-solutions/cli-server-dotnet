using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cronos;
using Qodalis.Server.Abstractions.Helpers;
using Qodalis.Server.Abstractions.Jobs;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;
using ParameterList = Qodalis.Server.Parameters.Parameters;

namespace Qodalis.Server.Plugin.Jobs.Definitions;

/// <summary>A job's origin: <c>ui</c> (made in the Console, the terminal or the API), <c>file</c> (a definition file), or <c>code</c> (not a runtime job).</summary>
public static class JobOrigins
{
    public const string Ui = "ui", File = "file", Code = "code";
}

/// <summary>A problem of a job definition: an error unless <c>Severity</c> says otherwise (a definition is valid when none is an error).</summary>
public sealed record JobIssue(string Code, string Field, string Message, string Severity = "error");

/// <summary>
/// The definition of a job defined at runtime (contract 2026-12-24-flows-and-events-design.md section 17): its keys, the canonical form and the validation. A definition is a
/// <see cref="JsonObject"/> in camelCase (<c>timeZone</c>, <c>onEvent</c>, <c>notifyOnFailure</c>, <c>run.expectStatus</c>); YAML writes the same keys in snake_case
/// (<see cref="JobYaml"/>).
/// </summary>
public static class JobDefinitionModel
{
    public static readonly Regex NamePattern = new(@"^[a-z][a-z0-9-]{0,59}\z", RegexOptions.CultureInvariant);

    /// <summary>Names the API's routes take.</summary>
    public static readonly IReadOnlyList<string> ReservedNames = ["schema", "yaml", "import"];

    public const int MinIntervalMs = 10_000;
    public const string DefaultTimeout = "5m";
    public const double MaxTimeoutMs = 86_400_000;

    /// <summary>The keys of a definition, in the order they are written.</summary>
    public static readonly IReadOnlyList<string> Keys =
        ["name", "title", "description", "enabled", "schedule", "timeZone", "interval", "onEvent", "filter", "permissions", "params", "run", "retry", "timeout", "overlap", "notifyOnFailure", "group", "tags"];

    public static readonly IReadOnlyList<string> RetryKeys = ["times", "delay", "strategy"];
    public static readonly IReadOnlyList<string> RetryStrategies = ["fixed", "linear", "exponential"];
    public static readonly IReadOnlyList<string> Overlaps = ["skip", "queue", "cancel"];

    private static readonly Regex PermissionPattern = new(@"^[A-Za-z0-9_.:*-]{1,100}\z", RegexOptions.CultureInvariant);
    private static readonly Regex EventPattern = new(@"^[A-Za-z][A-Za-z0-9_.-]*(:([A-Za-z0-9_.-]+|\*))*\z", RegexOptions.CultureInvariant);
    private static readonly Regex IntervalPattern = new(@"^([0-9]+)(s|m|h|d)\z", RegexOptions.CultureInvariant);
    private static readonly Regex CronField = new(@"^[0-9*/,\-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex CronItem = new(@"^(\*|([0-9]+)(?:-([0-9]+))?)(?:/([0-9]+))?\z", RegexOptions.CultureInvariant);
    private static readonly (int Min, int Max)[] CronRanges = [(0, 59), (0, 23), (1, 31), (1, 12), (0, 7)];

    private const string DurationHelp = "a duration such as 30s, 5m, 2h or 1d";

    private static JobIssue Issue(string code, string field, string message) => new(code, field, message);

    // ------------------------------------------------------------------------------------------------ helpers shared with the service

    /// <summary>The scheduler's job id of a runtime job.</summary>
    public static string JobIdOf(string name) => "def:" + name;

    /// <summary>The name of a scheduler job id (<c>def:</c> is dropped).</summary>
    public static string NameOfJobId(string id) => id.StartsWith("def:", StringComparison.Ordinal) ? id[4..] : id;

    /// <summary>The kind a definition runs on (<c>run.type</c>; <c>command</c> without one).</summary>
    public static string KindOf(JsonObject definition) => definition["run"] is JsonObject run && FlowExpression.IsString(run["type"], out var type) ? type : "command";

    /// <summary>The keys of <c>run</c> a kind reads.</summary>
    public static IReadOnlyList<string> RunKeys(string type) => RunKinds.KeysOf(type);

    public static bool HasErrors(IEnumerable<JobIssue> issues) => issues.Any(i => i.Severity == "error");

    /// <summary>Whether a step type of the flows registry can be a job's kind (see <see cref="RunKinds.IsActionKind"/>).</summary>
    public static bool IsActionKind(string type, IReadOnlyList<string> ports) => RunKinds.IsActionKind(type, ports);

    // ------------------------------------------------------------------------------------------------ durations, cron

    /// <summary>An interval or duration (<c>30s</c>, <c>5m</c>, <c>2h</c>, <c>1d</c>) in milliseconds; null when it is not one or is not positive.</summary>
    public static double? ParseIntervalMs(string? text)
    {
        if (text == null) return null;
        var m = IntervalPattern.Match(text);
        if (!m.Success) return null;
        var value = double.Parse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (value <= 0) return null;
        return value * m.Groups[2].Value switch { "s" => 1_000d, "m" => 60_000d, "h" => 3_600_000d, _ => 86_400_000d };
    }

    /// <summary>The problem of a 5-field cron expression (<c>*</c>, lists, ranges, steps; digits only), or null (as the flows plugin checks it).</summary>
    public static string? CronProblem(string text)
    {
        var fields = Regex.Split(text.Trim(JsWhite), @"\s+");
        if (fields.Length != 5) return "a cron expression has 5 fields: minute hour day-of-month month day-of-week";
        for (var i = 0; i < 5; i++)
        {
            var (min, max) = CronRanges[i];
            if (!CronField.IsMatch(fields[i])) return $"field {i + 1} may only hold digits, *, /, , and -";
            foreach (var item in fields[i].Split(','))
            {
                var m = CronItem.Match(item);
                if (!m.Success) return $"field {i + 1} has an invalid part \"{item}\"";
                var step = m.Groups[4];
                if (step.Success && Digits(step.Value) < 1) return $"field {i + 1} has a step of 0";
                if (m.Groups[1].Value == "*") continue;
                var a = Digits(m.Groups[2].Value);
                var hi = m.Groups[3];
                var b = hi.Success ? Digits(hi.Value) : a;
                if (a < min || a > max || b < min || b > max) return $"field {i + 1} must be from {min} to {max}";
                if (hi.Success && a > b) return $"field {i + 1} has the range {a}-{b} backwards";
            }
        }
        try
        {
            CronExpression.Parse(string.Join(' ', fields), CronFormat.Standard);
        }
        catch (CronFormatException)
        {
            return "not a valid cron expression";
        }
        return null;
    }

    private static readonly char[] JsWhite = [.. " \t\n\v\f\r", (char)0xa0, (char)0x1680, (char)0x2028, (char)0x2029, (char)0x202f, (char)0x205f, (char)0x3000, (char)0xfeff, .. Enumerable.Range(0x2000, 11).Select(c => (char)c)];

    private static double Digits(string text) => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>Whether <paramref name="zone"/> is a time zone this runtime knows (an IANA name such as <c>Europe/Bucharest</c>).</summary>
    public static bool IsValidTimeZone(JsonNode? zone) =>
        FlowExpression.IsString(zone, out var text) && text.Trim().Length > 0 && TimeZoneInfo.TryFindSystemTimeZoneById(text, out _);

    // ------------------------------------------------------------------------------------------------ canonical form

    private static bool Empty(JsonNode? value) => value == null || (FlowExpression.IsString(value, out var s) && s.Length == 0);

    /// <summary>
    /// Drops what is empty or null, turns a single <c>expectStatus</c> into a list and a bare parameter list into the canonical one: the stored shape. Unknown keys are kept
    /// (validation reports them). The result shares nothing with <paramref name="raw"/>.
    /// </summary>
    public static JsonObject Canonicalize(JsonNode? raw)
    {
        var output = new JsonObject();
        if (raw is not JsonObject source) return output;
        foreach (var (key, value) in source)
        {
            if (Empty(value)) continue;
            if (value is JsonArray { Count: 0 } && key != "commands") continue;
            if (key == "run" && value is JsonObject run)
            {
                var canonical = new JsonObject();
                foreach (var (k, v) in run)
                {
                    if (Empty(v)) continue;
                    if (k == "expectStatus" && v is not JsonArray) canonical[k] = new JsonArray(v!.DeepClone());
                    else if (k is "with" or "headers" && v is JsonObject { Count: 0 }) continue;
                    else canonical[k] = v!.DeepClone();
                }
                output["run"] = canonical;
            }
            else if (key == "retry" && value is JsonObject retry)
            {
                var kept = new JsonObject();
                foreach (var (k, v) in retry)
                    if (!Empty(v)) kept[k] = v!.DeepClone();
                if (kept.Count > 0) output["retry"] = kept;
            }
            else if (key == "params" && value is JsonArray list)
            {
                var plain = list.All(p => p is JsonObject o && FlowExpression.IsString(o["name"], out _) && FlowExpression.IsString(o["type"], out _));
                output["params"] = plain ? ParameterList.Canonicalize(list) : list.DeepClone();
            }
            else output[key] = value!.DeepClone();
        }
        return output;
    }

    // ------------------------------------------------------------------------------------------------ validation

    /// <summary>JavaScript's <c>String(value)</c> for the values a definition may hold.</summary>
    private static string JsString(JsonNode? value) => value switch
    {
        null => "null",
        JsonArray a => string.Join(",", a.Select(i => i == null ? "" : JsString(i))),
        JsonObject => "[object Object]",
        _ when FlowExpression.IsString(value, out var s) => s,
        _ when FlowExpression.IsBool(value, out var b) => b ? "true" : "false",
        _ when FlowExpression.IsNumber(value, out var n) => QdJavaScript.NumberToString(n),
        _ => "",
    };

    private static bool IsInteger(JsonNode? value, int min, int max) => FlowExpression.IsNumber(value, out var n) && n == Math.Floor(n) && n >= min && n <= max;

    /// <summary>
    /// Checks a canonical definition; the issues are all errors except where noted. A definition is valid when none has severity <c>error</c>.
    /// <paramref name="context"/> says what the flows plugin gives (the registry of actions) and whether to defer what needs it.
    /// </summary>
    public static List<JobIssue> Validate(JsonObject definition, RunKindContext? context = null)
    {
        context ??= new RunKindContext();
        var issues = new List<JobIssue>();
        var d = definition;
        foreach (var (key, _) in d)
            if (!Keys.Contains(key)) issues.Add(Issue("invalid_field", key, $"{key} is not a setting of a job"));

        void Text(string key, int max)
        {
            if (d.ContainsKey(key) && !(FlowExpression.IsString(d[key], out var s) && s.Length <= max)) issues.Add(Issue("invalid_field", key, $"{key} must be text of at most {max} characters"));
        }

        if (!FlowExpression.IsString(d["name"], out var name) || name.Length == 0) issues.Add(Issue("missing_field", "name", "name is required"));
        else if (!NamePattern.IsMatch(name) || ReservedNames.Contains(name))
            issues.Add(Issue("invalid_field", "name", $"{name} is not a valid job name (lower case letters, digits and -, starting with a letter, at most 60; not {string.Join(", ", ReservedNames)})"));
        Text("title", 200);
        Text("description", 2000);
        Text("group", 64);
        if (d.ContainsKey("enabled") && !FlowExpression.IsBool(d["enabled"], out _)) issues.Add(Issue("invalid_field", "enabled", "enabled must be true or false"));
        if (d.ContainsKey("notifyOnFailure") && !FlowExpression.IsBool(d["notifyOnFailure"], out _)) issues.Add(Issue("invalid_field", "notifyOnFailure", "notifyOnFailure must be true or false"));

        // When it runs: one of schedule, interval, onEvent, or none
        var whens = new[] { "schedule", "interval", "onEvent" }.Where(d.ContainsKey).ToList();
        if (whens.Count > 1) issues.Add(Issue("invalid_field", whens[1], $"set only one of schedule, interval and on_event (not {string.Join(" and ", whens)})"));
        if (d.ContainsKey("timeZone") && !d.ContainsKey("schedule")) issues.Add(Issue("invalid_field", "timeZone", "time_zone goes with schedule"));
        if (d.ContainsKey("schedule"))
        {
            if (!FlowExpression.IsString(d["schedule"], out var schedule)) issues.Add(Issue("invalid_field", "schedule", "schedule must be a cron expression"));
            else if (CronProblem(schedule) is { } problem) issues.Add(Issue("invalid_field", "schedule", $"schedule must be a valid cron expression ({problem})"));
        }
        if (d.ContainsKey("timeZone") && !IsValidTimeZone(d["timeZone"])) issues.Add(Issue("invalid_field", "timeZone", "time_zone must be an IANA time zone such as Europe/Bucharest"));
        if (d.ContainsKey("interval"))
        {
            var ms = FlowExpression.IsString(d["interval"], out var interval) ? ParseIntervalMs(interval) : null;
            if (ms == null) issues.Add(Issue("invalid_field", "interval", $"interval must be {DurationHelp}"));
            else if (ms < MinIntervalMs) issues.Add(Issue("invalid_field", "interval", "interval must be at least 10s"));
        }
        if (d.ContainsKey("onEvent") && !(FlowExpression.IsString(d["onEvent"], out var onEvent) && onEvent.Length <= 100 && EventPattern.IsMatch(onEvent)))
            issues.Add(Issue("invalid_field", "onEvent", "on_event must be an event type such as job:failed, or a namespace such as user:*"));
        if (d.ContainsKey("filter"))
        {
            if (!d.ContainsKey("onEvent")) issues.Add(Issue("invalid_field", "filter", "filter goes with on_event"));
            else if (!FlowExpression.IsString(d["filter"], out var filter)) issues.Add(Issue("invalid_field", "filter", "filter must be an expression"));
            else if (context.Actions == null)
            {
                if (!context.DeferActions) issues.Add(Issue("flows_required", "filter", "a filter needs the flows plugin (it evaluates the expression)"));
            }
            else if (context.Actions.CheckExpression(filter) is { } problem) issues.Add(Issue("invalid_expression", "filter", $"filter: {problem}"));
        }

        // permissions
        var permissions = new List<string>();
        if (d.ContainsKey("permissions"))
        {
            if (d["permissions"] is not JsonArray list || list.Any(p => !(FlowExpression.IsString(p, out var s) && PermissionPattern.IsMatch(s))))
                issues.Add(Issue("invalid_field", "permissions", "permissions must be a list of permission names"));
            else permissions = [.. list.Select(p => ((JsonValue)p!).GetValue<string>())];
        }

        // params
        foreach (var p in ParameterList.Validate(d["params"], "params")) issues.Add(Issue(p.Code, p.Field, p.Message));
        if (d["params"] is JsonArray parameters && (d.ContainsKey("schedule") || d.ContainsKey("interval") || d.ContainsKey("onEvent")))
        {
            for (var i = 0; i < parameters.Count; i++)
            {
                if (parameters[i] is JsonObject p && FlowExpression.IsBool(p["required"], out var required) && required && p["default"] == null)
                    issues.Add(Issue("invalid_field", $"params.{i}.required", $"{JsString(p["name"])} is required and has no default, but a scheduled, interval or event run has no one to ask: give it a default"));
            }
        }

        // run
        if (!d.ContainsKey("run")) issues.Add(Issue("missing_field", "run", "run is required"));
        else if (d["run"] is not JsonObject run) issues.Add(Issue("invalid_field", "run", "run must be an object with a type"));
        else
        {
            foreach (var i in RunKinds.ValidateRun(run, context, permissions)) issues.Add(new JobIssue(i.Code, i.Field, i.Message, i.Severity));
            CheckTemplates(run, "run", TemplateRoots(d, context), issues, context);
        }

        // retry, timeout, overlap, tags
        if (d.ContainsKey("retry"))
        {
            if (d["retry"] is not JsonObject retry) issues.Add(Issue("invalid_field", "retry", "retry must be an object { times, delay, strategy }"));
            else
            {
                foreach (var (key, _) in retry)
                    if (!RetryKeys.Contains(key)) issues.Add(Issue("invalid_field", $"retry.{key}", $"retry.{key} is not a setting of retry"));
                if (retry.ContainsKey("times") && !IsInteger(retry["times"], 0, 10)) issues.Add(Issue("invalid_field", "retry.times", "retry.times must be a whole number from 0 to 10"));
                if (retry.ContainsKey("delay") && !(FlowExpression.IsString(retry["delay"], out var delay) && ParseIntervalMs(delay) != null))
                    issues.Add(Issue("invalid_field", "retry.delay", $"retry.delay must be {DurationHelp}"));
                if (retry.ContainsKey("strategy") && !RetryStrategies.Contains(JsString(retry["strategy"]))) issues.Add(Issue("invalid_field", "retry.strategy", "retry.strategy must be fixed, linear or exponential"));
            }
        }
        if (d.ContainsKey("timeout"))
        {
            var ms = FlowExpression.IsString(d["timeout"], out var timeout) ? ParseIntervalMs(timeout) : null;
            if (ms == null) issues.Add(Issue("invalid_field", "timeout", $"timeout must be {DurationHelp}"));
            else if (ms > MaxTimeoutMs) issues.Add(Issue("invalid_field", "timeout", "timeout is at most 24h"));
        }
        if (d.ContainsKey("overlap") && !Overlaps.Contains(JsString(d["overlap"]))) issues.Add(Issue("invalid_field", "overlap", "overlap must be skip, queue or cancel"));
        if (d.ContainsKey("tags") && TagsProblem(d["tags"]) is { } tags) issues.Add(Issue("invalid_field", "tags", tags));
        return issues;
    }

    /// <summary>The problem of a job's tags (as <see cref="QdJobTags"/> normalizes them), or null.</summary>
    private static string? TagsProblem(JsonNode? value)
    {
        if (value == null) return null;
        if (value is not JsonArray array) return "tags must be an array of strings";
        var texts = new List<string>();
        foreach (var item in array)
        {
            if (!FlowExpression.IsString(item, out var s)) return "tags must be an array of strings";
            texts.Add(s);
        }
        try
        {
            QdJobTags.Normalize(texts);
            return null;
        }
        catch (ArgumentException e)
        {
            return e.Message.Split(" (Parameter")[0];
        }
    }

    /// <summary>The names a template of this job may read: <c>secrets</c> only when the flows plugin is there, <c>event</c> only for an <c>on_event</c> job.</summary>
    public static List<string> TemplateRoots(JsonObject definition, RunKindContext context) =>
        ["params", "job", "run", .. (definition.ContainsKey("onEvent") ? new[] { "event" } : []), .. (context.Actions != null && SecretKinds.Contains(KindOf(definition)) ? new[] { "secrets" } : [])];

    /// <summary>The kinds of job whose templates may read <c>secrets</c> (contract section 22.2): the two that send a value out of the process.</summary>
    public static readonly IReadOnlyList<string> SecretKinds = ["command", "http"];

    /// <summary>Checks every text below <c>run</c> as a template (it parses, reads only the allowed names); keys are not templates.</summary>
    private static void CheckTemplates(JsonNode? value, string field, List<string> allowed, List<JobIssue> issues, RunKindContext context)
    {
        if (FlowExpression.IsString(value, out var text))
        {
            if (!text.Contains("{{", StringComparison.Ordinal)) return;
            if (FlowExpression.CheckTemplate(text) is { } error)
            {
                issues.Add(Issue("invalid_expression", field, $"{field}: {error.Message} (position {error.Position})"));
                return;
            }
            var roots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in FlowExpression.ParseTemplate(text).Parts)
            {
                if (part.Node == null) continue;
                FlowExpression.ExpressionRoots(part.Node, roots);
                if (FlowExpression.ReadsSecrets(part.Node) && !FlowExpression.IsBareSecretReference(part.Node)) issues.Add(Issue("secret_expression", field, $"{field}: {FlowExpression.SecretExpressionMessage}"));
            }
            foreach (var root in roots)
            {
                if (allowed.Contains(root)) continue;
                if (root == "secrets" && context.Actions != null) issues.Add(Issue("secret_not_allowed", field, $"{field}: only a command or an HTTP job can read secrets"));
                else if (root == "secrets" && context.Actions == null)
                {
                    if (!context.DeferActions) issues.Add(Issue("flows_required", field, $"{field}: secrets need the flows plugin"));
                }
                else issues.Add(Issue("invalid_expression", field, $"{field}: {root} is not available here (use {string.Join(", ", allowed)})"));
            }
        }
        else if (value is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++) CheckTemplates(array[i], $"{field}.{i}", allowed, issues, context);
        }
        else if (value is JsonObject obj)
        {
            foreach (var (key, item) in obj) CheckTemplates(item, $"{field}.{key}", allowed, issues, context);
        }
    }
}
