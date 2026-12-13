using Fleet.Core.Coordination;
using Fleet.Server.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Testcontainers.PostgreSql;

namespace Fleet.Tests;

/// <summary>Newest-first keyset pages: every row once across equal timestamps, and the cursor as one row comparison.</summary>
public sealed class OperatorPagingTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17.5-alpine").Build();
    private readonly FleetCoordinationOptions settings = new() { WorkspaceId = new(Guid.NewGuid()), WorkspaceName = "paging" };
    private static readonly DateTimeOffset Tie = new(2031, 5, 5, 12, 0, 0, TimeSpan.Zero);
    private readonly Guid nodeId = Guid.NewGuid();
    // Fixed IDs for the five tied revisions: the one under test has tied rows on both sides of it in every run.
    private static readonly Guid[] TiedRevisions =
        [.. Enumerable.Range(1, 5).Select(i => new Guid($"00000000-0000-0000-0000-00000000000{i}"))];
    private static readonly Guid TiedRevision = TiedRevisions[2];

    // Five rows share one timestamp, with one older and one newer row around them, in every list.
    private static readonly DateTimeOffset[] Times =
        [Tie.AddMinutes(1), Tie, Tie, Tie, Tie, Tie, Tie.AddMinutes(-1)];

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        await using var db = Database();
        await db.Database.MigrateAsync();
        await Coordinator(db).GetAuditEventsAsync(new(1));
        var workspace = settings.WorkspaceId.Value;
        db.Nodes.Add(new() { Id = nodeId, WorkspaceId = workspace, Name = "paging", Platform = "linux", EnrolledAt = Tie });
        for (var i = 0; i < Times.Length; i++)
        {
            var at = Times[i];
            var revision = at == Tie ? TiedRevisions[i - 1] : Guid.NewGuid();
            var rollout = Guid.NewGuid();
            var assignment = Guid.NewGuid();
            db.DesiredRevisions.Add(new() { Id = revision, WorkspaceId = workspace, SourceRevision = "rev-" + i, AcceptedAt = at });
            db.Rollouts.Add(new() { Id = rollout, DesiredRevisionId = revision, CreatedAt = at });
            db.Assignments.Add(new()
            {
                Id = assignment,
                RolloutId = rollout,
                DesiredRevisionId = revision,
                NodeId = nodeId,
                TargetName = "skills",
                TargetBase = "home",
                TargetPath = ".agents/skills",
                CreatedAt = at
            });
            db.Attempts.Add(new() { Id = Guid.NewGuid(), AssignmentId = assignment, RolloutId = rollout, NodeId = nodeId, UpdatedAt = at });
            db.SourceScans.Add(new() { Id = Guid.NewGuid(), WorkspaceId = workspace, SourceRevision = "rev-" + i, ObservedAt = at });
            db.Enrollments.Add(new()
            {
                Id = Guid.NewGuid(),
                WorkspaceId = workspace,
                TokenSha256 = Guid.NewGuid().ToString("N"),
                CreatedBy = "tester",
                ExpiresAt = at
            });
            db.AuditEvents.Add(new() { Id = Guid.NewGuid(), WorkspaceId = workspace, RecordedAt = at, Action = "paging." + i, Actor = "tester" });
        }
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await postgres.DisposeAsync();

    [Fact]
    public async Task Newest_first_lists_return_every_row_once_across_equal_timestamps()
    {
        await using var db = Database();
        var queries = Coordinator(db);
        var node = new NodeId(nodeId);

        Assert.Equal(await db.DesiredRevisions.OrderByDescending(x => x.AcceptedAt).ThenByDescending(x => x.Id).Select(x => x.Id).ToListAsync(),
            await Walk(p => queries.GetDesiredRevisionsAsync(p), x => x.DesiredRevisionId.Value));
        Assert.Equal(await db.Rollouts.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Select(x => x.Id).ToListAsync(),
            await Walk(p => queries.GetRolloutsAsync(p), x => x.RolloutId.Value));
        Assert.Equal(await db.SourceScans.OrderByDescending(x => x.ObservedAt).ThenByDescending(x => x.Id).Select(x => x.Id).ToListAsync(),
            await Walk(p => queries.GetSourceScansAsync(p), x => x.ScanId));
        Assert.Equal(await db.Enrollments.OrderByDescending(x => x.ExpiresAt).ThenByDescending(x => x.Id).Select(x => x.Id).ToListAsync(),
            await Walk(p => queries.GetEnrollmentLinksAsync(p, Tie), x => x.Id));
        Assert.Equal(await db.Attempts.OrderByDescending(x => x.UpdatedAt).ThenByDescending(x => x.Id).Select(x => x.Id).ToListAsync(),
            await Walk(p => queries.GetNodeAttemptsAsync(node, null, p), x => x.AttemptId.Value));
        // Audit events carry no ID on the wire; each seeded action is unique.
        var audit = await db.AuditEvents.Where(x => x.Action.StartsWith("paging."))
            .OrderByDescending(x => x.RecordedAt).ThenByDescending(x => x.Id).Select(x => x.Action).ToListAsync();
        Assert.Equal(audit, (await Walk(p => queries.GetAuditEventsAsync(p), x => x.Action)).Where(x => x.StartsWith("paging.")));
        Assert.Equal(Times.Length, audit.Count);
    }

    [Fact]
    public async Task Previous_revision_of_a_tied_revision_is_the_next_one_in_newest_first_order()
    {
        await using var db = Database();
        var order = await db.DesiredRevisions.OrderByDescending(x => x.AcceptedAt).ThenByDescending(x => x.Id).Select(x => x.Id).ToListAsync();

        var detail = await Coordinator(db).GetDesiredRevisionAsync(new(TiedRevision));

        Assert.Equal(order[order.IndexOf(TiedRevision) + 1], detail.Previous!.DesiredRevisionId.Value);
        Assert.Contains(detail.Previous.DesiredRevisionId.Value, TiedRevisions);
    }

    [Fact]
    public async Task Cursor_is_sent_as_one_row_comparison()
    {
        var counter = new CommandCounter();
        await using var db = Database(counter);
        var queries = Coordinator(db);
        var node = new NodeId(nodeId);
        // A row comparison that ends on the ID column and is bound to a parameter. It names no table alias, which EF chooses.
        const string rowComparison = "\"Id\") < (@";
        var lists = new Func<string, Task>[]
        {
            async c => await queries.GetDesiredRevisionsAsync(Newest(c)),
            async c => await queries.GetRolloutsAsync(Newest(c)),
            async c => await queries.GetSourceScansAsync(Newest(c)),
            async c => await queries.GetEnrollmentLinksAsync(Newest(c), Tie),
            async c => await queries.GetAuditEventsAsync(Newest(c)),
            async c => await queries.GetNodeAttemptsAsync(node, null, Newest(c)),
        };
        var cursor = Cursor(Tie, Guid.NewGuid());
        foreach (var next in lists)
        {
            counter.Reset();
            await next(cursor);
            Assert.Equal(1, counter.Count(rowComparison));
            Assert.Equal(0, counter.Count(" OR "));
        }
        counter.Reset();
        await queries.GetDesiredRevisionAsync(new(TiedRevision));
        Assert.Equal(1, counter.Count(rowComparison));
    }

    private static PageRequest Newest(string? cursor) => new(2, cursor, PageOrder.Newest);

    // The cursor format OperatorQueryStore writes: UTC ticks and the ID, base64url.
    private static string Cursor(DateTimeOffset at, Guid id) => Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlEncode(
        System.Text.Encoding.UTF8.GetBytes(at.UtcTicks + ":" + id.ToString("N")));

    private static async Task<List<TKey>> Walk<T, TKey>(Func<PageRequest, Task<Page<T>>> list, Func<T, TKey> key)
    {
        var seen = new List<TKey>();
        string? cursor = null;
        var pages = 0;
        do
        {
            Assert.True(++pages <= 20, "the list never reached its last page");
            var page = await list(Newest(cursor));
            seen.AddRange(page.Items.Select(key));
            cursor = page.NextCursor;
        } while (cursor is not null);
        return seen;
    }

    private FleetDbContext Database(IInterceptor? interceptor = null)
    {
        var options = new DbContextOptionsBuilder<FleetDbContext>().UseNpgsql(postgres.GetConnectionString());
        if (interceptor is not null) options.AddInterceptors(interceptor);
        return new(options.Options);
    }

    private PostgresFleetCoordinator Coordinator(FleetDbContext db) => new(db, TimeProvider.System, settings);
}
