using Microsoft.AspNetCore.Http;

namespace Qodalis.Cli.Security;

/// <summary>HttpContext helpers for <see cref="CliPrincipal"/>.</summary>
public static class CliPrincipalHttpContextExtensions
{
    /// <summary>
    /// The signed-in caller of a request. Without a request (<paramref name="context"/> is null: a command run by a flow
    /// or a runtime job) it is the ambient caller of <see cref="CliCallerScope"/>; a request's own principal always wins.
    /// </summary>
    public static CliPrincipal? GetCliPrincipal(this HttpContext? context) =>
        context == null
            ? CliCallerScope.Current
            : context.Items.TryGetValue(CliPrincipal.ItemKey, out var value) ? value as CliPrincipal : null;

    /// <summary><see cref="GetCliPrincipal(HttpContext?)"/> of the accessor's current request (the ambient caller when there is none).</summary>
    public static CliPrincipal? GetCliPrincipal(this IHttpContextAccessor? accessor) => (accessor?.HttpContext).GetCliPrincipal();

    public static void SetCliPrincipal(this HttpContext context, CliPrincipal principal) =>
        context.Items[CliPrincipal.ItemKey] = principal;
}
