namespace Qodalis.Server.Plugin.Users.Services;

/// <summary>A refusal of a sign-in by the sign-in policy (<see cref="AuthService.SetSignInPolicy"/>): answered with <see cref="Status"/> (default 403) and <c>{ "error": Message, "code": Code }</c>.</summary>
public sealed record UsersSignInRefusal(string Code, string Message, int Status = 403);

/// <summary>The methods a sign-in policy is asked about.</summary>
public static class SignInMethods
{
    /// <summary>The password form (<c>POST /sessions</c>).</summary>
    public const string Password = "password";
}
