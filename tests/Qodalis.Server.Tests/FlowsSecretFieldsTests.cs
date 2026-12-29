using System.Text.Json.Nodes;
using Qodalis.Server.Expressions;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary><c>{{ secrets["prod/db"].password }}</c> beside <c>{{ secrets.NAME }}</c>: a field of a vault secret in a flow, a missing field unresolved like a missing secret (Node <c>flows-secrets-fields.test.ts</c>).</summary>
public sealed class FlowsSecretFieldsTests
{
    private static readonly Dictionary<string, string> Vault = new()
    {
        ["prod/db"] = "pw-default", ["prod/db#username"] = "ann", ["prod/db#password"] = "pw-default", ["plain"] = "plain-value-1", ["cfg#smtp.user"] = "u",
    };

    private static (FlowEvalOptions Options, SecretMasker Masker) Rig()
    {
        var resolve = FlowSecrets.CreateResolver(new FlowSecretSources { Env = new Dictionary<string, string?>(), Service = (name, _) => Vault.GetValueOrDefault(name) });
        var masker = new SecretMasker();
        return (new FlowEvalOptions { SecretResolver = masker.Reader(resolve) }, masker);
    }

    private static readonly JsonNode Context = new JsonObject();

    [Fact]
    public void RecognizesSecretsName_SecretsIndexedAndAFieldOfEitherAsTheBareReference()
    {
        foreach (var text in new[] { "secrets.NAME", "secrets[\"prod/db\"]", "secrets[\"prod/db\"].password", "secrets.db.password", "secrets[\"prod/db\"][\"password\"]" })
            Assert.True(FlowExpression.IsBareSecretReference(FlowExpression.Parse(text)), text);
        foreach (var text in new[] { "secrets[\"prod/db\"].a.b", "secrets[\"a\"][x]", "upper(secrets.NAME)", "secrets.NAME + \"x\"", "secrets" })
            Assert.False(FlowExpression.IsBareSecretReference(FlowExpression.Parse(text)), text);
    }

    [Fact]
    public void ReadsAFieldBesideTheWholeSecretAndTheFirstRoundForm()
    {
        var (options, _) = Rig();
        Assert.Equal("pw-default", (string?)FlowExpression.Evaluate("secrets[\"prod/db\"].password", Context, options));
        Assert.Equal("ann", (string?)FlowExpression.Evaluate("secrets[\"prod/db\"].username", Context, options));
        Assert.Equal("ann", (string?)FlowExpression.Evaluate("secrets[\"prod/db\"][\"username\"]", Context, options));
        Assert.Equal("pw-default", (string?)FlowExpression.Evaluate("secrets[\"prod/db\"]", Context, options));
        Assert.Equal("plain-value-1", (string?)FlowExpression.Evaluate("secrets.plain", Context, options));
        Assert.Null(FlowExpression.Evaluate("secrets.cfg.smtp", Context, options));
        Assert.Equal("u=ann p=pw-default", (string?)FlowExpression.RenderTemplate("u={{ secrets[\"prod/db\"].username }} p={{ secrets[\"prod/db\"].password }}", Context, options));
    }

    [Fact]
    public void AMissingFieldIsUnresolvedLikeAMissingSecret_AndEveryValueReadIsMasked()
    {
        var (options, masker) = Rig();
        Assert.Null(FlowExpression.Evaluate("secrets[\"prod/db\"].nope", Context, options));
        Assert.Null(FlowExpression.Evaluate("secrets[\"missing\"].password", Context, options));
        Assert.Null(FlowExpression.Evaluate("secrets.missing", Context, options));
        FlowExpression.Evaluate("secrets[\"prod/db\"].username", Context, options);
        FlowExpression.Evaluate("secrets[\"prod/db\"].password", Context, options);
        // a value under 4 characters is not masked (the rule of the masker), a longer one is
        Assert.Equal("login ann / ***", masker.Text("login ann / pw-default"));
        Assert.Equal("x *** y", masker.Text("x pw-default y"));
    }

    [Fact]
    public void ASecretExpressionThatIsMoreThanAFieldIsStillRefused()
    {
        var (options, _) = Rig();
        Assert.Throws<FlowExpressionException>(() => FlowExpression.Evaluate("upper(secrets[\"prod/db\"].password)", Context, options));
        Assert.Throws<FlowExpressionException>(() => FlowExpression.Evaluate("secrets[\"prod/db\"].password + \"x\"", Context, options));
    }
}
