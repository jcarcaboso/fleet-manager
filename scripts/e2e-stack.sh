#!/usr/bin/env bash
# Run the dashboard's real-stack end-to-end journeys (dashboard/e2e/real) against a disposable stack built from this tree.
#
#   scripts/e2e-stack.sh [--keep] [--previous-agent[=TAG]] [-- PLAYWRIGHT_ARGS...]
#
# It builds the Server image (linux/amd64) and the dashboard image (deploy/homelab/compose.build.yaml) under local tags, creates
# a disposable deployment with deploy/homelab/setup.py in a temporary directory on free loopback ports, starts it under a unique
# Compose project name, builds the Rust clients into a temporary Cargo target directory, enrolls two real Agents (one of them
# runs once, so it has reported its OS and disk), runs `npm run e2e:real` in dashboard/, and removes everything on exit, also
# when something fails. The Operator token is read from the deployment's operator.env into the environment of the test run only:
# it is never printed, written elsewhere, or passed on a command line. The dashboard signs in with accounts: the script replaces the
# initial fleet account's password (setup.py's Fleet:InitialOperatorPassword) with a random one and adds a read and an operate
# account, whose random passwords reach the test run the same way (FLEET_E2E_{ADMIN,READ,OPERATE}_{NAME,PASSWORD}).
#
# With --previous-agent it also proves that an Agent from the latest release (or release TAG, such as v0.15.2) still works against
# the Server built from this tree. Before building anything, it downloads that release's fleet-agent-linux-amd64 archive from GitHub
# into its own directory, checks the archive against its .sha256 file and, when the release publishes a signed manifest
# (fleet-agent-release.json and .sig), checks the signature against the keys in clients/bins/fleet-agent/release-keys/ and the
# executable against the manifest. It enrolls that Agent as e2e-previous next to the two built from the tree and makes it poll once.
# After the journeys it recreates the Server with a local Git source (fleet.yml and one Skill for e2e-alpha and e2e-previous) and
# rescans. Then it runs both Agents once, up to five times, until each has reported its skills Target as succeeded. It fails if any
# Target failed, if e2e-previous does not report the release's version, or if a skills Target never succeeds.
# It needs network access to api.github.com and github.com, and a linux/amd64 host. GITHUB_TOKEN or GH_TOKEN, when set, is sent to
# api.github.com only, for the higher rate limit. CI runs with it; locally it is off, so the script works without network access.
#
# Needs: Docker with Compose v2, Python 3, Rust (cargo), Node 24 and the dashboard's dependencies (`npm ci` in dashboard/), and
# a browser: PLAYWRIGHT_CHROMIUM_EXECUTABLE, or Playwright's Chromium (`npx playwright install --with-deps chromium`).
#
# Environment:
#   FLEET_E2E_CARGO_TARGET_DIR   reuse this Cargo target directory instead of a temporary one (it is not removed)
#   FLEET_E2E_KEEP=1             same as --keep: leave the stack, images and temporary directory in place (for debugging)
#   FLEET_E2E_PREVIOUS_AGENT     same as --previous-agent[=TAG]: `latest` (or 1) or a release tag; empty or 0 leaves it off
#   FLEET_E2E_RELEASE_REPO       OWNER/REPO whose releases --previous-agent reads (default $GITHUB_REPOSITORY, else jcarcaboso/fleet-manager)
#   FLEET_E2E_LOGS_DIR           when the run fails, write the Compose services' logs to DIR/compose.log before the stack is removed
set -euo pipefail

root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
keep=${FLEET_E2E_KEEP:-}
previous=${FLEET_E2E_PREVIOUS_AGENT:-}
playwright_args=()
while [ $# -gt 0 ]; do
    case "$1" in
        --keep) keep=1 ;;
        --previous-agent) previous=latest ;;
        --previous-agent=*) previous=${1#*=} ;;
        --) shift; playwright_args=("$@"); break ;;
        -h | --help) sed -n '2,/^set -euo/p' "$0" | sed '$d; s/^# \{0,1\}//'; exit 0 ;;
        *) echo "e2e-stack: unknown argument $1" >&2; exit 64 ;;
    esac
    shift
done

case "$previous" in
    '' | 0) previous= ;;
    1 | latest) previous=latest ;;
    v[0-9]*.[0-9]*.[0-9]*) ;;
    *) echo "e2e-stack: --previous-agent takes latest or a release tag such as v0.15.2, not $previous" >&2; exit 64 ;;
esac
if [ -n "$previous" ] && [ "$(uname -s)/$(uname -m)" != Linux/x86_64 ]; then
    echo "e2e-stack: --previous-agent runs the released linux/amd64 Agent and needs a linux/amd64 host" >&2; exit 69
fi

for tool in docker python3 cargo npm openssl git timeout; do
    command -v "$tool" >/dev/null || { echo "e2e-stack: $tool is required" >&2; exit 69; }
done
docker compose version >/dev/null 2>&1 || { echo "e2e-stack: Docker Compose v2 is required" >&2; exit 69; }
[ -d "$root/dashboard/node_modules/@playwright" ] || { echo "e2e-stack: run 'npm ci' in dashboard/ first" >&2; exit 69; }

run_id="$(date +%s)-$(head -c 3 /dev/urandom | od -An -tx1 | tr -d ' \n')"
project="fleet-e2e-$run_id"
server_image="fleet-e2e-server:$run_id"
dashboard_image="fleet-e2e-dashboard:$run_id"
work=$(mktemp -d "${TMPDIR:-/tmp}/fleet-e2e.XXXXXX")
chmod 700 "$work"
deploy="$work/deploy"
agents="$work/agents"
cargo_target=${FLEET_E2E_CARGO_TARGET_DIR:-$work/cargo-target}
started=0

log() { printf 'e2e-stack: %s\n' "$*"; }

# Compose logs for the CI artifact, with anything that looks like a credential masked as in the start-up failure output.
save_logs() {
    [ -n "${FLEET_E2E_LOGS_DIR:-}" ] || return 0
    mkdir -p "$FLEET_E2E_LOGS_DIR"
    (cd "$deploy" 2>/dev/null && docker compose -p "$project" ps -a 2>&1 && docker compose -p "$project" logs --no-color --timestamps 2>&1) \
        | sed -E 's/(token|password|secret)[^ ]*/\1<hidden>/Ig' >"$FLEET_E2E_LOGS_DIR/compose.log"
    log "wrote the Compose logs to $FLEET_E2E_LOGS_DIR/compose.log"
}

cleanup() {
    status=$?
    set +e
    [ "$status" = 0 ] || [ "$started" != 1 ] || save_logs
    if [ -n "$keep" ]; then
        log "leaving the stack in place (project $project, directory $work, images $server_image and $dashboard_image)."
        log "remove it with: (cd $deploy && FLEET_IMAGE=$server_image FLEET_DASHBOARD_IMAGE=$dashboard_image docker compose -p $project -f compose.yaml$([ ! -f "$deploy/compose.source.yaml" ] || echo ' -f compose.source.yaml') down -v --remove-orphans); docker rmi $server_image $dashboard_image; rm -rf $work"
        exit "$status"
    fi
    if [ "$started" = 1 ] || docker compose -p "$project" ps -aq 2>/dev/null | grep -q .; then
        # The override that --previous-agent writes declares the source volume; without it `down -v` would leave that volume behind.
        files=(-f compose.yaml)
        [ ! -f "$deploy/compose.source.yaml" ] || files+=(-f compose.source.yaml)
        (cd "$deploy" 2>/dev/null && FLEET_IMAGE=$server_image FLEET_DASHBOARD_IMAGE=$dashboard_image docker compose -p "$project" "${files[@]}" down -v --remove-orphans >/dev/null 2>&1)
    fi
    docker rmi "$server_image" "$dashboard_image" >/dev/null 2>&1
    rm -rf "$work"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT TERM

# ------------------------------------------------------------------ the previous release's Agent (--previous-agent)
# Downloaded files are untrusted until checked: they go to their own directory, the checks run in an isolated Python (-I) from
# here, and only the verified fleet-agent executable is extracted. The token, if any, goes to api.github.com only, never to the
# download host, and never on a command line.
previous_alias=e2e-previous
previous_bin=
previous_version=
if [ -n "$previous" ]; then
    mkdir -p "$work/previous-agent"
    repo=${FLEET_E2E_RELEASE_REPO:-${GITHUB_REPOSITORY:-jcarcaboso/fleet-manager}}
    log "downloading and verifying the $previous release's linux/amd64 Agent from $repo"
    previous_version=$(python3 -I - "$repo" "$previous" "$work/previous-agent" "$root/clients/bins/fleet-agent/release-keys" <<'PY'
import hashlib, json, os, re, subprocess, sys, tarfile, urllib.error, urllib.request
from pathlib import Path

repo, wanted, out, keys = sys.argv[1], sys.argv[2], Path(sys.argv[3]), Path(sys.argv[4])
ARCHIVE = 'fleet-agent-linux-amd64.tar.gz'

def fail(message):
    sys.exit(f'e2e-stack: previous Agent: {message}')

if not re.fullmatch(r'[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+', repo):
    fail(f'FLEET_E2E_RELEASE_REPO must be OWNER/REPO, got {repo!r}')

def fetch(url, headers, limit, attempts=3):
    for attempt in range(attempts):
        try:
            with urllib.request.urlopen(urllib.request.Request(url, headers=headers), timeout=60) as response:
                data = response.read(limit + 1)
            if len(data) > limit:
                fail(f'{url} is larger than {limit} bytes')
            return data
        except urllib.error.HTTPError as error:
            if error.code < 500 or attempt == attempts - 1:
                fail(f'{url}: HTTP {error.code} {error.reason}')
        except (urllib.error.URLError, TimeoutError) as error:
            if attempt == attempts - 1:
                fail(f'{url}: {getattr(error, "reason", error)} (this option needs network access to GitHub)')

headers = {'User-Agent': 'fleet-e2e-stack', 'Accept': 'application/vnd.github+json', 'X-GitHub-Api-Version': '2022-11-28'}
token = os.environ.get('GITHUB_TOKEN') or os.environ.get('GH_TOKEN')
api_headers = dict(headers, Authorization=f'Bearer {token}') if token else headers
which = 'latest' if wanted == 'latest' else f'tags/{wanted}'
release = json.loads(fetch(f'https://api.github.com/repos/{repo}/releases/{which}', api_headers, 1 << 20))
tag = release.get('tag_name', '')
match = re.fullmatch(r'v(\d+\.\d+\.\d+)', tag)
if not match:
    fail(f'the release tag {tag!r} is not vMAJOR.MINOR.PATCH')
version = match.group(1)
assets = {asset['name']: asset['browser_download_url'] for asset in release.get('assets', [])}
prefix = f'https://github.com/{repo}/releases/download/'

def download(name, limit):
    url = assets.get(name)
    if not url:
        return None
    if not url.startswith(prefix):
        fail(f'{name} is not served from {prefix}')
    data = fetch(url, headers, limit)  # no token: the download redirects to another host
    (out / name).write_bytes(data)
    return data

archive = download(ARCHIVE, 64 << 20)
sidecar = download(ARCHIVE + '.sha256', 4096)
if archive is None or sidecar is None:
    fail(f'{tag} publishes no {ARCHIVE} with a .sha256 file')
fields = sidecar.decode().split()
if len(fields) != 2 or fields[1].lstrip('*') != ARCHIVE or fields[0].lower() != hashlib.sha256(archive).hexdigest():
    fail(f'{ARCHIVE} does not match {ARCHIVE}.sha256')

with tarfile.open(out / ARCHIVE, 'r:gz') as package:
    def member(name, limit):
        for candidate in (name, f'./{name}'):
            try:
                info = package.getmember(candidate)
            except KeyError:
                continue
            if not info.isfile() or info.size > limit:
                fail(f'{name} in {ARCHIVE} is not a regular file of at most {limit} bytes')
            return package.extractfile(info).read()
        fail(f'{ARCHIVE} has no {name}')
    binary = member('fleet-agent', 64 << 20)
    sums = member('SHA256SUMS', 64 << 10).decode()
digest = hashlib.sha256(binary).hexdigest()
if f'{digest}  fleet-agent' not in sums.splitlines():
    fail('fleet-agent does not match the SHA256SUMS in its archive')

manifest = download('fleet-agent-release.json', 64 << 10)
signature = download('fleet-agent-release.json.sig', 4096)
if manifest is not None or signature is not None:
    if manifest is None or signature is None:
        fail(f'{tag} publishes only half of fleet-agent-release.json and its .sig')
    trusted = sorted(keys.glob('*.pem'))
    verified = [key.name for key in trusted if subprocess.run(
        ['openssl', 'pkeyutl', '-verify', '-rawin', '-pubin', '-inkey', str(key), '-in', str(out / 'fleet-agent-release.json'),
         '-sigfile', str(out / 'fleet-agent-release.json.sig')], capture_output=True).returncode == 0]
    if not verified:
        fail(f'the signature of {tag}\'s fleet-agent-release.json does not verify with any key in {keys.name}/')
    document = json.loads(manifest)
    entry = [b for b in document.get('binaries', []) if b.get('os') == 'linux' and b.get('arch') == 'amd64']
    if document.get('name') != 'fleet-agent' or document.get('version') != version or len(entry) != 1:
        fail(f'{tag}\'s signed manifest does not describe fleet-agent {version} for linux/amd64')
    if entry[0].get('sha256') != digest or entry[0].get('size') != len(binary):
        fail(f'fleet-agent in {ARCHIVE} is not the executable {tag}\'s signed manifest lists')
    how = f'the archive checksum and the manifest signed with {verified[0]}'
else:
    how = 'the archive checksum (the release publishes no signed manifest)'

executable = out / 'fleet-agent'
executable.write_bytes(binary)
executable.chmod(0o755)
print(f'e2e-stack: verified {tag} with {how}', file=sys.stderr)
print(version)
PY
)
    previous_bin="$work/previous-agent/fleet-agent"
fi

# ------------------------------------------------------------------ free loopback ports
read -r server_port dashboard_port < <(python3 - <<'PY'
import socket
sockets = [socket.socket() for _ in range(2)]
for s in sockets:
    s.bind(('127.0.0.1', 0))
print(*[s.getsockname()[1] for s in sockets])
PY
)
server_url="https://localhost:$server_port"
dashboard_url="https://localhost:$dashboard_port"

# ------------------------------------------------------------------ images (local tags only, never skorcius/*)
log "building the Server image $server_image (linux/amd64)"
docker build --quiet --platform linux/amd64 -t "$server_image" -f "$root/Dockerfile" "$root" >/dev/null
log "building the dashboard image $dashboard_image"
(cd "$root/deploy/homelab" && FLEET_IMAGE=$server_image FLEET_DASHBOARD_IMAGE=$dashboard_image docker compose -p "$project" -f compose.yaml -f compose.build.yaml build --quiet dashboard >/dev/null)

# ------------------------------------------------------------------ the disposable deployment
mkdir -p "$deploy" "$agents"
python3 "$root/deploy/homelab/setup.py" --directory "$deploy" --host localhost --bind-ip 127.0.0.1 --port "$server_port" --dashboard-port "$dashboard_port" >/dev/null
cp "$root/deploy/homelab/compose.yaml" "$deploy/compose.yaml"
# Two more Operators for the scope journeys, with the read and operate scopes (Fleet:OperatorScopes). Their tokens are random,
# only their SHA-256 digests go into the Server's configuration, and the tokens go to a private file for the test run.
python3 - "$deploy/secrets/server.json" "$work/scope-tokens.env" <<'PY'
import hashlib, json, os, secrets, sys
path, out = sys.argv[1:]
config = json.load(open(path))
fleet = config['Fleet']
tokens = {}
for name, scope in (('e2e-reader', 'read'), ('e2e-operator', 'operate')):
    token = secrets.token_urlsafe(32)
    fleet['Operators'][name] = hashlib.sha256(token.encode()).hexdigest()
    fleet.setdefault('OperatorScopes', {})[name] = scope
    tokens[scope] = token
with open(path, 'w') as f:
    json.dump(config, f, indent=2)
fd = os.open(out, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
with os.fdopen(fd, 'w') as f:
    f.write(f"FLEET_E2E_READ_TOKEN={tokens['read']}\nFLEET_E2E_OPERATE_TOKEN={tokens['operate']}\n")
PY
export FLEET_IMAGE=$server_image FLEET_DASHBOARD_IMAGE=$dashboard_image
log "starting the stack as Compose project $project (Server $server_url, dashboard $dashboard_url)"
started=1
(cd "$deploy" && docker compose -p "$project" up -d --wait --wait-timeout 300 --quiet-pull >/dev/null 2>&1) || {
    (cd "$deploy" && docker compose -p "$project" logs --no-color --tail 40 server dashboard migrate 2>&1 | sed -E 's/(token|password|secret)[^ ]*/\1<hidden>/Ig' >&2)
    echo "e2e-stack: the stack did not become healthy" >&2
    exit 1
}

# ------------------------------------------------------------------ dashboard accounts
# Signs in as the initial fleet account with the password setup.py configured, replaces it, and adds a read and an operate account
# that have already chosen their own passwords, so the journeys start without the forced password change. Passwords go to a
# private file only.
log "preparing the dashboard accounts"
python3 - "$server_url" "$dashboard_url" "$deploy/secrets/tls/ca.pem" "$work/accounts.env" "$deploy/secrets/server.json" <<'PY'
import http.cookiejar, json, os, secrets, ssl, sys, urllib.request
server, dashboard, ca, out, config = sys.argv[1:]
initial = json.load(open(config))['Fleet']['InitialOperatorPassword']
context = ssl.create_default_context(cafile=ca)

def sign_in(name, password, new_password):
    opener = urllib.request.build_opener(urllib.request.HTTPSHandler(context=context),
                                         urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    csrf = None
    def call(method, path, body=None):
        headers = {'Origin': dashboard, 'Accept': 'application/json'}
        if method == 'POST':
            headers.update({'Content-Type': 'application/json', 'X-Fleet-CSRF': csrf})
        data = None if body is None else json.dumps(body).encode()
        with opener.open(urllib.request.Request(server + '/dashboard/api' + path, data, headers, method=method), timeout=30) as response:
            return json.load(response)
    csrf = call('GET', '/csrf')['token']
    session = call('POST', '/login', {'name': name, 'password': password})
    csrf = call('GET', '/csrf')['token']
    if session['mustChangePassword']:
        call('POST', '/account/password', {'currentPassword': password, 'newPassword': new_password})
    return call

accounts = {'ADMIN': ('fleet', secrets.token_urlsafe(24))}
admin = sign_in('fleet', initial, accounts['ADMIN'][1])
for key, name, scope in (('READ', 'e2e-reader', 'read'), ('OPERATE', 'e2e-operator', 'operate')):
    first, final = secrets.token_urlsafe(24), secrets.token_urlsafe(24)
    admin('POST', '/accounts', {'name': name, 'password': first, 'scope': scope})
    sign_in(name, first, final)
    accounts[key] = (name, final)
fd = os.open(out, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
with os.fdopen(fd, 'w') as f:
    for key, (name, password) in accounts.items():
        f.write(f"FLEET_E2E_{key}_NAME={name}\nFLEET_E2E_{key}_PASSWORD={password}\n")
PY

# ------------------------------------------------------------------ the Rust clients
log "building the Rust clients"
CARGO_TARGET_DIR="$cargo_target" cargo build --quiet --manifest-path "$root/clients/Cargo.toml" --bin fleet --bin fleet-agent
fleet_bin="$cargo_target/debug/fleet"
agent_bin="$cargo_target/debug/fleet-agent"
ca="$deploy/secrets/tls/ca.pem"

# The Operator CLI reads FLEET_SERVER_URL and FLEET_OPERATOR_TOKEN; they stay inside these subshells and the test run.
fleet() { (set -a; . "$deploy/operator.env"; set +a; export FLEET_SERVER_URL=$server_url; "$fleet_bin" --ca-cert "$ca" "$@"); }
# Every Agent runs the binary built from the tree except e2e-previous, which runs the release's. Each call has a time limit, so a
# hung Agent fails the run with a message instead of running into the CI job's timeout.
agent() {
    local alias=$1 bin=$agent_bin
    shift
    [ "$alias" != "$previous_alias" ] || bin=$previous_bin
    HOME="$agents/$alias/home" timeout 180 "$bin" --state-dir "$agents/$alias/state" "$@"
}

# Each step returns on failure itself: a caller's `||` turns errexit off inside the function.
enroll() {
    local alias=$1 result=0
    mkdir -p "$agents/$alias/home" "$agents/$alias/state" && chmod 700 "$agents/$alias/state" || return 1
    (umask 077; fleet enrollment create --expires-in-seconds 3600 >"$agents/$alias/enrollment.json") || return 1
    agent "$alias" enroll --server-url "$server_url" --ca-cert "$ca" --alias "$alias" --token-file "$agents/$alias/enrollment.json" --home "$agents/$alias/home" >/dev/null || result=$?
    rm -f "$agents/$alias/enrollment.json"
    return "$result"
}

agent_alias=e2e-alpha
idle_alias=e2e-idle
log "enrolling $agent_alias (runs once) and $idle_alias (never runs)"
enroll "$agent_alias"
enroll "$idle_alias"
agent "$agent_alias" run --once >/dev/null
if [ -n "$previous" ]; then
    log "enrolling $previous_alias with the released Agent $previous_version and running it once"
    enroll "$previous_alias" || { echo "e2e-stack: the released Agent $previous_version could not enroll with this Server" >&2; exit 1; }
    agent "$previous_alias" run --once >/dev/null || { echo "e2e-stack: the released Agent $previous_version could not poll this Server" >&2; exit 1; }
fi

# The hook the disk-refresh journey calls to make an Agent poll once: `agent-run.sh ALIAS`.
hook="$work/agent-run.sh"
cat >"$hook" <<HOOK
#!/usr/bin/env bash
set -euo pipefail
alias=\${1:?usage: agent-run.sh ALIAS}
HOME="$agents/\$alias/home" exec "$agent_bin" --state-dir "$agents/\$alias/state" run --once >/dev/null
HOOK
chmod 700 "$hook"

# ------------------------------------------------------------------ the journeys
# With --keep, the settings are also written to $work/e2e.env (mode 0600, token and passwords included) so that single journeys can be run again
# with `. $work/e2e.env; (cd dashboard && npx playwright test -c playwright.real.config.ts ...)`.
export_settings() {
    set -a; . "$deploy/operator.env"; set +a
    export FLEET_E2E_DASHBOARD_URL=$dashboard_url FLEET_E2E_SERVER_URL=$server_url FLEET_E2E_IGNORE_HTTPS_ERRORS=1
    export FLEET_E2E_OPERATOR_TOKEN=$FLEET_OPERATOR_TOKEN
    . "$work/scope-tokens.env"
    export FLEET_E2E_READ_TOKEN FLEET_E2E_OPERATE_TOKEN
    . "$work/accounts.env"
    export FLEET_E2E_ADMIN_NAME FLEET_E2E_ADMIN_PASSWORD FLEET_E2E_READ_NAME FLEET_E2E_READ_PASSWORD FLEET_E2E_OPERATE_NAME FLEET_E2E_OPERATE_PASSWORD
    export FLEET_E2E_AGENT_ALIAS=$agent_alias FLEET_E2E_IDLE_ALIAS=$idle_alias FLEET_E2E_AGENT_RUN=$hook
    unset FLEET_OPERATOR_TOKEN FLEET_SERVER_URL
}
if [ -n "$keep" ]; then
    (umask 077; export_settings; env | grep '^FLEET_E2E_' | sed -E "s/^([^=]+)=(.*)$/export \1='\2'/" >"$work/e2e.env")
fi
log "running the real-stack journeys"
status=0
(
    cd "$root/dashboard"
    export_settings
    npm run --silent e2e:real -- "${playwright_args[@]}"
) || status=$?
[ "$status" = 0 ] || log "the real-stack journeys failed (exit $status)"
[ -n "$previous" ] || exit "$status"

# ------------------------------------------------------------------ the previous release's Agent receives and reports an Assignment
# This runs after the journeys because the Problems journey needs a Server without a Git source. The source is an environment
# variable, so the Server is recreated with a local bare repository mounted read-only as its source. That repository's one revision
# assigns a Skill both to the Agent built from the tree and to the released one.
check_previous_agent() {
    local source="$work/source" bare="$work/source.git"
    mkdir -p "$source/skills/e2e/hello"
    cat >"$source/fleet.yml" <<YAML
schema: fleet/v1
targets:
  skills:
    base: home
    path: .agents/skills
nodes:
  $agent_alias:
    targets:
      skills:
        groups: [e2e]
  $previous_alias:
    targets:
      skills:
        groups: [e2e]
YAML
    printf -- '---\nname: hello\ndescription: The Skill the real-stack check assigns to every Agent.\n---\n\n# Hello\n' >"$source/skills/e2e/hello/SKILL.md"
    git -C "$source" init --quiet --initial-branch=main
    git -C "$source" add .
    git -C "$source" -c user.name=fleet-e2e -c user.email=fleet-e2e@localhost -c commit.gpgsign=false commit --quiet -m "One Skill for the e2e Agents"
    git clone --quiet --bare "$source" "$bare"
    # Git refuses a repository another user owns, and the Server runs as 1654: a one-shot container copies the repository into a
    # volume that 1654 owns, as the configure service does with the runtime configuration.
    cat >"$deploy/compose.source.yaml" <<YAML
services:
  source:
    image: \${FLEET_IMAGE}
    user: "0:0"
    entrypoint: [/bin/sh, -ec]
    command: ["cp -R /input/. /output/ && chown -R 1654:1654 /output"]
    read_only: true
    network_mode: none
    cap_drop: [ALL]
    cap_add: [CHOWN, DAC_OVERRIDE, FOWNER]
    security_opt: [no-new-privileges:true]
    volumes:
      - $bare:/input:ro,z
      - source:/output
    restart: "no"
  server:
    volumes:
      - source:/srv/fleet-source.git:ro
volumes:
  source: {}
YAML
    local compose=(docker compose -p "$project" -f compose.yaml -f compose.source.yaml)

    log "recreating the Server with a Git source"
    (cd "$deploy" && "${compose[@]}" run --rm --no-deps source >/dev/null 2>&1) || {
        echo "e2e-stack: could not copy the Git source into its volume" >&2
        return 1
    }
    (cd "$deploy" && FLEET_SOURCE_REMOTE=/srv/fleet-source.git "${compose[@]}" up -d --wait --wait-timeout 300 --no-deps server >/dev/null 2>&1) || {
        (cd "$deploy" && docker compose -p "$project" logs --no-color --tail 40 server 2>&1 | sed -E 's/(token|password|secret)[^ ]*/\1<hidden>/Ig' >&2)
        echo "e2e-stack: the Server did not become healthy again with a Git source" >&2
        return 1
    }
    fleet source rescan >/dev/null || { echo "e2e-stack: fleet source rescan failed" >&2; return 1; }
    fleet source status >"$work/source-status.json" || return 1
    python3 - "$work/source-status.json" <<'PY' || return 1
import json, sys
status = json.load(open(sys.argv[1]))
if status.get('outcome') == 'failed' or not status.get('sourceRevision'):
    sys.exit('e2e-stack: the Server did not publish the Git source: ' + json.dumps(status))
print(f"e2e-stack: the Server published source revision {status['sourceRevision']}", file=sys.stderr)
PY

    # Exit 0 when the node's skills Target succeeded and no Target failed, 2 while something is still pending, 1 on a failure.
    cat >"$work/check-node.py" <<'PY'
import json, sys
path, alias, version, final = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4] == 'final'
node = json.load(open(path))
targets = {t.get('name'): t for t in node.get('targets') or []}
reported = (node.get('agent') or {}).get('version')
problems = []
if version and reported != version:
    problems.append(f'reports Agent version {reported!r}, expected {version!r}')
failed = [name for name, t in targets.items() if t.get('state') == 'failed']
if failed:
    problems.append('failed Targets: ' + ', '.join(f"{n} ({targets[n].get('errorCode')})" for n in failed))
done = (targets.get('skills') or {}).get('state') == 'succeeded'
if final or problems or done:
    rows = ', '.join(f"{name}={t.get('state')}" for name, t in sorted(targets.items())) or 'no Targets'
    print(f'e2e-stack: {alias} (Agent {reported}): {rows}', file=sys.stderr)
    for problem in problems:
        print(f'e2e-stack: {alias} {problem}', file=sys.stderr)
    if final and not done and not problems:
        print(f'e2e-stack: {alias} did not complete its skills Target', file=sys.stderr)
sys.exit(1 if problems else 0 if done else 2)
PY

    log "running $agent_alias (this tree) and $previous_alias (release $previous_version) until their skills Targets succeed"
    local round alias result pending
    for round in 1 2 3 4 5; do
        pending=
        for alias in "$agent_alias" "$previous_alias"; do
            agent "$alias" run --once >/dev/null || { echo "e2e-stack: $alias could not run once (round $round)" >&2; return 1; }
            fleet nodes show "$alias" >"$work/node-$alias.json" || return 1
            result=0
            python3 "$work/check-node.py" "$work/node-$alias.json" "$alias" \
                "$([ "$alias" != "$previous_alias" ] || echo "$previous_version")" "$([ "$round" != 5 ] || echo final)" || result=$?
            case $result in 0) ;; 2) pending=1 ;; *) return 1 ;; esac
        done
        [ -n "$pending" ] || { log "the released Agent $previous_version received and reported its Assignments"; return 0; }
        sleep 2
    done
    echo "e2e-stack: the Agents' Assignments did not complete" >&2
    return 1
}
set +e
(set -e; check_previous_agent)
compat=$?
set -e
[ "$compat" = 0 ] || log "the previous-release Agent check failed (exit $compat)"
[ "$status" = 0 ] && exit "$compat"
exit "$status"
