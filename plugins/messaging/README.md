# Qodalis.Cli.Plugin.Messaging

Email, SMS, push and chat for the Qodalis CLI Server: `ICliMessaging.SendAsync` queues a message, a background worker delivers it through providers with retries (30 s, 2 m, 10 m, 30 m, 2 h) and failover to the next provider, and the delivery log tracks it until it is sent, delivered, bounced, complained or failed.

```csharp
cli.AddMessaging(m => { m.PerRecipientPerHour = 50; m.AddTemplate(new("order.paid", "email", "Total {{ total | number:2 }}", "en", "Order {{ name }}")); })
   .AddMessagingResend();   // or AddMessagingSmtp(), AddMessagingFcm(), AddMessagingTelegram()

await messaging.SendAsync(new SendInput { Channel = "email", To = ["ana@example.com"], Template = "order.paid", Data = new() { ["total"] = 12.5, ["name"] = "Ana" } });
```

- Templates (`{{ }}`, `{{{ }}}`, `#if`/`#else`, `#each`, filters `number:N`, `date:'fmt'`, `upper`, `lower`): defaults in code, admin overrides with language fallback.
- Idempotency keys (24 h), `sendAt`, per-recipient rate limit, suppression list, signed unsubscribe links, provider webhooks.
- A provider created, changed or deleted is announced with the internal event `messaging:providers-changed` (a system subscription, "Reloads the stored providers"), so every copy that shares the database reads the providers again at once; the one-minute reload stays as the safety net.
- Admin API `/api/v1/qcli/messaging`, anonymous `/api/qcli/messaging/webhooks/{provider}` and `/unsubscribe`; Console page, `messaging` terminal commands, MCP tools.
- Permissions: `messaging:send`, `messaging:read` (masked addresses), `messaging:manage` (bodies, templates, retry), `messaging:admin` (providers, suppressions).
- In memory by default; `Qodalis.Cli.Plugin.Messaging.EfCore` keeps it in a database.

## Attachments

`SendInput.Attachments` sends files with a message: a list of `AttachmentInput { Name, ContentType?, ContentBase64 | Content }` (the API takes `attachments: [{ name, contentType, content }]` with base64 `content`; from code `Content` is a `byte[]`). The service keeps the bytes and sets the size from them (a `size` in a JSON body is ignored; a provider gets `MessageAttachment { Name, ContentType, Content, Size }`). Rules, each a 400 with `{ error, code, field: "attachments" }`: at most 10 attachments (`too_many_attachments`); together at most `MaxAttachmentBytes` decoded (default 10485760, setting `maxAttachmentBytes`; `attachments_too_large`); `name` 1 to 200 characters without `/`, `\` or control characters, `contentType` a media type (default `application/octet-stream`), `content` valid base64 (`invalid_attachment`).

Only providers with `SupportsAttachments` get them: `console`, `capture`, `webhook` (base64 in the signed JSON body), `smtp`, `resend` and `telegram` (`sendDocument`, one per file); `fcm` does not. A message with attachments goes through the failover chain of the capable providers only. When providers exist for the channel and none supports attachments (or the named `Provider` does not), the send fails with `attachments_unsupported` (400); the caller decides what to do instead (the reports plugin sends links). Check first with `ICliMessaging.SupportsAttachments(channel, provider?)`; `GET /providers` reports `attachments` per provider.

The message record and the log keep `attachments: [{ name, contentType, size }]` only. The content is stored apart (the `QcliMessageAttachments` table, or memory) with the message's retention, so every retry, also after a restart, sends the files again; for push and chat, which split a send into one message per recipient, each message keeps its own copy. The capture inbox lists names, types and sizes; `GET /capture/{id}/attachments/{index}` (`messaging:manage`) answers the bytes. `POST /send` reads its body up to 16 MB, after the sign-in and permission checks (they run before the body is read: an anonymous request is a 401 and nothing is buffered); every other route of the plugin stops at 1 MB. Base64 adds a third, so a `MaxAttachmentBytes` above about 11 MB cannot be reached through the API.

`IMessagingStore` takes the content with the message (`InsertMessageAsync(message, firstEvent, attachments)`, `InsertMessagesAsync` tuples with a third item, `AddCaptureAsync(record, attachments)`) and gives it back with `GetAttachmentsAsync(ownerId)` and `GetCaptureAsync(id)`: a custom store must keep the content with the message and delete it with it.

## Health

Every provider that reaches outside the process (every type but `console` and `capture`) is listed in the server's health list at start as `messaging:<provider id>` (name `Messaging: <id>`, description `<type> provider`): `unknown` until its first send, `ok` after a send the provider accepted, `failing` after a temporary error (a permanent one is about the message, not the provider). The entry leaves the list when the provider is deleted or the plugin stops.

## Choices

`messaging.templates` (template keys with their channels) and `messaging.channels` (email, sms, push, chat with the providers that send on them; a channel without one carries the badge `no provider`) for `messaging:send`, `messaging:manage` or `messaging:admin`.
