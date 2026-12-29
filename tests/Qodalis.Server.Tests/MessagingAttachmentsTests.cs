using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Qodalis.Server.Plugin.Messaging;
using Qodalis.Server.Plugin.Messaging.Fcm;
using Qodalis.Server.Plugin.Messaging.Resend;
using Qodalis.Server.Plugin.Messaging.Smtp;
using Qodalis.Server.Plugin.Messaging.Telegram;
using Qodalis.Server.Tests.Helpers;

namespace Qodalis.Server.Tests;

// Attachments in messaging (spec: web-cli docs/superpowers/specs/2026-12-19-reports-plugin-design.md, section 15.3): validation, the provider
// capability, retries, records, capture and the providers' wire shapes. The service tests run on the in-memory and on an SQLite (EF Core) store.

public class MessagingAttachmentsTests
{
    private static readonly byte[] Pdf = Encoding.Latin1.GetBytes("%PDF-1.4 hello é\u0000\u0001ÿ binary");
    private const string Admin = MessagingTestHost.Admin;
    private static readonly string AllUser = $"admin;{MessagingTestHost.All}";

    private static object Att(string name = "report.pdf", byte[]? bytes = null, string type = "application/pdf") =>
        new { name, contentType = type, content = Convert.ToBase64String(bytes ?? Pdf) };

    private static Dictionary<string, object?> Mail(object? attachments = null, string channel = "email", string[]? to = null) => new()
    {
        ["channel"] = channel, ["to"] = to ?? ["ana@example.com"], ["subject"] = "Report", ["text"] = "Attached", ["attachments"] = attachments,
    };

    private static async Task<MessagingTestHost> StartAsync(bool sqlite, bool capable = true, Action<MessagingOptions>? options = null, Action<Qodalis.Server.Extensions.QdBuilder>? qd = null)
    {
        var h = await MessagingTestHost.StartAsync(sqlite, options, qd);
        h.Primary.Attachments = capable;
        return h;
    }

    private static SendInput Input(params AttachmentInput[] attachments) => new()
    {
        Channel = "email", To = ["ana@example.com"], Subject = "S", Text = "T", Attachments = [.. attachments],
    };

    // ---------------------------------------------------------------- the service

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SendsThemToACapableProvider_WithTheSizeFromTheDecodedBytes_NeverTheGivenOne(bool sqlite)
    {
        await using var h = await StartAsync(sqlite);
        var (status, body) = await h.PostAsync($"{Admin}/send", Mail(new[] { new { name = "a.pdf", contentType = "application/pdf", content = Convert.ToBase64String(Pdf), size = 1 } }));
        Assert.Equal(HttpStatusCode.Accepted, status);
        await h.Tick();
        var sent = Assert.Single(h.Primary.Sent);
        var attachment = Assert.Single(sent.Attachments!);
        Assert.Equal("a.pdf", attachment.Name);
        Assert.Equal("application/pdf", attachment.ContentType);
        Assert.Equal(Pdf.Length, attachment.Size);
        Assert.Equal(Pdf, attachment.Content);
        Assert.Equal("sent", MessagingTestHost.Str(await h.MessageAsync(MessagingTestHost.Str(body, "id")), "status"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TakesBytesFromCode_AndDefaultsTheContentType(bool sqlite)
    {
        await using var h = await StartAsync(sqlite);
        await h.Messaging.SendAsync(Input(new AttachmentInput { Name = "a.bin", Content = Pdf }, new AttachmentInput { Name = "b.bin", ContentType = "application/x-bin", Content = [1, 2, 3] }));
        await h.Tick();
        var sent = h.Primary.Sent[0].Attachments!;
        Assert.Equal([("a.bin", "application/octet-stream", Pdf.Length), ("b.bin", "application/x-bin", 3)], sent.Select(a => (a.Name, a.ContentType, a.Size)));
        Assert.Equal(new byte[] { 1, 2, 3 }, sent[1].Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheRecordAndTheListKeepNameTypeAndSizeOnly_NeverTheContent(bool sqlite)
    {
        await using var h = await StartAsync(sqlite);
        var (_, body) = await h.PostAsync($"{Admin}/send", Mail(new[] { Att() }));
        var id = MessagingTestHost.Str(body, "id");
        var list = await h.GetAsync($"{Admin}/messages", AllUser);
        var expected = new[] { ("report.pdf", "application/pdf", Pdf.Length) };
        Assert.Equal(expected, Infos(list.Body.GetProperty("items")[0].GetProperty("attachments")));
        Assert.DoesNotContain(Convert.ToBase64String(Pdf), list.Body.GetRawText());
        var one = await h.MessageAsync(id);
        Assert.Equal(expected, Infos(one.GetProperty("attachments")));
        Assert.DoesNotContain(Convert.ToBase64String(Pdf), one.GetRawText());
        Assert.Equal(new AttachmentInfo("report.pdf", "application/pdf", Pdf.Length), Assert.Single((await h.Store.GetMessageAsync(id))!.Attachments));
    }

    private static (string, string, int)[] Infos(JsonElement e) => [.. e.EnumerateArray().Select(a => (a.GetProperty("name").GetString()!, a.GetProperty("contentType").GetString()!, a.GetProperty("size").GetInt32()))];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AMessageWithoutAttachments_HasAnEmptyList(bool sqlite)
    {
        await using var h = await StartAsync(sqlite);
        var (_, body) = await h.PostAsync($"{Admin}/send", Mail());
        Assert.Equal(0, (await h.MessageAsync(MessagingTestHost.Str(body, "id"))).GetProperty("attachments").GetArrayLength());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheTotalSizeOverMaxAttachmentBytes_Is400AttachmentsTooLarge_DecodedBytesAllTogether(bool sqlite)
    {
        await using var h = await StartAsync(sqlite, options: o => o.MaxAttachmentBytes = 100);
        Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync($"{Admin}/send", Mail(new[] { Att("a", new byte[60]), Att("b", new byte[40]) }))).Status);
        var (status, over) = await h.PostAsync($"{Admin}/send", Mail(new[] { Att("a", new byte[60]), Att("b", new byte[41]) }));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("attachments_too_large", over.GetProperty("code").GetString());
        Assert.Equal("attachments", over.GetProperty("field").GetString());
        Assert.Equal("attachments: at most 100 bytes in all", over.GetProperty("error").GetString());
        Assert.Equal("attachments_too_large", (await h.PostAsync($"{Admin}/send", Mail(new[] { Att("a", new byte[5000]) }))).Body.GetProperty("code").GetString());
        var error = await Assert.ThrowsAsync<MessagingException>(() => h.Messaging.SendAsync(Input(new AttachmentInput { Name = "a", Content = new byte[101] })));
        Assert.Equal("attachments_too_large", error.Code);
    }

    [Fact]
    public async Task TheDefaultLimitIs10Mb()
    {
        await using var h = await StartAsync(false);
        Assert.Equal(MessageAttachmentLimits.DefaultMaxAttachmentBytes, new MessagingOptions().MaxAttachmentBytes);
        Assert.Equal(10_485_760, MessageAttachmentLimits.DefaultMaxAttachmentBytes);
        Assert.Equal("attachments_too_large", (await h.PostAsync($"{Admin}/send", Mail(new[] { Att("a", new byte[10_485_761]) }))).Body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync($"{Admin}/send", Mail(new[] { Att("a", new byte[10_485_760]) }))).Status);
    }

    [Fact]
    public async Task AtMost10Attachments()
    {
        await using var h = await StartAsync(false);
        var ten = Enumerable.Range(0, 10).Select(i => Att($"f{i}.txt", [(byte)'x'])).ToList();
        Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync($"{Admin}/send", Mail(ten))).Status);
        var (status, body) = await h.PostAsync($"{Admin}/send", Mail(ten.Append(Att("f10.txt", [(byte)'x'])).ToList()));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("too_many_attachments", body.GetProperty("code").GetString());
    }

    public static IEnumerable<object[]> Invalid() =>
    [
        ["an empty name", Att("")],
        ["a name over 200 characters", Att(new string('a', 201))],
        ["a slash", Att("../etc/passwd")],
        ["a backslash", Att("dir\\file.txt")],
        ["a control character", Att("a\nb.txt")],
        ["a dot name", Att("..")],
        ["a content type that is not one", Att("a.txt", Pdf, "not a type")],
        ["content that is not base64", new { name = "a.txt", contentType = "text/plain", content = "not base64!!" }],
        ["a missing content", new { name = "a.txt", contentType = "text/plain" }],
        ["a content that is a number", new { name = "a.txt", content = 5 }],
        ["a name that is a number", new { name = 5, content = "eA==" }],
        ["a non-object", "a.txt"],
    ];

    [Theory]
    [MemberData(nameof(Invalid))]
    public async Task Refuses_With400InvalidAttachment(string label, object bad)
    {
        await using var h = await StartAsync(false);
        var (status, body) = await h.PostAsync($"{Admin}/send", Mail(new[] { bad }));
        Assert.True(status == HttpStatusCode.BadRequest, $"{label}: {status}");
        Assert.Equal("invalid_attachment", body.GetProperty("code").GetString());
        Assert.Equal("attachments", body.GetProperty("field").GetString());
    }

    [Fact]
    public async Task AttachmentsThatAreNotAList_Are400()
    {
        await using var h = await StartAsync(false);
        var (status, body) = await h.PostAsync($"{Admin}/send", Mail("nope"));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("invalid_attachment", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task ANameOf200Characters_AndAUnicodeName_AreFine()
    {
        await using var h = await StartAsync(false);
        Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync($"{Admin}/send", Mail(new[] { Att(new string('a', 200)), Att("Raport lunar ăîș.pdf") }))).Status);
    }

    [Fact]
    public async Task AProviderWithoutSupport_IsAttachmentsUnsupported_NoAttachmentsStillSends()
    {
        await using var h = await StartAsync(false, capable: false);
        Assert.False(h.Messaging.SupportsAttachments("email"));
        var (status, body) = await h.PostAsync($"{Admin}/send", Mail(new[] { Att() }));
        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("attachments_unsupported", body.GetProperty("code").GetString());
        Assert.Equal("no email provider supports attachments", body.GetProperty("error").GetString());
        var error = await Assert.ThrowsAsync<MessagingException>(() => h.Messaging.SendAsync(Input(new AttachmentInput { Name = "a", Content = [1] })));
        Assert.Equal("attachments_unsupported", error.Code);
        Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync($"{Admin}/send", Mail())).Status);
        await h.Tick();
        Assert.Null(Assert.Single(h.Primary.Sent).Attachments);
    }

    [Fact]
    public async Task SupportsAttachments_FollowsTheProviderOfTheChannel_AndTheNamedOne()
    {
        await using var h = await StartAsync(false);
        Assert.True(h.Messaging.SupportsAttachments("email"));
        Assert.True(h.Messaging.SupportsAttachments("email", "primary"));
        Assert.False(h.Messaging.SupportsAttachments("email", "secondary"));
        Assert.False(h.Messaging.SupportsAttachments("email", "other"));
        Assert.False(h.Messaging.SupportsAttachments("sms"));
        var viaInterface = (IQdMessaging)h.Messaging;
        Assert.True(viaInterface.SupportsAttachments("email"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithSeveralProviders_TheMessageGoesToTheOneThatSupportsAttachments(bool sqlite)
    {
        await using var h = await StartAsync(sqlite, capable: false);
        h.Secondary.Attachments = true;
        Assert.True(h.Messaging.SupportsAttachments("email"));
        await h.Messaging.SendAsync(Input(new AttachmentInput { Name = "a", Content = [(byte)'x'] }));
        await h.Tick();
        Assert.Empty(h.Primary.Sent);
        Assert.Single(h.Secondary.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARetrySendsTheContentAgain_FromTheStore(bool sqlite)
    {
        await using var h = await StartAsync(sqlite);
        h.Primary.Outcomes.Enqueue(new ProviderException("try later", false));
        var result = await h.Messaging.SendAsync(Input(new AttachmentInput { Name = "a.pdf", ContentType = "application/pdf", Content = Pdf }));
        await h.Tick();
        Assert.Single(h.Primary.Sent);
        Assert.Equal("queued", (await h.Store.GetMessageAsync(result.Id))!.Status);
        h.Time.Advance(TimeSpan.FromSeconds(120));
        await h.Tick();
        Assert.Equal(2, h.Primary.Sent.Count);
        Assert.Equal(Pdf, h.Primary.Sent[1].Attachments![0].Content);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AManualRetryOfAFailedMessage_StillHasTheContent(bool sqlite)
    {
        await using var h = await StartAsync(sqlite);
        h.Primary.Outcomes.Enqueue(new ProviderException("bad", true));
        h.Secondary.Attachments = true;
        var result = await h.Messaging.SendAsync(Input(new AttachmentInput { Name = "a.pdf", Content = Pdf }));
        await h.Tick();
        // the failover to the second provider (it takes attachments too) already used the content from the store
        Assert.Equal(Pdf.Length, h.Secondary.Sent.Concat(h.Primary.Sent).Last().Attachments![0].Size);
        h.Secondary.Outcomes.Enqueue(new ProviderException("bad", true));
        var (status, _) = await h.PostAsync($"{Admin}/messages/{result.Id}/retry", null, AllUser);
        Assert.Equal(HttpStatusCode.OK, status);
        await h.Tick();
        Assert.All(h.Primary.Sent.Concat(h.Secondary.Sent), m => Assert.Equal(Pdf.Length, m.Attachments![0].Size));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IfTheContentIsGone_TheMessageFailsWithAClearError_InsteadOfSendingWithoutTheFiles(bool sqlite)
    {
        await using var h = await StartAsync(sqlite);
        var result = await h.Messaging.SendAsync(Input(new AttachmentInput { Name = "a.pdf", Content = Pdf }));
        // a store that lost the content
        if (sqlite)
        {
            SqliteConnection.ClearAllPools();
            await using var connection = new SqliteConnection($"Data Source={h.DbPath}");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE '%MessageAttachments'";
            var table = (string)(await command.ExecuteScalarAsync())!;
            command.CommandText = $"DELETE FROM \"{table}\"";
            await command.ExecuteNonQueryAsync();
        }
        else
        {
            ((System.Collections.IDictionary)typeof(InMemoryMessagingStore).GetField("_attachments", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(h.Store)!).Clear();
        }
        await h.Tick();
        Assert.Empty(h.Primary.Sent);
        var message = (await h.Store.GetMessageAsync(result.Id))!;
        Assert.Equal("failed", message.Status);
        Assert.Contains("no longer stored", message.Error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheContentGoesWithTheMessage_WhenItIsCleanedUp(bool sqlite)
    {
        await using var h = await StartAsync(sqlite);
        var result = await h.Messaging.SendAsync(Input(new AttachmentInput { Name = "a.pdf", Content = Pdf }));
        await h.Tick();
        Assert.Single(await h.Store.GetAttachmentsAsync(result.Id));
        h.Time.Advance(TimeSpan.FromDays(100));
        Assert.True(await h.Messaging.CleanupAsync() > 0);
        Assert.Empty(await h.Store.GetAttachmentsAsync(result.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatIsSplitPerRecipient_EachMessageKeepsTheFiles(bool sqlite)
    {
        await using var h = await StartAsync(sqlite);
        var result = await h.Messaging.SendAsync(new SendInput
        {
            Channel = "chat", To = ["1", "2"], Text = "T", Attachments = [new AttachmentInput { Name = "a.txt", ContentType = "text/plain", Content = "hi"u8.ToArray() }],
        });
        Assert.Equal(2, result.Ids.Count);
        await h.Tick();
        await h.Tick();
        Assert.Equal(["1", "2"], h.Primary.Sent.Select(m => m.To[0]).Order());
        foreach (var m in h.Primary.Sent)
        {
            Assert.Equal("a.txt", m.Attachments![0].Name);
            Assert.Equal(2, m.Attachments[0].Size);
        }
    }

    [Fact]
    public async Task GetProviders_SaysWhichProvidersTakeAttachments()
    {
        await using var h = await StartAsync(false);
        var (_, body) = await h.GetAsync($"{Admin}/providers", AllUser);
        var items = body.GetProperty("items").EnumerateArray().ToDictionary(i => i.GetProperty("id").GetString()!);
        Assert.True(items["primary"].GetProperty("attachments").GetBoolean());
        Assert.False(items["secondary"].GetProperty("attachments").GetBoolean());
    }

    [Fact]
    public async Task ADatabaseOfAnEarlierRelease_GetsTheAttachmentsTableAndColumns_OnFirstUse()
    {
        string path;
        await using (var first = await StartAsync(true))
        {
            path = first.DbPath!;
            await first.Messaging.SendAsync(Input(new AttachmentInput { Name = "x", Content = [1] }));
            // the tables of the release before: no Attachments columns, no attachments table
            SqliteConnection.ClearAllPools();
            await using var connection = new SqliteConnection($"Data Source={path}");
            await connection.OpenAsync();
            async Task<string> Table(string suffix)
            {
                await using var find = connection.CreateCommand();
                find.CommandText = $"SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE '%{suffix}'";
                return (string)(await find.ExecuteScalarAsync())!;
            }
            foreach (var sql in new[]
            {
                $"DROP TABLE \"{await Table("MessageAttachments")}\"",
                $"ALTER TABLE \"{await Table("Messages")}\" DROP COLUMN Attachments",
                $"ALTER TABLE \"{await Table("MessageCapture")}\" DROP COLUMN Attachments",
            })
            {
                await using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteNonQueryAsync();
            }
        }
        SqliteConnection.ClearAllPools();
        await using var h = await MessagingTestHost.StartAsync(true, sharedDb: path);
        h.Primary.Attachments = true;
        var result = await h.Messaging.SendAsync(Input(new AttachmentInput { Name = "a.pdf", Content = Pdf }));
        await h.Tick();
        Assert.Equal(Pdf, h.Primary.Sent.Last().Attachments![0].Content);
        Assert.Equal(new AttachmentInfo("a.pdf", "application/octet-stream", Pdf.Length), Assert.Single((await h.Store.GetMessageAsync(result.Id))!.Attachments));
    }

    // ---------------------------------------------------------------- the send route's body

    [Fact]
    public void TheSendRouteTakes16Mb_AndEveryOtherRoute1Mb_AndAuthRunsBeforeTheBodyIsRead()
    {
        var controller = typeof(MessagingController);
        static long Limit(System.Reflection.MemberInfo member) =>
            (long)typeof(Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute).GetField("_bytes", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(member.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute), false).Single())!;
        var send = controller.GetMethod(nameof(MessagingController.Send))!;
        Assert.Equal(1_000_000, Limit(controller));
        Assert.Equal(16L * 1024 * 1024, Limit(send));
        // an authorization filter (it runs before model binding and the body)
        Assert.Single(send.GetCustomAttributes(typeof(Qodalis.Server.Security.QdAuthorizeBeforeBodyAttribute), false));
        Assert.All(send.GetParameters(), p => Assert.NotEqual(typeof(JsonElement), p.ParameterType));
    }

    private sealed class CountingContent(byte[] bytes) : HttpContent
    {
        public int ReadCount;

        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            Interlocked.Increment(ref ReadCount);
            return stream.WriteAsync(bytes).AsTask();
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    [Fact]
    public async Task OnAProtectedServer_ASendWithoutSignIn_IsRefusedAnd403WithoutThePermission_AcceptedWithIt()
    {
        await using var h = await StartAsync(false, qd: c => c.ServerOptions.RequireAuthentication = true);
        var body = JsonSerializer.Serialize(Mail(new[] { Att("big.bin", new byte[2_000_000]) }));
        var request = new HttpRequestMessage(HttpMethod.Post, $"{Admin}/send") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        Assert.Equal(HttpStatusCode.Unauthorized, (await h.Client.SendAsync(request)).StatusCode);
        var denied = await h.SendAsync(HttpMethod.Post, $"{Admin}/send", body, "reader;messaging:read");
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        var ok = await h.SendAsync(HttpMethod.Post, $"{Admin}/send", body, "sender;messaging:send");
        Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
    }

    [Fact]
    public async Task ARefusedSend_NeverReadsTheBody_AndAnInvalidOrWrongTypedBodyIsAClearError()
    {
        await using var h = await StartAsync(false, qd: c => c.ServerOptions.RequireAuthentication = true);
        var content = new CountingContent(new byte[5_000_000]);
        content.Headers.ContentType = new("application/json");
        var refused = await h.Client.PostAsync($"{Admin}/send", content);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

        var invalid = await h.SendAsync(HttpMethod.Post, $"{Admin}/send", "{not json", "sender;messaging:send");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("the body must be valid JSON", JsonDocument.Parse(await invalid.Content.ReadAsStringAsync()).RootElement.GetProperty("error").GetString());
        var request = new HttpRequestMessage(HttpMethod.Post, $"{Admin}/send") { Content = new StringContent("hi", Encoding.UTF8, "text/plain") };
        request.Headers.Add("X-Test-User", "sender;messaging:send");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await h.Client.SendAsync(request)).StatusCode);
    }

    // ---------------------------------------------------------------- capture and the console

    private static async Task<MessagingTestHost> CaptureHostAsync(bool sqlite) =>
        await StartAsync(sqlite, options: o => o.DevProvider = "capture");

    private static Dictionary<string, object?> Sms(object attachments) => Mail(attachments, "sms", ["+40700000000"]);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CaptureKeepsTheAttachments_NamesAndSizesInTheList_TheBytesById(bool sqlite)
    {
        await using var h = await CaptureHostAsync(sqlite);
        Assert.True(h.Messaging.SupportsAttachments("sms"));
        var csv = Encoding.UTF8.GetBytes("a,b\n1,2\n");
        Assert.Equal(HttpStatusCode.Accepted, (await h.PostAsync($"{Admin}/send", Sms(new[] { Att(), Att("b.csv", csv, "text/csv") }))).Status);
        await h.Tick();
        var (_, list) = await h.GetAsync($"{Admin}/capture", AllUser);
        Assert.Equal(1, list.GetProperty("total").GetInt32());
        var item = list.GetProperty("items")[0];
        Assert.Equal([("report.pdf", "application/pdf", Pdf.Length), ("b.csv", "text/csv", 8)], Infos(item.GetProperty("attachments")));
        Assert.DoesNotContain(Convert.ToBase64String(Pdf), list.GetRawText());
        var id = item.GetProperty("id").GetString();

        var file = await h.SendAsync(HttpMethod.Get, $"{Admin}/capture/{id}/attachments/0", null, AllUser);
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("application/pdf", file.Content.Headers.ContentType!.MediaType);
        Assert.Contains("report.pdf", file.Content.Headers.ContentDisposition!.ToString() + string.Join(",", file.Content.Headers.GetValues("Content-Disposition")));
        Assert.Equal("nosniff", file.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(Pdf, await file.Content.ReadAsByteArrayAsync());
        Assert.Equal(csv, await (await h.SendAsync(HttpMethod.Get, $"{Admin}/capture/{id}/attachments/1", null, AllUser)).Content.ReadAsByteArrayAsync());
        foreach (var path in new[] { $"{id}/attachments/2", $"{id}/attachments/x", $"{id}/attachments/-1", "nope/attachments/0" })
            Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Get, $"{Admin}/capture/{path}", null, AllUser)).StatusCode);
        // the bytes need messaging:manage, like the bodies
        Assert.Equal(HttpStatusCode.Forbidden, (await h.SendAsync(HttpMethod.Get, $"{Admin}/capture/{id}/attachments/0", null, "reader;messaging:read")).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClearingTheCaptureInbox_DropsTheContentToo(bool sqlite)
    {
        await using var h = await CaptureHostAsync(sqlite);
        await h.PostAsync($"{Admin}/send", Sms(new[] { Att() }));
        await h.Tick();
        var id = (await h.GetAsync($"{Admin}/capture", AllUser)).Body.GetProperty("items")[0].GetProperty("id").GetString()!;
        Assert.Single(await h.Store.GetAttachmentsAsync(id));
        await h.Messaging.ClearCaptureAsync(MessagingCaller.System);
        Assert.Empty(await h.Store.GetAttachmentsAsync(id));
        Assert.Equal(HttpStatusCode.NotFound, (await h.SendAsync(HttpMethod.Get, $"{Admin}/capture/{id}/attachments/0", null, AllUser)).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ACaptureItemThatAgesOut_TakesItsContentWithIt(bool sqlite)
    {
        await using var h = await CaptureHostAsync(sqlite);
        await h.PostAsync($"{Admin}/send", Sms(new[] { Att() }));
        await h.Tick();
        var id = (await h.GetAsync($"{Admin}/capture", AllUser)).Body.GetProperty("items")[0].GetProperty("id").GetString()!;
        h.Time.Advance(TimeSpan.FromDays(100));
        await h.Messaging.CleanupAsync();
        Assert.Empty(await h.Store.GetAttachmentsAsync(id));
    }

    private sealed class ListLogger : ILogger
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Add(formatter(state, exception));
    }

    [Fact]
    public async Task ConsoleLogsNamesAndSizesOnly()
    {
        var logger = new ListLogger();
        var deps = new ProviderDeps { Http = new HttpClient(), Time = TimeProvider.System, Logger = logger, Capture = _ => Task.CompletedTask };
        var provider = new ConsoleProviderType().Create("console", [], deps);
        Assert.True(provider.SupportsAttachments);
        await provider.SendAsync(new OutboundMessage { Id = "1", Channel = "email", To = ["ana@example.com"], Subject = "S", Text = "T", Attachments = [new MessageAttachment("report.pdf", "application/pdf", Pdf)] });
        var line = Assert.Single(logger.Lines);
        Assert.Contains($"report.pdf ({Pdf.Length} bytes)", line);
        Assert.DoesNotContain(Convert.ToBase64String(Pdf), line);
    }
}

// ------------------------------------------------------------------ the providers' wire shapes

public class MessagingAttachmentsProviderTests
{
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.4 hello binary-ish");
    private static readonly MessageAttachment[] Files = [new("report.pdf", "application/pdf", Pdf), new("data.csv", "text/csv", "a,b\n"u8.ToArray())];

    private static ProviderDeps Deps(RecordingHandler handler) =>
        new() { Http = new HttpClient(handler), Time = TimeProvider.System, Logger = NullLogger.Instance, Capture = _ => Task.CompletedTask };

    private static OutboundMessage With(string channel = "email", string[]? to = null, bool files = true) => new()
    {
        Id = "M1", Channel = channel, To = [.. to ?? ["ana@example.com"]], Subject = "Hello", Text = "Body", Attachments = files ? Files : null,
    };

    [Fact]
    public void ConsoleCaptureWebhookSmtpResendTelegram_Yes_Fcm_No()
    {
        var deps = Deps(new RecordingHandler((_, _) => new HttpResponseMessage()));
        Assert.True(new ConsoleProviderType().Create("c", [], deps).SupportsAttachments);
        Assert.True(new CaptureProviderType().Create("c", [], deps).SupportsAttachments);
        Assert.True(new WebhookProviderType().Create("w", new JsonObject { ["url"] = "https://hooks.example.com/x" }, deps).SupportsAttachments);
        Assert.True(new SmtpProviderType().Create("s", new JsonObject { ["host"] = "h", ["from"] = "x@y.co" }, deps).SupportsAttachments);
        Assert.True(new ResendProviderType().Create("r", new JsonObject { ["apiKey"] = "k", ["from"] = "x@y.co" }, deps).SupportsAttachments);
        Assert.True(new TelegramProviderType().Create("t", new JsonObject { ["botToken"] = "1:A" }, deps).SupportsAttachments);
        // push (FCM) sends no files: the capability keeps its default
        var account = new ServiceAccount("p", "a@p.iam.gserviceaccount.com", "key", null);
        Assert.False(((IQdMessageProvider)new FcmProvider("f", account, deps)).SupportsAttachments);
    }

    private static IQdMessageProvider Webhook(RecordingHandler handler, string secret)
    {
        var deps = Deps(handler);
        return new WebhookProvider("w", "https://hooks.example.com/x", secret, deps, deps.Http, new MessagingOptions { AllowPrivateWebhookHosts = true });
    }

    [Fact]
    public async Task Webhook_PutsThemInTheJsonAsBase64_AndTheSignatureCoversThem()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(HttpStatusCode.OK, "{}"));
        var provider = Webhook(handler, "s3");
        await provider.SendAsync(With("chat"));
        var (request, body) = Assert.Single(handler.Calls);
        var json = JsonNode.Parse(body!)!;
        Assert.Equal(2, json["attachments"]!.AsArray().Count);
        var first = json["attachments"]![0]!;
        Assert.Equal("report.pdf", first["name"]!.GetValue<string>());
        Assert.Equal("application/pdf", first["contentType"]!.GetValue<string>());
        Assert.Equal(Pdf.Length, first["size"]!.GetValue<int>());
        Assert.Equal(Convert.ToBase64String(Pdf), first["content"]!.GetValue<string>());
        var signature = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes("s3"), Encoding.UTF8.GetBytes(body!))).ToLowerInvariant();
        Assert.Equal(signature, request.Headers.GetValues("X-Qd-Signature").Single());
    }

    [Fact]
    public async Task Webhook_WithoutAttachments_HasNoAttachmentsKey()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(HttpStatusCode.OK, "{}"));
        var provider = Webhook(handler, "");
        await provider.SendAsync(With("chat", files: false));
        Assert.False(JsonNode.Parse(handler.Calls[0].Body!)!.AsObject().ContainsKey("attachments"));
    }

    [Fact]
    public async Task Resend_SendsAttachments_AsFilenameContentAndContentType()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(HttpStatusCode.OK, """{"id":"re-1"}"""));
        var provider = new ResendProviderType().Create("r", new JsonObject { ["apiKey"] = "re_key", ["from"] = "Ana <ana@example.com>" }, Deps(handler));
        await provider.SendAsync(With());
        var json = JsonNode.Parse(handler.Calls[0].Body!)!;
        Assert.Equal(2, json["attachments"]!.AsArray().Count);
        Assert.Equal("report.pdf", json["attachments"]![0]!["filename"]!.GetValue<string>());
        Assert.Equal(Convert.ToBase64String(Pdf), json["attachments"]![0]!["content"]!.GetValue<string>());
        Assert.Equal("application/pdf", json["attachments"]![0]!["content_type"]!.GetValue<string>());
        Assert.Equal("text/csv", json["attachments"]![1]!["content_type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Resend_WithoutAttachments_HasNoAttachmentsKey()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(HttpStatusCode.OK, """{"id":"re-1"}"""));
        var provider = new ResendProviderType().Create("r", new JsonObject { ["apiKey"] = "re_key", ["from"] = "Ana <ana@example.com>" }, Deps(handler));
        await provider.SendAsync(With(files: false));
        Assert.False(JsonNode.Parse(handler.Calls[0].Body!)!.AsObject().ContainsKey("attachments"));
    }

    private static IQdMessageProvider Telegram(RecordingHandler handler) =>
        new TelegramProviderType().Create("telegram", new JsonObject { ["botToken"] = "123:ABC" }, Deps(handler));

    [Fact]
    public async Task Telegram_SendsTheText_ThenOneSendDocumentPerAttachment_ToEachChat()
    {
        var handler = new RecordingHandler((_, _) => RecordingHandler.Json(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":7}}"""));
        var result = await Telegram(handler).SendAsync(With("chat", ["111", "222"]));
        Assert.Equal("111:7", result.ProviderMessageId);
        Assert.Equal(
            ["sendMessage", "sendDocument", "sendDocument", "sendMessage", "sendDocument", "sendDocument"],
            handler.Calls.Select(c => c.Request.RequestUri!.AbsolutePath.Split('/').Last()));
        var first = handler.Calls[1];
        Assert.StartsWith("multipart/form-data", first.Request.Content!.Headers.ContentType!.MediaType + "");
        Assert.Contains("name=chat_id", first.Body);
        Assert.Contains("111", first.Body);
        Assert.Contains("name=document", first.Body);
        Assert.Contains("report.pdf", first.Body);
        Assert.Contains("%PDF-1.4 hello binary-ish", first.Body);
        Assert.Contains("data.csv", handler.Calls[2].Body);
    }

    [Fact]
    public async Task Telegram_AFailedDocumentIsHandledLikeTheText_ABlockedChatIsPermanentAndInvalid_A429IsTemporary()
    {
        var blocked = new RecordingHandler((r, _) => r.RequestUri!.AbsolutePath.EndsWith("sendDocument")
            ? RecordingHandler.Json(HttpStatusCode.Forbidden, """{"ok":false,"description":"Forbidden: bot was blocked by the user"}""")
            : RecordingHandler.Json(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":1}}"""));
        var error = await Assert.ThrowsAsync<ProviderException>(() => Telegram(blocked).SendAsync(With("chat", ["111"])));
        Assert.True(error.Permanent);
        Assert.Equal(["111"], error.InvalidAddresses);

        var limited = new RecordingHandler((r, _) => r.RequestUri!.AbsolutePath.EndsWith("sendDocument")
            ? RecordingHandler.Json(HttpStatusCode.TooManyRequests, """{"ok":false,"description":"Too Many Requests","parameters":{"retry_after":5}}""")
            : RecordingHandler.Json(HttpStatusCode.OK, """{"ok":true,"result":{"message_id":1}}"""));
        var temporary = await Assert.ThrowsAsync<ProviderException>(() => Telegram(limited).SendAsync(With("chat", ["111"])));
        Assert.False(temporary.Permanent);
        Assert.Equal(5, temporary.RetryAfterSeconds);
    }

    [Fact]
    public async Task Smtp_TheAttachmentsReachTheMail_AsMimePartsWithTheirNameTypeAndExactBytes()
    {
        var binary = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        await using var server = new MessagingProviderTests.FakeSmtp();
        var provider = new SmtpProviderType().Create("smtp", new JsonObject { ["host"] = "127.0.0.1", ["port"] = server.Port, ["security"] = "none", ["from"] = "Ana <ana@example.com>" }, Deps(new RecordingHandler((_, _) => new HttpResponseMessage())));
        await provider.SendAsync(new OutboundMessage
        {
            Id = "1", Channel = "email", To = ["bob@example.com"], Subject = "Hello", Text = "plain body", Html = "<p>html body</p>",
            Attachments = [new MessageAttachment("report.pdf", "application/pdf", binary), new MessageAttachment("Raport ăîș.csv", "text/csv", "a,b\n"u8.ToArray())],
        });
        var mime = MimeKit.MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(Assert.Single(server.Messages))));
        var parts = mime.Attachments.OfType<MimeKit.MimePart>().ToList();
        Assert.Equal(["report.pdf", "Raport ăîș.csv"], parts.Select(p => p.FileName));
        Assert.Equal(["application/pdf", "text/csv"], parts.Select(p => p.ContentType.MimeType));
        using var decoded = new MemoryStream();
        parts[0].Content.DecodeTo(decoded);
        Assert.Equal(binary, decoded.ToArray());
        Assert.Equal("plain body", mime.TextBody.Trim());
    }
}
