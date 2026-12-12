---
name: fleet-release
description: Prepare or publish a Fleet Manager release, including the versioned Docker Hub Server and dashboard images, annotated Git tags, GitHub client archives, and Homebrew verification. Use for release work in the fleet-manager repository, not for deploying a live installation.
---

# Fleet release

Run from the Fleet Manager repository root. Read
`docs/technical-design/client-updates.md`, `deploy/homelab/README.md`,
`Dockerfile`, `dashboard/Dockerfile`, `.github/workflows/client-artifacts.yml` and
`.github/workflows/images.yml` before releasing. The project's GitHub repository
is `jcarcaboso/fleet-manager`. Its Docker Hub repository is `skorcius/fleet-manager`, which holds both images:
the Server as `skorcius/fleet-manager:VERSION` and the dashboard as
`skorcius/fleet-manager:dashboard-VERSION`. Do not publish to another repository
(an earlier `skorcius/fleet-manager-dashboard` repository is not used). Confirm
the destination before publishing from a fork or to another registry.

## Scope

Distinguish preparation from publication. Preparation can update versions,
release notes, and source branches, build and smoke-test the local images, and
stage workflow artifacts. It does not authorize pushing a release tag, which
publishes the images and the release. Publish only when the user requests
publication, pushing the release tag, or publishing the release images.

Publishing a release does not authorize deploying it. Do not modify a live
installation's `.env`, restart its services, regenerate its CA, or remove its
volumes.

The tag workflow (`client-artifacts.yml`) publishes the whole release. Its
`images` job calls `images.yml`, which builds both images from the tagged commit
with provenance and SBOM attestations, pushes them to Docker Hub, and signs each
pushed digest with cosign keyless (the workflow's GitHub OIDC identity; there is
no signing key). The GitHub release is created only after both images are pushed
and signed, and its notes and its `fleet-images.txt` asset give the
digest-pinned references. Do not push release images by hand: a hand-pushed image
carries no signature from the workflow.

Pushing to Docker Hub logs in as `skorcius` with the secret `DOCKERHUB_TOKEN`
(a Docker Hub access token with write access to `skorcius/fleet-manager`) in
the `docker-hub` environment, which only `v*` tags may use; it must not be a
repository secret, which any branch's workflow could read. The account name is
deliberately not a secret: GitHub masks secret values in job outputs and drops
an output that holds one, which left the 0.16.0 release's image references
empty. Before tagging, check that `DOCKERHUB_TOKEN` is listed by
`gh secret list --env docker-hub` (it never shows values) and ask the user to
add it if missing; never handle the token yourself. Without it the `images` job
fails with a message naming it, and no GitHub release is created. Once the user
has added it, re-run the failed jobs of the same run; do not move the tag.

The dashboard is its own Vue application in `dashboard/`, built by
`dashboard/Dockerfile` into an unprivileged nginx image. The Server serves no
dashboard files (only `/enroll` pages) and redirects `/dashboard` to the
dashboard address. The two images are released together, with the same version
and source commit, and both are Linux amd64.

A release therefore has five parts that share one version and one source commit,
all published by the tag workflow: the signed Server image, the signed dashboard
image, the Agent and `fleet` archives, the signed Agent release manifest, and the
Homebrew formulas. Digest pins in the documentation follow in a separate pull
request after the release, because the digests exist only once the workflow has
pushed the images.

The tag workflow signs `fleet-agent-release.json` in the `release-signing`
environment with the `AGENT_RELEASE_SIGNING_KEY` secret, and checks the signature
against the public keys in `clients/bins/fleet-agent/release-keys/`. Before
tagging, confirm that at least one `*.pem` key is committed there and ask the
user to confirm the environment secret exists; you cannot read it. Without both,
the `sign` job fails and nothing is published. Also ask the user to confirm that
`release-signing` has required reviewers and that a tag ruleset restricts who
can create `v*` tags, as the key guide requires; do not tag while either is
missing. The `on-master` job refuses a tag whose commit is not on `master`
before `sign` runs, but the workflow comes from the tagged commit, so only the
reviewers and the ruleset stop an edited workflow. When the `sign` job waits for
approval, tell the user and do not approve it yourself. Never create, print, or handle the
private key yourself; the
[release key guide](../../../clients/bins/fleet-agent/release-keys/README.md)
tells the user how.

The same public keys are compiled into the Agent and embedded in the Server
image (`Fleet:AgentReleases:PublicKeys` overrides them). From 0.12.0, Operators
update Agents from the Server: the Server mirrors the signed release of its own
version from the GitHub release, and Agents verify it with their embedded keys.
So the key committed before the source is prepared is what every later update of
that release's Agents trusts. A release prepared without a committed key builds a
Server and Agents that refuse every self-update; say so in its notes. Never
replace a committed key in a patch release without the rotation steps of the
key guide.

## Prepare the source

1. Fetch `origin/master` and tags; inspect GitHub releases and registry tags.
   Do not assume an earlier prepared version was published. Confirm the intended
   version with repository state and the user's request.
2. Keep the version consistent in `Directory.Build.props`, `Dockerfile`,
   `clients/Cargo.toml`, `clients/crates/fleet-reconcile/Cargo.toml`, and local
   package entries in `clients/Cargo.lock`. Regenerate the lockfile with Cargo,
   without updating unrelated dependencies.
   `dashboard/package.json` (and the root `version` fields of its lockfile) and
   the `org.opencontainers.image.version` labels of both Dockerfiles use the same
   version. The tag workflow's version check fails a tag that differs from
   `Directory.Build.props`, the Cargo manifests under `clients/`,
   `dashboard/package.json` or either Dockerfile label. It does not read the
   lockfiles: the `--locked` Cargo builds fail on a stale `clients/Cargo.lock`,
   and `dashboard/package-lock.json` is yours to check.
3. Add `docs/releases/VERSION.md` and its README link. For publication, update
   the Server image pins (`skorcius/fleet-manager:VERSION`) and the dashboard
   image pins (`skorcius/fleet-manager:dashboard-VERSION`) in README, the CLIProxy
   operations guide, and `deploy/homelab/{README.md,compose.yaml,setup.py,.env.example}`.
   These are tag pins; the digests are added after the release (see
   [Pin the digests](#pin-the-digests)). Leave Homebrew formulas
   to the release workflow; never invent archive checksums.
4. Run the checks in `CONTRIBUTING.md`. When the release changes the Agent
   updater, the Server's release mirror, the Agent routes or the service
   definition, also run `scripts/smoke-agent-update.sh`: it updates a real Agent
   through a real Server under `systemd --user`, including a crash-loop rollback,
   with a throwaway key. Merge through a PR after CI passes.
   Register every PR with T3 Code when its PR-linking tools are available.
5. Select the exact tested `master` commit as `SHA`. Use a clean checkout or a
   disposable detached worktree at that commit for release builds. All image,
   tag, and archive provenance must refer to that same commit.

## Breaking and minor releases

A release that changes behaviour operators or scripts depend on needs more than
a version bump. Treat a change as breaking when it alters a `fleet` command's
flags, output or exit codes, removes or reshapes an Operator API or dashboard
route or address, tightens a limit, adds a database migration, or changes what an older
Agent or Server can accept. Use a minor version while the project is below 1.0.

For a breaking release, before publishing:

1. List the breaking changes by reading the merged PRs and
   `git diff vX.Y.Z..origin/master` for `clients/bins/fleet/`,
   `server/Fleet.Server/Transport/`, `server/Fleet.Server/Http/`, `server/Fleet.Server/Dashboard/`,
   `server/Fleet.Server/Persistence/Migrations/`, `dashboard/`, `deploy/homelab/`,
   `contracts/` and `docs/technical-design/operator-*.md`. Do not rely on PR titles.
   Removing the Server-served dashboard (a new container, a new published port, a
   redirect from `/dashboard`, and the same-site rule) is an example: it needs an
   Upgrade section covering the new image and service, the port to open, the
   `FLEET_DASHBOARD_*` settings, what old bookmarks do, and the Server and
   dashboard being upgraded together. The dashboard also has its own certificate
   and volume, so existing installations must run `python3 setup.py
   --add-dashboard` before `docker compose up` (the `configure` step stops
   without `dashboard.pem`); say so, and that IPv6-literal addresses are not
   supported by the dashboard.
2. In `docs/releases/VERSION.md`, add a **Breaking changes** section and an
   **Upgrade** section. Give the upgrade order (Server first when Agents tolerate
   an older Server, otherwise Agents first, as in 0.8.1), the migrations and
   whether they run concurrently or lock tables, the backup command from
   `docs/technical-design/backup-restore.md`, and what an older Agent or Server
   shows after a partial upgrade. State what was not verified, such as macOS code
   that CI only compiles.
3. Confirm every PR the release depends on reached `origin/master`. A PR whose
   base branch was already merged lands in that old branch, not `master`; check
   with `git merge-base --is-ancestor <pr-head> origin/master` and open a PR to
   `master` if it is not an ancestor.
4. Update documentation that names removed or renamed UI, commands or routes.
   Search for their labels and paths.
5. Run the checks in `CONTRIBUTING.md` and the image smoke tests below with
   `scripts/smoke-https.py` and `scripts/smoke-dashboard.py`. Also sign in once
   in a browser at the smoke-test dashboard address with the temporary Operator
   token, because the scripts do not render the application.
6. Check compatibility on the same smoke-test Server instead of trusting the
   notes. Build the previous release's Agent from its tag in a scratch directory
   (`git archive vX.Y.Z clients | tar -x -C DIR`, then `cargo build --locked -p
   fleet-agent` with its own `CARGO_TARGET_DIR`), enroll it with a temporary
   alias and run `run --once`; it must poll without errors and show as fresh.
   Then enroll and run the new Agent, and confirm `fleet nodes show` returns the
   machine details and disk usage it reports and `fleet doctor` works. Remove
   the temporary Compose project, volumes, image and scratch directories.
7. Ask for review of the Breaking changes section from someone who runs the
   installation before tagging.

Version 0.9.0 is the first release with this process. Its breaking changes are
the `fleet --yes` gate, JSON errors and exit codes, `{code,message}` Operator
API errors and the 1 to 100 `limit`, the removed `GET /dashboard/api/diagnostics`
route and the rebuilt dashboard, with six migrations. The Server image,
`fleet`, `fleet-agent` and the Server-served dashboard all shipped as 0.9.0.
Starting with 0.10.0 the dashboard is a separate image.

## Smoke-test the images before the Git tag

The current supported images are Linux amd64 on Docker Hub. Do not add
architectures, registries, or a mutable `latest` tag without a request.

The tag workflow builds the published images itself. Before tagging, build the
same commit locally under local tags (never the release names) and smoke-test
them:

```sh
VERSION=X.Y.Z
SHA=$(git rev-parse HEAD)
SERVER_IMAGE="fleet-manager:$VERSION-local"
DASHBOARD_IMAGE="fleet-manager:dashboard-$VERSION-local"
docker build --platform linux/amd64 \
  --label "org.opencontainers.image.revision=$SHA" -t "$SERVER_IMAGE" .
docker build --platform linux/amd64 -f dashboard/Dockerfile \
  --label "org.opencontainers.image.revision=$SHA" -t "$DASHBOARD_IMAGE" .
for image in "$SERVER_IMAGE" "$DASHBOARD_IMAGE"; do
  docker image inspect "$image" \
    --format '{{.Os}}/{{.Architecture}} {{json .Config.Labels}}'
done
```

Check that both images are Linux amd64, each version label equals `VERSION`, and
each revision label equals `SHA`. Build from the tested commit: the dashboard
image builds `dashboard/` from the same checkout, with `npm ci` against the
locked dependencies.

Smoke-test the local images together:

1. Run `scripts/smoke-dashboard-image.sh "$DASHBOARD_IMAGE"`. It starts the
   dashboard image read-only, as UID 1655 with no capabilities, a throwaway CA
   and a volume holding only `dashboard.pem`, `dashboard.key` and `ca.pem`, and
   checks `config.json`, the headers (error pages included), route fallback, 404,
   405, 414, TLS, the access log, the missing-certificate message and the
   fail-fast `FLEET_API_ORIGIN` checks (IPv6 literals among them).
2. Use an isolated Compose project, disposable PostgreSQL and runtime volumes,
   and credentials generated by `deploy/homelab/setup.py --directory TEMP_DIR
   --host localhost --port SERVER_PORT --dashboard-port DASHBOARD_PORT` with
   unused loopback ports. Set `FLEET_IMAGE` and `FLEET_DASHBOARD_IMAGE` in the
   temporary `.env` to the local images, `docker compose up -d --wait --pull never`
   (the Server waits for migrations and readiness; the dashboard waits for the
   Server), and confirm
   that `docker compose ps` shows `server` and `dashboard` healthy. The base
   `compose.yaml` never builds; the images come from the `docker build` commands
   above. To build the dashboard through Compose instead, add
   `-f compose.build.yaml` from `deploy/homelab/` in the checkout. Also run
   `setup.py --add-dashboard` once against a copy of the previous release's
   directory and bring that up. With `docker exec` into the dashboard container
   (read-only checks, no file contents) confirm it runs as UID 1655 and cannot
   read `/run/fleet` or the CA key.
3. With the temporary `operator.env` loaded, run `scripts/smoke-https.py` with
   `FLEET_CA_CERT`, then `scripts/smoke-dashboard.py` with `FLEET_CA_CERT` and
   `FLEET_DASHBOARD_URL` set to the temporary dashboard origin. The second script
   checks the dashboard origin over HTTPS (index, `config.json`, headers, route
   fallback, assets), that the Server's `GET /dashboard` redirects to that origin,
   CORS for it and not for another origin, and an Operator-token sign-in with a
   cookie jar.
4. Open the dashboard address in a browser (or scripted headless Chrome), sign in
   with the temporary Operator token and visit each page, watching the console
   for errors and content security policy violations.

Clean up the temporary Compose project, its volumes and the local test images.
Report both image IDs and labels before asking to tag.

Check that `skorcius/fleet-manager:VERSION` and `:dashboard-VERSION` do not exist
yet (`docker buildx imagetools inspect` answers `not found`). The workflow never
overwrites a published version: it stops when a version image exists with
another revision, and reuses one built from the tagged commit (a re-run after a
partial failure).

## Tag, wait, and verify

Only after the smoke tests pass, the Docker Hub secrets are in place, and the
user asked for publication:

```sh
git tag -a "v$VERSION" "$SHA" -m "Fleet Manager $VERSION"
git push origin "refs/tags/v$VERSION"
```

If the tag already exists, check its peeled commit and resume the existing
workflow instead of moving or recreating it. Never force-push release tags.

Watch the tag-triggered `client-artifacts.yml` run. Its `images` job pushes and
signs both images; its summary lists the pushed references as
`skorcius/fleet-manager:VERSION@sha256:...`. The run then signs the Agent release
manifest, creates the GitHub release and uploads eight archives plus eight adjacent
checksums, `fleet-agent-release.json` and its `.sig`, and `fleet-images.txt`
(the two digest-pinned image references, also at the end of the release notes),
tests generated Homebrew
formulas on Linux amd64 and ARM64 and both macOS architectures, then updates the
formulas on `master`.
Do not create a competing GitHub release or draft before that workflow.

Between the image push and the GitHub release, a Server of the new version
answers Agent update requests with `agent_release_unavailable`, because the
release it mirrors does not exist yet. That is expected; it clears without a
restart about a minute after the release is published.

Verify the release assets, their checksums and `BUILD.json` provenance, the
manifest signature (`openssl pkeyutl -verify -rawin -pubin -inkey KEY.pem -in
fleet-agent-release.json -sigfile fleet-agent-release.json.sig`) and that its
digests match the binaries in the archives, and both
formula versions. Verify each published image by digest: its signature, and
that it is Linux amd64 with the version and revision labels of the release.

```sh
gh release download "v$VERSION" --pattern fleet-images.txt --clobber
while read -r ref; do
  cosign verify "$ref" \
    --certificate-identity-regexp '^https://github\.com/jcarcaboso/fleet-manager/\.github/workflows/images\.yml@refs/tags/v' \
    --certificate-oidc-issuer https://token.actions.githubusercontent.com \
    --certificate-github-workflow-ref "refs/tags/v$VERSION" > /dev/null && echo "$ref: signature verified"
  docker buildx imagetools inspect "$ref" --format '{{json .Image}}' \
    | jq -r '"\(.os)/\(.architecture) \(.config.Labels)"'
done < fleet-images.txt
```

`cosign verify` must succeed for both; a missing or mismatched signature means
the image did not come from the release workflow at that tag. The same commands
are what Operators use; `docker buildx imagetools inspect REF --format '{{json
.Provenance}}'` and `'{{json .SBOM}}'` show the build attestations.

When the previous release can update itself (0.12.0 or later), also check a
self-update on a disposable stack running the published Server image: enroll the
previous release's Agent, run `fleet-agent service install` in a container with a
`systemd --user` manager, run `fleet nodes update <alias>`, and confirm that
`fleet nodes show` reports `agentUpdate.state` `succeeded` and the new version.
The Server mirrors the real release here, so this is the only check that the
published key, manifest and archives work together. Report it as not verified
when it was skipped. Pull updated `master` only
when the local worktree is clean. Report the tag, source SHA, both image references
and digests, GitHub release, and any unfinished verification separately.

Stop on source, test, smoke, or authentication failures. For an identified
transient upload or infrastructure failure, retry only the failed job once.
A failed `images` job leaves no GitHub release; after fixing the cause (for
example, the user adding the Docker Hub secrets), re-run the failed jobs.
After an uncertain tag or image push, read remote state before retrying the
same operation. Do not restart publication with a replacement version or
change deployment state merely to make a release pass. Do not push the images by
hand to work around a failing workflow.

## Pin the digests

After the release is verified, open a pull request that pins the documented and
homelab images by digest, using the references from `fleet-images.txt`:

```sh
SERVER_REF=$(sed -n 1p fleet-images.txt)
DASHBOARD_REF=$(sed -n 2p fleet-images.txt)
V=$(printf '%s' "$VERSION" | sed 's/\./\\./g')
sed -i \
  -e "s|skorcius/fleet-manager:dashboard-$V\(@sha256:[0-9a-f]\{64\}\)\{0,1\}|$DASHBOARD_REF|g" \
  -e "s|skorcius/fleet-manager:$V\(@sha256:[0-9a-f]\{64\}\)\{0,1\}|$SERVER_REF|g" \
  README.md docs/technical-design/cliproxy-operations.md \
  deploy/homelab/README.md deploy/homelab/compose.yaml deploy/homelab/setup.py \
  deploy/homelab/.env.example
git diff
```

Check the diff: every pin of this version, and only those, now reads
`skorcius/fleet-manager:VERSION@sha256:...` or
`skorcius/fleet-manager:dashboard-VERSION@sha256:...`. Docker pulls by the digest
and ignores the tag, so a moved tag cannot change what an installation runs.
Run `python3 scripts/check-doc-links.py`, then open the pull request; it changes
no code and needs no new release.
