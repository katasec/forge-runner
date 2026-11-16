# forge-runner

The Forge mission runner behind cloud `forge run`. It consumes mission commands from the Conversation Host's Service Bus
queue, runs each mission, publishes progress back to the Host, and settles every run segment to
Billing's settlement queue. It emits OpenTelemetry traces. Over HTTP it serves only `/health`.
Without a mission-command listen credential it runs no missions.

This repository owns the runner host, the `Katasec.Forge.Runner.Contracts` settlement contract,
focused tests and the runner image build. It consumes the published `Katasec.Forge.Mcl.*` packages
(`Core`, `ChatClients`) and `Katasec.Forge.Conversations.Contracts`. The only published package is
`Katasec.Forge.Runner.Contracts`; forge-platform Billing references it.

The runner is an internal execution service. It holds no datastore of its own and never receives
billing-database credentials. Caller identity, membership, platform keys and ledger decisions stay
outside this repository. It talks to other services through Service Bus queues and the Conversation
Host's internal HTTP body route, never through a shared datastore.

The image starts `/usr/bin/tini -- dotnet ForgeMission.Runner.dll`. tini runs as process 1: it
forwards signals to .NET and cleans up orphaned child processes. If tini is missing, the container
fails to start.

The existing `forge-runner image` workflow verifies the actual Dockerfile on native amd64 and
arm64 PR hosts without pushing images or authenticating to Azure. It builds/tests the normal
Runner solution, then runs `python3 scripts/verify-process-hosting.py <image> <evidence-directory>`.
The probe checks the normal entrypoint, actual tini/.NET topology, health, SIGTERM/graceful exit,
that orphaned processes are cleaned up, controlled exit propagation and missing-init startup failure.
Logs and image/source identity are retained as workflow artifacts. The test script is outside
the runtime payload.

Publication runs only after both architecture checks, from merged-main dispatch or a tag whose
source belongs to main. An image-only release uses `forge-runner-image.yml` dispatch on `main`
with an unused version; creating a `forge-runner-v*` tag also requests unrelated NuGet publication.
The normal job publishes both architectures to ACR, retaining index/platform digest
evidence. Deployment image selection stays with forge-infra. These container checks do not
replace a hosted end-to-end `forge run` check.
