# Operator API (device dashboard, phase 1)

This is the contract shared by the Server, the dashboard and the `fleet` CLI for
phase 1 of the [device dashboard plan](../plans/device-dashboard.md). Every
route below exists under both prefixes:

| Prefix | Auth | Client |
|---|---|---|
| `/operator/v1` | `Authorization: Bearer <token>` | `fleet` |
| `/dashboard/api` | `__Host-Fleet-Session` cookie from an account sign-in (see [Dashboard accounts](#dashboard-accounts)); non-GET requests also need `Origin: <Fleet:DashboardOrigin>` and the CSRF token. Called cross-origin, with [CORS](operations-hardening.md#dashboard-origin-cors-and-csrf), by the separate dashboard | dashboard |

Each handler is written once and mapped into both groups. Existing routes keep
their current paths, shapes and behaviour unless this document says otherwise.
The Agent protocol (`/agent/v1`) does not change in phase 1.

## Conventions

- JSON uses camelCase properties. Enums are snake_case strings, matching
  `WireJson`: `fresh`, `stale`, `never_contacted`; `pending`, `applying`,
  `succeeded`, `failed`, `superseded`.
- Timestamps are ISO 8601 UTC strings. Absent values are `null`, never omitted.
- Lists return `{ "items": [...], "nextCursor": null | "<opaque>" }`. They
  accept `limit` (1 to 100, default 100; other values return 400
  `invalid_request`) and `after` (cursor).
- `GET desired-revisions`, `GET rollouts` and `GET audit` also accept
  `order=newest`: newest first by `acceptedAt`, `createdAt` and `recordedAt`
  respectively, with ties broken by ID and a `(timestamp, id)` cursor. Without
  `order`, they keep their existing ID ordering. A cursor is valid only with the
  `order` it came from.
- `{node}` is a Node ID (UUID) or an exact, case-sensitive alias in the
  Operator's Workspace, sent as one percent-encoded path segment. The Server
  decodes the segment from the raw request target, so `rack%2FA` means the
  alias `rack/A` and `a%252Fb` means the alias `a%2Fb`. A raw path that does not
  decode to the matched route, such as one with `.` or `..` segments, returns
  400 `invalid_request`. A UUID-shaped value is
  resolved as an ID first. Revoked
  Nodes resolve too, except where a route says otherwise.
- Errors return the HTTP status with `{ "code": "snake_case", "message": "..." }`.
  Messages never contain tokens, source content or file contents. Codes used
  here: `node_not_found` (404), `target_not_found` (404), `target_not_failed`
  (409), `node_revoked` (409), `insufficient_scope` (403), `invalid_request` (400),
  `enrollment_link_not_found` (404). Every route under both prefixes uses this
  shape for errors, including existing routes that returned `{ "code" }`.

## Operator scopes

Each Operator credential has one scope. `admin` includes `operate`, which
includes `read`.

| Scope | Allows |
|---|---|
| `read` | Every `GET` route |
| `operate` | Retry, source rescan, CLIProxy refresh, CLIProxy model selection |
| `admin` | Enrollment tokens and links, Node rename, revoke and remove, credential revoke |

Configuration: `Fleet:OperatorScopes:<operator-name>` = `read` | `operate` |
`admin`. A credential without an entry is `admin`, so existing deployments keep
their current behaviour. An unknown scope value fails Server startup
validation. The scope is checked for bearer tokens and dashboard sessions; the
session stores the account's scope at login. A denied request returns 403 `insufficient_scope`.
`GET session` returns `{ "actor": "...", "scope": "admin", "mustChangePassword": false }`.

## Dashboard accounts

The dashboard signs in with an account name and password, not with an Operator
token. Operator tokens authenticate `/operator/v1` only. Accounts are stored in
the database (`operator_accounts`), with PBKDF2-SHA256 password hashes (600,000
iterations, random salt). Names are 1 to 64 characters of `a-z`, `0-9`, `.`,
`_` and `-`, starting with a letter or digit (so never `.` or `..`, which a URL
path would resolve), compared in lowercase; the name is the actor in audit events.
Passwords have 10 to 256 characters.

While the Workspace has no account, the Server creates `fleet` with the `admin`
scope at startup (or, if the database was not migrated yet, at the first sign-in
attempt). Its password is `Fleet:InitialOperatorPassword` when that is set
(10 to 256 characters; `setup.py` generates one). Otherwise the Server generates
a random one-time password, stores only its hash, and logs it once at Warning
level as `InitialPassword`; this includes an upgrade from a release that used
Operator tokens for the dashboard. There is no known default password. Releases
0.11.0 to 0.15.2 created `fleet` with the password `fleet`; while that account
still has it (it has not chosen its own password), the Server replaces it the
same way, at startup or at the first sign-in attempt, and rotates the account's
security stamp, which ends its sessions. A sign-in with `fleet`/`fleet` is
refused. Remove
`Fleet:InitialOperatorPassword` from the configuration once the account has
chosen its own password; otherwise it is used only to create the initial account or to replace the old password `fleet`. Like every new account and
every admin password reset, it must change its password first: until then every
route except `GET session`, `POST logout` and `POST account/password` returns
403 `password_change_required`.

Each account has a security stamp. Changing an account's password, scope or
deleting it rotates the stamp, which ends that account's other sessions; a
user's own password change keeps the session that made it. The admin routes
check the signed-in account again after they take the account lock, so a request
that was already waiting cannot act with a scope or session that was removed
meanwhile: it fails with 401 `unauthorized` or 403 `insufficient_scope`.

| Route | Scope | Body | Result |
|---|---|---|---|
| `POST login` | none | `{ "name", "password" }` | `{ "actor", "scope", "mustChangePassword" }`; 401 `unauthorized` |
| `POST account/password` | signed in | `{ "currentPassword", "newPassword" }` | session shape; 400 `invalid_current_password`, `invalid_password` |
| `GET accounts` | admin | | `{ "items": [{ "name", "scope", "mustChangePassword", "createdAt", "updatedAt" }] }`, sorted by name |
| `POST accounts` | admin | `{ "name", "password", "scope" }` | 201 with the account; 400 `invalid_account_name`, `invalid_password`, `invalid_scope`; 409 `account_exists` |
| `POST accounts/{name}/scope` | admin | `{ "scope" }` | the account; 409 `last_admin` |
| `POST accounts/{name}/password` | admin | `{ "password" }` | the account, which must change the password again |
| `POST accounts/{name}/delete` | admin | `{}` | `{ "deleted": true }`; 409 `cannot_delete_self`, `last_admin` |

Unknown names return 404 `account_not_found`. These routes exist only under
`/dashboard/api`. Login and own password changes share the per-address sign-in
rate limit (20 per minute), which is separate from the enrollment and renewal
limit, so Nodes behind the same address cannot use it up. Changes are audited as `account.created`,
`account.scope_changed`, `account.password_reset`, `account.deleted` and
`account.password_changed`, and sign-ins as `account.signed_in` and
`account.sign_in_failed`. These events carry `"account"`, the account they are
about (`null` when a sign-in names no account), and `"detail"`: the scope for
`account.created` and `account.deleted`, `"read -> operate"` for a scope change,
otherwise `null`. A failed sign-in records the name that was tried as the actor,
or `unknown` when it is not a valid name. Passwords are never recorded.

## Nodes

### `GET nodes` (extended)

Existing fields are unchanged; new fields are added. Revoked Nodes are listed
with `"revoked": true` and `"freshness"` computed as today.

```json
{
  "items": [{
    "nodeId": "00000000-0000-0000-0000-000000000001",
    "name": "studio-mini",
    "revoked": false,
    "lastContactAt": "2026-10-25T14:29:10Z",
    "freshness": "fresh",
    "platform": "macos",
    "enrolledAt": "2026-09-01T10:00:00Z",
    "revokedAt": null,
    "credentialNotAfter": "2026-10-30T09:00:00Z",
    "targets": { "pending": 0, "applying": 0, "succeeded": 4, "failed": 1, "superseded": 0 },
    "currentRevision": "a3f9c21d0c5b4e8f9a1b2c3d4e5f60718293a4b5"
  }],
  "nextCursor": null
}
```

- `targets` counts the Node's current Assignments by state.
- `currentRevision` is the source revision of the newest desired revision among
  the Node's current Assignments, or `null`.
- `credentialNotAfter` is from the newest non-revoked credential, or `null`.

### `GET nodes/{node}`

```json
{
  "nodeId": "…",
  "name": "studio-mini",
  "platform": "macos",
  "enrolledAt": "…",
  "lastContactAt": "…",
  "freshness": "fresh",
  "revoked": false,
  "revokedAt": null,
  "credential": {
    "credentialId": "…",
    "notBefore": "…",
    "notAfter": "…",
    "revokedAt": null,
    "revokedBy": null,
    "renewals": 6
  },
  "targets": [{
    "name": "ai-client/claude",
    "kind": "ai-client",
    "base": "home",
    "path": ".claude",
    "assignmentId": "…",
    "state": "failed",
    "assignedAt": "…",
    "desiredRevision": { "desiredRevisionId": "…", "sourceRevision": "…", "acceptedAt": "…" },
    "lastSucceededRevision": "51c0d8a…",
    "latestAttempt": { "attemptId": "…", "state": "failed", "errorCode": "ai_client_reconcile_failed", "diagnostic": null, "updatedAt": "…" },
    "failedAttempts": 3,
    "firstFailedAt": "…",
    "skills": [],
    "file": null,
    "aiClient": { "client": "claude", "mode": "cliproxy", "baseUrl": "https://proxy.home.arpa", "model": "claude-sonnet-5-5" }
  }],
  "summary": { "pending": 0, "applying": 0, "succeeded": 4, "failed": 1, "superseded": 0 }
}
```

- `credential` is the newest credential, revoked or not. `renewals` is the
  Node's credential count minus one. `null` only if the Node has none.
- `targets` holds one entry per current Assignment, ordered by name.
- `kind` is the part of `name` before `/`, or `skills`.
- `lastSucceededRevision` is the source revision of the newest Assignment for
  this Node and Target name whose state is `succeeded`, current or not, or
  `null`.
- `failedAttempts` and `firstFailedAt` cover the current Assignment only.
- `skills` is `[{ "name", "bundleDigest" }]` in manifest order. `file` is
  `{ "name", "bundleDigest" }` (`bundleDigest` is `null` for a removal) or
  `null`. `aiClient` is `{ "client", "mode", "baseUrl", "model" }` or `null`.

### `GET nodes/{node}/attempts`

Newest first, across all Targets and Assignments, paged.

```json
{ "items": [{
  "attemptId": "…", "assignmentId": "…", "rolloutId": "…",
  "targetName": "skills", "sourceRevision": "…",
  "state": "failed", "errorCode": "lock_failed", "diagnostic": null, "updatedAt": "…"
}], "nextCursor": null }
```

Optional filter: `target=<target name>`.

### `GET nodes/{node}/checkins`

Polls received per UTC hour, oldest first, for the last `hours` hours
(1 to 168, default 168). Hours without polls are included with `polls: 0`.

```json
{ "hours": 168, "buckets": [{ "hour": "2026-10-25T13:00:00Z", "polls": 59 }] }
```

The Server increments a `node_checkins (node_id, hour, polls)` row on every
successful `/agent/v1/poll`, using an upsert. Recording is best effort: it runs
after the Assignment is found, in its own short transaction with a 500 ms lock
timeout, and a failure is logged and ignored, so a check-in can never fail a poll
or hold back an Assignment. History maintenance deletes rows
older than 7 days, independently of the opt-in history retention policy.

### `POST nodes/{node}/retry` (scope `operate`)

Body: `{ "target": "ai-client/claude" }`.

Re-queues the Node's current failed Assignment for that Target: the Assignment
becomes `pending` and a new `pending` Attempt is added, exactly like
the Server's automatic retry. The Agent applies it on its next poll. Response:
`{ "assignmentId": "…", "attemptId": "…", "state": "pending" }`. Writes an
`assignment.retry_requested` audit event with the Node ID.

Errors: unknown Target `target_not_found`; the current Assignment is not
`failed`: `target_not_failed`; revoked Node: `node_revoked`.

The Server also retries on its own a current Assignment whose latest Attempt
failed with `ai_client_reconcile_failed` or `bundle_download_failed`: a later
poll of the Node adds a new `pending` Attempt one minute after the first
failure, doubling with each further failed Attempt up to one hour, so a Target
that keeps failing adds about 24 Attempts a day. Pending work on the Node takes
priority. An Operator retry starts the backoff again: only failures after it
count. Every other failure stays `failed` until an Operator retry or a new
publication. Pending work the Agent cannot receive, such as an Antigravity
Target on an Agent without that capability, does not hold up the retry.

Each automatic retry of a download that keeps failing costs the Node a few
minutes of failing cycles: the Agent tries to prepare the Assignment five
times, backing off between tries, before it reports
`bundle_download_failed`, and the Server then retries at most once an hour. A
download that fails its integrity check (schema or size) is reported under the
same code and retried the same way.

### Existing Node mutations

`POST nodes/rename`, `POST nodes/{id}/revoke` and `POST nodes/{id}/remove`
(body `{ "alias": "<current alias>" }` as confirmation) are available under both
prefixes with scope `admin`. Their bodies and responses are unchanged.

## Issues and errors

### `GET issues`

The structured list of open problems. It replaced the original dashboard's
`GET diagnostics`, which has been removed.

```json
{ "items": [{
  "id": "assignment_failed:<nodeId>:skills",
  "code": "assignment_failed",
  "severity": "error",
  "title": "studio-mini: skills failed",
  "detail": "…",
  "action": "…",
  "section": "nodes",
  "errorCode": "lock_failed",
  "nodeId": "…",
  "nodeName": "studio-mini",
  "target": "skills",
  "since": "…",
  "commands": ["fleet nodes show studio-mini", "fleet explain lock_failed", "fleet retry studio-mini skills"]
}] }
```

- `id` is stable for the same underlying problem: `code`, plus Node ID and
  Target where they apply.
- `severity` is `error` or `warning`. Errors come first, then by Node name and
  Target.
- `errorCode`, `nodeId`, `nodeName`, `target` and `since` are `null` when they
  do not apply. `since` is the first failed Attempt of the current Assignment,
  or the last contact for a stale Node.
- Stale Nodes produce one `node_not_contacting` issue each, rather than one
  combined issue.
- `commands` holds `fleet` command lines that inspect or fix the issue. It may
  be empty.
- Not paged. The Server returns at most 200 issues.

### `GET errors`

The error catalog for every Agent error code and every issue code.

```json
{ "items": [{
  "code": "lock_failed",
  "source": "agent",
  "title": "Another process holds the Target lock",
  "explanation": "…",
  "fix": ["…", "…"]
}] }
```

`source` is `agent`, `server` or `issue`. The catalog covers at least:
`invalid_assignment`, `unsupported_schema`, `target_changed`,
`recovery_failed`, `target_relocation_not_supported`, `ownership_conflict`,
`owned_skill_drift`, `non_regular_entry`, `missing_owned_skill`,
`malformed_bundle`, `lock_failed`,
`invalid_target`, `invalid_state_directory`, `invalid_skill_name`,
`invalid_home`, `invalid_digest`, `invalid_bundle_path`, `filesystem_escape`,
`duplicate_skill`, `corrupt_receipt`, `bundle_size_mismatch`,
`bundle_path_collision`, `bundle_limit_exceeded`, `bundle_digest_mismatch`,
`assignment_superseded`, `ai_client_reconcile_failed`, and every `code` that
`GET issues` can return. `GET errors/{code}` returns one entry or 404
`invalid_request`.

## Source, rollouts and audit

| Route | Notes |
|---|---|
| `GET source/status` | Existing response, now under both prefixes |
| `GET source/scans` | Newest first, paged: `{ "scanId", "sourceRevision", "outcome", "code", "diagnostic", "observedAt", "requestedBy" }`. `outcome` is `accepted`, `unchanged`, `invalid` or `failed`. A snapshot that passes source validation but that the Server refuses to publish, such as a moved Target path (`target_relocation_not_supported`) or a Node removed during the scan (`unknown_node`), is `invalid` with that code and message; `failed` with `source_scan_failed` covers Git, I/O and other unexpected errors |
| `POST source/rescan` | Scope `operate`. Unchanged |
| `GET desired-revisions` | Existing response, now under both prefixes |
| `GET rollouts` | Existing response, now under both prefixes |
| `GET rollouts/{id}/attempts` | Existing response, now under both prefixes |
| `GET warnings` | Existing response, now under both prefixes, plus optional `revision={desiredRevisionId}` filter (any other value returns 400 `invalid_request`) |
| `GET audit` | Existing response, plus optional `node={node}` filter. Items gain `"nodeName"` (`null` if the Node was removed), and `"account"` and `"detail"` for dashboard account events (otherwise `null`) |

## Enrollment

| Route | Scope | Notes |
|---|---|---|
| `GET enrollment-links` | `read` | Newest expiry first, paged: `{ "id", "alias", "expiresAt", "consumedAt", "revokedAt", "revokedBy", "nodeId", "state" }`. `state` is `active`, `consumed`, `expired` or `revoked`. Tokens and links are never returned |
| `GET enrollment-links/{id}` | `read` | One item in the same shape, or 404 `enrollment_link_not_found` |
| `POST enrollment-links` | `admin` | Existing dashboard route, now under both prefixes. Body `{ "alias", "expiresInSeconds" }` |
| `POST enrollment-links/{id}/revoke` | `admin` | Existing, now under both prefixes |
| `POST enrollment-tokens` | `admin` | Existing bearer route, now under both prefixes |
| `POST credentials/{id}/revoke` | `admin` | Existing bearer route, now under both prefixes |

## CLIProxy

| Route | Scope |
|---|---|
| `GET cliproxy/status` | `read` |
| `GET cliproxy/selection` | `read` |
| `POST cliproxy/selection` | `operate` |
| `POST cliproxy/refresh` | `operate` |

Bodies and responses are unchanged.

## Dashboard address and enrollment page

The Server no longer serves the dashboard. `GET /`, `GET /dashboard` and any
`GET /dashboard/...` path that is not under `/dashboard/api` answer `302` with
`Location: <Fleet:DashboardOrigin>`, or `404 { "code": "dashboard_not_configured",
"message": "..." }` while `Fleet:DashboardOrigin` is empty. The old
`/dashboard/{file}` asset route is gone. `/enroll` is unchanged and serves its
script and stylesheet at exactly `/enroll/enroll.js` and `/enroll/enroll.css`;
no other `/enroll/...` path exists. The dashboard application is built and
served by its own container (see [operations hardening](operations-hardening.md)).

## Phase 2: attempt detail

Phase 2 adds a bounded description of why an Attempt failed. The Agent sends
it on a new route, so the existing `/agent/v1` shapes stay unchanged.

### `POST /agent/v1/attempts/{attemptId}/detail` (Node mTLS)

```json
{ "diagnostic": "lock is held by process 4121 since 2026-10-25T13:14:58Z", "path": ".claude/settings.json", "step": "lock" }
```

- `diagnostic` is required: 1 to 2048 characters (UTF-16 code units, as .NET
  counts) after the Agent removes control characters other than `\n` and `\t`,
  replaces the user's home directory with `~` and its state directory with
  `<state-dir>` (whole path components only), and replaces any other absolute
  path with `<path>/<last component>`. It describes the failure,
  never file contents, credentials, tokens, CLIProxy keys or environment values.
- `path` is optional, at most 512 characters, relative to the Target base
  (for example `.agents/skills/incident-runbook/SKILL.md`). It never starts
  with `/` or contains `..` segments.
- `step` is optional and is one of `lock`, `download`, `verify`, `stage`,
  `activate`, `recover`, `receipt`, `configure`, `validate`.
- The Attempt must belong to the authenticated Node and be `failed`.
  Responses: 204 on success, including a repeat; 404 `attempt_not_found` if
  the Attempt is unknown or belongs to another Node; 409 `attempt_not_failed`
  if it is not failed; 400 `invalid_request` for invalid fields. The latest
  accepted detail replaces earlier detail for that Attempt.
- Each Node may send 30 detail requests in a burst and then one every 2
  seconds; beyond that the Server returns 429 `rate_limited` with a
  `Retry-After` header, and the Agent retries later. A repeat that carries the
  stored values returns 204 without writing the row.
- The Server strips control characters again and enforces the limits. It
  stores `diagnostic` in the existing `attempts.Diagnostic` column, and `path`
  and `step` in new nullable `FailurePath` and `FailureStep` columns.

### Agent behaviour

- After a failed Attempt's terminal report is accepted, the Agent sends its
  detail. The report is never delayed or blocked by the detail.
- Pending detail is kept in its own state file, `pending-detail.json`, not in
  the run state, because the run state rejects unknown fields and an older
  Agent must still be able to read it after a downgrade.
- HTTP 404 with an empty or non-JSON body means the Server predates phase 2:
  the Agent drops the detail and does not retry it. Other failures are retried
  on later cycles, for at most 24 hours. Only the newest pending detail is
  kept.
- The Agent ignores the response body.

### Operator API changes

These fields are added; nothing is removed.

| Response | New fields |
|---|---|
| `GET nodes/{node}`: `targets[].latestAttempt` | `path`, `step` (`diagnostic` already exists and is now filled) |
| `GET nodes/{node}/attempts` items | `path`, `step` |
| `GET rollouts/{id}/attempts` items | `path`, `step` |
| `GET issues` items | `diagnostic`, `path`, `step`, from the latest failed Attempt of the Assignment; `null` otherwise |

All three are `null` when the Agent did not send detail. Agents before phase 2
never send it.

## Disk usage

Agents report the disk usage of the filesystem holding the user's home
directory, so Operators can see machines filling up (for example with Git
worktrees) before reconciliation fails. A measurement is one `statvfs` call
on Linux or `statfs` on macOS. It never walks directories.

### Agent behaviour

- The Agent measures the volume holding the home directory (`home`). If the
  Agent state directory is on a different device, it also measures that volume
  (`state`).
- It reports after its first successful poll, then every 4 hours, and in the
  cycle after the Server sets `diskUsageRequested`. The schedule is kept in
  memory only, so a restart sends a new report. A failed report is retried at
  the next 4-hour slot, or on the next request.
- Every poll request includes `disk-usage` in `X-Fleet-Agent-Capabilities`. Only
  then may the Server add `"diskUsageRequested": true` to the poll response.
  Agents without the header never receive the field, because they reject
  unknown fields. A new Agent accepts the poll response with or without it.
- HTTP 404 from the report route means the Server predates this feature. The
  Agent tries again at the next 4-hour slot.

### `PUT /agent/v1/disk-usage` (Node mTLS)

```json
{ "volumes": [
  { "label": "home", "totalBytes": 994662584320, "usedBytes": 871203905536, "availableBytes": 72818462720 }
] }
```

- One or two volumes with distinct labels, `home` and/or `state`.
- Byte values are non-negative integers. `usedBytes` is
  `(blocks - free blocks) * fragment size`. `availableBytes` is the space
  available to the user (`f_bavail`). `totalBytes` is the filesystem size.
  `usedBytes + availableBytes` must not exceed `totalBytes`.
- 204 on success. 400 `invalid_request`. 429 `rate_limited` from the
  per-Node limiter that also covers attempt detail. The Server stores only the
  latest report per Node, sets `measuredAt` to the time it received the report,
  and clears a pending refresh request.

### Operator API

`usedPercent` is `usedBytes / (usedBytes + availableBytes) * 100`, rounded to
one decimal, which is how `df` computes it.

- `GET nodes` items gain `disk`: the volume with the highest `usedPercent`, as
  `{ "label", "usedPercent", "usedBytes", "availableBytes", "totalBytes", "measuredAt" }`,
  or `null` if the Node never reported.
- `GET nodes/{node}` gains `disk`:
  `{ "measuredAt", "refreshRequestedAt", "volumes": [{ "label", "totalBytes", "usedBytes", "availableBytes", "usedPercent" }] }`,
  or `null` if the Node has never reported and no refresh is pending.
  `refreshRequestedAt` is `null` unless a refresh is pending.
- `POST nodes/{node}/disk-usage/refresh` (scope `operate`) records a request
  and returns 202 `{ "refreshRequestedAt": "…" }`. The Agent answers on its
  next poll. Agents without disk-usage support never answer; the dashboard
  explains that after two poll intervals. A revoked Node returns 409
  `node_revoked`. Repeated requests keep the original timestamp until the
  Agent answers.
- `GET issues` adds `disk_space_low` (warning, 85% used or more) and
  `disk_space_critical` (error, 95% used or more), one per Node, using the
  fullest volume. `since` is `measuredAt`. `commands` include
  `fleet nodes disk <alias>` and `fleet nodes disk <alias> --refresh`.

## Phase 3: Agent and machine information

Agents report who and what they run as, so the dashboard can show OS, Agent
version and install details, and flag outdated Agents.

### Agent behaviour

- The Agent builds the report from cheap local sources only:
  - `agentVersion`: its own crate version.
  - `os.name` and `os.version`: on Linux, `NAME` and `VERSION_ID` from
    `/etc/os-release` (or `/usr/lib/os-release`); on macOS, `ProductName` and
    `ProductVersion` from `/System/Library/CoreServices/SystemVersion.plist`.
  - `os.kernel`: the `uname` release.
  - `arch`: the compile-time architecture, such as `x86_64` or `aarch64`.
  - `hostname`: from `gethostname`.
  - `user`: the login name of the effective user.
  - `installMethod`: derived from the executable path. `homebrew` if it is
    under a Homebrew prefix (`/opt/homebrew`, `/usr/local/Cellar`,
    `/home/linuxbrew`, `.linuxbrew`), `cargo` if it is under `~/.cargo/bin`,
    otherwise `binary`.
  - `serviceManager`: `systemd` when `INVOCATION_ID` is set, `launchd` when
    `XPC_SERVICE_NAME` is set and is not `0`, otherwise `none`.
  - `stateDirectory`: with the home directory replaced by `~`.
- It never runs subprocesses or walks directories. A field it cannot read is
  `null`.
- It sends the report after the first successful poll, then whenever the
  values change, checked at the same 4-hour slot as disk usage. A failed
  report is retried at the next slot. HTTP 404 means an older Server.

### `PUT /agent/v1/telemetry` (Node mTLS)

```json
{
  "agentVersion": "0.9.0",
  "os": { "name": "Fedora Linux", "version": "44", "kernel": "7.2.11-200.fc44.x86_64" },
  "arch": "x86_64",
  "hostname": "studio-mini.home.arpa",
  "user": "joan",
  "installMethod": "homebrew",
  "serviceManager": "launchd",
  "stateDirectory": "~/.local/state/fleet-agent"
}
```

- Every property is present. `os` is an object whose fields may be `null`.
  Other fields may be `null`, except `agentVersion`, which must be
  `MAJOR.MINOR.PATCH` with an optional `-prerelease` tag.
- Strings have control characters removed and are at most 128 characters
  (`stateDirectory`: 512). `installMethod` is `homebrew`, `cargo` or `binary`.
  `serviceManager` is `systemd`, `launchd` or `none`.
- 204 on success. 400 `invalid_request`. 429 `rate_limited`, from the shared
  per-Node limiter. The Server stores only the latest report per Node, with
  `reportedAt` set to the time it received the report.

### Operator API

`latestVersion` is the Server's own version: Server and Agent releases share
version numbers. `outdated` is true when `agentVersion` is lower than
`latestVersion` under semantic versioning, where a prerelease sorts below its
release.

- `GET nodes` items gain `agent`:
  `{ "version", "latestVersion", "outdated", "os": { "name", "version" }, "arch", "hostname" }`,
  or `null` if the Node never reported.
- `GET nodes/{node}` gains `agent`:
  `{ "version", "latestVersion", "outdated", "os": { "name", "version", "kernel" }, "arch", "hostname", "user", "installMethod", "serviceManager", "stateDirectory", "reportedAt" }`,
  or `null`.
- `GET issues` adds `agent_outdated` (warning), one per non-revoked Node with
  `outdated: true`. `since` is `reportedAt`. `commands` include
  `fleet nodes show <alias>`. Its `detail` names the running and the latest
  version, and its `action` gives the upgrade command for the install
  method:
  - Homebrew: `brew upgrade fleet-agent`.
  - Cargo: reinstall with Cargo from the release tag, as in
    `cli-installation.md`.
  - Binary: replace the binary from the release archive and restart the
    service.

## Phase 4: deployments, drift and issue state

### Commit metadata

When a scan accepts a new desired revision, the Server reads the tip commit
with `git show -s` and stores it with the revision:

- `subject`: the first line of the message, at most 200 characters.
- `author`: the author name, at most 128 characters. The author's email is
  not stored.
- `committedAt`: the committer date.

Revisions accepted before this change have `commit: null`. A failure to read
the metadata never fails the scan.

`GET desired-revisions` items gain `commit`:
`{ "subject", "author", "committedAt" }` or `null`.

### `GET desired-revisions/{id}`

```json
{
  "desiredRevisionId": "…", "sourceRevision": "…", "acceptedAt": "…",
  "commit": { "subject": "Add incident-runbook skill", "author": "Joan", "committedAt": "…" },
  "previous": { "desiredRevisionId": "…", "sourceRevision": "…" },
  "rolloutId": "…",
  "skills": { "added": ["incident-runbook"], "changed": ["release-notes"], "removed": [] },
  "targets": { "added": 2, "changed": 5, "removed": 0, "nodes": 4 }
}
```

- `previous` is the desired revision accepted immediately before this one in
  the Workspace, or `null` for the first.
- `skills` compares the union of `(skill name → bundle digest)` across the
  effective Assignments at each revision, including unchanged Assignments
  retained from earlier revisions. A name that is new is `added`, one with a
  different digest is `changed`, and one that is gone is `removed`. Each list
  is sorted and holds at most 200 names.
- `targets` compares `(Node, Target name)` pairs and their content: Skills,
  file digest and AI-client settings. `nodes` counts the distinct Nodes with
  any added or changed Target. A Target omitted from a manifest retains its
  current Assignment, so `removed` is currently always zero.
- `rolloutId` is the rollout created for this revision, or `null`.
- 404 `revision_not_found`.

### `GET rollouts/{id}`

```json
{
  "rolloutId": "…", "desiredRevisionId": "…", "sourceRevision": "…", "createdAt": "…",
  "summary": { "pending": 0, "applying": 1, "succeeded": 30, "failed": 2, "superseded": 0 },
  "nodes": [{
    "nodeId": "…", "nodeName": "studio-mini", "state": "failed",
    "firstAttemptAt": "…", "lastAttemptAt": "…",
    "targets": [{ "name": "skills", "state": "succeeded", "errorCode": null, "updatedAt": "…" }]
  }]
}
```

- `nodes` lists every Node with an Assignment in the rollout, ordered by name,
  with at most 500 Nodes. A Node's `state` is the worst of its Targets, in the
  order `failed`, `applying`, `pending`, `succeeded`, `superseded`.
- `firstAttemptAt` and `lastAttemptAt` are the earliest and latest Attempt
  `updatedAt` for that Node in the rollout, or `null`.
- `targets[].errorCode` is from the latest Attempt of that Assignment.
- 404 `rollout_not_found`.

### Drift reports

When reconciliation repairs files that were changed outside Fleet in a Target
it owns, the Agent reports it:

`POST /agent/v1/drift` (Node mTLS), body
`{ "target": "skills", "files": [".agents/skills/incident-runbook/SKILL.md"] }`.

- `target` is an assigned Target name. `files` holds 1 to 20 paths relative to
  the Target base (the user's home directory for `home` Targets), each at most
  512 characters, never absolute and without `..`.
  The Agent sends at most the first 20 files of one repair.
- The Agent sends the report as a best-effort side task after the cycle. It
  never retries or persists it. HTTP 404 means an older Server.
- 204, 400 `invalid_request`, or 429 `rate_limited` from the shared per-Node
  limiter.
- The Server keeps the 20 newest drift events per Node, each with the
  `detectedAt` time it received the report. Older ones are deleted on insert.

`GET nodes/{node}` gains `drift`: the newest events first, as
`[{ "target", "files", "detectedAt" }]`, or `[]`.

### Repair failures

The Agent re-applies every current Assignment on idle poll cycles to repair
local drift. When such a repair fails after the Assignment's Attempt has
already succeeded, the Attempt cannot change and the detail route only accepts
failed Attempts, so the Agent reports the failing repairs separately:

`PUT /agent/v1/repair-failures` (Node mTLS), body

```json
{ "failures": [{
  "target": "ai-client/codex",
  "assignmentId": "…",
  "errorCode": "ai_client_reconcile_failed",
  "diagnostic": "Fleet-owned Codex settings …",
  "path": ".codex/config.toml",
  "step": "configure"
}] }
```

- `failures` is required and holds 0 to 50 entries with distinct `target`
  names (ordinal comparison). Each entry needs `target` (1 to 100 characters,
  no control characters), `assignmentId` (UUID), `errorCode` (1 to 100
  characters, no control characters) and `diagnostic`. `diagnostic`, `path`
  and `step` follow the [Attempt detail](#phase-2-attempt-detail) rules:
  control characters are removed, the diagnostic is 1 to 2048 UTF-16 units,
  the path is relative without `..` and at most 512 characters, and the step
  is one of the detail steps. Unknown members are rejected.
- The list replaces the Node's stored failures, so an empty list clears them.
  An entry whose `assignmentId` is not the Node's current Assignment of that
  `target` is skipped without an error: a new Assignment can arrive between
  the repair and the report.
- A stored failure with the same Target, Assignment and error code keeps its
  `failedSince`; any other change starts a new one. Every report sets
  `reportedAt`.
- 204, 400 `invalid_request`, 401 for a revoked or unknown Node, or 429
  `rate_limited` from the shared per-Node limiter. Agents that predate the
  route never call it.

`GET issues` adds `repair_failed` (error), one per stored failure of a Node
that is not revoked, while its Assignment is still the current one for the
Target and is not failed (a failed Assignment raises `assignment_failed`
instead). The ID is `repair_failed:<nodeId>:<target>`, the title
`<node>: <target> cannot be kept in sync`, `since` is `failedSince`, and
`detail` names the error code and `reportedAt`. `action` is the first catalog
fix step of the error code, `diagnostic`, `path` and `step` come from the
report, and `commands` are `fleet nodes show`, `fleet explain <code>` and
`fleet retry <node> <target>`.

### Issue state

Operators can acknowledge or snooze an issue.

`POST issues/state` (scope `operate`), body
`{ "id": "<issue id>", "action": "acknowledge" | "snooze" | "reopen", "hours": 24 }`.

- `hours` is required for `snooze` (1 to 168) and not allowed otherwise.
- An acknowledgement applies to the current occurrence only. The Server stores
  the issue's `since` with the state, and the state no longer applies once the
  issue's `since` differs. A snooze applies until its time passes. `reopen`
  removes the state.
  CLIProxy refresh failures use the start of the current outage as `since`:
  repeated failed refreshes keep it, recovery clears it, and a later failure
  starts a new occurrence. Configuration issues without an occurrence timestamp
  retain their acknowledgement until reopened or removed by state cleanup.
- Responses: 200 with the updated issue item; 404 `issue_not_found` if no
  current issue has that ID; 400 `invalid_request`.
- Each change writes an `issue.acknowledged`, `issue.snoozed` or
  `issue.reopened` audit event.

`GET issues` items gain `state` (`open`, `acknowledged` or `snoozed`),
`stateBy` (the Operator), `stateAt`, and `snoozedUntil`. Absent values are
`null`. Issues keep the same order. `fleet doctor` counts only `open` issues
in its summary and exit code, unless it is run with `--all`.

## Agent self-update

An Operator updates the Agent on one Node, several Nodes or every outdated Node
to the Server's own version. The Server mirrors the signed release and serves
it over the Node connection; the Agent verifies it with the release keys
compiled into it. The [self-update plan](../plans/agent-self-update.md) has the
design and the [client update guide](client-updates.md) the operation.

### Capability and poll

- Every poll request carries
  `X-Fleet-Agent-Capabilities: disk-usage,agent-update,claude-skills,antigravity`.
  The Server records on each poll whether `agent-update` was present
  (`agent.selfUpdate`), and only then may it add
  `"agentUpdate": { "version": "0.12.0", "updateId": "<uuid>" }` to the poll
  response. The object is sent while an update to the Server's own version is
  `requested`. Each request gets a new `updateId`.
  Agents without the capability never receive it, and a new Agent accepts the
  response with or without it. `agentUpdate` has no other members; a new one
  needs a new capability.
- The Server delivers `skills/claude` Assignments only when `claude-skills` is
  present, and `skills/antigravity`, `ai-client/antigravity`, and
  `agent-file/antigravity` Assignments only when `antigravity` is present. On
  older Agents those Targets remain pending, while other supported Assignments
  continue to be delivered. Upgrading the Agent enables delivery without another
  source publication.
- The Agent finishes the cycle, then reports `downloading`. Only a 204 starts
  the download; a 409 means the request was cancelled meanwhile. When the
  report gets no answer the Agent tries the same request again after its next
  three polls, even if the poll no longer carries it. A failure it could not
  report is kept in `update.json` and sent later.

### Agent routes (Node mTLS)

| Route | Behavior |
|---|---|
| `GET /agent/v1/agent-releases/{version}/manifest` | The signed manifest bytes (`application/json`), at most 64 KiB. |
| `GET /agent/v1/agent-releases/{version}/signature` | The 64-byte Ed25519 signature (`application/octet-stream`). |
| `GET /agent/v1/agent-releases/{version}/binaries/{os}-{arch}` | The executable for `linux-amd64`, `macos-arm64` or `macos-amd64`, streamed. |
| `POST /agent/v1/agent-update/report` | `{ "updateId", "version", "state", "errorCode" }`; 204 when recorded, 409 `agent_update_not_requested` without a matching update. |

- Only the Server's version is served; another version is 404
  `agent_release_not_found`, an unknown platform 404. A release the Server
  cannot mirror is 503 `agent_release_unavailable`, one that fails
  verification 502 `agent_release_invalid`.
- The report has all four members. `updateId` is the one from the poll; a
  report about an earlier request, even of the same version, is a 409.
  `state` is `downloading`, `restarting`,
  `succeeded` or `failed`; `errorCode` is a lowercase code of at most 64
  characters for `failed` and `null` otherwise, else 400 `invalid_request`.
  Allowed moves: `requested` to `downloading`, `succeeded` (the Agent already
  runs the version) or `failed`; `downloading` to `restarting`, `succeeded` or
  `failed`; `restarting` to `succeeded` or `failed`. Repeating the current
  state is a 204. The report shares the per-Node limit of attempt detail.
- Failure codes the Agent sends: `agent_update_unmanaged`,
  `agent_update_untrusted`, `agent_update_invalid_manifest`,
  `agent_update_downgrade`, `agent_update_platform`, `agent_update_download`,
  `agent_update_too_large`, `agent_update_digest`, `agent_update_smoke_test`,
  `agent_update_install`, `agent_update_crash_loop`, `agent_update_no_contact`
  and `agent_update_rolled_back`. `GET errors` explains each.

### Operator API

All three routes need scope `admin` and exist under `/operator/v1` and
`/dashboard/api`.

- `POST nodes/{node}/agent-update` checks the Node, mirrors and verifies the
  release (minutes the first time), records the request, and returns 202 with
  the update. Repeating it while `requested` returns the same update. Errors:
  404 `node_not_found`; 409 `node_revoked`, `agent_update_unsupported` (the
  Agent did not announce the capability), `agent_update_current` (it reported
  the Server's version or newer) or `agent_update_in_progress` (downloading or
  restarting, for up to 30 minutes after its last progress); 503
  `agent_release_unavailable`; 502 `agent_release_invalid`.
- `POST agent-updates` with `{ "nodes": [...] }` (1 to 500 IDs or aliases) or
  `{ "allOutdated": true }` (Nodes that are not revoked and reported an older
  Agent) returns 200
  `{ "targetVersion", "items": [{ "node", "nodeId", "requested", "code", "message", "agentUpdate" }] }`.
  A Node that was not requested has `requested: false` and the error `code`
  and `message` of the single route. A release that cannot be mirrored fails
  the whole request with 503 or 502. Anything else is 400 `invalid_request`.
- `POST nodes/{node}/agent-update/cancel` cancels a `requested` update and
  returns it with state `cancelled`; otherwise 409
  `agent_update_not_cancellable`.
- `GET nodes` items and `GET nodes/{node}` gain `agentUpdate`, `null` before
  the first request:
  `{ "fromVersion", "targetVersion", "state", "errorCode", "requestedBy", "requestedAt", "updatedAt", "finishedAt" }`.
  `state` is `requested`, `downloading`, `restarting`, `succeeded`, `failed`
  or `cancelled`. `fromVersion` is the version the Agent reported when the
  update was requested. Requesting again replaces a finished update. The
  `agent` object gains `selfUpdate`.
- `GET issues` adds `agent_update_failed` (warning) for a Node whose last
  update failed and that still runs an older Agent, instead of
  `agent_outdated`. Its `errorCode` is the Agent's code and its `action` the
  first fix of that code. Both issues list `fleet nodes update <alias>` in
  `commands` when the Agent can update itself.
- Requests, cancellations and results are audited as
  `agent.update_requested`, `agent.update_cancelled`, `agent.update_succeeded`
  and `agent.update_failed`, with the versions or the error code as detail.
