# Agent release keys

Each `*.pem` file here is an Ed25519 public key that signs Agent releases. The
tag workflow refuses to publish a release whose manifest does not verify with
one of these keys. Self-updating Agents will embed the same keys and run only
binaries listed in a manifest signed by one of them.

Keep at most two keys: the current one and, during a rotation, the next one.

## Create the signing key

Run this once, offline, on a trusted machine:

```sh
openssl genpkey -algorithm ed25519 -out fleet-agent-release.key
openssl pkey -in fleet-agent-release.key -pubout \
  -out clients/bins/fleet-agent/release-keys/release-2026.pem
```

1. In the GitHub repository settings, create the environment
   `release-signing`. Limit its deployment tags to `v*` and add the release
   maintainers as required reviewers. With more than one maintainer, also turn
   on "Prevent self-review". Reviewers are required, not optional: the `sign`
   job runs the workflow file from the tagged commit, so without them anyone who
   can push a `v*` tag could run edited workflow code with the key. Before
   approving, check that the run's commit is on `master`.
2. Add a tag ruleset for `refs/tags/v*` that restricts creation, update and
   deletion to the release maintainers. The workflow's `on-master` job refuses
   a tag whose commit is not on `master`, but a tagged commit can edit the
   workflow and drop that check, so the ruleset and the reviewers are the
   actual controls.
3. Add the whole content of `fleet-agent-release.key`, including the `BEGIN` and
   `END` lines, as the environment secret `AGENT_RELEASE_SIGNING_KEY`.
4. Commit the public key file through a pull request.
5. Store `fleet-agent-release.key` offline (for example in a password manager)
   and delete the working copy. Anyone with it can sign Agent binaries.

## Rotate the key

1. Create a new key pair as above with a new file name and commit the public
   key next to the old one.
2. Release once while still signing with the old key. Agents on this release
   trust both keys.
3. Replace `AGENT_RELEASE_SIGNING_KEY` with the new private key and release
   again. This release is signed with the new key; its Agents still trust both.
4. Remove the old public key through a pull request, and release again. Do this
   only after step 3's release is out: the `real-stack` CI job verifies the
   latest release with the committed keys, so removing the old key while the
   latest release is still signed with it fails that job.

Agents that skip the middle release do not trust the new key and need one
manual upgrade. After a leaked key, rotate immediately; Agents that still trust
the leaked key must be upgraded by hand.
