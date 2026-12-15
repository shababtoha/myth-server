using Yggdrasil.Catalog;
using Yggdrasil.Protocol;
using Yggdrasil.Rules;

namespace Godwoven.Server.Rules;

public sealed record CardFace(
    string CardId,
    string Name,
    string Faction,
    string ClassTag,
    string Tier,
    int Energy,
    int Power,
    string Offense,
    string Defense,
    bool OffenseLegal,
    bool DefenseLegal);

public sealed record UnitFace(
    int UnitId,
    string CardId,
    string Name,
    string Owner,
    string Lane,
    int Slot,
    int Order,
    int Power,
    int MaxPower,
    string ClassTag,
    string Tier,
    bool Ward,
    int Armor,
    bool Shield,
    bool FireImmune,
    bool HalvePhysical,
    bool HalveAllDamage,
    bool InterceptArmed,
    int? HunterMasterId);

public sealed record LaneFace(int EngineLane, string Kind, int Remaining, int ExpiresAfterRound);

/// <summary>
/// A flood hits the row of the seat that does not control it.
/// <see cref="VictimSeat"/> is that seat: engine player is <c>a</c>, engine opponent is <c>b</c>.
/// </summary>
public sealed record FloodFace(int EngineLane, string VictimSeat, int Remaining);

public sealed class RulesSnapshot
{
    public bool Opening { get; init; }
    public bool AwaitingMulliganA { get; init; }
    public bool AwaitingMulliganB { get; init; }
    public bool GameOver { get; init; }
    public string Outcome { get; init; } = "ongoing";
    public string? WinnerSeat { get; init; }
    public string Reason { get; init; } = "";
    public string Phase { get; init; } = "mulligan";
    public string? PromptSeat { get; init; }
    public string OpeningSeat { get; init; } = "a";
    public int Round { get; init; }
    public int RoundLimit { get; init; }
    public int EnergyA { get; init; }
    public int EnergyB { get; init; }
    public int GloryA { get; init; }
    public int GloryB { get; init; }
    public IReadOnlyList<CardFace> HandA { get; init; } = Array.Empty<CardFace>();
    public IReadOnlyList<CardFace> HandB { get; init; } = Array.Empty<CardFace>();
    public IReadOnlyList<UnitFace> Units { get; init; } = Array.Empty<UnitFace>();
    public IReadOnlyList<int> LegalTargets { get; init; } = Array.Empty<int>();
    public IReadOnlyList<LaneFace> LaneEffects { get; init; } = Array.Empty<LaneFace>();
    public IReadOnlyList<FloodFace> Floods { get; init; } = Array.Empty<FloodFace>();
    public IReadOnlyList<int> BanishedUnitIds { get; init; } = Array.Empty<int>();
    public bool CanPass { get; init; }
    public bool CanFinish { get; init; }
    public bool CanSkip { get; init; }
    public int ForecastChoices { get; init; }
    public string Message { get; init; } = "";
}

public abstract record RulesFact;
public sealed record MulliganResolved(string Seat, int Swapped) : RulesFact;
public sealed record TurnStarted(string Seat, int Round) : RulesFact;
public sealed record TurnEnded(string Seat, string Reason) : RulesFact;
public sealed record CardPlayed(string Seat, string CardId, string Name, string Tier, string Lane, int Slot, int UnitId, int Energy, int Power, string Mode) : RulesFact;
public sealed record UnitMoved(int UnitId, string CardId, string FromLane, int FromSlot, string ToLane, int ToSlot) : RulesFact;
public sealed record CombatResolved(int UnitId, string CardId, int Damage, bool Defeated, int RemainingPower) : RulesFact;
public sealed record AbilityTriggered(string Seat, string CardId, string Ability, string Detail) : RulesFact;
public sealed record RoundAdvanced(int FromRound, int ToRound, int GloryA, int GloryB, bool MatchEnded) : RulesFact;
public sealed record GameOverFact(string Outcome, string? WinnerSeat, string Reason, int GloryA, int GloryB) : RulesFact;

public sealed class RulesStep
{
    public bool Ok { get; init; }
    public string ErrorCode { get; init; } = "";
    public string ErrorMessage { get; init; } = "";
    public IReadOnlyList<RulesFact> Facts { get; init; } = Array.Empty<RulesFact>();
    public RulesSnapshot Snapshot { get; init; } = new();

    public static RulesStep Fail(string code, string message, RulesSnapshot snapshot) =>
        new() { Ok = false, ErrorCode = code, ErrorMessage = message, Snapshot = snapshot };
}

/// <summary>
/// One authoritative board. Callers serialize access;
/// the match actor is that serializer.
/// </summary>
public sealed class GodwovenRulesSession
{
    static readonly HashSet<string> NoticeKinds = new(StringComparer.Ordinal)
    {
        "Duel", "Burn", "HunterSpawn", "HunterStrike", "Banish", "LaneLightning",
        "ShieldRemoved", "Intercept", "Destroy", "DispelPositive", "DispelNegative",
        "ArtemisLane", "PowerReduced"
    };

    readonly Yggdrasil.Rules.BoardState _state;
    readonly Random _random;
    int _noticeCursor;
    int _burnCursor;
    bool _mulliganA;
    bool _mulliganB;
    bool _released;
    bool _forfeit;
    string _outcome = "ongoing";
    string? _winner;
    string _reason = "";

    GodwovenRulesSession(Yggdrasil.Rules.BoardState state, Random random, string openingSeat, string factionA, string factionB)
    {
        _state = state;
        _random = random;
        OpeningSeat = openingSeat;
        FactionA = factionA;
        FactionB = factionB;
    }

    public string OpeningSeat { get; }
    public string Catalog => BattleLibrary.Id;
    public string FactionA { get; }
    public string FactionB { get; }

    public static GodwovenRulesSession Open(int seed, int roundLimit)
    {
        var library = BattleLibrary.Current;
        var count = library.Factions.Count;
        var factionA = library.Factions[Index(seed, count, 0)];
        var factionB = library.Factions[Index(seed, count, 1)];
        if (count > 1 && factionA.Id == factionB.Id)
            factionB = library.Factions[(Index(seed, count, 0) + 1) % count];
        var hand = Math.Min(10, Math.Min(factionA.Deck.Count, factionB.Deck.Count));
        var state = new Yggdrasil.Rules.BoardState(
            BattleLibrary.CopyDeck(factionA), 2, 4, useRoundEnergy: true, mirroredPractice: true,
            BattleLibrary.CopyDeck(factionB), openingHandSize: hand, openingSeed: seed);
        state.PracticeRoundLimit = Math.Clamp(roundLimit, 1, 30);
        var toss = new Random(seed);
        var aOpens = Yggdrasil.Rules.CoinToss.PlayerOpens(toss);
        if (!state.BeginOpening()) throw new InvalidOperationException("The rules engine rejected the opening.");
        if (!state.AssignOpeningSeat(aOpens)) throw new InvalidOperationException("The rules engine rejected the coin toss.");
        return new GodwovenRulesSession(state, new Random(seed ^ 0x51A7), aOpens ? "a" : "b", factionA.Id, factionB.Id);
    }

    static int Index(int seed, int count, int salt)
    {
        var mixed = unchecked(seed * 31 + salt);
        if (mixed == int.MinValue) mixed = 1;
        return Math.Abs(mixed) % count;
    }

    public RulesSnapshot Snapshot()
    {
        Align();
        var phase = PhaseName();
        var prompt = PromptSeat();
        var units = PictureUnits();
        var ready = _state.Phase is Yggdrasil.Rules.BattlePhase.Ready or Yggdrasil.Rules.BattlePhase.Complete;
        return new RulesSnapshot
        {
            Opening = !_released && !_forfeit && !_state.PracticeEnded,
            AwaitingMulliganA = !_released && !_mulliganA,
            AwaitingMulliganB = !_released && !_mulliganB,
            GameOver = _forfeit || _state.PracticeEnded,
            Outcome = _forfeit ? _outcome : _state.PracticeEnded ? EngineOutcome() : "ongoing",
            WinnerSeat = _forfeit ? _winner : _state.PracticeEnded ? WinnerFrom(_state.Outcome) : null,
            Reason = _forfeit ? _reason : _state.PracticeEnded ? "rounds" : "",
            Phase = phase,
            PromptSeat = prompt,
            OpeningSeat = OpeningSeat,
            Round = _state.Round,
            RoundLimit = _state.PracticeRoundLimit,
            EnergyA = _state.Energy,
            EnergyB = _state.OpponentEnergy,
            GloryA = _state.PlayerGlory,
            GloryB = _state.OpponentGlory,
            HandA = Hand(true, prompt, ready),
            HandB = Hand(false, prompt, ready),
            Units = units,
            LegalTargets = LegalTargets(),
            LaneEffects = PictureLanes(),
            Floods = PictureFloods(),
            BanishedUnitIds = _state.Banished.Select(unit => unit.Id).ToList(),
            CanPass = prompt != null && ready && !_state.PracticeEnded && !_forfeit,
            CanFinish = _state.CanFinishAbility,
            CanSkip = _state.Phase == Yggdrasil.Rules.BattlePhase.DeathChoiceTargets,
            ForecastChoices = _state.ForecastOptions.Count,
            Message = _state.Message ?? ""
        };
    }

    public RulesStep Mulligan(string seat, IReadOnlyList<string> cardIds)
    {
        if (_forfeit || _state.PracticeEnded) return Fail(Err.Phase, "The match is over.");
        if (_released) return Fail(Err.Phase, "Mulligan is closed.");
        var player = SeatPlayer(seat);
        if (player && _mulliganA || !player && _mulliganB) return Fail(Err.Illegal, "That seat already mulliganed.");
        if (!_state.Mulligan(player, cardIds, _random))
            return Fail(Err.Illegal, "Mulligan allows at most 4 distinct cards from your hand, and no more than the deck can replace.");
        if (player) _mulliganA = true;
        else _mulliganB = true;
        var facts = new List<RulesFact> { new MulliganResolved(seat, cardIds.Count) };
        if (_mulliganA && _mulliganB)
        {
            if (!_state.ReleaseOpening(_random)) return Fail(Err.Illegal, "The opening could not start.");
            _released = true;
            Align();
            var next = PromptSeat();
            if (next != null) facts.Add(new TurnStarted(next, _state.Round));
        }
        return Ok(facts);
    }

    public RulesStep Play(string seat, string cardId, string lane, int index)
    {
        if (!ReadyFor(seat, out var error)) return error;
        if (_state.Phase is not (Yggdrasil.Rules.BattlePhase.Ready or Yggdrasil.Rules.BattlePhase.Complete))
            return Fail(Err.Phase, "Resolve the current ability before playing a card.");
        if (lane != "offense" && lane != "defense") return Fail(Err.Payload, "Lane must be offense or defense.");
        var before = Picture();
        var row = lane == "offense" ? Yggdrasil.Rules.BattleRow.PlayerOffense : Yggdrasil.Rules.BattleRow.PlayerDefense;
        var mode = lane == "offense" ? Yggdrasil.Rules.PlayMode.Offense : Yggdrasil.Rules.PlayMode.Support;
        var hand = seat == "a" ? _state.Hand : _state.OpponentHand;
        var card = hand.Find(item => item.CardId == cardId);
        if (card == null) return Fail(Err.Illegal, "That card is not in your hand.");
        var ability = card.Rules.Ability(mode).Name;
        if (!Yggdrasil.Rules.BattlePlayRouter.TryPlay(_state, cardId, row, index, out var message))
            return Fail(Err.Illegal, string.IsNullOrWhiteSpace(message) ? "The rules engine rejected that play." : message);
        var facts = new List<RulesFact>();
        var played = _state.Units.FindLast(unit => unit.CardId == cardId && unit.IsPlayer == (seat == "a") && unit.Power > 0);
        if (played != null)
        {
            facts.Add(new CardPlayed(seat, cardId, played.Name, Tier(played.ClassTag), LaneName(played.Lane), played.Slot, played.Id, card.Cost, played.Power, lane));
        }
        facts.Add(new AbilityTriggered(seat, cardId, ability, _state.Message ?? ability));
        Diff(before, facts, seat, cardId, null, 0, false);
        Bound(seat, "played", facts, turnComplete: !Prompting());
        return Ok(facts);
    }

    public RulesStep Target(string seat, int unitId)
    {
        if (!ReadyFor(seat, out var error)) return error;
        var before = Picture();
        var phase = _state.Phase;
        var facts = new List<RulesFact>();
        int struck = -1;
        var damage = 0;
        var defeated = false;
        bool ok;
        if (phase is Yggdrasil.Rules.BattlePhase.PrimaryTarget or Yggdrasil.Rules.BattlePhase.SecondaryTarget)
        {
            ok = _state.ResolveStrike(unitId, out damage, out defeated);
            struck = unitId;
        }
        else if (phase == Yggdrasil.Rules.BattlePhase.SupportTarget) ok = _state.ApplySupport(unitId);
        else if (phase == Yggdrasil.Rules.BattlePhase.DeathChoiceTargets) ok = _state.ChooseDeathTarget(unitId);
        else if (phase == Yggdrasil.Rules.BattlePhase.FloodMarkTargets) ok = _state.ChooseFloodMark(unitId);
        else if (phase == Yggdrasil.Rules.BattlePhase.BanishTarget) ok = _state.Banish(unitId);
        else if (phase == Yggdrasil.Rules.BattlePhase.LaneChoice) return Fail(Err.Phase, "Choose a lane.");
        else return Fail(Err.Phase, "Nothing is waiting for a target.");
        if (!ok) return Fail(Err.Illegal, string.IsNullOrWhiteSpace(_state.Message) ? "That target is not legal." : _state.Message);
        Diff(before, facts, seat, null, struck, damage, defeated);
        Bound(seat, "targeted", facts, turnComplete: !Prompting());
        return Ok(facts);
    }

    public RulesStep Finish(string seat)
    {
        if (!ReadyFor(seat, out var error)) return error;
        var before = Picture();
        if (!Yggdrasil.Rules.BattlePlayRouter.TryFinish(_state))
            return Fail(Err.Illegal, "This ability cannot be finished yet.");
        var facts = new List<RulesFact>();
        Diff(before, facts, seat, null, null, 0, false);
        Bound(seat, "finished", facts, turnComplete: !Prompting());
        return Ok(facts);
    }

    public RulesStep Lane(string seat, int engineLane)
    {
        if (!ReadyFor(seat, out var error)) return error;
        if (_state.Phase != Yggdrasil.Rules.BattlePhase.LaneChoice) return Fail(Err.Phase, "No lane choice is offered.");
        if (engineLane != 0 && engineLane != 1) return Fail(Err.Payload, "Engine lane must be 0 or 1.");
        var before = Picture();
        if (!_state.ChooseLane(engineLane)) return Fail(Err.Illegal, "That lane is not legal.");
        var facts = new List<RulesFact>();
        Diff(before, facts, seat, null, null, 0, false);
        Bound(seat, "lane", facts, turnComplete: !Prompting());
        return Ok(facts);
    }

    public RulesStep Move(string seat, bool retreat)
    {
        if (!ReadyFor(seat, out var error)) return error;
        if (_state.Phase != Yggdrasil.Rules.BattlePhase.SelfMoveChoice) return Fail(Err.Phase, "No move is offered.");
        var before = Picture();
        if (!_state.ChooseSelfMove(retreat, out _)) return Fail(Err.Illegal, "The move was rejected.");
        var facts = new List<RulesFact>();
        Diff(before, facts, seat, null, null, 0, false);
        Bound(seat, "moved", facts, turnComplete: !Prompting());
        return Ok(facts);
    }

    public RulesStep Resurrect(string seat, int unitId, string lane, int slot)
    {
        if (!ReadyFor(seat, out var error)) return error;
        if (_state.Phase != Yggdrasil.Rules.BattlePhase.ResurrectionTarget) return Fail(Err.Phase, "No resurrection is offered.");
        if (lane != "offense" && lane != "defense") return Fail(Err.Payload, "Lane must be offense or defense.");
        var before = Picture();
        var engineLane = lane == "offense" ? 1 : 0;
        if (!_state.Resurrect(unitId, engineLane, slot)) return Fail(Err.Illegal, "That resurrection is not legal.");
        var facts = new List<RulesFact> { new AbilityTriggered(seat, "", "Resurrect", _state.Message ?? "Resurrect") };
        Diff(before, facts, seat, null, null, 0, false);
        Bound(seat, "resurrected", facts, turnComplete: !Prompting());
        return Ok(facts);
    }

    public RulesStep Forecast(string seat, int index, bool bottom)
    {
        if (!ReadyFor(seat, out var error)) return error;
        if (_state.Phase != Yggdrasil.Rules.BattlePhase.ForecastChoice) return Fail(Err.Phase, "No forecast is offered.");
        var before = Picture();
        if (!_state.ChooseForecast(index, bottom)) return Fail(Err.Illegal, "That forecast choice is not legal.");
        var facts = new List<RulesFact> { new AbilityTriggered(seat, "", "Forecast", _state.Message ?? "Forecast") };
        Diff(before, facts, seat, null, null, 0, false);
        Bound(seat, "forecast", facts, turnComplete: !Prompting());
        return Ok(facts);
    }

    public RulesStep Discard(string seat, int index)
    {
        if (!ReadyFor(seat, out var error)) return error;
        if (_state.Phase != Yggdrasil.Rules.BattlePhase.MortalHandChoice) return Fail(Err.Phase, "No discard is offered.");
        if (!_state.ChooseMortalHand(index)) return Fail(Err.Illegal, "That discard is not legal.");
        var facts = new List<RulesFact>();
        Bound(seat, "discarded", facts, turnComplete: !Prompting());
        return Ok(facts);
    }

    public RulesStep Skip(string seat)
    {
        if (!ReadyFor(seat, out var error)) return error;
        if (_state.Phase != Yggdrasil.Rules.BattlePhase.DeathChoiceTargets) return Fail(Err.Phase, "Nothing can be skipped.");
        var before = Picture();
        if (!_state.ChooseDeathTarget(null)) return Fail(Err.Illegal, "The skip was rejected.");
        var facts = new List<RulesFact>();
        Diff(before, facts, seat, null, null, 0, false);
        Bound(seat, "skipped", facts, turnComplete: !Prompting());
        return Ok(facts);
    }

    public RulesStep Pass(string seat)
    {
        if (!ReadyFor(seat, out var error)) return error;
        if (_state.Phase is not (Yggdrasil.Rules.BattlePhase.Ready or Yggdrasil.Rules.BattlePhase.Complete))
            return Fail(Err.Phase, "Resolve the current ability before passing.");
        bool ok = seat == "b" ? _state.PassOpponentTurn() : Yggdrasil.Rules.BattlePlayRouter.Pass(_state);
        if (!ok) return Fail(Err.Illegal, string.IsNullOrWhiteSpace(_state.Message) ? "Pass is not legal." : _state.Message);
        var facts = new List<RulesFact>();
        Bound(seat, "passed", facts, turnComplete: true);
        return Ok(facts);
    }

    public RulesStep Forfeit(string seat, string reason)
    {
        if (_forfeit || _state.PracticeEnded) return Fail(Err.Phase, "The match is over.");
        _forfeit = true;
        _winner = seat == "a" ? "b" : "a";
        _outcome = _winner;
        _reason = string.IsNullOrWhiteSpace(reason) ? "forfeit" : reason;
        return Ok(new List<RulesFact> { new GameOverFact(_outcome, _winner, _reason, _state.PlayerGlory, _state.OpponentGlory) });
    }

    public RulesStep Timeout(string seat)
    {
        if (_forfeit || _state.PracticeEnded) return Fail(Err.Phase, "The match is over.");
        if (!_released)
        {
            if ((seat == "a" && !_mulliganA) || (seat == "b" && !_mulliganB))
                return Mulligan(seat, Array.Empty<string>());
            return Fail(Err.NotYourTurn, "That seat is not resolving a prompt.");
        }
        Align();
        if (PromptSeat() != seat) return Fail(Err.NotYourTurn, "That seat is not on the clock.");
        var phase = _state.Phase;
        if (phase is Yggdrasil.Rules.BattlePhase.Ready or Yggdrasil.Rules.BattlePhase.Complete) return Pass(seat);
        if (phase == Yggdrasil.Rules.BattlePhase.SelfMoveChoice) return Move(seat, false);
        if (phase == Yggdrasil.Rules.BattlePhase.DeathChoiceTargets) return Skip(seat);
        if (phase == Yggdrasil.Rules.BattlePhase.ForecastChoice) return Forecast(seat, 0, false);
        if (phase == Yggdrasil.Rules.BattlePhase.MortalHandChoice) return Discard(seat, 0);
        if (phase == Yggdrasil.Rules.BattlePhase.LaneChoice) return Lane(seat, 0);
        if (phase == Yggdrasil.Rules.BattlePhase.ResurrectionTarget)
        {
            var fallen = LegalTargets().FirstOrDefault();
            if (fallen != 0) return Resurrect(seat, fallen, "offense", 0);
        }
        var target = LegalTargets().FirstOrDefault();
        if (target != 0 && LegalTargets().Count > 0 && phase != Yggdrasil.Rules.BattlePhase.ResurrectionTarget)
            return Target(seat, target);
        if (_state.CanFinishAbility) return Finish(seat);
        return Forfeit(seat, "timeout");
    }

    bool ReadyFor(string seat, out RulesStep error)
    {
        error = null!;
        if (_forfeit || _state.PracticeEnded)
        {
            error = Fail(Err.Phase, "The match is over.");
            return false;
        }
        if (!_released)
        {
            error = Fail(Err.Phase, "Finish the mulligan first.");
            return false;
        }
        Align();
        if (PromptSeat() != seat)
        {
            error = Fail(Err.NotYourTurn, "It is not your turn.");
            return false;
        }
        return true;
    }

    void Bound(string seat, string reason, List<RulesFact> facts, bool turnComplete)
    {
        PublishGreek(facts, seat);
        if (_state.PracticeEnded && facts.All(fact => fact is not GameOverFact))
            facts.Add(GameOverFromEngine());
        if (!turnComplete || _state.PracticeEnded || _forfeit) return;
        facts.Add(new TurnEnded(seat, reason));
        CloseRounds(facts);
        PublishGreek(facts, seat);
        if (_state.PracticeEnded)
        {
            if (facts.All(fact => fact is not GameOverFact)) facts.Add(GameOverFromEngine());
            return;
        }
        Align();
        var next = PromptSeat();
        if (next != null) facts.Add(new TurnStarted(next, _state.Round));
    }

    void CloseRounds(List<RulesFact> facts)
    {
        while (_state.BothSidesHaveActed && _state.CanAdvanceRound && !_state.PracticeEnded)
        {
            var from = _state.Round;
            if (!_state.AdvanceRound()) break;
            facts.Add(new RoundAdvanced(from, _state.Round, _state.PlayerGlory, _state.OpponentGlory, _state.PracticeEnded));
            if (_state.PracticeEnded) return;
        }
    }

    void Align()
    {
        if (_released && !_forfeit && !_state.PracticeEnded && _state.OpponentResponsePending && _state.ActingPlayer)
            _state.BeginOpponentTurn();
    }

    string? PromptSeat()
    {
        if (_forfeit || _state.PracticeEnded || !_released) return null;
        if (_state.Phase == Yggdrasil.Rules.BattlePhase.DeathChoiceTargets)
            return _state.DeathChoosingPlayer ? "a" : "b";
        if (!_state.ActingPlayer) return "b";
        return "a";
    }

    bool Prompting() => _state.Phase is Yggdrasil.Rules.BattlePhase.PrimaryTarget
        or Yggdrasil.Rules.BattlePhase.SecondaryTarget
        or Yggdrasil.Rules.BattlePhase.SupportTarget
        or Yggdrasil.Rules.BattlePhase.SelfMoveChoice
        or Yggdrasil.Rules.BattlePhase.ResurrectionTarget
        or Yggdrasil.Rules.BattlePhase.DeathChoiceTargets
        or Yggdrasil.Rules.BattlePhase.FloodMarkTargets
        or Yggdrasil.Rules.BattlePhase.BanishTarget
        or Yggdrasil.Rules.BattlePhase.ForecastChoice
        or Yggdrasil.Rules.BattlePhase.MortalHandChoice
        or Yggdrasil.Rules.BattlePhase.LaneChoice
        or Yggdrasil.Rules.BattlePhase.PlaceZeus;

    List<int> LegalTargets()
    {
        if (_state.Phase is Yggdrasil.Rules.BattlePhase.PrimaryTarget or Yggdrasil.Rules.BattlePhase.SecondaryTarget or Yggdrasil.Rules.BattlePhase.SupportTarget or Yggdrasil.Rules.BattlePhase.FloodMarkTargets)
            return _state.Units.Where(unit => _state.CanTarget(unit)).Select(unit => unit.Id).ToList();
        if (_state.Phase == Yggdrasil.Rules.BattlePhase.ResurrectionTarget)
            return _state.Fallen.Where(_state.IsEligibleFallen).Select(unit => unit.Id).ToList();
        if (_state.Phase == Yggdrasil.Rules.BattlePhase.BanishTarget)
            return _state.Fallen.Where(_state.CanBanish).Select(unit => unit.Id).ToList();
        return new List<int>();
    }

    IReadOnlyList<CardFace> Hand(bool player, string? prompt, bool ready)
    {
        var hand = player ? _state.Hand : _state.OpponentHand;
        var energy = player ? _state.Energy : _state.OpponentEnergy;
        var engineSide = player == _state.ActingPlayer;
        var seat = player ? "a" : "b";
        var legal = engineSide && ready && prompt == seat;
        return hand.Select(card => new CardFace(
            card.CardId,
            card.Name,
            card.Faction,
            card.ClassTag,
            Tier(card.ClassTag),
            card.Cost,
            card.PrintedPower,
            card.Rules.Offense.Name,
            card.Rules.Defense.Name,
            legal && energy >= card.Cost && _state.CanPlayMode(card.CardId, Yggdrasil.Rules.PlayMode.Offense, 1),
            legal && energy >= card.Cost && _state.CanPlayMode(card.CardId, Yggdrasil.Rules.PlayMode.Support, 0))).ToList();
    }

    List<UnitFace> PictureUnits()
    {
        var living = _state.Units.Where(unit => unit.Power > 0).ToList();
        return living.Select(unit =>
        {
            var laneMates = living.Where(other => other.IsPlayer == unit.IsPlayer && other.Lane == unit.Lane)
                .OrderBy(other => other.Slot).ToList();
            var order = laneMates.FindIndex(other => other.Id == unit.Id);
            return new UnitFace(
                unit.Id, unit.CardId, unit.Name, unit.IsPlayer ? "a" : "b", LaneName(unit.Lane), unit.Slot,
                Math.Max(0, order), unit.Power, unit.MaximumPower, unit.ClassTag, Tier(unit.ClassTag),
                unit.Ward, unit.Armor, unit.Shield, unit.FireImmune, unit.HalvePhysicalDamage,
                unit.HalveAllDamage, unit.InterceptArmed, unit.HunterMasterId > 0 ? unit.HunterMasterId : null);
        }).ToList();
    }

    sealed record Pic(int Id, string CardId, bool Player, int Lane, int Slot, int Power);

    List<Pic> Picture() => _state.Units.Where(unit => unit.Power > 0)
        .Select(unit => new Pic(unit.Id, unit.CardId, unit.IsPlayer, unit.Lane, unit.Slot, unit.Power)).ToList();

    void Diff(List<Pic> before, List<RulesFact> facts, string seat, string? playedCard, int? struck, int struckDamage, bool struckDefeated)
    {
        var after = Picture();
        if (struck.HasValue)
        {
            var remaining = after.Find(unit => unit.Id == struck.Value)?.Power ?? 0;
            var card = before.Find(unit => unit.Id == struck.Value)?.CardId
                       ?? _state.Units.Find(unit => unit.Id == struck.Value)?.CardId
                       ?? "";
            facts.Add(new CombatResolved(struck.Value, card, struckDamage, struckDefeated || remaining == 0, remaining));
        }
        foreach (var unit in after)
        {
            var prior = before.Find(item => item.Id == unit.Id);
            if (prior == null)
            {
                if (playedCard != null && unit.CardId == playedCard) continue;
                facts.Add(new AbilityTriggered(seat, unit.CardId, "Summon", unit.CardId + " entered play."));
                continue;
            }
            if (prior.Lane != unit.Lane || prior.Slot != unit.Slot)
                facts.Add(new UnitMoved(unit.Id, unit.CardId, LaneName(prior.Lane), prior.Slot, LaneName(unit.Lane), unit.Slot));
            if (unit.Power < prior.Power && struck != unit.Id)
            {
                var other = prior.Power - unit.Power - PendingHunterDamage(unit.Id);
                if (other > 0)
                    facts.Add(new CombatResolved(unit.Id, unit.CardId, other, false, unit.Power));
            }
            if (unit.Power > prior.Power)
                facts.Add(new AbilityTriggered(seat, unit.CardId, "Boost", unit.CardId + " gained power."));
        }
        foreach (var unit in before)
        {
            if (after.Exists(item => item.Id == unit.Id) || struck == unit.Id) continue;
            var hunters = PendingHunterDamage(unit.Id);
            var other = unit.Power - hunters;
            if (hunters == 0)
                facts.Add(new CombatResolved(unit.Id, unit.CardId, unit.Power, true, 0));
            else if (other > 0)
                facts.Add(new CombatResolved(unit.Id, unit.CardId, other, false, 0));
        }
    }

    List<LaneFace> PictureLanes()
    {
        var effects = new List<LaneFace>();
        foreach (var burn in _state.Burns)
            effects.Add(new LaneFace(burn.Lane, "burn", burn.TicksLeft, 0));
        foreach (var aura in _state.LaneAuras)
            effects.Add(new LaneFace(aura.Lane, "lightningImmunity", 0, aura.ExpiresAfterRound));
        return effects;
    }

    List<FloodFace> PictureFloods()
    {
        var floods = new List<FloodFace>();
        foreach (var flood in _state.Floods)
        {
            // ControllerIsPlayer is the engine player (seat a). The damaged row is the other seat.
            var victim = flood.ControllerIsPlayer ? "b" : "a";
            floods.Add(new FloodFace(flood.Lane, victim, flood.TicksLeft));
        }
        return floods;
    }

    void PublishGreek(List<RulesFact> facts, string seat)
    {
        var hunters = new List<Yggdrasil.Rules.RulesNotice>();
        while (_noticeCursor < _state.Notices.Count)
        {
            var notice = _state.Notices[_noticeCursor++];
            if (notice.Kind == null || !NoticeKinds.Contains(notice.Kind)) continue;
            var source = FindUnit(notice.SourceId);
            var owner = source != null ? (source.IsPlayer ? "a" : "b") : seat;
            facts.Add(new AbilityTriggered(owner, source?.CardId ?? "", notice.Kind, NoticeDetail(notice)));
            if (notice.Kind == "HunterStrike") hunters.Add(notice);
        }
        for (var i = 0; i < hunters.Count; i++)
        {
            var notice = hunters[i];
            var target = FindUnit(notice.TargetId);
            var last = true;
            for (var j = i + 1; j < hunters.Count; j++)
                if (hunters[j].TargetId == notice.TargetId) { last = false; break; }
            var living = target != null && _state.Units.Contains(target) && target.Power > 0;
            facts.Add(new CombatResolved(
                notice.TargetId, target?.CardId ?? "", notice.Amount, last && !living && notice.Amount > 0, living ? target!.Power : 0));
        }
        while (_burnCursor < _state.BurnTicks.Count)
        {
            var tick = _state.BurnTicks[_burnCursor++];
            foreach (var hit in tick.Hits)
            {
                var target = FindUnit(hit.UnitId);
                var living = target != null && _state.Units.Contains(target) && target.Power > 0;
                facts.Add(new CombatResolved(hit.UnitId, target?.CardId ?? "", hit.Damage, !living && hit.Damage > 0, living ? target!.Power : 0));
            }
        }
    }

    int PendingHunterDamage(int unitId)
    {
        var total = 0;
        for (var i = _noticeCursor; i < _state.Notices.Count; i++)
        {
            var notice = _state.Notices[i];
            if (notice.Kind == "HunterStrike" && notice.TargetId == unitId) total += notice.Amount;
        }
        return total;
    }

    Yggdrasil.Rules.UnitState? FindUnit(int id)
    {
        if (id < 0) return null;
        return _state.Units.Find(unit => unit.Id == id)
            ?? _state.Fallen.Find(unit => unit.Id == id)
            ?? _state.Banished.Find(unit => unit.Id == id);
    }

    static string NoticeDetail(Yggdrasil.Rules.RulesNotice notice)
    {
        var parts = new List<string>();
        if (notice.SourceId >= 0) parts.Add("source=" + notice.SourceId);
        if (notice.TargetId >= 0) parts.Add("target=" + notice.TargetId);
        if (notice.Lane >= 0) parts.Add("lane=" + notice.Lane);
        if (notice.Amount != 0 || notice.Kind is "Burn" or "HunterStrike" or "LaneLightning" or "PowerReduced")
            parts.Add("amount=" + notice.Amount);
        if (!string.IsNullOrEmpty(notice.Detail)) parts.Add("detail=" + notice.Detail);
        return parts.Count == 0 ? notice.Kind ?? "" : string.Join(" ", parts);
    }

    RulesStep Ok(List<RulesFact> facts) => new() { Ok = true, Facts = facts, Snapshot = Snapshot() };

    RulesStep Fail(string code, string message) => RulesStep.Fail(code, message, Snapshot());

    GameOverFact GameOverFromEngine() =>
        new(EngineOutcome(), WinnerFrom(_state.Outcome), "rounds", _state.PlayerGlory, _state.OpponentGlory);

    string EngineOutcome() => _state.Outcome switch
    {
        Yggdrasil.Rules.MatchOutcome.Player => "a",
        Yggdrasil.Rules.MatchOutcome.Opponent => "b",
        Yggdrasil.Rules.MatchOutcome.Draw => "draw",
        _ => "ongoing"
    };

    static string? WinnerFrom(Yggdrasil.Rules.MatchOutcome outcome) => outcome switch
    {
        Yggdrasil.Rules.MatchOutcome.Player => "a",
        Yggdrasil.Rules.MatchOutcome.Opponent => "b",
        _ => null
    };

    static bool SeatPlayer(string seat) => seat == "a";

    static string LaneName(int lane) => lane == 1 ? "offense" : "defense";

    public static string Tier(string? classTag) =>
        Yggdrasil.Rules.CardCategories.ShortLabel(Yggdrasil.Rules.CardCategories.FromClass(classTag)).ToLowerInvariant();

    string PhaseName()
    {
        if (_forfeit || _state.PracticeEnded) return "gameover";
        if (!_released) return "mulligan";
        return _state.Phase switch
        {
            Yggdrasil.Rules.BattlePhase.PrimaryTarget or Yggdrasil.Rules.BattlePhase.SecondaryTarget or Yggdrasil.Rules.BattlePhase.SupportTarget or Yggdrasil.Rules.BattlePhase.FloodMarkTargets => "target",
            Yggdrasil.Rules.BattlePhase.SelfMoveChoice => "move",
            Yggdrasil.Rules.BattlePhase.ResurrectionTarget => "resurrect",
            Yggdrasil.Rules.BattlePhase.DeathChoiceTargets => "death",
            Yggdrasil.Rules.BattlePhase.BanishTarget => "banish",
            Yggdrasil.Rules.BattlePhase.ForecastChoice => "forecast",
            Yggdrasil.Rules.BattlePhase.MortalHandChoice => "discard",
            Yggdrasil.Rules.BattlePhase.LaneChoice => "lane",
            _ => "ready"
        };
    }
}
