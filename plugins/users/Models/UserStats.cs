using System.Text.Json.Serialization;

namespace Qodalis.Server.Plugin.Users.Models;

/// <summary>What a store counts about its users (<see cref="Stores.IUserStore.CountUsersAsync"/>).</summary>
public sealed record UserCounts(int Users, int Disabled, int ActiveLast7Days, int NeverSignedIn, int NewLast30Days, int MustChangePassword);

/// <summary>The answer of <c>GET /api/v1/qd/users/stats</c>.</summary>
public sealed class UserStats
{
    [JsonPropertyName("users")] public int Users { get; set; }
    [JsonPropertyName("disabled")] public int Disabled { get; set; }
    [JsonPropertyName("activeLast7Days")] public int ActiveLast7Days { get; set; }
    [JsonPropertyName("neverSignedIn")] public int NeverSignedIn { get; set; }
    [JsonPropertyName("newLast30Days")] public int NewLast30Days { get; set; }
    [JsonPropertyName("mustChangePassword")] public int MustChangePassword { get; set; }
    [JsonPropertyName("groups")] public int Groups { get; set; }
    [JsonPropertyName("customGroups")] public int CustomGroups { get; set; }
    /// <summary>Live (unexpired) sessions.</summary>
    [JsonPropertyName("sessions")] public int Sessions { get; set; }
    [JsonPropertyName("usersWithSessions")] public int UsersWithSessions { get; set; }
}
