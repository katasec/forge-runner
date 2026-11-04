---
type: software-component
title: Mission Runner
description: Stateless mission-execution host — HTTP /run plus the durable conversation queue entry point — with mission registry, streamed progress, and artifacts.
resource: src/ForgeMission.Runner
tags: [runner, execution, http, missions, service-bus]
---

# Mission Runner

## Purpose

Run registered missions and expose their results, transient progress, artifacts, and usage over a narrow execution API.

## Why this exists

Provider-backed compute and mission loading must be isolated from presentation and account state so callers can orchestrate runs without holding provider credentials.

## Owns

- `/run`, `/run/stream`, `/missions`, artifact projections, mission registry/loading, and execution mapping.
- Provider-backed mission execution and observability for this host; one usage-tracked LLM-client
  factory ([RunnerExpertRunnerFactory](RunnerExpertRunnerFactory.cs)) shared by both entry points.
- The durable queue entry point ([Conversations](Conversations/ConversationEntryPoint.cs)):
  `private-mission-command` consumption, Service Bus session recovery state, generic durable package
  execution on deployment-owned provider profiles (`default` from `Runner:Default*` for steps without
  `using`; one binding per Core-listed name from `Runner:Profiles:<name>:{Provider,Model,ApiKey,Endpoint}`,
  today `anthropic`, for `using <name>`; a durable settlement reports the model of the package's one profile), and
  `private-conversation-progress` publishing, and the version check on a saved continuation (it records
  this build's informational version and the mission package hash at pause; a resume against
  either one changed fails the run explicitly). Enabled only when `ConversationServiceBus` carries a
  mission-command listen credential; otherwise the runner is HTTP-only.
- Settlement ([Settlement](Settlement/RunSettlementReporter.cs)): after every run segment on every
  entry point (`/run`, `/run/stream`, each `/v1` door call, each durable command) it sends a
  `RunSettlement` `{MemberId, RunId, Segment, MissionRef, Usage}` to the financial
  `private-run-settlement` queue. Enabled by `Settlement:FullyQualifiedNamespace` +
  `Settlement:QueueName` (managed identity only); absent, settlement is disabled.

## Does not own

- Caller identity, Rooms context/membership, platform-key authentication, or pricing/debit/grant policy (Billing prices and debits the settlement).
- Durable conversation sequencing, HTTP/SSE, or Conversation Table/Blob state (the Conversation Host owns them), Desktop/Application stores, or Bob’s local capability authorization/execution.

## Change admission

A change belongs here only if it advances this component’s reason for existence.

For caller-side policy, durable conversation state, or local capability work, compose with the platform edge, Conversation service, or Client Runtime owner instead.

## Use these pieces

- [HTTP composition and route entry points](Program.cs)
- [Execution handler](MissionRunHandler.cs), [mission registry](RunnerRegistry.cs), and [artifact store](RunnerArtifactStore.cs)
- [Durable command processing](Conversations/MissionCommandProcessor.cs) and [generic executor](Conversations/GenericDurableMissionExecutor.cs)
- [Shared wire](../ForgeMission.Runner.Contracts/README.md)
- Boundary coverage: [run handling](../ForgeMission.Runner.Tests/MissionRunHandlerTests.cs), [registry](../ForgeMission.Runner.Tests/RunnerRegistryTests.cs), [queue entry point gating and fault containment](../ForgeMission.Runner.Tests/ConversationEntryPointTests.cs), and [durable command processing](../ForgeMission.Runner.Tests/Conversations/GenericDurableMissionProcessorTests.cs)

## Communicates with

```mermaid
flowchart LR
  Caller[ForgeUI / ForgeAPI] -->|HTTP RunRequest| Runner
  Runner -->|RunResponse, NDJSON progress| Caller
  Runner -->|load/run| Core[Core + ChatClients]
  Runner -->|artifact bytes| Artifacts[Runner artifact store]
  Host[Conversation Host] -->|mission-command, session ordered| Runner
  Runner -->|conversation-progress, stable event ID| Host
  Runner -->|private-run-settlement| Billing[Billing service]
```

## Important flows and constraints

- Durable named inputs use the canonical Host `contents` query with the command's member header.
  Every start/resume verifies the descriptor, exact byte length and SHA-256 before saving the
  execution boundary, then stages files under fresh scratch `inputs/<name>/content.{png,jpg,pdf,bin}`.
  Core 0.1.9 receives named strings and relative paths plus its runtime-only workspace/verified-path
  registry. Expert markdown is staged beneath `experts/<name>`; declared package assets retain their Core-validated package-relative paths and exact bytes. Unix assets are staged owner read/write with no execute bit; scripts run through their interpreter (Phase 76 decision 5). Each fresh start/resume stages these immutable package files again, and execution keeps expert-relative
  cwd. Pause/resume rematerializes bytes; checkpoints never contain scratch absolute paths.
  Existing body-read failures abandon for broker retry, and the existing workspace owner cleans
  each segment. Text, progress, recovery and settlement retain their existing paths.
- The image's fixed tini entrypoint owns container PID1, forwards signals to its direct .NET
  child and reaps orphans. Runner/.NET owns its direct execution children; it does not own
  container-wide reaping. Init startup failure has no bare-dotnet fallback. This is process
  hosting, not a sandbox or a change to the persistent Host / ephemeral Runner boundary.
- `/run` is a stateless one-shot: no conversation history, no tool declarations, no pause. The Runner holds no datastore.
- Tool loops exist only on the durable path: a root-scoped tool pause becomes a progress fact for the Host, which keeps the saved continuation; the Runner never obtains Desktop/Bob capability providers.
- The `/v1` wire doors (spec-bound Claude Code / OpenAI wires) keep Core's in-process transcript-replay cache; a miss re-runs enrichment.
- `/run/stream` keeps long-lived execution observable with heartbeats; it does not create a durable run history.
- A durable start runs the mission with `ConversationCommand.Goal` (what the user typed) as its root input. When present, `MissionInput` holds only the earlier turns as the Host's `MissionHistory` JSON (Phase 58); the runner reads it with `MissionHistoryJson.Deserialize` into Core's `ChatHistory` and passes it on `PipelineRunOptions.ChatHistory`, so every llm step sends system + earlier turns + its own input ([MissionChatHistory](Conversations/MissionChatHistory.cs)). A first turn (no `MissionInput`) passes an empty `ChatHistory`, so step 1's input is still the Goal rather than Core's "Begin.". A continuation carries the start command's `MissionInput` reference and passes the same history on resume (Core never checkpoints it). A body that is not a non-empty `MissionHistory` fails the turn with a fixed reason before any provider call; there is no fallback to flat text.
- Every model request is logged by shape only, always on and with no setting ([ModelRequestShapeLogger](ModelRequestShapeLogger.cs), category `ForgeMission.Runner.ModelRequests` on the durable path and the `/v1` doors), e.g. `model request (stream): system + 3 messages [user, assistant, user]`. Roles are `user`, `assistant`, `assistant:tool-call`, `tool`; it never logs message text, tool names, or the model id.
- Bodies (Phase 54 Task 8): every text field on the wire is a `ConversationBodyReference`. The runner reads a command's bodies (goal or mission input; continuation and tool result content) from the Host's internal body route `GET /conversations/{id}/bodies/{bodyId}` with `X-Forge-Member-Id` = the command's `MemberId`, before it saves the provider boundary ([ConversationHostBodyReader](Conversations/ConversationHostBodyReader.cs), 30 s per request, size and SHA-256 checked). Any read failure abandons the command for broker redelivery; after the last delivery the dead-letter path records Error + Failed. Base URL: `ConversationHostBaseUrl`, required when the durable entry point is enabled.
- Each progress body is sent as 1..N raw-byte chunk messages (≤192 KiB, deterministic `MessageId`) in the conversation's progress session before the fact that references it, and before that fact's outbox save. The session-state outbox keeps only the small fact, so a crash between the chunks and the save is an ordinary Interrupted redelivery. A body the runner produces over 4 MiB fails the run with a short fixed reason ([ConversationFacts](Conversations/ConversationFacts.cs)).
- A durable command is completed only after its progress fact is broker-accepted; redelivery reuses deterministic IDs. A requested local tool is a progress fact for the Host/client flow, never permission to reach a Desktop capability.
- The mission-command session processor releases an idle session after 2 s (`SessionIdleTimeout`). It takes one conversation at a time, and the SDK default (60 s) held a finished conversation's session while another conversation's turn waited (Phase 53.8).
- Live reply deltas (Phase 53.8): the durable executor sets Core's `StreamLlmDeltas`, so each tool-free, non-judge llm step streams. `MissionCommandProcessor` batches its `PipelineStepDelta` facts (`ConversationDeltaBatcher`: the first chunk at once, then every 200 ms or 16K characters, the rest before the step's completed fact) and publishes each batch as a `ParticipantDelta` directly (inline `DeltaText`, never a body), with a fresh event ID and no outbox, ordinal, or session save. A failed delta publish is logged and dropped; the step's `ParticipantMessage` stays the durable record. The HTTP `/run` path does not stream deltas.
- The member to bill arrives only from a trusted internal caller: `RunRequest.MemberId` (ForgeAPI, ForgeUI) or the `X-Forge-Member-Id` header on `/v1`, which ForgeAPI strips from the client request and sets after authentication; a malformed header is a 400. No member means no settlement (logged). A failed settlement send is logged at error and the caller still gets its answer.
- A durable command is one segment (segment = command id), settled to `ConversationCommand.MemberId`, which the Conversation Host stamps from the conversation's owner. A paused-then-resumed turn therefore settles twice under one run id. A historic command with no member is logged as unsettled.
- A runtime queue fault never stops the web host: `/run` keeps serving. Incomplete Service Bus or provider-profile configuration (the default or any Core-listed name) fails startup.

## Related documentation

- [Architecture](https://github.com/katasec/mission-control-language/blob/main/docs/design/architecture.md)
- [Forge architecture](https://github.com/katasec/mission-control-language/blob/main/docs/design/forge-architecture.md)
- [Security architecture](https://github.com/katasec/mission-control-language/blob/main/docs/design/security-architecture.md)

- Completed generic exec steps collect only top-level regular files from Core's per-step output directory, bounded to 32 files/100 MiB per segment. The existing conversation outbox sends raw content chunks before the Artifact fact, then registers the verified relative path in the live Core workspace for later steps. The Host independently enforces cumulative run limits and canonical acceptance. Pause output-manifest transport and fresh-segment rehydration follow separately; this change does not claim them.
