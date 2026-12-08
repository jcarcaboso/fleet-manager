using Fleet.Core.Coordination;

namespace Fleet.Server.Source;

public abstract record SourceScanResult
{
    private SourceScanResult() { }

    public sealed record Unchanged(string SourceRevision) : SourceScanResult;
    /// <summary><c>ManifestAliases</c> are the Node aliases of fleet.yml when it could be parsed, otherwise null.</summary>
    public sealed record Invalid(string? SourceRevision, IReadOnlyList<SourceDiagnostic> Diagnostics,
        IReadOnlySet<string>? ManifestAliases = null) : SourceScanResult;
    /// <summary><c>CliProxyBaseUrl</c> is the manifest's normalized <c>cliproxy.base-url</c>, also when no Node uses it yet.</summary>
    public sealed record Snapshot(AcceptedSourceSnapshot Value, string? CliProxyBaseUrl = null,
        IReadOnlySet<string>? ManifestAliases = null) : SourceScanResult;
}

public sealed record SourceDiagnostic(string Code, string Message, string? Path = null);

public interface IEnrolledNodeSource
{
    Task<IReadOnlyDictionary<string, NodeId>> GetNodeAliasesAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Scanner limits. <c>AllowedCliProxyBaseUrls</c> is the normalized <c>Fleet:CliProxyAllowedBaseUrls</c>: when set, a manifest whose
/// <c>cliproxy.base-url</c> is not in it is invalid.
/// </summary>
public sealed record SourceLimits(
    int MaxEntries = 10_000,
    int MaxTreeDepth = 16,
    int MaxPathBytes = 1024,
    long MaxFileBytes = 16 * 1024 * 1024,
    long MaxTotalBytes = 256 * 1024 * 1024,
    long MaxBundleBytes = 16 * 1024 * 1024,
    long MaxMirrorBytes = 512L * 1024 * 1024,
    int MaxMirrorEntries = 100_000,
    int MaxManifestBytes = 1024 * 1024,
    int MaxDiagnostics = 100,
    int MaxWarnings = 1_000,
    int MaxWarningWinners = 1_000,
    int MaxWarningLocations = 100,
    int MaxWarningBytes = 256 * 1024,
    int MaxWarningMessageChars = 2_048,
    int MaxAgentInstructionsBytes = 1024 * 1024,
    int ScanTimeoutSeconds = 180,
    int GitCommandTimeoutSeconds = 120,
    IReadOnlySet<string>? AllowedCliProxyBaseUrls = null);
