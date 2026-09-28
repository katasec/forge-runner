# Runner extraction — consumer cutover

## Scope

The stateless mission-execution host, its transport contract, focused tests, baked fallback
missions, and container build pipeline are now owned by this repository. This advances the Runner's purpose:
provider-backed mission compute and mission loading are isolated from presentation, account state,
Rooms state, durable conversations, and local capability execution.

`mission-control-language` no longer contains duplicate Runner source, tests, fallback missions,
Dockerfile, or image workflow. Its Billing, ForgeUI, API, and Rooms test consumers now reference
the local projects in this repository.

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

## Temporary cutover and package decisions

`ForgeMission.Runner.Contracts` is `Katasec.Forge.Runner.Contracts` and the host is
`Katasec.Forge.Runner`; both start at version `0.1.0`. Their GitHub Actions package workflow builds,
tests, packs, uploads the two `.nupkg` artifacts, and publishes them to GitHub Packages on a
`forge-runner-v*` tag or a versioned manual run. Their public namespaces stay unchanged. The host
continues to reference the local Contracts project and its tests continue to reference the host
locally.

The temporary local boundary requires both repositories to be direct children of `~/progs`: MCL
project files resolve `../../../forge-runner/src/...` from their own directories. A standalone MCL
checkout therefore fails project resolution. Docker builds from the MCL repository cannot resolve
the sibling paths either, because that directory is outside their Docker build context.

Remove this temporary boundary only after this repository publishes the Contracts package and a
consumer proves restore from the configured private feed. Billing, ForgeUI, and API must then
replace their sibling source links with package references. `ForgeMission.Rooms.Tests` must also
replace its internal Runner-host reference with a black-box HTTP runner fixture; only then can its
host project link be removed.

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
