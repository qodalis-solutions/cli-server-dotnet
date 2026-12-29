using System.Text.Json;
using Qodalis.Server.Secrets;
using static Qodalis.Server.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The import grammar (fixture <c>importParse</c>) and the export file (fixture <c>export</c>): pure, nothing here touches the vault.</summary>
public sealed class SecretsTransferFormatTests
{
    private static string Raw(JsonElement e) => e.ValueKind == JsonValueKind.String ? e.GetString()! : e.GetRawText();

    [Fact]
    public void EnvFiles_FollowTheFixture()
    {
        foreach (var c in Section("importParse").GetProperty("env").EnumerateArray())
        {
            var content = c.GetProperty("content").GetString()!;
            var r = QdSecretTransfer.ParseEnv(content);
            Assert.Equal(c.GetProperty("entries").EnumerateArray().Select(e => $"{e[0].GetString()}|{e[1].GetString()}|{e[2].GetInt32()}"), r.Entries.Select(e => $"{e.Key}|{e.Value}|{e.Line}"));
            Assert.Equal(c.GetProperty("errors").EnumerateArray().Select(e => $"{e[0].GetInt32()}|{e[1].GetString()}"), r.Errors.Select(e => $"{e.Line}|{e.Reason}"));
        }
    }

    [Fact]
    public void JsonFiles_FollowTheFixture()
    {
        foreach (var c in Section("importParse").GetProperty("json").EnumerateArray())
        {
            var r = QdSecretTransfer.EntriesOfJson(c.GetProperty("content").GetString()!);
            Assert.Equal(c.GetProperty("entries").EnumerateArray().Select(e => $"{e[0].GetString()}|{e[1].GetString()}|{e[2].GetInt32()}"), r.Entries.Select(e => $"{e.Key}|{e.Value}|{e.Line}"));
            Assert.Equal(c.GetProperty("errors").EnumerateArray().Select(e => $"{e[0].GetInt32()}|{e[1].GetString()}"), r.Errors.Select(e => $"{e.Line}|{e.Reason}"));
        }
    }

    [Fact]
    public void NamesOfKeys_FollowTheFixture()
    {
        foreach (var n in Section("importParse").GetProperty("names").EnumerateArray())
            Assert.Equal(n.GetProperty("name").GetString(), QdSecretTransfer.ImportName(n.GetProperty("key").GetString()!, n.TryGetProperty("folder", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null, n.TryGetProperty("keepNames", out var k) && k.ValueKind == JsonValueKind.True));
    }

    [Fact]
    public void AnErrorCarriesTheLineAndAReason_NeverTheTextOfTheLine() =>
        Assert.DoesNotContain("SECRET_LOOKING", JsonSerializer.Serialize(QdSecretTransfer.ParseEnv("SECRET_LOOKING_TEXT_WITHOUT_EQUALS").Errors));

    [Fact]
    public async Task SealingWithTheFixedSaltAndIvGivesTheFixedFile_AndTheFileOfAnotherImplementationOpens()
    {
        var ex = Section("export");
        var file = await QdSecretTransfer.SealExportFileAsync(ex.GetProperty("plain").GetString()!, ex.GetProperty("passphrase").GetString()!, Convert.FromHexString(ex.GetProperty("saltHex").GetString()!), Convert.FromHexString(ex.GetProperty("ivHex").GetString()!));
        Assert.Equal(ex.GetProperty("file").GetString(), file);
        Assert.Equal(["format", "kdf", "iv", "data"], JsonDocument.Parse(file).RootElement.EnumerateObject().Select(p => p.Name));
        Assert.Equal(ex.GetProperty("plain").GetString(), await QdSecretTransfer.OpenExportFileAsync(ex.GetProperty("file").GetString()!, ex.GetProperty("passphrase").GetString()!));
    }

    [Fact]
    public async Task AWrongPassphraseAChangedByteAnotherFormatAndRubbishAreOneError()
    {
        var ex = Section("export");
        var pass = ex.GetProperty("passphrase").GetString()!;
        var file = ex.GetProperty("file").GetString()!;
        var doc = System.Text.Json.Nodes.JsonNode.Parse(file)!.AsObject();
        string Flip(string b64) { var b = Convert.FromBase64String(b64); b[b.Length >> 1] ^= 1; return Convert.ToBase64String(b); }
        System.Text.Json.Nodes.JsonObject With(Action<System.Text.Json.Nodes.JsonObject> change) { var c = (System.Text.Json.Nodes.JsonObject)doc.DeepClone(); change(c); return c; }
        var cases = new (string Label, string File, string Pass)[]
        {
            ("wrong passphrase", file, "not the passphrase"),
            ("changed data", With(c => c["data"] = Flip(c["data"]!.GetValue<string>())).ToJsonString(), pass),
            ("changed iv", With(c => c["iv"] = Flip(c["iv"]!.GetValue<string>())).ToJsonString(), pass),
            ("changed salt", With(c => c["kdf"]!["salt"] = Flip(c["kdf"]!["salt"]!.GetValue<string>())).ToJsonString(), pass),
            ("other format", With(c => c["format"] = 2).ToJsonString(), pass),
            ("other iterations", With(c => c["kdf"]!["iterations"] = 1000).ToJsonString(), pass),
            ("rubbish", "not json at all", pass),
            ("empty", "{}", pass),
        };
        var messages = new HashSet<string>();
        foreach (var (label, f, p) in cases)
        {
            var e = await Assert.ThrowsAsync<QdSecretExportFileException>(() => QdSecretTransfer.OpenExportFileAsync(f, p));
            messages.Add($"{e.Code}|{e.Message}");
        }
        Assert.Single(messages);
        Assert.Equal("invalid_export_file|the file cannot be opened: the passphrase is wrong or the file is damaged", messages.Single());
    }
}
