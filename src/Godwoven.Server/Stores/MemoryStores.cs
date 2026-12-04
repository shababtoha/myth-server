using Godwoven.Server.Auth;

namespace Godwoven.Server.Stores;

public sealed class PlayerRecord
{
    public required string Id { get; init; }
    public required string DisplayName { get; set; }
    public int Rating { get; set; } = 1000;
    public DateTimeOffset CreatedAt { get; init; }
}

/// <summary>
/// Player profiles. An in-memory map today; a Redis (or SQL) implementation can replace it
/// without changing matchmaking. Ratings reset when the process restarts.
/// </summary>
public interface IPlayerRepository
{
    PlayerRecord GetOrCreate(TokenIdentity identity);
    PlayerRecord? Find(string playerId);
    void UpdateRating(string playerId, int rating);
}

public sealed class InMemoryPlayerRepository : IPlayerRepository
{
    readonly Dictionary<string, PlayerRecord> _players = new(StringComparer.Ordinal);
    readonly IClock _clock;
    readonly object _gate = new();

    public InMemoryPlayerRepository(IClock clock) => _clock = clock;

    public PlayerRecord GetOrCreate(TokenIdentity identity)
    {
        lock (_gate)
        {
            if (_players.TryGetValue(identity.PlayerId, out var existing))
            {
                existing.DisplayName = identity.DisplayName;
                return existing;
            }
            var created = new PlayerRecord
            {
                Id = identity.PlayerId,
                DisplayName = identity.DisplayName,
                CreatedAt = _clock.UtcNow
            };
            _players[created.Id] = created;
            return created;
        }
    }

    public PlayerRecord? Find(string playerId)
    {
        lock (_gate) return _players.TryGetValue(playerId, out var player) ? player : null;
    }

    public void UpdateRating(string playerId, int rating)
    {
        lock (_gate)
        {
            if (_players.TryGetValue(playerId, out var player)) player.Rating = rating;
        }
    }
}

public static class Elo
{
    public static (int Left, int Right) Apply(int left, int right, string outcome)
    {
        double expectedLeft = 1.0 / (1.0 + Math.Pow(10, (right - left) / 400.0));
        double scoreLeft = outcome switch
        {
            "a" => 1,
            "b" => 0,
            _ => 0.5
        };
        const int k = 24;
        int delta = (int)Math.Round(k * (scoreLeft - expectedLeft));
        return (left + delta, right - delta);
    }
}
