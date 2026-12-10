using System.Security.Cryptography;

namespace Fleet.Server.Dashboard;

/// <summary>
/// The dashboard sessions this Server process has started and not ended. A session cookie is accepted only while its id is listed
/// here, so signing out ends that session on the Server, not only in the browser. The list lives in memory on purpose: the cookie
/// keys are ephemeral too, so a restart already ends every session and there is nothing to keep.
/// The list is bounded. An entry leaves when its session signs out, is refused, or reaches its absolute lifetime. One account keeps
/// at most <see cref="PerAccountCapacity"/> sessions: its next sign-in ends its own oldest one, so signing in over and over with one
/// account cannot push other accounts' sessions out. When the whole list is still full, the session that started first ends, so a
/// full list can sign someone out but never keeps a revoked session alive.
/// </summary>
public sealed class DashboardSessions(TimeProvider time)
{
    public const int Capacity = 10_000;
    public const int PerAccountCapacity = 20;
    private readonly Dictionary<string, (Guid Account, DateTimeOffset Expires)> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Starts a session of <paramref name="account"/> that lasts until <paramref name="expires"/> at most and returns its new random id.</summary>
    public string Start(Guid account, DateTimeOffset expires)
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        lock (_lock)
        {
            var now = time.GetUtcNow();
            var own = _sessions.Where(x => x.Value.Account == account).ToList();
            foreach (var expired in own.Where(x => x.Value.Expires <= now)) _sessions.Remove(expired.Key);
            var live = own.Where(x => x.Value.Expires > now).OrderBy(x => x.Value.Expires).ToList();
            for (var i = 0; i <= live.Count - PerAccountCapacity; i++) _sessions.Remove(live[i].Key);
            if (_sessions.Count >= Capacity)
            {
                foreach (var expired in _sessions.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToList()) _sessions.Remove(expired);
                if (_sessions.Count >= Capacity) _sessions.Remove(_sessions.MinBy(x => x.Value.Expires).Key);
            }
            _sessions[id] = (account, expires);
        }
        return id;
    }

    public bool IsLive(string? id)
    {
        if (id is null) return false;
        lock (_lock) return _sessions.TryGetValue(id, out var session) && time.GetUtcNow() < session.Expires;
    }

    public void End(string? id)
    {
        if (id is null) return;
        lock (_lock) _sessions.Remove(id);
    }

    public int Count { get { lock (_lock) return _sessions.Count; } }
}
