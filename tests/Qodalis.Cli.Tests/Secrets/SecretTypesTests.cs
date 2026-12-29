using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Secrets;
using Qodalis.Cli.Secrets;
using static Qodalis.Cli.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Cli.Tests.Secrets;

/// <summary>
/// Secret names as paths, the six types and their fields, canonical JSON, addressing a field (<c>secret://name#field</c>) and the update of fields: every case of
/// the shared fixture sections <c>secretPaths</c> and <c>secretFields</c> (Node <c>secrets-types.test.ts</c>).
/// </summary>
public sealed class SecretTypesTests
{
    /// <summary>Expands the fixture's <c>{ repeat, times }</c>, <c>{ join, with }</c>, <c>{ base64Of, times }</c> and <c>{ generate }</c> shorthands.</summary>
    internal static JsonNode? Build(JsonElement x)
    {
        switch (x.ValueKind)
        {
            case JsonValueKind.Array:
                return new JsonArray([.. x.EnumerateArray().Select(Build)]);
            case JsonValueKind.Object:
                if (x.TryGetProperty("repeat", out var repeat) && x.TryGetProperty("times", out var times) && !x.TryGetProperty("base64Of", out _))
                    return string.Concat(Enumerable.Repeat(repeat.GetString(), times.GetInt32()));
                if (x.TryGetProperty("join", out var join))
                    return string.Join(x.GetProperty("with").GetString(), join.EnumerateArray().Select(p => Build(p)!.GetValue<string>()));
                if (x.TryGetProperty("base64Of", out var b64))
                    return Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(b64.GetString(), x.GetProperty("times").GetInt32()))));
                if (x.TryGetProperty("generate", out var gen))
                {
                    var o = new JsonObject();
                    for (var i = 0; i < gen.GetProperty("keys").GetInt32(); i++) o[$"{gen.GetProperty("prefix").GetString()}{i}"] = "v";
                    return o;
                }
                var copy = new JsonObject();
                foreach (var p in x.EnumerateObject()) copy[p.Name] = Build(p.Value);
                return copy;
            default:
                return JsonNode.Parse(x.GetRawText());
        }
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>The sealed string of a case the way the vault makes it, for addressing cases (no validation).</summary>
    private static string SealedOf(string type, JsonObject f) =>
        type == "text" ? Str(f["value"])! : type == "json" ? CliSecretTypeContent.Canonical(f["$"]) : CliSecretTypeContent.Canonical(f);

    public static IEnumerable<object[]> PathCases()
    {
        var i = 0;
        foreach (var c in Section("secretPaths").GetProperty("cases").EnumerateArray()) yield return [i++];
    }

    [Theory]
    [MemberData(nameof(PathCases))]
    public void SecretNamesArePaths(int index)
    {
        var c = Section("secretPaths").GetProperty("cases")[index];
        var name = Str(Build(c.GetProperty("name")));
        Assert.Equal(c.GetProperty("valid").GetBoolean(), CliSecretConstants.IsValidName(name));
    }

    [Fact]
    public void AnythingThatIsNotAString_IsRefused()
    {
        Assert.False(CliSecretConstants.IsValidName(null));
        Assert.False(CliSecretConstants.IsValidName(""));
    }

    [Fact]
    public void FolderAndLeafOfAName_AndTheReservedNames()
    {
        foreach (var f in Section("secretPaths").GetProperty("folders").EnumerateArray())
        {
            Assert.Equal(f.GetProperty("folder").GetString(), CliSecretConstants.FolderOf(f.GetProperty("name").GetString()!));
            Assert.Equal(f.GetProperty("leaf").GetString(), CliSecretConstants.LeafOf(f.GetProperty("name").GetString()!));
        }
        Assert.Equal(Section("secretPaths").GetProperty("reservedNames").EnumerateArray().Select(e => e.GetString()), CliSecretConstants.ReservedNames);
    }

    [Fact]
    public void CanonicalJson_FixtureCases_KeepTheOrderAndAddNoWhitespace()
    {
        foreach (var c in Section("secretFields").GetProperty("canonicalJson").GetProperty("cases").EnumerateArray())
            Assert.Equal(c.GetProperty("canonical").GetString(), CliSecretTypeContent.Canonical(Build(c.GetProperty("fields"))));
        foreach (var c in Section("secretFields").GetProperty("canonicalJson").GetProperty("json").EnumerateArray())
            Assert.Equal(c.GetProperty("canonical").GetString(), CliSecretTypeContent.Canonical(Build(c.GetProperty("doc"))));
        Assert.Equal("{\"b\":1,\"a\":[1,{\"d\":2,\"c\":3}]}", CliSecretTypeContent.Canonical(JsonNode.Parse("{\"b\":1,\"a\":[1,{\"d\":2,\"c\":3}]}")));
    }

    [Fact]
    public void CanonicalJson_PrintsNumbersAsJavaScriptDoes()
    {
        Assert.Equal("[2.5,1,100,1e+21,1.5e-7,0.000001,0,123456789012345680000]", CliSecretTypeContent.Canonical(JsonNode.Parse("[2.50,1.0,1e2,1e21,1.5e-7,0.000001,-0.0,123456789012345678901]")));
        Assert.Equal("{\"2\":1,\"10\":2,\"b\":3,\"a\":4}", CliSecretTypeContent.Canonical(JsonNode.Parse("{\"b\":3,\"10\":2,\"a\":4,\"2\":1}")));
        Assert.Equal("\"\\u0001\\b\\f\u007f\"", CliSecretTypeContent.Canonical("\u0001\b\f\u007f"));
    }

    public static IEnumerable<object[]> TypeCases()
    {
        var i = 0;
        foreach (var _ in Section("secretFields").GetProperty("types").EnumerateArray()) yield return [i++];
    }

    [Fact]
    public void TheLimitsAreThoseOfTheFixture()
    {
        foreach (var l in Section("secretFields").GetProperty("limits").EnumerateObject()) Assert.Equal(l.Value.GetInt32(), CliSecretTypeContent.SealedLimit(l.Name));
    }

    [Theory]
    [MemberData(nameof(TypeCases))]
    public void TheFieldsOfEachType(int index)
    {
        var c = Section("secretFields").GetProperty("types")[index];
        var type = c.GetProperty("type").GetString()!;
        var input = (JsonObject)Build(c.GetProperty("fields"))!;
        if (c.GetProperty("valid").GetBoolean())
        {
            var content = CliSecretTypeContent.Build(type, input);
            if (c.TryGetProperty("sealed", out var sealedText)) Assert.Equal(Str(Build(sealedText)), content.Sealed);
            if (c.TryGetProperty("certificate", out var cert))
            {
                Assert.NotNull(content.Certificate);
                Assert.Equal(cert.GetProperty("subject").GetString(), content.Certificate!.Subject);
                Assert.Equal(cert.GetProperty("issuer").GetString(), content.Certificate.Issuer);
                Assert.Equal(cert.GetProperty("notBefore").GetString(), content.Certificate.NotBefore);
                Assert.Equal(cert.GetProperty("notAfter").GetString(), content.Certificate.NotAfter);
                Assert.Equal(cert.GetProperty("fingerprint256").GetString(), content.Certificate.Fingerprint256);
            }
            else Assert.Null(content.Certificate);
            if (c.TryGetProperty("file", out var file))
            {
                Assert.Equal((file.GetProperty("fileName").GetString(), file.GetProperty("contentType").GetString(), file.GetProperty("size").GetInt64()), (content.File!.FileName, content.File.ContentType, content.File.Size));
            }
            return;
        }
        if (c.TryGetProperty("tooLarge", out var tooLarge) && tooLarge.GetBoolean())
        {
            Assert.Throws<CliSecretTooLargeException>(() => CliSecretTypeContent.Build(type, input));
            return;
        }
        var error = Assert.Throws<CliSecretFieldsException>(() => CliSecretTypeContent.Build(type, input));
        Assert.Equal(c.GetProperty("invalidFields").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal), error.Fields.Keys.Order(StringComparer.Ordinal));
        // an error names fields and never repeats a value
        var shown = JsonSerializer.Serialize(error.Fields) + error.Message;
        Assert.DoesNotContain("correct-horse", shown);
        Assert.DoesNotContain("PRIVATE KEY", shown);
    }

    [Fact]
    public void TheNamesOfTheFields_AreWhatAListShows()
    {
        Assert.Empty(CliSecretTypeContent.Build("text", new JsonObject { ["value"] = "x" }).FieldNames);
        Assert.Equal(["username", "password"], CliSecretTypeContent.Build("login", new JsonObject { ["username"] = "a", ["password"] = "b" }).FieldNames);
        Assert.Equal(["smtp", "list"], CliSecretTypeContent.Build("json", new JsonObject { ["$"] = JsonNode.Parse("{\"smtp\":{\"user\":\"u\"},\"list\":[1]}") }).FieldNames);
        Assert.Empty(CliSecretTypeContent.Build("json", new JsonObject { ["$"] = JsonNode.Parse("[1]") }).FieldNames);
        Assert.Equal(["content", "fileName", "contentType"], CliSecretTypeContent.Build("file", new JsonObject { ["content"] = "aGVsbG8=" }).FieldNames);
    }

    public static IEnumerable<object[]> MergeCases()
    {
        var i = 0;
        foreach (var _ in Section("secretFields").GetProperty("merge").EnumerateArray()) yield return [i++];
    }

    [Theory]
    [MemberData(nameof(MergeCases))]
    public void UpdatingTheFields(int index)
    {
        var c = Section("secretFields").GetProperty("merge")[index];
        var type = c.GetProperty("type").GetString()!;
        var before = (JsonObject)Build(c.GetProperty("before"))!;
        var patch = (JsonObject)Build(c.GetProperty("patch"))!;
        if (c.TryGetProperty("after", out var after))
        {
            var content = CliSecretTypeContent.Build(type, patch, before);
            var expected = (JsonObject)Build(after)!;
            Assert.Equal(expected.ToJsonString(), content.Fields.ToJsonString());
            // the order is part of the contract
            Assert.Equal(expected.Select(p => p.Key), content.Fields.Select(p => p.Key));
            return;
        }
        var error = Assert.Throws<CliSecretFieldsException>(() => CliSecretTypeContent.Build(type, patch, before));
        Assert.Equal(c.GetProperty("invalidFields").EnumerateArray().Select(e => e.GetString()!).Order(StringComparer.Ordinal), error.Fields.Keys.Order(StringComparer.Ordinal));
    }

    public static IEnumerable<object[]> AddressingCases()
    {
        var i = 0;
        foreach (var _ in Section("secretFields").GetProperty("addressing").EnumerateArray()) yield return [i++];
    }

    [Theory]
    [MemberData(nameof(AddressingCases))]
    public void AddressingAField(int index)
    {
        var c = Section("secretFields").GetProperty("addressing")[index];
        var type = c.GetProperty("type").GetString()!;
        var fields = (JsonObject)Build(c.GetProperty("fields"))!;
        var field = c.TryGetProperty("field", out var f) ? f.GetString() : null;
        var got = CliSecretTypeContent.Read(type, SealedOf(type, fields), field);
        var expected = c.GetProperty("expected");
        Assert.Equal(expected.ValueKind == JsonValueKind.Null ? null : expected.GetString(), got);
    }

    [Fact]
    public void References_AreTakenApartAtTheFirstHash()
    {
        foreach (var c in Section("secretFields").GetProperty("references").EnumerateArray())
        {
            var got = CliSecretReferences.Parse(c.GetProperty("reference").GetString());
            if (c.TryGetProperty("notAReference", out _)) { Assert.Null(got); continue; }
            Assert.NotNull(got);
            Assert.Equal(c.GetProperty("name").GetString(), got!.Name);
            Assert.Equal(c.TryGetProperty("field", out var field) ? field.GetString() : null, got.Field);
        }
    }
}
