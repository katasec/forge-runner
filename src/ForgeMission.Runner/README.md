---
type: software-component
title: Mission Runner
description: Stateless mission-execution host — HTTP /run plus the durable conversation queue entry point — with mission registry, streamed progress, artifacts, and runner-owned cache.
resource: src/ForgeMission.Runner
tags: [runner, execution, http, missions, service-bus]
---

# Mission Runner

## Purpose

Run registered missions and expose their results, transient progress, artifacts, and usage over a narrow execution API.

## Why this exists

Provider-backed compute and mission loading must be isolated from presentation and account state so callers can orchestrate runs without holding provider credentials.

## Owns

- `/run`, `/run/stream`, `/missions`, artifact projections, mission registry/loading, execution mapping, and runner-owned enrichment cache.
- Provider-backed mission execution and observability for this host; one usage-tracked LLM-client
  factory ([RunnerExpertRunnerFactory](RunnerExpertRunnerFactory.cs)) shared by both entry points.
- The durable queue entry point ([Conversations](Conversations/ConversationEntryPoint.cs)):
  `mission-command` consumption, Service Bus session recovery state, generic durable package
  execution through one deployment-owned default provider (`ConversationWorker:Default*`), and
  `conversation-progress` publishing. Enabled only when `ConversationServiceBus` carries a
  mission-command listen credential; otherwise the runner is HTTP-only.

## Does not own

- Caller identity, Rooms context/membership, platform-key authentication, or debit/grant policy.
- Durable conversation sequencing, HTTP/SSE, or Conversation Table/Blob state (the Conversation Host owns them), Desktop/Application stores, or Bob’s local capability authorization/execution.

## Change admission

A change belongs here only if it advances this component’s reason for existence.

For caller-side policy, durable conversation state, or local capability work, compose with the platform edge, Conversation service, or Client Runtime owner instead.

## Use these pieces

- [HTTP composition and route entry points](Program.cs)
- [Execution handler](MissionRunHandler.cs), [mission registry](RunnerRegistry.cs), and [artifact store](RunnerArtifactStore.cs)
- [Durable command processing](Conversations/MissionCommandProcessor.cs) and [generic executor](Conversations/GenericDurableMissionExecutor.cs)
- [Shared wire](../ForgeMission.Runner.Contracts/README.md)
- Boundary coverage: [run handling](../ForgeMission.Runner.Tests/MissionRunHandlerTests.cs), [registry](../ForgeMission.Runner.Tests/RunnerRegistryTests.cs), [cache](../ForgeMission.Runner.Tests/PostgresEnrichmentCacheTests.cs), [queue entry point gating and fault containment](../ForgeMission.Runner.Tests/ConversationEntryPointTests.cs), and [durable command processing](../ForgeMission.Runner.Tests/Conversations/GenericDurableMissionProcessorTests.cs)

## Communicates with

```mermaid
flowchart LR
  Caller[ForgeUI / ForgeAPI] -->|HTTP RunRequest| Runner
  Runner -->|RunResponse, NDJSON progress| Caller
  Runner -->|load/run| Core[Core + ChatClients]
  Runner -->|artifact bytes| Artifacts[Runner artifact store]
  Runner -->|cache only| Cache[Runner PostgreSQL cache]
  Host[Conversation Host] -->|mission-command, session ordered| Runner
  Runner -->|conversation-progress, stable event ID| Host
```

## Important flows and constraints

- The Runner is stateless per run; its cache is isolated runner infrastructure, not `authbilling_db` or Rooms state.
- Tool-use calls are returned to the caller for execution and continuation; the Runner does not obtain Desktop/Bob capability providers.
- `/run/stream` keeps long-lived execution observable with heartbeats; it does not create a durable run history.
- A durable command is completed only after its progress fact is broker-accepted; redelivery reuses deterministic IDs. A requested local tool is a progress fact for the Host/client flow, never permission to reach a Desktop capability.
- A runtime queue fault never stops the web host: `/run` keeps serving. Incomplete Service Bus or default-provider configuration fails startup.

## Related documentation

- [Architecture](../../docs/design/architecture.md)
- [Forge architecture](../../docs/design/forge-architecture.md)
- [Security architecture](../../docs/design/security-architecture.md)
