using System.Text.Json;
using System.Threading.Channels;
using Godwoven.Persistence;
using Yggdrasil.Protocol;
using Yggdrasil.Rules.Mythic;

namespace Godwoven.Server.Matches;

public sealed class AttachResult
{
    public required string Seat { get; init; }
    public required int SeatIndex { get; init; }
    public required long CurrentSeq { get; init; }
    public required V3MatchInfo Info { get; init; }
    public required V3StateView State { get; init; }
    public required V3ClockPayload Clock { get; init; }
    public required IReadOnlyList<Envelope> Events { get; init; }
}

/// <summary>The outcome of one match command, for the coordinator's result or error envelope.</summary>
public sealed record MatchReply(bool Ok, string Code = "", string Message = "")
{
    public static readonly MatchReply Accepted = new(true);
    public static MatchReply Fail(string code, string message) => new(false, code, message);
}

/// <summary>
/// One side of a match: a person, or the random AI. Setup is the checked engine seat (patrons, deck and
/// Divine Favour Gods), always built by DeckService.TrySeat, never taken from a client as it is.
/// DeckId names the saved deck it came from, if any.
/// </summary>
public sealed record MatchSeat(string PlayerId, string Name, string Faction, bool IsAi, MythicSeatSetup Setup, bool AutoPicked = false, string? DeckId = null)
{
    public IReadOnlyList<string> Patrons => Setup.Gods;
}

/// <summary>
/// One v0.3 match (<see cref="MythicMatch"/>), one loop. Sockets and timers only enqueue work, so the
/// engine is only ever touched from this actor. Seat "a" is engine seat 0 and seat "b" is seat 1.
/// </summary>
public sealed class MatchActor
{
    readonly record struct Sub(int Seat, ChannelWriter<Envelope> Sink);

    /// <summary>A sequenced log line. Payloads are rendered at publish time, once per seat.</summary>
    sealed class LogItem
    {
        public long Seq;
        public required string Type;
        public required JsonElement[] PerSeat;
    }

    /// <summary>The rules a match runs on. Matches are never carried over a restart, so a new id only marks history rows.</summary>
    public const string CatalogId = "mythic-v0.3-gods";

    readonly Channel<Func<Task>> _inbox = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });
    readonly MythicMatch _match;
    readonly MythicSetup _setup;
    readonly MatchSeat[] _seats;
    readonly MythicRandomAI? _ai;
    readonly List<LogItem> _log = new();
    readonly Dictionary<string, Sub> _subs = new(StringComparer.Ordinal);
    readonly ILogger _logger;
    readonly IMatchJournal _journal;
    readonly TimeSpan _playTimeout;
    readonly TimeSpan _aiDelay;
    readonly TimeSpan _grace;
    readonly TimeSpan _turnGrace;
    readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    long _seq;
    bool _started;
    bool _finished;
    CancellationTokenSource? _clock;
    V3ClockPayload _clockView = new();
    readonly CancellationTokenSource?[] _graceTimers = new CancellationTokenSource?[2];

    public MatchActor(
        string id,
        string mode,
        MatchSeat seatA,
        MatchSeat seatB,
        int seed,
        TimeSpan playTimeout,
        TimeSpan aiDelay,
        TimeSpan grace,
        ILogger logger,
        IMatchJournal journal,
        TimeSpan turnGrace = default)
    {
        Id = id;
        Mode = mode;
        _seats = new[] { seatA, seatB };
        _playTimeout = playTimeout;
        _aiDelay = aiDelay;
        _grace = grace;
        _turnGrace = turnGrace < TimeSpan.Zero ? TimeSpan.Zero : turnGrace;
        _logger = logger;
        _journal = journal;
        _setup = new MythicSetup
        {
            Seed = seed,
            Seats = new[] { SeatSetup(seatA), SeatSetup(seatB) }
        };
        var invalid = MythicMatch.Validate(_setup);
        if (invalid != null) throw new InvalidOperationException("Match setup is invalid: " + invalid);
        _match = new MythicMatch(_setup);
        if (seatA.IsAi || seatB.IsAi) _ai = new MythicRandomAI(unchecked(seed * 31 + 7));
    }

    static MythicSeatSetup SeatSetup(MatchSeat seat) => new()
    {
        Name = seat.Name,
        Deck = seat.Setup.Deck.ToList(),
        Gods = seat.Setup.Gods.ToList(),
        DeckGods = seat.Setup.DeckGods?.ToList()
    };

    public string Id { get; }
    public string Mode { get; }
    public string PlayerA => _seats[0].PlayerId;
    public string NameA => _seats[0].Name;
    public string PlayerB => _seats[1].PlayerId;
    public string NameB => _seats[1].Name;
    public bool VsAi => _seats[0].IsAi || _seats[1].IsAi;
    public bool Finished => _finished;
    public Task Ended => _ended.Task;
    public string Outcome { get; private set; } = "ongoing";
    public string? WinnerSeat { get; private set; }
    public string EndReason { get; private set; } = "";
    public int GloryA { get; private set; }
    public int GloryB { get; private set; }
    public string Catalog => CatalogId;
    public string FactionA => _seats[0].Faction;
    public string FactionB => _seats[1].Faction;
    public Action<MatchActor>? OnFinished { get; set; }

    public string SeatOf(string playerId) => V3Wire.SeatName(IndexOf(playerId));

    int IndexOf(string playerId) =>
        playerId == PlayerA ? 0 : playerId == PlayerB ? 1 : throw new InvalidOperationException("Player is not in this match.");

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _inbox.Reader.WaitToReadAsync(cancellationToken))
            {
                while (_inbox.Reader.TryRead(out var work))
                {
                    try { await work(); }
                    catch (Exception ex) { _logger.LogError(ex, "Match {MatchId} work item failed", Id); }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _clock?.Cancel();
        }
    }

    /// <summary>Starts sending this player's events to a socket. After the start, it also sends the current state.</summary>
    public Task SubscribeAsync(string playerId, ChannelWriter<Envelope> sink, CancellationToken ct) =>
        Enqueue(() =>
        {
            var seat = IndexOf(playerId);
            var wasAway = !_subs.ContainsKey(playerId);
            _subs[playerId] = new Sub(seat, sink);
            CancelGrace(seat);
            if (!_started) return;
            sink.TryWrite(V3Wire.Event(Msg.V3State, ProtocolJson.Element(MythicProtocol.State(_match, seat)), _seq, Id));
            sink.TryWrite(V3Wire.Event(V3Msg.Clock, V3Wire.Element(_clockView), null, Id));
            if (wasAway) AnnounceReconnect(seat);
        }, ct);

    public Task<AttachResult> AttachAsync(string playerId, long afterSeq, ChannelWriter<Envelope> sink, CancellationToken ct) =>
        Enqueue(() =>
        {
            var seat = IndexOf(playerId);
            var wasAway = !_subs.ContainsKey(playerId);
            _subs[playerId] = new Sub(seat, sink);
            CancelGrace(seat);
            var events = _log.Where(item => item.Seq > afterSeq).Select(item => Render(item, seat)).ToList();
            var state = MythicProtocol.State(_match, seat);
            if (wasAway) AnnounceReconnect(seat);
            sink.TryWrite(V3Wire.Event(Msg.V3State, ProtocolJson.Element(state), _seq, Id));
            return new AttachResult
            {
                Seat = V3Wire.SeatName(seat),
                SeatIndex = seat,
                CurrentSeq = _seq,
                Info = Info(seat),
                State = state,
                Clock = _clockView,
                Events = events
            };
        }, ct);

    void AnnounceReconnect(int seat)
    {
        if (_finished) return;
        PublishPublic(Msg.OpponentReconnected, new OpponentReconnectedPayload { Seat = V3Wire.SeatName(seat), Name = _seats[seat].Name });
    }

    public Task DetachAsync(string playerId, CancellationToken ct) =>
        Enqueue(() =>
        {
            if (!_subs.Remove(playerId) || _finished) return;
            var seat = IndexOf(playerId);
            PublishPublic(Msg.OpponentDisconnected, new OpponentDisconnectedPayload
            {
                Seat = V3Wire.SeatName(seat),
                Name = _seats[seat].Name,
                GraceSeconds = (int)_grace.TotalSeconds
            });
            ArmGrace(seat);
        }, ct);

    /// <summary>Marks a seat that never connected to this match as away, so the disconnect grace applies to it.</summary>
    public Task AwayAsync(string playerId, CancellationToken ct) =>
        Enqueue(() =>
        {
            if (_finished || _subs.ContainsKey(playerId)) return;
            var seat = IndexOf(playerId);
            PublishPublic(Msg.OpponentDisconnected, new OpponentDisconnectedPayload
            {
                Seat = V3Wire.SeatName(seat),
                Name = _seats[seat].Name,
                GraceSeconds = (int)_grace.TotalSeconds
            });
            ArmGrace(seat);
        }, ct);

    public Task BroadcastAsync(Func<string, string, Envelope> perSeat, CancellationToken ct) =>
        Enqueue(() =>
        {
            foreach (var (playerId, sub) in _subs)
                sub.Sink.TryWrite(perSeat(playerId, V3Wire.SeatName(sub.Seat)));
        }, ct);

    public Task StartAsync(CancellationToken ct) =>
        Enqueue(() =>
        {
            if (_started) return;
            _started = true;
            Publish(V3Msg.Started, seat => V3Wire.Element(Info(seat)));
            _journal.Append(new StoredEvent(Id, _seq, V3Msg.Started, OpeningAudit(), DateTimeOffset.UtcNow));
            Publish(Msg.V3State, seat => ProtocolJson.Element(MythicProtocol.State(_match, seat)));
            _logger.LogInformation("Match {MatchId} started {PlayerA} ({FactionA}) vs {PlayerB} ({FactionB}) mode {Mode} opener {Opener}",
                Id, PlayerA, FactionA, PlayerB, FactionB, Mode, _match.Opener);
            Arm();
        }, ct);

    /// <summary>Ends the match with no winner because the server is going down. Nothing is replayed after a restart.</summary>
    public Task EndForShutdownAsync(CancellationToken ct) => Enqueue(() => Finish(-1, ServerRestart), ct);

    public const string ServerRestart = "server_restart";

    public Task<MatchReply> CommandAsync(string playerId, string type, JsonElement? payload, CancellationToken ct) =>
        Enqueue(() =>
        {
            var seat = IndexOf(playerId);
            if (_finished) return MatchReply.Fail(Err.Phase, "The match is over.");
            switch (type)
            {
                case Msg.MatchForfeit:
                    Finish(1 - seat, "forfeit");
                    return MatchReply.Accepted;
                case Msg.MatchConcede:
                    Finish(1 - seat, "concede");
                    return MatchReply.Accepted;
                case Msg.MatchLeave:
                    Finish(1 - seat, "leave");
                    return MatchReply.Accepted;
            }
            MythicAction? action;
            switch (type)
            {
                case Msg.V3Play:
                    var play = Body<V3PlayPayload>(payload);
                    if (play == null) return MatchReply.Fail(Err.Payload, "match.v3.play needs cardInstanceId, lane and stance.");
                    if (play.Stance is not (null or "Offense" or "Defense"))
                        return MatchReply.Fail(Err.Payload, "Stance must be Offense or Defense.");
                    action = MythicProtocol.Play(seat, play);
                    break;
                case Msg.V3Choose:
                    action = MythicProtocol.Choose(seat, Body<V3ChoosePayload>(payload) ?? new V3ChoosePayload());
                    break;
                case Msg.V3Pass:
                    action = MythicProtocol.Pass(seat);
                    break;
                default:
                    return MatchReply.Fail(Err.UnknownType, "This match does not understand " + type + ". Send match.v3.play, match.v3.choose or match.v3.pass.");
            }
            if (_match.SeatToAct != seat) return MatchReply.Fail(Err.NotYourTurn, "It is not your turn.");
            var result = _match.Apply(action);
            if (!result.Ok) return MatchReply.Fail(Err.Illegal, result.Error ?? "That input is not legal now.");
            Commit(action, result);
            return MatchReply.Accepted;
        }, ct);

    static T? Body<T>(JsonElement? payload) where T : class
    {
        if (payload is not { } element) return null;
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        try { return ProtocolJson.Read<T>(element); }
        catch (JsonException) { return null; }
    }

    /// <summary>Publishes an accepted input to both seats, then ends the match or re-arms the clock.</summary>
    void Commit(MythicAction action, MythicResult result)
    {
        Publish(Msg.V3Resolved, seat => ProtocolJson.Element(MythicProtocol.Resolved(_match, result, seat)));
        _journal.Append(new StoredEvent(Id, _seq, Msg.V3Resolved, Audit(action, result), DateTimeOffset.UtcNow));
        if (_match.Over)
        {
            Finish(_match.Winner, "rounds");
            return;
        }
        Arm();
    }

    void Finish(int winner, string reason)
    {
        if (_finished) return;
        _finished = true;
        Outcome = winner < 0 ? "draw" : V3Wire.SeatName(winner);
        WinnerSeat = winner < 0 ? null : V3Wire.SeatName(winner);
        EndReason = reason;
        GloryA = _match.Seats[0].RoundWins;
        GloryB = _match.Seats[1].RoundWins;
        _clock?.Cancel();
        _clockView = new V3ClockPayload { ActionIndex = _match.Actions.Count };
        CancelGrace(0);
        CancelGrace(1);
        PublishPublic(Msg.GameOver, new GameOverPayload
        {
            Outcome = Outcome,
            WinnerSeat = WinnerSeat,
            WinnerName = winner < 0 ? null : _seats[winner].Name,
            Reason = reason,
            GloryA = GloryA,
            GloryB = GloryB,
            NameA = NameA,
            NameB = NameB
        });
        _ended.TrySetResult();
        _logger.LogInformation("Match {MatchId} over outcome {Outcome} reason {Reason} after {Actions} inputs", Id, Outcome, reason, _match.Actions.Count);
        OnFinished?.Invoke(this);
    }

    void PublishPublic<T>(string type, T payload)
    {
        var element = ProtocolJson.Element(payload);
        Publish(type, _ => element);
        _journal.Append(new StoredEvent(Id, _seq, type, element.GetRawText(), DateTimeOffset.UtcNow));
    }

    void Publish(string type, Func<int, JsonElement> render)
    {
        var item = new LogItem { Seq = ++_seq, Type = type, PerSeat = new[] { render(0), render(1) } };
        _log.Add(item);
        foreach (var (_, sub) in _subs)
            sub.Sink.TryWrite(Render(item, sub.Seat));
    }

    Envelope Render(LogItem item, int seat) => V3Wire.Event(item.Type, item.PerSeat[seat].Clone(), item.Seq, Id);

    V3MatchInfo Info(int seat) => new()
    {
        MatchId = Id,
        Mode = Mode,
        Catalog = CatalogId,
        YourSeat = seat,
        PlaySeconds = (int)_playTimeout.TotalSeconds,
        Seats = _seats.Select((s, index) => new V3MatchSeat
        {
            Index = index,
            Seat = V3Wire.SeatName(index),
            PlayerId = s.PlayerId,
            Name = s.Name,
            Faction = s.Faction,
            Patrons = _setup.Seats[index].Gods.ToArray(),
            AutoPicked = s.AutoPicked,
            IsAi = s.IsAi
        }).ToArray()
    };

    string OpeningAudit() =>
        JsonSerializer.Serialize(new
        {
            catalog = CatalogId,
            mode = Mode,
            seed = _setup.Seed,
            opener = _match.Opener,
            seats = _seats.Select((s, index) => new
            {
                index,
                playerId = s.PlayerId,
                name = s.Name,
                faction = s.Faction,
                isAi = s.IsAi,
                patrons = _setup.Seats[index].Gods,
                autoPicked = s.AutoPicked,
                deckId = s.DeckId,
                deck = _setup.Seats[index].Deck,
                // The only Gods Divine Favour can give this seat. A replay needs this exact set.
                deckGods = _setup.Seats[index].DeckGods
            }),
            deckRules = DeckRulesAudit(_setup.DeckRules ?? MythicDeckRules.Default)
        });

    static object DeckRulesAudit(MythicDeckRules rules) => new
    {
        deckSize = rules.DeckSize,
        humanCopies = rules.HumanCopies,
        heroCopies = rules.HeroCopies,
        godCopies = rules.GodCopies,
        minGods = rules.MinGods,
        maxGods = rules.MaxGods,
        maxHeroes = rules.MaxHeroes,
        maxHumans = rules.MaxHumans,
        minMortals = rules.MinMortals,
        openingHand = rules.OpeningHand,
        cheapCardsInOpening = rules.CheapCardsInOpening,
        cheapCardCost = rules.CheapCardCost
    };

    /// <summary>
    /// The input and its public events, unfiltered: a Divine Favour shows the God drawn, which the other
    /// seat never sees. The journal is private and no endpoint serves it. With the opening audit, the
    /// match can be replayed.
    /// </summary>
    static string Audit(MythicAction action, MythicResult result) =>
        JsonSerializer.Serialize(new
        {
            action = new
            {
                kind = action.Kind.ToString(),
                seat = action.Seat,
                cardInstanceId = action.CardInstanceId,
                lane = action.Lane,
                stance = action.Stance.ToString(),
                picks = action.Picks
            },
            events = result.Events.Where(e => e.VisibleTo < 0).Select(e => ProtocolJson.Element(MythicProtocol.Event(e))).ToArray()
        });

    /// <summary>Starts the play clock for the seat to act, or the AI's think delay.</summary>
    void Arm()
    {
        _clock?.Cancel();
        _clock = null;
        if (_finished || _match.Over) return;
        var seat = _match.SeatToAct;
        var actionIndex = _match.Actions.Count;
        var ai = _seats[seat].IsAi && _ai != null;
        // The timeout fires a silent grace after the deadline clients are shown,
        // so an input sent right at 0 still counts.
        var delay = ai ? _aiDelay : _playTimeout + _turnGrace;
        var clocked = !ai && _playTimeout > TimeSpan.Zero;
        _clockView = new V3ClockPayload
        {
            SeatToAct = clocked ? seat : -1,
            Seconds = clocked ? (int)_playTimeout.TotalSeconds : 0,
            Deadline = clocked ? DateTimeOffset.UtcNow.Add(_playTimeout).ToString("O") : null,
            ActionIndex = actionIndex
        };
        var clockElement = V3Wire.Element(_clockView);
        foreach (var (_, sub) in _subs)
            sub.Sink.TryWrite(V3Wire.Event(V3Msg.Clock, clockElement, null, Id));
        if (!ai && !clocked) return;
        var cts = new CancellationTokenSource();
        _clock = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delay < TimeSpan.Zero ? TimeSpan.Zero : delay, token); }
            catch (OperationCanceledException) { return; }
            try
            {
                await _inbox.Writer.WriteAsync(() =>
                {
                    if (_finished || token.IsCancellationRequested) return Task.CompletedTask;
                    if (_match.Actions.Count != actionIndex || _match.SeatToAct != seat) return Task.CompletedTask;
                    var action = ai ? _ai!.NextAction(_match, seat) ?? MythicAction.TimeOut(seat) : MythicAction.TimeOut(seat);
                    var result = _match.Apply(action);
                    if (!result.Ok && ai)
                    {
                        _logger.LogWarning("Match {MatchId} AI input was refused ({Error}); timing the seat out", Id, result.Error);
                        action = MythicAction.TimeOut(seat);
                        result = _match.Apply(action);
                    }
                    if (result.Ok) Commit(action, result);
                    else _logger.LogError("Match {MatchId} could not time out seat {Seat}: {Error}", Id, seat, result.Error);
                    return Task.CompletedTask;
                }, CancellationToken.None);
            }
            catch (ChannelClosedException) { }
        });
    }

    void ArmGrace(int seat)
    {
        if (_finished) return;
        if (_grace <= TimeSpan.Zero)
        {
            Finish(1 - seat, "disconnect");
            return;
        }
        var cts = new CancellationTokenSource();
        _graceTimers[seat]?.Cancel();
        _graceTimers[seat] = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(_grace, token); }
            catch (OperationCanceledException) { return; }
            try
            {
                await _inbox.Writer.WriteAsync(() =>
                {
                    if (_finished || token.IsCancellationRequested) return Task.CompletedTask;
                    if (_subs.ContainsKey(_seats[seat].PlayerId)) return Task.CompletedTask;
                    Finish(1 - seat, "disconnect");
                    return Task.CompletedTask;
                }, CancellationToken.None);
            }
            catch (ChannelClosedException) { }
        });
    }

    void CancelGrace(int seat)
    {
        _graceTimers[seat]?.Cancel();
        _graceTimers[seat] = null;
    }

    async Task<T> Enqueue<T>(Func<T> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        await _inbox.Writer.WriteAsync(() =>
        {
            try { tcs.TrySetResult(work()); }
            catch (Exception ex) { tcs.TrySetException(ex); }
            return Task.CompletedTask;
        }, ct);
        return await tcs.Task.WaitAsync(ct);
    }

    Task Enqueue(Action work, CancellationToken ct) =>
        Enqueue(() => { work(); return true; }, ct);
}
