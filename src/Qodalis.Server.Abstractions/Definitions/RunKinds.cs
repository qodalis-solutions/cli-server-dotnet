using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Definitions;

/// <summary>A problem of a run definition, in the shape flows and jobs report issues (an error unless <c>Severity</c> says otherwise).</summary>
public sealed record RunKindIssue(string Code, string Field, string Message, string Severity = "error");

/// <summary>An action a run can name besides the three kinds: what the registry knows of a step type of the flows plugin.</summary>
public sealed record RunActionKind(string Type, string Title, bool Available, IReadOnlyList<string> Ports, IReadOnlyList<string> RequiredPermissions, JsonObject? ConfigSchema = null);

/// <summary>A problem of an action's settings: <c>Field</c> is relative to the settings (empty for the whole object).</summary>
public sealed record RunActionConfigIssue(string Field, string Message);

/// <summary>
/// The actions a run may name (the step registry of the flows plugin implements it). Without an implementation there is no flows plugin: what needs one
/// is reported as <c>flows_required</c>, unless the check is <see cref="RunKindContext.DeferActions">deferred</see>.
/// </summary>
public interface IRunActionRegistry
{
    /// <summary>A step type of the registry (availability, ports, permissions); null for an unknown type.</summary>
    RunActionKind? Kind(string type);

    /// <summary>The problems of a step type's settings (none when they are fine).</summary>
    IReadOnlyList<RunActionConfigIssue> CheckConfig(string type, JsonObject config);

    /// <summary>The problem of an expression, or null.</summary>
    string? CheckExpression(string expression);
}

/// <summary>What the validation of a run knows of the world.</summary>
/// <param name="Actions">Null when the flows plugin is not installed.</param>
/// <param name="DeferActions">Without <paramref name="Actions"/>, do not report what needs them (a file read at startup, before the flows plugin has mounted).</param>
public sealed record RunKindContext(IRunActionRegistry? Actions = null, bool DeferActions = false);

/// <summary>
/// The kinds of "what to run" a runtime job and a custom action share: <c>command</c>, <c>http</c> and <c>flow</c>, and any other action of the flows registry
/// (<c>messaging.send</c>). One check of their fields, so a job and an action accept exactly the same <c>run</c>. Texts may be templates (<c>{{ ... }}</c>): a URL
/// or method with a template is checked after it is rendered, not here.
/// </summary>
public static class RunKinds
{
    public const string Command = "command";
    public const string Http = "http";
    public const string Flow = "flow";
    public const int MaxCommands = 50;

    public static readonly IReadOnlyList<string> Types = [Command, Http, Flow];
    public static readonly IReadOnlyList<string> HttpMethods = ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD"];

    private static readonly IReadOnlyDictionary<string, string[]> Keys = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        [Command] = ["type", "commands", "continueOnError"],
        [Http] = ["type", "method", "url", "headers", "body", "expectStatus"],
        [Flow] = ["type", "flow", "input", "wait"],
    };

    private static readonly Regex StatusPattern = new(@"^([1-5]xx|[1-5][0-9]{2})\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex ControlOrTrigger = new(@"^(trigger|control)\.", RegexOptions.CultureInvariant);

    /// <summary>The keys of <c>run</c> a kind reads (a plugin's step type has <c>with</c>).</summary>
    public static IReadOnlyList<string> KeysOf(string type) => Keys.TryGetValue(type, out var keys) ? keys : ["type", "with"];

    /// <summary>
    /// Whether a step type of the flows registry can be a run's kind: an action (not a trigger or a control step), not <c>action.command</c> or <c>action.http</c>
    /// (those are the kinds <c>command</c> and <c>http</c>), with the port <c>out</c> and at most <c>error</c> besides.
    /// </summary>
    public static bool IsActionKind(string type, IReadOnlyList<string> ports)
    {
        if (ControlOrTrigger.IsMatch(type) || type is "action.command" or "action.http") return false;
        return ports.Contains("out") && ports.All(p => p is "out" or "error");
    }

    private static RunKindIssue Issue(string code, string field, string message) => new(code, field, message);

    private static bool IsIntegerInRange(JsonNode? node, int min, int max) =>
        FlowExpression.IsNumber(node, out var d) && d == Math.Floor(d) && d >= min && d <= max;

    /// <summary>The problems of the fields of a <c>command</c>, <c>http</c> or <c>flow</c> run (<c>run.type</c> itself is the caller's to check). <paramref name="field"/> prefixes the paths.</summary>
    public static List<RunKindIssue> Validate(JsonObject run, string field = "run")
    {
        var output = new List<RunKindIssue>();
        string At(string key) => $"{field}.{key}";
        var type = FlowExpression.IsString(run["type"], out var t) ? t : null;
        if (type == Command)
        {
            if (run["commands"] is not JsonArray { Count: > 0 } commands) output.Add(Issue("missing_field", At("commands"), "run.commands needs at least one command"));
            else if (commands.Count > MaxCommands || commands.Any(c => !FlowExpression.IsString(c, out var s) || s.Trim().Length == 0 || s.Length > 4000))
                output.Add(Issue("invalid_field", At("commands"), $"run.commands must be a list of at most {MaxCommands} command lines"));
            if (run.ContainsKey("continueOnError") && !FlowExpression.IsBool(run["continueOnError"], out _)) output.Add(Issue("invalid_field", At("continueOnError"), "run.continue_on_error must be true or false"));
        }
        else if (type == Http)
        {
            if (!FlowExpression.IsString(run["url"], out var url) || url.Trim().Length == 0) output.Add(Issue("missing_field", At("url"), "run.url is required"));
            else if (!url.Contains("{{", StringComparison.Ordinal) && !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"))
                output.Add(Issue("invalid_field", At("url"), "run.url must be an http or https URL"));
            if (run.ContainsKey("method") && !(FlowExpression.IsString(run["method"], out var method) && (method.Contains("{{", StringComparison.Ordinal) || HttpMethods.Contains(method.ToUpperInvariant()))))
                output.Add(Issue("invalid_field", At("method"), $"run.method must be {string.Join(", ", HttpMethods)}"));
            if (run.ContainsKey("headers") && !(run["headers"] is JsonObject headers && headers.All(h => FlowExpression.IsString(h.Value, out _))))
                output.Add(Issue("invalid_field", At("headers"), "run.headers must be an object of text values"));
            if (run.ContainsKey("expectStatus"))
            {
                var ok = run["expectStatus"] is JsonArray statuses && statuses.All(s => IsIntegerInRange(s, 100, 599) || (FlowExpression.IsString(s, out var text) && StatusPattern.IsMatch(text)));
                if (!ok) output.Add(Issue("invalid_field", At("expectStatus"), "run.expect_status must be a list of statuses such as 200 or 2xx"));
            }
        }
        else if (type == Flow)
        {
            if (!FlowExpression.IsString(run["flow"], out var flow) || flow.Trim().Length == 0) output.Add(Issue("missing_field", At("flow"), "run.flow is required (the name of a flow)"));
            if (run.ContainsKey("input") && run["input"] is not JsonObject) output.Add(Issue("invalid_field", At("input"), "run.input must be an object"));
            if (run.ContainsKey("wait") && !FlowExpression.IsBool(run["wait"], out _)) output.Add(Issue("invalid_field", At("wait"), "run.wait must be true or false"));
        }
        return output;
    }

    /// <summary>
    /// The problems of a whole run definition of any kind: its <c>type</c>, the keys it may have, the fields of a built-in kind (<see cref="Validate"/>, plus what each
    /// needs: <c>http:request</c> for <c>http</c>, <c>flows:run</c> and the flows plugin for <c>flow</c>) and, for a step type of the registry (any action: a type with a dot),
    /// its availability, ports, permissions and settings. A permission a kind needs but <paramref name="permissions"/> lacks is <c>missing_field</c> on
    /// <paramref name="permissionsField"/>. <c>command</c> needs no permission here: each command checks its own when it runs.
    /// </summary>
    public static List<RunKindIssue> ValidateRun(JsonObject run, RunKindContext context, IReadOnlyCollection<string> permissions, string field = "run", string permissionsField = "permissions")
    {
        var output = new List<RunKindIssue>();
        string At(string key) => $"{field}.{key}";
        void Needs(string permission, string why)
        {
            if (!permissions.Contains(permission)) output.Add(Issue("missing_field", permissionsField, $"{why} needs {permission} in permissions"));
        }

        if (!FlowExpression.IsString(run["type"], out var type) || type.Length == 0)
        {
            output.Add(Issue("missing_field", At("type"), "run.type is required (command, http, flow or a step type)"));
            return output;
        }
        var keys = KeysOf(type);
        foreach (var (key, _) in run)
            if (!keys.Contains(key)) output.Add(Issue("invalid_field", At(key), $"run.{key} is not a setting of a {type} job"));
        if (type is Command or Http or Flow)
        {
            output.AddRange(Validate(run, field));
            if (type == Http) Needs("http:request", "an HTTP job");
            if (type == Flow)
            {
                Needs("flows:run", "a flow job");
                if (context.Actions == null && !context.DeferActions) output.Add(Issue("flows_required", At("type"), "a flow job needs the flows plugin"));
            }
        }
        else if (type.Contains('.'))
        {
            if (context.Actions == null)
            {
                if (!context.DeferActions) output.Add(Issue("flows_required", At("type"), $"{type} is a step of the flows plugin, which is not installed"));
                return output;
            }
            var kind = context.Actions.Kind(type);
            if (kind == null || ControlOrTrigger.IsMatch(type) || type is "action.command" or "action.http") output.Add(Issue("invalid_field", At("type"), $"{type} is not a step type a job may run"));
            else if (!kind.Available) output.Add(Issue("invalid_field", At("type"), $"the step type {type} is not available"));
            else if (!IsActionKind(type, kind.Ports)) output.Add(Issue("invalid_field", At("type"), $"{type} branches on its ports: a job runs only actions (the port out, and error)"));
            else
            {
                foreach (var permission in kind.RequiredPermissions) Needs(permission, type);
                if (run.ContainsKey("with") && run["with"] is not JsonObject) output.Add(Issue("invalid_field", At("with"), "run.with must be an object"));
                else
                    foreach (var p in context.Actions.CheckConfig(type, run["with"] as JsonObject ?? new JsonObject()))
                        output.Add(Issue("invalid_field", At(p.Field.Length > 0 ? $"with.{p.Field}" : "with"), p.Message));
            }
        }
        else output.Add(Issue("invalid_field", At("type"), $"{type} is not a kind of job (command, http, flow or a step type such as messaging.send)"));
        return output;
    }
}
