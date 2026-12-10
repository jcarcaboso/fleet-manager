using System.Security.Cryptography;

namespace Fleet.Server.Dashboard;

/// <summary>
/// The dashboard sessions this Server process has started and not ended. A session cookie is accepted only while its id is listed
/// here, so signing out ends that session on the Server, not only in the browser. The list lives in memory on purpose: the cookie
/// keys are ephemeral too, so a restart already ends every session and there is nothing to keep.
/// The list is bounded. An entry leaves when its session signs out or reaches its absolute lifetime. When the list is full, the
/// session that started first ends, so a full list can sign someone out but never keeps a revoked session alive.
/// </summary>
public sealed class DashboardSessions(TimeProvider time)
{
    public const int Capacity = 10_000;
    private readonly Dictionary<string, DateTimeOffset> _expiries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    /// <summary>Starts a session that lasts until <paramref name="expires"/> at most and returns its new random id.</summary>
    public string Start(DateTimeOffset expires)
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        lock (_lock)
        {
            if (_expiries.Count >= Capacity)
            {
                var now = time.GetUtcNow();
                foreach (var expired in _expiries.Where(x => x.Value <= now).Select(x => x.Key).ToList()) _expiries.Remove(expired);
                if (_expiries.Count >= Capacity) _expiries.Remove(_expiries.MinBy(x => x.Value).Key);
            }
            _expiries[id] = expires;
        }
        return id;
    }

    public bool IsLive(string? id)
    {
        if (id is null) return false;
        lock (_lock) return _expiries.TryGetValue(id, out var expires) && time.GetUtcNow() < expires;
    }

    public void End(string? id)
    {
        if (id is null) return;
        lock (_lock) _expiries.Remove(id);
    }

    public int Count { get { lock (_lock) return _expiries.Count; } }
}
