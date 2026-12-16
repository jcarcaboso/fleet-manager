using System.Data;
using Fleet.Core.Coordination;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Server.Persistence;

// Agent reports about its Node (IAgentProtocol): disk usage, telemetry, drift and repair failures, each written under the Node row
// lock, and reports about the Agent's own update.
internal sealed partial class AgentProtocolStore
{
    // Locks the Node an Agent report comes from, after Authenticate, and throws node_unauthorized if it is gone or revoked by now.
    private async Task LockReportingNodeAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        var node = await NodeForUpdate(nodeId).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (node is null || node.RevokedAt is not null) throw Error("node_unauthorized", "Node credential is not active.");
    }

    public async Task RecordDiskUsageAsync(NodeAuthentication authentication, DiskUsageReport report,
        CancellationToken cancellationToken = default)
    {
        DiskUsageRules.Validate(report);
        await Authenticate(authentication, clock.GetUtcNow(), false, cancellationToken);
        var nodeId = authentication.NodeId.Value;
        var labels = report.Volumes.Select(x => x.Label).ToArray();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // The Node row lock serializes reports of one Node with each other and with refresh requests: two concurrent reports with
        // different volumes cannot both survive, and a Node removed in the meantime cannot violate the foreign key.
        await LockReportingNodeAsync(nodeId, cancellationToken);
        // Taken under the lock: a refresh request that committed before the lock was acquired is older than this receipt, and one that
        // is made later waits for the lock, so a report never clears a request that arrived after it.
        var now = TruncateToMicroseconds(clock.GetUtcNow());
        foreach (var volume in report.Volumes)
            await db.Database.ExecuteSqlInterpolatedAsync($$"""
                INSERT INTO node_disk_usage ("NodeId", "Label", "TotalBytes", "UsedBytes", "AvailableBytes", "MeasuredAt")
                VALUES ({{nodeId}}, {{volume.Label}}, {{volume.TotalBytes}}, {{volume.UsedBytes}}, {{volume.AvailableBytes}}, {{now}})
                ON CONFLICT ("NodeId", "Label") DO UPDATE SET "TotalBytes" = EXCLUDED."TotalBytes", "UsedBytes" = EXCLUDED."UsedBytes",
                    "AvailableBytes" = EXCLUDED."AvailableBytes", "MeasuredAt" = EXCLUDED."MeasuredAt"
                """, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM node_disk_usage WHERE \"NodeId\" = {nodeId} AND \"Label\" <> ALL({labels})", cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE nodes SET \"DiskUsageRefreshRequestedAt\" = NULL WHERE \"Id\" = {nodeId} AND \"DiskUsageRefreshRequestedAt\" <= {now}",
            cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RecordAgentTelemetryAsync(NodeAuthentication authentication, AgentTelemetryReport report,
        CancellationToken cancellationToken = default)
    {
        var sanitized = AgentTelemetryRules.Sanitize(report);
        await Authenticate(authentication, clock.GetUtcNow(), false, cancellationToken);
        var nodeId = authentication.NodeId.Value;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // The Node row lock serializes reports of one Node, and a Node removed in the meantime cannot violate the foreign key.
        await LockReportingNodeAsync(nodeId, cancellationToken);
        var now = TruncateToMicroseconds(clock.GetUtcNow());
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO node_telemetry ("NodeId", "AgentVersion", "OsName", "OsVersion", "OsKernel", "Arch", "Hostname", "User",
                "InstallMethod", "ServiceManager", "StateDirectory", "ReportedAt")
            VALUES ({{nodeId}}, {{sanitized.AgentVersion}}, {{sanitized.OsName}}, {{sanitized.OsVersion}}, {{sanitized.OsKernel}},
                {{sanitized.Arch}}, {{sanitized.Hostname}}, {{sanitized.User}}, {{sanitized.InstallMethod}}, {{sanitized.ServiceManager}},
                {{sanitized.StateDirectory}}, {{now}})
            ON CONFLICT ("NodeId") DO UPDATE SET "AgentVersion" = EXCLUDED."AgentVersion", "OsName" = EXCLUDED."OsName",
                "OsVersion" = EXCLUDED."OsVersion", "OsKernel" = EXCLUDED."OsKernel", "Arch" = EXCLUDED."Arch",
                "Hostname" = EXCLUDED."Hostname", "User" = EXCLUDED."User", "InstallMethod" = EXCLUDED."InstallMethod",
                "ServiceManager" = EXCLUDED."ServiceManager", "StateDirectory" = EXCLUDED."StateDirectory",
                "ReportedAt" = EXCLUDED."ReportedAt"
            """, cancellationToken);
        // An Agent upgraded by hand, or whose final update report was lost, proves the update succeeded once its telemetry reaches TargetVersion.
        if (SemanticVersion.TryParse(sanitized.AgentVersion, out var reported))
        {
            var update = await db.AgentUpdates
                .FromSqlInterpolated($"SELECT * FROM agent_updates WHERE \"NodeId\" = {nodeId} FOR UPDATE")
                .SingleOrDefaultAsync(cancellationToken);
            if (update is not null && AgentUpdateRules.IsActive(update.State) &&
                SemanticVersion.TryParse(update.TargetVersion, out var target) && reported >= target)
            {
                update.State = AgentUpdateRules.Succeeded;
                update.ErrorCode = null;
                update.UpdatedAt = now;
                update.FinishedAt = now;
                db.AuditEvents.Add(UpdateAudit("agent.update_succeeded", nodeId.ToString("D"), now, nodeId, sanitized.AgentVersion));
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RecordDriftAsync(NodeAuthentication authentication, DriftReport report, CancellationToken cancellationToken = default)
    {
        DriftRules.Validate(report);
        await Authenticate(authentication, clock.GetUtcNow(), false, cancellationToken);
        var nodeId = authentication.NodeId.Value;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // The Node row lock serializes the reports of one Node, so the pruning below always sees all earlier events, and a Node
        // removed in the meantime cannot violate the foreign key.
        await LockReportingNodeAsync(nodeId, cancellationToken);
        var target = report.Target;
        if (!await db.Assignments.AnyAsync(x => x.NodeId == nodeId && x.IsCurrent && x.TargetName == target, cancellationToken))
            throw Error("invalid_request", "target is not an assigned Target of this Node.");
        db.NodeDriftEvents.Add(new NodeDriftEventRow
        {
            Id = Guid.CreateVersion7(),
            NodeId = nodeId,
            Target = target,
            Files = [.. report.Files],
            DetectedAt = TruncateToMicroseconds(clock.GetUtcNow())
        });
        await db.SaveChangesAsync(cancellationToken);
        var keep = DriftRules.MaximumEvents;
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            DELETE FROM node_drift_events WHERE "NodeId" = {{nodeId}} AND "Id" IN (
                SELECT "Id" FROM node_drift_events WHERE "NodeId" = {{nodeId}} ORDER BY "DetectedAt" DESC, "Id" DESC OFFSET {{keep}})
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task RecordRepairFailuresAsync(NodeAuthentication authentication, RepairFailureReport report,
        CancellationToken cancellationToken = default)
    {
        var clean = RepairFailureRules.Sanitize(report);
        await Authenticate(authentication, clock.GetUtcNow(), false, cancellationToken);
        var nodeId = authentication.NodeId.Value;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // The Node row lock serializes the reports of one Node, so the replacement below always starts from the latest stored set,
        // and a Node removed in the meantime cannot violate the foreign key.
        await LockReportingNodeAsync(nodeId, cancellationToken);
        var targets = clean.Failures.Select(x => x.Target).ToArray();
        var current = targets.Length == 0 ? new Dictionary<string, Guid>() : await db.Assignments.AsNoTracking()
            .Where(x => x.NodeId == nodeId && x.IsCurrent && targets.Contains(x.TargetName))
            .ToDictionaryAsync(x => x.TargetName, x => x.Id, StringComparer.Ordinal, cancellationToken);
        var accepted = RepairFailureRules.OfCurrentAssignments(clean, current);
        var stored = await db.NodeRepairFailures.Where(x => x.NodeId == nodeId).ToListAsync(cancellationToken);
        var now = TruncateToMicroseconds(clock.GetUtcNow());
        foreach (var row in stored.Where(x => !accepted.ContainsKey(x.Target))) db.NodeRepairFailures.Remove(row);
        foreach (var failure in accepted.Values)
        {
            var row = stored.SingleOrDefault(x => x.Target == failure.Target);
            if (row is null)
            {
                row = new NodeRepairFailureRow { NodeId = nodeId, Target = failure.Target, ErrorCode = failure.ErrorCode, Diagnostic = failure.Diagnostic };
                db.NodeRepairFailures.Add(row);
            }
            row.FailedSince = RepairFailureRules.FailedSince(row.FailedSince, row.AssignmentId, row.ErrorCode, failure, now);
            row.AssignmentId = failure.AssignmentId.Value;
            row.ErrorCode = failure.ErrorCode;
            row.Diagnostic = failure.Diagnostic;
            row.Path = failure.Path;
            row.Step = failure.Step;
            row.ReportedAt = now;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<bool> RecordAgentUpdateReportAsync(NodeAuthentication authentication, AgentUpdateReport report,
        CancellationToken cancellationToken = default)
    {
        var valid = AgentUpdateRules.Validate(report);
        await Authenticate(authentication, clock.GetUtcNow(), false, cancellationToken);
        var id = authentication.NodeId.Value;
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var row = await db.AgentUpdates.FromSqlInterpolated($"SELECT * FROM agent_updates WHERE \"NodeId\" = {id} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (row is null || row.UpdateId != valid.UpdateId || row.TargetVersion != valid.Version || !AgentUpdateRules.CanMove(row.State, valid.State))
            return false;
        if (row.State == valid.State) return true;
        var now = TruncateToMicroseconds(clock.GetUtcNow());
        row.State = valid.State;
        row.ErrorCode = valid.ErrorCode;
        row.UpdatedAt = now;
        if (AgentUpdateRules.IsFinished(valid.State))
        {
            row.FinishedAt = now;
            db.AuditEvents.Add(UpdateAudit($"agent.update_{valid.State}", id.ToString("D"), now, id, valid.ErrorCode ?? valid.Version));
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }
}
