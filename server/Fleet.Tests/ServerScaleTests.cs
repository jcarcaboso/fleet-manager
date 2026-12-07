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
