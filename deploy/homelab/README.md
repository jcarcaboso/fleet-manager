# Fleet Manager on a homelab

This stack runs the amd64 Server and the separate dashboard with PostgreSQL,
database migrations, and direct HTTPS. Docker Compose v2, Python 3, and OpenSSL
are required for setup.

## Dashboard and enrollment links

The dashboard is a separate container, the `dashboard` service, with its own
HTTPS address: `https://FLEET_HOSTNAME:FLEET_DASHBOARD_PORT` (port 7444 by
default) next to the Server at `https://FLEET_HOSTNAME:FLEET_PORT`. Open it and
sign in with the account `fleet` and the initial password that `setup.py`
printed. `setup.py` stores it as `Fleet:InitialOperatorPassword` in
`secrets/server.json`; the Server uses it only to create that account, or to
replace an old default password as described below, so remove it from that file
after your first sign-in. Without that setting (for
example after an upgrade), the Server generates a one-time password at startup
and logs it once: `docker compose logs server | grep InitialPassword`. After an
upgrade from 0.11.0 to 0.15.2 where `fleet` never chose its own password, the
Server replaces its old password `fleet` the same way and logs the new one. The
dashboard makes you choose a new password (at least 10 characters) before
anything else. Admin accounts add more accounts, with the `read`, `operate` or
`admin` scope, on the **Accounts** page; each new account also chooses its own
password at its first sign-in. The Operator token in `operator.env` is for the `fleet` CLI only. Your browser must trust the
homelab CA; the dashboard has its own certificate, signed by the same CA and
carrying the same names as the Server's, so one trusted CA covers both addresses
and you must open both ports to your browser. Choose **Add
machine** to create a link for the Node's alias, then run `fleet-agent enroll
--link` on that Node and paste it. The link carries public CA trust, so the Node
needs no separate CA or JSON file. Enrollment links still point at the Server.

The browser, not the dashboard container, talks to the Server. The dashboard and
the Server must therefore be on the same site: both HTTPS, on the same host name
or registrable domain (ports and subdomains may differ). Setup uses one host
name for both, so this holds by default. A dashboard on another site cannot send
the session cookie and the dashboard says so at sign-in.

Compose supplies the Server's `Fleet__PublicUrl` from `FLEET_HOSTNAME` and
`FLEET_PORT`, and `Fleet__DashboardOrigin` (the one browser origin the Server
allows to call its dashboard API) from `FLEET_DASHBOARD_URL`, which defaults to
`https://FLEET_HOSTNAME:FLEET_DASHBOARD_PORT`. The dashboard container reads the
Server's origin from `FLEET_API_ORIGIN`, which Compose sets to the same value as
`Fleet__PublicUrl`. `FLEET_PUBLIC_URL` and `FLEET_DASHBOARD_URL` override these
origins; keep them aligned with DNS and the existing TLS certificates. Use a DNS
hostname (or an IPv4 address), never an IPv6 literal: browsers drop IPv6 addresses
from Content-Security-Policy host sources, so the dashboard's policy could not
allow calls to the Server and every one would be blocked. The dashboard container
refuses to start with an IPv6 `FLEET_API_ORIGIN`, and `setup.py` refuses an IPv6
`--host`. Give the address a DNS name instead. A request for `https://FLEET_HOSTNAME:FLEET_PORT/dashboard` (or `/`)
on the Server is redirected to the dashboard address, so old bookmarks keep
working once the dashboard port is reachable. If `Fleet__DashboardOrigin` is
empty the Server answers `404` with `dashboard_not_configured`.

See the [dashboard guide](../../docs/plans/enrollment-dashboard.md) for expiry,
revocation and custom CA settings, the
[separate dashboard plan](../../docs/plans/separate-dashboard.md) for the CORS,
cookie and Origin rules, and
[dashboard sessions](../../docs/technical-design/operations-hardening.md#dashboard-sessions)
for how long a sign-in lasts. A session ends after 8 hours without a request
(`FLEET_DASHBOARD_SESSION_IDLE_MINUTES`), 24 hours after sign-in however active
(`FLEET_DASHBOARD_SESSION_MAX_LIFETIME_HOURS`), at sign-out (on the Server, so a
copied cookie stops working too), and whenever the Server restarts.

## First start

Copy this directory to your homelab. From that directory:

```sh
export FLEET_HOSTNAME=fleet.home.arpa
python3 setup.py --bind-ip 0.0.0.0
docker compose pull
docker compose up -d --wait
```

Set `FLEET_HOSTNAME` to a DNS name or private IPv4 address your clients can reach
(not an IPv6 address; use a DNS name for it). Configure DNS separately if using a
name. The setup script generates a certificate for it
and records it in `.env`. `--bind-ip` selects the host interface; it defaults to
loopback, while `0.0.0.0` exposes ports 7443 (Server) and 7444 (dashboard) on all
IPv4 interfaces. You can select a private interface instead, and change the
ports with `--port` and `--dashboard-port`. Setup records the dashboard address
in `.env` (`FLEET_DASHBOARD_URL`, `FLEET_DASHBOARD_PORT`) and in the Server's
`DashboardOrigin` setting. The Server and the dashboard both need to be reachable
from your browser, so open both ports in your firewall.

See [.env.example](.env.example) for all configurable Compose variables and their
defaults. Run setup first, then edit the generated `.env`. Setup refuses an
existing `.env`, so do not copy the example over before running it. CLI credentials
are generated separately in `operator.env`.

Setup creates a private CA, a Server certificate and a separate dashboard
certificate (each with its own key, both signed by the CA and carrying the same
names), database password, workspace ID, Operator bearer token, and the initial
password of the dashboard account `fleet`, which it prints once. It refuses to overwrite an existing installation.
Keep `secrets/`, `operator.env`, and `.env` private and backed up. They are not
included in the image. Do not rerun setup to change DNS: replace the server
certificate with one signed by the existing CA and containing the new hostname, do
the same for `dashboard.pem` and `dashboard.key`, update the client URL, then
recreate the stack. Changing the hostname environment variable alone cannot change
an already issued certificate. When you issue a replacement, give it
the same extensions setup uses: a named-curve P-256 key, a SHA-256 signature,
`subjectKeyIdentifier=hash` and `authorityKeyIdentifier=keyid,issuer`.
Certificates from earlier versions of setup lack the key identifiers, and on macOS
(LibreSSL) they also have explicit curve parameters and a SHA-1 signature.
Browsers and the Fleet clients accept them, but strict verifiers such as Python
3.13 and later refuse them. The Server issues the replacements it makes with those
extensions. `scripts/check-setup-certificates.py` checks what setup issues.

The Server and dashboard certificates renew themselves. They last 90 days, and with
less than 30 left the Server issues new ones from the CA, with the same names. The
Server keeps its own in memory, and writes the dashboard's to `dashboard-tls`, where
the dashboard reloads it. Neither needs a restart, and Agents need nothing, because
they trust the CA. The files in `secrets/tls` are only the first copies: they go
stale and that is harmless, and a deployment that copies them again undoes nothing.
`GET /operator/v1/metrics` reports the expiry of each certificate, and
[TLS certificates](../../docs/technical-design/tls-certificates.md) explains the rest.

If the Server cannot renew, for example on a release before 0.12.2, run
`python3 setup.py --renew`, which replaces both certificates and their keys with the
same names, then `docker compose up -d --force-recreate --wait`. Without
`--force-recreate` the new files reach the volumes but the running Server keeps its
old certificate, because Compose cannot see inside mounted secrets.

The CA does not renew itself. New installations get a CA that lasts 10 years;
those created before 0.12.2 have one that lasts 365 days, and the Server stops
starting 7 days before it expires. Run `python3 setup.py --renew-ca` to extend it
with the same key, then recreate the stack. Agents need no change.

PostgreSQL data persists in a named volume and its port is not published. The
Server runs as UID 1654 with a read-only root filesystem. The dashboard container
has the same restrictions (read-only root, no capabilities, `no-new-privileges`)
but a different identity: UID 1655 and its own volume, `dashboard-tls`, which it
mounts read-only through the Server's group, GID 1654, because the Server renews the
certificate there. It serves static files only and joins neither the database
network nor the Server's network.

An isolated setup container (`configure`, no network) copies configuration into
two private volumes with the correct ownership for both rootful and rootless
Docker. Its brief root execution does not grant the Server or the dashboard root
access.

| Volume | Owner | Holds | Mounted by |
|---|---|---|---|
| `runtime-config` | 1654 | `appsettings.Production.json` (database password, Operator token digests, initial dashboard password), `tls/ca.key`, `ca.pem`, `server.key`, `server.pem`, `.ssh/` | Server (and migrate), read-only |
| `dashboard-tls` | 1654, group-readable | `dashboard.key`, `dashboard.pem` and the public `ca.pem`, nothing else | Server, to renew the certificate; dashboard, read-only |

A compromised dashboard container can therefore read its own key and the public
CA certificate, and cannot read the CA key that signs Node certificates, the
Server key, the database password, the Operator token digests or the SSH keys.
The Git mirror is an ephemeral cache rebuilt from the source.

## Building the dashboard image locally

`compose.yaml` only pulls images. To test a change to the dashboard from a
checkout of this repository, build it with the extra Compose file and a local
tag, never the published release name:

```sh
cd deploy/homelab
export FLEET_DASHBOARD_IMAGE=fleet-manager-dashboard:local
docker compose -f compose.yaml -f compose.build.yaml build dashboard
docker compose up -d --wait
```

The deployment directory you run an installation from does not need
`compose.build.yaml` or the source tree.

## CLIProxyAPI key

Fleet can supply one Workspace CLIProxyAPI key to assigned Nodes without putting
it in Git or PostgreSQL. Set `FLEET_CLIPROXY_API_KEY` in the environment used to
start Compose:

```sh
sed -i 's|^FLEET_IMAGE=.*|FLEET_IMAGE=skorcius/fleet-manager:0.16.0@sha256:08a99145fb469f5520aa801e716bfde189ac79f6fcf949afd01138fa60ed0456|' .env
sed -i 's|^FLEET_DASHBOARD_IMAGE=.*|FLEET_DASHBOARD_IMAGE=skorcius/fleet-manager:dashboard-0.16.0@sha256:dba4c2170e5fbb01c1e9b3c5cac08a186bed461820b6cf797085bc79c8537caa|' .env
export FLEET_CLIPROXY_API_KEY='replace-with-a-dedicated-proxy-key'
docker compose up -d --wait
```

Compose maps the value to the Server's standard .NET setting
`Fleet__CliProxyApiKey`. Infisical or another secret manager can inject either
environment variable, depending on whether it launches Compose or the Server
container directly. You can also set `FLEET_CLIPROXY_API_KEY` in `.env`; protect
that file and keep it out of source control. Never put the key in `fleet.yml`.

Model catalogs refresh weekly independently of Git. Set
`FLEET_CLIPROXY_SYNC_INTERVAL_SECONDS` in `.env` to change the interval in seconds,
then recreate the Server. The dashboard's **Refresh models** action runs a refresh
immediately and shows the last result.

Read the [CLIProxyAPI operations guide](../../docs/technical-design/cliproxy-operations.md)
before publishing `fleet/v2` assignments. It covers the manifest, Agent-first
rollout, key rotation, rollback, and release checks.

## CLI

Extract `fleet-linux-amd64.tar.gz` on your Linux amd64 client and run `./fleet`
directly, or install it in your PATH. No Rust installation is needed.

On the homelab host, after extracting the binary:

```sh
. ./operator.env
./fleet --ca-cert ./secrets/tls/ca.pem nodes list
```

For a separate client machine, securely copy `operator.env` and the public
`secrets/tls/ca.pem` certificate there. Use their local paths in the command above.
The Operator token grants administrative access. Keep it private; never copy the
CA private key to clients. The CLI is the Operator tool. Install the separate `fleet-agent` binary on each
Node using the Agent deployment guide in the repository.

With Server and CLI version `0.2.0`, Operators can rename
a Node with `fleet nodes rename <current-alias> <new-alias>`. Update its key in
`fleet.yml`, commit, then run `fleet source rescan`.

When upgrading from `0.1.0`, remove each `id` field from `fleet.yml` and replace
the Node mapping key with its exact enrolled name. The Server rejects the old
manifest format. Keep your existing `secrets/`, `operator.env`, and database.

## Git source

Set `FLEET_SOURCE_REMOTE` in `.env` to an HTTPS or SSH repository URL. For a private
repository, place a read-only deploy key, `config`, and verified `known_hosts` in
`ssh/`. For example, `ssh/config` can contain:

```sshconfig
Host github.com
    User git
    IdentityFile /home/app/.ssh/id_ed25519
    IdentitiesOnly yes
    StrictHostKeyChecking yes
```

Use `chmod 700 ssh` and `chmod 600 ssh/*`. Obtain host keys through a trusted
channel and verify their fingerprints. The setup container installs these files
with permissions for the Server user. HTTPS URLs with embedded credentials are
rejected. After changing secrets, SSH configuration, or the source setting:

```sh
docker compose up -d --force-recreate --wait
```

## Operations

```sh
docker compose ps
docker compose logs --tail 100 server migrate dashboard
curl --cacert secrets/tls/ca.pem https://localhost:7443/health/ready
curl --cacert secrets/tls/ca.pem https://localhost:7444/healthz
```

Adjust the health URLs when changing the ports or binding to a specific interface.
The Server terminates HTTPS itself to validate Node client certificates. A proxy
in front must preserve TLS with TCP passthrough; ordinary HTTP termination does
not preserve this authentication.

The pinned images are `skorcius/fleet-manager:0.16.0@sha256:08a99145fb469f5520aa801e716bfde189ac79f6fcf949afd01138fa60ed0456` and
`skorcius/fleet-manager:dashboard-0.16.0@sha256:dba4c2170e5fbb01c1e9b3c5cac08a186bed461820b6cf797085bc79c8537caa`. To upgrade, back up PostgreSQL and
the private configuration, set `FLEET_IMAGE` and `FLEET_DASHBOARD_IMAGE` in
`.env`, then run `docker compose pull` and
`docker compose up -d --force-recreate --wait`.
Migrations run before the Server starts. Do not run `docker compose down -v` on
an installation whose database or configuration you want to retain.

### Upgrading to the separate dashboard

The dashboard used to be part of the Server image and open at
`https://SERVER/dashboard`. It is now its own image, container and address.
Upgrade the Server and the dashboard together; the dashboard needs a Server from
the same release, because the Server must allow its origin. To upgrade an
existing installation:

1. Back up PostgreSQL and the private configuration as described in the
   operations hardening guide.
2. Replace `compose.yaml` with this release's copy. Keep `.env`, `secrets/`,
   `operator.env`, `ssh/` and the Docker volumes, and do not rerun the plain
   `setup.py`.
3. Give the dashboard its own certificate. From the deployment directory run:

   ```sh
   python3 setup.py --add-dashboard
   ```

   It issues `secrets/tls/dashboard.pem` and `dashboard.key` from the existing CA
   (`secrets/tls/ca.key`) with the same names as the Server certificate, and adds
   `FLEET_DASHBOARD_IMAGE`, `FLEET_DASHBOARD_PORT` and `FLEET_DASHBOARD_URL` to
   `.env` and `DashboardOrigin` to `secrets/server.json`, each only if it is
   missing. It does not change the CA, the Server certificate, the database
   password or the Operator token, refuses to run if `dashboard.pem` or
   `dashboard.key` already exist, and prints the next steps. Use
   `--dashboard-port` if 7444 is taken (the Server port comes from `.env`).
   The Compose `configure` step stops with a message pointing at this command
   when `dashboard.pem` is missing. The command needs the installation's
   hostname to be a DNS name or IPv4 address that the Server certificate covers;
   an installation whose address is an IPv6 literal must be reissued with a DNS
   name first.
4. Set `FLEET_IMAGE` in `.env` to the new Server image. The dashboard image
   defaults to the release's `skorcius/fleet-manager:dashboard-VERSION` tag; set
   `FLEET_DASHBOARD_IMAGE` only to pin another one. Edit `FLEET_DASHBOARD_URL` in
   `.env` only for a different dashboard address.
5. Open the dashboard port (7444 by default) on the same interface and firewall
   as the Server port. Keep the dashboard on the same site as the Server.
6. Run `docker compose pull` and `docker compose up -d --force-recreate --wait`.
   The `dashboard` service starts after the Server is healthy. If `--wait`
   reports that `configure` did not complete, run `docker compose logs configure`:
   the reason, such as a missing dashboard certificate, is only in that log.
7. Read the one-time password of the new `fleet` account from the Server log
   (`docker compose logs server | grep InitialPassword`), open
   `https://FLEET_HOSTNAME:7444`, sign in as `fleet` with it, and choose a new
   password. The Server logs it only once, when it creates the account. Old `https://SERVER/dashboard`
   bookmarks are redirected there. Scripts that call `/operator/v1`, enrollment
   links and the Agent are not affected.

If the dashboard shows that the Server could not be reached, check that
`FLEET_API_ORIGIN` (see `docker compose config`) is the Server's public origin
and that the browser trusts the CA. If it shows that the browser did not send the
session cookie, the two addresses are not on the same site.

When upgrading from `0.2.0`, first replace `compose.yaml` with this release's
copy so it supplies the Server's public URL. Preserve `.env`, `secrets/`,
`operator.env`, `ssh/`, and Docker volumes. Set `FLEET_IMAGE` to
`skorcius/fleet-manager:0.16.0@sha256:08a99145fb469f5520aa801e716bfde189ac79f6fcf949afd01138fa60ed0456` and `FLEET_DASHBOARD_IMAGE` to
`skorcius/fleet-manager:dashboard-0.16.0@sha256:dba4c2170e5fbb01c1e9b3c5cac08a186bed461820b6cf797085bc79c8537caa` in `.env`. Do not rerun the plain
`setup.py` on an existing installation; run `setup.py --add-dashboard` as described above. The
dashboard uses the existing CA. Sign in as `fleet` with the one-time password from
`docker compose logs server | grep InitialPassword` and choose a new password; the Operator token in `operator.env` stays the `fleet` CLI's credential.

From 0.16.0, the tag workflow publishes the images; 0.15.2
and earlier were pushed by hand and carry no signature. A release has two images with one
version, both in the `skorcius/fleet-manager` repository: the Server as `VERSION`
and the dashboard as `dashboard-VERSION`. Pushing the annotated `vVERSION` tag
makes `.github/workflows/client-artifacts.yml` build both from the tagged commit,
push them to Docker Hub, sign each digest with cosign, and list the
digest-pinned references in the GitHub release (`fleet-images.txt` and the
release notes). Pin an installation by digest and check the signature first,
with cosign v3 (older releases may not read its signature format):

```sh
cosign verify "skorcius/fleet-manager:$VERSION@sha256:..." \
  --certificate-identity "https://github.com/jcarcaboso/fleet-manager/.github/workflows/images.yml@refs/tags/v$VERSION" \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com
```

Do not push release images by hand or move release tags. See the
[release procedure](../../docs/technical-design/client-updates.md#release-procedure)
and [Fleet release skill](../../.agents/skills/fleet-release/SKILL.md) for image
smoke tests, publication checks, and safe retry rules. Publishing a release does
not upgrade an existing installation.

See the repository's operations hardening guide for backup and restore details.
