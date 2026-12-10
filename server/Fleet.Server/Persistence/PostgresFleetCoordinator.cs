using Fleet.Core.Coordination;
using Microsoft.Extensions.Logging;

namespace Fleet.Server.Persistence;

/// <summary>
/// Every coordinator role in one object, built from the role stores over one <see cref="CoordinationContext"/>. Server code asks for
/// the one role it uses; this is for callers that drive the whole protocol, such as the persistence tests. It only forwards.
/// </summary>
public sealed class PostgresFleetCoordinator : IFleetCoordinator
{
    /// <summary>The <c>RevokedBy</c> of a credential that a newer credential of the same Node replaced.</summary>
    public const string SupersededBy = AgentProtocolStore.SupersededBy;

    private readonly NodeCredentialLookup credentials;
    private readonly AgentProtocolStore agents;
    private readonly SourcePublicationStore publication;
    private readonly OperatorCommandStore commands;
    private readonly OperatorQueryStore queries;
    private readonly MaintenanceStore maintenance;

    public PostgresFleetCoordinator(FleetDbContext db, TimeProvider clock, FleetCoordinationOptions options,
        ILogger<PostgresFleetCoordinator>? logger = null) : this(new CoordinationContext(db, clock, options), logger)
    {
    }

    internal PostgresFleetCoordinator(CoordinationContext context, ILogger? logger = null)
    {
        credentials = new(context);
        agents = new(context, logger);
        publication = new(context);
        commands = new(context);
        queries = new(context);
        maintenance = new(context);
    }

    // INodeCredentialLookup
    public Task<NodeAuthentication?> FindActiveNodeByCertificateAsync(string certificateSha256, CancellationToken cancellationToken = default,
        bool allowExpired = false) => credentials.FindActiveNodeByCertificateAsync(certificateSha256, cancellationToken, allowExpired);

    // IAgentProtocol
    public Task CheckEnrollmentAsync(string token, string nodeName, string certificateRequestSha256, IReadOnlySet<string>? manifestAliases,
        CancellationToken cancellationToken = default) =>
        agents.CheckEnrollmentAsync(token, nodeName, certificateRequestSha256, manifestAliases, cancellationToken);
    public Task<EnrollmentResult> CompleteEnrollmentAsync(CompleteEnrollment command, CancellationToken cancellationToken = default) =>
        agents.CompleteEnrollmentAsync(command, cancellationToken);
    public Task RenewCredentialAsync(RenewNodeCredential command, CancellationToken cancellationToken = default) =>
        agents.RenewCredentialAsync(command, cancellationToken);
    public Task<NodeAliasResult> RenameNodeAliasAsync(RenameNodeAlias command, CancellationToken cancellationToken = default) =>
        agents.RenameNodeAliasAsync(command, cancellationToken);
    public Task<PollResult> PollAsync(NodeAuthentication authentication, DateTimeOffset contactedAt, CancellationToken cancellationToken = default) =>
        agents.PollAsync(authentication, contactedAt, cancellationToken);
    public Task<PollResult> PollAsync(NodeAuthentication authentication, DateTimeOffset contactedAt, AgentCapabilities capabilities,
        CancellationToken cancellationToken = default) => agents.PollAsync(authentication, contactedAt, capabilities, cancellationToken);
    public Task<PollResult> PollTargetAsync(NodeAuthentication authentication, string targetName, DateTimeOffset contactedAt,
        CancellationToken cancellationToken = default) => agents.PollTargetAsync(authentication, targetName, contactedAt, cancellationToken);
    public Task<BundleContent> GetBundleAsync(NodeAuthentication authentication, string digest, CancellationToken cancellationToken = default) =>
        agents.GetBundleAsync(authentication, digest, cancellationToken);
    public Task<string> AuthorizeCliProxyCredentialAsync(NodeAuthentication authentication, CancellationToken cancellationToken = default) =>
        agents.AuthorizeCliProxyCredentialAsync(authentication, cancellationToken);
    public Task<ReportResult> ReportAttemptAsync(NodeAuthentication authentication, AttemptReport report, CancellationToken cancellationToken = default) =>
        agents.ReportAttemptAsync(authentication, report, cancellationToken);
    public Task RecordAttemptDetailAsync(NodeAuthentication authentication, AttemptId attemptId, AttemptDetail detail,
        CancellationToken cancellationToken = default) => agents.RecordAttemptDetailAsync(authentication, attemptId, detail, cancellationToken);
    public Task RecordDiskUsageAsync(NodeAuthentication authentication, DiskUsageReport report, CancellationToken cancellationToken = default) =>
        agents.RecordDiskUsageAsync(authentication, report, cancellationToken);
    public Task<bool> RecordAgentUpdateReportAsync(NodeAuthentication authentication, AgentUpdateReport report,
        CancellationToken cancellationToken = default) => agents.RecordAgentUpdateReportAsync(authentication, report, cancellationToken);
    public Task RecordAgentTelemetryAsync(NodeAuthentication authentication, AgentTelemetryReport report,
        CancellationToken cancellationToken = default) => agents.RecordAgentTelemetryAsync(authentication, report, cancellationToken);
    public Task RecordDriftAsync(NodeAuthentication authentication, DriftReport report, CancellationToken cancellationToken = default) =>
        agents.RecordDriftAsync(authentication, report, cancellationToken);
    public Task RecordRepairFailuresAsync(NodeAuthentication authentication, RepairFailureReport report,
        CancellationToken cancellationToken = default) => agents.RecordRepairFailuresAsync(authentication, report, cancellationToken);

    // ISourcePublication
    public Task<PublicationResult> AcceptSourceSnapshotAsync(AcceptedSourceSnapshot snapshot, CancellationToken cancellationToken = default) =>
        publication.AcceptSourceSnapshotAsync(snapshot, cancellationToken);
    public Task RecordSourceScanAsync(RecordSourceScan scan, CancellationToken cancellationToken = default) =>
        publication.RecordSourceScanAsync(scan, cancellationToken);

    // IOperatorCommands
    public Task<EnrollmentAuthorization> CreateEnrollmentAuthorizationAsync(CreateEnrollmentAuthorization command,
        CancellationToken cancellationToken = default) => commands.CreateEnrollmentAuthorizationAsync(command, cancellationToken);
    public Task RevokeEnrollmentAuthorizationAsync(Guid id, string actor, CancellationToken cancellationToken = default) =>
        commands.RevokeEnrollmentAuthorizationAsync(id, actor, cancellationToken);
    public Task RevokeCredentialAsync(CredentialId credentialId, string revokedBy, CancellationToken cancellationToken = default) =>
        commands.RevokeCredentialAsync(credentialId, revokedBy, cancellationToken);
    public Task RevokeNodeAsync(NodeId nodeId, string revokedBy, CancellationToken cancellationToken = default) =>
        commands.RevokeNodeAsync(nodeId, revokedBy, cancellationToken);
    public Task RemoveNodeAsync(NodeId nodeId, string expectedAlias, string removedBy, CancellationToken cancellationToken = default) =>
        commands.RemoveNodeAsync(nodeId, expectedAlias, removedBy, cancellationToken);
    public Task<NodeAliasResult> RenameNodeAliasAsOperatorAsync(OperatorRenameNodeAlias command, CancellationToken cancellationToken = default) =>
        commands.RenameNodeAliasAsOperatorAsync(command, cancellationToken);
    public Task<DiskRefreshRequested> RequestDiskUsageRefreshAsync(NodeId nodeId, string requestedBy, CancellationToken cancellationToken = default) =>
        commands.RequestDiskUsageRefreshAsync(nodeId, requestedBy, cancellationToken);
    public Task<AgentUpdateStatus> RequestAgentUpdateAsync(NodeId nodeId, SemanticVersion targetVersion, string requestedBy,
        bool checkOnly = false, CancellationToken cancellationToken = default) =>
        commands.RequestAgentUpdateAsync(nodeId, targetVersion, requestedBy, checkOnly, cancellationToken);
    public Task<AgentUpdateStatus> CancelAgentUpdateAsync(NodeId nodeId, string cancelledBy, CancellationToken cancellationToken = default) =>
        commands.CancelAgentUpdateAsync(nodeId, cancelledBy, cancellationToken);
    public Task<IssueStateEntry?> ChangeIssueStateAsync(ChangeIssueState command, CancellationToken cancellationToken = default) =>
        commands.ChangeIssueStateAsync(command, cancellationToken);
    public Task<RetryResult> RetryAssignmentAsync(RetryAssignment command, CancellationToken cancellationToken = default) =>
        commands.RetryAssignmentAsync(command, cancellationToken);

    // IOperatorQueries
    public Task<SourceScanStatus?> GetLatestSourceScanAsync(CancellationToken cancellationToken = default) =>
        queries.GetLatestSourceScanAsync(cancellationToken);
    public Task<IReadOnlyList<NodeAliasResult>> GetOutdatedNodesAsync(SemanticVersion latest, CancellationToken cancellationToken = default) =>
        queries.GetOutdatedNodesAsync(latest, cancellationToken);
    public Task<Page<NodeStatus>> GetNodesAsync(PageRequest page, DateTimeOffset now, TimeSpan staleAfter, CancellationToken cancellationToken = default) =>
        queries.GetNodesAsync(page, now, staleAfter, cancellationToken);
    public Task<Page<AttemptStatus>> GetAttemptsAsync(RolloutId rolloutId, PageRequest page, CancellationToken cancellationToken = default) =>
        queries.GetAttemptsAsync(rolloutId, page, cancellationToken);
    public Task<Page<WarningStatus>> GetWarningsAsync(PageRequest page, DesiredRevisionId? revision = null, CancellationToken cancellationToken = default) =>
        queries.GetWarningsAsync(page, revision, cancellationToken);
    public Task<Page<DesiredRevisionSummary>> GetDesiredRevisionsAsync(PageRequest page, CancellationToken cancellationToken = default) =>
        queries.GetDesiredRevisionsAsync(page, cancellationToken);
    public Task<Page<RolloutStatus>> GetRolloutsAsync(PageRequest page, CancellationToken cancellationToken = default) =>
        queries.GetRolloutsAsync(page, cancellationToken);
    public Task<DesiredRevisionDetail> GetDesiredRevisionAsync(DesiredRevisionId id, CancellationToken cancellationToken = default) =>
        queries.GetDesiredRevisionAsync(id, cancellationToken);
    public Task<RolloutDetail> GetRolloutAsync(RolloutId id, CancellationToken cancellationToken = default) =>
        queries.GetRolloutAsync(id, cancellationToken);
    public Task<IReadOnlyDictionary<string, IssueStateEntry>> GetIssueStatesAsync(IReadOnlyCollection<string> issueIds,
        CancellationToken cancellationToken = default) => queries.GetIssueStatesAsync(issueIds, cancellationToken);
    public Task<Page<AuditEventStatus>> GetAuditEventsAsync(PageRequest page, NodeId? node = null, CancellationToken cancellationToken = default) =>
        queries.GetAuditEventsAsync(page, node, cancellationToken);
    public Task<NodeId> ResolveNodeAsync(string nodeOrAlias, bool allowRemovedId = false, CancellationToken cancellationToken = default) =>
        queries.ResolveNodeAsync(nodeOrAlias, allowRemovedId, cancellationToken);
    public Task<NodeDetail> GetNodeDetailAsync(NodeId nodeId, DateTimeOffset now, TimeSpan staleAfter, CancellationToken cancellationToken = default) =>
        queries.GetNodeDetailAsync(nodeId, now, staleAfter, cancellationToken);
    public Task<Page<NodeAttemptStatus>> GetNodeAttemptsAsync(NodeId nodeId, string? targetName, PageRequest page,
        CancellationToken cancellationToken = default) => queries.GetNodeAttemptsAsync(nodeId, targetName, page, cancellationToken);
    public Task<NodeCheckins> GetNodeCheckinsAsync(NodeId nodeId, int hours, CancellationToken cancellationToken = default) =>
        queries.GetNodeCheckinsAsync(nodeId, hours, cancellationToken);
    public Task<Page<SourceScanEntry>> GetSourceScansAsync(PageRequest page, CancellationToken cancellationToken = default) =>
        queries.GetSourceScansAsync(page, cancellationToken);
    public Task<Page<EnrollmentLinkStatus>> GetEnrollmentLinksAsync(PageRequest page, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        queries.GetEnrollmentLinksAsync(page, now, cancellationToken);
    public Task<EnrollmentLinkStatus> GetEnrollmentLinkAsync(Guid id, DateTimeOffset now, CancellationToken cancellationToken = default) =>
        queries.GetEnrollmentLinkAsync(id, now, cancellationToken);

    // IPersistenceMaintenance
    public Task<PersistenceMaintenanceResult> MaintainPersistenceAsync(PersistenceMaintenancePolicy policy, CancellationToken cancellationToken = default) =>
        maintenance.MaintainPersistenceAsync(policy, cancellationToken);
}
