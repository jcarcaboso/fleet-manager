# CLIProxyAPI operations

Fleet can configure Codex, OpenCode, Claude Code, and Antigravity to use one
Workspace CLIProxyAPI endpoint. The source repository selects the endpoint and
which Nodes receive its model catalog. A default model is optional. The API key
stays outside Git and reaches assigned Nodes through their existing mTLS
connection to the Server.

## Server setup

The Server reads the key from the standard .NET configuration setting
`Fleet:CliProxyApiKey`. The homelab Compose file maps
`FLEET_CLIPROXY_API_KEY` from its host environment to
`Fleet__CliProxyApiKey` in the container:

```sh
sed -i 's|^FLEET_IMAGE=.*|FLEET_IMAGE=skorcius/fleet-manager:0.16.0@sha256:08a99145fb469f5520aa801e716bfde189ac79f6fcf949afd01138fa60ed0456|' .env
sed -i 's|^FLEET_DASHBOARD_IMAGE=.*|FLEET_DASHBOARD_IMAGE=skorcius/fleet-manager:dashboard-0.16.0@sha256:dba4c2170e5fbb01c1e9b3c5cac08a186bed461820b6cf797085bc79c8537caa|' .env
export FLEET_CLIPROXY_API_KEY='replace-with-a-dedicated-proxy-key'
export FLEET_CLIPROXY_BASE_URL='https://proxy.home.arpa'
docker compose up -d --wait
```

Also set the allowlist `Fleet:CliProxyAllowedBaseUrls` (an array of HTTPS
origins or `/v1` endpoints, at most 20; Compose maps `FLEET_CLIPROXY_BASE_URL`
to its first entry, `Fleet__CliProxyAllowedBaseUrls__0`). The Server sends the
key to the `cliproxy.base-url` that `fleet.yml` names, and Agents send it to
their assigned endpoint, so without an allowlist anyone who can push to the
source repository can redirect the key to a server they control. With it, a
source scan whose `cliproxy.base-url` is not listed is rejected with
`cliproxy_base_url_not_allowed`, the Server fetches catalogs only from listed
endpoints, and `GET /agent/v1/cliproxy/credential` answers 403
`cliproxy_base_url_not_allowed` to a Node whose current Assignment, perhaps
published before the allowlist, names another endpoint. Without it the Server
keeps the earlier behaviour and logs a warning at startup.

On that 403 the Agent deletes the key it saved in `ai-clients/api-key` (in the Agent state directory) and does
not configure the AI client: the Target fails with `cliproxy_base_url_not_allowed`
(an Attempt failure, or a repair failure for a client already set up), and the
Server does not retry it on its own. For an Antigravity gateway that carries
Fleet's marker, the Agent also removes `gateway.apiKey` from
`~/.gemini/config/config.json` and keeps every other setting; it does not touch
a gateway the user configured. Codex, OpenCode and Claude Code read the key
from the deleted file, so new sessions stop sending it. Running Codex and Claude
Code sessions stop after their refresh interval (Codex re-runs its key command
every 5 minutes; Claude Code caches `apiKeyHelper` output for about 5 minutes).
OpenCode reads the file when it loads its config, and Antigravity may keep the
key it already loaded, so sessions already running can keep sending the key
until they restart. If the endpoint may be untrusted, [rotate the
key](#rotate-the-key).

To fix it, point `cliproxy.base-url` at an allowed endpoint, or add the
endpoint to the allowlist. A failed Attempt then needs `fleet retry <node>
<target>`; a repair failure clears by itself on the Agent's next cycle. Other
failures of the credential route (the Server is unreachable or answers 5xx)
still fall back to the saved key.

Use Server and Agent version 0.6.2 or later for server-side catalog discovery.
Release 0.6.1 requires an explicit model and discovers models on each Node. Upgrade the
Server and all selected Agents before removing `model` from existing YAML.

This is ordinary .NET configuration. A deployment outside the homelab Compose
stack can supply `Fleet__CliProxyApiKey` directly through an environment
variable or another configuration provider. Infisical and other secret managers
can inject either variable. Fleet does not require or call a particular secret
manager API.

Compose also reads variables from `.env`, so storing the key there works. Keep
that file private and out of source control. Container environment variables
are visible to users with access to Docker metadata, so restrict Docker access
and use a dedicated proxy key.

Use `fleet/v2` or `fleet/v3` AI client entries only after compatible Agents are running on every selected Node.
Copy [the CLIProxyAPI manifest example](../../examples/source/fleet-cliproxy.yml)
to `fleet.yml`, then replace its hostname and Node alias. Set `mode: cliproxy`
for each client that should receive the catalog. No model or effort list is
needed. The endpoint must use HTTPS and end at `/v1`.

The Server fetches `/v1/models?client_version=0.154.0`, which requests CLIProxy's
Codex catalog with advertised reasoning efforts and context limits. A background
service discovers two kinds of endpoint within 30 seconds: the `cliproxy.base-url`
of the last accepted source snapshot, and endpoints assigned to active Nodes. It
refreshes each catalog weekly, independently of repository polling and Agent
requests. It only calls CLIProxy when a key and at least one such endpoint are
configured. No enrolled Node is needed: once `fleet.yml` declares the endpoint
and the repository has synced, the dashboard lists its models and accepts a
model selection. A catalog is dropped when neither the source nor a current
Assignment uses its endpoint.
The catalog is cached in memory; a Server restart triggers fresh discovery.
The Server also keeps the source's endpoint in memory and reads it again from
the repository scan at startup. Until that scan succeeds, only assigned
endpoints have a catalog.
Assigned Nodes retrieve the cached catalog from
`GET /agent/v1/cliproxy/models?clientRouting=true` over mTLS during their normal
reconciliation. Older Agents request the endpoint without the routing flag.
Catalog changes do not require a YAML commit. The response includes the endpoint
so an Agent cannot apply a catalog from a different Assignment.

### Codex context limits

The Server preserves `context_window`, `max_context_window`, and
`auto_compact_token_limit` from the proxy catalog. The Agent caches these values
per model and writes them into Codex's generated catalog. The default context
window and maximum override window stay separate; Fleet does not replace the
default with the larger maximum. Invalid limits fail the refresh and retain the
last valid catalog.

When the proxy leaves the compaction threshold null, Codex derives it from the
context window. For example, a 272,000-token default window gives a
244,800-token automatic-compaction threshold in
[Codex 0.160.0](https://github.com/openai/codex/blob/rust-v0.160.0/codex-rs/protocol/src/openai_models.rs).
Fleet does not invent limits for legacy catalogs that advertise only model IDs.
It leaves
local `model_context_window` and `model_auto_compact_token_limit` overrides
untouched.

Upgrade proxy-assigned Agents before the Server, or upgrade both together.
Older Agents reject the added catalog fields and retain their previous catalog.
Existing Agent caches remain readable but gain no context limits until a
successful refresh from the updated Server. Refresh models in the dashboard,
wait for successful Node reconciliation, and restart existing Codex sessions to
load the corrected catalog. This prevents missing compaction safeguards; it
does not by itself recover an already oversized conversation or fix every
stream disconnect. Try native `/compact` after reloading the limits, or preserve
the original conversation and start a fresh thread with a short handoff if
compaction fails.

### Refresh and model selection

Set `Fleet__CliProxySyncIntervalSeconds` to change the refresh interval, in
seconds. The default is `604800`, or seven days; the accepted range is 10 seconds
to 30 days. In the homelab Compose deployment, set
`FLEET_CLIPROXY_SYNC_INTERVAL_SECONDS` in `.env` and recreate the Server.
This setting belongs to Server configuration, not `fleet.yml`.

The dashboard has a separate **Refresh models** action and displays model counts,
last successful refresh, next refresh, and failures. The **Model selection** panel
groups the current catalog by model family and AI client for each proxy endpoint.
Operators can turn off a family or individual models, change which clients get
each group, then save the selection. Fleet persists the
selection on the Server and sends only selected models to assigned Agents on their
next poll. At least one model must remain selected; a model pinned as a client's
default in `fleet.yml` must stay selected and routed to its assigned client.

Selections follow the live catalog rather than a fixed model list. A new model in
an existing family inherits that family's setting unless it has an individual
override. A newly discovered family follows the **Enable newly discovered families
by default** setting. Removed models no longer appear in the dashboard or Agent
catalog, but their saved override takes effect again if the same ID returns.
The selection is preserved across Server restarts and can be changed without a
repository commit. The dashboard reloads and asks for review if another operator
saved a selection first. If catalog churn leaves no selected model, the Agent
endpoint returns 503 so Nodes retain their last valid catalog until the
selection or upstream catalog is corrected.

Operators can also call
`GET /operator/v1/cliproxy/status` and `POST /operator/v1/cliproxy/refresh` with
Operator authentication. Dashboard refresh requires the normal session and CSRF
token. A manual refresh bypasses the scheduled deadline.

Failed upstream refreshes retain the previous catalog and retry after one
minute. Until initial discovery succeeds, the Agent model endpoint returns 503.
Agent polling never triggers an upstream fetch. With no repository changes,
Agents still reconcile active AI-client Assignments and update the CLI catalogs.
If initial client setup fails with `ai_client_reconcile_failed`, the Server
creates a new Attempt on a later poll after a backoff: one minute after the
first failed Attempt, doubling with each further failure up to one hour, so a
client that keeps failing adds about 24 Attempts a day. An Operator retry
starts the backoff again: only failures after it count. The existing
Assignment and desired revision remain unchanged, and failed Attempts stay in
history until rollout history retention removes the superseded Assignment. Pending work takes priority over retries. Fix persistent configuration
or ownership failures to stop repeated failed Attempts.

Codex receives effort choices in its catalog; OpenCode receives model variants.
Fleet updates an existing `~/.config/opencode/opencode.jsonc`, because OpenCode
loads it after `.json`. If no JSONC file exists, Fleet uses `opencode.json`.
Comments and unrelated settings are preserved. Adding a JSONC override after
Fleet has already taken ownership of a JSON config can cause an ownership
conflict; resolve the configuration change before retrying.

Claude Code uses `~/.claude/settings.json`. Fleet manages `model`,
`env.ANTHROPIC_BASE_URL`, and `apiKeyHelper`, which reads the private Agent
credential file without placing the key in settings. Claude appends `/v1/messages`,
so Fleet removes `/v1` from its base URL. Other settings and native login files
remain unchanged. Remove conflicting `ANTHROPIC_AUTH_TOKEN`, `ANTHROPIC_API_KEY`,
or `ANTHROPIC_MODEL` entries from the settings environment before enabling the
proxy. Shell environment overrides must also be cleared locally. Switching to
`native` restores the previous Fleet-owned settings.
Upgrade both Server and Agent to a build with Claude connection support before
adding `ai-clients.claude` to the manifest.

Antigravity uses `~/.gemini/config/config.json`. Fleet owns the top-level
`gateway` and `models` keys and preserves every other setting in the file. With
`wireProtocol: "openai"`, the gateway posts to `/v1/chat/completions`, so Fleet
strips `/v1` from the base URL for `gateway.url`. Antigravity cannot read a key
file, expand variables, or run a helper command: Fleet injects the literal proxy
key from its private `ai-clients/api-key` file as `gateway.apiKey` into a 0600 config
(an existing file with a looser mode is made 0600 too), and excludes the key from drift comparison so a rotation rewrites the file
without a false ownership conflict. Fleet marks the block with
`customHeaders.X-Fleet-Managed: cliproxy`, and returning to `native` restores
the previous settings. When the Server refuses the key for the assigned
endpoint, Fleet removes `gateway.apiKey` from its block. Google's Enterprise Gateway docs name
`~/.antigravity/settings.json` as the user gateway file, while the App's general
user config and the Router proxy integration use `~/.gemini/config/config.json`.
Fleet writes the latter so the gateway config sits beside the personal Skills
directory `~/.gemini/config/skills`; confirm which file your Antigravity build
reads, since a later version may mirror the block to both.

Older proxies that return only model identifiers still work, but Fleet does not
invent effort choices when the proxy omits them. The upstream response behavior
is defined by CLIProxy's [model handler](https://github.com/router-for-me/CLIProxyAPI/blob/main/sdk/api/handlers/openai/openai_handlers.go).

An optional `model` pins the client's default to an advertised identifier. When
omitted, Fleet keeps the locally selected proxy model if available, otherwise
selects the first advertised model. Users can change the selection without a
Fleet ownership conflict. Reasoning effort selection remains local to the client.

Model routing has four groups, matched by case-insensitive model ID prefixes:

| Group | Default clients |
|---|---|
| Claude (`claude-`) | Claude Code |
| GPT (`gpt-`) | Codex and OpenCode |
| Gemini (`gemini-`) | Antigravity |
| Other (all remaining IDs) | OpenCode |

Gemini models form a separate group that defaults to Antigravity only: until its
route is edited, they are not offered to Codex, OpenCode, or Claude Code. Use the
client checkboxes to change a group's destinations, or **Publish to all** to
select every client. Models still need to be selected within the group.
A saved setting that previously shared Claude models continues to share those
models unless the Claude route is edited. Agents that have not announced the
`antigravity` capability keep the legacy three-key catalog: Gemini models fall
back to the `other` route, and Antigravity is never one of their clients. Agents
cache routing with the model catalog for offline use. If a client has no eligible
models, reconciliation reports an error and keeps its previous settings.

Upgrade both Server and Agents to apply these routes. Before upgrading, check
for `fleet.yml` pins that need a non-default route. Older Agents still use the
legacy catalog behavior. Claude Code 2.1.242 and later can show the routed
models in `/model` through Fleet's managed `modelPicker` setting. Older Claude
Code versions receive the routed default but not the picker. Switching to
native restores the previous picker along with the other Fleet-owned settings.
Routing controls Fleet's generated configuration, not access to the proxy or
compatibility with a client's API protocol.

The first proxy reconciliation fails if the Node cannot retrieve the key or a
valid non-empty model list from the Server. A later model-fetch failure keeps
the last valid catalog for that endpoint on both the Server and Node. Codex and
OpenCode read the Node-local key file at request time. Claude Code reads it
through its credential helper and may cache the result. Fleet does not read or
change any client's OAuth store.

## Rotate the key

CLIProxyAPI should accept the old and new keys during rotation. This avoids an
inference outage while Nodes wait for their next Fleet poll.

1. Add the new key to CLIProxyAPI while the old key remains valid.
2. Update `FLEET_CLIPROXY_API_KEY` in the environment that starts Compose, or
   update `Fleet__CliProxyApiKey` in the Server's configuration source.
3. Recreate the Server so it reads the new setting:

   ```sh
   docker compose up -d --no-deps --force-recreate server
   ```

4. Wait at least one Agent poll interval. Confirm that every proxy-assigned Node
   reports successful reconciliation and can make a client request.
5. Remove the old key from CLIProxyAPI.

No `fleet.yml` change is needed. Do not remove the old proxy key before all
Nodes have refreshed. An offline Node keeps its previous owner-only key and
model cache until it reconnects.

To disable proxy use on a Node, publish `mode: native` for each managed client,
or remove its `ai-clients` entry. A removed proxy-managed entry receives a
native restoration Assignment before Fleet stops managing its connection.
The Agent restores the original Fleet-owned configuration fields and leaves
OAuth credentials untouched. After all proxy Assignments are gone, remove the
key from its actual source. That might be the launching shell, `.env`, or a
secret manager. Then recreate the Server:

```sh
docker compose up -d --no-deps --force-recreate server
```

## Problems

The dashboard's **Problems** page, `GET issues` in the
[Operator API](operator-api.md) and `fleet doctor` list the same issues. They
check current assignments and Server records. They identify missing CLIProxy
credentials only when active Nodes require them, initial discovery still
waiting, failed upstream refreshes, missing or failed repository sync, stale
Node check-ins, and failed current Assignments. CLIProxy issues cover only
endpoints with a current Assignment. A failed refresh of an endpoint that no
Node uses yet appears on the **Models** page and in `GET cliproxy/status`, not
as a Problem. Each issue includes a recovery
step and the `fleet` commands that inspect or fix it. Revoked Nodes and
historical assignment failures are excluded.

The list is read again after correcting configuration and after repository and
model refresh actions. A failed request shows an explicit error rather than an
all-clear result. The route requires Operator authentication and never returns
secret values or raw error bodies. It cannot inspect a remote secret manager;
that check still requires service logs on the affected machine.

## Diagnose a missing client configuration

- Check the actual running Agent version and service executable, not only
  `fleet-agent --version`. An upgraded Homebrew binary does not replace an
  already running process; restart its service. Older binaries earlier on
  `PATH` can also hide the installed version.
- Confirm the Node has a current `ai-client/opencode`, `ai-client/codex`,
  `ai-client/claude`, or `ai-client/antigravity` Assignment, and inspect its
  latest attempt result and Agent logs. Antigravity Assignments are delivered
  only to Agents that announce the `antigravity` capability.
- Check model-sync status. `credential_unavailable` means the Server has no
  `Fleet:CliProxyApiKey`; a repository assignment alone cannot supply it.
- Check `~/.config/opencode/opencode.jsonc` as well as `.json`. The JSONC file
  takes precedence. Fleet ownership conflicts leave both files intact.
- For Antigravity, check `~/.gemini/config/config.json` and confirm which gateway
  file the running App build actually reads (see the config-path caveat above).

## Failure and recovery checks

- A revoked Node cannot poll or retrieve the shared proxy key. Revoke the proxy
  key too if that Node may have copied it while authorized.
- A malformed, empty, oversized, redirected, or unavailable model response
  cannot replace a valid cached catalog. Initial setup still fails closed.
- Fleet refuses unexpected changes to fields it owns. Resolve that ownership
  conflict explicitly instead of deleting its receipt.
- Journals complete a configuration write interrupted between the client file
  and receipt update. Links, hard-linked state, and special files fail closed.
- A compromised Server OS, assigned Node account, or proxy key can expose the
  shared key. Use a dedicated key with only the proxy permissions Fleet Nodes
  need.

The opt-in [container compatibility check](../../scripts/check-cliproxy-clients.sh)
runs pinned Codex and OpenCode clients against an endpoint without copying the
key into either generated config. Run it after proxy upgrades and before a Fleet
release. It makes real model requests and may incur provider cost.

## Release checklist

- Roll out the compatible Agent before publishing any `ai-clients` entry.
- Exercise `unmanaged -> cliproxy -> native -> cliproxy` for both clients on a
  clean home and a home with unrelated TOML or JSONC settings.
- Exercise key overlap and rotation, proxy outage, malformed model data,
  concurrent edits, interrupted writes, and Node revocation.
- Search the source tree, generated Assignments, Bundles, PostgreSQL dump,
  issue responses, and logs for a unique test-key marker. It must be absent.
- Confirm that native restoration leaves Codex `auth.json` and OpenCode's
  credential store byte-for-byte unchanged.
- Back up the deployment's private configuration according to local policy and
  test PostgreSQL restore separately. A database dump does not contain the
  proxy key.

## End-to-end verification

Run `python3 scripts/smoke-cliproxy-sync.py --image LOCAL_IMAGE --agent PATH_TO_FLEET_AGENT`
with a Server image and Agent built from the same checkout. The test uses a
disposable Docker stack, a TLS CLIProxy fixture, and a real enrolled Agent. It
checks initial failure and recovery without a source commit, scheduled refresh
while the Agent is stopped, manual
refresh, model and effort changes in Codex and OpenCode JSONC without a source
revision change, outage retention, and native restoration. It makes no inference
requests and removes its containers and volumes afterward.
