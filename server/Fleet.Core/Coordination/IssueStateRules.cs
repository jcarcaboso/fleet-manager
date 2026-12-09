namespace Fleet.Core.Coordination;

/// <summary>Limits of the Operator issue state, shared by the Operator route and the coordinator.</summary>
public static class IssueStateRules
{
    public const int MaximumIdLength = 300;
    public const int MinimumSnoozeHours = 1;
    public const int MaximumSnoozeHours = 168;

    /// <summary>Throws <c>invalid_request</c> unless <paramref name="hours"/> is given exactly for a snooze, in 1 to 168.</summary>
    public static void ValidateHours(IssueStateAction action, int? hours)
    {
        if (action == IssueStateAction.Snooze)
        {
            if (hours is not { } value || value < MinimumSnoozeHours || value > MaximumSnoozeHours)
                throw new CoordinationException("invalid_request", $"hours is required for snooze, between {MinimumSnoozeHours} and {MaximumSnoozeHours}.");
        }
        else if (hours is not null)
            throw new CoordinationException("invalid_request", "hours is only allowed for snooze.");
    }

    /// <summary>
    /// The stored state an acknowledge or snooze sets: acknowledged, or snoozed until <paramref name="hours"/> after
    /// <paramref name="now"/>. A reopen stores nothing. Expects hours checked by <see cref="ValidateHours"/>.
    /// </summary>
    public static (string State, DateTimeOffset? SnoozedUntil) Stored(IssueStateAction action, int? hours, DateTimeOffset now) =>
        action == IssueStateAction.Snooze ? (IssueStateNames.Snoozed, now.AddHours(hours!.Value)) : (IssueStateNames.Acknowledged, null);

    /// <summary>The audit event of a change.</summary>
    public static string AuditAction(IssueStateAction action) => action switch
    {
        IssueStateAction.Acknowledge => "issue.acknowledged",
        IssueStateAction.Snooze => "issue.snoozed",
        _ => "issue.reopened"
    };
}
