# forge-runner

Stateless hosted mission execution for Forge. One image serves two thin entry points into the
same engine: HTTP `/run` and, when a mission-command listen credential is configured, the durable
conversation queue consumer (formerly the Conversation Worker).

This repository owns the runner host, its versioned transport contract, focused tests, the runner
image build, and the eight fallback missions baked into that image. It consumes the published
`Katasec.Forge.Mcl.*` packages (`Katasec.Forge.Mcl.Core` 0.1.4, `ChatClients` 0.1.2, and `Serve`,
`MissionRegistry`, `Scout` 0.1.0) rather than source projects from the former monorepo.

Consumers (Billing, ForgeAPI, ForgeUI, Rooms tests) reference the published
`Katasec.Forge.Runner.Contracts` / `Katasec.Forge.Runner` packages; no repository source-links to
this checkout. See [the extraction record](docs/extraction.md).

The normal image starts `/usr/bin/tini -- dotnet ForgeMission.Runner.dll`. Distribution tini
owns PID1, direct-child signal/exit forwarding and orphan reaping; .NET owns its direct execution
children. A missing init fails startup, with no bare-dotnet fallback. This changes process hosting,
not execution permissions, provider credentials or durable conversation ownership.

The existing `forge-runner image` workflow verifies the actual Dockerfile on native amd64 and
arm64 PR hosts without pushing images or authenticating to Azure. It builds/tests the normal
Runner solution, then runs `python3 scripts/verify-process-hosting.py <image> <evidence-directory>`.
The probe checks the normal entrypoint, actual tini/.NET topology, health, SIGTERM/graceful exit,
orphan reaping/sentinel absence, controlled exit propagation and missing-init startup failure.
Logs and image/source identity are retained as workflow artifacts. The test script is outside
the runtime payload.

Publication runs only after both architecture checks, from merged-main dispatch or a tag whose
source belongs to main. An image-only release uses `forge-runner-image.yml` dispatch on `main`
with an unused version; creating a `forge-runner-v*` tag also requests unrelated NuGet publication.
The normal job publishes both architectures to ACR and GHCR, retaining index/platform digest
evidence. Deployment image selection and Make/what-if remain owned by forge-infra; container
checks do not replace installed-default hosted Chat acceptance.
