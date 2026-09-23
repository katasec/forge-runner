# forge-runner

Stateless hosted mission execution for Forge.

This first extraction contains the runner host, its versioned transport contract, focused tests,
the runner image build, and the eight fallback missions baked into that image. It consumes the
published `Katasec.Forge.Mcl` 0.1.0 packages rather than source projects from the former monorepo.

The first cut intentionally does not remove the original source or migrate callers. In particular,
`ForgeMission.Rooms.Tests` currently project-references Runner and accesses Runner internals for a
tool-loop test. That test must become a black-box HTTP integration fixture before the monorepo
Runner source can be removed. See [the extraction record](docs/extraction.md).
