# Runner extraction

## Scope

The stateless mission-execution host, its transport contract, focused tests, baked fallback
missions, and container build pipeline are now owned by this repository. This advances the Runner's purpose:
provider-backed mission compute and mission loading are isolated from presentation, account state,
Rooms state, durable conversations, and local capability execution.

`mission-control-language` no longer contains duplicate Runner source, tests, fallback missions,
Dockerfile, or image workflow. Consumers reference the published packages: in forge-platform,
ForgeAPI, Billing, and the Billing service use `Katasec.Forge.Runner.Contracts`; in forge-rooms,
ForgeUI uses `Katasec.Forge.Runner.Contracts` and the Rooms tests use `Katasec.Forge.Runner` and
`Katasec.Forge.Runner.Contracts`.

## Locked boundary

`ForgeMission.Runner` and `ForgeMission.Runner.Contracts` are owned here. Runner is a Tier-2
internal execution service. It holds no Tier-3 datastore (the enrichment cache was removed in
Phase 52.1); it never receives Rooms or billing-database credentials. Caller identity, membership, platform keys, and
ledger decisions remain outside this repository. Cross-context communication is through the
versioned Runner Contracts package and HTTP, never through a shared datastore.

The eight baked missions are Runner fallback content, not a general mission catalog. The runner
image owns `vanilla`, `hallucination-guard`, `assistant`, `claude`, `grok`, `websearch`, `ocr`, and
`summarize` because its selection policy resolves those directories when their OCI source is absent
or unavailable. No other monorepo mission moves in this cut.

## Package decisions

`ForgeMission.Runner.Contracts` is `Katasec.Forge.Runner.Contracts` and the host is
`Katasec.Forge.Runner`. Their GitHub Actions package workflow builds, tests, packs, uploads the two
`.nupkg` artifacts, and publishes them to GitHub Packages on a `forge-runner-v*` tag or a versioned
manual run. Their public namespaces stay unchanged. The host references the local Contracts project
and its tests reference the host locally.

## Acceptance

The initial cut is done when the isolated solution restores, builds with warnings as errors, passes
its focused tests, and packs the Contracts package. The container check builds the same source from
the repository root using private-feed credentials supplied as a BuildKit secret.

For runtime acceptance, the normal image configuration is `MissionDir=/app/missions`, with both
`MissionRef` and `MissionFile` absent. Starting that image must expose `GET /health` at port 8080
and use its baked mission directories or their OCI fallback policy. Any provider-key configuration
used to load a mission is runtime-only and is not baked into the image.

The image workflow builds in CI: forge-infra `150-ci` federates the CI identity to this repository
(credential `gh-runner-image`), and as of 2026-10-01 the CI-built `forge-runner:0.19.0` is the image running in dev. The
separate infrastructure repository remains the deployment owner.
