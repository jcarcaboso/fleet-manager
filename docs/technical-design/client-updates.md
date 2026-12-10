# Client installation and updates

The Operator CLI and Node Agent are independent executables. Updating either
binary preserves enrollment, certificates, receipts, and cached state. Updating
Skills remains the Agent's normal source-driven reconciliation loop.

## Delivery choices

Use versioned binary archives for homelab machines. They avoid a Rust toolchain
on every Node and give all Nodes the same tested build. Use Cargo from Git for
development or when a matching binary is unavailable. The project is not
published to crates.io, so plain `cargo install fleet-agent` is not the project's
installation command.

Homebrew installs the same release archives on Linux and macOS for amd64 and
ARM64. The repository is its own tap, so a separate tap repository is not required.

[Cargo supports Git sources, tag selection, locked dependencies, and forced
reinstallation](https://doc.rust-lang.org/cargo/commands/cargo-install.html).
Pin a tested release tag rather than following the latest branch for unattended
installs.

The [CLI installation guide](cli-installation.md) contains Cargo and PATH
commands. The [Agent guide](../../deploy/agent/README.md) covers service commands.

## Manual rollout

1. Build one revision and verify its test results and archive checksums.
2. Run `scripts/smoke-agent-service.sh` when the release changes the service
   command or the install layout. It checks install, upgrade, rollback and
   uninstall under a real `systemd --user` in a container. The macOS launchd
   branch still needs a Mac.
3. Update one Node first. Preserve its private Agent state directory.
4. For Agents from 0.12.0 that run from `fleet-agent service install`, run
   `fleet nodes update <node>` and follow `agentUpdate` in `fleet nodes show`
   (see Agent self-update below). Otherwise get the new executable
   (`brew upgrade fleet-agent`, a release archive or Cargo) and run
   `fleet-agent service install` with it. The command copies it
   to `<state-dir>/versions/<version>/`, switches the `current` link the service
   runs, and restarts the service. Verify the version and successful
   contact/sync. Agents up to 0.11.0 have no managed copy: stop the service,
   install the new executable at the same absolute path, and restart it.
5. Update the remaining Nodes. The previous version stays installed;
   `fleet-agent update rollback` switches back to it. State migrations must
   explicitly document rollback compatibility.
   Attempt failure detail lives in its own file, `pending-detail.json`, and adds
   nothing to `run.json`, so an older Agent reads the run state unchanged and
   ignores the file.

For the Operator CLI, replace the binary and check `fleet --version`. For a Cargo
installation, rebuild with the chosen `--tag` plus `--locked --force`, then
restart the Agent service. If installation moves the executable to a different
path, reinstall the service definition so it references that path.

From 0.12.0, Agents installed with `fleet-agent service install` can also be
updated from the Server, described next. A checksum next to an archive detects
corruption but does not replace release signing.

## Agent self-update

An Operator starts an update; nothing updates on its own. The target is always
the Server's own version, so upgrade the Server first.

1. **Request.** Update Agent in the dashboard, or `fleet nodes update <node>`
   (also several Nodes, or `--all-outdated`). The Server refuses revoked Nodes,
   Agents that already run its version and Agents that did not announce the
   `agent-update` capability (0.11 and earlier).
2. **Mirror.** On the first request for its version, the Server downloads
   `fleet-agent-release.json`, its signature and the archives listed in the manifest from
   `Fleet:AgentReleases:BaseUrl` (default: this repository's GitHub releases),
   verifies the signature with the trusted keys before it downloads any archive,
   extracts each `fleet-agent`, checks its digest and size against the manifest,
   and keeps only the verified files in `Fleet:AgentReleases:CacheDirectory`
   (default `/var/lib/fleet/agent-releases`, a tmpfs in the homelab Compose file,
   so a restart empties it and the next request mirrors again). It follows no
   redirect except GitHub's release-asset redirect. Until the GitHub release
   exists, which is the normal state between pushing the images and pushing the
   tag, requests fail with `agent_release_unavailable`.
3. **Update.** The Agent picks up the request on its next poll, downloads the
   manifest, signature and its binary from the Server, verifies them with the
   keys compiled into it, runs `<new> --version`, switches `current` and exits
   with code 75. The service manager starts the new version. The new version
   reports success after its first successful poll; after more than three starts
   or ten minutes without one it switches back, and the previous version
   reports the failure. The [Agent guide](../../deploy/agent/README.md#updates-from-the-server)
   has the details.
4. **Follow.** `fleet nodes show <node>` and the dashboard show `agentUpdate`
   (`requested`, `downloading`, `restarting`, then `succeeded` or `failed` with
   an error code). A failed update raises `agent_update_failed`; `fleet explain
   <code>` says what to do. `fleet nodes update --cancel <node>` withdraws a
   request the Agent has not picked up.

Server settings, under `Fleet:AgentReleases`:

| Setting | Default | Meaning |
|---|---|---|
| `BaseUrl` | `https://github.com/jcarcaboso/fleet-manager/releases/download` | Releases are read from `{BaseUrl}/v{version}/{file}`. HTTPS only. |
| `CacheDirectory` | `/var/lib/fleet/agent-releases` | Verified releases, one `v{version}` directory each. |
| `PublicKeys` | the keys in `clients/bins/fleet-agent/release-keys/`, embedded in the Server | At most two PEM Ed25519 public keys. Set them only to test with another key. |
| `DownloadTimeoutSeconds` | `300` | Time limit of one mirror run. |

For a Server without internet access, place the release files
(`fleet-agent-release.json`, `fleet-agent-release.json.sig` and the
`fleet-agent-*.tar.gz` archives listed in the manifest) in `<CacheDirectory>/v<version>/`, on a
persistent volume, before the first request. The Server verifies them exactly
like downloaded files and keeps the archives.

A Server or Agent built without a committed public key refuses every update
(`agent_release_unavailable` on the Server, `agent_update_untrusted` on the
Agent), so self-update starts working with the first release that embeds the
key. `scripts/smoke-agent-update.sh` runs a complete update and a crash-loop
rollback under `systemd --user` with a throwaway key; run it when a release
changes the updater, the Server mirror or the service definition.

## Release signing

Every tagged release also publishes `fleet-agent-release.json` and its Ed25519
signature `fleet-agent-release.json.sig`. The manifest names the release
version, the source commit, and the SHA-256 and size of the `fleet-agent`
executable inside each archive:

```json
{
  "schema": 1,
  "name": "fleet-agent",
  "version": "0.11.0",
  "gitCommit": "…",
  "binaries": [
    { "os": "linux", "arch": "amd64", "sha256": "…", "size": 9123456 }
  ]
}
```

The signature covers the exact manifest bytes. `scripts/sign-agent-release.py`
writes the manifest from the release archives after checking each archive
checksum, its `SHA256SUMS` and its `BUILD.json` version and clean commit. It
signs with OpenSSL and refuses a signature that no committed public key in
`clients/bins/fleet-agent/release-keys/` verifies.

The tag workflow's `sign` job runs in the `release-signing` environment, the
only place the private key `AGENT_RELEASE_SIGNING_KEY` is available. The job
fails, and no release is published, when the secret or a committed public key is
missing. Before it, the `on-master` job fails the run when the tagged commit is
not an ancestor of `master`; `sign` and `release` both depend on it. Because a
tagged commit carries its own copy of the workflow, the environment's required
reviewers and a `v*` tag ruleset are the controls that stop an unreviewed
release. Manual workflow runs sign with a throwaway key instead, so they test the
manifest without the real key. Creating and rotating the key is described in the
[release key guide](../../clients/bins/fleet-agent/release-keys/README.md).

## Build artifacts

The `Build and release client artifacts` GitHub Actions workflow prepares Linux
amd64 and ARM64 static archives and native macOS Apple silicon and Intel archives.
A manual run uploads temporary workflow artifacts for review. Pushing a semantic
version tag such as `v0.3.0` first checks that the tag matches every Cargo
package version, then creates a GitHub release containing all archives and their
adjacent SHA-256 files. Only the release job receives `contents: write` access.

After GitHub creates the release, a separate job verifies all eight downloaded
archives against their checksum files and generates `Formula/fleet.rb` and
`Formula/fleet-agent.rb`. Native Linux and macOS jobs install and run the tests
from both generated formulas on amd64 and ARM64. After those tests pass, the
publishing job checks out the current `master`, refuses to replace a newer formula, and uses a
normal push so a concurrent branch update stops the job instead of being
overwritten. The publishing job needs `contents: write`; branch rules must allow
GitHub Actions to make this formula-only commit.

Linux uses `scripts/build-cli.sh`. macOS uses a native locked release build and
`scripts/package-native-clients.py`; each archive contains a build commit
record and checksums. The workflow selects the documented
[GitHub macOS runner architectures](https://docs.github.com/en/actions/reference/runners/github-hosted-runners).

macOS artifacts still need installation and login-startup testing on physical
Macs. Signing and notarization are future release work. Cargo and native builds
remain available in the meantime.

## Release procedure

The [Fleet release skill](../../.agents/skills/fleet-release/SKILL.md) covers
preparation, image smoke tests, tagging, final verification and digest pins.
Preparing a release does not publish it; publishing does not deploy it.

1. Choose a new version and set it in `Directory.Build.props`, the version
   labels of `Dockerfile` and `dashboard/Dockerfile`, `dashboard/package.json`
   and its lockfile, `clients/Cargo.toml`, and
   `clients/crates/fleet-reconcile/Cargo.toml`. Regenerate the local package
   versions in `clients/Cargo.lock` and add `docs/releases/VERSION.md`.
2. For publication, update the documented and homelab default image pins (Server
   and dashboard) to the same version. Merge these changes after CI passes and record the exact tested
   commit. Run the artifact workflow manually if the archives need hands-on testing.
3. From a clean checkout of that commit, build the Server (`Dockerfile`) and
   dashboard (`dashboard/Dockerfile`) images for `linux/amd64` under local tags
   and smoke-test them together with disposable Compose configuration and volumes
   (`scripts/smoke-dashboard-image.sh`, `scripts/smoke-https.py` and
   `scripts/smoke-dashboard.py`).
4. Create and push an annotated `vMAJOR.MINOR.PATCH` tag on the same tested
   commit. Never move a published tag.
5. Wait for the tag workflow. Its `images` job (`images.yml`) builds
   `skorcius/fleet-manager:MAJOR.MINOR.PATCH` and
   `skorcius/fleet-manager:dashboard-MAJOR.MINOR.PATCH` for `linux/amd64` from the
   tagged commit with provenance and SBOM attestations, pushes them to Docker Hub
   (secrets `DOCKERHUB_USERNAME` and `DOCKERHUB_TOKEN` of the `docker-hub`
   environment, which only `v*` tags may use) and signs each
   digest with cosign keyless; it never overwrites a version image built from
   another commit. The workflow publishes the GitHub release only after the images
   are signed and all Linux and macOS build, lint, and test jobs pass and the Agent
   release manifest is signed. It then updates the formulas from the published
   archive checksums.
6. Check that the release has all eight archives and eight adjacent checksum files,
   `fleet-agent-release.json` and a signature that verifies with a committed key,
   and `fleet-images.txt`, that both formulas name the release version, and that
   archive provenance matches the tagged commit. Verify downloaded checksums, and
   the cosign signature and labels of both published images by digest.
   Report partial failures rather than calling the release complete. Then pin the
   documented and homelab images by digest in a follow-up pull request.
7. Deploy through the staged rollout above only when a rollout is requested.

Every install method runs the Agent through `fleet-agent service install`,
which runs a copy in the state directory, so the original executable can move
or be removed after an upgrade. Releases up to 0.11.0 put a `brew services`
definition in the formula; a newer `fleet-agent service install` stops and
replaces it. Never run both service definitions at once.

Do not reuse or move a published release tag. Make a new patch release for a
corrected build so Cargo installs and downloaded assets continue to identify one
source revision.
