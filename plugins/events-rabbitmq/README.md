# Qodalis.Cli.Plugin.Events.RabbitMq

The server's events travel over RabbitMQ: every copy sees every event (broadcast), a group of copies acts once on each event, with retry queues and a dead queue in the broker.

```csharp
cli.AddEventsRabbitMq(o => { o.Url = "amqp://user:password@host:5672"; o.Secret = "at least 32 characters, the same on every copy"; });
// or from the Console: the plugin "events-rabbitmq"; QCLI_RABBITMQ_URL and QCLI_EVENTS_SECRET are the defaults
```

Messages are CloudEvents 1.0 documents signed with HMAC-SHA256 (`x-qcli-signature`). A message without a valid signature is never delivered: it goes to the group's dead queue (`bad signature`); a broadcast one is dropped and counted. Every deployment that shares a broker needs its own `deploymentId` (`QCLI_DEPLOYMENT_ID`): the exchange is `qcli.events.<id>` (the id is `default` without the option).

## Delayed events

RabbitMQ has no delay of its own, so a delayed publish (`NotBefore`, `delaySeconds`, an outbox `delay`) waits in a table of a database of the databases plugin: the setting `scheduleDatabase` (option `ScheduleDatabase`) names it, and the table `QcliScheduledEvents` is created on first use. Without it a delayed publish is refused with 409 `delay_needs_database`; an outbox enqueue with a delay is refused the same way in the caller's transaction.

## Pausing a group

A paused group is a durable marker queue in the broker, `qcli.events.<deployment>.paused.<group>` (it exists: paused; deleted: running). Every copy reads it with a passive declare on a channel of its own, when it starts, when a group is added, on the `events:group-changed` announcement and every 60 seconds; a copy that cannot read the state of a group consumes nothing for it until it can. No settings file or config store is involved, so a restart of any copy and two pauses at the same moment lose nothing.
