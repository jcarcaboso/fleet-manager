# Fleet Manager

Fleet Manager distributes reviewable Skill directories from Git to user-owned
macOS and Linux machines. Operators declare assignments in `fleet.yml`. Each
Node runs an Agent that polls the Server over mutual TLS and reconciles its own
filesystem. Nodes need no inbound listener, SSH access, Git checkout, or source
repository credentials.

Fleet Manager contains four parts:

- The .NET Server scans the canonical Git source, validates desired state,
  publishes immutable assignments, serves the Operator API and the API behind the
  dashboard, and coordinates Node enrollment and polling through PostgreSQL.
- `fleet` is the Operator CLI. It creates enrollment authorizations, lists and
  renames Nodes, revokes credentials, rescans the source, and reads rollout
  status and diagnostics.
- The dashboard (`dashboard/`) is the Operator's web interface, a Vue application
  served by its own nginx container. It talks to the Server only through its
  `/dashboard/api` routes.
- `fleet-agent` enrolls one Node, installs its assigned Skills, repairs managed
  files from verified cached bundles, and reports results. Its private key and
  state stay on the Node.

The Server trusts configured Operator bearer tokens. Enrolled Agents use their
own P-256 keys and client certificates. A local network or private overlay
supplies reachability; it does not replace HTTPS or Fleet authentication. See
the [architecture overview](docs/architecture/overview.md) and
[threat model](docs/technical-design/threat-model.md) for the boundaries.

## Run the Server and dashboard

The homelab deployment runs the Server, the dashboard, PostgreSQL, and database
migrations with Docker Compose. The dashboard is its own image and container
(`skorcius/fleet-manager:dashboard-VERSION`, next to the Server's
`skorcius/fleet-manager:VERSION`) at its own HTTPS address, by default port
7444 next to the Server's 7443. Follow the
[homelab setup](deploy/homelab/README.md) for a first installation.

The amd64 images are `skorcius/fleet-manager:0.17.0@sha256:6b69315f8eeeb3906149b48fc6dc818a9f9ba9554d346125bbff3aae9db2c874` and
`skorcius/fleet-manager:dashboard-0.17.0@sha256:b57587c3dcb3b310e246c8473daa8849dc8a307b861112c05abd56c6f37da413`.
For an existing installation, back up PostgreSQL and private configuration,
replace `compose.yaml` with the current release copy, and preserve `.env`, `secrets/`,
`operator.env`, `ssh/`, and Docker volumes. Set both image tags in `.env`, then run:

```sh
docker compose pull
docker compose up -d --force-recreate --wait
```

The migration container updates the database before the Server starts. Do not
rerun setup or remove volumes during an upgrade. Compose derives the Server
origin from `FLEET_HOSTNAME` and `FLEET_PORT` (override it with
`FLEET_PUBLIC_URL`) and the dashboard origin from `FLEET_HOSTNAME` and
`FLEET_DASHBOARD_PORT` (override it with `FLEET_DASHBOARD_URL`). The browser must
trust the Server CA.

Upgrading from a release where the Server served the dashboard adds the
`dashboard` service and a port to open (7444 by default); `/dashboard` on the
Server redirects to the new address, so old bookmarks keep working. The
dashboard and the Server must be on the same site (HTTPS, same host name or
registrable domain), because the session cookie is `SameSite=Strict`. The
dashboard has its own certificate and volume, so run `python3 setup.py
--add-dashboard` once in the deployment directory. The
[upgrade steps](deploy/homelab/README.md#upgrading-to-the-separate-dashboard)
list the changes to make.

Open the dashboard address, for example `https://YOUR_SERVER:7444`, and sign in
as `fleet` with the initial password: `setup.py` prints it and stores it as
`Fleet:InitialOperatorPassword`; without that setting, the Server generates a
one-time password and logs it once at startup (`docker compose logs server | grep
InitialPassword`). There is no default password: if an earlier release created
`fleet` with the password `fleet` and nobody changed it, the Server replaces it
the same way at startup. The dashboard asks you to choose a new password before
anything else. Admins can add more accounts on the
**Accounts** page. Operator tokens remain the credential of the `fleet` CLI. The
dashboard is dark by default; pick Light or System under your account. The
dashboard shows each machine with its Targets, problems, check-ins, disk usage
and Agent details, lists deployments and their progress, and manages aliases,
enrollment links, CLIProxy models and the audit log. **Add machine** creates an
enrollment link. Each link is bound to its chosen alias, includes the public CA, and
expires after 15 minutes by default, with a maximum lifetime of one hour. It can be revoked
before use. Treat it as a secret until it expires or enrollment succeeds. The
[dashboard enrollment guide](docs/plans/enrollment-dashboard.md) explains its
trust checks and session behavior. Developing the dashboard is covered in
`dashboard/README.md`.

The dashboard's Node actions distinguish revocation from removal. **Revoke**
blocks all of the Node's certificates and keeps its record visible. **Remove**
asks for its exact alias, then permanently deletes the server record,
credentials, assignments, attempts, and enrollment delivery data. The alias
becomes available again. Audit history and shared release data remain.
Neither action deletes files on the machine. Stop its Agent and remove the
`fleet.yml` entry unless you intend to enroll a replacement for that alias.
These Node actions are available in Server `0.4.0`.

## Install the clients with Homebrew

This repository is also the Homebrew tap. The release automation publishes
formulas only after all Linux and native macOS archives exist and both formulas
pass Linux amd64 and ARM64, Apple silicon and Intel Homebrew tests.

```sh
brew tap jcarcaboso/fleet https://github.com/jcarcaboso/fleet-manager
brew install jcarcaboso/fleet/fleet
brew install jcarcaboso/fleet/fleet-agent
fleet --version
fleet-agent --version
```

The formulas install prebuilt clients for Linux on amd64 or ARM64, and macOS 13
or newer on Apple silicon or Intel. Homebrew verifies the selected archive checksum. The
[CLI installation guide](docs/technical-design/cli-installation.md) also covers
direct archives and Cargo builds from a release tag.

To enroll a Node, create a link for its alias in the dashboard, then run:

```sh
agent_bin="$(brew --prefix jcarcaboso/fleet/fleet-agent)/bin/fleet-agent"
"$agent_bin" enroll --link
"$agent_bin" service install
```

Paste the link at the prompt. The Agent generates its private key locally and
stores state under `~/.local/state/fleet-agent` by default. `service install`
copies the Agent into that directory, installs a `systemd --user` unit or a
launchd agent that runs the copy, and starts it. `fleet-agent service` then
starts, stops, restarts, shows the status and the logs of the Agent the same way
on Linux and macOS. The [Agent guide](deploy/agent/README.md#run-continuously)
lists the commands.

If the Agent already runs as a Homebrew service (`brew services`, used by 0.11.0
and earlier), `service install` with a newer Agent stops that service and
replaces it. With 0.11.0 and earlier, start the Agent with
`brew services start jcarcaboso/fleet/fleet-agent` instead.

An already enrolled Node does not need another enrollment. If the old Agent
runs in a terminal, stop that process instead. A custom `--state-dir` must be
given to every command, including `service install`.

An older direct installation may still take precedence because earlier guides
put `~/.local/bin` first on `PATH`. Check before enrolling or upgrading:

```sh
command -v fleet-agent
fleet-agent --version
"$(brew --prefix jcarcaboso/fleet/fleet-agent)/bin/fleet-agent" --version
```

After stopping the old process and uninstalling its service definition, rename
or remove only the old `~/.local/bin/fleet-agent` executable. Keep
`~/.local/state/fleet-agent`; it contains the Node identity, credentials, and
reconciliation state.

On macOS the user service starts at login. Linux uses `systemd --user`; an
administrator must enable lingering if the Agent needs to start during boot
before that user logs in:

```sh
sudo loginctl enable-linger "$USER"
```

Install and run the Agent as the user whose home contains the managed Skills.
The [Agent guide](deploy/agent/README.md) covers enrollment without the dashboard,
custom state paths, foreground operation, service commands, and recovery limits.

## Publish Skills from Git

After pushing your Skill changes, click **Sync repository** in the dashboard to
fetch and validate the latest commit and publish changed assignments. The same
operation is already available in the Operator CLI:

```sh
fleet source rescan
```

Configure `FLEET_SERVER_URL` and `FLEET_OPERATOR_TOKEN` for the CLI, plus
`--ca-cert /path/to/ca.pem` when using a private CA. Running Agents fetch the
published assignments on their next poll, normally within 60 seconds. Offline
Nodes catch up after reconnecting. The sync result confirms server publication,
not that every Agent has finished applying it. Invalid source changes leave the
current assignments active.

The Server reads the `main` branch of one canonical repository. It discovers
Skill groups from `skills/<group>/<skill>/`; `fleet.yml` maps stable Node
aliases to optional group selections and target paths. Skill content stays
reviewable in Git; credentials and mutable Node metadata do not belong there.
The [desired-state design](docs/architecture/desired-state.md) defines the
manifest and repository layout.

Put Skills under `skills/<group>/<skill>/`. Fleet discovers both levels from
the directories, so `fleet.yml` has no top-level group catalog. For each Node,
omit `targets.skills.groups` or set it to `[]` to sync every discovered group.
A nonempty array selects those groups and defines their duplicate-Skill
precedence. The `skills/` and `agents/` roots are independent and optional. An
absent root contributes no content of that type.

Fleet also publishes each Node's resolved Skills to
`~/.claude/skills/<skill-name>/SKILL.md` and
`~/.gemini/config/skills/<skill-name>/SKILL.md`, independently of agent
instruction files and AI client connections. In every manifest version, the
booleans `targets.skills.excludeClaude` and `targets.skills.excludeAntigravity`
default to `false`. Set either to `true` to remove that client's Fleet-managed
Skills while preserving personal Skills and other unowned content. A Node's value
overrides the top-level default. The shared Skills Target is unchanged unless it
already points at one of these destinations. Agents apply the duplicate Claude
and Antigravity Skills Targets only after announcing the `claude-skills` and
`antigravity` capabilities.
Skills removed from an accepted source revision or a Node's resolved selection
are also removed from its managed destinations.

Repositories using the earlier layout must move `groups/<group>/<skill>/` to
`skills/<group>/<skill>/` and remove the top-level `groups` field from
`fleet.yml` in the same commit. The Server rejects the legacy layout to prevent
an accidental empty rollout.

Put each named agent instruction source in `agents/<source>/AGENTS.md`, then map
sources to AI clients under a Node's `targets.agents`. Fleet discovers source
directories directly, so `fleet.yml` has no separate source catalog. Omit
`clients` to select every supported client:

```yaml
nodes:
  node-1:
    targets:
      skills:
        groups: []
      agents:
        - source: personal
          clients:
            - codex
            - opencode
```

The Server writes the selected content to `.codex/AGENTS.md`,
`.config/opencode/AGENTS.md`, `.claude/CLAUDE.md`, or `.gemini/GEMINI.md`
relative to the Node user's home. Omit `targets.agents` to leave agent files
unmanaged. Use `agents: []` to
create or replace every supported client's instruction file with an empty file.
A nonempty list changes only its selected clients and leaves the others as they
are.

Upgrade `fleet-agent` on managed Nodes before committing instruction sources;
older Agents do not understand Managed-file Assignments.

`fleet/v2` can also select `native` or `cliproxy` connections for Codex,
OpenCode, Claude Code, and Antigravity. Configure the Server's `Fleet:CliProxyApiKey` setting and upgrade
every selected Agent before publishing those entries. The key stays out of Git
and client configuration. See the
[CLIProxyAPI operations guide](docs/technical-design/cliproxy-operations.md)
and [example manifest](examples/source/fleet-cliproxy.yml).

`fleet/v3` takes the same fields but lets you declare `skills`, `agents`, and
`ai-clients` once under the top-level `targets`. Every Node listed under
`nodes` inherits them, and a Node's own `targets` override only what they set:

```yaml
schema: fleet/v3
cliproxy:
  base-url: https://proxy.example/v1
targets:
  skills:
    base: home
    path: .agents/skills
  agents:
    - source: personal
  ai-clients:
    claude:
      mode: cliproxy
nodes:
  node-1:
  node-2:
    targets:
      agents:
        - source: personal
          clients:
            - claude
```

Skill fields override one by one, a Node's `agents` list replaces the default
list, and `ai-clients` entries merge by client name, with `<client>: ~`
removing a default client. The
[desired-state design](docs/architecture/desired-state.md#fleet-wide-defaults-in-fleetv3)
lists every override rule.

For a private source, use SSH with a dedicated read-only deploy key, a verified
`known_hosts`, and an explicit SSH configuration under the homelab deployment's
`ssh/` directory. Fleet rejects credentials embedded in HTTPS URLs. See the
[homelab Git source instructions](deploy/homelab/README.md#git-source) and
[source hardening notes](docs/technical-design/source-hardening.md).

An alias is the exact, case-sensitive Node name used by `fleet.yml`. Rename one
through the dashboard, from its Agent, or with the Operator CLI:

```sh
fleet nodes rename old-alias new-alias
```

Then change the key in `fleet.yml`, commit it, and run `fleet source rescan`.
The Node keeps its internal identity and credentials.

## Roll out updates

Upgrade the Server first. From 0.12.0, Agents installed with
`fleet-agent service install` update themselves when an Operator asks: use
**Update Agent** in the Machine panel of a machine's page, **Update outdated
Agents** on the machines list,
or the CLI:

```sh
fleet nodes update homelab-mini        # one Node first
fleet nodes show homelab-mini          # agentUpdate.state: requested … succeeded
fleet nodes update --all-outdated      # then the rest
```

The Server mirrors its own signed release from GitHub, and each Agent verifies
the signature with the release key compiled into it before it switches
versions. A new version that does not reach the Server rolls back by itself.
The [Agent guide](deploy/agent/README.md#updates-from-the-server) explains the
steps.

Agents up to 0.11 cannot update themselves. Upgrade them once by hand.
Preserve the Agent state directory across upgrades. Update one Node first,
confirm the new version and successful contact and sync in the dashboard, then
continue in stages:

```sh
brew update
brew upgrade jcarcaboso/fleet/fleet-agent
"$(brew --prefix jcarcaboso/fleet/fleet-agent)/bin/fleet-agent" service install
```

`service install` switches the service to the new version and keeps the
previous one; `fleet-agent update rollback` returns to it. For 0.11.0 and
earlier, which run as a Homebrew service, use `brew services restart
jcarcaboso/fleet/fleet-agent` after the upgrade instead.

Read the [client update runbook](docs/technical-design/client-updates.md)
before a larger rollout. The macOS binaries are not signed or notarized, and
login-startup behavior still needs validation on the target Macs.

## Develop and inspect the design

Run `make restore`, `make format`, `make check`, and `make test` for the shared
development checks. PostgreSQL integration tests require Docker. Start local
Server work with the [HTTPS development setup](docs/technical-design/server-development.md).

The main design references are:

- [Domain language](CONTEXT.md)
- [Architecture overview](docs/architecture/overview.md)
- [Desired state](docs/architecture/desired-state.md)
- [Agent reconciliation](docs/architecture/agent-reconciliation.md)
- [Agent protocol](docs/technical-design/agent-protocol.md)
- [Implementation status](docs/implementation-status.md)
- [Operations hardening](docs/technical-design/operations-hardening.md)
- [TLS certificates](docs/technical-design/tls-certificates.md)
- [Engineering standards](docs/engineering-standards.md)
- [Extending Fleet](docs/technical-design/extending-fleet.md)
- [Fleet Manager 0.5.1 release notes](docs/releases/0.5.1.md)
- [Fleet Manager 0.5.2 release notes](docs/releases/0.5.2.md)
- [Fleet Manager 0.6.0 release notes](docs/releases/0.6.0.md)
- [Fleet Manager 0.6.1 release notes](docs/releases/0.6.1.md)
- [Fleet Manager 0.6.2 release notes](docs/releases/0.6.2.md)
- [Fleet Manager 0.6.3 release notes](docs/releases/0.6.3.md)
- [Fleet Manager 0.6.6 release notes](docs/releases/0.6.6.md)
- [Fleet Manager 0.7.0 release notes](docs/releases/0.7.0.md)
- [Fleet Manager 0.8.0 release notes](docs/releases/0.8.0.md)
- [Fleet Manager 0.8.1 release notes](docs/releases/0.8.1.md)
- [Fleet Manager 0.9.0 release notes](docs/releases/0.9.0.md)
- [Fleet Manager 0.10.0 release notes](docs/releases/0.10.0.md)
- [Fleet Manager 0.11.0 release notes](docs/releases/0.11.0.md)
- [Fleet Manager 0.12.0 release notes](docs/releases/0.12.0.md)
- [Fleet Manager 0.12.1 release notes](docs/releases/0.12.1.md)
- [Fleet Manager 0.12.2 release notes](docs/releases/0.12.2.md)
- [Fleet Manager 0.12.3 release notes](docs/releases/0.12.3.md)
- [Fleet Manager 0.13.0 release notes](docs/releases/0.13.0.md)
- [Fleet Manager 0.14.0 release notes](docs/releases/0.14.0.md)
- [Fleet Manager 0.15.0 release notes](docs/releases/0.15.0.md)
- [Fleet Manager 0.15.1 release notes](docs/releases/0.15.1.md)
- [Fleet Manager 0.15.2 release notes](docs/releases/0.15.2.md)
- [Fleet Manager 0.16.0 release notes](docs/releases/0.16.0.md)
- [Fleet Manager 0.17.0 release notes](docs/releases/0.17.0.md)
- [Project release skill](.agents/skills/fleet-release/SKILL.md)
- [Fleet Manager 0.6.5 release notes](docs/releases/0.6.5.md)
- [Fleet Manager 0.5.0 release notes](docs/releases/0.5.0.md)
- [Server 0.4.1 release notes](docs/releases/0.4.1.md)
- [Fleet Manager 0.4.0 release notes](docs/releases/0.4.0.md)
- [Fleet Manager 0.3.0 release notes](docs/releases/0.3.0.md)

The [original handoff](successor-poc-handoff.md) remains as historical input.
Later architecture and technical design documents take precedence. Fleet
Manager is licensed under the [MIT license](LICENSE). Full Agent recovery
reporting, measured release performance budgets, signing and notarization,
automated certificate recovery, and final public release policies remain open.
