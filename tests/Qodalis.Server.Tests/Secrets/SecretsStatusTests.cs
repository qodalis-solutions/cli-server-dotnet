using System.Text.Json;
using Qodalis.Server.Secrets;
using static Qodalis.Server.Tests.Secrets.SecretsFixtures;

namespace Qodalis.Server.Tests.Secrets;

/// <summary>The status rule of the fixture section <c>secretStatus</c> (Node <c>secrets-expiry.test.ts</c>, first block).</summary>
public sealed class SecretsStatusTests
{
    public static IEnumerable<object[]> Cases() => Enumerable.Range(0, Section("secretStatus").GetProperty("cases").GetArrayLength()).Select(i => new object[] { i });

    private static string? Text(JsonElement c, string name) => c.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [Theory]
    [MemberData(nameof(Cases))]
    public void FixtureCase(int index)
    {
        var c = Section("secretStatus").GetProperty("cases")[index];
        int? every = c.TryGetProperty("rotateEveryDays", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : null;
        var (status, due) = QdSecretExpiry.StatusOf(QdSecretExpiry.ParseMs(Text(c, "now"))!.Value, Text(c, "rotatedAt")!, Text(c, "expiresAt"), every, c.GetProperty("dueSoonDays").GetDouble());
        Assert.Equal(c.GetProperty("status").GetString(), status);
        Assert.Equal(Text(c, "rotationDueAt"), due);
    }
}
