using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;

namespace Qodalis.Cli.Secrets;

/// <summary>A person: a signed-in user, an API token's owner, or an anonymous caller (no ids). <see cref="Admin"/>: holds the global <c>secrets:admin</c>.</summary>
public sealed record CliSecretPerson : CliSecretSubject
{
    public string? UserId { get; init; }
    public string? UserName { get; init; }
    public IReadOnlyList<string>? Groups { get; init; }
    public string? TokenId { get; init; }
    public bool Admin { get; init; }
}

/// <summary>Code that is not a person: a plugin (a setting counts as its provider's plugin, a connection as <c>connection:&lt;name&gt;</c>) or a flow.</summary>
public sealed record CliSecretMachine(string Kind, string Id) : CliSecretSubject;

public abstract record CliSecretSubject;

/// <summary>One level of the chain a secret's rules come from: the secret itself, then each folder above it.</summary>
public sealed record CliSecretLevel(string Path, IReadOnlyList<CliSecretRule> Rules, bool Inherit);

/// <summary>The answer of <see cref="CliSecretAccess.Evaluate"/>: <see cref="Reason"/> is <c>admin</c>, <c>no_person_rules</c>, <c>rule</c>, <c>baseline</c>, <c>owner</c>, <c>managed</c>, <c>cut</c> or <c>denied</c>.</summary>
public sealed record CliSecretAccessDecision(bool Allowed, string Reason, IReadOnlyList<string> Effective);

/// <summary>
/// The one decision of the vault's access rules (spec 1b.4). Every path (routes, commands, scoped views, settings, connections, flows, choices, lists and counts,
/// export) asks <see cref="Evaluate"/>; nothing else decides.
/// </summary>
public static class CliSecretAccess
{
    /// <summary>What a rule that lists an action also gives (the <c>implies</c> table of the fixture).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Implies = new Dictionary<string, string[]>
    {
        ["use"] = ["use"],
        ["read"] = ["read"],
        ["reveal"] = ["read", "reveal"],
        ["write"] = ["use", "read", "write"],
        ["admin"] = ["use", "read", "reveal", "write", "admin"],
    };

    /// <summary>The levels that count: from the secret up, ending at the first level that does not inherit.</summary>
    public static List<CliSecretLevel> EffectiveLevels(IEnumerable<CliSecretLevel> levels)
    {
        var output = new List<CliSecretLevel>();
        foreach (var level in levels)
        {
            output.Add(level);
            if (!level.Inherit) break;
        }
        return output;
    }

    private static bool Grants(CliSecretRule rule, string action) => rule.Actions.Any(a => Implies.TryGetValue(a, out var implied) && implied.Contains(action));

    private static bool IsPersonRule(CliSecretRule rule) => rule.Subject.Kind is "user" or "group" or "token";

    private static bool MatchesPerson(CliSecretRule rule, CliSecretPerson person) => rule.Subject.Kind switch
    {
        "user" => (person.UserId != null && person.UserId == rule.Subject.Id) || (person.UserName != null && person.UserName == rule.Subject.Id),
        "group" => person.Groups?.Contains(rule.Subject.Id) == true,
        "token" => person.TokenId != null && person.TokenId == rule.Subject.Id,
        _ => false,
    };

    /// <summary>May this subject do this action on a secret whose rules come from <paramref name="levels"/> (ordered from the secret up).</summary>
    public static CliSecretAccessDecision Evaluate(IEnumerable<CliSecretLevel> levels, CliSecretSubject subject, string action, string? owner = null, bool managed = false)
    {
        var effectiveLevels = EffectiveLevels(levels);
        var effective = effectiveLevels.Select(l => l.Path).ToList();
        var rules = effectiveLevels.SelectMany(l => l.Rules).ToList();
        if (subject is CliSecretPerson person)
        {
            if (person.Admin) return new(true, "admin", effective);
            var personRules = rules.Where(IsPersonRule).ToList();
            if (personRules.Count == 0 || managed) return new(true, "no_person_rules", effective);
            var ok = personRules.Any(r => MatchesPerson(r, person) && Grants(r, action));
            return new(ok, ok ? "rule" : "denied", effective);
        }
        var machine = (CliSecretMachine)subject;
        if (managed) return new(true, "managed", effective);
        if (machine.Kind == "plugin" && owner != null && owner == machine.Id) return new(true, "owner", effective);
        if (rules.Any(r => r.Subject.Kind == machine.Kind && r.Subject.Id == machine.Id && Grants(r, action))) return new(true, "rule", effective);
        if (effectiveLevels.Any(l => !l.Inherit)) return new(false, "cut", effective);
        return new(true, "baseline", effective);
    }

    /// <summary>The subject a consumer string stands for (<c>plugin:&lt;id&gt;</c>, <c>flow:&lt;id&gt;</c>, <c>setting:&lt;provider&gt;/&lt;section&gt;/&lt;key&gt;</c>, <c>connection:&lt;name&gt;</c>).</summary>
    public static CliSecretMachine SubjectOfConsumer(string consumer)
    {
        var colon = consumer.IndexOf(':');
        var kind = colon < 0 ? consumer : consumer[..colon];
        var rest = colon < 0 ? "" : consumer[(colon + 1)..];
        return kind switch
        {
            "flow" => new("flow", rest),
            "plugin" => new("plugin", rest),
            "setting" => new("plugin", rest.Split('/')[0]),
            "connection" => new("plugin", $"connection:{rest}"),
            _ => new("plugin", consumer),
        };
    }

    /// <summary>Checks the rules of a write: a list of at most 100 rules, each with a known kind, an id of 1 to 200 characters and known actions. The problem, or the clean rules (actions in the order of the action list).</summary>
    public static (string? Problem, List<CliSecretRule>? Rules) CheckRules(JsonNode? value)
    {
        if (value is not JsonArray array) return ("rules is a list", null);
        if (array.Count > 100) return ("at most 100 rules", null);
        var output = new List<CliSecretRule>();
        for (var i = 0; i < array.Count; i++)
        {
            var rule = array[i] as JsonObject;
            var subject = rule?["subject"] as JsonObject;
            var kind = subject?["kind"] is JsonValue k && k.TryGetValue<string>(out var ks) ? ks : null;
            var id = subject?["id"] is JsonValue d && d.TryGetValue<string>(out var ds) ? ds : null;
            if (kind == null || !CliSecretRuleKinds.Subjects.Contains(kind)) return ($"rules.{i}.subject.kind is one of {string.Join(", ", CliSecretRuleKinds.Subjects)}", null);
            if (id == null || id.Length < 1 || id.Length > 200 || id.Any(c => c <= '\u001f')) return ($"rules.{i}.subject.id is a name of 1 to 200 characters", null);
            var actions = (rule!["actions"] as JsonArray)?.Select(a => a is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).ToList();
            if (actions == null || actions.Count == 0 || actions.Any(a => a == null || !CliSecretRuleKinds.Actions.Contains(a)))
                return ($"rules.{i}.actions lists some of {string.Join(", ", CliSecretRuleKinds.Actions)}", null);
            output.Add(new CliSecretRule { Subject = new CliSecretRuleSubject { Kind = kind, Id = id }, Actions = [.. CliSecretRuleKinds.Actions.Where(a => actions.Contains(a))] });
        }
        return (null, output);
    }
}
