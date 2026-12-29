using System.Runtime.CompilerServices;

namespace Qodalis.Server.Expressions;

/// <summary>
/// Secrets are read only as a bare reference (contract section 22.2): <c>secrets.NAME</c> or <c>secrets["NAME"]</c>, or one field of it (<c>secrets["a/b"].password</c>),
/// alone inside its placeholder.
/// </summary>
public static partial class FlowExpression
{
    public const string SecretExpressionMessage = "secrets can only be read as secrets.NAME or secrets[\"NAME\"], alone inside its {{ }}: no function, operator or index around it";

    private static readonly ConditionalWeakTable<FlowExpressionNode, object> SecretsChecked = new();

    /// <summary>
    /// Whether an expression is exactly <c>secrets.NAME</c> or <c>secrets["NAME"]</c>, or one field of it (<c>secrets["a/b"].password</c>, <c>secrets["a/b"]["password"]</c>):
    /// a secret never goes through a function, an operator, a filter or an index, so a value derived from it cannot slip past the masking.
    /// </summary>
    public static bool IsBareSecretReference(FlowExpressionNode node) => SecretNameOf(node) != null || SecretFieldOf(node) != null;

    /// <summary><c>secrets.NAME</c> or <c>secrets["NAME"]</c>: the name.</summary>
    private static string? SecretNameOf(FlowExpressionNode node) => node switch
    {
        Member { Object: Name { Key: "secrets" } } m => m.Key,
        Index { Object: Name { Key: "secrets" }, Key: Lit { Value: { } v } } when IsString(v, out var name) => name,
        _ => null,
    };

    /// <summary><c>secrets["a/b"].field</c> or <c>secrets["a/b"]["field"]</c>: the secret's name and the field (the lookup key of the secrets view is <c>name#field</c>).</summary>
    private static (string Name, string Field)? SecretFieldOf(FlowExpressionNode node)
    {
        switch (node)
        {
            case Member m when SecretNameOf(m.Object) is { } name:
                return (name, m.Key);
            case Index { Key: Lit { Value: { } v } } i when IsString(v, out var field) && SecretNameOf(i.Object) is { } name:
                return (name, field);
            default:
                return null;
        }
    }

    /// <summary>The name of the secret a bare reference reads (<c>secrets.NAME</c>, <c>secrets["NAME"]</c> or one field of it), or null for any other expression.</summary>
    public static string? SecretNameRead(FlowExpressionNode node) => SecretNameOf(node) ?? SecretFieldOf(node)?.Name;

    /// <summary>Whether a bare reference is the indexed form (<c>secrets["NAME"]</c>).</summary>
    public static bool IsIndexedSecret(FlowExpressionNode node) => node is Index;

    /// <summary>Whether an expression reads the root <c>secrets</c> at all.</summary>
    public static bool ReadsSecrets(FlowExpressionNode node) => ExpressionRoots(node).Contains("secrets");

    /// <summary>Throws when the expression reads <c>secrets</c> in any way but a bare reference (checked once per parsed expression).</summary>
    private static void CheckSecrets(FlowExpressionNode node)
    {
        if (SecretsChecked.TryGetValue(node, out _)) return;
        if (ReadsSecrets(node) && !IsBareSecretReference(node)) throw new FlowExpressionException("expression_syntax", SecretExpressionMessage, 1);
        SecretsChecked.TryAdd(node, SecretsChecked);
    }
}
