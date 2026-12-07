using System.Data.Common;
using System.Security.Cryptography;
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
    public async Task Workspace_row_is_checked_once_per_request_scope()
    {
        Enrolled node;
        await using (var setup = Database()) node = await Enroll(Coordinator(setup), "workspace-once");
        var counter = new CommandCounter();
        await using var db = Database(counter);
        var coordinator = Coordinator(db);

        // What one Agent request does: the authentication handler looks up the certificate, then the route polls.
        Assert.NotNull(await coordinator.FindActiveNodeByCertificateAsync(node.Authentication.CertificateSha256));
        await coordinator.PollAsync(node.Authentication, clock.GetUtcNow());

        Assert.Equal(1, counter.Count("INSERT INTO workspaces"));
        Assert.Equal(1, counter.Count("FROM workspaces"));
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

    private FleetDbContext Database(CommandCounter? counter = null)
    {
        var options = new DbContextOptionsBuilder<FleetDbContext>().UseNpgsql(postgres.GetConnectionString());
        if (counter is not null) options.AddInterceptors(counter);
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
        await coordinator.CompleteEnrollmentAsync(new(authorization.Token, Sha("csr-" + name), name, "linux", issued));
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

    /// <summary>Records the text of every command the context sends.</summary>
    private sealed class CommandCounter : DbCommandInterceptor
    {
        private readonly List<string> commands = [];

        public int Total { get { lock (commands) return commands.Count; } }

        public int Count(string fragment) { lock (commands) return commands.Count(x => x.Contains(fragment, StringComparison.Ordinal)); }

        public void Reset() { lock (commands) commands.Clear(); }

        private void Record(DbCommand command) { lock (commands) commands.Add(command.CommandText); }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<object> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ScalarExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
