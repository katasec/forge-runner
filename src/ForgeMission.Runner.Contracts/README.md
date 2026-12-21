---
type: software-component
title: Runner Contracts
description: The settlement fact the Runner sends to Billing's financial queue, with its usage shape and JSON context.
resource: src/ForgeMission.Runner.Contracts
tags: [contracts, runner, settlement]
---

# Runner Contracts

## Purpose

Keep the Runner and Billing aligned on one typed settlement message (package `Katasec.Forge.Runner.Contracts` 0.5.0).

## Why this exists

The Runner reports what each run segment used; Billing decides the price and debits the member. A shared, versioned shape lets each side change on its own without misreading the other.

## Owns

- `RunSettlement`, the fact the Runner sends to Billing's `private-run-settlement` queue after every run segment (Phase 52.1), and its `IdempotencyToken` (`{RunId}:{Segment}`).
- `RunUsage` carries ordinary input tokens, cache writes and reads, output tokens, compute seconds and the provider model.
- `RunContractsContext`, the source-generated JSON context for `RunSettlement`.

## Does not own

- Mission execution, HTTP routes, identity, pricing, debits or ledger state.
- Durable conversation messages (`Katasec.Forge.Conversations.Contracts` owns them).

## Change admission

A change belongs here only if it advances this component’s reason for existence.

For execution behavior or pricing decisions, compose with the Runner or Billing instead.

## Use these pieces

- [Settlement types and JSON context](RunContracts.cs)
- Contract coverage: [serialization tests](../ForgeMission.Runner.Tests/RunContractsSerializationTests.cs)

## Communicates with

```mermaid
flowchart LR
  Runner[Mission Runner] -->|RunSettlement on private-run-settlement| Billing[forge-platform Billing]
  Contracts[Runner Contracts] -.defines the shared shape used by.-> Runner
  Contracts -.defines the shared shape used by.-> Billing
```

## Important flows and constraints

- `RunUsage` is a signal for Billing to price, not a ledger change.
- `InputTokens` excludes `CacheCreationInputTokens` and `CacheReadInputTokens`. Both cache counts default to zero for older settlements.
- The Runner sends one settlement per durable command, so `Segment` is the command id. A paused-then-resumed turn settles once per command under the same `RunId`.
- Billing debits once per `IdempotencyToken`, so a resent settlement is not charged twice.

## Related documentation

- [Architecture](https://github.com/katasec/mission-control-language/blob/main/docs/design/architecture.md)
- [Security architecture](https://github.com/katasec/mission-control-language/blob/main/docs/design/security-architecture.md)
