# Qodalis.Cli.Plugin.Messaging.Smtp

The `smtp` provider type (MailKit) for the messaging plugin: `cli.AddMessaging().AddMessagingSmtp()`, then create a provider in the Console (host, port, security `none|starttls|tls`, user, password, from). 5xx replies are permanent (invalid recipients are suppressed), 4xx and network errors are retried.
