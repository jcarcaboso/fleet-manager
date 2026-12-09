using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Fleet.Core.Coordination;
using Fleet.Server.AgentReleases;
using Fleet.Server.CliProxy;
using Fleet.Server.Http;
using Fleet.Server.Metrics;
using Fleet.Server.Security;
using Fleet.Server.Source;
using Microsoft.Extensions.Options;

namespace Fleet.Server.Transport;

public static class FleetEndpoints
{
    public static void MapFleetEndpoints(this WebApplication app)
    {
        var operators = app.MapGroup("/operator/v1").RequireAuthorization(FleetAuthenticationHandler.OperatorPolicy).WithGroupName("operator");
        var operatorApi = OperatorApi.Map(operators, new SourceSettings(app.Configuration).RescanRequestTimeout);
        operatorApi.MapGet("/metrics", (FleetMetrics metrics) => Results.Ok(metrics.Snapshot()))
            .WithMetadata(new RequiredScope(OperatorScope.Read));

        app.MapPost("/agent/v1/enroll", async (EnrollmentRequest request, HttpContext context, NodeCertificateIssuer issuer,
            IAgentProtocol coordinator, SourcePollingService source, IOptions<FleetOptions> options, TimeProvider time, CancellationToken ct) =>
        {
            var verified = NodeCertificateIssuer.ValidateRequest(request.CertificateRequestPem);
            var requestSha256 = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(request.CertificateRequestPem)));
            // Nothing is signed for a request whose token could not enroll it.
            var manifestAliases = source.ManifestAliases;
            await coordinator.CheckEnrollmentAsync(request.Token, request.NodeName, requestSha256, manifestAliases, ct);
            var nodeId = Guid.NewGuid();
            var credentialId = Guid.NewGuid();
            var issued = issuer.Issue(verified, nodeId);
            var response = new EnrollmentResponse(options.Value.WorkspaceId, nodeId, credentialId, issued.CertificatePem,
                issued.ExpiresAt, options.Value.PollIntervalSeconds);
            var result = await coordinator.CompleteEnrollmentAsync(new(request.Token, requestSha256,
                request.NodeName, request.Platform,
                new(new(nodeId), new(credentialId), issued.Sha256, time.GetUtcNow().AddMinutes(-1), issued.ExpiresAt,
                    JsonSerializer.SerializeToUtf8Bytes(response, JsonSerializerOptions.Web)), manifestAliases), ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Bytes(result.DeliveryPayload, "application/json");
        }).RequireRateLimiting(RateLimitPolicies.Enrollment).WithGroupName("agent");

        var agents = app.MapGroup("/agent/v1").RequireAuthorization(FleetAuthenticationHandler.NodePolicy).WithGroupName("agent");
        agents.MapPost("/poll", async (HttpContext context, IAgentProtocol coordinator, IOptions<FleetOptions> options,
            TimeProvider time, CancellationToken ct) =>
        {
            var capabilities = Capabilities(context);
            var result = await coordinator.PollAsync(Node(context), time.GetUtcNow(), capabilities, ct);
            return Results.Ok(PollResponse(options.Value.WorkspaceId, Node(context).NodeId, result, capabilities,
                options.Value.PollIntervalSeconds));
        });
        // The content streams from PostgreSQL in bounded chunks. The ETag is the content digest, so an authorized If-None-Match
        // with it gets 304 without reading the content.
        agents.MapGet("/bundles/{digest}", async (string digest, HttpContext context, IAgentProtocol coordinator, CancellationToken ct) =>
        {
            var bundle = await coordinator.GetBundleAsync(Node(context), digest, ct);
            context.Response.Headers["X-Fleet-Bundle-Schema"] = bundle.Schema;
            context.Response.Headers.CacheControl = "private, no-store";
            return Results.Stream(bundle.Content, "application/octet-stream", entityTag: new($"\"{bundle.Digest}\""));
        }).LimitPerNode(services => services.GetRequiredService<BundleRequestRateLimit>().Limiter);
        agents.MapGet("/cliproxy/credential", async (HttpContext context, IAgentProtocol coordinator,
            IOptions<FleetOptions> options, CancellationToken ct) =>
        {
            var baseUrl = await coordinator.AuthorizeCliProxyCredentialAsync(Node(context), ct);
            var credential = options.Value.CliProxyApiKey;
            context.Response.Headers.CacheControl = "no-store";
            // The Agent sends the key to its assigned proxy, which may predate Fleet:CliProxyAllowedBaseUrls.
            if (!CliProxyRules.IsAllowed(options.Value.CliProxyAllowlist(), baseUrl))
                return Results.Json(new { code = "cliproxy_base_url_not_allowed" }, statusCode: StatusCodes.Status403Forbidden);
            return credential.Length == 0
                ? Results.Json(new { code = "cliproxy_credential_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Bytes(Encoding.UTF8.GetBytes(credential), "application/octet-stream");
        });
        agents.MapGet("/cliproxy/models", async (HttpContext context, bool? clientRouting, IAgentProtocol coordinator,
            CliProxySelectionStore selection, CancellationToken ct) =>
        {
            var baseUrl = await coordinator.AuthorizeCliProxyCredentialAsync(Node(context), ct);
            context.Response.Headers.CacheControl = "no-store";
            var catalog = await selection.GetSelectedCatalogAsync(baseUrl, ct, includeRouting: clientRouting == true,
                antigravity: HasCapability(context, AntigravityCapability));
            return catalog is null
                ? Results.Json(new { code = "cliproxy_models_unavailable" }, statusCode: StatusCodes.Status503ServiceUnavailable)
                : Results.Ok(catalog);
        });
        agents.MapPost("/reports", async (ReportRequest request, HttpContext context, IAgentProtocol coordinator,
            TimeProvider time, CancellationToken ct) =>
            await coordinator.ReportAttemptAsync(Node(context), new(new(request.AttemptId), request.State,
                request.ErrorCode, null, time.GetUtcNow()), ct));
        // The Agent sends why a failed Attempt failed after its report is accepted. One conditional UPDATE that skips unchanged values.
        agents.MapPost("/attempts/{attemptId:guid}/detail", async (Guid attemptId, AttemptDetailRequest request, HttpContext context,
            IAgentProtocol coordinator, CancellationToken ct) =>
        {
            await coordinator.RecordAttemptDetailAsync(Node(context), new(attemptId),
                new(request.Diagnostic, request.Path, request.Step), ct);
            return Results.NoContent();
        }).LimitPerNode();
        // The Agent reports the latest disk usage of its volumes. A report replaces the stored volumes and clears a refresh request.
        agents.MapPut("/disk-usage", async (DiskUsageRequest request, HttpContext context, IAgentProtocol coordinator,
            CancellationToken ct) =>
        {
            if (request.Volumes is null) throw new CoordinationException("invalid_request", "volumes is required.");
            var volumes = request.Volumes.Select(x => x is { Label: not null, TotalBytes: { } total, UsedBytes: { } used, AvailableBytes: { } available }
                ? new DiskVolume(x.Label, total, used, available)
                : throw new CoordinationException("invalid_request", "label, totalBytes, usedBytes and availableBytes are required.")).ToList();
            await coordinator.RecordDiskUsageAsync(Node(context), new(volumes), ct);
            return Results.NoContent();
        }).LimitPerNode();
        // The Agent reports its version and machine information. The latest report replaces the stored one.
        agents.MapPut("/telemetry", async (TelemetryRequest request, HttpContext context, IAgentProtocol coordinator,
            CancellationToken ct) =>
        {
            if (request.Os is null) throw new CoordinationException("invalid_request", "os is required.");
            if (request.AgentVersion is null) throw new CoordinationException("invalid_request", "agentVersion is required.");
            await coordinator.RecordAgentTelemetryAsync(Node(context), new(request.AgentVersion, request.Os.Name, request.Os.Version,
                request.Os.Kernel, request.Arch, request.Hostname, request.User, request.InstallMethod, request.ServiceManager,
                request.StateDirectory), ct);
            return Results.NoContent();
        }).LimitPerNode();
        // The Agent reports the files it repaired in an assigned Target. The Server keeps the newest events of the Node.
        agents.MapPost("/drift", async (DriftRequest request, HttpContext context, IAgentProtocol coordinator, CancellationToken ct) =>
        {
            if (request.Target is null) throw new CoordinationException("invalid_request", "target is required.");
            if (request.Files is null || request.Files.Any(x => x is null))
                throw new CoordinationException("invalid_request", "files is required and holds paths.");
            await coordinator.RecordDriftAsync(Node(context), new(request.Target, request.Files!.Select(x => x!).ToList()), ct);
            return Results.NoContent();
        }).LimitPerNode();
        // The Agent reports every idle repair that currently fails, after the Assignment's Attempt succeeded. The list replaces the
        // stored one, so an empty list clears it; failures of an Assignment that is no longer current are skipped.
        agents.MapPut("/repair-failures", async (RepairFailuresRequest request, HttpContext context, IAgentProtocol coordinator,
            CancellationToken ct) =>
        {
            if (request.Failures is null) throw new CoordinationException("invalid_request", "failures is required.");
            var failures = request.Failures.Select(x => x is { Target: not null, AssignmentId: { } assignmentId, ErrorCode: not null, Diagnostic: not null }
                ? new RepairFailure(x.Target, new(assignmentId), x.ErrorCode, x.Diagnostic, x.Path, x.Step)
                : throw new CoordinationException("invalid_request", "target, assignmentId, errorCode and diagnostic are required.")).ToList();
            await coordinator.RecordRepairFailuresAsync(Node(context), new(failures), ct);
            return Results.NoContent();
        }).LimitPerNode();
        // The signed release of the Server's own version, mirrored by the Server. The Agent verifies the signature and every digest itself.
        agents.MapGet("/agent-releases/{version}/manifest", async (string version, AgentReleaseMirror mirror, LatestAgentVersion latest,
            CancellationToken ct) => Results.Bytes((await ReleaseAsync(version, mirror, latest, ct)).Manifest, "application/json"));
        agents.MapGet("/agent-releases/{version}/signature", async (string version, AgentReleaseMirror mirror, LatestAgentVersion latest,
            CancellationToken ct) => Results.Bytes((await ReleaseAsync(version, mirror, latest, ct)).Signature, "application/octet-stream"));
        agents.MapGet("/agent-releases/{version}/binaries/{platform}", async (string version, string platform, AgentReleaseMirror mirror,
            LatestAgentVersion latest, CancellationToken ct) =>
        {
            var release = await ReleaseAsync(version, mirror, latest, ct);
            return release.Binaries.TryGetValue(platform, out var binary)
                ? Results.File(binary.Path, "application/octet-stream")
                : Results.Json(new { code = "agent_release_not_found" }, statusCode: StatusCodes.Status404NotFound);
        }).WithRequestTimeout(TimeSpan.FromMinutes(10));
        // The Agent reports the progress of a requested update. A report without a matching update changes nothing and gets a 409.
        agents.MapPost("/agent-update/report", async (AgentUpdateReportRequest request, HttpContext context, IAgentProtocol coordinator,
            CancellationToken ct) =>
            await coordinator.RecordAgentUpdateReportAsync(Node(context),
                new(request.UpdateId ?? Guid.Empty, request.Version!, request.State!, request.ErrorCode), ct)
                ? Results.NoContent()
                : Results.Json(new { code = "agent_update_not_requested" }, statusCode: StatusCodes.Status409Conflict)).LimitPerNode();
        agents.MapPost("/credentials/renew", async (RenewalRequest request, HttpContext context, IAgentProtocol coordinator,
            NodeCertificateIssuer issuer, TimeProvider time, CancellationToken ct) =>
        {
            var verified = NodeCertificateIssuer.ValidateRequest(request.CertificateRequestPem);
            var identity = Node(context);
            var issued = issuer.Issue(verified, identity.NodeId.Value);
            var credentialId = Guid.NewGuid();
            var response = new RenewalResponse(credentialId, issued.CertificatePem, issued.ExpiresAt);
            await coordinator.RenewCredentialAsync(new(identity, new(identity.NodeId, new(credentialId), issued.Sha256,
                time.GetUtcNow().AddMinutes(-1), issued.ExpiresAt, JsonSerializer.SerializeToUtf8Bytes(response, JsonSerializerOptions.Web))), ct);
            context.Response.Headers.CacheControl = "no-store";
            return Results.Ok(response);
        }).RequireRateLimiting(RateLimitPolicies.Enrollment).WithMetadata(new AllowExpiredNodeCertificate());
        agents.MapPut("/alias", async (AliasRequest request, HttpContext context, IAgentProtocol coordinator, SourcePollingService source,
            CancellationToken ct) => Results.Ok(await coordinator.RenameNodeAliasAsync(new(Node(context), request.Alias, source.ManifestAliases), ct)));
    }

    /// <summary>
    /// The body of <c>POST /agent/v1/poll</c>. Agents reject unknown fields, so each optional field exists only for Agents that
    /// announce its capability. contracts/agent/poll-response-*.json pin the shapes.
    /// </summary>
    public static Dictionary<string, object?> PollResponse(Guid workspaceId, NodeId nodeId, PollResult result,
        AgentCapabilities capabilities, int nextPollSeconds)
    {
        var response = new Dictionary<string, object?>
        {
            ["workspaceId"] = workspaceId,
            ["nodeId"] = nodeId.Value,
            ["assignment"] = result.Assignment,
            ["nextPollSeconds"] = nextPollSeconds
        };
        if (result.DiskUsageRequested && capabilities.HasFlag(AgentCapabilities.DiskUsage)) response["diskUsageRequested"] = true;
        if (result.AgentUpdate is { } update && capabilities.HasFlag(AgentCapabilities.AgentUpdate)) response["agentUpdate"] = update;
        return response;
    }

    public const string DiskUsageCapability = "disk-usage";
    public const string AgentUpdateCapability = "agent-update";
    public const string ClaudeSkillsCapability = "claude-skills";
    public const string AntigravityCapability = "antigravity";

    private static AgentCapabilities Capabilities(HttpContext context) =>
        (HasCapability(context, DiskUsageCapability) ? AgentCapabilities.DiskUsage : AgentCapabilities.None) |
        (HasCapability(context, AgentUpdateCapability) ? AgentCapabilities.AgentUpdate : AgentCapabilities.None) |
        (HasCapability(context, ClaudeSkillsCapability) ? AgentCapabilities.ClaudeSkills : AgentCapabilities.None) |
        (HasCapability(context, AntigravityCapability) ? AgentCapabilities.Antigravity : AgentCapabilities.None);

    // Only the Server's own version is served: it is the only release an update request can name.
    private static async Task<AgentRelease> ReleaseAsync(string version, AgentReleaseMirror mirror, LatestAgentVersion latest, CancellationToken ct) =>
        version == latest.Value.Text
            ? await mirror.EnsureAsync(latest.Value, ct)
            : throw new OperatorApiException(StatusCodes.Status404NotFound, "agent_release_not_found", "Only the Server's own Agent version is served.");

    /// <summary>True when <c>X-Fleet-Agent-Capabilities</c> lists the token: comma-separated, trimmed, case-insensitive.</summary>
    public static bool HasCapability(HttpContext context, string capability) =>
        context.Request.Headers.TryGetValue("X-Fleet-Agent-Capabilities", out var values) &&
        values.Any(value => value is not null && value.Split(',').Any(token => token.Trim().Equals(capability, StringComparison.OrdinalIgnoreCase)));

    // Limits the route per authenticated Node, sharing one bucket with the other limited routes. The limiter runs as an endpoint
    // filter because the global rate limiter runs before authentication. Errors carry { code, message }.
    private static RouteHandlerBuilder LimitPerNode(this RouteHandlerBuilder builder) =>
        builder.LimitPerNode(services => services.GetRequiredService<NodeRequestRateLimit>().Limiter);

    private static RouteHandlerBuilder LimitPerNode(this RouteHandlerBuilder builder, Func<IServiceProvider, PartitionedRateLimiter<Guid>> limiter) =>
        builder.AddEndpointFilter(async (invocation, next) =>
    {
        var context = invocation.HttpContext;
        using var lease = await limiter(context.RequestServices).AcquireAsync(Node(context).NodeId.Value, 1, context.RequestAborted);
        if (lease.IsAcquired) return await next(invocation);
        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            context.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Json(new { code = "rate_limited", message = "Too many requests from this Node. Retry later." },
            statusCode: StatusCodes.Status429TooManyRequests);
    }).WithMetadata(ErrorMessages.Instance);

    private static NodeAuthentication Node(HttpContext context) =>
        (NodeAuthentication)context.Items[FleetAuthenticationHandler.NodeIdentityKey]!;
}

/// <summary>
/// Per-Node limit shared by <c>POST /agent/v1/attempts/{attemptId}/detail</c>, <c>PUT /agent/v1/disk-usage</c>,
/// <c>PUT /agent/v1/telemetry</c>, <c>POST /agent/v1/drift</c>, <c>PUT /agent/v1/repair-failures</c> and
/// <c>POST /agent/v1/agent-update/report</c>: a bucket of 30
/// that refills one request every 2 seconds (30 a minute sustained), with no queue. A healthy Agent sends one detail per failed
/// Attempt plus retries, and one disk report every few hours, far below this. Partitions exist only for authenticated Nodes
/// and the framework removes idle ones.
/// </summary>
public sealed class NodeRequestRateLimit(PartitionedRateLimiter<Guid> limiter)
{
    public const int Burst = 30;
    public static readonly TimeSpan RefillEvery = TimeSpan.FromSeconds(2);

    public PartitionedRateLimiter<Guid> Limiter { get; } = limiter;

    public static NodeRequestRateLimit Create() => new(PartitionedRateLimiter.Create<Guid, Guid>(nodeId =>
        RateLimitPartition.GetTokenBucketLimiter(nodeId, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = Burst,
            TokensPerPeriod = 1,
            ReplenishmentPeriod = RefillEvery,
            AutoReplenishment = true,
            QueueLimit = 0
        })));
}

/// <summary>
/// Per-Node limit of <c>GET /agent/v1/bundles/{digest}</c>, separate from <see cref="NodeRequestRateLimit"/>: a bucket of 100 that
/// refills one request every 500 ms (120 a minute sustained), with no queue. The Agent downloads only the Bundles missing from its
/// cache, one at a time, and treats a 429 as a transient failure that keeps what it already downloaded, so a first install of
/// many Skills continues on later polls. The bucket stops one looping Agent from monopolizing the Server's request slots.
/// </summary>
public sealed class BundleRequestRateLimit(PartitionedRateLimiter<Guid> limiter)
{
    public const int Burst = 100;
    public static readonly TimeSpan RefillEvery = TimeSpan.FromMilliseconds(500);

    public PartitionedRateLimiter<Guid> Limiter { get; } = limiter;

    public static BundleRequestRateLimit Create() => new(PartitionedRateLimiter.Create<Guid, Guid>(nodeId =>
        RateLimitPartition.GetTokenBucketLimiter(nodeId, _ => new TokenBucketRateLimiterOptions
        {
            TokenLimit = Burst,
            TokensPerPeriod = 1,
            ReplenishmentPeriod = RefillEvery,
            AutoReplenishment = true,
            QueueLimit = 0
        })));
}
