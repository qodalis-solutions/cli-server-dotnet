using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Qodalis.Server.Plugin.Content;

/// <summary>Answers a <see cref="ContentException"/> with its status and <c>{ "error": message, "code": code, "field"?: field }</c>.</summary>
internal sealed class ContentErrorsAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.Exception is not ContentException ex) return;
        object body = ex.Field == null ? new { error = ex.Message, code = ex.Code } : new { error = ex.Message, code = ex.Code, field = ex.Field };
        context.Result = new JsonResult(body) { StatusCode = ex.Status };
        context.ExceptionHandled = true;
    }
}
