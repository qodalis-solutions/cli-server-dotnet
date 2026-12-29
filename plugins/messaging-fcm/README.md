# Qodalis.Server.Plugin.Messaging.Fcm

The `fcm` (Firebase Cloud Messaging, HTTP v1) push provider type: `cli.AddMessaging().AddMessagingFcm()`. Setting: `serviceAccount` (the key's JSON or file path). Unregistered or invalid device tokens are reported as invalid addresses and suppressed.

Attachments are not supported (a push carries no files): a send with attachments to a `push` channel served only by this provider fails with `attachments_unsupported`.
