# forge-runner

Stateless hosted mission execution for Forge. One image serves two thin entry points into the
same engine: HTTP `/run` and, when a mission-command listen credential is configured, the durable
conversation queue consumer (formerly the Conversation Worker).

This repository owns the runner host, its versioned transport contract, focused tests, the runner
image build, and the eight fallback missions baked into that image. It consumes the published
`Katasec.Forge.Mcl` 0.1.0 packages rather than source projects from the former monorepo.

The duplicate Runner source has been removed from `mission-control-language`. During the temporary
consumer cutover, its Billing, ForgeUI, API, and Rooms test projects source-link to this sibling
checkout at `~/progs/forge-runner`. See [the extraction record](docs/extraction.md).
