# Persistence hardening

## Scope

Fleet coordination uses PostgreSQL transactions for identity, publication, and
Agent report transitions. The database remains the serialization point. The
Server does not need a process-local lock, so the guarantees survive restarts
and multiple requests running in parallel.

## Transaction rules

Workspace initialization inserts the configured Workspace through a unique
singleton key. Concurrent initial requests converge on one row. Once a database
contains a Workspace, every coordination operation rejects a different
configured Workspace ID.

Enrollment consumption locks the authorization row. An exact retry for the same
certificate request can retrieve the original response until `RetryUntil`.
Credential renewal locks the Node and non-revoked credential before it writes the
replacement. Expiration does not block renewal, but does block normal operations. Node revocation takes the same Node lock before revoking every
credential. This gives renewal and revocation one database order.

Publication takes a PostgreSQL transaction advisory lock for the Workspace,
then locks each current Assignment it may supersede. Concurrent publications
therefore commit in one order and leave one current Assignment per Node Target.
Attempt reports lock the Assignment before the Attempt. Publication uses the
same order, which prevents a terminal report from restoring a superseded
Assignment.

Freshness uses one conditional SQL update with `GREATEST`. A delayed request
cannot replace a newer `LastContactAt` value.

## Retention

`MaintainPersistenceAsync` always removes enrollment delivery payloads after
their retry window. It preserves the authorization digest, consumption time,
certificate request digest, Node ID, and credential ID, so the authorization
remains consumed.

It also deletes Node check-in counters older than seven days. That window is
fixed and does not depend on the retention policy below.

Audit event and source scan deletion is disabled unless the caller supplies a
positive retention period. Each maintenance call accepts a batch size from 1
through 10,000 and uses `FOR UPDATE SKIP LOCKED`.

Rollout history is pruned when the caller supplies a history retention period
and a number of retained revisions (the Server passes 90 days and 100
revisions by default). The boundary revision is the newest desired revision
that is older than the period and not among the retained ones. Under the
publication lock, one batch per call each:

- deletes a superseded Assignment, with its Skills, file, AI-client settings
  and Attempts, when its Node Target has a newer Assignment at or before the
  boundary, unless it is that Target's newest Assignment with a succeeded
  Attempt (the Node view shows it as the last applied revision);
- deletes a desired revision older than the boundary that no Assignment or
  Attempt refers to, with its Rollouts and source warnings; and
- deletes a Bundle stored before the cutoff that no Assignment refers to.

Current Assignments, every revision a current Assignment refers to, the
state at the boundary and everything newer stay, so the retained revisions,
the boundary revision and the Node views render as before. Older revisions
may lose their previous revision or show fewer per-Target results.

The schema indexes enrollment rows by `RetryUntil` while a delivery payload is
present. It indexes audit events and source scans by Workspace and recorded
time. These indexes support maintenance without scanning unrelated history.

## Verification

`PersistenceHardeningTests` runs against PostgreSQL 17.5 in Testcontainers. It
covers concurrent Workspace initialization, mismatched Workspace rejection,
retention opt-in, enrollment payload scrubbing, monotonic freshness, renewal
against Node revocation, concurrent publication, stale reports, and input
bounds. The focused suite contains six tests and passed on 2026-09-07.
`ServerScaleTests` covers the rollout history pruning rules, including that
current state and the retained revisions' views survive a prune.
