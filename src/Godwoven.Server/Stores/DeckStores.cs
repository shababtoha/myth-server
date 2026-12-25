using Godwoven.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Godwoven.Server.Stores;

/// <summary>A saved player-built deck. The rules check lives in DeckService, not in the stores.</summary>
public sealed class DeckRecord
{
    public required string Id { get; init; }
    public required string PlayerId { get; init; }
    public required string Name { get; set; }
    public required string Faction { get; set; }
    public required string Offense { get; set; }
    public required string Defense { get; set; }
    public required List<string> Cards { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }

    public DeckRecord Copy() => new()
    {
        Id = Id,
        PlayerId = PlayerId,
        Name = Name,
        Faction = Faction,
        Offense = Offense,
        Defense = Defense,
        Cards = Cards.ToList(),
        CreatedAt = CreatedAt,
        UpdatedAt = UpdatedAt
    };
}

/// <summary>
/// Each player's saved decks. Every call is scoped to the player, so one player can never read or
/// change another's deck. In memory for tests and for a server with no database; PostgreSQL otherwise.
/// </summary>
public interface IDeckRepository
{
    /// <summary>The player's decks, oldest first.</summary>
    Task<IReadOnlyList<DeckRecord>> ListAsync(string playerId, CancellationToken cancellationToken = default);
    Task<DeckRecord?> FindAsync(string playerId, string deckId, CancellationToken cancellationToken = default);
    Task<int> CountAsync(string playerId, CancellationToken cancellationToken = default);
    /// <summary>Adds the deck, or replaces the saved one with the same id and player.</summary>
    Task SaveAsync(DeckRecord deck, CancellationToken cancellationToken = default);
    /// <summary>False when the player has no deck with that id.</summary>
    Task<bool> DeleteAsync(string playerId, string deckId, CancellationToken cancellationToken = default);
}

public sealed class InMemoryDeckRepository : IDeckRepository
{
    readonly Dictionary<string, DeckRecord> _decks = new(StringComparer.Ordinal);
    readonly object _gate = new();

    public Task<IReadOnlyList<DeckRecord>> ListAsync(string playerId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<DeckRecord>>(_decks.Values
                .Where(deck => deck.PlayerId == playerId)
                .OrderBy(deck => deck.CreatedAt).ThenBy(deck => deck.Id, StringComparer.Ordinal)
                .Select(deck => deck.Copy())
                .ToList());
    }

    public Task<DeckRecord?> FindAsync(string playerId, string deckId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
            return Task.FromResult(_decks.TryGetValue(deckId, out var deck) && deck.PlayerId == playerId ? deck.Copy() : null);
    }

    public Task<int> CountAsync(string playerId, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_decks.Values.Count(deck => deck.PlayerId == playerId));
    }

    public Task SaveAsync(DeckRecord deck, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_decks.TryGetValue(deck.Id, out var existing) && existing.PlayerId != deck.PlayerId)
                throw new InvalidOperationException("That deck id belongs to another player.");
            _decks[deck.Id] = deck.Copy();
        }
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string playerId, string deckId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (!_decks.TryGetValue(deckId, out var deck) || deck.PlayerId != playerId) return Task.FromResult(false);
            _decks.Remove(deckId);
            return Task.FromResult(true);
        }
    }
}

public sealed class PostgresDeckRepository : IDeckRepository
{
    readonly IDbContextFactory<GodwovenDb> _factory;

    public PostgresDeckRepository(IDbContextFactory<GodwovenDb> factory) => _factory = factory;

    public async Task<IReadOnlyList<DeckRecord>> ListAsync(string playerId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.Decks.AsNoTracking()
            .Where(row => row.PlayerId == playerId)
            .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id)
            .ToListAsync(cancellationToken);
        return rows.Select(Map).ToList();
    }

    public async Task<DeckRecord?> FindAsync(string playerId, string deckId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Decks.AsNoTracking().FirstOrDefaultAsync(row => row.Id == deckId && row.PlayerId == playerId, cancellationToken);
        return row == null ? null : Map(row);
    }

    public async Task<int> CountAsync(string playerId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.Decks.CountAsync(row => row.PlayerId == playerId, cancellationToken);
    }

    public async Task SaveAsync(DeckRecord deck, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Decks.FirstOrDefaultAsync(row => row.Id == deck.Id, cancellationToken);
        if (row == null)
        {
            row = new DeckRow { Id = deck.Id, PlayerId = deck.PlayerId, CreatedAt = deck.CreatedAt };
            db.Decks.Add(row);
        }
        else if (row.PlayerId != deck.PlayerId)
            throw new InvalidOperationException("That deck id belongs to another player.");
        row.Name = deck.Name;
        row.Faction = deck.Faction;
        row.Offense = deck.Offense;
        row.Defense = deck.Defense;
        row.Cards = deck.Cards.ToList();
        row.UpdatedAt = deck.UpdatedAt;
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task<bool> DeleteAsync(string playerId, string deckId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.Decks.Where(row => row.Id == deckId && row.PlayerId == playerId).ExecuteDeleteAsync(cancellationToken) > 0;
    }

    static DeckRecord Map(DeckRow row) => new()
    {
        Id = row.Id,
        PlayerId = row.PlayerId,
        Name = row.Name,
        Faction = row.Faction,
        Offense = row.Offense,
        Defense = row.Defense,
        Cards = row.Cards.ToList(),
        CreatedAt = row.CreatedAt,
        UpdatedAt = row.UpdatedAt
    };
}

/// <summary>
/// Which cards a player owns. There is no collection yet, so every card is owned. This is the one
/// place to add the ownership check: DeckService calls it when a deck is saved and again when a deck
/// is brought to a match, for the patrons and every card.
/// </summary>
public interface ICardCollection
{
    /// <summary>The first of these card ids the player does not own, or null when they own them all.</summary>
    Task<string?> FirstMissingAsync(string playerId, IEnumerable<string> cardIds, CancellationToken cancellationToken = default);
}

public sealed class EveryCardOwned : ICardCollection
{
    public Task<string?> FirstMissingAsync(string playerId, IEnumerable<string> cardIds, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
}
