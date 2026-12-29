namespace Qodalis.Server.Plugin.Users.Services;

/// <summary>
/// Thrown by plugin services to produce an HTTP error response <c>{ "error": message }</c>
/// with the given status code.
/// </summary>
public class UsersApiException : Exception
{
    public UsersApiException(int statusCode, string message) : base(message)
    {
        StatusCode = statusCode;
    }

    /// <summary>An error with a machine-readable <paramref name="code"/>: the body is <c>{ "error": message, "code": code }</c>.</summary>
    public UsersApiException(int statusCode, string message, string? code) : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }

    /// <summary>Optional machine-readable code, written as <c>code</c> next to <c>error</c> when set.</summary>
    public string? Code { get; }

    public static UsersApiException BadRequest(string message) => new(400, message);
    public static UsersApiException Unauthorized(string message = "unauthorized") => new(401, message);
    public static UsersApiException Forbidden(string message) => new(403, message);
    public static UsersApiException NotFound(string message) => new(404, message);
    public static UsersApiException Conflict(string message) => new(409, message);
}
