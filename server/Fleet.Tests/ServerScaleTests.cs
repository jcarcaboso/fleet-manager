using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Fleet.Core.Coordination;
using Fleet.Server.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Testcontainers.PostgreSql;

namespace Fleet.Tests;

/// <summary>Polls racing publications, per-request Workspace checks, set-based publication and history retention.</summary>
public sealed class ServerScaleTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly MutableTimeProvider clock = new(new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
    private FleetCoordinationOptions settings = null!;

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        settings = new() { WorkspaceId = new(Guid.NewGuid()), WorkspaceName = "scale" };
        await using var db = Database();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await postgres.DisposeAsync();

    [Fact]
    public async Task Poll_returns_no_assignment_when_its_attempt_was_superseded_between_reads()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        var node = await Enroll(coordinator, "poll-race");
        var bundle = Bundle("poll-race");
        await coordinator.AcceptSourceSnapshotAsync(new("poll-race", [bundle], [SkillsTarget(node.NodeId, bundle.Digest)], [],
            clock.GetUtcNow()));
        // The state a poll could see between two separate reads: a pending current Assignment whose Attempt a concurrent
        // publication has already superseded.
        await db.Attempts.ExecuteUpdateAsync(s => s.SetProperty(x => x.State, (int)ConvergenceState.Superseded));

        Assert.Null((await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment);
    }

    [Fact]
    public async Task Workspace_row_is_checked_once_per_process()
    {
        Enrolled node;
        await using (var setup = Database()) node = await Enroll(Coordinator(setup), "workspace-once");
        var counter = new CommandCounter();
        // The Server shares one WorkspaceCheck between all request scopes.
        var workspace = new WorkspaceCheck();

        // Two Agent requests in their own scopes: each has the authentication handler's certificate lookup, then the poll.
        for (var i = 0; i < 2; i++)
        {
            await using var db = Database(counter);
            var coordinator = new PostgresFleetCoordinator(new CoordinationContext(db, clock, settings, workspace));
            Assert.NotNull(await coordinator.FindActiveNodeByCertificateAsync(node.Authentication.CertificateSha256));
            await coordinator.PollAsync(node.Authentication, clock.GetUtcNow());
        }

        Assert.Equal(1, counter.Count("INSERT INTO workspaces"));
        Assert.Equal(1, counter.Count("FROM workspaces"));
    }

    // Every Agent polls about once a minute, so the statements of a poll with no work are counted exactly. The list is
    // performance-baseline.md's; a change here should change it there too.
    [Fact]
    public async Task A_poll_with_no_work_sends_seven_statements()
    {
        Enrolled node;
        var workspace = new WorkspaceCheck();
        await using (var setup = Database())
        {
            var coordinator = new PostgresFleetCoordinator(new CoordinationContext(setup, clock, settings, workspace));
            node = await Enroll(coordinator, "idle");
            // An earlier poll, so the hour's check-in row exists, as it does for all but the first poll of an hour.
            await coordinator.PollAsync(node.Authentication, clock.GetUtcNow(), AgentCapabilities.AgentUpdate);
        }
        var counter = new CommandCounter();
        await using var db = Database(counter);
        var request = new PostgresFleetCoordinator(new CoordinationContext(db, clock, settings, workspace));

        // What one Agent request does: the authentication handler looks up the certificate, then the route polls with the
        // capabilities the Agent announced.
        Assert.NotNull(await request.FindActiveNodeByCertificateAsync(node.Authentication.CertificateSha256));
        var poll = await request.PollAsync(node.Authentication, clock.GetUtcNow(), AgentCapabilities.AgentUpdate);

        Assert.Null(poll.Assignment);
        string[] expected =
        [
            "FROM node_credentials",            // certificate lookup by the authentication handler
            "FROM node_credentials",            // the operation's own credential and Node check
            "UPDATE nodes SET \"LastContactAt\"", // contact time and agent-update capability
            "FROM assignments",                 // failed Assignment to retry, none while work is pending
            "FROM assignments",                 // the Assignment with its open Attempt
            "FROM agent_updates",               // a requested Agent update
            "INSERT INTO node_checkins",        // the check-in, with its timeouts, in one command
        ];
        Assert.True(counter.Commands.Count == expected.Length, string.Join("\n---\n", counter.Commands));
        Assert.All(expected.Zip(counter.Commands), x => Assert.Contains(x.First, x.Second));
    }

    // Every poll writes LastContactAt; with no index on it, that UPDATE can be a HOT update.
    [Fact]
    public async Task No_index_of_nodes_covers_the_contact_time()
    {
        await using var db = Database();
        Assert.False(db.Database.HasPendingModelChanges());
        var definitions = await db.Database.SqlQueryRaw<string>(
            "SELECT indexdef AS \"Value\" FROM pg_indexes WHERE tablename = 'nodes'").ToListAsync();
        Assert.NotEmpty(definitions);
        Assert.DoesNotContain(definitions, x => x.Contains("LastContactAt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Workspace_inserted_by_a_rolled_back_transaction_is_inserted_again()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        // The first call creates the Workspace inside the publication transaction, which then fails and rolls back.
        var unknown = new SnapshotTarget(new(Guid.NewGuid()), "skills", new("home", ".agents/skills"), []);
        var error = await Assert.ThrowsAsync<CoordinationException>(() => coordinator.AcceptSourceSnapshotAsync(
            new("rolled-back", [], [unknown], [], clock.GetUtcNow())));
        Assert.Equal("unknown_node", error.Code);

        await Enroll(coordinator, "after-rollback");

        Assert.Equal(1, await db.Workspaces.CountAsync());
    }

    [Fact]
    public async Task Publishing_many_targets_diffs_them_in_a_bounded_number_of_queries()
    {
        const int nodeCount = 60;
        var nodes = new List<NodeId>();
        await using (var setup = Database())
        {
            var enrolling = Coordinator(setup);
            for (var i = 0; i < nodeCount; i++) nodes.Add((await Enroll(enrolling, "many-" + i)).NodeId);
        }
        var shared = Enumerable.Range(0, 3).Select(i => Bundle("shared-" + i)).ToArray();
        var files = Enumerable.Range(0, 2).Select(i => FileBundle("instructions-" + i)).ToArray();
        var replaced = Bundle("replaced");
        // Three Targets per Node: Skills, a managed file and an AI client.
        SnapshotTarget[] Targets(Func<int, SnapshotSkill[]> skills, Func<int, SnapshotBundle> file) => nodes.SelectMany((node, i) => new[]
        {
            new SnapshotTarget(node, "skills", new("home", ".agents/skills"), skills(i)),
            new SnapshotTarget(node, "agent-file/claude", new("home", ".claude"), [], File: new("CLAUDE.md", file(i).Digest)),
            new SnapshotTarget(node, "ai-client/codex", new("home", ".codex"), [], AiClient: new("fleet.ai-client/v1", "codex", "native"))
        }).ToArray();
        SnapshotSkill[] Original(int i) => shared.Select((bundle, n) => new SnapshotSkill("skill-" + n, bundle.Digest)).ToArray();
        var first = Targets(Original, _ => files[0]);

        await using (var db = Database())
        {
            var result = await Coordinator(db).AcceptSourceSnapshotAsync(new("many-1", [.. shared, .. files, replaced], first, [], clock.GetUtcNow()));
            Assert.Equal(3 * nodeCount, result.ChangedAssignmentCount);
        }
        Dictionary<(Guid, string), Guid> before;
        await using (var db = Database())
            before = await db.Assignments.Where(x => x.IsCurrent).ToDictionaryAsync(x => (x.NodeId, x.TargetName), x => x.Id);

        // Every 2nd Node gets a new Skill digest, every 5th a new file, every 3rd the same Skills in another order (not a change).
        var second = Targets(i => i % 2 == 0
                ? [.. Original(i)[..2], new SnapshotSkill("skill-2", replaced.Digest)]
                : i % 3 == 0 ? Original(i).Reverse().ToArray() : Original(i),
            i => i % 5 == 0 ? files[1] : files[0]);
        var counter = new CommandCounter();
        PublicationResult changed;
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var db = Database(counter))
            changed = await Coordinator(db).AcceptSourceSnapshotAsync(new("many-2", [.. shared, .. files, replaced], second, [], clock.GetUtcNow()));

        var expectedSkills = nodes.Where((_, i) => i % 2 == 0).Select(x => (x.Value, "skills"));
        var expectedFiles = nodes.Where((_, i) => i % 5 == 0).Select(x => (x.Value, "agent-file/claude"));
        var expected = expectedSkills.Concat(expectedFiles).ToHashSet();
        Assert.Equal(expected.Count, changed.ChangedAssignmentCount);
        await using var verify = Database();
        var after = await verify.Assignments.Where(x => x.IsCurrent).ToDictionaryAsync(x => (x.NodeId, x.TargetName), x => x.Id);
        Assert.Equal(3 * nodeCount, after.Count);
        foreach (var (key, id) in after)
            Assert.Equal(expected.Contains(key), id != before[key]);
        var supersededIds = expected.Select(x => before[x]).ToArray();
        Assert.All(await verify.Assignments.Where(x => supersededIds.Contains(x.Id)).ToListAsync(), x =>
        {
            Assert.False(x.IsCurrent);
            Assert.Equal((int)ConvergenceState.Superseded, x.State);
        });
        Assert.All(await verify.Attempts.Where(x => supersededIds.Contains(x.AssignmentId)).ToListAsync(),
            x => Assert.Equal((int)ConvergenceState.Superseded, x.State));
        Assert.Equal(3 * nodeCount, await verify.Attempts.CountAsync(x => x.State == (int)ConvergenceState.Pending));
        Assert.Equal(1, await verify.Bundles.CountAsync(x => x.Digest == replaced.Digest));
        // The per-Target version issued four statements per Target (over 700 here); the set-based one a fixed few.
        Assert.True(counter.Total <= 30, $"{counter.Total} commands");
    }

    [Fact]
    public async Task History_is_pruned_behind_the_boundary_and_current_state_and_retained_revisions_survive()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        var node = await Enroll(coordinator, "history");
        var (b1, b2, b3, orphan) = (Bundle("skill v1"), Bundle("skill v2"), Bundle("skill v3"), Bundle("never assigned"));
        var (f1, f2) = (FileBundle("file v1"), FileBundle("file v2"));
        async Task<DesiredRevisionId> Publish(string revision, SnapshotBundle skill, SnapshotBundle file, params SnapshotBundle[] extra)
        {
            var result = await coordinator.AcceptSourceSnapshotAsync(new(revision, [skill, file, .. extra],
            [
                SkillsTarget(node.NodeId, skill.Digest),
                new(node.NodeId, "agent-file/claude", new("home", ".claude"), [], File: new("CLAUDE.md", file.Digest))
            ], [new("duplicate_skill", "A duplicate was resolved.", ["a"])], clock.GetUtcNow()));
            clock.Advance(TimeSpan.FromDays(1));
            return result.DesiredRevisionId!.Value;
        }
        async Task Agent(string? failing = null)
        {
            while ((await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment is { } assignment)
                await coordinator.ReportAttemptAsync(node.Authentication, new(assignment.AttemptId,
                    assignment.TargetName == failing ? ConvergenceState.Failed : ConvergenceState.Succeeded,
                    assignment.TargetName == failing ? "io" : null, null, clock.GetUtcNow()));
        }

        await Publish("r1", b1, f1, orphan);
        await Agent();
        await Publish("r1-same-content", b1, f1); // A revision with no Assignments of its own.
        await Publish("r2", b2, f1);
        await Agent();
        var r3 = await Publish("r3", b3, f1);
        await Agent(failing: "skills");
        var r4 = await Publish("r4", b3, f2);
        await Agent();
        var r1Skills = await db.Assignments.Where(x => x.TargetName == "skills").OrderBy(x => x.CreatedAt).Select(x => x.Id).FirstAsync();
        var r1Attempts = await db.Attempts.CountAsync(x => x.AssignmentId == r1Skills);
        Assert.True(r1Attempts > 0);
        async Task<string> Views() => JsonSerializer.Serialize(new object[]
        {
            await coordinator.GetDesiredRevisionAsync(r3), await coordinator.GetDesiredRevisionAsync(r4),
            await coordinator.GetNodeDetailAsync(node.NodeId, clock.GetUtcNow(), TimeSpan.FromMinutes(5))
        });

        // Within the retention window nothing goes. Past it, the newest retained revisions keep all their history; only the Bundle
        // that no Assignment ever referred to goes, since revision views show digests, not content.
        clock.Advance(TimeSpan.FromDays(30));
        Assert.Equal((0, 0, 0), Pruned(await coordinator.MaintainPersistenceAsync(Policy(retained: 1))));
        clock.Advance(TimeSpan.FromDays(170));
        Assert.Equal((0, 0, 1), Pruned(await coordinator.MaintainPersistenceAsync(Policy(retained: 100))));
        Assert.False(await db.Bundles.AnyAsync(x => x.Digest == orphan.Digest));
        // The Node is online: it has polled since its Assignments were superseded.
        await Agent();
        var views = await Views();

        // Only r4 is retained; r3 is the boundary. The first skills Assignment is superseded by r2's at or before the boundary
        // and r2's is newer and succeeded, so it goes with its Attempts and its now unreferenced Bundle. r2's Assignment stays: it
        // is the newest that succeeded. r1's file Assignment stays: it is still the file state at the boundary. The revision with
        // no Assignments goes; r1 and r2 still have Assignments.
        var pruned = await coordinator.MaintainPersistenceAsync(Policy(retained: 1));

        Assert.Equal((1, 1, 1), Pruned(pruned));
        db.ChangeTracker.Clear();
        Assert.False(await db.Assignments.AnyAsync(x => x.Id == r1Skills));
        Assert.Equal(0, await db.Attempts.CountAsync(x => x.AssignmentId == r1Skills));
        Assert.False(await db.DesiredRevisions.AnyAsync(x => x.SourceRevision == "r1-same-content"));
        Assert.Equal(["r1", "r2", "r3", "r4"], await db.DesiredRevisions.OrderBy(x => x.AcceptedAt).Select(x => x.SourceRevision).ToListAsync());
        var digests = await db.Bundles.Select(x => x.Digest).ToListAsync();
        Assert.Equal(new[] { b2, b3, f1, f2 }.Select(x => x.Digest).Order(), digests.Order());
        // The current state, the views of the retained and boundary revisions and the Node view are unchanged.
        Assert.Equal(views, await Views());
        Assert.Equal(2, await db.Assignments.CountAsync(x => x.IsCurrent));
        Assert.Null((await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment);
        Assert.Equal(f2.Content, await (await coordinator.GetBundleAsync(node.Authentication, f2.Digest)).ReadAllBytesAsync());
        Assert.Equal((0, 0, 0), Pruned(await coordinator.MaintainPersistenceAsync(Policy(retained: 1))));
        var invalid = await Assert.ThrowsAsync<CoordinationException>(() => coordinator.MaintainPersistenceAsync(Policy(retained: 0)));
        Assert.Equal("invalid_retention_policy", invalid.Code);
    }

    [Fact]
    public async Task Failed_ai_client_retries_back_off_exponentially_up_to_an_hour()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        var node = await Enroll(coordinator, "backoff");
        await coordinator.AcceptSourceSnapshotAsync(new("backoff", [],
            [new(node.NodeId, "ai-client/codex", new("home", ".codex"), [], AiClient: new("fleet.ai-client/v1", "codex", "native"))],
            [], clock.GetUtcNow()));
        var assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;

        foreach (var minutes in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            await coordinator.ReportAttemptAsync(node.Authentication,
                new(assignment.AttemptId, ConvergenceState.Failed, "ai_client_reconcile_failed", null, clock.GetUtcNow()));
            clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            Assert.Null((await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment);
            clock.Advance(TimeSpan.FromSeconds(1));
            assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
            Assert.NotNull(assignment);
        }
        Assert.Equal(9, await db.Attempts.CountAsync());
    }

    [Fact]
    public async Task Failed_bundle_downloads_retry_with_the_same_backoff_and_reset_on_operator_retry()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        var node = await Enroll(coordinator, "download");
        var bundle = Bundle("download");
        await coordinator.AcceptSourceSnapshotAsync(new("download", [bundle], [SkillsTarget(node.NodeId, bundle.Digest)], [],
            clock.GetUtcNow()));
        var assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        async Task Fail() => await coordinator.ReportAttemptAsync(node.Authentication,
            new(assignment.AttemptId, ConvergenceState.Failed, "bundle_download_failed", null, clock.GetUtcNow()));

        foreach (var minutes in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            await Fail();
            clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(1));
            Assert.Null((await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment);
            clock.Advance(TimeSpan.FromSeconds(1));
            var retry = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
            Assert.NotEqual(assignment.AttemptId, retry.AttemptId);
            Assert.Equal(assignment.AssignmentId, retry.AssignmentId);
            Assert.Equal(bundle.Digest, Assert.Single(retry.Skills).BundleDigest);
            assignment = retry;
        }
        Assert.Equal(9, await db.Attempts.CountAsync());

        // An Operator retry starts the backoff again from one minute.
        await Fail();
        await coordinator.RetryAssignmentAsync(new(node.NodeId, "skills", "operator"));
        assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        await Fail();
        clock.Advance(TimeSpan.FromMinutes(1));
        assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        await coordinator.ReportAttemptAsync(node.Authentication,
            new(assignment.AttemptId, ConvergenceState.Succeeded, null, null, clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Null((await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment);
        Assert.Equal((int)ConvergenceState.Succeeded, (await db.Assignments.AsNoTracking().SingleAsync()).State);
    }

    [Fact]
    public async Task Pending_work_the_agent_cannot_receive_does_not_block_automatic_retries()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        var node = await Enroll(coordinator, "hidden-pending");
        var bundle = Bundle("hidden-pending");
        await coordinator.AcceptSourceSnapshotAsync(new("hidden-pending-1", [bundle], [SkillsTarget(node.NodeId, bundle.Digest)], [],
            clock.GetUtcNow()));
        var assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        await coordinator.ReportAttemptAsync(node.Authentication,
            new(assignment.AttemptId, ConvergenceState.Failed, "bundle_download_failed", null, clock.GetUtcNow()));
        // An Antigravity Target is published for every Node, but this Agent cannot receive it.
        await coordinator.AcceptSourceSnapshotAsync(new("hidden-pending-2", [bundle],
            [SkillsTarget(node.NodeId, bundle.Digest),
             new(node.NodeId, "skills/antigravity", new("home", ".gemini/config/skills"), [new("review", bundle.Digest)])],
            [], clock.GetUtcNow()));

        clock.Advance(TimeSpan.FromHours(2));
        var retry = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        Assert.Equal("skills", retry.TargetName);
        Assert.Equal(assignment.AssignmentId, retry.AssignmentId);
        Assert.NotEqual(assignment.AttemptId, retry.AttemptId);
    }

    [Fact]
    public async Task Automatic_retries_skip_targets_the_agent_cannot_receive()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        var node = await Enroll(coordinator, "hidden-retry");
        var bundle = Bundle("hidden-retry");
        await coordinator.AcceptSourceSnapshotAsync(new("hidden-retry", [bundle],
            [SkillsTarget(node.NodeId, bundle.Digest),
             new(node.NodeId, "skills/claude", new("home", ".claude/skills"), [new("review", bundle.Digest)])],
            [], clock.GetUtcNow()));
        // An Agent that had the Claude Skills capability fails both downloads, skills/claude first; then it loses the capability.
        var claude = await db.Attempts.AsNoTracking()
            .Where(x => db.Assignments.Any(a => a.Id == x.AssignmentId && a.TargetName == "skills/claude")).SingleAsync();
        await coordinator.ReportAttemptAsync(node.Authentication,
            new(new(claude.Id), ConvergenceState.Failed, "bundle_download_failed", null, clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromMinutes(1));
        var skills = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow(), AgentCapabilities.ClaudeSkills)).Assignment!;
        Assert.Equal("skills", skills.TargetName);
        await coordinator.ReportAttemptAsync(node.Authentication,
            new(skills.AttemptId, ConvergenceState.Failed, "bundle_download_failed", null, clock.GetUtcNow()));

        // skills/claude is due first, but this Agent would never be served it, so it is not re-queued and does not hold up skills.
        Assert.Null((await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment);
        Assert.Equal(1, await db.Attempts.CountAsync(x => x.AssignmentId == claude.AssignmentId));
        clock.Advance(TimeSpan.FromHours(2));
        var retry = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        Assert.Equal("skills", retry.TargetName);
        Assert.Equal(1, await db.Attempts.CountAsync(x => x.AssignmentId == claude.AssignmentId));
        Assert.Equal(skills.AssignmentId, retry.AssignmentId);
    }

    [Fact]
    public async Task Other_failures_are_not_retried_automatically()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        var node = await Enroll(coordinator, "no-retry");
        var bundle = Bundle("no-retry");
        await coordinator.AcceptSourceSnapshotAsync(new("no-retry", [bundle], [SkillsTarget(node.NodeId, bundle.Digest)], [],
            clock.GetUtcNow()));
        var assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        await coordinator.ReportAttemptAsync(node.Authentication,
            new(assignment.AttemptId, ConvergenceState.Failed, "bundle_digest_mismatch", null, clock.GetUtcNow()));

        clock.Advance(TimeSpan.FromDays(1));
        Assert.Null((await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment);
        Assert.Equal(1, await db.Attempts.CountAsync());
        Assert.False(AutomaticRetryRules.IsRetried("bundle_digest_mismatch"));
    }

    [Fact]
    public async Task A_superseded_assignment_stays_until_its_node_polls_after_its_last_attempt_change()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        var node = await Enroll(coordinator, "offline");
        async Task Publish(string revision)
        {
            var bundle = Bundle(revision);
            await coordinator.AcceptSourceSnapshotAsync(new(revision, [bundle], [SkillsTarget(node.NodeId, bundle.Digest)], [],
                clock.GetUtcNow()));
            clock.Advance(TimeSpan.FromDays(1));
        }
        await Publish("offline-1");
        // The Agent starts applying offline-1 and goes offline before its result arrives. It keeps the report and sends it before
        // it polls again.
        var applying = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        await coordinator.ReportAttemptAsync(node.Authentication,
            new(applying.AttemptId, ConvergenceState.Applying, null, null, clock.GetUtcNow()));
        await Publish("offline-2");
        await Publish("offline-3");
        clock.Advance(TimeSpan.FromDays(200));

        // offline-2 is the boundary and supersedes offline-1's Assignment, which never succeeded, but the Node has not polled since.
        Assert.Equal(0, (await coordinator.MaintainPersistenceAsync(Policy(retained: 1))).AssignmentsDeleted);
        Assert.Equal(ReportOutcome.Stale, (await coordinator.ReportAttemptAsync(node.Authentication,
            new(applying.AttemptId, ConvergenceState.Failed, "io", null, clock.GetUtcNow()))).Outcome);
        await coordinator.PollAsync(node.Authentication, clock.GetUtcNow());
        // A poll in the same hour as the report could have started before it; the day after the last Attempt change is waited out.
        Assert.Equal(0, (await coordinator.MaintainPersistenceAsync(Policy(retained: 1))).AssignmentsDeleted);
        clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromHours(1));
        await coordinator.PollAsync(node.Authentication, clock.GetUtcNow());

        Assert.Equal(1, (await coordinator.MaintainPersistenceAsync(Policy(retained: 1))).AssignmentsDeleted);
        Assert.False(await db.Assignments.AnyAsync(x => x.Id == applying.AssignmentId.Value));
    }

    [Fact]
    public async Task A_report_whose_assignment_is_pruned_while_it_is_recorded_is_attempt_not_found()
    {
        Enrolled node;
        AgentAssignment assignment;
        await using (var setup = Database())
        {
            var publishing = Coordinator(setup);
            node = await Enroll(publishing, "report-race");
            var bundle = Bundle("report-race");
            await publishing.AcceptSourceSnapshotAsync(new("report-race", [bundle], [SkillsTarget(node.NodeId, bundle.Digest)], [],
                clock.GetUtcNow()));
            assignment = (await publishing.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        }
        // Retention deletes the Assignment, and its Attempts with it, after the report read the Attempt and before it locks the
        // Assignment.
        var prune = new BeforeCommand("FROM assignments WHERE \"Id\"", async () =>
        {
            await using var other = Database();
            await other.Assignments.Where(x => x.Id == assignment.AssignmentId.Value).ExecuteDeleteAsync();
        });
        await using var db = Database(prune);

        var error = await Assert.ThrowsAsync<CoordinationException>(() => Coordinator(db).ReportAttemptAsync(node.Authentication,
            new(assignment.AttemptId, ConvergenceState.Succeeded, null, null, clock.GetUtcNow())));
        Assert.Equal("attempt_not_found", error.Code);
        Assert.True(prune.Ran);
    }

    [Fact]
    public async Task An_operator_retry_starts_the_ai_client_retry_backoff_again()
    {
        await using var db = Database();
        var coordinator = Coordinator(db);
        var node = await Enroll(coordinator, "operator-retry");
        await coordinator.AcceptSourceSnapshotAsync(new("operator-retry", [],
            [new(node.NodeId, "ai-client/codex", new("home", ".codex"), [], AiClient: new("fleet.ai-client/v1", "codex", "native"))],
            [], clock.GetUtcNow()));
        var assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        async Task Fail() => await coordinator.ReportAttemptAsync(node.Authentication,
            new(assignment.AttemptId, ConvergenceState.Failed, "ai_client_reconcile_failed", null, clock.GetUtcNow()));
        foreach (var minutes in new[] { 1, 2, 4, 8, 16, 32 })
        {
            await Fail();
            clock.Advance(TimeSpan.FromMinutes(minutes));
            assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        }
        // The seventh failure: the next automatic retry would wait an hour.
        await Fail();
        clock.Advance(TimeSpan.FromMinutes(5));

        await coordinator.RetryAssignmentAsync(new(node.NodeId, "ai-client/codex", "operator"));
        assignment = (await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment!;
        await Fail();
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.NotNull((await coordinator.PollAsync(node.Authentication, clock.GetUtcNow())).Assignment);
    }

    private static PersistenceMaintenancePolicy Policy(int retained) =>
        new(null, null, 500, TimeSpan.FromDays(90), retained);

    private static (int, int, int) Pruned(PersistenceMaintenanceResult result) =>
        (result.AssignmentsDeleted, result.DesiredRevisionsDeleted, result.BundlesDeleted);

    private FleetDbContext Database(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<FleetDbContext>().UseNpgsql(postgres.GetConnectionString());
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new(options.Options);
    }

    private PostgresFleetCoordinator Coordinator(FleetDbContext db) => new(db, clock, settings);

    private async Task<Enrolled> Enroll(IFleetCoordinator coordinator, string name)
    {
        var authorization = await coordinator.CreateEnrollmentAuthorizationAsync(
            new("operator", clock.GetUtcNow() + TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(2)));
        var nodeId = new NodeId(Guid.NewGuid());
        var issued = new IssuedNodeCredential(nodeId, new(Guid.NewGuid()), Sha(Guid.NewGuid().ToString()),
            clock.GetUtcNow() - TimeSpan.FromMinutes(1), clock.GetUtcNow() + TimeSpan.FromDays(3650), "certificate"u8.ToArray());
        await coordinator.CompleteEnrollmentAsync(new(authorization.Token, Sha("csr-" + name), name, "linux", issued, TestManifest.NoAliases));
        return new(nodeId, new(nodeId, issued.CredentialId, issued.CertificateSha256));
    }

    private static SnapshotTarget SkillsTarget(NodeId node, params string[] digests) =>
        new(node, "skills", new("home", ".agents/skills"), digests.Select((digest, i) => new SnapshotSkill("skill-" + i, digest)).ToList());

    private static SnapshotBundle Bundle(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        return new(Sha(bytes), "fleet.bundle/v1", bytes.Length, bytes);
    }

    private static SnapshotBundle FileBundle(string text)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var digest = Sha(System.Text.Encoding.UTF8.GetBytes("fleet.file/v1\0").Concat(bytes).ToArray());
        return new(digest, "fleet.file/v1", bytes.Length, bytes);
    }

    private static string Sha(string text) => Sha(System.Text.Encoding.UTF8.GetBytes(text));
    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed record Enrolled(NodeId NodeId, NodeAuthentication Authentication);

    private sealed class MutableTimeProvider(DateTimeOffset current) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan amount) => current += amount;
    }

    /// <summary>Runs an action once, before the first query whose text contains a fragment.</summary>
    private sealed class BeforeCommand(string fragment, Func<Task> action) : DbCommandInterceptor
    {
        public bool Ran { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Ran && command.CommandText.Contains(fragment, StringComparison.Ordinal))
            {
                Ran = true;
                await action();
            }
            return result;
        }
    }
}
