using Fleet.Core.Coordination;
using Microsoft.EntityFrameworkCore;

namespace Fleet.Server.Persistence;

// Persistence maintenance (IPersistenceMaintenance): batched scrubbing and deletion of expired data and history.
public sealed partial class PostgresFleetCoordinator
{
    private const int CheckinRetentionDays = 7;

    public async Task<PersistenceMaintenanceResult> MaintainPersistenceAsync(PersistenceMaintenancePolicy policy,
        CancellationToken cancellationToken = default)
    {
        if (policy.BatchSize is < 1 or > 10_000 || policy.AuditEventRetention <= TimeSpan.Zero ||
            policy.SourceScanRetention <= TimeSpan.Zero || policy.HistoryRetention <= TimeSpan.Zero || policy.RetainedRevisions < 1)
            throw Error("invalid_retention_policy",
                "Retention periods must be positive, at least one revision must be retained and batch size must be between 1 and 10,000.");
        await EnsureWorkspace(cancellationToken);
        var now = clock.GetUtcNow();
        var workspaceId = options.WorkspaceId.Value;
        var scrubbed = await db.Database.ExecuteSqlInterpolatedAsync($$"""
            WITH expired AS (
                SELECT "Id" FROM enrollment_authorizations
                WHERE "WorkspaceId" = {{workspaceId}} AND "DeliveryPayload" IS NOT NULL AND "RetryUntil" < {{now}}
                ORDER BY "RetryUntil" LIMIT {{policy.BatchSize}} FOR UPDATE SKIP LOCKED
            )
            UPDATE enrollment_authorizations e SET "DeliveryPayload" = NULL
            FROM expired WHERE e."Id" = expired."Id"
            """, cancellationToken);
        var auditDeleted = policy.AuditEventRetention is TimeSpan auditRetention
            ? await DeleteAuditEvents(workspaceId, now - auditRetention, policy.BatchSize, cancellationToken) : 0;
        var scansDeleted = policy.SourceScanRetention is TimeSpan scanRetention
            ? await DeleteSourceScans(workspaceId, now - scanRetention, policy.BatchSize, cancellationToken) : 0;
        // Check-in history is operational telemetry with a fixed window, independent of the opt-in retention policy.
        var checkinsDeleted = await DeleteCheckins(now.AddDays(-CheckinRetentionDays), policy.BatchSize, cancellationToken);
        var history = policy.HistoryRetention is TimeSpan historyRetention
            ? await PruneHistory(workspaceId, now - historyRetention, policy.RetainedRevisions, policy.BatchSize, cancellationToken)
            : (Assignments: 0, Revisions: 0, Bundles: 0);
        return new(scrubbed, auditDeleted, scansDeleted, checkinsDeleted, history.Assignments, history.Revisions, history.Bundles);
    }

    // The boundary revision is the newest one that is both older than the cutoff and outside the newest retained revisions. The
    // state at the boundary (for each Node and Target, its newest Assignment up to the boundary) and everything after it are kept,
    // which is all that the revision views read for the boundary's successors: their own Assignments, the state at each of them
    // and at its predecessor, and the previous Assignment of each changed Target. Revisions are ordered by (AcceptedAt, Id) as in
    // those views. Parameters: {0} Workspace, {1} cutoff, {2} retained revisions.
    private const string BoundarySql = """
        boundary AS (
            SELECT older."AcceptedAt", older."Id" FROM (
                SELECT "AcceptedAt", "Id" FROM desired_revisions WHERE "WorkspaceId" = {0}
                ORDER BY "AcceptedAt" DESC, "Id" DESC OFFSET {2}) older
            WHERE older."AcceptedAt" < {1}
            ORDER BY older."AcceptedAt" DESC, older."Id" DESC LIMIT 1)
        """;

    // A superseded Assignment goes when its Target has a newer Assignment at or before the boundary, unless it is the Target's
    // newest Assignment with a succeeded Attempt, which the Node view shows as the last applied revision. Its Skills, file,
    // AI-client settings and Attempts are deleted with it. Parameters as BoundarySql, then {3} succeeded state and {4} batch size.
    private const string PruneAssignmentsSql = $$"""
        WITH {{BoundarySql}},
        expired AS (
            SELECT a."Id" FROM assignments a
            JOIN desired_revisions ar ON ar."Id" = a."DesiredRevisionId"
            CROSS JOIN boundary b
            WHERE NOT a."IsCurrent" AND ar."WorkspaceId" = {0}
              AND EXISTS (
                SELECT 1 FROM assignments n JOIN desired_revisions nr ON nr."Id" = n."DesiredRevisionId"
                WHERE n."NodeId" = a."NodeId" AND n."TargetName" = a."TargetName"
                  AND (nr."AcceptedAt", nr."Id") > (ar."AcceptedAt", ar."Id")
                  AND (nr."AcceptedAt", nr."Id") <= (b."AcceptedAt", b."Id"))
              AND (NOT EXISTS (SELECT 1 FROM attempts t WHERE t."AssignmentId" = a."Id" AND t."State" = {3})
                OR EXISTS (
                  SELECT 1 FROM assignments n JOIN desired_revisions nr ON nr."Id" = n."DesiredRevisionId"
                  WHERE n."NodeId" = a."NodeId" AND n."TargetName" = a."TargetName"
                    AND (nr."AcceptedAt", nr."Id") > (ar."AcceptedAt", ar."Id")
                    AND EXISTS (SELECT 1 FROM attempts t WHERE t."AssignmentId" = n."Id" AND t."State" = {3})))
            ORDER BY ar."AcceptedAt", a."Id" LIMIT {4} FOR UPDATE OF a SKIP LOCKED)
        DELETE FROM assignments x USING expired WHERE x."Id" = expired."Id"
        """;

    // A revision before the boundary goes once no Assignment refers to it; its Rollouts and source warnings go with it.
    // Parameters as BoundarySql, then {3} batch size.
    private const string PruneRevisionsSql = $$"""
        WITH {{BoundarySql}},
        expired AS (
            SELECT r."Id" FROM desired_revisions r CROSS JOIN boundary b
            WHERE r."WorkspaceId" = {0} AND (r."AcceptedAt", r."Id") < (b."AcceptedAt", b."Id")
              AND NOT EXISTS (SELECT 1 FROM assignments a WHERE a."DesiredRevisionId" = r."Id")
              AND NOT EXISTS (SELECT 1 FROM rollouts o JOIN attempts t ON t."RolloutId" = o."Id" WHERE o."DesiredRevisionId" = r."Id")
            ORDER BY r."AcceptedAt", r."Id" LIMIT {3} FOR UPDATE OF r SKIP LOCKED)
        DELETE FROM desired_revisions d USING expired WHERE d."Id" = expired."Id"
        """;

    // One transaction under the publication lock, so a publication cannot refer to a Bundle or revision while it is deleted.
    private async Task<(int Assignments, int Revisions, int Bundles)> PruneHistory(Guid workspaceId, DateTimeOffset cutoff,
        int retainedRevisions, int batchSize, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, cancellationToken);
        await db.Database.ExecuteSqlRawAsync(PublicationLockSql, cancellationToken);
        var assignments = await db.Database.ExecuteSqlRawAsync(PruneAssignmentsSql,
            [workspaceId, cutoff, retainedRevisions, (int)ConvergenceState.Succeeded, batchSize], cancellationToken);
        var revisions = await db.Database.ExecuteSqlRawAsync(PruneRevisionsSql,
            [workspaceId, cutoff, retainedRevisions, batchSize], cancellationToken);
        // A Bundle no Assignment refers to can no longer be authorized for any Node; one first stored before the cutoff goes.
        // A later publication that needs it supplies it again.
        var bundles = await db.Database.ExecuteSqlInterpolatedAsync($$"""
            WITH expired AS (
                SELECT b."Digest" FROM bundles b
                WHERE b."CreatedAt" < {{cutoff}}
                  AND NOT EXISTS (SELECT 1 FROM assignment_skills s WHERE s."BundleDigest" = b."Digest")
                  AND NOT EXISTS (SELECT 1 FROM assignment_files f WHERE f."BundleDigest" = b."Digest")
                ORDER BY b."CreatedAt", b."Digest" LIMIT {{batchSize}} FOR UPDATE SKIP LOCKED)
            DELETE FROM bundles x USING expired WHERE x."Digest" = expired."Digest"
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (assignments, revisions, bundles);
    }

    private async Task<int> DeleteAuditEvents(Guid workspaceId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            WITH expired AS (SELECT "Id" FROM audit_events WHERE "WorkspaceId" = {{workspaceId}} AND "RecordedAt" < {{cutoff}} ORDER BY "RecordedAt" LIMIT {{batchSize}} FOR UPDATE SKIP LOCKED)
            DELETE FROM audit_events a USING expired WHERE a."Id" = expired."Id"
            """, cancellationToken);

    private async Task<int> DeleteSourceScans(Guid workspaceId, DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            WITH expired AS (SELECT "Id" FROM source_scans WHERE "WorkspaceId" = {{workspaceId}} AND "ObservedAt" < {{cutoff}} ORDER BY "ObservedAt" LIMIT {{batchSize}} FOR UPDATE SKIP LOCKED)
            DELETE FROM source_scans s USING expired WHERE s."Id" = expired."Id"
            """, cancellationToken);

    private async Task<int> DeleteCheckins(DateTimeOffset cutoff, int batchSize, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            WITH expired AS (SELECT "NodeId", "Hour" FROM node_checkins WHERE "Hour" < {{cutoff}} ORDER BY "Hour" LIMIT {{batchSize}} FOR UPDATE SKIP LOCKED)
            DELETE FROM node_checkins c USING expired WHERE c."NodeId" = expired."NodeId" AND c."Hour" = expired."Hour"
            """, cancellationToken);
}
