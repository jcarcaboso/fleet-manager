using Fleet.Core.Coordination;
using Fleet.Server.Persistence;
using Fleet.Server.Security;
using Fleet.Server.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Fleet.Server.Source;

public sealed class RegisteredNodeSource(IServiceScopeFactory scopes) : IEnrolledNodeSource
{
    public async Task<IReadOnlyDictionary<string, NodeId>> GetNodeAliasesAsync(CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var database = scope.ServiceProvider.GetRequiredService<FleetDbContext>();
        var workspaceId = scope.ServiceProvider.GetRequiredService<IOptions<FleetOptions>>().Value.WorkspaceId;
        var aliases = await database.Nodes.AsNoTracking()
            .Where(node => node.WorkspaceId == workspaceId)
            .Select(node => new { node.Name, node.Id })
            .ToListAsync(cancellationToken);
        return aliases.ToDictionary(node => node.Name, node => new NodeId(node.Id), StringComparer.Ordinal);
    }
}

/// <summary>
/// Documents <c>POST source/rescan</c> only; the Server answers with one of several shapes that share <c>outcome</c>:
/// <c>disabled</c>, <c>already_running</c> and <c>failed</c> alone; <c>unchanged</c> with <c>sourceRevision</c>; <c>invalid</c> with
/// <c>sourceRevision</c> and <c>diagnostics</c>; <c>accepted</c> or <c>unchanged</c> with the publication's fields.
/// </summary>
public sealed record SourceRescanResponse(string Outcome, string? SourceRevision = null, IReadOnlyList<SourceDiagnostic>? Diagnostics = null,
    DesiredRevisionId? DesiredRevisionId = null, RolloutId? RolloutId = null, int? ChangedAssignmentCount = null);

/// <summary>
/// What <see cref="SourcePollingService.ScanNowAsync"/> answers. <c>POST source/rescan</c> serializes the runtime type, so each case
/// writes only its own fields, in the shapes <see cref="SourceRescanResponse"/> documents.
/// </summary>
public abstract record SourceRescanResult
{
    private SourceRescanResult() { }

    /// <summary><c>disabled</c>, <c>already_running</c> or <c>failed</c>.</summary>
    public sealed record Status(string Outcome) : SourceRescanResult;

    public sealed record Unchanged(string Outcome, string SourceRevision) : SourceRescanResult;

    public sealed record Invalid(string Outcome, string? SourceRevision, IReadOnlyList<SourceDiagnostic> Diagnostics) : SourceRescanResult;

    /// <summary>The fields of the <see cref="PublicationResult"/>, which the endpoint returned before this type existed.</summary>
    public sealed record Published(PublicationOutcome Outcome, string SourceRevision, DesiredRevisionId? DesiredRevisionId, RolloutId? RolloutId,
        int ChangedAssignmentCount) : SourceRescanResult
    {
        public Published(PublicationResult publication)
            : this(publication.Outcome, publication.SourceRevision, publication.DesiredRevisionId, publication.RolloutId,
                publication.ChangedAssignmentCount)
        { }
    }
}

public sealed class SourcePollingService(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    IEnrolledNodeSource nodes,
    FleetMetrics metrics,
    ILogger<SourcePollingService> logger,
    TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly SourceSettings _settings = new(configuration);
    private readonly SemaphoreSlim _scan = new(1, 1);
    private string? _lastObserved;
    private volatile string? _cliProxyBaseUrl;

    /// <summary>The normalized <c>cliproxy.base-url</c> of the last accepted source snapshot since the Server started.</summary>
    public string? CliProxyBaseUrl => _cliProxyBaseUrl;

    private volatile IReadOnlySet<string>? _manifestAliases;

    /// <summary>
    /// The Node aliases of the last fleet.yml the Server parsed since it started, accepted or not. Empty without a source; null while a
    /// configured source has not been read yet.
    /// </summary>
    public IReadOnlySet<string>? ManifestAliases => string.IsNullOrWhiteSpace(_settings.Remote) ? new HashSet<string>() : _manifestAliases;

    public async Task<SourceRescanResult> ScanNowAsync(string? requestedBy = null, CancellationToken cancellationToken = default)
    {
        var remote = _settings.Remote;
        if (string.IsNullOrWhiteSpace(remote))
        {
            metrics.RecordSourceScan("disabled");
            return new SourceRescanResult.Status("disabled");
        }
        if (!await _scan.WaitAsync(0, cancellationToken))
        {
            metrics.RecordSourceScan("busy");
            return new SourceRescanResult.Status("already_running");
        }
        try
        {
            var limits = _settings.Limits();
            var scanner = new GitSourceScanner(remote, _settings.MirrorPath, nodes, limits, logger, _clock);
            // Operator scans re-read the same commit because registry changes can make a
            // previously invalid Node alias valid without a new Git commit.
            var result = await scanner.ScanAsync(requestedBy is null ? _lastObserved : null, cancellationToken);
            using var scope = scopes.CreateScope();
            var coordinator = scope.ServiceProvider.GetRequiredService<ISourcePublication>();
            switch (result)
            {
                case SourceScanResult.Unchanged unchanged:
                    _lastObserved = unchanged.SourceRevision;
                    await coordinator.RecordSourceScanAsync(new RecordSourceScan(unchanged.SourceRevision,
                        SourceScanOutcome.Unchanged, null, null, _clock.GetUtcNow(), requestedBy), cancellationToken);
                    metrics.RecordSourceScan("unchanged");
                    return new SourceRescanResult.Unchanged("unchanged", unchanged.SourceRevision);
                case SourceScanResult.Invalid invalid:
                    if (invalid.ManifestAliases is not null) _manifestAliases = invalid.ManifestAliases;
                    logger.LogWarning("Source scan rejected with {Count} diagnostics", invalid.Diagnostics.Count);
                    foreach (var diagnostic in invalid.Diagnostics)
                    {
                        // Validator diagnostics are bounded and contain no file bytes. Git failures may contain
                        // remote stderr, so log their code without their message.
                        if (diagnostic.Code == "git_source_failure")
                            logger.LogWarning("Source scan diagnostic {Code}", diagnostic.Code);
                        else
                            logger.LogWarning("Source scan diagnostic {Code} at {Path}: {Message}",
                                diagnostic.Code, diagnostic.Path ?? "repository", diagnostic.Message);
                    }
                    var first = invalid.Diagnostics.FirstOrDefault();
                    await coordinator.RecordSourceScanAsync(new RecordSourceScan(invalid.SourceRevision,
                        first?.Code == "git_source_failure" ? SourceScanOutcome.Failed : SourceScanOutcome.Invalid,
                        first?.Code, first?.Message, _clock.GetUtcNow(), requestedBy), cancellationToken);
                    metrics.RecordSourceScan(first?.Code == "git_source_failure" ? "failed" : "invalid");
                    return new SourceRescanResult.Invalid("invalid", invalid.SourceRevision, invalid.Diagnostics);
                case SourceScanResult.Snapshot snapshot:
                    PublicationResult publication;
                    try
                    {
                        publication = await coordinator.AcceptSourceSnapshotAsync(snapshot.Value, cancellationToken);
                    }
                    catch (CoordinationException rejected)
                    {
                        return await RecordRejectedSnapshotAsync(snapshot.Value.SourceRevision, rejected, requestedBy, cancellationToken);
                    }
                    _lastObserved = snapshot.Value.SourceRevision;
                    _cliProxyBaseUrl = snapshot.CliProxyBaseUrl;
                    _manifestAliases = snapshot.ManifestAliases;
                    if (requestedBy is not null)
                    {
                        try
                        {
                            await coordinator.RecordSourceScanAsync(new RecordSourceScan(snapshot.Value.SourceRevision,
                                publication.Outcome == PublicationOutcome.Accepted ? SourceScanOutcome.Accepted : SourceScanOutcome.Unchanged,
                                null, null, _clock.GetUtcNow(), requestedBy), cancellationToken);
                        }
                        catch (Exception) when (!cancellationToken.IsCancellationRequested)
                        {
                            logger.LogWarning("Accepted source scan actor could not be recorded");
                        }
                    }
                    logger.LogInformation("Source accepted with {Count} changed assignments", publication.ChangedAssignmentCount);
                    metrics.RecordSourceScan(publication.Outcome == PublicationOutcome.Accepted ? "accepted" : "unchanged");
                    return new SourceRescanResult.Published(publication);
                default:
                    throw new InvalidOperationException("Unknown source scan result.");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return await RecordFailureAsync(exception, requestedBy, cancellationToken);
        }
        finally { _scan.Release(); }
    }

    // A scan that threw before it produced a result. The exception's message may contain remote stderr, so only its type is logged.
    private async Task<SourceRescanResult> RecordFailureAsync(Exception exception, string? requestedBy, CancellationToken cancellationToken)
    {
        metrics.RecordSourceScan("failed");
        logger.LogWarning("Source scan failed with {ErrorType}; current desired state is unchanged", exception.GetType().FullName);
        try
        {
            using var scope = scopes.CreateScope();
            var coordinator = scope.ServiceProvider.GetRequiredService<ISourcePublication>();
            await coordinator.RecordSourceScanAsync(new RecordSourceScan(null, SourceScanOutcome.Failed,
                "source_scan_failed", "Source scanning failed before validation completed.", _clock.GetUtcNow(), requestedBy), cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Source scan failure could not be recorded");
        }
        return new SourceRescanResult.Status("failed");
    }

    // The snapshot passed source validation, but the coordinator refused it: for example a Target whose path changed
    // (target_relocation_not_supported) or a Node removed during the scan (unknown_node). The code and message are fixed Server
    // text, so they are stored and logged like a validator diagnostic. A new scope records it: the refused publication's
    // context still tracks rows that its rolled-back transaction did not write.
    private async Task<SourceRescanResult> RecordRejectedSnapshotAsync(string sourceRevision, CoordinationException rejected, string? requestedBy,
        CancellationToken cancellationToken)
    {
        metrics.RecordSourceScan("invalid");
        logger.LogWarning("Source snapshot rejected: {Code}: {Message}", rejected.Code, rejected.Message);
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISourcePublication>().RecordSourceScanAsync(new RecordSourceScan(sourceRevision,
            SourceScanOutcome.Invalid, rejected.Code, rejected.Message, _clock.GetUtcNow(), requestedBy), cancellationToken);
        return new SourceRescanResult.Invalid("invalid", sourceRevision, [new SourceDiagnostic(rejected.Code, rejected.Message)]);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = _settings.PollIntervalSeconds;
        if (seconds is < 10 or > 86400) throw new InvalidOperationException("Source polling interval must be between 10 and 86400 seconds.");
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        do
        {
            try { await ScanNowAsync(null, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            // ScanNowAsync records its own failures; this catches only what it throws before its scan starts.
            catch (Exception exception) { await RecordFailureAsync(exception, null, stoppingToken); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
