using System.Runtime.CompilerServices;

namespace Qodalis.Cli.Expressions;

/// <summary>Secrets are read only as a bare reference (contract section 22.2): <c>secrets.NAME</c> or <c>secrets["NAME"]</c>, alone inside its placeholder.</summary>
public static partial class FlowExpression
{
    public const string SecretExpressionMessage = "secrets can only be read as secrets.NAME or secrets[\"NAME\"], alone inside its {{ }}: no function, operator or index around it";

    private static readonly ConditionalWeakTable<FlowExpressionNode, object> SecretsChecked = new();

    /// <summary>Whether an expression is exactly <c>secrets.NAME</c> or <c>secrets["NAME"]</c>.</summary>
    public static bool IsBareSecretReference(FlowExpressionNode node) => node switch
    {
        Member m => m.Object is Name { Key: "secrets" },
        Index i => i.Object is Name { Key: "secrets" } && i.Key is Lit { Value: { } v } && IsString(v, out _),
        _ => false,
    };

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
