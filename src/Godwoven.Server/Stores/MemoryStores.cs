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
/// Player profiles and ranked ratings. The in-memory implementation is for tests.
/// PostgreSQL is the implementation that outlives the process.
/// </summary>
public interface IPlayerRepository
{
    Task<PlayerRecord> GetOrCreateAsync(TokenIdentity identity, CancellationToken cancellationToken = default);
    Task<PlayerRecord?> FindAsync(string playerId, CancellationToken cancellationToken = default);
    Task UpdateRatingAsync(string playerId, int rating, CancellationToken cancellationToken = default);
}

public sealed class InMemoryPlayerRepository : IPlayerRepository
{
    readonly Dictionary<string, PlayerRecord> _players = new(StringComparer.Ordinal);
    readonly IClock _clock;
    readonly object _gate = new();

    public InMemoryPlayerRepository(IClock clock) => _clock = clock;

    public Task<PlayerRecord> GetOrCreateAsync(TokenIdentity identity, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_players.TryGetValue(identity.PlayerId, out var existing))
            {
                existing.DisplayName = identity.DisplayName;
                return Task.FromResult(existing);
            }
            var created = new PlayerRecord
            {
                Id = identity.PlayerId,
                DisplayName = identity.DisplayName,
                CreatedAt = _clock.UtcNow
            };
            _players[created.Id] = created;
            return Task.FromResult(created);
        }
    }

    public Task<PlayerRecord?> FindAsync(string playerId, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_players.TryGetValue(playerId, out var player) ? player : null);
    }

    public Task UpdateRatingAsync(string playerId, int rating, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_players.TryGetValue(playerId, out var player)) player.Rating = rating;
        }
        return Task.CompletedTask;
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
