using Godwoven.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Godwoven.Server.Stores;

public enum LinkOutcome
{
    /// <summary>The subject is now linked to the player.</summary>
    Linked,
    /// <summary>It already was.</summary>
    AlreadyLinked,
    /// <summary>The subject belongs to another player.</summary>
    SubjectTaken,
    /// <summary>The player already has another subject of this provider.</summary>
    PlayerHasOther
}

/// <summary>
/// Outside sign-ins (such as Google) linked to players. A subject belongs to one player; a player has at most one
/// subject per provider. Links are never moved or merged.
/// </summary>
public interface ILoginRepository
{
    Task<string?> FindPlayerAsync(string provider, string subject, CancellationToken cancellationToken = default);
    Task<string?> FindSubjectAsync(string playerId, string provider, CancellationToken cancellationToken = default);
    Task<LinkOutcome> LinkAsync(string provider, string subject, string playerId, CancellationToken cancellationToken = default);
}

public static class LoginProviders
{
    public const string Google = "google";
}

public sealed class InMemoryLoginRepository : ILoginRepository
{
    readonly object _gate = new();
    readonly Dictionary<(string Provider, string Subject), string> _players = new();
    readonly Dictionary<(string PlayerId, string Provider), string> _subjects = new();

    public Task<string?> FindPlayerAsync(string provider, string subject, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_players.TryGetValue((provider, subject), out var id) ? id : null);
    }

    public Task<string?> FindSubjectAsync(string playerId, string provider, CancellationToken cancellationToken = default)
    {
        lock (_gate) return Task.FromResult(_subjects.TryGetValue((playerId, provider), out var subject) ? subject : null);
    }

    public Task<LinkOutcome> LinkAsync(string provider, string subject, string playerId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_players.TryGetValue((provider, subject), out var owner))
                return Task.FromResult(owner == playerId ? LinkOutcome.AlreadyLinked : LinkOutcome.SubjectTaken);
            if (_subjects.ContainsKey((playerId, provider)))
                return Task.FromResult(LinkOutcome.PlayerHasOther);
            _players[(provider, subject)] = playerId;
            _subjects[(playerId, provider)] = subject;
            return Task.FromResult(LinkOutcome.Linked);
        }
    }
}

public sealed class PostgresLoginRepository : ILoginRepository
{
    readonly IDbContextFactory<GodwovenDb> _factory;
    readonly IClock _clock;

    public PostgresLoginRepository(IDbContextFactory<GodwovenDb> factory, IClock clock)
    {
        _factory = factory;
        _clock = clock;
    }

    public async Task<string?> FindPlayerAsync(string provider, string subject, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.Logins.AsNoTracking()
            .Where(row => row.Provider == provider && row.Subject == subject)
            .Select(row => row.PlayerId)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<string?> FindSubjectAsync(string playerId, string provider, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.Logins.AsNoTracking()
            .Where(row => row.PlayerId == playerId && row.Provider == provider)
            .Select(row => row.Subject)
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<LinkOutcome> LinkAsync(string provider, string subject, string playerId, CancellationToken cancellationToken = default)
    {
        var before = await Existing(provider, subject, playerId, cancellationToken);
        if (before != null) return before.Value;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        db.Logins.Add(new LoginRow { Provider = provider, Subject = subject, PlayerId = playerId, CreatedAt = _clock.UtcNow });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return LinkOutcome.Linked;
        }
        catch (DbUpdateException)
        {
            // Another request linked one side first: the unique keys decide, then report what won.
            return await Existing(provider, subject, playerId, cancellationToken) ?? throw new InvalidOperationException("Login link failed.");
        }
    }

    async Task<LinkOutcome?> Existing(string provider, string subject, string playerId, CancellationToken cancellationToken)
    {
        var owner = await FindPlayerAsync(provider, subject, cancellationToken);
        if (owner != null) return owner == playerId ? LinkOutcome.AlreadyLinked : LinkOutcome.SubjectTaken;
        if (await FindSubjectAsync(playerId, provider, cancellationToken) != null) return LinkOutcome.PlayerHasOther;
        return null;
    }
}
