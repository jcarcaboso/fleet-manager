namespace Fleet.Core.Coordination;

// Persistence maintenance.

/// <param name="HistoryRetention">
/// Rollout history older than this, and outside the newest <paramref name="RetainedRevisions"/> desired revisions, may be pruned:
/// superseded Assignments with their Attempts, desired revisions nothing refers to any more, and Bundles no Assignment refers to.
/// Current state and what the retained revisions need to render are always kept. Null keeps all history.
/// </param>
public sealed record PersistenceMaintenancePolicy(
    TimeSpan? AuditEventRetention,
    TimeSpan? SourceScanRetention,
    int BatchSize = 500,
    TimeSpan? HistoryRetention = null,
    int RetainedRevisions = 100);

public sealed record PersistenceMaintenanceResult(
    int EnrollmentPayloadsScrubbed,
    int AuditEventsDeleted,
    int SourceScansDeleted,
    int CheckinsDeleted = 0,
    int AssignmentsDeleted = 0,
    int DesiredRevisionsDeleted = 0,
    int BundlesDeleted = 0);
