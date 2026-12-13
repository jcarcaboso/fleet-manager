# Initial performance fixture

`Thousand_node_fixture_polls_and_pages_through_bounded_queries` seeds 1,000
registered Nodes and active credentials in PostgreSQL, then calls the
coordination interface with bounded concurrency. It also reads all Nodes through
five pages of 200. It verifies the no-work polling case and complete pagination.

One local run on 2026-09-07 measured 1.266 seconds for the polls and 1.301 seconds
including the pages. The environment was a NixOS Linux development host, .NET
10.0.302, and PostgreSQL 17.5 in Docker. Host contention was not controlled and
hardware capacity was not recorded, so these measurements are diagnostic only.

The fixture does not measure HTTP/TLS overhead, assigned-work payloads, Bundle
downloads, long-running regular polling, publication throughput, p95/p99 latency,
or restart recovery. It is not a capacity guarantee or a release performance
gate. Those scenarios need declared hardware, representative content sizes, and
agreed thresholds before release.

## Statements per poll

Every Agent polls about once a minute, so the statements of a poll with no work
matter more than its latency on one run. `A_poll_with_no_work_sends_seven_statements`
in `ServerScaleTests` counts them exactly, for an Agent that announces the
agent-update capability:

1. the authentication handler's certificate lookup;
2. the operation's own credential and Node check, which also reads whether
   older credentials are left to retire;
3. the `LastContactAt` update;
4. the failed-Assignment retry query, which returns nothing while work is
   pending;
5. the Assignment with its open Attempt;
6. a requested Agent update;
7. the check-in, with its lock and statement timeouts in the same command,
   followed by its COMMIT.

The Workspace row is checked once per Server process, and the retire UPDATE
runs only on the first use of a renewed credential. An Agent without the
agent-update capability skips statement 6.

Statement 3 is why `nodes` has no index on `LastContactAt`: an indexed column
that changes on every poll stops PostgreSQL from making the update a HOT update.
The price is paid by the Operator issues query, the only reader of that column.
Measured on PostgreSQL 17.5 in a local container: at 5,000 Nodes it is a
sequential scan of 0.4 ms. At 500,000 Nodes with none stale it takes 37 ms
(135 ms on cold pages) where the index answered in 0.13 ms, and with 2% of
Nodes stale it uses the `(WorkspaceId, Name)` index and takes 1.2 ms.
