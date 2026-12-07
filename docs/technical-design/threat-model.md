# Server and CLI POC threat model

The installation has one Workspace on a private network, fully trusted
Operators, a trusted Server OS and PostgreSQL service, and untrusted network
peers, source content, and Node reports. A private overlay provides reachability
only. The Server does not run Skill content or access a Node filesystem.

| Threat | Implemented control | Verification or remaining boundary |
|---|---|---|
| Network peer impersonates an Operator | HTTPS plus a configured random bearer credential; only its SHA-256 is stored on the Server. | HTTP and wrong-scheme authorization tests. A stolen Operator token grants full administrative access. Rotate its configured digest after theft. |
| Network peer signs in to the dashboard | Accounts with PBKDF2-SHA256 password hashes, a per-address sign-in rate limit, `__Host-` SameSite=Strict HttpOnly session cookies, and CSRF tokens. There is no known default password: the initial `fleet` admin gets `Fleet:InitialOperatorPassword` (setup.py generates one) or a random one-time password that the Server logs once at Warning level and stores only as a hash. A `fleet` account that releases 0.11.0 to 0.15.2 created with the password `fleet`, and that has not chosen its own password, gets a new password the same way at startup or at the first sign-in attempt, and its sessions end. It must change its password before any other route answers. | Account tests cover the initial password, the refused `fleet`/`fleet` sign-in (on a fresh database and on an upgraded one), the forced change, scope enforcement, the last admin, session invalidation by security stamp, and the admin re-check under the account lock (a request that waited while its account was demoted cannot act). Sign-ins, failed sign-ins and account changes are audited with the account they concern, never the password. Anyone who can read the Server's configuration or log can claim the initial account until its password is changed. |
| Node calls an Operator route | Separate authentication policies. | Hosting tests submit a Node certificate to an Operator route and reject Operator bearer auth on Node routes. |
| Node impersonation without its private key | P-256 signed CSR and client certificate authentication through TLS. | Certificate signature/chain tests and local HTTPS smoke exercise. TestServer certificate injection alone is not evidence of a TLS handshake. |
| Network peer impersonates the Server to Agents | Agents trust only the Fleet CA from their enrollment; the public roots built into the TLS library are disabled by the client configuration (`tls_built_in_root_certs(false)`). The CLI does the same when given `--ca-cert`. | Agent trust tests refuse a Server certificate from another private CA; that test would also pass with the public roots enabled, so it does not prove they are off. Without `--ca-cert` the CLI uses the public roots. |
| Node renames itself to take another Node's desired state | `PUT /agent/v1/alias` refuses with `node_alias_reserved` any alias the last parsed `fleet.yml` names (other than the Node's own), and every rename before a configured source has been read since startup. Operators hand out such aliases with an Operator rename or an alias-bound enrollment link. Each Node rename is audited with the Node as actor. | Persistence and hosting tests cover reserved, unknown and free aliases. The reserved set lives in Server memory and follows the latest scan, so an alias added to `fleet.yml` after a Node already took it is the Operator's choice, as with any registered alias. |
| Enrollment token replay | Atomic consumption, CSR-bound response retry window, unique Node/credential identity. The token is checked before the Server signs anything. | PostgreSQL enrollment tests. A thief with an unused token can enroll first; token delivery must stay private. |
| Revoked or expired certificate reuse | Chain validation and current Node/credential lookup on each request. Expired, non-revoked Node certificates authorize renewal only, and only within `Fleet:CertificateRenewalGraceDays` (90 days by default) after they expire; the issuing CA must remain valid. The first use of a renewed credential revokes the Node's older credentials. | Expired-certificate renewal, renewal-grace, predecessor-retirement, endpoint isolation, and revocation tests. Requests already executing may complete during revocation. A copied key renews until the real Agent first uses its own renewed credential. |
| Expired Server or dashboard certificate stops the Fleet | The Server renews both from the CA before expiry and keeps its own key in memory. It issues nothing a holder of the CA key could not already issue, and leaves certificates from another CA alone. The CA certificate itself needs an Operator; the Server warns in its last 90 days. | `TlsCertificateRenewalTests`, `scripts/smoke-tls-renewal.sh`. |
| Concurrent reports overwrite terminal state | Coordination owns transactions and terminal transition checks. | PostgreSQL duplicate, stale, and concurrent report tests. |
| Source entry escapes its Skill tree | Read Git objects without checkout; reject links, unsafe paths, portable-name collisions, and bounded source content. | Git fixture tests. Agent extraction and filesystem containment remain later work. |
| Credential or content leak through errors | No body logging; CLI omits failed response bodies; source errors use bounded diagnostics. | Hosting and CLI error-redaction tests. Operator CLI enrollment output deliberately contains the new token. |
| Unassigned or revoked Node requests the CLIProxyAPI key | The key endpoint requires Node mTLS and a current `cliproxy` Assignment. The Server reads the key from ordinary deployment configuration and sends `Cache-Control: no-store`. | Authorization and unavailable-key tests cover unassigned and revoked Nodes. Every assigned Node receives the same Workspace key, so revoke that key if an assigned Node account is compromised. |
| Proxy key leaks through desired state or client configuration | Assignments contain only mode, endpoint, and model. The Agent stores the key in private state; Codex command authentication and OpenCode file substitution reference that file. Antigravity's `~/.gemini/config/config.json` must hold the key itself, so the Agent keeps that file at mode 0600, including one an older Agent left readable. | Wire and configuration tests reject inline secrets and leave OAuth stores unchanged; `a_configuration_holding_the_key_is_made_private` covers the Antigravity file mode. A same-user process on an assigned Node can still read the key. |
| Repository writer redirects the CLIProxyAPI key | `Fleet:CliProxyAllowedBaseUrls` lists the endpoints the key may reach. With it, a `fleet.yml` naming another `cliproxy.base-url` is rejected (`cliproxy_base_url_not_allowed`), catalog refreshes skip other endpoints, and the credential route refuses a Node assigned to one. | Scanner, catalog and hosting tests. Without an allowlist the key follows the manifest, as before, and the Server warns at startup. |
| Malicious or compromised CLIProxyAPI endpoint | The Server requires HTTPS, rejects redirects, bounds time and response bytes, and validates a non-empty catalog before replacing its cache. Agents accept catalogs only from their authenticated Server and verify the assigned endpoint. | The proxy still receives prompts, responses, and tool traffic. Operators must trust it as an inference provider and use a dedicated endpoint and key. |
| Oversized input exhausts memory | Request, response, page, tree, file, entry-count, concurrency and time limits. | Boundary tests. Git fetch still needs disk quotas and a measured repository-transfer budget before release. |
| Malicious configured Git remote or Server administrator | Outside protection from trusted Operators. Git commands use argument lists and no shell. | A compromised Server OS can steal the issuing key and all Bundle bytes. Restore requires credential and key rotation procedures. |
| Copied Node software private key | Active credential revocation limits future use. | Hardware binding is excluded. Copying the private key can clone a Node until revocation. |
| Compromised Server pushes its own Agent binary | Agents run only binaries listed in a release manifest signed with the Ed25519 release key, checked against the public keys compiled into the Agent. The Server has no signing key; it only mirrors the signed files. | Agent updater tests refuse a tampered manifest, a manifest signed by another key and an Agent built without keys. A compromised Server can still withhold updates or ask for the release it serves. |
| Compromised GitHub release assets | The same signature check, on the Server before it caches anything and on the Agent before it stages a binary. Downloads use HTTPS, follow only GitHub's release-asset redirect, and are bounded in size and time. | Server mirror tests reject an untrusted signature, a tampered manifest, an archive that does not match the signed digest and other redirects. |
| Compromised Server writes outside Fleet's Targets | Agents keep their own table of Targets: managed files only at each AI client's instruction file, the Claude and Antigravity Skills Targets only at their fixed directories, and the configurable Skills Target only at a directory named `skills` (ASCII names, compared without regard to case) that is not at, under or above `~/.ssh`, `~/.gnupg`, shell start-up files, the systemd, Podman `containers`, autostart or LaunchAgents directories, the Vim and Neovim trees, `~/.local/bin`, `~/bin` or the Agent's state. Because the last component is `skills`, a Skill name cannot complete a directory such as `~/.cargo/bin` or `~/.vim/plugin`. Anything else is reported as a failed Attempt with `invalid_assignment` before the Agent touches the disk. | `actions::targets` and Registry tests refuse `~/.ssh/authorized_keys`, a Skills Target in `~/.config/systemd`, `~/.config/containers` or `~/.vim/pack`, one not named `skills`, and one with non-ASCII names. The protected list is a denylist: a compromised Server can still choose any other directory named `skills` below home, such as `~/.emacs.d/skills`, and the Skill content written there, and a program not on the list that loads every directory under its own tree, as Vim does below `pack/*/start`, could run it. |
| Replay of an older signed release | The signature covers the version and every binary digest; the Agent refuses a version that is not newer than its own, and a manifest whose version is not the requested one. Rollback is a local command only. | Agent updater tests cover an older release and an older release under a newer name. |
| Leaked release signing key | The private key exists only as the `AGENT_RELEASE_SIGNING_KEY` secret of the `release-signing` environment. Two trusted keys allow rotation in one release. | Nodes that never receive the rotation release keep trusting the leaked key and need a manual upgrade. See the [release key guide](../../clients/bins/fleet-agent/release-keys/README.md). |
| Repository writer tags an unreviewed commit to get it signed | The `on-master` job fails the tag workflow before `sign` or `release` when the tagged commit is not on `master`. The release key guide requires reviewer approval on the `release-signing` environment and a `v*` tag ruleset that limits who creates release tags; these are repository settings, not checked in CI. | The workflow runs from the tagged commit, which can remove the `on-master` check, so the reviewers and the ruleset are the real control. `scripts/check-client-release.py` fails when a job that reads secrets or writes contents can run before the check. |
| Oversized or slow release download | Size limits from the signed manifest, absolute caps (64 KiB manifest, 64 MiB binary, 96 MiB archive on the Server) and time limits on both sides. The Server reads archives with its own bounded tar reader: at most 128 MiB unpacked and 64 KiB per PAX or GNU long-name header, checked before anything is allocated. A download that fails any check is deleted. A new binary must answer `--version` within 10 seconds before `current` changes. | Server and Agent tests cover oversized and truncated binaries, archives whose metadata headers claim 1 GiB, archives that unpack too far and truncated archives, and a hanging smoke test. |
| Broken new Agent version | A trial in `update.json`: more than 3 starts or 10 minutes without a successful poll switch `current` back, and the restored version reports the failure. | Unit tests and `scripts/smoke-agent-update.sh` (a real rollback under `systemd --user`). A binary that passes `--version` but crashes before it records its start loops under the service manager; `fleet-agent update rollback` recovers it. |
| Same-user attacker replaces `current` or a staged version | Out of scope, as for every other state file. | The state directory is mode 0700. |

The Server ignores proxy certificate headers and terminates TLS in Kestrel.
The CLI disables redirects, verifies Server trust, and can load a private CA,
which then replaces the public roots.
The development HTTP exception requires an explicit flag and loopback access.

Public-internet exposure, malicious authenticated Operators, hardware-backed
Node keys, production secret distribution, and protection from a compromised
Server OS are outside this POC. Open release work includes issuing-key rotation,
backup/restore drills, private security reporting, deletion policy, dependency
review ownership, measured load limits, and the complete Agent recovery protocol.

## Node Agent implementation boundary

The Agent authenticates the Server with TLS and uses locally generated P-256
credentials for mTLS. Enrollment tokens come from a private file or environment,
never a command-line token argument. Credential and report state use bounded
regular files in a private directory with atomic replacement and fsync.

CLIProxyAPI adds one shared Workspace secret to this boundary. The Server loads
it from deployment-managed configuration only after authorizing the Node. The Agent
keeps its copy in private state and refreshes it during normal reconciliation.
The source manifest, Assignment, Bundle, database, audit log, and client config
contain no raw key. Key rotation and revocation procedures are in the
[CLIProxyAPI operations guide](cliproxy-operations.md).

Bundle digests, sizes, schemas, paths, file types, and executable flags are
validated before activation. The Agent never executes installed content.
Unowned Skill directories cause conflicts; only receipt-owned names can be
replaced or removed. Local observations also enforce file, depth, and byte
limits, so a large drifted file fails safely. Journals restore observed previous
content after interrupted activation. Agent-state and Target locks serialize
normal concurrent processes.

An attacker already running as the same operating-system user can change its
files and race path checks; this POC does not claim containment against that
attacker. Observed symlinks and hard links are rejected. Corrupt receipts fail
closed. The Server 0.2.0 protocol cannot record a separate post-success drift or
recovery condition; the Agent repairs cached active state and reports this limit
in its installation guide.
