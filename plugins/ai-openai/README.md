# Qodalis.Server.Plugin.Ai.OpenAi

The OpenAI-compatible model provider for the AI assistant of [Qodalis Server (.NET)](https://github.com/qodalis-solutions/server-dotnet). It only translates between the provider
contract of the `ai` plugin and the Chat Completions API (`POST {baseUrl}/chat/completions`, streaming) over plain HTTP: the API of OpenAI and of the endpoints that copy it
(Azure OpenAI, local servers, gateways). It runs no tools and keeps no conversation. Qodalis Solutions, MIT.

## Use

```bash
dotnet add package Qodalis.Server.Plugin.Ai
dotnet add package Qodalis.Server.Plugin.Ai.OpenAi
```

Add it together with the `ai` plugin (the loader starts the core first; it loads by itself when installed from the Plugin store; in code `qd.AddPlugin<AiPluginEntry>(...)` and `qd.AddPlugin<OpenAiPluginEntry>()`). Then,
in the Console, create a connection of type **OpenAI** (kind `ai`) and choose it, and a model, on the AI assistant's page. The connection's fields:

| Field | |
|---|---|
| `apiKey` | The API key (secret). Required for `api.openai.com` and for Azure; empty for a local server that takes none. It lives in the vault and is never shown, logged or sent anywhere but the base URL. |
| `baseUrl` | Where the API is reached; default `https://api.openai.com/v1`. Set it for a compatible endpoint or the deployment URL of Azure OpenAI. |
| `organization` | Advanced. The organization sent in `OpenAI-Organization`. |
| `apiVersion` | Advanced, Azure only. The `api-version` query of every request; the key then goes in the `api-key` header. |

The connection's **Test** lists the models with the key.

## Models

The list comes from `GET {baseUrl}/models` (embeddings, speech, image, moderation and realtime models and shut down ones left out). A model the plugin knows gets its capabilities and
prices from a built-in table (`contextWindow` is the documented maximum input); a model it does not know is listed with `tools: false` until an administrator adds it by hand on the
AI assistant's page. Behind a gateway without a listing the table is offered. GPT-6 Sol and Luna take function calling only with the reasoning off: the provider sends
`reasoning_effort: none` when the request has tools. The effort `off` is `none` on those models and `low` on the others.

## What is sent

- `max_completion_tokens`, `stream: true` with `stream_options.include_usage`; a model flagged without streaming is called without `stream` and gives its answer as one event.
- A response schema becomes `response_format` (strict when the schema meets the rules). Images and PDF or text files are sent as image and file parts.
- Prompt caching is the API's own (cached tokens are read from the usage; the cache writes of GPT-5.6 and later too); no cache marks are sent.

Errors map to the contract (`auth`, `rate_limited` with `retry-after-ms` or `retry-after`, `overloaded`, `context_too_long`, `bad_request`, `unavailable`). The key, the path and the
query of a URL are never in a message. A stop of the turn ends the call at once, also while it waits for the server. The timeouts: 10 s to connect,
300 s for the response headers and between two chunks of the answer, and no total time for a streamed answer; a model listing is bounded at 15 s.

## What leaves the server

Every request goes from the server to the base URL of the connection and nowhere else:

- `POST {baseUrl}/chat/completions`: the conversation (the person's messages, the assistant's, the **results of the tools**, attachments), the assistant's instructions and the
  definitions of the tools the person may use.
- `GET {baseUrl}/models`: no conversation data, only the key (and `OpenAI-Organization` and `api-version` when you set them).
- The key goes only in the `Authorization: Bearer` (or, with `apiVersion` set for Azure, `api-key`) header of those requests. Secret values are redacted from tool results before they are sent.

The person never talks to OpenAI directly: the Console and the terminal talk to the Qodalis server only. With a `baseUrl` of a gateway or proxy, that gateway sees the same data.
