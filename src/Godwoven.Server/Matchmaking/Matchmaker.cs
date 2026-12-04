using Godwoven.Server.Stores;

namespace Godwoven.Server.Matchmaking;

public sealed record QueueTicket(PlayerRecord Player, string Mode, int Rating, DateTimeOffset Joined);

public sealed record Pairing(QueueTicket First, QueueTicket Second, string Mode);

/// <summary>
/// Pairs two queued players. Casual is first-in first-out. Ranked pairs ratings inside a
/// window that widens the longer someone has waited. The caller owns match creation.
/// </summary>
public interface IMatchmaker
{
    bool Contains(string playerId);
    Pairing? Join(PlayerRecord player, string mode);
    bool Leave(string playerId);
    IReadOnlyList<Pairing> Sweep();
    int Count(string? mode = null);
}

public sealed class Matchmaker : IMatchmaker
{
    readonly List<QueueTicket> _waiting = new();
    readonly IClock _clock;
    readonly object _gate = new();

    public Matchmaker(IClock clock) => _clock = clock;

    public bool Contains(string playerId)
    {
        lock (_gate) return _waiting.Exists(ticket => ticket.Player.Id == playerId);
    }

    public Pairing? Join(PlayerRecord player, string mode)
    {
        mode = Normalize(mode);
        lock (_gate)
        {
            if (_waiting.Exists(ticket => ticket.Player.Id == player.Id))
                throw new InvalidOperationException("already-queued");
            _waiting.Add(new QueueTicket(player, mode, player.Rating, _clock.UtcNow));
            return TakePair(mode);
        }
    }

    public bool Leave(string playerId)
    {
        lock (_gate)
        {
            var index = _waiting.FindIndex(ticket => ticket.Player.Id == playerId);
            if (index < 0) return false;
            _waiting.RemoveAt(index);
            return true;
        }
    }

    public IReadOnlyList<Pairing> Sweep()
    {
        lock (_gate)
        {
            var pairs = new List<Pairing>();
            Pairing? pair;
            while ((pair = TakePair("ranked")) != null) pairs.Add(pair);
            return pairs;
        }
    }

    public int Count(string? mode = null)
    {
        lock (_gate)
        {
            if (mode == null) return _waiting.Count;
            mode = Normalize(mode);
            return _waiting.Count(ticket => ticket.Mode == mode);
        }
    }

    Pairing? TakePair(string mode)
    {
        var candidates = _waiting.Where(ticket => ticket.Mode == mode).ToList();
        if (candidates.Count < 2) return null;
        if (mode == "casual")
        {
            var ordered = candidates.OrderBy(ticket => ticket.Joined).Take(2).ToList();
            return RemovePair(ordered[0], ordered[1], mode);
        }

        QueueTicket? bestA = null, bestB = null;
        var bestGap = int.MaxValue;
        var now = _clock.UtcNow;
        for (var i = 0; i < candidates.Count; i++)
        {
            for (var j = i + 1; j < candidates.Count; j++)
            {
                var gap = Math.Abs(candidates[i].Rating - candidates[j].Rating);
                var allowed = Math.Max(Window(candidates[i], now), Window(candidates[j], now));
                if (gap <= allowed && gap < bestGap)
                {
                    bestGap = gap;
                    bestA = candidates[i];
                    bestB = candidates[j];
                }
            }
        }
        if (bestA == null || bestB == null) return null;
        var first = bestA.Joined <= bestB.Joined ? bestA : bestB;
        var second = ReferenceEquals(first, bestA) ? bestB : bestA;
        return RemovePair(first, second, mode);
    }

    Pairing RemovePair(QueueTicket first, QueueTicket second, string mode)
    {
        _waiting.Remove(first);
        _waiting.Remove(second);
        return new Pairing(first, second, mode);
    }

    static int Window(QueueTicket ticket, DateTimeOffset now)
    {
        var seconds = Math.Max(0, (now - ticket.Joined).TotalSeconds);
        return (int)Math.Min(600, 100 + seconds * 25);
    }

    public static string Normalize(string? mode) =>
        string.Equals(mode, "ranked", StringComparison.OrdinalIgnoreCase) ? "ranked" : "casual";
}
