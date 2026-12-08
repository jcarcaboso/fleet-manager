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
that is older than the period and not among the retained ones. One batch per
call each:

- deletes a superseded Assignment, with its Skills, file, AI-client settings
  and Attempts, when its Node Target has a newer Assignment at or before the
  boundary, unless it is that Target's newest Assignment with a succeeded
  Attempt (the Node view shows it as the last applied revision), and only once
  the Node has polled more than a day after the last change to any of its
  Attempts;
- deletes a desired revision older than the boundary that no Assignment or
  Attempt refers to, with its Rollouts and source warnings; and
- deletes a Bundle stored before the cutoff that no Assignment refers to.

Current Assignments, every revision a current Assignment refers to, the
state at the boundary and everything newer stay, so the retained revisions,
the boundary revision and the Node views render as before. Older revisions
may lose their previous revision or show fewer per-Target results.

The poll rule protects an Agent that applied an Assignment but could not
deliver its report: it keeps the report and sends it before its next poll, and
a report for a deleted Attempt would fail on every cycle. A poll after the last
Attempt change shows that no report is outstanding. Polls are taken from the
hourly check-in counts, which only polls write, at Server time. The Node's last
contact time cannot show this, because a report request updates it before the
report is recorded. The extra day covers a poll that read the Assignment after
the superseding snapshot was observed but before it was committed. A Node that
stays offline, is revoked, or has not polled within the seven-day check-in
window keeps its superseded history until it polls again.

Each kind is first selected without a lock. A short transaction then takes the
publication lock, checks the selected rows again by key and deletes them, so a
publication cannot refer to a revision or Bundle while it is deleted and
publications never wait for a scan of the history. Assignments go first, so
revisions and Bundles that only they used go in the same call.

The schema indexes enrollment rows by `RetryUntil` while a delivery payload is
present. It indexes audit events and source scans by Workspace and recorded
time. These indexes support maintenance without scanning unrelated history.

## Bundle content

Bundle content is stored with `STORAGE EXTERNAL`: out of line and
uncompressed, so the 1 MiB `substring` reads of a download read only their own
chunk. The setting applies to rows written after migration
`20261207200000_StoreBundleContentExternally`. Bundles stored before it stay
compressed for as long as an Assignment refers to them, because retention never
prunes a Bundle in use, and each chunk read of one decompresses it from the
start: about 136 MiB of decompression for a 16 MiB Bundle. That cost is
bounded and accepted. To rewrite existing rows with the new storage, run
`UPDATE bundles SET "Content" = "Content" || ''::bytea;` once in a maintenance
window.

## Verification

`PersistenceHardeningTests` runs against PostgreSQL 17.5 in Testcontainers. It
covers concurrent Workspace initialization, mismatched Workspace rejection,
retention opt-in, enrollment payload scrubbing, monotonic freshness, renewal
against Node revocation, concurrent publication, stale reports, and input
bounds. The focused suite contains six tests and passed on 2026-09-07.
`ServerScaleTests` covers the rollout history pruning rules, including that
current state and the retained revisions' views survive a prune.
