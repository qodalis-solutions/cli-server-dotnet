# Qodalis.Cli.Plugin.Flows

Flows for the Qodalis CLI server: automations built from a trigger, steps and branches.

See the flows contract in the web-cli repository (`docs/superpowers/specs/2026-12-24-flows-and-events-design.md`).

## What exists now

- **Model, expressions, validation:** `FlowModel` (canonical form), `FlowExpression` (the expression and template language), `FlowValidator`, `FlowConfigCheck`.
- **Stores:** `IFlowsStore` with `InMemoryFlowsStore`; `Qodalis.Cli.Plugin.Flows.EfCore` for a database.
- **Service:** `FlowsService` (flows, drafts, versions, publish, enable, manual runs, runs, cancel, retry, prune) with permissions, audit and `flow:*` events.
- **Engine and worker:** `FlowEngine` and the hosted `FlowWorker` (claim and lease, checkpoints, retries, timeouts, waits, secrets).
- **Triggers:** manual, event and schedule (`FlowTriggers`; schedules need the jobs plugin).
- **Steps:** `control.*` and `action.*` (command, HTTP, publish event, notify).
- **Steps from plugins:** a plugin shares step types, without referencing this package, by registering an `IFlowStepProvider` in DI
  (`services.AddSingleton<IFlowStepProvider, MySteps>()`). Types are named `<pluginId>.<name>` (the id `^[a-z][a-z0-9-]{0,39}$`, the name
  `^[a-z][a-zA-Z0-9_]{0,39}$`; `trigger`, `control` and `action` are reserved). They are collected when the host starts (a wrong name stops it, naming
  the plugin) and again on `server:plugins-changed` (wrong names are logged and left out). A plugin that is gone, or a type it no longer shares, stays
  listed as unavailable ("the plugin <id> is not installed"): flows that use it still read, they cannot be published, and a run in flight fails the step
  with `step_unavailable`. The messaging plugin shares `messaging.send` (needs `messaging:send`) and the jobs plugin `jobs.trigger` (needs `jobs:manage`).

## Still missing

The REST controller, the Console page, the `flows` commands, MCP tools, YAML import and export, definition sources (code, files, directory, packages)
and custom actions.
