using Fleet.Server.Dashboard;

namespace Fleet.Tests;

public sealed class DashboardSessionsTests
{
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void A_session_is_live_until_it_ends_or_reaches_its_expiry()
    {
        var clock = new TestClock();
        var sessions = new DashboardSessions(clock);
        var ended = sessions.Start(clock.Now.AddHours(1));
        var expiring = sessions.Start(clock.Now.AddHours(1));
        Assert.NotEqual(ended, expiring);
        Assert.True(sessions.IsLive(ended));
        sessions.End(ended);
        Assert.False(sessions.IsLive(ended));
        Assert.True(sessions.IsLive(expiring));
        clock.Now = clock.Now.AddHours(1);
        Assert.False(sessions.IsLive(expiring));
        Assert.False(sessions.IsLive(null));
        Assert.False(sessions.IsLive("unknown"));
    }

    [Fact]
    public void The_list_is_bounded_expired_entries_go_first_then_the_session_that_started_first()
    {
        var clock = new TestClock();
        var sessions = new DashboardSessions(clock);
        var expired = sessions.Start(clock.Now.AddMinutes(1));
        clock.Now = clock.Now.AddMinutes(1);
        var oldest = sessions.Start(clock.Now.AddHours(24));
        clock.Now = clock.Now.AddMinutes(1);
        var ids = new List<string>();
        while (sessions.Count < DashboardSessions.Capacity) ids.Add(sessions.Start(clock.Now.AddHours(24)));

        // Full: the expired entry makes room, and no live session ends.
        var next = sessions.Start(clock.Now.AddHours(24));
        Assert.Equal(DashboardSessions.Capacity, sessions.Count);
        Assert.True(sessions.IsLive(oldest));
        // Still full and nothing has expired: the session that started first ends.
        clock.Now = clock.Now.AddMinutes(1);
        var last = sessions.Start(clock.Now.AddHours(24));
        Assert.Equal(DashboardSessions.Capacity, sessions.Count);
        Assert.False(sessions.IsLive(oldest));
        Assert.True(sessions.IsLive(ids[0]));
        Assert.True(sessions.IsLive(next));
        Assert.True(sessions.IsLive(last));
        Assert.False(sessions.IsLive(expired));
    }
}
