# Qodalis.Server.Plugin.Ai.Ollama

The Ollama model provider for the AI assistant of [Qodalis Server (.NET)](https://github.com/qodalis-solutions/server-dotnet). It only translates between the provider contract
of the `ai` plugin and Ollama's own API (`POST /api/chat`, newline-delimited JSON; the models from `GET /api/tags`, what each can do from `POST /api/show`) over plain HTTP:
a server on this machine, one on your network, or the hosted API. It runs no tools and keeps no conversation. Qodalis Solutions, MIT.

## Use

```bash
dotnet add package Qodalis.Server.Plugin.Ai
dotnet add package Qodalis.Server.Plugin.Ai.Ollama
```

Add it together with the `ai` plugin (the loader starts the core first; it loads by itself when installed from the Plugin store; in code `qd.AddPlugin<AiPluginEntry>(...)` and `qd.AddPlugin<OllamaPluginEntry>()`). Then,
in the Console, create a connection of type **Ollama** (kind `ai`) and choose it, and a model, on the AI assistant's page. The connection's fields:

| Field | |
|---|---|
| `baseUrl` | Where Ollama is reached; default `http://localhost:11434`, or `https://ollama.com` for the hosted API. A path is kept (a reverse proxy may serve Ollama under one); a query, a fragment and user info are dropped. |
| `apiKey` | Only for a protected or hosted endpoint; sent as a bearer token. Empty for a local server. |
| `contextLength` | Advanced. The context size, in tokens, sent as `num_ctx`. Empty: the size the server says it applies, else the model's own length up to 32768 (8192 when unknown). |

The connection's **Test** lists the models of the server.

## Models

The list comes from `GET /api/tags`; for each model `POST /api/show` says what it can do (`tools`, `vision`, `thinking`, `completion`; embedding models are left out), its context
length and how it takes `think`. For an older server whose `show` lists no capabilities, or a model whose `show` cannot be read, a small table of known
families is used (a model in no row has `tools: false`). A quarter of the context (at most 8192) is kept for the answer. There are no prices: usage is counted in tokens only.

### The context size

The context belongs to the operator of the Ollama server, so the plugin reports (and the assistant fits its history in, summarising at 70% of it) the size the server really
applies, found in this order: the connection's `contextLength` (cut to the model's own maximum, and sent as `options.num_ctx`); else what `show` says the server applies
(`serving_context_length`; `num_ctx` is then not sent, so the operator's setting is kept); else the model's own context length, at most 32768 (8192 when `show` says nothing),
which is reported and sent. If your server's `show` does not say its size, set `contextLength`. A small context (8192 leaves a window of 6144) can barely hold the tool
descriptions; give the assistant at least 32768.

## What is sent

- `stream: true`, `options.num_ctx` (unless the server's own configured size is the one reported) and `options.num_predict`; one `POST /api/show` per chat turn.
- `think` from the effort: the level of that name when the model has levels, `true` for an on/off control, nothing for a model that does not think; `off` is `think: false` (or the level `off`; nothing when the model has neither). The thinking of an answer goes back
  to the model with the next request.
- A response schema becomes `format`. Images go in `images`; text files are put in the message; a PDF or another file type is refused (`capability_missing`, `files`).
- Tool calls have no ids in Ollama: a result is a `tool` message that names the tool and follows the calls in their order.

Errors map to the contract: `401`, `402` and `403` are `auth`; `429` is `rate_limited` (with `Retry-After`); `503` (the request queue is full) is `overloaded`; `404` (the
model is not pulled) and other `4xx` are `bad_request`; `413`, or a `400` or an `error` line of the stream that says the prompt does not fit, is `context_too_long`; `5xx`, `408` and
a lost connection are `unavailable`. The key, the path and the query of a URL are never in a message: a failure names the **origin** of the base URL (scheme, host and port) only. A
stop of the turn ends the call at once, also while it waits for the server. The timeouts: 10 s to connect, 300 s for the response headers and between two lines of the answer, and
no total time for a streamed answer; a model listing is bounded at 15 s and a `show` at 10 s.

## What leaves the server

Every request goes from the server to the base URL of the connection and nowhere else:

- `POST /api/chat`: the conversation (the person's messages, the assistant's, the **results of the tools**, images and text files), the assistant's instructions and the definitions of the
  tools the person may use. `POST /api/show` and `GET /api/tags`: no conversation data (`show` carries the model name only).
- The key, when there is one, goes only in the `Authorization: Bearer` header of those requests. Secret values are redacted from tool results before they are sent.

With a local server nothing leaves your network. With `https://ollama.com` or a proxy, that service sees the same data.
