# Qodalis.Server.Plugin.Messaging.Telegram

The `telegram` bot (chat) provider type: `cli.AddMessaging().AddMessagingTelegram()`. Setting: `botToken`. Recipients are chat ids; blocked or unknown chats are suppressed.

Attachments are supported: after the text message, one `sendDocument` (multipart, `chat_id` and `document` with the file name and type) per attachment, to each chat; a failure is handled like the text's (permanent errors suppress the chat, 429 honours `retry_after`). A temporary failure of a file retries the whole message, so the text can arrive twice. Telegram bots send files up to 50 MB; `MaxAttachmentBytes` (10 MB) applies first.
