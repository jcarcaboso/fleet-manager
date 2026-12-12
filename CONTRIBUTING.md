# Contributing

Fleet Manager is early POC work. The architecture documents under `docs/` and
the domain language in `CONTEXT.md` are the source of truth for terminology and
boundaries.

## Prerequisites

- .NET SDK `10.0.405` (the version in `global.json`)
- Rust with Cargo and rustfmt
- Node.js 24 with npm, for the dashboard in `dashboard/`
- Docker for Server integration tests that use PostgreSQL Testcontainers, and for
  `make dashboard-image`
- Python 3 for the documentation-link check

Restore dependencies with:

```sh
make restore
```

Before submitting a change, run:

```sh
make format
make check
make test
make docs-check
make security
```

The Rust equivalents use the locked dependency graph:
`cargo fmt --manifest-path clients/Cargo.toml --all -- --check`,
`cargo clippy --manifest-path clients/Cargo.toml --workspace --all-targets
--locked -- -D warnings`, and
`cargo test --manifest-path clients/Cargo.toml --workspace --locked`.

`make restore`, `make check`, `make test` and `make security` include the
dashboard (`npm ci`, `npm run typecheck` and `npm run build`, `npm test`,
`npm audit --omit=dev --audit-level=high`). To work on the dashboard alone,
use `npm run dev:mock` in `dashboard/`; it needs no Server. When you change
`dashboard/Dockerfile` or `dashboard/nginx/`, also run `make dashboard-image`,
which builds the image through `deploy/homelab/compose.build.yaml` and starts it
read-only as UID 1655 with a throwaway certificate authority and certificate.
When you change how certificates are issued, loaded or trusted, also run
`scripts/smoke-tls-renewal.sh` with images built from your tree and an Agent binary.
`deploy/homelab/compose.yaml` only pulls images; to build the dashboard in a
Compose project, add `-f compose.build.yaml` and a local `FLEET_DASHBOARD_IMAGE`
tag (never a published release name).

CI (`.github/workflows/ci.yml`) runs on pull requests and on pushes to master.
A push to any other branch starts no run, and a new commit on a pull request
cancels the run for the previous one.

CI also runs the dashboard's real-stack journeys (`dashboard/e2e/real`) on every
pull request and on master. The job builds the Server and dashboard images,
starts them with Compose and enrolls Agents built from the tree. It also
enrolls the Agent from the latest release and checks that it receives an
Assignment from the new Server and reports it. To run the same thing locally,
use Docker with Compose v2, Python 3, Cargo and Node.js 24. Run `npm ci` and
`npx playwright install chromium` in `dashboard/`, then:

```sh
scripts/e2e-stack.sh                    # the journeys; works without network access to GitHub
scripts/e2e-stack.sh --previous-agent   # as CI: also the latest released Agent (needs GitHub and a linux/amd64 host)
```

`scripts/e2e-stack.sh --help` lists the other options. `--keep` leaves the
stack running so you can debug it. `--previous-agent=v0.15.2` tests a
particular release. When you change the Agent protocol (`/agent/v1`), run it
with `--previous-agent` before you push.

Releases are published by the tag workflow (`.github/workflows/client-artifacts.yml`);
the [Fleet release skill](.agents/skills/fleet-release/SKILL.md) describes the
process. Pushing the Server and dashboard images to Docker Hub needs one secret
in the `docker-hub` environment (deployments limited to `v*` tags, not a
repository secret): `DOCKERHUB_TOKEN`, an access token of the `skorcius`
account. The account name is not a secret. Agent release
manifests are signed with `AGENT_RELEASE_SIGNING_KEY` in the `release-signing`
environment. Pull requests that change the image build or the release workflows
run `.github/workflows/images.yml` as a dry run, which pushes to a throwaway
registry on the runner and needs no secrets.

Keep HTTP, persistence, Git, YAML, and filesystem code behind their module
interfaces. Add tests at the owning interface and document public protocol
changes. Do not log credentials, enrollment tokens, complete Skill contents,
or arbitrary local paths.

Commit-message conventions and contribution attestation are pending a project
decision. Until then, reviewers will assess changes against the engineering
standards and architecture documents.
