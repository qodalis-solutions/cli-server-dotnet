# Qodalis.Server.Plugin.Messaging.Smtp

The `smtp` provider type (MailKit) for the messaging plugin: `cli.AddMessaging().AddMessagingSmtp()`, then create a provider in the Console (host, port, security `none|starttls|tls`, user, password, from). 5xx replies are permanent (invalid recipients are suppressed), 4xx and network errors are retried.

Attachments are supported (MIME parts with their file name, type and exact bytes); the messaging plugin's `MaxAttachmentBytes` option (setting `maxAttachmentBytes`, 10 MB) limits their size, and your SMTP server may limit the message more.
