using Microsoft.AspNetCore.Http;

namespace Qodalis.Server.Security;

/// <summary>HttpContext helpers for <see cref="QdPrincipal"/>.</summary>
public static class QdPrincipalHttpContextExtensions
{
    /// <summary>
    /// The signed-in caller of a request. Without a request (<paramref name="context"/> is null: a command run by a flow
    /// or a runtime job) it is the ambient caller of <see cref="QdCallerScope"/>; a request's own principal always wins.
    /// </summary>
    public static QdPrincipal? GetQdPrincipal(this HttpContext? context) =>
        context == null
            ? QdCallerScope.Current
            : context.Items.TryGetValue(QdPrincipal.ItemKey, out var value) ? value as QdPrincipal : null;

    /// <summary><see cref="GetQdPrincipal(HttpContext?)"/> of the accessor's current request (the ambient caller when there is none).</summary>
    public static QdPrincipal? GetQdPrincipal(this IHttpContextAccessor? accessor) => (accessor?.HttpContext).GetQdPrincipal();

    public static void SetQdPrincipal(this HttpContext context, QdPrincipal principal) =>
        context.Items[QdPrincipal.ItemKey] = principal;
}
