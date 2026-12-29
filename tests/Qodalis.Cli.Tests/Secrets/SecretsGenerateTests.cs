using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>The generator of <c>POST /secrets/generate</c> (spec 1b.3): the fixture's <c>generate</c> cases with its fixed random, the word list, and the real random (Node <c>secrets-generate.test.ts</c>).</summary>
public sealed class SecretsGenerateTests
{
    /// <summary>The fixture's fixed source: byte i of the stream is (i * 37 + 11) mod 256; <c>Int</c> is rejection sampling over big-endian bytes.</summary>
    private sealed class FixedRandom : ICliSecretRandom
    {
        private int _i;

        public byte[] Bytes(int n)
        {
            var output = new byte[n];
            for (var j = 0; j < n; j++) output[j] = (byte)(((_i + j) * 37 + 11) % 256);
            _i += n;
            return output;
        }

        public int Int(int max)
        {
            if (max == 1) return 0;
            var bits = Convert.ToString(max - 1, 2).Length;
            var k = (bits + 7) / 8;
            while (true)
            {
                System.Numerics.BigInteger v = 0;
                foreach (var b in Bytes(k)) v = (v << 8) | b;
                var x = (int)(v & ((System.Numerics.BigInteger.One << bits) - 1));
                if (x < max) return x;
            }
        }
    }

    private static JsonElement Generate => Section("generate");

    public static IEnumerable<object[]> Cases() => Enumerable.Range(0, Generate.GetProperty("cases").GetArrayLength()).Select(i => new object[] { i });

    public static IEnumerable<object[]> InvalidCases() => Enumerable.Range(0, Generate.GetProperty("invalid").GetArrayLength()).Select(i => new object[] { i });

    [Fact]
    public void TheWordListHas2048UniqueWordsInOrder_AndTheFixtureHoldsItsHash()
    {
        var words = CliSecretWordList.Words;
        Assert.Equal(Generate.GetProperty("wordlist").GetProperty("count").GetInt32(), words.Count);
        Assert.Equal(2048, words.Distinct().Count());
        Assert.All(words, w => Assert.Matches("^[a-z]{3,8}$", w));
        Assert.Equal(words.OrderBy(w => w, StringComparer.Ordinal), words);
        Assert.Equal(Generate.GetProperty("wordlist").GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', words) + "\n"))).ToLowerInvariant());
        Assert.Equal(Generate.GetProperty("wordlist").GetProperty("first").EnumerateArray().Select(w => w.GetString()), words.Take(3));
        Assert.Equal(Generate.GetProperty("wordlist").GetProperty("last").EnumerateArray().Select(w => w.GetString()), words.TakeLast(3));
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void FixtureCase_WithTheFixedRandom(int index)
    {
        var c = Generate.GetProperty("cases")[index];
        var (value, bits) = CliSecretGenerator.Generate(JsonNode.Parse(c.GetProperty("options").GetRawText())!.AsObject(), new FixedRandom());
        Assert.Equal(c.GetProperty("value").GetString(), value);
        Assert.Equal(c.GetProperty("entropyBits").GetInt32(), bits);
    }

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public void InvalidOptions_AreRefusedWithTheOptionNamed(int index)
    {
        var options = JsonNode.Parse(Generate.GetProperty("invalid")[index].GetRawText())!.AsObject();
        var e = Assert.Throws<CliSecretFieldsException>(() => CliSecretGenerator.Generate(options, new FixedRandom()));
        Assert.NotEmpty(e.Fields);
    }

    [Fact]
    public void TheRealRandom_AllKindsHaveTheirShapes()
    {
        for (var n = 0; n < 40; n++)
        {
            var (value, bits) = CliSecretGenerator.Generate(new JsonObject { ["kind"] = "password" });
            Assert.Equal(24, value.Length);
            Assert.Matches("[A-Z]", value);
            Assert.Matches("[a-z]", value);
            Assert.Matches("[0-9]", value);
            Assert.Matches(@"[!@#$%^&*()\-_=+\[\]{}:,.?]", value);
            Assert.True(bits > 140);
        }
        string One(string kind) => CliSecretGenerator.Generate(new JsonObject { ["kind"] = kind }).Value;
        Assert.Matches("^[A-Za-z0-9_-]{43}$", One("token"));
        Assert.Matches("^[0-9a-f]{32}$", One("hex"));
        Assert.Matches("^[A-Za-z0-9+/]{32}$", One("base64"));
        Assert.Matches("^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", One("uuid"));
        var phrase = CliSecretGenerator.Generate(new JsonObject { ["kind"] = "passphrase" });
        var parts = phrase.Value.Split('-');
        Assert.Equal(5, parts.Length);
        Assert.All(parts, w => Assert.Contains(w, CliSecretWordList.Words));
        Assert.Equal(55, phrase.EntropyBits);
        Assert.NotEqual(One("token"), One("token"));
    }

    [Fact]
    public void ExcludeAmbiguousLeavesOut0O1lI_AndAClassThatIsOffDoesNotAppear()
    {
        for (var n = 0; n < 30; n++)
        {
            Assert.DoesNotMatch("[0O1lI]", CliSecretGenerator.Generate(new JsonObject { ["kind"] = "password", ["length"] = 64, ["excludeAmbiguous"] = true }).Value);
            Assert.Matches("^[a-z0-9]+$", CliSecretGenerator.Generate(new JsonObject { ["kind"] = "password", ["length"] = 64, ["symbols"] = false, ["upper"] = false }).Value);
        }
    }

    [Fact]
    public void TheDefaultRandomIsUnbiased_EveryValueOfASmallRangeShowsUp()
    {
        var seen = new HashSet<int>();
        for (var n = 0; n < 400; n++) seen.Add(CliSecretSystemRandom.Instance.Int(6));
        Assert.Equal([0, 1, 2, 3, 4, 5], seen.OrderBy(x => x));
        Assert.Equal(0, CliSecretSystemRandom.Instance.Int(1));
        Assert.Equal(12, CliSecretSystemRandom.Instance.Bytes(12).Length);
    }
}
