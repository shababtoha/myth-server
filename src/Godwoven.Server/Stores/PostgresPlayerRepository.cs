using Godwoven.Persistence;
using Godwoven.Server.Auth;
using Microsoft.EntityFrameworkCore;

namespace Godwoven.Server.Stores;

public sealed class PostgresPlayerRepository : IPlayerRepository
{
    readonly IDbContextFactory<GodwovenDb> _factory;
    readonly IClock _clock;

    public PostgresPlayerRepository(IDbContextFactory<GodwovenDb> factory, IClock clock)
    {
        _factory = factory;
        _clock = clock;
    }

    public async Task<PlayerRecord> GetOrCreateAsync(TokenIdentity identity, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Players.FirstOrDefaultAsync(player => player.Id == identity.PlayerId, cancellationToken);
        var now = _clock.UtcNow;
        if (row == null)
        {
            row = new PlayerRow
            {
                Id = identity.PlayerId,
                DisplayName = identity.DisplayName,
                Rating = 1000,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Players.Add(row);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                db.Entry(row).State = EntityState.Detached;
                row = await db.Players.FirstAsync(player => player.Id == identity.PlayerId, cancellationToken);
            }
        }
        if (row.DisplayName != identity.DisplayName)
        {
            row.DisplayName = identity.DisplayName;
            row.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }
        return Map(row);
    }

    public async Task<PlayerRecord?> FindAsync(string playerId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Players.AsNoTracking().FirstOrDefaultAsync(player => player.Id == playerId, cancellationToken);
        return row == null ? null : Map(row);
    }

    public async Task UpdateRatingAsync(string playerId, int rating, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Players.FirstOrDefaultAsync(player => player.Id == playerId, cancellationToken);
        if (row == null) return;
        row.Rating = rating;
        row.UpdatedAt = _clock.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
    }

    static PlayerRecord Map(PlayerRow row) => new()
    {
        Id = row.Id,
        DisplayName = row.DisplayName,
        Rating = row.Rating,
        CreatedAt = row.CreatedAt
    };
}
