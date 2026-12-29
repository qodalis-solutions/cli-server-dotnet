# Qodalis.Server.Plugin.Messaging.Resend

The `resend` provider type for the messaging plugin: `cli.AddMessaging().AddMessagingResend()`. Settings: `apiKey`, `from`, optional `webhookSecret` (`whsec_...`, Svix signature) for delivery, bounce and complaint webhooks at `/api/qd/messaging/webhooks/<provider id>`.

Attachments are supported (Resend's `attachments: [{ filename, content (base64), content_type }]`); the messaging plugin's `MaxAttachmentBytes` option (setting `maxAttachmentBytes`, 10 MB) limits their size (Resend itself takes up to 40 MB per email).
