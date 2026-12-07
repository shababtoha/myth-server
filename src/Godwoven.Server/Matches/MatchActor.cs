using System.Threading.Channels;
using Godwoven.Persistence;
using Godwoven.Protocol;
using Godwoven.Server.Rules;
using System.Text.Json.Nodes;

namespace Godwoven.Server.Matches;

public sealed class AttachResult
{
    public required string Seat { get; init; }
    public required long CurrentSeq { get; init; }
    public required JsonNode Snapshot { get; init; }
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
        public required JsonNode Payload;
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
            var snap = WithNames(View(_rules.Snapshot(), seat), seat);
            if (wasAway && !_finished)
            {
                Publish(new PublicItem
                {
                    Type = Msg.OpponentReconnected,
                    Payload = new JsonObject { ["seat"] = seat, ["name"] = NameOf(seat) }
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
                Payload = new JsonObject
                {
                    ["seat"] = seat,
                    ["name"] = NameOf(seat),
                    ["graceSeconds"] = (int)_grace.TotalSeconds
                }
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

    public Task<RulesStep> CommandAsync(string playerId, string type, JsonNode? payload, CancellationToken ct) =>
        Enqueue(() =>
        {
            var seat = SeatOf(playerId);
            if (_finished) return RulesStep.Fail(Err.Phase, "The match is over.", _rules.Snapshot());
            var step = Dispatch(seat, type, payload);
            if (step.Ok) Commit(step);
            return step;
        }, ct);

    RulesStep Dispatch(string seat, string type, JsonNode? payload) => type switch
    {
        Msg.MatchMulligan => _rules.Mulligan(seat, JsonRead.Strings(payload, "cardIds")),
        Msg.MatchPlay => _rules.Play(seat, JsonRead.String(payload, "cardId") ?? "", JsonRead.String(payload, "lane") ?? "", JsonRead.Int(payload, "index")),
        Msg.MatchTarget => _rules.Target(seat, JsonRead.Int(payload, "unitId")),
        Msg.MatchFinish => _rules.Finish(seat),
        Msg.MatchMove => _rules.Move(seat, JsonRead.Bool(payload, "retreat")),
        Msg.MatchResurrect => _rules.Resurrect(seat, JsonRead.Int(payload, "unitId"), JsonRead.String(payload, "lane") ?? "", JsonRead.Int(payload, "index")),
        Msg.MatchForecast => _rules.Forecast(seat, JsonRead.Int(payload, "index"), JsonRead.Bool(payload, "bottom")),
        Msg.MatchDiscard => _rules.Discard(seat, JsonRead.Int(payload, "index")),
        Msg.MatchSkip => _rules.Skip(seat),
        Msg.MatchPass => _rules.Pass(seat),
        Msg.MatchForfeit => _rules.Forfeit(seat, "forfeit"),
        Msg.MatchConcede => _rules.Forfeit(seat, "concede"),
        Msg.MatchLeave => _rules.Forfeit(seat, "leave"),
        _ => RulesStep.Fail(Err.UnknownType, "This match does not understand " + type + ".", _rules.Snapshot())
    };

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
        JsonObject payload = fact switch
        {
            MulliganResolved m => new JsonObject { ["seat"] = m.Seat, ["swapped"] = m.Swapped },
            TurnStarted t => new JsonObject { ["seat"] = t.Seat, ["round"] = t.Round },
            TurnEnded t => new JsonObject { ["seat"] = t.Seat, ["reason"] = t.Reason },
            CardPlayed c => new JsonObject
            {
                ["seat"] = c.Seat, ["cardId"] = c.CardId, ["name"] = c.Name, ["tier"] = c.Tier,
                ["lane"] = c.Lane, ["slot"] = c.Slot, ["unitId"] = c.UnitId, ["energy"] = c.Energy,
                ["power"] = c.Power, ["mode"] = c.Mode
            },
            UnitMoved m => new JsonObject
            {
                ["unitId"] = m.UnitId, ["cardId"] = m.CardId, ["fromLane"] = m.FromLane, ["fromSlot"] = m.FromSlot,
                ["toLane"] = m.ToLane, ["toSlot"] = m.ToSlot
            },
            CombatResolved c => new JsonObject
            {
                ["unitId"] = c.UnitId, ["cardId"] = c.CardId, ["damage"] = c.Damage,
                ["defeated"] = c.Defeated, ["remainingPower"] = c.RemainingPower
            },
            AbilityTriggered a => new JsonObject { ["seat"] = a.Seat, ["cardId"] = a.CardId, ["ability"] = a.Ability, ["detail"] = a.Detail },
            RoundAdvanced r => new JsonObject
            {
                ["fromRound"] = r.FromRound, ["toRound"] = r.ToRound, ["gloryA"] = r.GloryA, ["gloryB"] = r.GloryB,
                ["matchEnded"] = r.MatchEnded
            },
            GameOverFact g => new JsonObject
            {
                ["outcome"] = g.Outcome,
                ["winnerSeat"] = g.WinnerSeat,
                ["winnerName"] = g.WinnerSeat == "a" ? NameA : g.WinnerSeat == "b" ? NameB : null,
                ["reason"] = g.Reason,
                ["gloryA"] = g.GloryA,
                ["gloryB"] = g.GloryB,
                ["nameA"] = NameA,
                ["nameB"] = NameB
            },
            _ => new JsonObject()
        };
        var seatName = JsonRead.String(payload, "seat");
        if (seatName is "a" or "b")
        {
            var playerName = NameOf(seatName);
            if (payload["name"] == null) payload["name"] = playerName;
            else payload["playerName"] = playerName;
        }
        var type = fact switch
        {
            MulliganResolved => Msg.MulliganResolved,
            TurnStarted => Msg.TurnStarted,
            TurnEnded => Msg.TurnEnded,
            CardPlayed => Msg.CardPlayed,
            UnitMoved => Msg.UnitMoved,
            CombatResolved => Msg.CombatResolved,
            AbilityTriggered => Msg.AbilityTriggered,
            RoundAdvanced => Msg.RoundAdvanced,
            GameOverFact => Msg.GameOver,
            _ => "match.note"
        };
        Publish(new PublicItem { Type = type, Payload = payload });
    }

    void Publish(LogItem item)
    {
        item.Seq = ++_seq;
        _log.Add(item);
        if (item is PublicItem pub)
            _journal.Append(new StoredEvent(Id, item.Seq, pub.Type, pub.Payload.ToJsonString(), DateTimeOffset.UtcNow));
        else if (item is ViewItem { Started: true })
            _journal.Append(new StoredEvent(Id, item.Seq, Msg.MatchStarted, OpeningAudit().ToJsonString(), DateTimeOffset.UtcNow));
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
        JsonNode payload = item switch
        {
            PublicItem pub => pub.Payload,
            ViewItem view => WithNames(view.Started ? Started(view.Snapshot, seat) : View(view.Snapshot, seat), seat),
            _ => new JsonObject()
        };
        return Envelope.Event(item.Type, payload?.DeepClone(), item.Seq, Id);
    }

    JsonObject Started(RulesSnapshot snap, string seat)
    {
        var view = View(snap, seat);
        view["catalog"] = _rules.Catalog;
        view["yourFaction"] = seat == "a" ? _rules.FactionA : _rules.FactionB;
        view["opponentFaction"] = seat == "a" ? _rules.FactionB : _rules.FactionA;
        view["mode"] = Mode;
        view["slotsPerLane"] = 4;
        var lanes = new JsonArray
        {
            new JsonObject { ["id"] = "defense", ["engineLane"] = 0 },
            new JsonObject { ["id"] = "offense", ["engineLane"] = 1 }
        };
        view["lanes"] = lanes;
        var checkpoints = new JsonArray();
        foreach (var point in Godwoven.BattleLayout.Checkpoints)
            if (point <= snap.RoundLimit) checkpoints.Add(point);
        view["checkpoints"] = checkpoints;
        view["seats"] = new JsonObject
        {
            ["a"] = new JsonObject { ["playerId"] = PlayerA, ["displayName"] = NameA, ["name"] = NameA },
            ["b"] = new JsonObject { ["playerId"] = PlayerB, ["displayName"] = NameB, ["name"] = NameB }
        };
        return view;
    }

    JsonObject OpeningAudit() => new()
    {
        ["catalog"] = _rules.Catalog,
        ["factionA"] = _rules.FactionA,
        ["factionB"] = _rules.FactionB,
        ["mode"] = Mode,
        ["openingSeat"] = _rules.OpeningSeat,
        ["playerA"] = new JsonObject { ["playerId"] = PlayerA, ["displayName"] = NameA, ["name"] = NameA },
        ["playerB"] = new JsonObject { ["playerId"] = PlayerB, ["displayName"] = NameB, ["name"] = NameB }
    };

    string NameOf(string seat) => seat == "a" ? NameA : NameB;

    JsonObject WithNames(JsonObject view, string seat)
    {
        var youA = seat == "a";
        view["yourName"] = youA ? NameA : NameB;
        view["opponentName"] = youA ? NameB : NameA;
        return view;
    }

    static JsonObject View(RulesSnapshot snap, string seat)
    {
        var youA = seat == "a";
        var hand = youA ? snap.HandA : snap.HandB;
        var opponentCount = youA ? snap.HandB.Count : snap.HandA.Count;
        var awaiting = snap.Phase == "mulligan"
            ? (youA ? snap.AwaitingMulliganA : snap.AwaitingMulliganB)
            : snap.PromptSeat == seat;
        var units = new JsonArray();
        foreach (var unit in snap.Units)
        {
            units.Add(new JsonObject
            {
                ["unitId"] = unit.UnitId,
                ["cardId"] = unit.CardId,
                ["name"] = unit.Name,
                ["owner"] = unit.Owner,
                ["yours"] = unit.Owner == seat,
                ["lane"] = unit.Lane,
                ["slot"] = unit.Slot,
                ["order"] = unit.Order,
                ["power"] = unit.Power,
                ["maxPower"] = unit.MaxPower,
                ["classTag"] = unit.ClassTag,
                ["tier"] = unit.Tier,
                ["ward"] = unit.Ward,
                ["armor"] = unit.Armor
            });
        }
        return new JsonObject
        {
            ["yourSeat"] = seat,
            ["phase"] = snap.Phase,
            ["awaitingYou"] = awaiting,
            ["promptSeat"] = snap.PromptSeat,
            ["openingSeat"] = snap.OpeningSeat,
            ["round"] = snap.Round,
            ["roundLimit"] = snap.RoundLimit,
            ["yourEnergy"] = youA ? snap.EnergyA : snap.EnergyB,
            ["opponentEnergy"] = youA ? snap.EnergyB : snap.EnergyA,
            ["yourGlory"] = youA ? snap.GloryA : snap.GloryB,
            ["opponentGlory"] = youA ? snap.GloryB : snap.GloryA,
            ["yourHand"] = Cards(hand),
            ["opponentHandCount"] = opponentCount,
            ["units"] = units,
            ["legalTargets"] = Ints(snap.LegalTargets),
            ["canPass"] = awaiting && snap.CanPass,
            ["canFinish"] = awaiting && snap.CanFinish,
            ["canSkip"] = awaiting && snap.CanSkip,
            ["forecastChoices"] = snap.ForecastChoices,
            ["gameOver"] = snap.GameOver,
            ["outcome"] = snap.Outcome,
            ["winnerSeat"] = snap.WinnerSeat,
            ["reason"] = snap.Reason,
            ["message"] = snap.Message
        };
    }

    static JsonArray Cards(IReadOnlyList<CardFace> cards)
    {
        var array = new JsonArray();
        foreach (var card in cards)
        {
            array.Add(new JsonObject
            {
                ["cardId"] = card.CardId,
                ["name"] = card.Name,
                ["faction"] = card.Faction,
                ["classTag"] = card.ClassTag,
                ["tier"] = card.Tier,
                ["energy"] = card.Energy,
                ["power"] = card.Power,
                ["offense"] = card.Offense,
                ["defense"] = card.Defense,
                ["offenseLegal"] = card.OffenseLegal,
                ["defenseLegal"] = card.DefenseLegal
            });
        }
        return array;
    }

    static JsonArray Ints(IReadOnlyList<int> values)
    {
        var array = new JsonArray();
        foreach (var value in values) array.Add(value);
        return array;
    }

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
