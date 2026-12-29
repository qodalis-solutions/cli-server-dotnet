using System.Text.RegularExpressions;

namespace Qodalis.Cli.Abstractions.Secrets;

/// <summary>Who a rule is for, and what a rule can give (spec 1b.4).</summary>
public static partial class CliSecretRuleKinds
{
    /// <summary><c>user</c>, <c>group</c>, <c>plugin</c>, <c>flow</c> or <c>token</c>.</summary>
    public static readonly IReadOnlyList<string> Subjects = ["user", "group", "plugin", "flow", "token"];

    /// <summary><c>use</c> (resolve at run time), <c>read</c> (see it listed), <c>reveal</c>, <c>write</c>, <c>admin</c> (rules and deletion).</summary>
    public static readonly IReadOnlyList<string> Actions = ["use", "read", "reveal", "write", "admin"];

    /// <summary>The record of the root folder (everything) is kept among the folder records under this internal path.</summary>
    public const string RootFolder = "$root";
    public const string Use = "use";
    public const string Read = "read";
    public const string Reveal = "reveal";
    public const string Write = "write";
    public const string Admin = "admin";

    /// <summary>An environment's name (spec 1b.6): lower case letters, digits and <c>-</c>, 1 to 32 characters.</summary>
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex EnvironmentRegex();

    public static bool IsValidEnvironment(string? environment) => environment != null && EnvironmentRegex().IsMatch(environment);

    /// <summary>The key a record is stored under: the name for the base, <c>&lt;name&gt;@&lt;environment&gt;</c> for the value of an environment.</summary>
    public static string KeyOf(string name, string? environment = null) => string.IsNullOrEmpty(environment) ? name : $"{name}@{environment}";

    /// <summary>A key taken apart: the name and, for an environment record, its environment.</summary>
    public static (string Name, string? Environment) SplitKey(string key)
    {
        var at = key.LastIndexOf('@');
        return at < 0 ? (key, null) : (key[..at], key[(at + 1)..]);
    }
}

/// <summary>Who a rule names; <see cref="Label"/> is read-only, added to an answer and never stored.</summary>
public sealed class CliSecretRuleSubject
{
    public required string Kind { get; init; }
    public required string Id { get; init; }
    public string? Label { get; set; }
}

/// <summary>One rule of a folder or a secret.</summary>
public sealed class CliSecretRule
{
    public required CliSecretRuleSubject Subject { get; init; }
    public required List<string> Actions { get; init; }

    public CliSecretRule Clone() => new() { Subject = new CliSecretRuleSubject { Kind = Subject.Kind, Id = Subject.Id }, Actions = [.. Actions] };
}

/// <summary>A folder with a record of its own (a path prefix; spec 1b.4): a description and the rules of everything below it.</summary>
public sealed class CliSecretFolderRecord
{
    public required string Path { get; set; }
    public string? Description { get; set; }
    public List<CliSecretRule> Rules { get; set; } = [];

    /// <summary>False: the rules of the folders above are ignored for what is below. Default true.</summary>
    public bool Inherit { get; set; } = true;

    public string? CreatedAt { get; set; }
    public string? UpdatedAt { get; set; }

    public CliSecretFolderRecord Clone() => new()
    {
        Path = Path, Description = Description, Rules = [.. Rules.Select(r => r.Clone())], Inherit = Inherit, CreatedAt = CreatedAt, UpdatedAt = UpdatedAt,
    };
}
