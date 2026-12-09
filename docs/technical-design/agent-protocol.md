# Agent protocol (`/agent/v1`)

The Agent talks to the Server over HTTPS on `/agent/v1`. Enrollment is
anonymous; every other route authenticates the Node with its client
certificate ([ADR 0003](../adr/0003-use-mtls-for-node-authentication.md)).
[Agent reconciliation](../architecture/agent-reconciliation.md) describes the
conversation; this page pins the wire format and how it may change.

Nodes and the Server are upgraded at different times. An Agent of one release
talks to a Server of another release in both directions, so the wire format is
a compatibility contract. Shared fixtures fix it, and a protocol version tells
each side what the other speaks.

## Encoding

- JSON property names are camelCase, enum values snake_case, IDs are UUID
  strings.
- The Agent rejects unknown members in every response it parses
  (`deny_unknown_fields`). The Server rejects unknown members and missing
  required members in every request body (`UnmappedMemberHandling.Disallow`,
  `[JsonRequired]`). Neither side may add a field the other side's previous
  release does not know without negotiating it first (see
  [Compatibility policy](#compatibility-policy)).
- Error responses are `{ "code": "<code>" }`. The per-Node rate limit adds a
  `message`. `GET /operator/v1/errors` explains every code.

## Routes and fixtures

Each JSON body has a fixture in [`contracts/agent/`](../../contracts/agent).

| Route | Request | Response |
|---|---|---|
| `POST enroll` | `enroll-request.json` | `enroll-response.json` |
| `POST credentials/renew` | `renew-request.json` | `renew-response.json` |
| `PUT alias` | `alias-request.json` | `alias-response.json` |
| `POST poll` | no body | `poll-response-idle.json`, `poll-response-requests.json` (`diskUsageRequested`, `agentUpdate`), one `poll-response-*.json` for each Assignment kind (Skills, agent file, agent file removal, AI client through CLIProxy, native AI client) |
| `GET bundles/{digest}` | none | Bundle bytes; the schema is in `X-Fleet-Bundle-Schema` |
| `POST reports` | `report-request.json` | `report-response.json` |
| `POST attempts/{attemptId}/detail` | `attempt-detail-request.json` | 204 |
| `PUT disk-usage` | `disk-usage-request.json` | 204 |
| `PUT telemetry` | `telemetry-request.json` | 204 |
| `POST drift` | `drift-request.json` | 204 |
| `PUT repair-failures` | `repair-failures-request.json` | 204 |
| `GET cliproxy/credential` | none | the key as `application/octet-stream` |
| `GET cliproxy/models?clientRouting=true` | none | `cliproxy-models-response.json` |
| `GET agent-releases/{version}/…` | none | the signed release files, passed through unchanged ([self-update plan](../plans/agent-self-update.md)) |
| `POST agent-update/report` | `agent-update-report-request.json` | 204 |

The error bodies the Agent acts on have fixtures as well:

| Fixture | Status | Agent behavior |
|---|---|---|
| `error-agent-protocol-unsupported.json` | 400, any route | The cycle fails; a refused poll is logged with this code. The Agent tries again on its next cycle. |
| `error-attempt-not-found.json` | 404, `reports` | Drops the saved report. |
| `error-cliproxy-base-url-not-allowed.json` | 403, `cliproxy/credential` | Deletes its copy of the key and reports the code. |
| `error-agent-update-not-requested.json` | 409, `agent-update/report` | Stops the update. |

### Who checks the fixtures

- Server: `server/Fleet.Tests/AgentWireContractTests.cs` binds every request
  fixture through the Server's request type, with the options of the Agent
  routes, and serializes it back. It also serializes the Server's response
  models into every response fixture. Both comparisons are exact.
  `HostingTests` and `AgentUpdateTests` compare the error bodies of the real
  routes, and the enrollment and poll responses of a real Agent session, with
  the fixtures.
- Agent: `clients/bins/fleet-agent/src/protocol/contract_tests.rs` parses every
  response fixture into the Agent's types and serializes every Agent request
  type to its fixture. It also serves the error fixtures from a mock Server and
  checks that the Agent recognizes each refusal. `ai_client/catalog.rs` parses
  the model catalog fixture.
- On both sides, a test fails when a file in `contracts/agent/` is not checked
  or a checked file is missing.
- The release build (`clients/Dockerfile.release`, `scripts/build-cli.sh`)
  copies `contracts/agent/`, because the Agent tests run there too.

A renamed, removed or added field on either side fails one of the two suites.

## Protocol version

| Header | Direction | Value |
|---|---|---|
| `X-Fleet-Agent-Protocol` | Agent to Server, every request | The Agent's protocol version, a decimal integer. Currently `1`. |
| `X-Fleet-Agent-Protocol-Supported` | Server to Agent, every `/agent/v1` response | The versions the Server speaks, `<min>-<max>`. Currently `1-1`. |
| `X-Fleet-Agent-Capabilities` | Agent to Server, poll, CLIProxy and release requests | Optional features; see [Agent self-update](operator-api.md#capability-and-poll). |

- A request without `X-Fleet-Agent-Protocol` is version 1. Agents released
  before the header existed send none and keep working.
- A version outside the Server's range, or a value that is not one plain
  decimal number, gets 400 `agent_protocol_unsupported` on every
  `/agent/v1` route, enrollment included. The Server checks the version before
  authentication and before it reads the body, so an Agent whose body this
  Server cannot read still gets this code and not `invalid_request`.
- The constants are `AgentProtocolVersion.Minimum` and `.Current` in
  `server/Fleet.Server/Transport/AgentProtocolVersion.cs`, and
  `PROTOCOL_VERSION` in `clients/bins/fleet-agent/src/protocol.rs`. Each side
  has one constant per version it speaks; today both speak only version 1.

### Compatibility policy

Most protocol changes do not need a new version:

- A new route. An old Agent does not call it. A new Agent must handle the 404
  of an old Server.
- A new response field or a new kind of Assignment, behind a capability token.
  The Agent announces the token in `X-Fleet-Agent-Capabilities` and the Server
  sends the new data only to Agents that announced it. Agents reject unknown
  fields, so this is required, not optional. The Agent sends that header only
  on poll, CLIProxy and release requests; a new field on any other response
  (enroll, renew, alias, report) needs a version bump, or the Server gates it on
  the request's `X-Fleet-Agent-Protocol` value.
- A new error code on an existing status. An Agent that does not know the code
  treats it as the plain HTTP status.

Bump the version, on both sides in the same release, when a change would break
a peer of the previous release. Examples:

- renaming, removing or retyping a field;
- adding a required request field, or any request field an older Server would
  reject as unknown;
- changing the status, meaning or order of the calls of an existing route.

When the version goes from N to N+1:

- The Server keeps speaking N: `Minimum = Current - 1`. Agents one protocol
  version behind keep working, including the poll, release and
  `agent-update/report` routes they need to update themselves.
- The Agent sends N+1. It reads `X-Fleet-Agent-Protocol-Supported`, and while
  the Server's maximum is N it falls back to version N for that Server, so an
  Agent updated before its Server keeps working. A response without that header
  comes from a Server released before this header existed, which speaks only
  version 1. The Agent learns the range from its first response (enroll or
  poll, whose shapes it must keep readable in every version) before it sends a
  body whose shape changed, and after a 400 `agent_protocol_unsupported` it
  retries once at the highest version the response advertises.
- The Server drops version N in a later release, not in the release that
  introduces N+1, and its release notes say so.

### Changing the protocol

1. Decide from the policy above whether the change needs a capability or a new
   version.
2. Change the Server model and the Agent type together, and edit or add the
   fixture in `contracts/agent/`. A new fixture must be listed in both
   `AgentWireContractTests` and `contract_tests.rs`.
3. For a new version, add a fixture for each changed shape and keep the old
   fixture while the Server supports the old version.
4. Update this page and the route's section in the [Operator API](operator-api.md)
   when the route is documented there.
