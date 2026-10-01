# forge-runner

Stateless hosted mission execution for Forge. One image serves two thin entry points into the
same engine: HTTP `/run` and, when a mission-command listen credential is configured, the durable
conversation queue consumer (formerly the Conversation Worker).

This repository owns the runner host, its versioned transport contract, focused tests, the runner
image build, and the eight fallback missions baked into that image. It consumes the published
`Katasec.Forge.Mcl.*` packages (`Katasec.Forge.Mcl.Core` 0.1.3, `ChatClients` 0.1.2, and `Serve`,
`MissionRegistry`, `Scout` 0.1.0) rather than source projects from the former monorepo.

Consumers (Billing, ForgeAPI, ForgeUI, Rooms tests) reference the published
`Katasec.Forge.Runner.Contracts` / `Katasec.Forge.Runner` packages; no repository source-links to
this checkout. See [the extraction record](docs/extraction.md).
