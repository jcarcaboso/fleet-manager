using Fleet.Core.Coordination;
using Fleet.Server.Persistence;

namespace Fleet.Tests;

/// <summary>The convergence state machine and the rules that follow from reports, without a database.</summary>
public sealed class ConvergenceRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    private static AttemptReport Report(ConvergenceState state, string? errorCode = null, string? diagnostic = null, DateTimeOffset? at = null) =>
        new(new(Guid.NewGuid()), state, errorCode, diagnostic, at ?? Now);

    private static string Code(Action action) => Assert.Throws<CoordinationException>(action).Code;

    [Theory]
    [InlineData(ConvergenceState.Applying, true)]
    [InlineData(ConvergenceState.Succeeded, true)]
    [InlineData(ConvergenceState.Failed, true)]
    [InlineData(ConvergenceState.Pending, false)]
    [InlineData(ConvergenceState.Superseded, false)]
    public void Agents_report_applying_succeeded_or_failed_and_the_server_sets_pending_and_superseded(ConvergenceState state, bool valid)
    {
        if (valid) ConvergenceRules.ValidateReport(Report(state), Now);
        else Assert.Equal("invalid_transition", Code(() => ConvergenceRules.ValidateReport(Report(state), Now)));
    }

    [Fact]
    public void A_report_is_refused_for_text_over_its_limits_or_a_time_more_than_five_minutes_ahead()
    {
        ConvergenceRules.ValidateReport(Report(ConvergenceState.Failed, new string('e', 100), new string('d', 2048), Now.AddMinutes(5)), Now);
        Assert.Equal("report_too_large", Code(() => ConvergenceRules.ValidateReport(Report(ConvergenceState.Failed, new string('e', 101)), Now)));
        Assert.Equal("report_too_large",
            Code(() => ConvergenceRules.ValidateReport(Report(ConvergenceState.Failed, "x", new string('d', 2049)), Now)));
        Assert.Equal("invalid_report_time",
            Code(() => ConvergenceRules.ValidateReport(Report(ConvergenceState.Applying, at: Now.AddMinutes(5).AddTicks(1)), Now)));
    }

    // Attempt state, stored error code and diagnostic; whether the Assignment is current and its state; the report; the outcome.
    [Theory]
    [InlineData(ConvergenceState.Pending, null, null, true, ConvergenceState.Pending, ConvergenceState.Applying, null, null, ReportOutcome.Recorded)]
    [InlineData(ConvergenceState.Applying, null, null, true, ConvergenceState.Applying, ConvergenceState.Succeeded, null, null, ReportOutcome.Recorded)]
    [InlineData(ConvergenceState.Pending, null, null, true, ConvergenceState.Pending, ConvergenceState.Failed, "e", null, ReportOutcome.Recorded)]
    [InlineData(ConvergenceState.Applying, null, null, true, ConvergenceState.Applying, ConvergenceState.Applying, null, "now with text", ReportOutcome.Recorded)]
    // A publication replaced the Assignment: the Attempt still records the result, the old Assignment keeps its state.
    [InlineData(ConvergenceState.Superseded, null, null, false, ConvergenceState.Superseded, ConvergenceState.Succeeded, null, null, ReportOutcome.Stale)]
    [InlineData(ConvergenceState.Applying, null, null, false, ConvergenceState.Applying, ConvergenceState.Failed, "e", null, ReportOutcome.Stale)]
    [InlineData(ConvergenceState.Applying, null, null, true, ConvergenceState.Superseded, ConvergenceState.Succeeded, null, null, ReportOutcome.Stale)]
    // Repeats change nothing, also after the detail route stored a diagnostic for a failure.
    [InlineData(ConvergenceState.Applying, null, null, true, ConvergenceState.Applying, ConvergenceState.Applying, null, null, ReportOutcome.Duplicate)]
    [InlineData(ConvergenceState.Succeeded, null, null, true, ConvergenceState.Succeeded, ConvergenceState.Succeeded, null, null, ReportOutcome.Duplicate)]
    [InlineData(ConvergenceState.Failed, "e", "stored detail", true, ConvergenceState.Failed, ConvergenceState.Failed, "e", null, ReportOutcome.Duplicate)]
    [InlineData(ConvergenceState.Failed, "e", "same", true, ConvergenceState.Failed, ConvergenceState.Failed, "e", "same", ReportOutcome.Duplicate)]
    public void A_report_records_its_state_on_the_attempt_and_on_a_current_assignment(ConvergenceState attempt, string? errorCode,
        string? diagnostic, bool current, ConvergenceState assignment, ConvergenceState reported, string? reportedError,
        string? reportedDiagnostic, ReportOutcome outcome) =>
        Assert.Equal(outcome, ConvergenceRules.DecideReport(attempt, errorCode, diagnostic, current, assignment,
            Report(reported, reportedError, reportedDiagnostic)));

    [Theory]
    [InlineData(ConvergenceState.Succeeded, null, null, ConvergenceState.Failed, "e", null)]
    [InlineData(ConvergenceState.Succeeded, null, null, ConvergenceState.Applying, null, null)]
    [InlineData(ConvergenceState.Failed, "e", null, ConvergenceState.Succeeded, null, null)]
    [InlineData(ConvergenceState.Failed, "e", null, ConvergenceState.Failed, "other", null)]
    [InlineData(ConvergenceState.Failed, "e", "stored", ConvergenceState.Failed, "e", "different")]
    public void A_terminal_attempt_cannot_change_result_even_when_its_assignment_was_replaced(ConvergenceState attempt, string? errorCode,
        string? diagnostic, ConvergenceState reported, string? reportedError, string? reportedDiagnostic)
    {
        foreach (var current in new[] { true, false })
            Assert.Equal("terminal_attempt", Code(() => ConvergenceRules.DecideReport(attempt, errorCode, diagnostic, current, attempt,
                Report(reported, reportedError, reportedDiagnostic))));
    }

    private static readonly string[] TargetNames =
    [
        "skills", "skills/claude", "skills/antigravity", "agent-file/claude", "agent-file/codex", "agent-file/antigravity",
        "ai-client/claude", "ai-client/codex", "ai-client/antigravity"
    ];

    [Fact]
    public void Claude_skills_and_antigravity_targets_are_served_only_to_agents_that_announce_them()
    {
        Assert.True(ConvergenceRules.IsServedTo("skills", AgentCapabilities.None));
        Assert.True(ConvergenceRules.IsServedTo("ai-client/codex", AgentCapabilities.None));
        Assert.False(ConvergenceRules.IsServedTo("skills/claude", AgentCapabilities.Antigravity | AgentCapabilities.AgentUpdate));
        Assert.True(ConvergenceRules.IsServedTo("skills/claude", AgentCapabilities.ClaudeSkills));
        foreach (var name in new[] { "skills/antigravity", "ai-client/antigravity", "agent-file/antigravity" })
        {
            Assert.False(ConvergenceRules.IsServedTo(name, AgentCapabilities.ClaudeSkills | AgentCapabilities.DiskUsage));
            Assert.True(ConvergenceRules.IsServedTo(name, AgentCapabilities.Antigravity));
        }
    }

    [Fact]
    public void The_poll_query_filter_serves_exactly_what_the_rule_serves()
    {
        for (var flags = 0; flags < 16; flags++)
        {
            var capabilities = (AgentCapabilities)flags;
            var filter = AgentProtocolStore.VisibleTo(capabilities).Compile();
            foreach (var name in TargetNames)
                Assert.True(ConvergenceRules.IsServedTo(name, capabilities) ==
                    filter(new AssignmentRow { TargetName = name, TargetBase = "home", TargetPath = "x" }), $"{name} with {capabilities}");
        }
    }

    [Theory]
    [InlineData(ConvergenceState.Failed, true)]
    [InlineData(ConvergenceState.Pending, false)]
    [InlineData(ConvergenceState.Applying, false)]
    [InlineData(ConvergenceState.Succeeded, false)]
    [InlineData(ConvergenceState.Superseded, false)]
    public void Only_a_failed_assignment_can_be_retried(ConvergenceState state, bool retried) =>
        Assert.Equal(retried, ConvergenceRules.CanRetry(state));

    [Fact]
    public void An_automatic_retry_needs_a_retried_failure_whose_backoff_has_passed()
    {
        var failedAt = Now.AddMinutes(-4);
        // Three failures since the last Operator retry: four minutes.
        Assert.True(AutomaticRetryRules.ShouldRetry(ConvergenceState.Failed, "bundle_download_failed", failedAt, 3, Now));
        Assert.True(AutomaticRetryRules.ShouldRetry(ConvergenceState.Failed, "ai_client_reconcile_failed", failedAt, 3, Now));
        Assert.False(AutomaticRetryRules.ShouldRetry(ConvergenceState.Failed, "bundle_download_failed", failedAt.AddTicks(1), 3, Now));
        Assert.False(AutomaticRetryRules.ShouldRetry(ConvergenceState.Failed, "bundle_download_failed", failedAt, 4, Now));
        Assert.False(AutomaticRetryRules.ShouldRetry(ConvergenceState.Failed, "skill_install_failed", failedAt, 3, Now));
        Assert.False(AutomaticRetryRules.ShouldRetry(ConvergenceState.Failed, null, failedAt, 3, Now));
        // The latest Attempt is no longer the failure, for example a retry is already pending.
        Assert.False(AutomaticRetryRules.ShouldRetry(ConvergenceState.Pending, "bundle_download_failed", failedAt, 3, Now));
        Assert.True(AutomaticRetryRules.IsDue(Now.AddHours(-1), 50, Now));
        Assert.False(AutomaticRetryRules.IsDue(Now.AddHours(-1).AddTicks(1), 50, Now));
    }

    [Fact]
    public void Repair_failures_of_an_assignment_that_is_no_longer_current_are_skipped()
    {
        var current = Guid.NewGuid();
        var old = Guid.NewGuid();
        var report = new RepairFailureReport(
        [
            new("skills", new(current), "repair_failed", "d", null, null),
            new("agent-file/claude", new(old), "repair_failed", "d", null, null),
            new("ai-client/codex", new(Guid.NewGuid()), "repair_failed", "d", null, null)
        ]);
        var kept = RepairFailureRules.OfCurrentAssignments(report,
            new Dictionary<string, Guid> { ["skills"] = current, ["agent-file/claude"] = Guid.NewGuid() });
        Assert.Equal(["skills"], kept.Keys);
        Assert.Equal(current, kept["skills"].AssignmentId.Value);
    }

    [Fact]
    public void A_repair_failure_keeps_its_start_until_its_assignment_or_error_changes()
    {
        var assignment = Guid.NewGuid();
        var since = Now.AddHours(-3);
        var failure = new RepairFailure("skills", new(assignment), "repair_failed", "d", null, null);
        Assert.Equal(since, RepairFailureRules.FailedSince(since, assignment, "repair_failed", failure with { Diagnostic = "new text" }, Now));
        Assert.Equal(Now, RepairFailureRules.FailedSince(since, Guid.NewGuid(), "repair_failed", failure, Now));
        Assert.Equal(Now, RepairFailureRules.FailedSince(since, assignment, "other_error", failure, Now));
        Assert.Equal(Now, RepairFailureRules.FailedSince(default, assignment, "repair_failed", failure, Now));
    }

    [Fact]
    public void Acknowledge_and_snooze_store_their_state_and_each_change_has_its_audit_action()
    {
        Assert.Equal((IssueStateNames.Acknowledged, (DateTimeOffset?)null), IssueStateRules.Stored(IssueStateAction.Acknowledge, null, Now));
        Assert.Equal((IssueStateNames.Snoozed, (DateTimeOffset?)Now.AddHours(24)), IssueStateRules.Stored(IssueStateAction.Snooze, 24, Now));
        Assert.Equal("issue.acknowledged", IssueStateRules.AuditAction(IssueStateAction.Acknowledge));
        Assert.Equal("issue.snoozed", IssueStateRules.AuditAction(IssueStateAction.Snooze));
        Assert.Equal("issue.reopened", IssueStateRules.AuditAction(IssueStateAction.Reopen));
    }
}
