# Qodalis.Server.Plugin.Ai.Ollama

The Ollama model provider for the AI assistant of [Qodalis Server (.NET)](https://github.com/qodalis-solutions/server-dotnet). It only translates between the provider contract
of the `ai` plugin and Ollama's own API (`POST /api/chat`, newline-delimited JSON; the models from `GET /api/tags`, what each can do from `POST /api/show`) over plain HTTP:
a server on this machine, one on your network, or the hosted API. It runs no tools and keeps no conversation. Qodalis Solutions, MIT.

## Use

```bash
dotnet add package Qodalis.Server.Plugin.Ai
dotnet add package Qodalis.Server.Plugin.Ai.Ollama
```

Add it after the `ai` plugin (it loads by itself when installed from the Plugin store; in code `qd.AddPlugin<AiPluginEntry>(...)` then `qd.AddPlugin<OllamaPluginEntry>()`). Then,
in the Console, create a connection of type **Ollama** (kind `ai`) and choose it, and a model, on the AI assistant's page. The connection's fields:

| Field | |
|---|---|
| `baseUrl` | Where Ollama is reached; default `http://localhost:11434`, or `https://ollama.com` for the hosted API. A path is kept (a reverse proxy may serve Ollama under one); a query, a fragment and user info are dropped. |
| `apiKey` | Only for a protected or hosted endpoint; sent as a bearer token. Empty for a local server. |
| `contextLength` | Advanced. The context size, in tokens, sent as `num_ctx`. Empty: the size the server says it applies, else the model's own length up to 32768 (8192 when unknown). |

The connection's **Test** lists the models of the server.

## Models

The list comes from `GET /api/tags`; for each model `POST /api/show` says what it can do (`tools`, `vision`, `thinking`, `completion`; embedding models are left out), its context
length and how it takes `think`. A model whose `show` cannot be read is listed with `tools: false`. For an older server whose `show` lists no capabilities a small table of known
families is used. A quarter of the context (at most 8192) is kept for the answer. There are no prices.

## What is sent

- `stream: true`, `options.num_ctx` (unless the server's own configured size is the one reported) and `options.num_predict`; one `POST /api/show` per chat turn.
- `think` from the effort: the level of that name when the model has levels, `true` for an on/off control, nothing for a model that does not think. The thinking of an answer goes back
  to the model with the next request.
- A response schema becomes `format`. Images go in `images`; text files are put in the message.
- Tool calls have no ids in Ollama: a result is a `tool` message that names the tool and follows the calls in their order.

Errors map to the contract. The key, the path and the query of a URL are never in a message: a failure names the origin of the base URL. A stop of the turn ends the call at once, also
while it waits for the server. The timeouts are those of Node's `fetch`: 10 s to connect, 300 s for the response headers and between two lines of the answer, and no total time for a
streamed answer; a model listing is bounded at 15 s and a `show` at 10 s.

## What leaves the server

Every request goes from the server to the base URL of the connection and nowhere else:

- `POST /api/chat`: the conversation (the person's messages, the assistant's, the **results of the tools**, attachments), the assistant's instructions and the definitions of the
  tools the person may use. `POST /api/show` and `GET /api/tags`: no conversation data.
- The key, when there is one, goes only in the `Authorization` header of those requests. Secret values are redacted from tool results before they are sent.

With a local server nothing leaves your network. With `https://ollama.com` or a proxy, that service sees the same data.
