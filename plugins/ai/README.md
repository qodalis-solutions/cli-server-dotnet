# Qodalis.Server.Plugin.Ai

The AI assistant of [Qodalis Server (.NET)](https://github.com/qodalis-solutions/server-dotnet). A person with the permission `ai:use` writes a request in plain language
(in the Console, or the terminal command `ai`) and the server carries it out with its own tools and commands, **as that person**. Nothing changes without the person's
approval of the real arguments.

This is the core plugin: the provider contract (`IQdAiProvider`) and the service `ai` the provider plugins join, the conversation loop, the approvals, the stores, the HTTP
API at `/api/v1/qd/ai`, the budgets and the settings. The model itself comes from a provider plugin: `Qodalis.Server.Plugin.Ai.Anthropic`, `Qodalis.Server.Plugin.Ai.OpenAi` or
`Qodalis.Server.Plugin.Ai.Ollama`. Qodalis Solutions, MIT.

## Install

```bash
dotnet add package Qodalis.Server.Plugin.Ai
dotnet add package Qodalis.Server.Plugin.Ai.Anthropic   # or .Ai.OpenAi, or .Ai.Ollama
```

```csharp
using Qodalis.Server.Plugin.Ai;
using Qodalis.Server.Plugin.Ai.Anthropic;

builder.Services.AddControllers().AddQd(qd =>
{
    qd.AddAi(settings: new { connection = "anthropic", model = "claude-sonnet-5-5" });
    qd.AddPlugin<AnthropicPluginEntry>();   // or OpenAiPluginEntry, or OllamaPluginEntry
});
```

`AddAi` is the same as `qd.AddPlugin<AiPluginEntry>(settings)`. The `settings` object holds the defaults of the plugin's settings; a setting saved from the Console overrides it.
A host that does not load plugins in code can install both packages from the Plugin store instead.

1. Add the core plugin and one provider plugin (the loader starts the core first, whatever the order in code).
2. In the Console, create a connection of the provider's type (kind `ai`) and, on the plugin's settings, choose it and a `model` that supports tools. Until both are set the plugin
   is `needs-configuration` and serves nothing: every route of `/api/v1/qd/ai` answers 404. **Restart the server after saving them**; the plugin starts at the next start. When
   both are set but no provider plugin serves the connection (its package is not added, or the provider plugin failed to load: see the plugin list), `GET /status` answers `configured: false`.
3. Give the people who may use it the permission `ai:use`. The plugin has no preselected group.

With the databases plugin loaded, conversations are kept in the server's default SQL connection (tables `QdAiConversations`, `QdAiMessages`, `QdAiApprovals`, `QdAiEvents` and
`QdAiUsage`, with your `TablePrefix` in place of `Qd`; migration source `qd-ai`); set `database` to name another connection. Without the databases plugin (and `database` unset)
they stay in memory: they are lost on a restart, and a notice on the Needs attention list says so. A `database` that names a connection that does not exist, or that is set while
the databases plugin is not loaded, keeps the assistant from starting: every route answers 503 and the Needs attention list says why; it never falls back to memory silently. The users plugin is optional.
On a server with no sign-in, the assistant belongs to the anonymous administrator: every conversation is that one person's, and a tool call holds every permission except the
ones a caller who is not signed in is never given (`plugins:install`, `config:write` and the others the server's `AllowAnonymousAdmin` option governs). **A server without sign-in
is as open as the rest of that server.**

`AddAi` takes an optional `Action<AiOptions>` for a host that needs more than settings: `Store` (a store of its own, which wins over `database`), `IdleTimeoutMs`,
`ShutdownGraceMs` and `ForceMs` (see Restart), `Stream` and `Now`. Calling `AddAi` twice on one builder does nothing the second time.

## Permissions

| Permission | Allows |
|---|---|
| `ai:use` | Talk to the assistant and see its own conversations and usage. Every route of the API needs it. |
| `ai:admin` | See which model provider the assistant uses, list its models, and change its settings. Without it no response names a provider or a model. |
| `ai:audit` | Read other people's conversations with the assistant and the usage of everyone. |

A tool call runs with the person's own permissions. A permission lost in the middle of a conversation is lost for the next call. A turn that outlives the request is checked
again before it goes on; when the session ended or the token was revoked, the conversation becomes `interrupted` (`identity_ended`) and the person's next request can
**Continue** it. For an identity that cannot be checked again, the turn goes on for 15 minutes at most.

## Settings

| Key | Default | |
|---|---|---|
| `connection` | none | The model provider (connection kind `ai`). Required. |
| `model` | none | The assistant's model. Required. A model known to lack tool calls is refused. |
| `smallModel` | the model | The model for titles, summaries and short completions. |
| `effort` | `medium` | `off` (no reasoning, fastest), `low`, `medium` or `high`, for a model that reasons. Refused for a model known not to reason, unless it is `medium` or `off`. |
| `models` | `[]` | Models added or corrected by hand (id and capabilities). They win over the provider's table. |
| `database` | the default SQL connection | The SQL connection (the databases plugin) that keeps conversations and usage. Unset: the default SQL connection when the databases plugin is loaded, else memory. Needs a restart. |
| `instructions` | empty | Text added to the end of the assistant's instructions (at most 8000 characters). |
| `tools` | `[]` (all) | Allow-list of the tools the assistant may use (names, a trailing `*` allowed). |
| `exclude` | `[]` | Deny-list, applied after `tools`. A tool that is excluded never reaches the model. |
| `alwaysAsk` | `plugins_install`, `plugins_update` | Tools (names, a trailing `*` allowed) that ask for approval every time, even when classified `read`. |
| `shell` | `false` | The assistant may use the shell tools (each one asks for approval). See below. |
| `maxSteps` | `25` | The most model calls in one turn (1 to 200). |
| `dailyTokensPerUser` | `2000000` | Billable tokens one person may use per UTC day. `0`: no limit. |
| `monthlyTokens` | `0` | Billable tokens the whole server may use per UTC month. `0`: no limit. |
| `retentionDays` | `90` | Conversations not updated for this many days are deleted. `0`: keep them (at most 36500). |

Billable tokens of a model call: `input + output + cacheWrite + ceil(cacheRead / 10)`, where `input` excludes cached tokens. A budget is checked before each model call, so a
call may pass it by one call's worth.

The assistant cannot change its own settings, limits or lists: a call to `config_set`, `plugins_settings_set` or a `config` command that targets the plugins `ai` or `ai-*` is
refused before any approval. This is a guard, not the security boundary; the boundary is the person's own permissions plus the approval.

## Approvals

For each tool call the plugin decides, in this order:

1. The shell tools `shell_run`, `shell_start` and `shell_stop`: **ask**.
2. A tool classed `destructive`: **ask**.
3. A tool in `alwaysAsk`: **ask**.
4. A tool classed `read`: **run**.
5. A tool classed `change` that the person allowed for this conversation: **run**.
6. Otherwise: **ask**.

The class of a call comes from the tool: its `ClassifyAsync` when it has one, else its annotations (`DestructiveHint` is `destructive`, `ReadOnlyHint` is `read`, anything else is
`change`). A command is `change` unless its processor says `ReadOnly` or `Destructive`. `data_query` and `data_saved_run` are classified per statement: a read when the statement
only reads, a change or a destructive call otherwise.

An approval is bound to the exact arguments (`argsHash`, a SHA-256 of the canonical JSON). The person may edit the arguments; the call then runs with the edited ones and the model
is told. "Run, don't ask again for this in this conversation" adds the tool to the conversation's grants; it is never offered for `destructive` calls or the shell. A tool in
`alwaysAsk` asks every time: its approvals answer `canGrant: false` and "don't ask again for this conversation" is never offered for it. Edited arguments never carry the mask back: a value sent as the approval showed it (redacted) is the original value again. A tool tells how a call would act with a **preview** (output blocks: text, table,
key-value, code, diff, callout) that the person sees in the approval card. A preview is for the person only: it is never sent to the model. Approving and denying are audited
(`ai.approval.approved`, `ai.approval.denied`; deleting a conversation is `ai.conversation.deleted`); the action itself is audited by its feature, marked with `via: "ai"` and
`viaId` set to the conversation id.

## Tools the model gets

The model gets what the person may use (`IQdTools.ListAsync` for the person), filtered by `tools` and `exclude`. Up to 40 tools are sent in full. With more, the model gets its
built-in tools, `server_info`, the tools of the page the person is on and the ones it found with `tools_search` (the answer lists names and descriptions, 12 tools by default, at most 20) and the ones that fit the person's message, which the turn loads before its first step.

Built-in tools (all `read`): `tools_search`, `guide_search` and `guide_read` (the operator guide bundled with the plugin).

**Shell.** The shell tools (`shell_run`, `shell_start`, `shell_read`, `shell_stop`) reach the assistant only when all three hold: the server has the shell on (`EnableShell`, in the
`users` or `anonymous` access mode, with no shell token or `Authorize` callback), the person has `shell:execute`, and the setting `shell` is on. They are not on the MCP endpoint
unless `McpOptions.Shell` is set. `shell_run` takes an optional whole number `timeoutSeconds` (default 60 seconds, also when it is 0 or less; at most 86400, one day: a larger
value is cut to that), capped by the shell's `MaxDuration` when it has one.

## What leaves the server

The conversation, the assistant's instructions (with the server's name, version and installed plugins, the person's name and language, the page they are on), the tool
definitions and the **results of the tools** are sent to the model provider you chose, at the address of its connection. Attachments are sent too. Secret values are redacted
from a tool result before it is stored or sent. The provider key never leaves the server and is never in a response, a log above debug level, an audit entry or an event. The
person never talks to the provider directly. `exclude` keeps tools, and so their data, away from the model; the data explorer's masking and read-only rules apply as for any
caller. What each provider plugin sends and where is in its README.

## HTTP API

Prefix `/api/v1/qd/ai`. Lists take `page` (from 1) and `size` (1 to 100, default 20) and answer `{ items, total }`. An error answers `{ error, message }` with its status.

| Method and path | Permission | Does |
|---|---|---|
| `GET /status` | `ai:use` | `{ configured, assistant: { capabilities }, shell, budget: { usedToday, dailyLimit }, canAdmin }` (`providerType`, `model`, `smallModel` only with `ai:admin`) |
| `GET /models` | `ai:admin` | The models of the chosen connection with their capabilities (the choices of the `model` setting, `ai.models`, are empty for a caller without `ai:admin`) |
| `GET /conversations`, `POST /conversations` | `ai:use` | The person's conversations (`q` searches titles; `user=<id>` with `ai:audit`), a new one |
| `GET /conversations/{id}`, `/messages` | owner or `ai:audit` | One conversation with its pending approvals; its messages |
| `PATCH`, `DELETE /conversations/{id}` | owner | Rename; delete (409 while running) |
| `POST /conversations/{id}/messages` | owner | `{ text, attachments?, context? }` answers `202 { turnId, seq }` |
| `GET /conversations/{id}/events?after=<seq>` | owner or `ai:audit` | Server-sent events from `seq + 1` (a comment line every 20 seconds) |
| `POST /conversations/{id}/approvals/{approvalId}` | owner | `{ decision: "approve" \| "deny", scope?: "once" \| "conversation", args?, reason? }` |
| `POST /conversations/{id}/stop`, `/continue` | owner | Stop the turn; run an `interrupted` conversation again |
| `GET /usage`, `GET /usage/all` | `ai:use`, `ai:audit` | Usage by day (and model, with `ai:admin`) in tokens and cost; by person (`userName`, the name on that person's latest conversation) |

Usage is counted in tokens; every usage answer also has `cost`, the sum of the cost the provider reported (`null` when no row has one). A model id appears only for a caller with `ai:admin`. A message carries at most 4 attachments of 5 MiB each (images: PNG,
JPEG, WebP, GIF; files: PDF and text) and a page context of at most 2 KiB. A person may have 2 turns running at once.

Events: `turn`, `text`, `reasoning`, `tool-call`, `tool-result`, `approval`, `approval-decided`, `usage`, `title`, `restarting`, `done`. Error codes of a request (HTTP status in
brackets): `not_configured` (503), `turn_running` (409), `too_many_turns` (429), `capability_missing` (400), `attachment_refused` (400), `approval_stale` (409),
`not_found` (404), `forbidden` (403), `unauthorized` (401), `bad_request` and `invalid_json` (400), `too_large` (413), `shutting_down` (503), `invalid_output` (502). A turn that
ends with a problem says why in `done.code`: `budget_user`, `budget_server`, `provider_auth`, `provider_unavailable`, `context_too_long`, `identity_ended`, `interrupted`.

## Restart

On a graceful shutdown (the restart service, `admin restart`, a deploy) the plugin stops its provider calls, gives running tool calls 10 seconds to finish (`AiOptions.ShutdownGraceMs`,
not a setting), then 10 more for a tool that ignores its signal (`AiOptions.ForceMs`), and sets each turn it owns to `restarting`. Another copy of the server (or this one after
the restart) continues it when the person's identity still holds: a copy takes over a turn whose lease of 60 seconds ran out, and looks every minute. After a crash the
conversation is `interrupted` and the person sees **Continue**. Conversations that wait for an approval are untouched.

## Provider plugins

A provider plugin requires `ai`, gets the service by its name and registers its provider:

```csharp
var ai = context.Builder.PluginServices.Get<AiService>(AiConstants.Service);
ai.RegisterProvider(myProvider);   // an IQdAiProvider: Type, Title, ConnectionType, ModelsAsync, ChatAsync
```

A provider only translates: it keeps no state, stores nothing and never calls a tool. The types (`AiChatRequest`, `AiChatEvent`, `AiModelInfo`, `AiProviderError`, ...) are in this
package.

## License

MIT. Qodalis Solutions.
