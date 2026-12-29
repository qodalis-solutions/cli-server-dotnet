using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Messaging.Fcm;
using Qodalis.Server.Plugin.Messaging.Resend;
using Qodalis.Server.Plugin.Messaging.Smtp;
using Qodalis.Server.Plugin.Messaging.Telegram;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

/// <summary>The provider packages against recorded HTTP responses and an in-process SMTP server.</summary>
public class MessagingProviderTests
{
    private static ProviderDeps Deps(RecordingHandler handler, ManualTimeProvider? time = null)
    {
        time ??= new ManualTimeProvider();
        time.SetUtcNow(MessagingTestHost.Start);
        return new ProviderDeps { Http = new HttpClient(handler), Time = time, Logger = NullLogger.Instance, Capture = _ => Task.CompletedTask };
    }

    private static OutboundMessage Email(params string[] to) => new() { Id = "01MSG", Channel = "email", To = [.. to], Subject = "Hello", Text = "Hi", Html = "<p>Hi</p>" };

    // ---------------------------------------------------------------- resend

    private static IQdMessageProvider Resend(RecordingHandler handler, ManualTimeProvider? time = null, string? webhook = null) =>
        new ResendProviderType().Create("resend", new JsonObject { ["apiKey"] = "re_key", ["from"] = "Ana <ana@example.com>", ["webhookSecret"] = webhook }, Deps(handler, time));

    [Fact]
    public async Task Resend_SendsJson_WithBearerAndIdempotencyKey_AndReturnsTheId()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(HttpStatusCode.OK, """{"id":"re-123"}"""));
        var result = await Resend(handler).SendAsync(new OutboundMessage { Id = "01MSG", Channel = "email", To = ["a@b.co"], Subject = "Hi", Text = "t", Html = "<p>t</p>", Tags = ["welcome mail"], Headers = new() { ["List-Unsubscribe"] = "<https://x>" } });
        Assert.Equal("re-123", result.ProviderMessageId);
        var (request, body) = Assert.Single(handler.Calls);
        Assert.Equal("https://api.resend.com/emails", request.RequestUri!.ToString());
        Assert.Equal("Bearer re_key", request.Headers.Authorization!.ToString());
        Assert.Equal("01MSG", request.Headers.GetValues("Idempotency-Key").Single());
        var json = JsonNode.Parse(body!)!;
        Assert.Equal("Ana <ana@example.com>", json["from"]!.GetValue<string>());
        Assert.Equal("a@b.co", json["to"]![0]!.GetValue<string>());
        Assert.Equal("welcome_mail", json["tags"]![0]!["value"]!.GetValue<string>());
        Assert.Equal("<https://x>", json["headers"]!["List-Unsubscribe"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(500, false)]
    [InlineData(429, false)]
    [InlineData(401, false)]
    [InlineData(403, false)]
    [InlineData(422, true)]
    public async Task Resend_MapsStatuses_ToTemporaryOrPermanent(int status, bool permanent)
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json((HttpStatusCode)status, """{"name":"validation_error","message":"bad"}""", r => { if (status == 429) r.Headers.RetryAfter = new(TimeSpan.FromSeconds(9)); }));
        var error = await Assert.ThrowsAsync<ProviderException>(() => Resend(handler).SendAsync(Email("a@b.co")));
        Assert.Equal(permanent, error.Permanent);
        if (status == 429) Assert.Equal(9, error.RetryAfterSeconds);
        Assert.DoesNotContain("re_key", error.Message);
    }

    [Fact]
    public async Task Resend_AnInvalidRecipient_IsReportedAsInvalidAddress()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(HttpStatusCode.UnprocessableEntity, """{"name":"invalid_to_address","message":"Invalid `to` field"}"""));
        var error = await Assert.ThrowsAsync<ProviderException>(() => Resend(handler).SendAsync(Email("a@b.co")));
        Assert.True(error.Permanent);
        Assert.Equal(["a@b.co"], error.InvalidAddresses);
    }

    private static (ProviderWebhookRequest Request, ManualTimeProvider Time) Signed(string secret, string body, long? timestamp = null, string? forceSig = null)
    {
        var time = new ManualTimeProvider();
        time.SetUtcNow(MessagingTestHost.Start);
        var ts = (timestamp ?? MessagingTestHost.Start.ToUnixTimeSeconds()).ToString();
        var key = Convert.FromBase64String(secret[6..]);
        var sig = Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"msg_1.{ts}.{body}")));
        return (new ProviderWebhookRequest(new Dictionary<string, string> { ["svix-id"] = "msg_1", ["svix-timestamp"] = ts, ["svix-signature"] = forceSig ?? $"v1,{sig}" }, body), time);
    }

    [Fact]
    public void Resend_Webhook_VerifiesTheSvixSignature_AndMapsEvents()
    {
        var secret = "whsec_" + Convert.ToBase64String(Encoding.UTF8.GetBytes("super-secret-key"));
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(HttpStatusCode.OK, "{}"));
        const string delivered = """{"type":"email.delivered","data":{"email_id":"re-1","to":["a@b.co"]}}""";
        const string bounced = """{"type":"email.bounced","data":{"email_id":"re-2","to":["b@b.co"],"bounce":{"type":"Permanent","message":"no mailbox"}}}""";
        const string transient = """{"type":"email.bounced","data":{"email_id":"re-3","to":["c@b.co"],"bounce":{"type":"Transient","message":"full"}}}""";
        const string complained = """{"type":"email.complained","data":{"email_id":"re-4","to":["d@b.co"]}}""";

        var (request, time) = Signed(secret, delivered);
        var provider = Resend(handler, time, secret);
        var evt = Assert.Single(provider.ParseWebhook(request));
        Assert.Equal(("re-1", "delivered"), (evt.ProviderMessageId, evt.Status));

        var hard = Assert.Single(Resend(handler, time, secret).ParseWebhook(Signed(secret, bounced).Request));
        Assert.True(hard.Hard);
        Assert.Equal("b@b.co", hard.Address);
        Assert.False(Assert.Single(Resend(handler, time, secret).ParseWebhook(Signed(secret, transient).Request)).Hard);
        Assert.Equal("complained", Assert.Single(Resend(handler, time, secret).ParseWebhook(Signed(secret, complained).Request)).Status);

        // wrong signature, tampered body, old timestamp, missing headers, no secret
        Assert.Equal(401, Assert.Throws<MessagingException>(() => provider.ParseWebhook(Signed(secret, delivered, forceSig: "v1,AAAA").Request)).Status);
        Assert.Equal(401, Assert.Throws<MessagingException>(() => provider.ParseWebhook(request with { Body = delivered.Replace("re-1", "re-9") })).Status);
        Assert.Equal(401, Assert.Throws<MessagingException>(() => provider.ParseWebhook(Signed(secret, delivered, MessagingTestHost.Start.ToUnixTimeSeconds() - 3600).Request)).Status);
        Assert.Equal(401, Assert.Throws<MessagingException>(() => provider.ParseWebhook(new ProviderWebhookRequest(new Dictionary<string, string>(), delivered))).Status);
        Assert.Equal(401, Assert.Throws<MessagingException>(() => Resend(handler, time).ParseWebhook(request)).Status);
        // one valid signature among several is enough
        var (multi, _) = Signed(secret, delivered);
        var withOld = multi with { Headers = new Dictionary<string, string>(multi.Headers) { ["svix-signature"] = "v1,AAAA " + multi.Headers["svix-signature"] } };
        Assert.Single(Resend(handler, time, secret).ParseWebhook(withOld));

        // the same svix-id again (a Svix retry): acknowledged and ignored (remembered for 10 minutes)
        var replay = Resend(handler, time, secret);
        Assert.Single(replay.ParseWebhook(request));
        Assert.Empty(replay.ParseWebhook(request));
    }

    // ---------------------------------------------------------------- telegram

    private static IQdMessageProvider Telegram(RecordingHandler handler) => new TelegramProviderType().Create("tg", new JsonObject { ["botToken"] = "123:ABC" }, Deps(handler));

    [Fact]
    public async Task Telegram_SendsToEveryChat_WithTheTokenInTheUrlOnly()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":77}}"""));
        var result = await Telegram(handler).SendAsync(new OutboundMessage { Id = "1", Channel = "chat", To = ["111", "222"], Subject = "Alert", Text = "Disk full", Data = new JsonObject { ["parseMode"] = "HTML" } });
        Assert.Equal("111:77", result.ProviderMessageId);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Equal("https://api.telegram.org/bot123:ABC/sendMessage", handler.Calls[0].Request.RequestUri!.ToString());
        var body = JsonNode.Parse(handler.Calls[1].Body!)!;
        Assert.Equal("222", body["chat_id"]!.GetValue<string>());
        Assert.Equal("Alert\nDisk full", body["text"]!.GetValue<string>());
        Assert.Equal("HTML", body["parse_mode"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(403, "Forbidden: bot was blocked by the user", true)]
    [InlineData(400, "Bad Request: chat not found", true)]
    [InlineData(429, "Too Many Requests: retry after 3", false)]
    [InlineData(500, "Internal", false)]
    [InlineData(401, "Unauthorized", false)]
    public async Task Telegram_MapsErrors(int status, string description, bool permanent)
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json((HttpStatusCode)status, $$$"""{"ok":false,"description":"{{{description}}}","parameters":{"retry_after":3}}"""));
        var error = await Assert.ThrowsAsync<ProviderException>(() => Telegram(handler).SendAsync(new OutboundMessage { Id = "1", Channel = "chat", To = ["111"], Text = "x" }));
        Assert.Equal(permanent, error.Permanent);
        if (status == 429) Assert.Equal(3, error.RetryAfterSeconds);
        if (permanent && status is 403 or 400) Assert.Equal(["111"], error.InvalidAddresses);
        Assert.DoesNotContain("123:ABC", error.Message);
    }

    [Fact]
    public async Task Telegram_OneBlockedChat_DoesNotFailTheOthers()
    {
        var handler = new RecordingHandler((_, body) => body!.Contains("\"111\"")
            ? RecordingHandler.Json(HttpStatusCode.Forbidden, """{"ok":false,"description":"Forbidden: bot was blocked by the user"}""")
            : RecordingHandler.Json(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":5}}"""));
        var result = await Telegram(handler).SendAsync(new OutboundMessage { Id = "1", Channel = "chat", To = ["111", "222"], Text = "x" });
        Assert.Equal("222:5", result.ProviderMessageId);
        Assert.Equal(["111"], result.InvalidAddresses);
    }

    // ---------------------------------------------------------------- fcm

    private static (string Json, string Pem) ServiceAccount()
    {
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportPkcs8PrivateKeyPem();
        var json = new JsonObject { ["project_id"] = "demo-app", ["client_email"] = "svc@demo-app.iam.gserviceaccount.com", ["private_key"] = pem }.ToJsonString();
        return (json, pem);
    }

    private static IQdMessageProvider Fcm(RecordingHandler handler, ManualTimeProvider? time = null) =>
        new FcmProviderType().Create("fcm", new JsonObject { ["serviceAccount"] = ServiceAccount().Json }, Deps(handler, time));

    private static HttpResponseMessage Token(int expires = 3600) => RecordingHandler.Json(HttpStatusCode.OK, $$$"""{"access_token":"ya29.token","expires_in":{{{expires}}}}""");

    [Fact]
    public async Task Fcm_SignsAJwt_CachesTheToken_AndSendsTheV1Payload()
    {
        var handler = new RecordingHandler((r, _) => r.RequestUri!.Host == "oauth2.googleapis.com" ? Token() : RecordingHandler.Json(HttpStatusCode.OK, """{"name":"projects/demo-app/messages/abc"}"""));
        var time = new ManualTimeProvider();
        var provider = Fcm(handler, time);
        var message = new OutboundMessage { Id = "1", Channel = "push", To = ["device-1"], Subject = "Rate alert", Text = "EUR above 5", Data = new JsonObject { ["rate"] = 5.01, ["pair"] = "EUR" }, Priority = MessagePriorities.High };
        var result = await provider.SendAsync(message);
        Assert.Equal("projects/demo-app/messages/abc", result.ProviderMessageId);
        await provider.SendAsync(message);
        Assert.Equal(1, handler.Calls.Count(c => c.Request.RequestUri!.Host == "oauth2.googleapis.com")); // token cached

        var oauth = handler.Calls.First();
        var assertion = Uri.UnescapeDataString(oauth.Body!.Split("assertion=")[1]);
        var parts = assertion.Split('.');
        var claims = JsonNode.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(parts[1].Replace('-', '+').Replace('_', '/').PadRight((parts[1].Length + 3) / 4 * 4, '='))))!;
        Assert.Equal("svc@demo-app.iam.gserviceaccount.com", claims["iss"]!.GetValue<string>());
        Assert.Equal("https://www.googleapis.com/auth/firebase.messaging", claims["scope"]!.GetValue<string>());

        var send = handler.Calls.First(c => c.Request.RequestUri!.Host == "fcm.googleapis.com");
        Assert.Equal("https://fcm.googleapis.com/v1/projects/demo-app/messages:send", send.Request.RequestUri!.ToString());
        Assert.Equal("Bearer ya29.token", send.Request.Headers.Authorization!.ToString());
        var payload = JsonNode.Parse(send.Body!)!["message"]!;
        Assert.Equal("device-1", payload["token"]!.GetValue<string>());
        Assert.Equal("Rate alert", payload["notification"]!["title"]!.GetValue<string>());
        Assert.Equal("5.01", payload["data"]!["rate"]!.GetValue<string>()); // data values are strings
        Assert.Equal("HIGH", payload["android"]!["priority"]!.GetValue<string>());

        // the token is renewed shortly before it expires
        time.Advance(TimeSpan.FromMinutes(59.5));
        await provider.SendAsync(message);
        Assert.Equal(2, handler.Calls.Count(c => c.Request.RequestUri!.Host == "oauth2.googleapis.com"));
    }

    [Theory]
    [InlineData(404, """{"error":{"status":"NOT_FOUND","details":[{"errorCode":"UNREGISTERED"}]}}""", true, true)]
    [InlineData(404, """{"error":{"status":"NOT_FOUND","message":"Requested entity was not found."}}""", false, false)]
    [InlineData(403, """{"error":{"status":"PERMISSION_DENIED","details":[{"errorCode":"SENDER_ID_MISMATCH"}]}}""", false, false)]
    [InlineData(400, """{"error":{"status":"INVALID_ARGUMENT","message":"The registration token is not a valid FCM registration token"}}""", true, true)]
    [InlineData(400, """{"error":{"status":"INVALID_ARGUMENT","message":"Invalid JSON payload"}}""", true, false)]
    [InlineData(503, """{"error":{"status":"UNAVAILABLE"}}""", false, false)]
    [InlineData(429, """{"error":{"status":"QUOTA_EXCEEDED"}}""", false, false)]
    public async Task Fcm_MapsErrors_AndOnlyBadTokensAreInvalid(int status, string body, bool permanent, bool invalidToken)
    {
        var handler = new RecordingHandler((r, _) => r.RequestUri!.Host == "oauth2.googleapis.com" ? Token() : RecordingHandler.Json((HttpStatusCode)status, body));
        var error = await Assert.ThrowsAsync<ProviderException>(() => Fcm(handler).SendAsync(new OutboundMessage { Id = "1", Channel = "push", To = ["device-1"], Text = "x" }));
        Assert.Equal(permanent, error.Permanent);
        Assert.Equal(invalidToken, error.InvalidAddresses is { Count: 1 });
    }

    [Fact]
    public async Task Fcm_A401_RefreshesTheTokenOnce()
    {
        var sends = 0;
        var handler = new RecordingHandler((r, _) => r.RequestUri!.Host == "oauth2.googleapis.com" ? Token()
            : ++sends == 1 ? RecordingHandler.Json(HttpStatusCode.Unauthorized, """{"error":{"status":"UNAUTHENTICATED"}}""") : RecordingHandler.Json(HttpStatusCode.OK, """{"name":"n1"}"""));
        var result = await Fcm(handler).SendAsync(new OutboundMessage { Id = "1", Channel = "push", To = ["d"], Text = "x" });
        Assert.Equal("n1", result.ProviderMessageId);
        Assert.Equal(2, handler.Calls.Count(c => c.Request.RequestUri!.Host == "oauth2.googleapis.com"));
    }

    [Fact]
    public void ProviderTypes_RejectMissingSettings()
    {
        Assert.Throws<ArgumentException>(() => new FcmProviderType().Create("f", new JsonObject { ["serviceAccount"] = """{"project_id":"x"}""" }, Deps(new RecordingHandler((_, _) => new HttpResponseMessage()))));
        Assert.Throws<ArgumentException>(() => new TelegramProviderType().Create("t", [], Deps(new RecordingHandler((_, _) => new HttpResponseMessage()))));
        Assert.Throws<ArgumentException>(() => new ResendProviderType().Create("r", new JsonObject { ["apiKey"] = "k" }, Deps(new RecordingHandler((_, _) => new HttpResponseMessage()))));
        Assert.Throws<ArgumentException>(() => new SmtpProviderType().Create("s", new JsonObject { ["host"] = "h", ["from"] = "x@y.co", ["port"] = 99999 }, Deps(new RecordingHandler((_, _) => new HttpResponseMessage()))));
        Assert.Throws<ArgumentException>(() => new SmtpProviderType().Create("s", new JsonObject { ["host"] = "h", ["from"] = "x@y.co", ["security"] = "ssl3" }, Deps(new RecordingHandler((_, _) => new HttpResponseMessage()))));
    }

    // ---------------------------------------------------------------- smtp

    /// <summary>A tiny in-process SMTP server: records the DATA of each message; <c>reject</c> decides a reply per RCPT address.</summary>
    internal sealed class FakeSmtp : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        public List<string> Messages { get; } = [];
        public List<string> Recipients { get; } = [];
        public Func<string, string?> Reject { get; set; } = _ => null;
        public string? DataReply { get; set; }
        public string? MailReply { get; set; }
        public TimeSpan DataDelay { get; set; }

        /// <summary>Completed when a message has been received and the server starts its <see cref="DataDelay"/>.</summary>
        public TaskCompletionSource DataReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool RequireAuth { get; set; }
        public string? AuthSeen { get; private set; }
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public FakeSmtp()
        {
            _listener.Start();
            _loop = Task.Run(async () =>
            {
                try
                {
                    while (!_stop.IsCancellationRequested) _ = Handle(await _listener.AcceptTcpClientAsync(_stop.Token));
                }
                catch (OperationCanceledException)
                {
                }
            });
        }

        private async Task Handle(TcpClient client)
        {
            using var _ = client;
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake ESMTP");
            while (await reader.ReadLineAsync() is { } line)
            {
                var upper = line.ToUpperInvariant();
                if (upper.StartsWith("EHLO") || upper.StartsWith("HELO")) await writer.WriteLineAsync(RequireAuth ? "250-fake\r\n250 AUTH PLAIN" : "250 fake");
                else if (upper.StartsWith("AUTH PLAIN"))
                {
                    AuthSeen = Encoding.UTF8.GetString(Convert.FromBase64String(line[11..])).Replace('\0', '|');
                    await writer.WriteLineAsync("235 ok");
                }
                else if (upper.StartsWith("MAIL FROM")) await writer.WriteLineAsync(MailReply ?? "250 ok");
                else if (upper.StartsWith("RCPT TO"))
                {
                    var address = line[(line.IndexOf('<') + 1)..line.IndexOf('>')];
                    Recipients.Add(address);
                    await writer.WriteLineAsync(Reject(address) ?? "250 ok");
                }
                else if (upper == "DATA")
                {
                    await writer.WriteLineAsync("354 go");
                    var data = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } l && l != ".") data.AppendLine(l);
                    if (DataDelay > TimeSpan.Zero)
                    {
                        // a slow server: it accepts the message only if the sender is still there when it answers
                        DataReceived.TrySetResult();
                        await Task.Delay(DataDelay);
                        if (client.Client.Poll(1000, SelectMode.SelectRead) && client.Client.Available == 0) break;
                    }
                    Messages.Add(data.ToString());
                    await writer.WriteLineAsync(DataReply ?? "250 queued as 42");
                }
                else if (upper == "QUIT")
                {
                    await writer.WriteLineAsync("221 bye");
                    return;
                }
                else await writer.WriteLineAsync("250 ok");
            }
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static IQdMessageProvider Smtp(FakeSmtp server, string? user = null) =>
        new SmtpProviderType().Create("smtp", new JsonObject { ["host"] = "127.0.0.1", ["port"] = server.Port, ["security"] = "none", ["from"] = "Ana <ana@example.com>", ["user"] = user, ["password"] = user == null ? null : "pw" }, Deps(new RecordingHandler((_, _) => new HttpResponseMessage())));

    [Fact]
    public async Task Smtp_DeliversMultipartMail_WithHeaders_ToTheServer()
    {
        await using var server = new FakeSmtp();
        var result = await Smtp(server).SendAsync(new OutboundMessage
        {
            Id = "1", Channel = "email", To = ["bob@example.com"], Subject = "Hello", Text = "plain body", Html = "<p>html body</p>", Headers = new() { ["List-Unsubscribe"] = "<https://x/u>" },
        });
        Assert.NotEmpty(result.ProviderMessageId);
        var data = Assert.Single(server.Messages);
        Assert.Contains("Subject: Hello", data);
        Assert.Contains("From: Ana <ana@example.com>", data);
        Assert.Contains("List-Unsubscribe: <https://x/u>", data);
        Assert.Contains("multipart/alternative", data);
        Assert.Contains("plain body", data);
        Assert.Equal(["bob@example.com"], server.Recipients);
    }

    [Fact]
    public async Task Smtp_PartialRecipients_ReportsTheRejectedOnes()
    {
        await using var server = new FakeSmtp { Reject = a => a.StartsWith("bad") ? "550 5.1.1 no such user" : null };
        var result = await Smtp(server).SendAsync(Email("good@example.com", "bad@example.com"));
        Assert.Equal(["bad@example.com"], result.InvalidAddresses);
        Assert.Single(server.Messages);
    }

    [Fact]
    public async Task Smtp_A550ForTheOnlyRecipient_IsPermanent_AndInvalid()
    {
        await using var server = new FakeSmtp { Reject = _ => "550 5.1.1 no such user" };
        var error = await Assert.ThrowsAsync<ProviderException>(() => Smtp(server).SendAsync(Email("bad@example.com")));
        Assert.True(error.Permanent, error.Message);
        Assert.True(error.InvalidAddresses != null, $"{error.Code} {error.Message}");
        Assert.Equal(["bad@example.com"], error.InvalidAddresses);
    }

    [Fact]
    public async Task Smtp_Only550_551_553_NameAnInvalidAddress_OtherRejectsAreNotSuppressed()
    {
        await using var server = new FakeSmtp { Reject = a => a.StartsWith("policy") ? "554 5.7.1 refused by policy" : a.StartsWith("gone") ? "550 5.1.1 no such user" : null };
        var gone = await Assert.ThrowsAsync<ProviderException>(() => Smtp(server).SendAsync(Email("gone@example.com")));
        Assert.True(gone.Permanent);
        Assert.Equal(["gone@example.com"], gone.InvalidAddresses);
        var policy = await Assert.ThrowsAsync<ProviderException>(() => Smtp(server).SendAsync(Email("policy@example.com")));
        Assert.True(policy.Permanent);
        Assert.Null(policy.InvalidAddresses);
    }

    [Fact]
    public async Task Smtp_ASendPastItsDeadline_IsAborted_SoTheRetryDoesNotDeliverTwice()
    {
        await using var server = new FakeSmtp { DataDelay = TimeSpan.FromSeconds(4) };
        using var deadline = new CancellationTokenSource();
        var first = Smtp(server).SendAsync(Email("ok@example.com"), deadline.Token);
        // The deadline passes while the server is slow to answer, not while a busy test process is still connecting: it passes once the server has the message
        await server.DataReceived.Task.WaitAsync(TimeSpan.FromSeconds(60));
        await deadline.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        server.DataDelay = TimeSpan.Zero;
        await Smtp(server).SendAsync(Email("ok@example.com")); // the retry
        await Task.Delay(4500); // the slow answer of the first connection comes after the sender left
        Assert.Single(server.Messages);
    }

    [Fact]
    public async Task Smtp_TheProviderTimeout_BoundsTheWholeSend_AsATemporaryError()
    {
        await using var server = new FakeSmtp { DataDelay = TimeSpan.FromSeconds(5) };
        var deps = new ProviderDeps { Http = new HttpClient(), Time = TimeProvider.System, Timeout = TimeSpan.FromSeconds(1), Capture = _ => Task.CompletedTask };
        var provider = new SmtpProviderType().Create("smtp", new JsonObject { ["host"] = "127.0.0.1", ["port"] = server.Port, ["security"] = "none", ["from"] = "a@example.com" }, deps);
        var started = DateTime.UtcNow;
        var error = await Assert.ThrowsAsync<ProviderException>(() => provider.SendAsync(Email("ok@example.com")));
        Assert.False(error.Permanent);
        Assert.Equal("timeout", error.Code);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task Smtp_StartTlsNotOffered_IsTemporary_AndNothingIsSentInTheClear()
    {
        await using var server = new FakeSmtp();
        var provider = new SmtpProviderType().Create("smtp", new JsonObject { ["host"] = "127.0.0.1", ["port"] = server.Port, ["security"] = "starttls", ["from"] = "a@example.com" }, Deps(new RecordingHandler((_, _) => new HttpResponseMessage())));
        var error = await Assert.ThrowsAsync<ProviderException>(() => provider.SendAsync(Email("ok@example.com")));
        Assert.False(error.Permanent);
        Assert.Empty(server.Messages);
    }

    [Fact]
    public async Task Smtp_ListUnsubscribe_IsTheUrlInAngleBrackets_Unencoded()
    {
        await using var server = new FakeSmtp();
        var mail = Email("ok@example.com");
        mail.Headers = new Dictionary<string, string> { ["List-Unsubscribe"] = "<https://x.example/api/qd/messaging/unsubscribe?t=abc.def>", ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click" };
        await Smtp(server).SendAsync(mail);
        var raw = server.Messages.Single().Replace("\r\n ", " ").Replace("\n ", " ");
        Assert.Contains("List-Unsubscribe: <https://x.example/api/qd/messaging/unsubscribe?t=abc.def>", raw);
        Assert.Contains("List-Unsubscribe-Post: List-Unsubscribe=One-Click", raw);
    }

    [Fact]
    public async Task Smtp_ARefusedSender_IsAConfigurationError_Temporary_NeverASuppression()
    {
        await using var server = new FakeSmtp { MailReply = "550 5.7.1 sender not allowed" };
        var error = await Assert.ThrowsAsync<ProviderException>(() => Smtp(server).SendAsync(Email("ok@example.com")));
        Assert.False(error.Permanent);
        Assert.Null(error.InvalidAddresses);
        Assert.Equal("smtp_sender", error.Code);
    }

    [Fact]
    public async Task Smtp_ADataStage5xx_FailsTheMessage_WithoutSuppressing()
    {
        await using var server = new FakeSmtp { DataReply = "554 5.6.0 message rejected as spam" };
        var error = await Assert.ThrowsAsync<ProviderException>(() => Smtp(server).SendAsync(Email("ok@example.com")));
        Assert.True(error.Permanent);
        Assert.Null(error.InvalidAddresses);
    }

    [Fact]
    public async Task Smtp_MixedRecipientRefusals_550And450_IsTemporary_AcceptedPlus450_IsSentWithTheUnaccepted()
    {
        await using var server = new FakeSmtp { Reject = a => a.StartsWith("gone") ? "550 no such user" : a.StartsWith("busy") ? "450 busy" : null };
        var all = await Assert.ThrowsAsync<ProviderException>(() => Smtp(server).SendAsync(Email("gone@example.com", "busy@example.com")));
        Assert.False(all.Permanent);
        Assert.Null(all.InvalidAddresses);
        var some = await Smtp(server).SendAsync(Email("ok@example.com", "busy@example.com", "gone@example.com"));
        Assert.Equal(["busy@example.com"], some.Unaccepted);
        Assert.Equal(["gone@example.com"], some.InvalidAddresses);
    }

    [Fact]
    public async Task Smtp_TheMessageId_CarriesTheFromDomain()
    {
        await using var server = new FakeSmtp();
        var result = await Smtp(server).SendAsync(Email("ok@example.com"));
        Assert.EndsWith("@example.com", result.ProviderMessageId);
        Assert.Contains("@example.com>", server.Messages.Single());
    }

    [Fact]
    public async Task Smtp_A4xxReject_IsTemporaryForThatAddress_NeverSuppressed()
    {
        await using var server = new FakeSmtp { Reject = a => a.StartsWith("busy") ? "450 4.2.1 mailbox busy" : null };
        var partial = await Smtp(server).SendAsync(Email("good@example.com", "busy@example.com"));
        Assert.Null(partial.InvalidAddresses); // not invalid: it may work later
        Assert.Single(server.Messages);
        await using var all = new FakeSmtp { Reject = _ => "450 4.2.1 mailbox busy" };
        var error = await Assert.ThrowsAsync<ProviderException>(() => Smtp(all).SendAsync(Email("busy@example.com")));
        Assert.False(error.Permanent);
        Assert.Null(error.InvalidAddresses);
    }

    [Fact]
    public async Task Smtp_A4xx_IsTemporary()
    {
        await using var server = new FakeSmtp { DataReply = "451 4.3.0 try again later" };
        var error = await Assert.ThrowsAsync<ProviderException>(() => Smtp(server).SendAsync(Email("a@example.com")));
        Assert.False(error.Permanent);
        Assert.Equal("smtp_451", error.Code);
    }

    [Fact]
    public async Task Smtp_ANetworkError_IsTemporary()
    {
        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        var provider = new SmtpProviderType().Create("smtp", new JsonObject { ["host"] = "127.0.0.1", ["port"] = port, ["security"] = "none", ["from"] = "a@example.com" }, Deps(new RecordingHandler((_, _) => new HttpResponseMessage())));
        var error = await Assert.ThrowsAsync<ProviderException>(() => provider.SendAsync(Email("a@example.com")));
        Assert.False(error.Permanent);
    }

    [Fact]
    public async Task Smtp_Login_IsSentWhenConfigured_AndTestConnects()
    {
        await using var server = new FakeSmtp { RequireAuth = true };
        var provider = Smtp(server, "ana");
        await provider.TestAsync();
        await provider.SendAsync(Email("a@example.com"));
        Assert.Equal("|ana|pw", server.AuthSeen);
    }
}
