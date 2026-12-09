namespace Fleet.Core.Coordination;

/// <summary>
/// Which failed Assignments the Server re-queues on its own, and when. A current Assignment whose latest Attempt failed with one
/// of <see cref="ErrorCodes"/> gets a new pending Attempt on a later poll of its Node, after <see cref="Delay"/>. Other failures
/// stay failed until an Operator retry or a new publication.
/// </summary>
public static class AutomaticRetryRules
{
    /// <summary>
    /// Failures that can clear without a change to the source or the Node: AI client setup, and a Bundle the Agent could not
    /// download, for example while the Server or its disk was briefly unavailable.
    /// </summary>
    public static IReadOnlyList<string> ErrorCodes { get; } = ["ai_client_reconcile_failed", "bundle_download_failed"];

    public static bool IsRetried(string? errorCode) => errorCode is not null && ErrorCodes.Contains(errorCode);

    /// <summary>
    /// The wait after the latest failed Attempt: one minute after the first failure, doubling with each further failed Attempt up
    /// to one hour, so a Target that keeps failing adds at most about 24 Attempts a day. <paramref name="failedAttempts"/> counts
    /// only the failures since the last Operator retry, so that retry starts the backoff again.
    /// </summary>
    public static TimeSpan Delay(int failedAttempts) =>
        TimeSpan.FromMinutes(Math.Min(60, 1 << Math.Clamp(failedAttempts - 1, 0, 6)));
}
