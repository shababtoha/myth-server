using System.Text.Json;
using System.Threading.Channels;
using Godwoven.Persistence;
using Godwoven.Server.Rules;
using Yggdrasil.Protocol;
using Yggdrasil.Rules;

namespace Godwoven.Server.Matches;

public sealed class AttachResult
{
    public required string Seat { get; init; }
    public required long CurrentSeq { get; init; }
    public required MatchView Snapshot { get; init; }
    public required IReadOnlyList<Envelope> Events { get; init; }
}

/// <summary>
/// One match, one loop, one <see cref="GodwovenRulesSession"/>. Sockets and timers only enqueue work.
/// </summary>
public sealed class MatchActor
{
    readonly record struct Sub(string Seat, ChannelWriter<Envelope> Sink);

    abstract class LogItem
    {
        public long Seq;
        public required string Type;
    }

    sealed class PublicItem : LogItem
    {
        public required JsonElement Payload;
    }

    sealed class ViewItem : LogItem
    {
        public required RulesSnapshot Snapshot;
        public bool Started;
    }

    readonly Channel<Func<Task>> _inbox = Channel.CreateUnbounded<Func<Task>>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false
    });
    readonly GodwovenRulesSession _rules;
    readonly List<LogItem> _log = new();
    readonly Dictionary<string, Sub> _subs = new(StringComparer.Ordinal);
    readonly ILogger _logger;
    readonly IMatchJournal _journal;
    readonly TimeSpan _turnTimeout;
    readonly TimeSpan _mulliganTimeout;
    readonly TimeSpan _grace;
    readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    long _seq;
    bool _started;
    bool _finished;
    CancellationTokenSource? _clock;
    CancellationTokenSource? _graceA;
    CancellationTokenSource? _graceB;

    public MatchActor(
        string id,
        string mode,
        string playerA,
        string nameA,
        string playerB,
        string nameB,
        int seed,
        int roundLimit,
        TimeSpan turnTimeout,
        TimeSpan mulliganTimeout,
        TimeSpan grace,
        ILogger logger,
        IMatchJournal journal)
    {
        Id = id;
        Mode = mode;
        PlayerA = playerA;
        NameA = nameA;
        PlayerB = playerB;
        NameB = nameB;
        _turnTimeout = turnTimeout;
        _mulliganTimeout = mulliganTimeout;
        _grace = grace;
        _logger = logger;
        _journal = journal;
        _rules = GodwovenRulesSession.Open(seed, roundLimit);
    }

    public string Id { get; }
    public string Mode { get; }
    public string PlayerA { get; }
    public string NameA { get; }
    public string PlayerB { get; }
    public string NameB { get; }
    public bool Finished => _finished;
    public Task Ended => _ended.Task;
    public string Outcome { get; private set; } = "ongoing";
    public string? WinnerSeat { get; private set; }
    public string EndReason { get; private set; } = "";
    public int GloryA { get; private set; }
    public int GloryB { get; private set; }
    public string Catalog => _rules.Catalog;
    public string FactionA => _rules.FactionA;
    public string FactionB => _rules.FactionB;
    public Action<MatchActor>? OnFinished { get; set; }

    public string SeatOf(string playerId) =>
        playerId == PlayerA ? "a" : playerId == PlayerB ? "b" : throw new InvalidOperationException("Player is not in this match.");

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

    public Task SubscribeAsync(string playerId, ChannelWriter<Envelope> sink, CancellationToken ct) =>
        Enqueue(() =>
        {
            _subs[playerId] = new Sub(SeatOf(playerId), sink);
            CancelGrace(SeatOf(playerId));
        }, ct);

    public Task<AttachResult> AttachAsync(string playerId, long afterSeq, ChannelWriter<Envelope> sink, CancellationToken ct) =>
        Enqueue(() =>
        {
            var seat = SeatOf(playerId);
            var wasAway = !_subs.ContainsKey(playerId);
            _subs[playerId] = new Sub(seat, sink);
            CancelGrace(seat);
            var events = _log.Where(item => item.Seq > afterSeq).Select(item => Render(item, seat)).ToList();
            var snap = View(_rules.Snapshot(), seat);
            if (wasAway && !_finished)
            {
                Publish(new PublicItem
                {
                    Type = Msg.OpponentReconnected,
                    Payload = ProtocolJson.Element(new OpponentReconnectedPayload { Seat = seat, Name = NameOf(seat) })
                });
            }
            Nudge(seat, sink);
            return new AttachResult
            {
                Seat = seat,
                CurrentSeq = _seq,
                Snapshot = snap,
                Events = events
            };
        }, ct);

    public Task DetachAsync(string playerId, CancellationToken ct) =>
        Enqueue(() =>
        {
            if (!_subs.Remove(playerId) || _finished) return;
            var seat = SeatOf(playerId);
            Publish(new PublicItem
            {
                Type = Msg.OpponentDisconnected,
                Payload = ProtocolJson.Element(new OpponentDisconnectedPayload
                {
                    Seat = seat,
                    Name = NameOf(seat),
                    GraceSeconds = (int)_grace.TotalSeconds
                })
            });
            ArmGrace(seat);
        }, ct);

    public Task BroadcastAsync(Func<string, string, Envelope> perSeat, CancellationToken ct) =>
        Enqueue(() =>
        {
            foreach (var (playerId, sub) in _subs)
                sub.Sink.TryWrite(perSeat(playerId, sub.Seat));
        }, ct);

    public Task StartAsync(CancellationToken ct) =>
        Enqueue(() =>
        {
            if (_started) return;
            _started = true;
            var snap = _rules.Snapshot();
            Publish(new ViewItem { Type = Msg.MatchStarted, Snapshot = snap, Started = true });
            Publish(new ViewItem { Type = Msg.MatchState, Snapshot = snap, Started = false });
            Publish(new ViewItem { Type = Msg.MatchPrompt, Snapshot = snap, Started = false });
            Arm(snap);
            _logger.LogInformation("Match {MatchId} started {PlayerA} vs {PlayerB} mode {Mode} opening {Opening}",
                Id, PlayerA, PlayerB, Mode, snap.OpeningSeat);
        }, ct);

    public Task<RulesStep> CommandAsync(string playerId, string type, JsonElement? payload, CancellationToken ct) =>
        Enqueue(() =>
        {
            var seat = SeatOf(playerId);
            if (_finished) return RulesStep.Fail(Err.Phase, "The match is over.", _rules.Snapshot());
            var step = Dispatch(seat, type, payload);
            if (step.Ok) Commit(step);
            return step;
        }, ct);

    RulesStep Dispatch(string seat, string type, JsonElement? payload) => type switch
    {
        Msg.MatchMulligan => _rules.Mulligan(seat, Body<MulliganPayload>(payload)?.CardIds ?? Array.Empty<string>()),
        Msg.MatchPlay => Play(seat, Body<PlayPayload>(payload)),
        Msg.MatchTarget => _rules.Target(seat, Body<TargetPayload>(payload)?.UnitId ?? 0),
        Msg.MatchFinish => _rules.Finish(seat),
        Msg.MatchMove => _rules.Move(seat, Body<MovePayload>(payload)?.Retreat ?? false),
        Msg.MatchResurrect => Resurrect(seat, Body<ResurrectPayload>(payload)),
        Msg.MatchForecast => Forecast(seat, Body<ForecastPayload>(payload)),
        Msg.MatchLane => _rules.Lane(seat, Body<LanePayload>(payload)?.EngineLane ?? -1),
        Msg.MatchDiscard => _rules.Discard(seat, Body<DiscardPayload>(payload)?.Index ?? 0),
        Msg.MatchSkip => _rules.Skip(seat),
        Msg.MatchPass => _rules.Pass(seat),
        Msg.MatchForfeit => _rules.Forfeit(seat, "forfeit"),
        Msg.MatchConcede => _rules.Forfeit(seat, "concede"),
        Msg.MatchLeave => _rules.Forfeit(seat, "leave"),
        _ => RulesStep.Fail(Err.UnknownType, "This match does not understand " + type + ".", _rules.Snapshot())
    };

    static T? Body<T>(JsonElement? payload) where T : class
    {
        if (payload is not { } element) return null;
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return ProtocolJson.Read<T>(element);
    }

    RulesStep Play(string seat, PlayPayload? play) =>
        _rules.Play(seat, play?.CardId ?? "", play?.Lane ?? "", play?.Index ?? 0);

    RulesStep Resurrect(string seat, ResurrectPayload? play) =>
        _rules.Resurrect(seat, play?.UnitId ?? 0, play?.Lane ?? "", play?.Index ?? 0);

    RulesStep Forecast(string seat, ForecastPayload? play) =>
        _rules.Forecast(seat, play?.Index ?? 0, play?.Bottom ?? false);

    void Commit(RulesStep step)
    {
        foreach (var fact in step.Facts) PublishFact(fact);
        Publish(new ViewItem { Type = Msg.MatchState, Snapshot = step.Snapshot, Started = false });
        if (!step.Snapshot.GameOver)
            Publish(new ViewItem { Type = Msg.MatchPrompt, Snapshot = step.Snapshot, Started = false });
        if (step.Snapshot.GameOver && !_finished)
        {
            _finished = true;
            Outcome = step.Snapshot.Outcome;
            WinnerSeat = step.Snapshot.WinnerSeat;
            EndReason = step.Snapshot.Reason;
            GloryA = step.Snapshot.GloryA;
            GloryB = step.Snapshot.GloryB;
            _clock?.Cancel();
            _graceA?.Cancel();
            _graceB?.Cancel();
            _ended.TrySetResult();
            _logger.LogInformation("Match {MatchId} over outcome {Outcome} reason {Reason}", Id, step.Snapshot.Outcome, step.Snapshot.Reason);
            OnFinished?.Invoke(this);
        }
        Arm(step.Snapshot);
    }

    void PublishFact(RulesFact fact)
    {
        switch (fact)
        {
            case MulliganResolved m:
                PublishPublic(Msg.MulliganResolved, new MulliganResolvedPayload { Seat = m.Seat, Name = NameOf(m.Seat), Swapped = m.Swapped });
                break;
            case TurnStarted t:
                PublishPublic(Msg.TurnStarted, new TurnPayload { Seat = t.Seat, Name = NameOf(t.Seat), Round = t.Round });
                break;
            case TurnEnded t:
                PublishPublic(Msg.TurnEnded, new TurnPayload { Seat = t.Seat, Name = NameOf(t.Seat), Reason = t.Reason });
                break;
            case CardPlayed c:
                PublishPublic(Msg.CardPlayed, new CardPlayedPayload
                {
                    Seat = c.Seat,
                    PlayerName = NameOf(c.Seat),
                    CardId = c.CardId,
                    Name = c.Name,
                    Tier = c.Tier,
                    Lane = c.Lane,
                    Slot = c.Slot,
                    UnitId = c.UnitId,
                    Energy = c.Energy,
                    Power = c.Power,
                    Mode = c.Mode
                });
                break;
            case UnitMoved m:
                PublishPublic(Msg.UnitMoved, new UnitMovedPayload
                {
                    UnitId = m.UnitId,
                    CardId = m.CardId,
                    FromLane = m.FromLane,
                    FromSlot = m.FromSlot,
                    ToLane = m.ToLane,
                    ToSlot = m.ToSlot
                });
                break;
            case CombatResolved c:
                PublishPublic(Msg.CombatResolved, new CombatResolvedPayload
                {
                    UnitId = c.UnitId,
                    CardId = c.CardId,
                    Damage = c.Damage,
                    Defeated = c.Defeated,
                    RemainingPower = c.RemainingPower
                });
                break;
            case AbilityTriggered a:
                PublishPublic(Msg.AbilityTriggered, new AbilityTriggeredPayload
                {
                    Seat = a.Seat,
                    Name = NameOf(a.Seat),
                    CardId = a.CardId,
                    Ability = a.Ability,
                    Detail = a.Detail
                });
                break;
            case RoundAdvanced r:
                PublishPublic(Msg.RoundAdvanced, new RoundAdvancedPayload
                {
                    FromRound = r.FromRound,
                    ToRound = r.ToRound,
                    GloryA = r.GloryA,
                    GloryB = r.GloryB,
                    MatchEnded = r.MatchEnded
                });
                break;
            case GameOverFact g:
                PublishPublic(Msg.GameOver, new GameOverPayload
                {
                    Outcome = g.Outcome,
                    WinnerSeat = g.WinnerSeat,
                    WinnerName = g.WinnerSeat == "a" ? NameA : g.WinnerSeat == "b" ? NameB : null,
                    Reason = g.Reason,
                    GloryA = g.GloryA,
                    GloryB = g.GloryB,
                    NameA = NameA,
                    NameB = NameB
                });
                break;
        }
    }

    void PublishPublic<T>(string type, T payload) =>
        Publish(new PublicItem { Type = type, Payload = ProtocolJson.Element(payload) });

    void Publish(LogItem item)
    {
        item.Seq = ++_seq;
        _log.Add(item);
        if (item is PublicItem pub)
            _journal.Append(new StoredEvent(Id, item.Seq, pub.Type, pub.Payload.GetRawText(), DateTimeOffset.UtcNow));
        else if (item is ViewItem { Started: true })
            _journal.Append(new StoredEvent(Id, item.Seq, Msg.MatchStarted, OpeningAudit(), DateTimeOffset.UtcNow));
        foreach (var (_, sub) in _subs)
            sub.Sink.TryWrite(Render(item, sub.Seat));
    }

    void Nudge(string seat, ChannelWriter<Envelope> sink)
    {
        var snap = _rules.Snapshot();
        if (snap.GameOver) return;
        var waiting = snap.Phase == "mulligan"
            ? (seat == "a" ? snap.AwaitingMulliganA : snap.AwaitingMulliganB)
            : snap.PromptSeat == seat;
        if (!waiting) return;
        sink.TryWrite(Render(new ViewItem { Seq = _seq, Type = Msg.MatchPrompt, Snapshot = snap, Started = false }, seat));
    }

    Envelope Render(LogItem item, string seat)
    {
        if (item is PublicItem pub)
        {
            return new Envelope
            {
                V = Yggdrasil.Protocol.Protocol.Version,
                Kind = Kind.Event,
                Type = item.Type,
                Seq = item.Seq,
                MatchId = Id,
                Payload = pub.Payload.Clone()
            };
        }
        if (item is ViewItem view && view.Started)
            return Envelope.Event(item.Type, Started(view.Snapshot, seat), item.Seq, Id);
        if (item is ViewItem state)
            return Envelope.Event(item.Type, View(state.Snapshot, seat), item.Seq, Id);
        return Envelope.Event(item.Type, new EmptyPayload(), item.Seq, Id);
    }

    MatchStartedPayload Started(RulesSnapshot snap, string seat)
    {
        var view = View(snap, seat);
        var checkpoints = new List<int>();
        foreach (var point in BattleLayout.Checkpoints)
            if (point <= snap.RoundLimit) checkpoints.Add(point);
        return new MatchStartedPayload
        {
            Catalog = _rules.Catalog,
            YourFaction = seat == "a" ? _rules.FactionA : _rules.FactionB,
            OpponentFaction = seat == "a" ? _rules.FactionB : _rules.FactionA,
            Mode = Mode,
            SlotsPerLane = 4,
            Lanes = new[]
            {
                new LaneInfo { Id = "defense", EngineLane = 0 },
                new LaneInfo { Id = "offense", EngineLane = 1 }
            },
            Checkpoints = checkpoints.ToArray(),
            Seats = new Dictionary<string, PlayerRef>
            {
                ["a"] = Person(PlayerA, NameA),
                ["b"] = Person(PlayerB, NameB)
            },
            YourSeat = view.YourSeat,
            Phase = view.Phase,
            AwaitingYou = view.AwaitingYou,
            PromptSeat = view.PromptSeat,
            OpeningSeat = view.OpeningSeat,
            Round = view.Round,
            RoundLimit = view.RoundLimit,
            YourEnergy = view.YourEnergy,
            OpponentEnergy = view.OpponentEnergy,
            YourGlory = view.YourGlory,
            OpponentGlory = view.OpponentGlory,
            YourName = view.YourName,
            OpponentName = view.OpponentName,
            YourHand = view.YourHand,
            OpponentHandCount = view.OpponentHandCount,
            Units = view.Units,
            LegalTargets = view.LegalTargets,
            LaneEffects = view.LaneEffects,
            BanishedUnitIds = view.BanishedUnitIds,
            CanPass = view.CanPass,
            CanFinish = view.CanFinish,
            CanSkip = view.CanSkip,
            ForecastChoices = view.ForecastChoices,
            GameOver = view.GameOver,
            Outcome = view.Outcome,
            WinnerSeat = view.WinnerSeat,
            Reason = view.Reason,
            Message = view.Message
        };
    }

    string OpeningAudit() =>
        JsonSerializer.Serialize(new
        {
            catalog = _rules.Catalog,
            factionA = _rules.FactionA,
            factionB = _rules.FactionB,
            mode = Mode,
            openingSeat = _rules.OpeningSeat,
            playerA = new { playerId = PlayerA, displayName = NameA, name = NameA },
            playerB = new { playerId = PlayerB, displayName = NameB, name = NameB }
        });

    string NameOf(string seat) => seat == "a" ? NameA : NameB;

    static PlayerRef Person(string playerId, string name) =>
        new() { PlayerId = playerId, DisplayName = name, Name = name };

    MatchView View(RulesSnapshot snap, string seat)
    {
        var youA = seat == "a";
        var hand = youA ? snap.HandA : snap.HandB;
        var opponentCount = youA ? snap.HandB.Count : snap.HandA.Count;
        var awaiting = snap.Phase == "mulligan"
            ? (youA ? snap.AwaitingMulliganA : snap.AwaitingMulliganB)
            : snap.PromptSeat == seat;
        return new MatchView
        {
            YourSeat = seat,
            Phase = snap.Phase,
            AwaitingYou = awaiting,
            PromptSeat = snap.PromptSeat,
            OpeningSeat = snap.OpeningSeat,
            Round = snap.Round,
            RoundLimit = snap.RoundLimit,
            YourEnergy = youA ? snap.EnergyA : snap.EnergyB,
            OpponentEnergy = youA ? snap.EnergyB : snap.EnergyA,
            YourGlory = youA ? snap.GloryA : snap.GloryB,
            OpponentGlory = youA ? snap.GloryB : snap.GloryA,
            YourName = youA ? NameA : NameB,
            OpponentName = youA ? NameB : NameA,
            YourHand = Cards(hand),
            OpponentHandCount = opponentCount,
            Units = snap.Units.Select(unit => new Yggdrasil.Protocol.UnitView
            {
                UnitId = unit.UnitId,
                CardId = unit.CardId,
                Name = unit.Name,
                Owner = unit.Owner,
                Yours = unit.Owner == seat,
                Lane = unit.Lane,
                Slot = unit.Slot,
                Order = unit.Order,
                Power = unit.Power,
                MaxPower = unit.MaxPower,
                ClassTag = unit.ClassTag,
                Tier = unit.Tier,
                Ward = unit.Ward,
                Armor = unit.Armor,
                Shield = unit.Shield,
                FireImmune = unit.FireImmune,
                HalvePhysical = unit.HalvePhysical,
                HalveAllDamage = unit.HalveAllDamage,
                InterceptArmed = unit.InterceptArmed,
                HunterMasterId = unit.HunterMasterId
            }).ToArray(),
            LegalTargets = snap.LegalTargets.ToArray(),
            LaneEffects = LaneEffectsFor(snap, seat),
            BanishedUnitIds = snap.BanishedUnitIds.ToArray(),
            CanPass = awaiting && snap.CanPass,
            CanFinish = awaiting && snap.CanFinish,
            CanSkip = awaiting && snap.CanSkip,
            ForecastChoices = snap.ForecastChoices,
            GameOver = snap.GameOver,
            Outcome = snap.Outcome,
            WinnerSeat = snap.WinnerSeat,
            Reason = snap.Reason,
            Message = snap.Message
        };
    }

    static LaneEffectView[] LaneEffectsFor(RulesSnapshot snap, string seat)
    {
        var effects = new List<LaneEffectView>();
        foreach (var effect in snap.LaneEffects)
        {
            effects.Add(new LaneEffectView
            {
                EngineLane = effect.EngineLane,
                Kind = effect.Kind,
                Remaining = effect.Remaining,
                ExpiresAfterRound = effect.ExpiresAfterRound
            });
        }
        foreach (var flood in snap.Floods)
        {
            effects.Add(new LaneEffectView
            {
                EngineLane = flood.EngineLane,
                Kind = flood.VictimSeat == seat ? "floodPlayer" : "floodOpponent",
                Remaining = flood.Remaining
            });
        }
        return effects.ToArray();
    }

    static HandCard[] Cards(IReadOnlyList<CardFace> cards) => cards.Select(card => new HandCard
    {
        CardId = card.CardId,
        Name = card.Name,
        Faction = card.Faction,
        ClassTag = card.ClassTag,
        Tier = card.Tier,
        Energy = card.Energy,
        Power = card.Power,
        Offense = card.Offense,
        Defense = card.Defense,
        OffenseLegal = card.OffenseLegal,
        DefenseLegal = card.DefenseLegal
    }).ToArray();

    void Arm(RulesSnapshot snap)
    {
        _clock?.Cancel();
        _clock = null;
        if (snap.GameOver || _finished) return;
        string? seat;
        TimeSpan delay;
        if (snap.Phase == "mulligan")
        {
            seat = snap.AwaitingMulliganA ? "a" : snap.AwaitingMulliganB ? "b" : null;
            delay = _mulliganTimeout;
        }
        else
        {
            seat = snap.PromptSeat;
            delay = _turnTimeout;
        }
        if (seat == null || delay <= TimeSpan.Zero) return;
        var cts = new CancellationTokenSource();
        _clock = cts;
        var token = cts.Token;
        var captured = seat;
        var mulligan = snap.Phase == "mulligan";
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(delay, token); }
            catch (OperationCanceledException) { return; }
            try
            {
                await _inbox.Writer.WriteAsync(() =>
                {
                    if (_finished || token.IsCancellationRequested) return Task.CompletedTask;
                    var step = _rules.Timeout(captured);
                    if (mulligan)
                    {
                        var other = captured == "a" ? "b" : "a";
                        if (step.Ok && !step.Snapshot.GameOver && step.Snapshot.Phase == "mulligan")
                        {
                            Commit(step);
                            step = _rules.Timeout(other);
                        }
                    }
                    if (step.Ok) Commit(step);
                    return Task.CompletedTask;
                }, CancellationToken.None);
            }
            catch (ChannelClosedException) { }
        });
    }

    void ArmGrace(string seat)
    {
        if (_grace <= TimeSpan.Zero || _finished)
        {
            if (_grace <= TimeSpan.Zero) Commit(_rules.Forfeit(seat, "disconnect"));
            return;
        }
        var cts = new CancellationTokenSource();
        if (seat == "a") { _graceA?.Cancel(); _graceA = cts; }
        else { _graceB?.Cancel(); _graceB = cts; }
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
                    var playerId = seat == "a" ? PlayerA : PlayerB;
                    if (_subs.ContainsKey(playerId)) return Task.CompletedTask;
                    Commit(_rules.Forfeit(seat, "disconnect"));
                    return Task.CompletedTask;
                }, CancellationToken.None);
            }
            catch (ChannelClosedException) { }
        });
    }

    void CancelGrace(string seat)
    {
        if (seat == "a") { _graceA?.Cancel(); _graceA = null; }
        else { _graceB?.Cancel(); _graceB = null; }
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
