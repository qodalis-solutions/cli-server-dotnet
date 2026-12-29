using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Expressions;
using System.Text.Json.Nodes;
using Qodalis.Server.Plugin.Flows;
using static Qodalis.Server.Tests.Helpers.FlowsTestKit;

namespace Qodalis.Server.Tests;

/// <summary>The flows secrets (port of the secrets tests of Node's flows-engine.test.ts, plus the scan the .NET engine uses).</summary>
public class FlowsSecretsTests
{
    [Fact]
    public void ResolvesFromTheHost_ThenTheEnvironment_ThenTheService_AMissingOneIsNull()
    {
        var resolve = FlowSecrets.CreateResolver(new FlowSecretSources
        {
            Host = n => n == "A" ? "from-host" : null,
            Env = new Dictionary<string, string?> { ["QD_FLOW_SECRET_B"] = "from-env", ["QD_FLOW_SECRET_A"] = "env-a" },
            Service = (n, _) => n == "C" ? "from-service" : null,
        });
        Assert.Equal(["from-host", "from-env", "from-service", null], [resolve("A"), resolve("B"), resolve("C"), resolve("D")]);
        Assert.Equal("fn", FlowSecrets.CreateResolver(new FlowSecretSources { Host = n => n == "X" ? "fn" : null, Env = new Dictionary<string, string?>() })("X"));
        Assert.Equal("svc-Q", FlowSecrets.CreateResolver(new FlowSecretSources { Env = new Dictionary<string, string?>(), Service = (n, _) => $"svc-{n}" })("Q"));
        Assert.Null(FlowSecrets.CreateResolver(new FlowSecretSources { Env = new Dictionary<string, string?>() })("constructor"));
    }

    [Fact]
    public void TheFlowThatReadsGoesToTheService_AReadWithoutOneGoesWithNone()
    {
        var seen = new List<string?>();
        var resolve = FlowSecrets.CreateResolver(new FlowSecretSources { Env = new Dictionary<string, string?>(), Service = (n, flow) => { seen.Add(flow?.Id); return "v-" + n; } });
        var masker = new SecretMasker();
        Assert.Equal("v-A", masker.Reader(resolve, new FlowSecretReader("f-1", "nightly"))("A"));
        Assert.Equal("v-B", masker.Reader(resolve)("B"));
        Assert.Equal(["f-1", null], seen);
    }

    [Fact]
    public void TheEnvironmentVariableIsTheUpperCaseNameWithThePrefix()
    {
        Environment.SetEnvironmentVariable("QD_FLOW_SECRET_QDTEST", "from-process-env");
        try
        {
            Assert.Equal("from-process-env", FlowSecrets.CreateResolver()("qdtest"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("QD_FLOW_SECRET_QDTEST", null);
        }
    }

    [Fact]
    public void TheMasker_ReplacesValuesOf4OrMoreCharacters_LongestFirst_Deep()
    {
        var masker = new SecretMasker();
        masker.Add("abc");
        masker.Add("pass");
        masker.Add("password1");
        var masked = masker.Value(J("""{"a":"my password1 and pass and abc","b":["pass"],"c":5,"d":null}"""));
        Assert.True(Same(J("""{"a":"my *** and *** and abc","b":["***"],"c":5,"d":null}"""), masked));
        Assert.Equal(2, masker.Size);
    }

    [Fact]
    public void TheMasker_AlwaysAnswersANewTree()
    {
        var masker = new SecretMasker();
        var input = J("""{"a":{"b":[1,"x"]}}""");
        var copy = masker.Value(input)!;
        Assert.NotSame(input, copy);
        Assert.NotSame(input["a"], copy["a"]);
        Assert.True(Same(input, copy));
    }

    [Fact]
    public void TheReader_ResolvesAnyLookupAtEvaluation_RemembersTheValueAndHasNoKeysOfItsOwn()
    {
        var masker = new SecretMasker();
        var options = new FlowEvalOptions { SecretResolver = masker.Reader((n, _) => n == "A" ? "value-a" : n == "which" ? "value-w" : null) };
        var context = J("""{"vars":{"k":"A"}}""");
        Assert.Equal("value-a", (string?)FlowExpression.Evaluate("secrets['A']", context, options));
        Assert.Equal("value-a", (string?)FlowExpression.Evaluate("secrets.A", context, options));
        Assert.Null(FlowExpression.Evaluate("secrets.NOPE", context, options));
        // Anything but a bare reference is refused (contract 22.2)
        foreach (var refused in new[] { "secrets[vars.k]", "len(secrets)", "secrets" })
            Assert.Throws<FlowExpressionException>(() => FlowExpression.Evaluate(refused, context, options));
        Assert.Equal("***", masker.Text("value-a"));
        Assert.Equal("value-w", masker.Text("value-w"));
    }
}
