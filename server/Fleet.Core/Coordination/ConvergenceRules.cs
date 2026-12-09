namespace Fleet.Core.Coordination;

/// <summary>
/// The convergence state machine. An Assignment starts pending with a pending Attempt; the Agent reports the Attempt applying and
/// then succeeded or failed; a publication that replaces the Assignment supersedes it and its open Attempts. These rules decide what
/// a report does, which Assignments an Agent is served and which may be retried. The coordinator applies them under its row locks;
/// queries that must run in PostgreSQL keep their own SQL form of a rule, named next to it.
/// </summary>
public static class ConvergenceRules
{
    public const int MaximumErrorCodeLength = 100;

    /// <summary>How far ahead of the Server's clock an Agent's report time may be.</summary>
    public static readonly TimeSpan MaximumClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Throws <c>report_too_large</c> for text over its limit, <c>invalid_transition</c> unless the report is applying, succeeded or
    /// failed (pending and superseded are the Server's to set), and <c>invalid_report_time</c> for a time too far after
    /// <paramref name="now"/>.
    /// </summary>
    public static void ValidateReport(AttemptReport report, DateTimeOffset now)
    {
        if (report.Diagnostic?.Length > AttemptDetailRules.MaximumDiagnosticLength || report.ErrorCode?.Length > MaximumErrorCodeLength)
            throw new CoordinationException("report_too_large", "Attempt report exceeds a text limit.");
        if (report.State is ConvergenceState.Pending or ConvergenceState.Superseded)
            throw new CoordinationException("invalid_transition", "Agent reports may be applying, succeeded, or failed.");
        if (report.ReportedAt > now + MaximumClockSkew)
            throw new CoordinationException("invalid_report_time", "Attempt report time is too far in the future.");
    }

    /// <summary>
    /// What a valid report does to its Attempt, given the stored Attempt and its Assignment. <see cref="ReportOutcome.Duplicate"/>:
    /// the Attempt already holds this result, nothing changes. <see cref="ReportOutcome.Stale"/>: the Attempt takes the result but
    /// the Assignment, no longer current or superseded, keeps its state. <see cref="ReportOutcome.Recorded"/>: both take the
    /// reported state. Throws <c>terminal_attempt</c> when a succeeded or failed Attempt would change result.
    /// </summary>
    public static ReportOutcome DecideReport(ConvergenceState attemptState, string? attemptErrorCode, string? attemptDiagnostic,
        bool assignmentIsCurrent, ConvergenceState assignmentState, AttemptReport report)
    {
        // Agents send no diagnostic with the report; the detail route may have stored one since, which must not turn a repeat into an error.
        if (attemptState == report.State && attemptErrorCode == report.ErrorCode &&
            (report.Diagnostic is null && attemptState == ConvergenceState.Failed || attemptDiagnostic == report.Diagnostic))
            return ReportOutcome.Duplicate;
        if (attemptState is ConvergenceState.Succeeded or ConvergenceState.Failed)
            throw new CoordinationException("terminal_attempt", "A terminal Attempt cannot change result.");
        return !assignmentIsCurrent || assignmentState == ConvergenceState.Superseded ? ReportOutcome.Stale : ReportOutcome.Recorded;
    }

    /// <summary>
    /// The capability an Agent must announce before it is served an Assignment of <paramref name="targetName"/>, or
    /// <see cref="AgentCapabilities.None"/>. Publication accepts these Targets for any Node, so they stay pending without the Agent
    /// ever seeing them, and the automatic retry ignores them too.
    /// </summary>
    public static AgentCapabilities RequiredCapability(string targetName) => targetName switch
    {
        "skills/claude" => AgentCapabilities.ClaudeSkills,
        "skills/antigravity" or "ai-client/antigravity" or "agent-file/antigravity" => AgentCapabilities.Antigravity,
        _ => AgentCapabilities.None
    };

    /// <summary>
    /// Whether an Agent with <paramref name="capabilities"/> is served Assignments of <paramref name="targetName"/>. The poll query
    /// has the same rule in SQL (<c>AgentProtocolStore.VisibleTo</c>).
    /// </summary>
    public static bool IsServedTo(string targetName, AgentCapabilities capabilities) =>
        capabilities.HasFlag(RequiredCapability(targetName));

    /// <summary>Only a failed current Assignment can be retried, by an Operator or automatically.</summary>
    public static bool CanRetry(ConvergenceState assignmentState) => assignmentState == ConvergenceState.Failed;
}
