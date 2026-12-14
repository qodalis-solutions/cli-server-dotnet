# Qodalis.Cli.Plugin.Messaging

Email, SMS, push and chat for the Qodalis CLI Server: `ICliMessaging.SendAsync` queues a message, a background worker delivers it through providers with retries (30 s, 2 m, 10 m, 30 m, 2 h) and failover to the next provider, and the delivery log tracks it until it is sent, delivered, bounced, complained or failed.

```csharp
cli.AddMessaging(m => { m.PerRecipientPerHour = 50; m.AddTemplate(new("order.paid", "email", "Total {{ total | number:2 }}", "en", "Order {{ name }}")); })
   .AddMessagingResend();   // or AddMessagingSmtp(), AddMessagingFcm(), AddMessagingTelegram()

await messaging.SendAsync(new SendInput { Channel = "email", To = ["ana@example.com"], Template = "order.paid", Data = new() { ["total"] = 12.5, ["name"] = "Ana" } });
```

- Templates (`{{ }}`, `{{{ }}}`, `#if`/`#else`, `#each`, filters `number:N`, `date:'fmt'`, `upper`, `lower`): defaults in code, admin overrides with language fallback.
- Idempotency keys (24 h), `sendAt`, per-recipient rate limit, suppression list, signed unsubscribe links, provider webhooks.
- Admin API `/api/v1/qcli/messaging`, anonymous `/api/qcli/messaging/webhooks/{provider}` and `/unsubscribe`; Console page, `messaging` terminal commands, MCP tools.
- Permissions: `messaging:send`, `messaging:read` (masked addresses), `messaging:manage` (bodies, templates, retry), `messaging:admin` (providers, suppressions).
- In memory by default; `Qodalis.Cli.Plugin.Messaging.EfCore` keeps it in a database.
