using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Godwoven.Persistence;

public sealed record StoredMatch(
    string Id,
    string Mode,
    string PlayerAId,
    string PlayerAName,
    int RatingA,
    string PlayerBId,
    string PlayerBName,
    int RatingB,
    string Catalog,
    string FactionA,
    string FactionB,
    DateTimeOffset StartedAt);

public sealed record StoredEvent(string MatchId, long Seq, string Type, string PayloadJson, DateTimeOffset RecordedAt);

public sealed record StoredResult(
    string MatchId,
    string Outcome,
    string? WinnerSeat,
    string Reason,
    int GloryA,
    int GloryB,
    int? RatingAAfter,
    int? RatingBAfter,
    DateTimeOffset EndedAt);

public sealed record ArchivedMatch(
    string Id,
    string Mode,
    string Catalog,
    string FactionA,
    string FactionB,
    string Outcome,
    string? WinnerSeat,
    string Reason,
    int GloryA,
    int GloryB,
    int RatingABefore,
    int RatingBBefore,
    int? RatingAAfter,
    int? RatingBAfter,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt);

/// <summary>
/// Durable match history. <see cref="Begin"/>, <see cref="Append"/>, and <see cref="Complete"/>
/// only enqueue. A background loop writes them in batches so a match actor never waits on the database.
/// </summary>
public interface IMatchJournal
{
    void Begin(StoredMatch match);
    void Append(StoredEvent evt);
    void Complete(StoredResult result);
    Task FlushAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredEvent>> ReadAsync(string matchId, long afterSeq, CancellationToken cancellationToken);
    Task<ArchivedMatch?> FindAsync(string matchId, CancellationToken cancellationToken);
}

public sealed class DiscardingMatchJournal : IMatchJournal
{
    public void Begin(StoredMatch match) { }
    public void Append(StoredEvent evt) { }
    public void Complete(StoredResult result) { }
    public Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task<IReadOnlyList<StoredEvent>> ReadAsync(string matchId, long afterSeq, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StoredEvent>>(Array.Empty<StoredEvent>());
    public Task<ArchivedMatch?> FindAsync(string matchId, CancellationToken cancellationToken) =>
        Task.FromResult<ArchivedMatch?>(null);
}

public sealed class PostgresMatchJournal : IMatchJournal
{
    readonly IDbContextFactory<GodwovenDb> _factory;
    readonly ILogger<PostgresMatchJournal> _logger;
    readonly Channel<JournalOp> _inbox = Channel.CreateUnbounded<JournalOp>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });
    readonly CancellationTokenSource _stop = new();
    int _started;
    Task? _loop;

    public PostgresMatchJournal(IDbContextFactory<GodwovenDb> factory, ILogger<PostgresMatchJournal> logger)
    {
        _factory = factory;
        _logger = logger;
    }

    public void Begin(StoredMatch match) => Enqueue(new JournalOp { Opened = match });
    public void Append(StoredEvent evt) => Enqueue(new JournalOp { Event = evt });
    public void Complete(StoredResult result) => Enqueue(new JournalOp { Finished = result });

    public Task FlushAsync(CancellationToken cancellationToken)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Enqueue(new JournalOp { Barrier = done });
        return done.Task.WaitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StoredEvent>> ReadAsync(string matchId, long afterSeq, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var rows = await db.MatchEvents.AsNoTracking()
            .Where(row => row.MatchId == matchId && row.Seq > afterSeq)
            .OrderBy(row => row.Seq)
            .ToListAsync(cancellationToken);
        return rows.Select(row => new StoredEvent(row.MatchId, row.Seq, row.Type, row.PayloadJson, row.RecordedAt)).ToList();
    }

    public async Task<ArchivedMatch?> FindAsync(string matchId, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Matches.AsNoTracking().FirstOrDefaultAsync(item => item.Id == matchId, cancellationToken);
        return row == null ? null : ToArchived(row);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            _loop = Task.Run(() => RunAsync(_stop.Token));
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await FlushAsync(cancellationToken); }
        catch (Exception ex) { _logger.LogError(ex, "The final match-journal flush failed."); }
        _inbox.Writer.TryComplete();
        _stop.Cancel();
        if (_loop != null)
        {
            try { await _loop.WaitAsync(cancellationToken); }
            catch (OperationCanceledException) { }
        }
    }

    void Enqueue(JournalOp op)
    {
        if (!_inbox.Writer.TryWrite(op))
            op.Barrier?.TrySetException(new InvalidOperationException("The match journal is closed."));
    }

    async Task RunAsync(CancellationToken cancellationToken)
    {
        var batch = new List<JournalOp>(64);
        try
        {
            while (await _inbox.Reader.WaitToReadAsync(cancellationToken))
            {
                while (_inbox.Reader.TryRead(out var op))
                {
                    if (op.Barrier != null)
                    {
                        var fault = await CommitAsync(batch, cancellationToken);
                        batch.Clear();
                        if (fault == null) op.Barrier.TrySetResult();
                        else op.Barrier.TrySetException(fault);
                        continue;
                    }
                    batch.Add(op);
                    if (batch.Count >= 64)
                    {
                        await CommitAsync(batch, cancellationToken);
                        batch.Clear();
                    }
                }
                if (batch.Count > 0)
                {
                    await CommitAsync(batch, cancellationToken);
                    batch.Clear();
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    async Task<Exception?> CommitAsync(List<JournalOp> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0) return null;
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            foreach (var op in batch)
            {
                if (op.Opened != null) db.Matches.Add(ToRow(op.Opened));
                if (op.Event != null) db.MatchEvents.Add(ToRow(op.Event));
                if (op.Finished != null) await ApplyAsync(db, op.Finished, cancellationToken);
            }
            await db.SaveChangesAsync(cancellationToken);
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Match journal failed to persist {Count} items.", batch.Count);
            return ex;
        }
    }

    static async Task ApplyAsync(GodwovenDb db, StoredResult result, CancellationToken cancellationToken)
    {
        var row = db.Matches.Local.FirstOrDefault(item => item.Id == result.MatchId)
                  ?? await db.Matches.FirstOrDefaultAsync(item => item.Id == result.MatchId, cancellationToken);
        if (row == null) return;
        row.Outcome = result.Outcome;
        row.WinnerSeat = result.WinnerSeat;
        row.Reason = result.Reason;
        row.GloryA = result.GloryA;
        row.GloryB = result.GloryB;
        row.RatingAAfter = result.RatingAAfter;
        row.RatingBAfter = result.RatingBAfter;
        row.EndedAt = result.EndedAt;
    }

    static MatchRow ToRow(StoredMatch match) => new()
    {
        Id = match.Id,
        Mode = match.Mode,
        PlayerAId = match.PlayerAId,
        PlayerBId = match.PlayerBId,
        PlayerAName = match.PlayerAName,
        PlayerBName = match.PlayerBName,
        Catalog = match.Catalog,
        FactionA = match.FactionA,
        FactionB = match.FactionB,
        RatingABefore = match.RatingA,
        RatingBBefore = match.RatingB,
        StartedAt = match.StartedAt,
        Outcome = "ongoing",
        Reason = ""
    };

    static MatchEventRow ToRow(StoredEvent evt) => new()
    {
        MatchId = evt.MatchId,
        Seq = evt.Seq,
        Type = evt.Type,
        PayloadJson = string.IsNullOrWhiteSpace(evt.PayloadJson) ? "{}" : evt.PayloadJson,
        RecordedAt = evt.RecordedAt
    };

    static ArchivedMatch ToArchived(MatchRow row) => new(
        row.Id, row.Mode, row.Catalog, row.FactionA, row.FactionB, row.Outcome, row.WinnerSeat, row.Reason,
        row.GloryA, row.GloryB, row.RatingABefore, row.RatingBBefore, row.RatingAAfter, row.RatingBAfter,
        row.StartedAt, row.EndedAt);

    sealed class JournalOp
    {
        public StoredMatch? Opened { get; init; }
        public StoredEvent? Event { get; init; }
        public StoredResult? Finished { get; init; }
        public TaskCompletionSource? Barrier { get; init; }
    }
}
