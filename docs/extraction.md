# Runner extraction — first cut

## Scope

Move the stateless mission-execution host, its transport contract, focused tests, baked fallback
missions, and container build pipeline into this repository. This advances the Runner's purpose:
provider-backed mission compute and mission loading are isolated from presentation, account state,
Rooms state, durable conversations, and local capability execution.

The cut does not remove Runner source from `mission-control-language` or migrate Rooms/ForgeUI
consumers. Those consumers remain on their current source references until the contracts package is
published and their integration test boundary is redesigned.

## Locked boundary

`ForgeMission.Runner` and `ForgeMission.Runner.Contracts` are owned here. Runner is a Tier-2
internal execution service. Its only Tier-3 state is the runner-owned enrichment cache; it never
receives Rooms or billing-database credentials. Caller identity, membership, platform keys, and
ledger decisions remain outside this repository. Cross-context communication is through the
versioned Runner Contracts package and HTTP, never through a shared datastore.

The eight baked missions are Runner fallback content, not a general mission catalog. The runner
image owns `vanilla`, `hallucination-guard`, `assistant`, `claude`, `grok`, `websearch`, `ocr`, and
`summarize` because its selection policy resolves those directories when their OCI source is absent
or unavailable. No other monorepo mission moves in this cut.

## Package and cutover decisions

`ForgeMission.Runner.Contracts` becomes package-ready as `Katasec.Forge.Runner.Contracts` at
version `0.1.0`; its public namespace stays `ForgeMission.Runner.Contracts`. The host continues to
reference the local project and its tests continue to reference the host locally.

Before a consumer changes repositories, this repository must publish the contracts package and
prove a restore from the configured private feed. ForgeUI and Rooms then replace source project
references with that package. `ForgeMission.Rooms.Tests` currently depends on Runner internals; a
later Platform/Rooms integration task must replace that with a black-box HTTP runner fixture before
the monorepo Runner source is removed.

## Acceptance

The initial cut is done when the isolated solution restores, builds with warnings as errors, passes
its focused tests, and packs the Contracts package. The container check builds the same source from
the repository root using private-feed credentials supplied as a BuildKit secret.

For runtime acceptance, the normal image configuration is `MissionDir=/app/missions`, with both
`MissionRef` and `MissionFile` absent. Starting that image must expose `GET /health` at port 8080
and use its baked mission directories or their OCI fallback policy. Any provider-key configuration
used to load a mission is runtime-only and is not baked into the image.

The repository workflow is copied but cannot be enabled as production evidence until the Azure OIDC
federation and package-feed permission are changed from the monorepo repository subject to this
repository's subject. The separate infrastructure repository remains the deployment owner.
