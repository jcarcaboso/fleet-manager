using System.Security.Cryptography;
using System.Text;
using Fleet.Core.Coordination;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Fleet.Server.Persistence;

/// <summary>
/// What the role stores of one request scope share: the scope's <see cref="FleetDbContext"/> with its transactions, the clock,
/// the options and the Workspace check. Registered once per scope.
/// </summary>
internal sealed class CoordinationContext(FleetDbContext db, TimeProvider clock, FleetCoordinationOptions options,
    WorkspaceCheck workspace)
{
    public FleetDbContext Db { get; } = db;
    public TimeProvider Clock { get; } = clock;
    public FleetCoordinationOptions Options { get; } = options;
    public WorkspaceCheck Workspace { get; } = workspace;
}

/// <summary>
/// Whether the Workspace row has been seen committed with the configured ID. The Server registers one per process, so only its first
/// request pays the INSERT and SELECT. That holds because the Workspace row is never deleted or changed, and a restore goes into a
/// separate empty database that a new Server process opens (backup-restore.md). A database swapped under a running Server still
/// cannot mix Workspaces: every query also filters by the configured Workspace ID. One emptied under a running Server is not
/// repaired until a restart: Agents are refused, enrollment fails, and /health/ready, which checks the row itself, answers 503.
/// </summary>
internal sealed class WorkspaceCheck
{
    private volatile bool verified;

    public bool Verified { get => verified; set => verified = value; }
}

// The support code the role stores share: the Workspace check, Node row locks, alias changes, input checks, audit rows and time
// truncation. Each role interface has its own store: NodeCredentialLookup, AgentProtocolStore, SourcePublicationStore,
// OperatorCommandStore, OperatorQueryStore and MaintenanceStore.
internal abstract class CoordinationStore(CoordinationContext context)
{
    protected readonly FleetDbContext db = context.Db;
    protected readonly TimeProvider clock = context.Clock;
    protected readonly FleetCoordinationOptions options = context.Options;

    // Serializes source publication with Node removal. Both take it before they lock or read Node rows.
    protected const string PublicationLockSql = "SELECT pg_advisory_xact_lock(1179403596)";

    protected IQueryable<NodeRow> NodeForUpdate(Guid id) =>
        db.Nodes.FromSqlInterpolated($"SELECT * FROM nodes WHERE \"Id\" = {id} FOR UPDATE");

    protected static AttemptRow NewPendingAttempt(Guid assignmentId, Guid rolloutId, Guid nodeId, DateTimeOffset at) => new()
    {
        Id = Guid.NewGuid(),
        AssignmentId = assignmentId,
        RolloutId = rolloutId,
        NodeId = nodeId,
        State = (int)ConvergenceState.Pending,
        UpdatedAt = at
    };

    protected async Task EnsureWorkspace(CancellationToken cancellationToken)
    {
        if (context.Workspace.Verified) return;
        var workspaceId = options.WorkspaceId.Value;
        var workspaceName = options.WorkspaceName;
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO workspaces (\"Id\", \"SingletonKey\", \"Name\") VALUES ({workspaceId}, 1, {workspaceName}) ON CONFLICT (\"SingletonKey\") DO NOTHING", cancellationToken);
        var actual = await db.Workspaces.AsNoTracking().Select(x => x.Id).SingleAsync(cancellationToken);
        if (actual != workspaceId) throw Error("workspace_mismatch", "The database belongs to a different Workspace.");
        // A row inserted inside a transaction that may still roll back is not remembered.
        if (inserted == 0 || db.Database.CurrentTransaction is null) context.Workspace.Verified = true;
    }

    protected async Task ChangeNodeAlias(NodeRow node, string alias, string actor, Guid? credentialId,
        CancellationToken cancellationToken)
    {
        if (node.Name == alias) return;
        if (await db.Nodes.AnyAsync(x => x.WorkspaceId == options.WorkspaceId.Value && x.Name == alias && x.Id != node.Id,
                cancellationToken))
            throw Error("node_alias_in_use", "The Node alias is already registered in this Workspace.");
        node.Name = alias;
        db.AuditEvents.Add(Audit("node_alias_changed", actor, clock.GetUtcNow(), node.Id, credentialId));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "IX_nodes_WorkspaceId_Name" })
        {
            throw Error("node_alias_in_use", "The Node alias is already registered in this Workspace.");
        }
    }

    protected static string Required(string value, int maximum, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum) throw Error("invalid_" + field, $"{field} is required and bounded.");
        return value;
    }

    protected static void ValidateSha256(string value, string field)
    {
        var hex = value.StartsWith("sha256:", StringComparison.Ordinal) ? value[7..] : value;
        if (hex.Length != 64 || !hex.All(Uri.IsHexDigit)) throw Error("invalid_" + field, $"{field} must be a SHA-256 digest.");
    }

    protected static DateTimeOffset TruncateToMicroseconds(DateTimeOffset value) => new(value.UtcTicks / 10 * 10, TimeSpan.Zero);

    protected static DateTimeOffset TruncateToHour(DateTimeOffset value)
    {
        var utc = value.UtcDateTime;
        return new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
    }

    protected static string TokenDigest(string token) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes("fleet-enrollment-token-v1\0" + token))).ToLowerInvariant();
    protected static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    protected static CoordinationException Error(string code, string message) => new(code, message);
    protected AuditEventRow Audit(string action, string actor, DateTimeOffset at, Guid? nodeId = null, Guid? credentialId = null) =>
        new()
        {
            Id = Guid.NewGuid(),
            WorkspaceId = options.WorkspaceId.Value,
            RecordedAt = at,
            Action = action,
            Actor = Required(actor, 200, "actor"),
            NodeId = nodeId,
            CredentialId = credentialId
        };

    protected static AgentUpdateStatus Status(AgentUpdateRow row) => new(row.FromVersion, row.TargetVersion, row.State, row.ErrorCode,
        row.RequestedBy, row.RequestedAt, row.UpdatedAt, row.FinishedAt);

    protected AuditEventRow UpdateAudit(string action, string actor, DateTimeOffset at, Guid nodeId, string detail)
    {
        var audit = Audit(action, actor, at, nodeId);
        audit.Detail = detail.Length <= 64 ? detail : detail[..64];
        return audit;
    }
}
