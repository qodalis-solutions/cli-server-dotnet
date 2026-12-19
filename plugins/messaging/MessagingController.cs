using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Qodalis.Cli.Security;

namespace Qodalis.Cli.Plugin.Messaging;

/// <summary>
/// The admin API (<c>/api/v1/qcli/messaging</c>): send, the delivery log, templates, providers, suppressions, the capture inbox and
/// stats. Permissions: <c>messaging:send</c> sends, <c>messaging:read</c> reads the log, stats and capture, <c>messaging:manage</c>
/// edits templates, retries and cancels (and sees addresses and bodies), <c>messaging:admin</c> providers and suppressions.
/// </summary>
[ApiController]
[Route(Prefix)]
[MessagingErrors]
[MessagingJson]
[RequestSizeLimit(1_000_000)]
public sealed class MessagingController(MessagingService messaging) : ControllerBase
{
    public const string Prefix = "/api/v1/qcli/messaging";

    private MessagingCaller Caller => MessagingCaller.Of(HttpContext.GetCliPrincipal());

    /// <summary>The most a send body takes: attachments are base64 (10 MB by default) in the JSON; every other route keeps 1 MB.</summary>
    public const long SendBodyLimit = 16 * 1024 * 1024;

    /// <summary>
    /// Sends a message (<c>attachments</c>: base64 <c>content</c>, up to the <c>maxAttachmentBytes</c> setting). The body is read here, after the
    /// sign-in and permission checks (<see cref="CliAuthorizeBeforeBodyAttribute"/> runs before model binding), up to 16 MB, so a request that
    /// is not allowed is refused before anything is buffered.
    /// </summary>
    [HttpPost("send")]
    [CliAuthorizeBeforeBody]
    [RequestSizeLimit(SendBodyLimit)]
    public async Task<IActionResult> Send(CancellationToken ct)
    {
        if (!Request.HasJsonContentType()) return StatusCode(StatusCodes.Status415UnsupportedMediaType, new { error = "the body must be application/json" });
        JsonDocument body;
        try
        {
            body = await JsonDocument.ParseAsync(Request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            throw new MessagingException("the body must be valid JSON");
        }
        using (body) return StatusCode(StatusCodes.Status202Accepted, await messaging.SendAsync(body.RootElement, Caller, ct));
    }

    [HttpGet("messages")]
    public async Task<IActionResult> Messages(CancellationToken ct) =>
        Ok(await messaging.ListMessagesAsync(Caller, messaging.ParseQuery(name => Request.Query[name].FirstOrDefault()), ct));

    [HttpGet("messages/{id}")]
    public async Task<IActionResult> Message(string id, CancellationToken ct) => Ok(await messaging.GetMessageAsync(Caller, id, ct));

    [HttpPost("messages/{id}/retry")]
    public async Task<IActionResult> Retry(string id, CancellationToken ct) => Ok(await messaging.RetryAsync(Caller, id, ct));

    [HttpPost("messages/{id}/cancel")]
    public async Task<IActionResult> Cancel(string id, CancellationToken ct) => Ok(await messaging.CancelAsync(Caller, id, ct));

    [HttpGet("stats")]
    public async Task<IActionResult> Stats([FromQuery] string? since, CancellationToken ct) => Ok(await messaging.StatsAsync(Caller, since, ct));

    // ---------------------------------------------------------------- templates

    [HttpGet("templates")]
    public async Task<IActionResult> Templates(CancellationToken ct)
    {
        var (page, size) = Paging();
        return Ok(await messaging.ListTemplatesAsync(Caller, (page - 1) * size, size, ct));
    }

    /// <summary><c>page</c> and <c>size</c> of the request (400 outside their bounds).</summary>
    private (int Page, int Size) Paging() => MessagingInputs.Paging(name => Request.Query[name].FirstOrDefault());

    [HttpPost("templates/preview")]
    public async Task<IActionResult> Preview([FromBody] JsonElement body, CancellationToken ct) => Ok(await messaging.PreviewAsync(Caller, body, ct));

    [HttpPost("templates/test")]
    public async Task<IActionResult> TestSend([FromBody] JsonElement body, CancellationToken ct) =>
        StatusCode(StatusCodes.Status202Accepted, TestResult(await messaging.TestSendAsync(Caller, body, ct)));

    /// <summary>{ id, ids? }: <c>ids</c> only when the send was split.</summary>
    private static object TestResult(SendResult r) => r.Ids.Count > 1 ? new { id = r.Id, ids = r.Ids } : new { id = r.Id };

    [HttpGet("templates/{key}/{channel}/{language}")]
    public async Task<IActionResult> Template(string key, string channel, string language, CancellationToken ct) =>
        Ok(await messaging.GetTemplateAsync(Caller, key, channel, language, ct));

    [HttpPut("templates/{key}/{channel}/{language}")]
    public async Task<IActionResult> SaveTemplate(string key, string channel, string language, [FromBody] JsonElement body, CancellationToken ct) =>
        Ok(await messaging.SaveTemplateAsync(Caller, key, channel, language, body, ct));

    [HttpDelete("templates/{key}/{channel}/{language}")]
    public async Task<IActionResult> ResetTemplate(string key, string channel, string language, CancellationToken ct)
    {
        await messaging.ResetTemplateAsync(Caller, key, channel, language, ct);
        return NoContent();
    }

    // ---------------------------------------------------------------- providers

    [HttpGet("providers")]
    public async Task<IActionResult> Providers(CancellationToken ct)
    {
        var (page, size) = Paging();
        return Ok(await messaging.ListProvidersAsync(Caller, (page - 1) * size, size, ct));
    }

    [HttpPost("providers")]
    public async Task<IActionResult> CreateProvider([FromBody] JsonElement body, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await messaging.CreateProviderAsync(Caller, body, ct));

    [HttpPut("providers/{id}")]
    public async Task<IActionResult> UpdateProvider(string id, [FromBody] JsonElement body, CancellationToken ct) =>
        Ok(await messaging.UpdateProviderAsync(Caller, id, body, ct));

    [HttpDelete("providers/{id}")]
    public async Task<IActionResult> DeleteProvider(string id, CancellationToken ct)
    {
        await messaging.DeleteProviderAsync(Caller, id, ct);
        return NoContent();
    }

    [HttpPost("providers/{id}/test")]
    public async Task<IActionResult> TestProvider(string id, CancellationToken ct)
    {
        var (ok, error) = await messaging.TestProviderAsync(Caller, id, ct);
        return Ok(ok ? new { ok } : (object)new { ok, error });
    }

    // ---------------------------------------------------------------- suppressions and capture

    [HttpGet("suppressions")]
    public async Task<IActionResult> Suppressions([FromQuery] string? channel, [FromQuery] string? q, CancellationToken ct = default)
    {
        var (page, size) = Paging();
        return Ok(await messaging.ListSuppressionsAsync(Caller, channel, q, (page - 1) * size, size, ct));
    }

    [HttpPost("suppressions")]
    public async Task<IActionResult> AddSuppression([FromBody] JsonElement body, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created, await messaging.AddSuppressionAsync(Caller, body, ct));

    [HttpDelete("suppressions/{channel}/{address}")]
    public async Task<IActionResult> RemoveSuppression(string channel, string address, CancellationToken ct)
    {
        await messaging.RemoveSuppressionAsync(Caller, channel, address, ct);
        return NoContent();
    }

    [HttpGet("capture")]
    public async Task<IActionResult> Capture(CancellationToken ct)
    {
        var (page, size) = Paging();
        return Ok(await messaging.ListCaptureAsync(Caller, (page - 1) * size, size, ct));
    }

    /// <summary>One attachment of a capture item (<c>messaging:manage</c>): the bytes with their type, as a download.</summary>
    [HttpGet("capture/{id}/attachments/{index}")]
    public async Task<IActionResult> CaptureAttachment(string id, string index, CancellationToken ct)
    {
        var (name, contentType, content) = await messaging.GetCaptureAttachmentAsync(Caller, id, int.TryParse(index, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : -1, ct);
        Response.Headers.ContentDisposition = $"attachment; filename*=UTF-8''{Uri.EscapeDataString(name)}";
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(content, contentType);
    }

    [HttpDelete("capture")]
    public async Task<IActionResult> ClearCapture(CancellationToken ct)
    {
        await messaging.ClearCaptureAsync(Caller, ct);
        return NoContent();
    }
}

/// <summary>
/// The anonymous endpoints (<c>/api/qcli/messaging</c>): <c>POST /webhooks/{providerId}</c> (the provider verifies its signature on
/// the raw body) and <c>GET|POST /unsubscribe?t=</c> (the signed link of marketing email; POST is the one-click <c>List-Unsubscribe-Post</c>).
/// </summary>
[ApiController]
[Route(Prefix)]
[MessagingErrors]
[MessagingJson]
public sealed class MessagingPublicController(MessagingService messaging) : ControllerBase
{
    public const string Prefix = "/api/qcli/messaging";

    private static string Page(string title, string message) =>
        $"<!doctype html><html lang=\"en\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><title>{title}</title></head>" +
        $"<body style=\"font-family:system-ui,sans-serif;max-width:32rem;margin:4rem auto;padding:0 1rem\"><h1>{title}</h1><p>{System.Net.WebUtility.HtmlEncode(message)}</p></body></html>";

    [HttpPost("webhooks/{providerId}")]
    public async Task<IActionResult> Webhook(string providerId, CancellationToken ct)
    {
        // the body is read as it streams and refused past 1 MB: nobody can make the server hold more (a declared length over it is refused before any read)
        const int Max = 1_048_576;
        if (Request.ContentLength > Max) throw new MessagingException("the webhook body is larger than 1 MB", 413);
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > Max) throw new MessagingException("the webhook body is larger than 1 MB", 413);
            buffer.Write(chunk, 0, read);
        }
        var body = System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        var headers = Request.Headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => string.Join(",", h.Value.ToArray()!), StringComparer.Ordinal);
        await messaging.HandleWebhookAsync(providerId, new ProviderWebhookRequest(headers, body), ct);
        return Ok(new { ok = true });
    }

    [HttpGet("unsubscribe")]
    public IActionResult UnsubscribePage([FromQuery] string? t)
    {
        try
        {
            // a link in a mail is opened by scanners too: nothing changes on GET, the button posts
            messaging.ReadUnsubscribeToken(t ?? "");
            var form = $"<form method=\"post\" action=\"?t={Uri.EscapeDataString(t ?? "")}\"><button type=\"submit\" style=\"font-size:1rem;padding:.6rem 1.2rem\">Unsubscribe</button></form>";
            return Content(Page("Unsubscribe", "Stop receiving these messages?").Replace("</body>", form + "</body>"), "text/html; charset=utf-8");
        }
        catch (MessagingException ex)
        {
            return new ContentResult { Content = Page("Not valid", ex.Message), ContentType = "text/html; charset=utf-8", StatusCode = ex.Status };
        }
    }

    [HttpPost("unsubscribe")]
    public async Task<IActionResult> Unsubscribe([FromQuery] string? t, CancellationToken ct)
    {
        await messaging.UnsubscribeAsync(t ?? "", ct);
        // the confirmation form posts from a browser; a mail client's one-click POST (RFC 8058) wants the JSON
        if (Request.HasFormContentType && !Request.Headers.Accept.ToString().Contains("json", StringComparison.OrdinalIgnoreCase) && Request.Headers.Accept.ToString().Contains("html", StringComparison.OrdinalIgnoreCase))
            return Content(Page("Unsubscribed", "You will not receive these messages any more."), "text/html; charset=utf-8");
        return Ok(new { ok = true });
    }
}
