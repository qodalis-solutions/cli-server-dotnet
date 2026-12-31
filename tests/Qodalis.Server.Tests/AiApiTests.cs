using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Qodalis.Server.Abstractions.Events;
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Testing;
using Xunit;

namespace Qodalis.Server.Tests;

/// <summary>The HTTP API of the AI assistant (spec 4.6, 6.3, 6.4, 10): permissions, ownership, paging, attachments, usage, models, audit (port of Node's <c>ai-api.test.ts</c> and Python's <c>test_ai_api.py</c>).</summary>
public sealed class AiApiTests
{
    private static readonly AiChatEvent EndStop = AiChatEvent.End("stop");
    private static readonly AiChatEvent EndCalls = AiChatEvent.End("tool-calls");

    private static AiScriptStep S(params AiChatEvent[] events) => events;

    private static AiChatEvent T(string text) => AiChatEvent.Text(text);

    private static AiChatEvent Call(string callId, string name, JsonObject? args = null) => AiChatEvent.ToolCall(callId, name, args ?? new JsonObject());

    private static readonly string Png = Convert.ToBase64String("not really a png"u8.ToArray());

    private static IReadOnlyList<AiModelInfo> Model(Action<AiCapabilities>? change = null) =>
        [new() { Id = "test-model", Capabilities = AiTestHelpers.Caps(c => { c.Images = false; c.Files = false; c.StructuredOutput = false; c.ContextWindow = 100_000; c.MaxOutput = 4000; change?.Invoke(c); }), Listed = "manual" }];

    private static JsonObject Img(string? data = null, string mediaType = "image/png") => new() { ["kind"] = "image", ["name"] = "a.png", ["mediaType"] = mediaType, ["data"] = data ?? Png };

    // ---- who may use it ----------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Without_ai_use_every_route_is_403_and_without_a_session_401()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Script = [] });
        var id = await s.ConversationAsync("ann");
        (HttpMethod, string)[] routes =
        [
            (HttpMethod.Get, "/status"), (HttpMethod.Get, "/models"), (HttpMethod.Get, "/conversations"), (HttpMethod.Post, "/conversations"), (HttpMethod.Get, $"/conversations/{id}"),
            (HttpMethod.Get, $"/conversations/{id}/messages"), (HttpMethod.Patch, $"/conversations/{id}"), (HttpMethod.Delete, $"/conversations/{id}"), (HttpMethod.Post, $"/conversations/{id}/messages"),
            (HttpMethod.Get, $"/conversations/{id}/events"), (HttpMethod.Post, $"/conversations/{id}/approvals/x"), (HttpMethod.Post, $"/conversations/{id}/stop"), (HttpMethod.Post, $"/conversations/{id}/continue"),
            (HttpMethod.Get, "/usage"), (HttpMethod.Get, "/usage/all"),
        ];
        foreach (var (method, path) in routes)
        {
            Assert.Equal((method.Method, path, 403), (method.Method, path, (await s.SendAsync(method, "cleo", path, new JsonObject())).Code));
            Assert.Equal((method.Method, path, 401), (method.Method, path, (await s.SendAsync(method, "nobody", path, new JsonObject())).Code));
        }
    }

    [Fact]
    public async Task A_server_without_sign_in_serves_everything_to_its_anonymous_administrator_whose_conversations_are_its_own()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Mode = AiServerMode.Open, Script = [S(T("hi"), EndStop)] });
        var made = await s.PostAsync("anon", "/conversations", new JsonObject());
        Assert.Equal(201, made.Code);
        var id = made.Body["id"]!.GetValue<string>();
        Assert.Equal(202, (await s.PostAsync("anon", $"/conversations/{id}/messages", new JsonObject { ["text"] = "hello" })).Code);
        await s.SettledAsync(id);
        var stored = (await s.Store.Conversations.GetAsync(id))!;
        Assert.Equal(("anonymous", "Anonymous administrator"), (stored.UserId, stored.UserName));
        var status = (await s.GetAsync("anon", "/status")).Body;
        Assert.True(status["configured"]!.GetValue<bool>());
        Assert.True(status["canAdmin"]!.GetValue<bool>());
    }

    private static JsonObject ConfigSet() => new() { ["provider"] = "custom", ["section"] = "general", ["changes"] = new JsonObject { ["a"] = "b" } };

    [Fact]
    public async Task On_a_server_without_sign_in_and_without_allowAnonymousAdmin_the_assistant_does_not_get_around_the_refusal_of_config_write()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions
        {
            Mode = AiServerMode.Open, AllowAnonymousAdmin = false, Script = [S(Call("c1", "config_set", ConfigSet()), EndCalls), S(T("done"), EndStop)],
        });
        var id = await s.ConversationAsync("anon", "x");
        await s.SayAsync("anon", id, "change it");
        // the tool is not even on the list of a caller who may not use it: nothing asks, nothing runs
        Assert.Empty((await s.GetAsync("anon", $"/conversations/{id}")).Body["approvals"]!.AsArray());
        var result = (await s.Store.Messages.AllAsync(id)).First(m => m.Role == "tool").Result!;
        Assert.True(result.IsError);
        Assert.Matches("(?i)unknown tool|allowAnonymousAdmin|sign-in|anonymous", result.Text);
        Assert.Equal("idle", (await s.Store.Conversations.GetAsync(id))!.Status);
    }

    [Fact]
    public async Task A_server_with_the_users_plugin_that_protects_nothing_treats_every_request_as_the_anonymous_administrator_and_no_turn_has_a_person_behind_it()
    {
        var clock = DateTimeOffset.Parse("2026-12-30T10:00:00Z");
        await using var s = await AiApiHost.StartAsync(new AiHostOptions
        {
            Mode = AiServerMode.Unprotected, AllowAnonymousAdmin = false, Now = () => clock, Settings = new JsonObject { ["tools"] = new JsonArray("t_*", "config_*", "server_info") },
            Script = [S(Call("c1", AiApiHost.Audited, new JsonObject { ["v"] = "a" }), Call("c2", "config_set", ConfigSet()), EndCalls), S(T("done"), EndStop)],
        });
        var id = await s.ConversationAsync("ann", "Guard");
        // the signed-in person is not known to an open route: the conversation is the anonymous administrator's
        var stored = (await s.Store.Conversations.GetAsync(id))!;
        Assert.Equal("anonymous", stored.Auth["context"]!["userId"]!.GetValue<string>());
        Assert.Null(stored.Auth["context"]!["sessionId"]);
        await s.SayAsync("ann", id, "go");
        // 30 minutes later (the stored identity of a request-less caller used to expire after 15) the person decides
        clock = clock.AddMinutes(30);
        var pending = (await s.GetAsync("ann", $"/conversations/{id}")).Body["approvals"]!.AsArray();
        // config_set is not on the list of a caller who may not use it (the anonymous administrator without the opt-in): only the audited tool asks
        Assert.Single(pending);
        foreach (var approval in pending) Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/approvals/{approval!["id"]!.GetValue<string>()}", new JsonObject { ["decision"] = "approve" })).Code);
        await s.SettledAsync(id);
        Assert.Equal("idle", (await s.Store.Conversations.GetAsync(id))!.Status);
        Assert.DoesNotContain((await s.Store.Messages.AllAsync(id)), m => AiJson.Serialize(m).Contains("identity_ended"));
        // the tool ran with no caller, but with its origin
        var audited = s.Calls.Single(c => c.Tool == AiApiHost.Audited);
        Assert.False(audited.HasCaller);
        Assert.Equal(("ai", id), (audited.Origin!.Kind, audited.Origin.Id));
        var entry = (await s.Audit.GetEntriesAsync()).Single(e => e.Event == AiApiHost.Audited);
        Assert.Equal(("ai", id), (entry.Metadata!.Via, entry.Metadata.ViaId));
        // and a call that needs the anonymous administrator's opt-in is refused
        var refused = (await s.Store.Messages.AllAsync(id)).Where(m => m.Role == "tool").Select(m => m.Result!).Single(r => r.CallId == "c2");
        Assert.True(refused.IsError);
        Assert.Matches("(?i)unknown tool|allowAnonymousAdmin|sign-in|anonymous", refused.Text);
    }

    // ---- status and models -------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Status_shows_no_provider_type_model_id_url_or_key_without_ai_admin_and_with_it_the_provider_type_model_and_small_model()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Settings = new JsonObject { ["smallModel"] = "tiny-model" } });
        var plain = await s.GetAsync("ann", "/status");
        Assert.Equal(200, plain.Code);
        var body = plain.Body;
        Assert.True(body["configured"]!.GetValue<bool>());
        Assert.False(body["shell"]!.GetValue<bool>());
        Assert.False(body["canAdmin"]!.GetValue<bool>());
        Assert.Equal((0, 2_000_000), (body["budget"]!["usedToday"]!.GetValue<int>(), body["budget"]!["dailyLimit"]!.GetValue<int>()));
        Assert.True(body["assistant"]!["capabilities"]!["tools"]!.GetValue<bool>());
        foreach (var secret in new[] { "test-model", "tiny-model", "\"test\"", "ai-test", "providerType", "main" }) Assert.DoesNotContain(secret, plain.Text);
        var admin = (await s.GetAsync("bob", "/status")).Body;
        Assert.True(admin["canAdmin"]!.GetValue<bool>());
        Assert.Equal(("test", "test-model", "tiny-model"), (admin["providerType"]!.GetValue<string>(), admin["model"]!.GetValue<string>(), admin["smallModel"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Status_of_an_assistant_that_is_not_configured_is_configured_false_and_nothing_else_about_the_model()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { NoProvider = true });
        var res = await s.GetAsync("ann", "/status");
        Assert.Equal(200, res.Code);
        Assert.False(res.Body["configured"]!.GetValue<bool>());
        Assert.Null(res.Body["assistant"]);
        Assert.DoesNotContain("test-model", res.Text);
    }

    [Fact]
    public async Task Models_needs_ai_admin_and_lists_each_model_with_its_capabilities_and_where_it_was_listed_paged()
    {
        var manual = new JsonArray(new JsonObject { ["id"] = "manual-one", ["capabilities"] = AiApiHost.Caps() });
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Settings = new JsonObject { ["models"] = manual } });
        Assert.Equal(403, (await s.GetAsync("ann", "/models")).Code);
        var res = await s.GetAsync("bob", "/models");
        Assert.Equal(200, res.Code);
        Assert.Equal(2, res.Body["total"]!.GetValue<int>());
        Assert.Equal(["manual-one", "test-model"], res.Body["items"]!.AsArray().Select(m => m!["id"]!.GetValue<string>()).Order());
        var one = res.Body["items"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == "manual-one")!;
        Assert.Equal("manual", one["listed"]!.GetValue<string>());
        Assert.True(one["capabilities"]!["tools"]!.GetValue<bool>());
        Assert.Single((await s.GetAsync("bob", "/models?size=1")).Body["items"]!.AsArray());
        Assert.Equal(400, (await s.GetAsync("bob", "/models?size=101")).Code);
    }

    // ---- conversations -----------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Another_persons_conversation_is_404_on_every_route_and_ai_audit_reads_it_but_cannot_write()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(T("hello"), EndStop)] });
        var id = await s.ConversationAsync("ann", "Mine");
        await s.SayAsync("ann", id, "hi");
        foreach (var read in new[] { "", "/messages", "/events?after=0" }) Assert.Equal(404, (await s.GetAsync("dan", $"/conversations/{id}{read}")).Code);
        (HttpMethod, string, JsonObject?)[] writes =
        [
            (HttpMethod.Patch, "", new JsonObject { ["title"] = "x" }), (HttpMethod.Delete, "", null), (HttpMethod.Post, "/messages", new JsonObject { ["text"] = "hi" }),
            (HttpMethod.Post, "/approvals/a1", new JsonObject { ["decision"] = "approve" }), (HttpMethod.Post, "/stop", null), (HttpMethod.Post, "/continue", null),
        ];
        foreach (var (method, path, body) in writes) Assert.Equal((method.Method, path, 404), (method.Method, path, (await s.SendAsync(method, "dan", $"/conversations/{id}{path}", body ?? new JsonObject())).Code));
        Assert.Equal(404, (await s.GetAsync("ann", "/conversations/nope")).Code);
        // with ai:audit the reads work, the writes do not
        Assert.Equal("Mine", (await s.GetAsync("bob", $"/conversations/{id}")).Body["title"]!.GetValue<string>());
        Assert.Equal(2, (await s.GetAsync("bob", $"/conversations/{id}/messages")).Body["total"]!.GetValue<int>());
        foreach (var (method, path, body) in writes) Assert.Equal((method.Method, path, 404), (method.Method, path, (await s.SendAsync(method, "bob", $"/conversations/{id}{path}", body ?? new JsonObject())).Code));
        Assert.Equal("Mine", (await s.Store.Conversations.GetAsync(id))!.Title);
    }

    [Fact]
    public async Task Lists_the_callers_conversations_newest_first_with_q_on_the_title_and_user_needs_ai_audit()
    {
        await using var s = await AiApiHost.StartAsync();
        foreach (var title in new[] { "alpha", "beta", "alphabet" })
        {
            await s.ConversationAsync("ann", title);
            // different milliseconds: the order is by time
            await Task.Delay(5);
        }
        await s.ConversationAsync("dan", "dan-one");
        var all = (await s.GetAsync("ann", "/conversations")).Body;
        Assert.Equal(3, all["total"]!.GetValue<int>());
        Assert.Equal(["alphabet", "beta", "alpha"], all["items"]!.AsArray().Select(c => c!["title"]!.GetValue<string>()));
        Assert.Equal(2, (await s.GetAsync("ann", "/conversations?q=ALPHA")).Body["total"]!.GetValue<int>());
        Assert.Equal(200, (await s.GetAsync("ann", $"/conversations?user={s.IdOf("ann")}")).Code);
        Assert.Equal(403, (await s.GetAsync("ann", $"/conversations?user={s.IdOf("dan")}")).Code);
        var audited = await s.GetAsync("bob", $"/conversations?user={s.IdOf("dan")}");
        Assert.Equal(["dan-one"], audited.Body["items"]!.AsArray().Select(c => c!["title"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Lists_reject_size_0_and_101_with_400_and_answer_items_and_total()
    {
        await using var s = await AiApiHost.StartAsync();
        var id = await s.ConversationAsync("ann");
        foreach (var path in new[] { "/conversations", $"/conversations/{id}/messages", "/usage", "/usage/all" })
        {
            var who = path == "/usage/all" ? "bob" : "ann";
            foreach (var size in new[] { 0, 101 })
            {
                var res = await s.GetAsync(who, $"{path}?size={size}");
                Assert.Equal((path, size, 400), (path, size, res.Code));
                Assert.Equal("invalid_field", res.Error);
            }
            var ok = await s.GetAsync(who, $"{path}?page=1&size=5");
            Assert.Equal(200, ok.Code);
            Assert.NotNull(ok.Body["items"]);
            Assert.NotNull(ok.Body["total"]);
        }
    }

    [Fact]
    public async Task Patch_sets_the_title_and_an_empty_one_is_400()
    {
        await using var s = await AiApiHost.StartAsync();
        var id = await s.ConversationAsync("ann", "Old");
        var res = await s.PatchAsync("ann", $"/conversations/{id}", new JsonObject { ["title"] = "  New title " });
        Assert.Equal(200, res.Code);
        Assert.Equal("New title", res.Body["title"]!.GetValue<string>());
        Assert.Equal(400, (await s.PatchAsync("ann", $"/conversations/{id}", new JsonObject { ["title"] = "   " })).Code);
        Assert.Equal(400, (await s.PatchAsync("ann", $"/conversations/{id}", new JsonObject())).Code);
    }

    [Fact]
    public async Task Delete_while_a_turn_runs_is_409_turn_running_and_afterwards_204_and_audited()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(Call("c1", "t_slow"), EndCalls), S(T("done"), EndStop)] });
        var id = await s.ConversationAsync("ann");
        Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/messages", new JsonObject { ["text"] = "go" })).Code);
        await s.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var busy = await s.DeleteAsync("ann", $"/conversations/{id}");
        Assert.Equal((409, "turn_running"), (busy.Code, busy.Error));
        Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/stop")).Code);
        await s.SettledAsync(id);
        Assert.Equal(204, (await s.DeleteAsync("ann", $"/conversations/{id}")).Code);
        Assert.Equal(404, (await s.GetAsync("ann", $"/conversations/{id}")).Code);
        await EventuallyAsync(async () => (await s.Audit.GetEntriesAsync()).Any(e => e.Event == "ai.conversation.deleted"));
        var entry = (await s.Audit.GetEntriesAsync()).Single(e => e.Event == "ai.conversation.deleted");
        var json = System.Text.Json.JsonSerializer.Serialize(entry);
        Assert.Contains(id, json);
        Assert.DoesNotContain("\"auth\"", json);
    }

    private static async Task EventuallyAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (await condition()) return;
            await Task.Delay(25);
        }
        Assert.True(await condition());
    }

    [Fact]
    public async Task A_pending_approval_of_a_conversation_carries_canGrant_and_the_same_keys_as_the_streams_approval_event()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions
        {
            Settings = new JsonObject { ["shell"] = true, ["tools"] = new JsonArray("t_*", "shell_*") },
            Script = [S(Call("c1", "t_change", new JsonObject { ["v"] = "1" }), Call("c2", "t_delete", new JsonObject { ["id"] = "x" }), EndCalls)],
        });
        var id = await s.ConversationAsync("ann");
        await s.SayAsync("ann", id, "do things");
        var approvals = (await s.GetAsync("ann", $"/conversations/{id}")).Body["approvals"]!.AsArray();
        JsonNode ByTool(string tool) => approvals.Single(a => a!["tool"]!.GetValue<string>() == tool)!;
        Assert.True(ByTool("t_change")["canGrant"]!.GetValue<bool>());
        Assert.False(ByTool("t_delete")["canGrant"]!.GetValue<bool>());
        var events = (await s.Store.Events.AfterAsync(id, 0, 100)).Where(e => e.Type == "approval").ToList();
        Assert.Equal(2, events.Count);
        foreach (var e in events)
        {
            var view = approvals.Single(a => a!["id"]!.GetValue<string>() == e.Data!["id"]!.GetValue<string>())!.AsObject();
            Assert.Equal(e.Data!.AsObject().Select(p => p.Key).Order(), view.Select(p => p.Key).Order());
            Assert.Equal(e.Data["canGrant"]!.GetValue<bool>(), view["canGrant"]!.GetValue<bool>());
        }
        // one shape from one function: id, callId, tool, args, class, preview, canGrant, status
        Assert.Equal(["args", "callId", "canGrant", "class", "id", "preview", "status", "tool"], ByTool("t_change").AsObject().Select(p => p.Key).Order());
    }

    [Fact]
    public async Task A_conversation_answers_with_its_pending_approvals_and_never_the_stored_identity_or_the_owner_internals()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(Call("c1", "t_change", new JsonObject { ["v"] = "1" }), EndCalls)] });
        var id = await s.ConversationAsync("ann");
        await s.SayAsync("ann", id, "change it");
        var res = await s.GetAsync("ann", $"/conversations/{id}");
        Assert.Equal(("waiting_approval", "t_change", "pending"), (res.Body["status"]!.GetValue<string>(), res.Body["approvals"]![0]!["tool"]!.GetValue<string>(), res.Body["approvals"]![0]!["status"]!.GetValue<string>()));
        Assert.NotEmpty((await s.Store.Conversations.GetAsync(id))!.Auth);
        var created = await s.PostAsync("ann", "/conversations");
        var bodies = new[]
        {
            res.Text, created.Text, (await s.GetAsync("ann", "/conversations")).Text, (await s.PatchAsync("ann", $"/conversations/{id}", new JsonObject { ["title"] = "t" })).Text,
            (await s.GetAsync("ann", $"/conversations/{id}/messages")).Text,
        };
        foreach (var body in bodies)
        {
            Assert.DoesNotContain("\"auth\"", body);
            Assert.DoesNotContain("providerType", body);
            Assert.DoesNotContain("test-model", body);
        }
        var admin = await s.GetAsync("bob", $"/conversations/{id}");
        Assert.Equal(("test", "test-model"), (admin.Body["providerType"]!.GetValue<string>(), admin.Body["model"]!.GetValue<string>()));
        foreach (var leak in new[] { "\"auth\"", "\"permissions\"", "ownerId", "leaseUntil", "providerData" }) Assert.DoesNotContain(leak, admin.Text);
    }

    // ---- messages ----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Refuses_five_attachments_an_oversize_one_an_unknown_kind_and_a_context_over_2_KiB()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Settings = new JsonObject { ["models"] = AiApiHost.ManualModels(AiApiHost.Caps(c => { c["images"] = true; c["files"] = true; })) } });
        var id = await s.ConversationAsync("ann");
        string Path() => $"/conversations/{id}/messages";
        Assert.Equal(400, (await s.PostAsync("ann", Path(), new JsonObject { ["text"] = "x", ["attachments"] = new JsonArray(Img(), Img(), Img(), Img(), Img()) })).Code);
        var big = await s.PostAsync("ann", Path(), new JsonObject { ["text"] = "x", ["attachments"] = new JsonArray(Img(Convert.ToBase64String(new byte[5 * 1024 * 1024 + 1]))) });
        Assert.Equal((400, "attachment_refused"), (big.Code, big.Error));
        var exe = await s.PostAsync("ann", Path(), new JsonObject { ["text"] = "x", ["attachments"] = new JsonArray(new JsonObject { ["kind"] = "file", ["name"] = "a.exe", ["mediaType"] = "application/x-msdownload", ["data"] = Png }) });
        Assert.Equal("attachment_refused", exe.Error);
        var svg = await s.PostAsync("ann", Path(), new JsonObject { ["text"] = "x", ["attachments"] = new JsonArray(Img(mediaType: "image/svg+xml")) });
        Assert.Equal("attachment_refused", svg.Error);
        var ctx = await s.PostAsync("ann", Path(), new JsonObject { ["text"] = "x", ["context"] = new JsonObject { ["route"] = "/" + new string('a', 2100) } });
        Assert.Equal(400, ctx.Code);
        Assert.Empty(await s.Store.Messages.AllAsync(id));
    }

    [Fact]
    public async Task The_exact_limit_passes_four_attachments_of_5_MiB()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions
        {
            Script = [S(T("seen"), EndStop)], Settings = new JsonObject { ["models"] = AiApiHost.ManualModels(AiApiHost.Caps(c => c["images"] = true)) },
        });
        var id = await s.ConversationAsync("ann");
        var img = Img(Convert.ToBase64String(new byte[5 * 1024 * 1024]));
        var res = await s.SayAsync("ann", id, "look", new JsonObject { ["attachments"] = new JsonArray(img.DeepClone(), img.DeepClone(), img.DeepClone(), img.DeepClone()) });
        Assert.Equal(202, res.Code);
    }

    [Fact]
    public async Task An_image_for_a_model_without_images_is_400_capability_missing_naming_images_and_a_pdf_for_one_without_files_likewise()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Settings = new JsonObject { ["models"] = AiApiHost.ManualModels(AiApiHost.Caps()) } });
        var id = await s.ConversationAsync("ann");
        var res = await s.PostAsync("ann", $"/conversations/{id}/messages", new JsonObject { ["text"] = "x", ["attachments"] = new JsonArray(Img()) });
        Assert.Equal((400, "capability_missing", "images"), (res.Code, res.Error, res.Body["capability"]!.GetValue<string>()));
        var pdf = await s.PostAsync("ann", $"/conversations/{id}/messages", new JsonObject { ["text"] = "x", ["attachments"] = new JsonArray(new JsonObject { ["kind"] = "file", ["name"] = "a.pdf", ["mediaType"] = "application/pdf", ["data"] = Png }) });
        Assert.Equal(("capability_missing", "files"), (pdf.Error, pdf.Body["capability"]!.GetValue<string>()));
    }

    [Fact]
    public async Task A_text_file_for_a_model_without_files_reaches_the_provider_as_a_text_part_and_with_files_it_stays_a_file_part()
    {
        var data = Convert.ToBase64String("line one\nline two"u8.ToArray());
        JsonObject File() => new() { ["kind"] = "file", ["name"] = "notes.txt", ["mediaType"] = "text/plain", ["data"] = data };
        await using (var without = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(T("ok"), EndStop)], Settings = new JsonObject { ["models"] = AiApiHost.ManualModels(AiApiHost.Caps()) } }))
        {
            var id = await without.ConversationAsync("ann");
            Assert.Equal(202, (await without.SayAsync("ann", id, "read this", new JsonObject { ["attachments"] = new JsonArray(File()) })).Code);
            var parts = without.Provider.Requests[0].Messages[0].Parts!;
            Assert.Equal(["text", "text"], parts.Select(p => p["kind"]!.GetValue<string>()));
            Assert.Contains("line one\nline two", parts[1]["text"]!.GetValue<string>());
            Assert.Contains("notes.txt", parts[1]["text"]!.GetValue<string>());
        }
        await using var with = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(T("ok"), EndStop)], Settings = new JsonObject { ["models"] = AiApiHost.ManualModels(AiApiHost.Caps(c => c["files"] = true)) } });
        var id2 = await with.ConversationAsync("ann");
        await with.SayAsync("ann", id2, "read this", new JsonObject { ["attachments"] = new JsonArray(File()) });
        Assert.Equal(["text", "file"], with.Provider.Requests[0].Messages[0].Parts!.Select(p => p["kind"]!.GetValue<string>()));
    }

    [Fact]
    public async Task The_message_answers_202_with_turnId_and_seq_and_the_page_context_reaches_the_instructions_of_that_turn()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(T("ok"), EndStop)] });
        var id = await s.ConversationAsync("ann");
        var context = new JsonObject { ["route"] = "/flows/f1", ["page"] = new JsonObject { ["plugin"] = "flows", ["kind"] = "flow", ["id"] = "f1", ["title"] = "Nightly" } };
        var res = await s.SayAsync("ann", id, "hi", new JsonObject { ["context"] = context });
        Assert.Equal(202, res.Code);
        Assert.NotNull(res.Body["turnId"]);
        Assert.True(res.Body["seq"]!.GetValue<int>() > 0);
        Assert.Contains("Nightly", s.Provider.Requests[0].System);
    }

    // ---- approvals ---------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Approve_runs_the_call_the_audit_has_the_approval_entries_and_the_tools_own_entry_says_via_ai_with_the_conversation_id()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions
        {
            Script = [S(Call("c1", AiApiHost.Audited, new JsonObject { ["v"] = "a" }), Call("c2", "t_change", new JsonObject { ["v"] = "b" }), EndCalls), S(T("done"), EndStop)],
        });
        var id = await s.ConversationAsync("ann");
        await s.SayAsync("ann", id, "do both");
        var approvals = (await s.GetAsync("ann", $"/conversations/{id}")).Body["approvals"]!.AsArray();
        Assert.Equal([AiApiHost.Audited, "t_change"], approvals.Select(a => a!["tool"]!.GetValue<string>()).Order());
        var a1 = approvals.Single(a => a!["tool"]!.GetValue<string>() == AiApiHost.Audited)!["id"]!.GetValue<string>();
        var a2 = approvals.Single(a => a!["tool"]!.GetValue<string>() == "t_change")!["id"]!.GetValue<string>();
        Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/approvals/{a2}", new JsonObject { ["decision"] = "deny", ["reason"] = "no" })).Code);
        Assert.Equal(202, (await s.PostAsync("ann", $"/conversations/{id}/approvals/{a1}", new JsonObject { ["decision"] = "approve" })).Code);
        await s.SettledAsync(id);
        await EventuallyAsync(async () => (await s.Audit.GetEntriesAsync()).Count(e => e.Event.StartsWith("ai.approval.")) == 2);
        var entries = await s.Audit.GetEntriesAsync();
        Assert.Contains(entries, e => e.Event == "ai.approval.approved");
        Assert.Contains(entries, e => e.Event == "ai.approval.denied");
        var own = entries.Single(e => e.Event == AiApiHost.Audited);
        Assert.Equal(("ai", id), (own.Metadata!.Via, own.Metadata.ViaId));
        var approved = System.Text.Json.JsonSerializer.Serialize(entries.Single(e => e.Event == "ai.approval.approved"));
        Assert.Contains(AiApiHost.Audited, approved);
        Assert.DoesNotContain(AiApiHost.SecretValue, approved);
    }

    [Fact]
    public async Task A_bad_body_is_400_and_a_decision_on_a_missing_approval_404()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(Call("c1", "t_change", new JsonObject { ["v"] = "1" }), EndCalls)] });
        var id = await s.ConversationAsync("ann");
        await s.SayAsync("ann", id, "x");
        var approval = (await s.GetAsync("ann", $"/conversations/{id}")).Body["approvals"]![0]!["id"]!.GetValue<string>();
        Assert.Equal(400, (await s.PostAsync("ann", $"/conversations/{id}/approvals/{approval}", new JsonObject { ["decision"] = "maybe" })).Code);
        Assert.Equal(400, (await s.PostAsync("ann", $"/conversations/{id}/approvals/{approval}", new JsonObject { ["decision"] = "approve", ["scope"] = "forever" })).Code);
        Assert.Equal(404, (await s.PostAsync("ann", $"/conversations/{id}/approvals/missing", new JsonObject { ["decision"] = "approve" })).Code);
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_400_invalid_json_and_one_over_the_limit_413_too_large()
    {
        await using var s = await AiApiHost.StartAsync();
        var id = await s.ConversationAsync("ann");
        var broken = await s.SendAsync(HttpMethod.Patch, "ann", $"/conversations/{id}", "{not json");
        Assert.Equal((400, "invalid_json"), (broken.Code, broken.Error));
        var huge = await s.PatchAsync("ann", $"/conversations/{id}", new JsonObject { ["title"] = new string('a', 120_000) });
        Assert.Equal((413, "too_large"), (huge.Code, huge.Error));
    }

    // ---- usage -------------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Usage_returns_the_callers_rows_by_day_and_model_and_usage_all_needs_ai_audit_and_hides_every_model_id_without_ai_admin()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions
        {
            Script = [S(T("a"), AiChatEvent.Usage(100, 20), EndStop), S(T("b"), AiChatEvent.Usage(7, 3), EndStop), S(T("c"), AiChatEvent.Usage(1, 1), EndStop)],
        });
        // titled already, so that no model call is made for a title
        await s.SayAsync("ann", await s.ConversationAsync("ann", "Ann"), "one");
        await s.SayAsync("dan", await s.ConversationAsync("dan", "Dan"), "two");
        await s.SayAsync("bob", await s.ConversationAsync("bob", "Bob"), "three");
        var mine = await s.GetAsync("ann", "/usage");
        Assert.Equal(1, mine.Body["total"]!.GetValue<int>());
        var row = mine.Body["items"]![0]!;
        Assert.Equal((100, 20, 120), (row["input"]!.GetValue<int>(), row["output"]!.GetValue<int>(), row["billable"]!.GetValue<int>()));
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}$", row["day"]!.GetValue<string>());
        Assert.Equal(403, (await s.GetAsync("ann", "/usage/all")).Code);
        var all = (await s.GetAsync("bob", "/usage/all")).Body;
        Assert.Equal(3, all["total"]!.GetValue<int>());
        Assert.Equal([120, 10, 2], all["items"]!.AsArray().Select(r => r!["billable"]!.GetValue<int>()));
        var byModel = all["byModel"]!.AsArray().Single()!;
        Assert.Equal(("test-model", 108, 24, 132), (byModel["model"]!.GetValue<string>(), byModel["input"]!.GetValue<int>(), byModel["output"]!.GetValue<int>(), byModel["billable"]!.GetValue<int>()));
        Assert.Equal(132, all["byDay"]!.AsArray().Single()!["billable"]!.GetValue<int>());
        // without ai:admin no model id anywhere: the rows are merged per day
        foreach (var body in new[] { mine.Text, (await s.GetAsync("eve", "/usage/all")).Text, (await s.GetAsync("eve", "/usage")).Text, (await s.GetAsync("ann", "/usage")).Text })
        {
            Assert.DoesNotContain("test-model", body);
            Assert.DoesNotContain("\"model\"", body);
        }
        var auditor = (await s.GetAsync("eve", "/usage/all")).Body;
        Assert.Equal(132, auditor["byDay"]![0]!["billable"]!.GetValue<int>());
        Assert.Null(auditor["byModel"]);
        // with ai:admin: by day and model
        var admin = (await s.GetAsync("bob", "/usage")).Body["items"]![0]!;
        Assert.Equal(("test-model", 2), (admin["model"]!.GetValue<string>(), admin["billable"]!.GetValue<int>()));
        Assert.Equal(0, (await s.GetAsync("ann", "/usage?from=2001-01-01&to=2001-01-02")).Body["total"]!.GetValue<int>());
        Assert.Equal(400, (await s.GetAsync("ann", "/usage?from=yesterday")).Code);
    }

    [Fact]
    public async Task Usage_all_names_each_person_and_every_sum_has_a_cost_that_is_null_when_no_row_has_one()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions
        {
            Script = [S(T("a"), AiChatEvent.Usage(100, 20), EndStop), S(T("b"), AiChatEvent.Usage(7, 3), EndStop)],
        });
        await s.SayAsync("ann", await s.ConversationAsync("ann", "Ann"), "one");
        await s.SayAsync("dan", await s.ConversationAsync("dan", "Dan"), "two");
        var before = (await s.GetAsync("bob", "/usage/all")).Body;
        Assert.All(before["items"]!.AsArray(), r => Assert.NotNull(r!["userName"]));
        Assert.All(before["items"]!.AsArray(), r => Assert.True(r!.AsObject().ContainsKey("cost") && r["cost"] is null));
        Assert.Null(before["byDay"]![0]!["cost"]);
        Assert.Null(before["byModel"]![0]!["cost"]);
        Assert.Null((await s.GetAsync("ann", "/usage")).Body["items"]![0]!["cost"]);
        var at = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        AiUsageRow Row(double cost) => new() { UserId = "ghost", Purpose = "assistant", ProviderType = "test", Model = "test-model", Input = 1, Output = 1, At = at, Cost = cost };
        await s.Store.Usage.AddAsync(Row(0.25));
        await s.Store.Usage.AddAsync(Row(0.5));
        var after = (await s.GetAsync("bob", "/usage/all")).Body;
        var items = after["items"]!.AsArray();
        var ghost = items.Single(r => r!["userId"]!.GetValue<string>() == "ghost")!;
        Assert.Equal(0.75, ghost["cost"]!.GetValue<double>(), 6);
        Assert.False(ghost.AsObject().ContainsKey("userName"));
        Assert.Null(items.First(r => r!["userId"]!.GetValue<string>() != "ghost")!["cost"]);
        Assert.Equal(0.75, after["byDay"]![0]!["cost"]!.GetValue<double>(), 6);
        Assert.Equal(0.75, after["byModel"]![0]!["cost"]!.GetValue<double>(), 6);
    }

    // ---- accounts ----------------------------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Deleting_an_account_deletes_its_conversations_and_its_usage_rows_stay()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(T("a"), AiChatEvent.Usage(5, 5), EndStop)] });
        var id = await s.ConversationAsync("dan", "Dan");
        await s.SayAsync("dan", id, "hi");
        var danId = s.IdOf("dan");
        Assert.Equal(1, (await s.Store.Conversations.ListAsync(danId, new Qodalis.Server.Abstractions.Helpers.QdPageRequest(0, 10))).Total);
        var res = await s.DeleteAsync("root", $"/api/v1/qd/users/{danId}");
        Assert.Contains(res.Code, new[] { 200, 204 });
        await EventuallyAsync(async () => await s.Store.Conversations.GetAsync(id) is null);
        Assert.Equal(10, await s.Store.Usage.SumBillableAsync(danId, "2000-01-01", "2100-01-01"));
    }

    // ---- what the model and the events never carry --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task No_response_contains_the_provider_connection_details_or_a_secret_for_a_person_without_ai_admin()
    {
        Qodalis.Server.Abstractions.Secrets.QdSecretRedaction.Register(AiApiHost.SecretValue);
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(Call("c1", "t_secret"), EndCalls), S(T("ok"), EndStop)] });
        var id = await s.ConversationAsync("ann");
        await s.SayAsync("ann", id, "x");
        var bodies = new[] { (await s.GetAsync("ann", "/status")).Text, (await s.GetAsync("ann", $"/conversations/{id}")).Text, (await s.GetAsync("ann", $"/conversations/{id}/messages")).Text };
        foreach (var body in bodies)
        {
            Assert.DoesNotContain(AiApiHost.SecretValue, body);
            Assert.DoesNotContain("test-model", body);
        }
        // nor the event stream
        foreach (var e in await s.Store.Events.AfterAsync(id, 0, 100)) Assert.DoesNotContain(AiApiHost.SecretValue, AiJson.Text(e.Data));
    }

    // ---- the event of the Console's socket ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task The_conversation_updated_event_is_declared_for_one_user_never_triggers_automation_and_is_published_to_the_owner_alone()
    {
        await using var s = await AiApiHost.StartAsync();
        var catalog = s.Host.Services.GetRequiredService<IQdEventCatalog>();
        var declared = catalog.Find(AiEvents.ConversationUpdated)!;
        Assert.Equal(QdEventAudienceSpec.UserOnly, declared.Audience);
        var need = QdEventPolicy.TriggerRequirement(declared);
        Assert.False(need.Ok);
        Assert.Contains("single user", need.Reason);
        var seen = new List<QdEvent>();
        using var _ = s.Host.Services.GetRequiredService<IQdEventBus>().Subscribe(AiEvents.ConversationUpdated, (e, _) =>
        {
            lock (seen) seen.Add(e);
            return Task.CompletedTask;
        });
        var id = await s.ConversationAsync("ann");
        await EventuallyAsync(() => Task.FromResult(seen.Count > 0));
        QdEvent created;
        lock (seen) created = seen[0];
        Assert.Equal(id, (string)created.Data["conversationId"]!);
        Assert.Equal([s.IdOf("ann")], created.Audience.AllUserIds());
        Assert.Equal("ai", created.Source);
    }

    // ---- the service for other plugins over the API's server ---------------------------------------------------------------------------------------

    [Fact]
    public async Task The_plugin_service_ai_is_shared_by_name_and_completes_for_a_person()
    {
        await using var s = await AiApiHost.StartAsync(new AiHostOptions { Script = [S(T("Hel"), T("lo"), AiChatEvent.Usage(3, 2), EndStop)] });
        var done = await s.Service.CompleteAsync(new AiCompleteRequest { Purpose = "tasks.summary", Prompt = "Say hello" }, new Qodalis.Server.Security.QdPrincipal(s.IdOf("ann"), "ann", ["ai:use"], null, null));
        Assert.Equal("Hello", done.Text);
        Assert.Equal(5, (await s.GetAsync("ann", "/usage")).Body["items"]![0]!["billable"]!.GetValue<int>());
    }
}
