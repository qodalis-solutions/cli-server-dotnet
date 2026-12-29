using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Qodalis.Server.Plugin.Messaging;

/// <summary>Answers a <see cref="MessagingException"/> with its status and <c>{ "error", "code"?, "field"?, "position"?, "line"?, "column"? }</c>.</summary>
internal sealed class MessagingErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not MessagingException ex) return;
        var body = new Dictionary<string, object?> { ["error"] = ex.Message };
        if (ex.Code != null) body["code"] = ex.Code;
        if (ex.Field != null) body["field"] = ex.Field;
        if (ex.Position != null) body["position"] = ex.Position;
        if (ex.Line != null) body["line"] = ex.Line;
        if (ex.Column != null) body["column"] = ex.Column;
        context.Result = new JsonResult(body) { StatusCode = ex.Status };
        context.ExceptionHandled = true;
    }
}
