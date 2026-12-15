using System.Threading.Channels;
using Godwoven.Persistence;
using Godwoven.Server.Matches;
using Godwoven.Server.Rules;
using Microsoft.Extensions.Logging;
using Yggdrasil.Protocol;

namespace Godwoven.Server.Tests;

public class GreekAbilityTests
{
    [Fact]
    public void Zeus_defense_asks_for_a_lane_and_arms_lightning_immunity()
    {
        var deal = Deal("GR15");
        var snap = ReachReady(deal.Session, deal.Seat, deal.Snap);
        var play = deal.Session.Play(deal.Seat, "GR15", "defense", 0);
        Assert.True(play.Ok, play.ErrorCode + " " + play.ErrorMessage);
        Assert.Equal("lane", play.Snapshot.Phase);
        Assert.Equal(deal.Seat, play.Snapshot.PromptSeat);
        Assert.Empty(play.Snapshot.LaneEffects);
        Assert.False(play.Snapshot.CanPass);

        var targeted = deal.Session.Target(deal.Seat, 1);
        Assert.False(targeted.Ok);
        Assert.Equal(Err.Phase, targeted.ErrorCode);

        var rejected = deal.Session.Lane(deal.Seat, 2);
        Assert.False(rejected.Ok);
        Assert.Equal(Err.Payload, rejected.ErrorCode);
        Assert.Equal("lane", rejected.Snapshot.Phase);

        var chosen = deal.Session.Lane(deal.Seat, 1);
        Assert.True(chosen.Ok, chosen.ErrorMessage);
        var aura = Assert.Single(chosen.Snapshot.LaneEffects);
        Assert.Equal(1, aura.EngineLane);
        Assert.Equal("lightningImmunity", aura.Kind);
        Assert.Equal(0, aura.Remaining);
        Assert.Equal(play.Snapshot.Round + 1, aura.ExpiresAfterRound);
        var notice = chosen.Facts.OfType<AbilityTriggered>().Single(fact => fact.Ability == "LaneLightning");
        Assert.Contains("lane=1", notice.Detail);
        Assert.Equal("GR15", notice.CardId);

        var again = deal.Session.Lane(deal.Seat, 0);
        Assert.False(again.Ok);
        Assert.Contains(again.ErrorCode, new[] { Err.Phase, Err.NotYourTurn });
        Assert.Single(again.Snapshot.LaneEffects);
    }

    [Fact]
    public void Apollo_burn_ticks_as_combat_and_he_is_fire_immune()
    {
        var deal = DealPair("GR19", static card => card.ClassTag == "Human" && card.Energy <= 2);
        var session = deal.Session;
        var snap = ReachReady(session, deal.Seat, deal.Snap);
        var played = session.Play(deal.Seat, deal.OtherCard, "defense", 0);
        Assert.True(played.Ok, played.ErrorCode + " " + played.ErrorMessage + " " + played.Snapshot.Message);
        var mortalId = played.Facts.OfType<CardPlayed>().Single(fact => fact.CardId == deal.OtherCard).UnitId;
        snap = ReturnTo(session, deal.Seat, played.Snapshot);
        var mortal = snap.Units.Single(unit => unit.UnitId == mortalId);
        var engineLane = mortal.Lane == "offense" ? 1 : 0;
        var apollo = session.Play(deal.Seat, "GR19", "offense", 0);
        Assert.True(apollo.Ok, apollo.ErrorMessage);
        Assert.Equal("lane", apollo.Snapshot.Phase);
        var body = apollo.Snapshot.Units.Single(unit => unit.CardId == "GR19");
        Assert.True(body.FireImmune);
        Assert.False(body.Shield);

        var burned = session.Lane(deal.Seat, engineLane);
        Assert.True(burned.Ok, burned.ErrorMessage);
        var mark = Assert.Single(burned.Snapshot.LaneEffects, effect => effect.Kind == "burn");
        Assert.Equal(engineLane, mark.EngineLane);
        Assert.Equal(3, mark.Remaining);
        Assert.Contains(burned.Facts, fact => fact is AbilityTriggered ability && ability.Ability == "Burn" && ability.Detail.Contains("lane=" + engineLane));

        RulesStep? ticked = burned.Facts.Any(fact => fact is CombatResolved combat && combat.UnitId == mortalId)
            ? burned
            : null;
        snap = burned.Snapshot;
        for (var guard = 0; ticked == null && guard < 24 && !snap.GameOver; guard++)
        {
            var seat = snap.PromptSeat!;
            var step = snap.Phase == "ready" ? session.Pass(seat) : Act(session, seat, snap);
            Assert.True(step.Ok, step.ErrorCode + " " + step.ErrorMessage + " " + snap.Phase + " " + snap.Message);
            if (step.Facts.Any(fact => fact is CombatResolved combat && combat.UnitId == mortalId))
                ticked = step;
            snap = step.Snapshot;
        }
        Assert.NotNull(ticked);
        Assert.Contains(ticked!.Snapshot.LaneEffects, effect => effect.Kind == "burn" && effect.EngineLane == engineLane && effect.Remaining == 2);
        Assert.Contains(ticked.Facts, fact => fact is CombatResolved combat && combat.UnitId == mortalId);
    }

    [Fact]
    public void Achilles_Heracles_and_Athena_publish_their_auras()
    {
        var achilles = PlayBody("GR10", "defense");
        Assert.True(achilles.Shield);
        Assert.True(achilles.InterceptArmed);
        Assert.False(achilles.HalvePhysical);

        var heracles = PlayBody("GR09", "offense");
        Assert.True(heracles.HalvePhysical);
        Assert.False(heracles.HalveAllDamage);
        Assert.False(heracles.Shield);

        var athena = PlayBody("GR17", "defense");
        Assert.True(athena.HalveAllDamage);
        Assert.False(athena.HalvePhysical);
        Assert.False(athena.FireImmune);
    }

    [Fact]
    public void Artemis_defense_spawns_hunters_bound_to_her()
    {
        var deal = Deal("GR20");
        var snap = ReachReady(deal.Session, deal.Seat, deal.Snap);
        var play = deal.Session.Play(deal.Seat, "GR20", "defense", 0);
        Assert.True(play.Ok, play.ErrorCode + " " + play.ErrorMessage + " " + play.Snapshot.Message);
        var artemis = play.Snapshot.Units.Single(unit => unit.CardId == "GR20");
        var hunters = play.Snapshot.Units.Where(unit => unit.CardId == "GR20H").ToList();
        Assert.Equal(2, hunters.Count);
        Assert.All(hunters, hunter =>
        {
            Assert.Equal("Summon", hunter.ClassTag);
            Assert.Equal(artemis.UnitId, hunter.HunterMasterId);
            Assert.Equal(artemis.Owner, hunter.Owner);
            Assert.Equal(artemis.Lane, hunter.Lane);
        });
        Assert.Equal(2, play.Facts.OfType<AbilityTriggered>().Count(fact => fact.Ability == "HunterSpawn"));
        Assert.DoesNotContain(play.Snapshot.BanishedUnitIds, id => hunters.Any(hunter => hunter.UnitId == id));
    }

    [Fact]
    public void Hades_banishes_an_enemy_mortal_out_of_the_revivable_list()
    {
        var deal = DealOpponent("GR18", static card => card.ClassTag is "Human" or "Hero" && card.Energy <= 5);
        var session = deal.Session;
        var enemySeat = deal.Seat == "a" ? "b" : "a";
        var snap = deal.Snap;
        if (snap.OpeningSeat == deal.Seat)
        {
            var passed = session.Pass(deal.Seat);
            Assert.True(passed.Ok, passed.ErrorMessage);
            snap = passed.Snapshot;
        }
        var body = session.Play(enemySeat, deal.OtherCard, "defense", 0);
        Assert.True(body.Ok, body.ErrorCode + " " + body.ErrorMessage + " " + body.Snapshot.Message);
        var enemyId = body.Facts.OfType<CardPlayed>().Single(fact => fact.CardId == deal.OtherCard).UnitId;
        snap = ReturnTo(session, deal.Seat, body.Snapshot);
        var enemy = snap.Units.Single(unit => unit.UnitId == enemyId);
        var hades = session.Play(deal.Seat, "GR18", "offense", 0);
        Assert.True(hades.Ok, hades.ErrorMessage);
        Assert.Equal("target", hades.Snapshot.Phase);
        Assert.Contains(enemy.UnitId, hades.Snapshot.LegalTargets);

        var struck = session.Target(deal.Seat, enemy.UnitId);
        Assert.True(struck.Ok, struck.ErrorCode + " " + struck.ErrorMessage + " " + struck.Snapshot.Message);
        Assert.Contains(enemy.UnitId, struck.Snapshot.BanishedUnitIds);
        Assert.DoesNotContain(struck.Snapshot.Units, unit => unit.UnitId == enemy.UnitId);
        Assert.DoesNotContain(enemy.UnitId, struck.Snapshot.LegalTargets);
        Assert.Contains(struck.Facts, fact => fact is AbilityTriggered ability && ability.Ability == "Banish");
        Assert.Contains(struck.Facts, fact => fact is AbilityTriggered ability && ability.Ability == "Destroy");

        var revived = session.Resurrect(deal.Seat, enemy.UnitId, "offense", 0);
        Assert.False(revived.Ok);
        Assert.DoesNotContain(revived.Snapshot.Units, unit => unit.UnitId == enemy.UnitId);
        Assert.Contains(enemy.UnitId, revived.Snapshot.BanishedUnitIds);
    }

    [Fact]
    public async Task Zeus_lane_choice_is_on_the_wire()
    {
        var deal = Deal("GR15");
        await using var host = await WireHost.Open(deal.Seed);
        var player = deal.Seat == "a" ? "p1" : "p2";
        var snap = await host.Mulligan();
        snap = await host.ReachReady(player, snap);
        var play = await host.Actor.CommandAsync(player, Msg.MatchPlay,
            ProtocolJson.Element(new PlayPayload { CardId = "GR15", Lane = "defense", Index = 0 }), CancellationToken.None);
        Assert.True(play.Ok, play.ErrorMessage);
        Assert.Equal("lane", play.Snapshot.Phase);

        var rejected = await host.Actor.CommandAsync(player, Msg.MatchLane,
            ProtocolJson.Element(new LanePayload { EngineLane = 2 }), CancellationToken.None);
        Assert.False(rejected.Ok);
        Assert.Equal(Err.Payload, rejected.ErrorCode);

        var chosen = await host.Actor.CommandAsync(player, Msg.MatchLane,
            ProtocolJson.Element(new LanePayload { EngineLane = 1 }), CancellationToken.None);
        Assert.True(chosen.Ok, chosen.ErrorMessage);
        var state = host.Latest(deal.Seat, Msg.MatchState);
        var view = state.ReadPayload<MatchView>();
        Assert.NotNull(view);
        var aura = Assert.Single(view!.LaneEffects!);
        Assert.Equal("lightningImmunity", aura.Kind);
        Assert.Equal(1, aura.EngineLane);
        Assert.NotNull(view.BanishedUnitIds);
        Assert.Empty(view.BanishedUnitIds!);
        var json = Protocol.Serialize(state);
        Assert.Contains("\"laneEffects\"", json);
        Assert.Contains("\"lightningImmunity\"", json);
        Assert.Contains("\"banishedUnitIds\"", json);
        Assert.Contains("\"shield\"", json);
        var notice = host.PublicEvents(deal.Seat).Select(item => item.ReadPayload<AbilityTriggeredPayload>())
            .Last(item => item?.Ability == "LaneLightning");
        Assert.NotNull(notice);
        Assert.Contains("lane=1", notice!.Detail);
    }

    [Fact]
    public async Task Artemis_hunters_are_on_the_wire()
    {
        var deal = Deal("GR20");
        await using var host = await WireHost.Open(deal.Seed);
        var player = deal.Seat == "a" ? "p1" : "p2";
        var snap = await host.Mulligan();
        snap = await host.ReachReady(player, snap);
        var play = await host.Actor.CommandAsync(player, Msg.MatchPlay,
            ProtocolJson.Element(new PlayPayload { CardId = "GR20", Lane = "defense", Index = 0 }), CancellationToken.None);
        Assert.True(play.Ok, play.ErrorMessage);
        var state = host.Latest(deal.Seat, Msg.MatchState);
        var view = state.ReadPayload<MatchView>();
        Assert.NotNull(view);
        var artemis = view!.Units!.Single(unit => unit.CardId == "GR20");
        var hunters = view.Units!.Where(unit => unit.CardId == "GR20H").ToList();
        Assert.Equal(2, hunters.Count);
        Assert.All(hunters, hunter =>
        {
            Assert.Equal("Summon", hunter.ClassTag);
            Assert.Equal(artemis.UnitId, hunter.HunterMasterId);
        });
        var json = Protocol.Serialize(state);
        Assert.Contains("\"hunterMasterId\":" + artemis.UnitId, json);
        Assert.Contains("\"cardId\":\"GR20H\"", json);
    }

    [Fact]
    public async Task Poseidon_flood_names_the_victims_row_for_each_seat()
    {
        await AssertFlood("a");
        await AssertFlood("b");
    }

    static async Task AssertFlood(string controller)
    {
        var deal = DealSeat("GR16", controller);
        await using var host = await WireHost.Open(deal.Seed);
        var player = controller == "a" ? "p1" : "p2";
        var other = controller == "a" ? "b" : "a";
        var snap = await host.Mulligan();
        snap = await host.ReachReady(player, snap);
        var play = await host.Actor.CommandAsync(player, Msg.MatchPlay,
            ProtocolJson.Element(new PlayPayload { CardId = "GR16", Lane = "offense", Index = 0 }), CancellationToken.None);
        Assert.True(play.Ok, play.ErrorCode + " " + play.ErrorMessage);
        var flood = Assert.Single(play.Snapshot.Floods);
        Assert.Equal(other, flood.VictimSeat);
        Assert.Equal(1, flood.EngineLane);
        var spent = play.Facts.OfType<RoundAdvanced>().Any() ? 1 : 2;
        Assert.Equal(spent, flood.Remaining);

        var controllerView = host.Latest(controller, Msg.MatchState).ReadPayload<MatchView>();
        var victimView = host.Latest(other, Msg.MatchState).ReadPayload<MatchView>();
        var own = Assert.Single(controllerView!.LaneEffects!, effect => effect.Kind is "floodPlayer" or "floodOpponent");
        var theirs = Assert.Single(victimView!.LaneEffects!, effect => effect.Kind is "floodPlayer" or "floodOpponent");
        Assert.Equal("floodOpponent", own.Kind);
        Assert.Equal("floodPlayer", theirs.Kind);
        Assert.Equal(flood.EngineLane, own.EngineLane);
        Assert.Equal(flood.EngineLane, theirs.EngineLane);
        Assert.Equal(flood.Remaining, own.Remaining);
        Assert.Equal(flood.Remaining, theirs.Remaining);
        Assert.DoesNotContain(controllerView.LaneEffects!, effect => effect.Kind == "flood");
        Assert.DoesNotContain(victimView.LaneEffects!, effect => effect.Kind == "flood");
    }

    static UnitFace PlayBody(string cardId, string lane)
    {
        var deal = Deal(cardId);
        var snap = ReachReady(deal.Session, deal.Seat, deal.Snap);
        var play = deal.Session.Play(deal.Seat, cardId, lane, 0);
        Assert.True(play.Ok, play.ErrorCode + " " + play.ErrorMessage + " " + play.Snapshot.Message);
        return play.Snapshot.Units.Single(unit => unit.CardId == cardId && unit.Owner == deal.Seat);
    }

    sealed record DealResult(int Seed, GodwovenRulesSession Session, string Seat, RulesSnapshot Snap, string OtherCard);

    static DealResult Deal(string cardId) => Search(cardId, null, sameSeat: true);

    static DealResult DealSeat(string cardId, string seat)
    {
        for (var seed = 1; seed < 8000; seed++)
        {
            var session = GodwovenRulesSession.Open(seed, 6);
            var opener = session.OpeningSeat;
            var other = opener == "a" ? "b" : "a";
            var first = session.Mulligan(opener, Array.Empty<string>());
            var second = session.Mulligan(other, Array.Empty<string>());
            if (!first.Ok || !second.Ok) continue;
            var hand = Hand(second.Snapshot, seat);
            if (hand.Any(card => card.CardId == cardId && card.Energy <= 5))
                return new DealResult(seed, session, seat, second.Snapshot, "");
        }
        throw new InvalidOperationException("No opening hand matched " + cardId + " for seat " + seat);
    }

    static DealResult DealPair(string cardId, Func<CardFace, bool> companion) =>
        Search(cardId, companion, sameSeat: true);

    static DealResult DealOpponent(string cardId, Func<CardFace, bool> companion) =>
        Search(cardId, companion, sameSeat: false);

    static DealResult Search(string cardId, Func<CardFace, bool>? companion, bool sameSeat)
    {
        for (var seed = 1; seed < 8000; seed++)
        {
            var session = GodwovenRulesSession.Open(seed, 6);
            var opener = session.OpeningSeat;
            var other = opener == "a" ? "b" : "a";
            var first = session.Mulligan(opener, Array.Empty<string>());
            var second = session.Mulligan(other, Array.Empty<string>());
            if (!first.Ok || !second.Ok) continue;
            var snap = second.Snapshot;
            foreach (var seat in new[] { "a", "b" })
            {
                var hand = Hand(snap, seat);
                if (!hand.Any(card => card.CardId == cardId && card.Energy <= 5)) continue;
                if (companion == null) return new DealResult(seed, session, seat, snap, "");
                var pool = sameSeat ? hand : Hand(snap, seat == "a" ? "b" : "a");
                var extra = pool.FirstOrDefault(card => card.CardId != cardId && companion(card));
                if (extra != null) return new DealResult(seed, session, seat, snap, extra.CardId);
            }
        }
        throw new InvalidOperationException("No opening hand matched " + cardId);
    }

    static IReadOnlyList<CardFace> Hand(RulesSnapshot snap, string seat) => seat == "a" ? snap.HandA : snap.HandB;

    static RulesSnapshot ReachReady(GodwovenRulesSession session, string seat, RulesSnapshot snap)
    {
        for (var guard = 0; guard < 20 && snap.PromptSeat != seat && !snap.GameOver; guard++)
        {
            Assert.Equal("ready", snap.Phase);
            var step = session.Pass(snap.PromptSeat!);
            Assert.True(step.Ok, step.ErrorMessage);
            snap = step.Snapshot;
        }
        Assert.Equal(seat, snap.PromptSeat);
        Assert.Equal("ready", snap.Phase);
        return snap;
    }

    static RulesSnapshot ReturnTo(GodwovenRulesSession session, string seat, RulesSnapshot snap)
    {
        for (var guard = 0; guard < 40 && !(snap.PromptSeat == seat && snap.Phase == "ready") && !snap.GameOver; guard++)
        {
            var current = snap.PromptSeat!;
            var step = current != seat && snap.Phase == "ready" ? session.Pass(current) : Act(session, current, snap);
            Assert.True(step.Ok, step.ErrorCode + " " + step.ErrorMessage + " " + snap.Phase + " " + snap.Message);
            snap = step.Snapshot;
        }
        Assert.Equal(seat, snap.PromptSeat);
        Assert.Equal("ready", snap.Phase);
        return snap;
    }

    static RulesStep Act(GodwovenRulesSession session, string seat, RulesSnapshot snap)
    {
        switch (snap.Phase)
        {
            case "target":
            case "banish":
                if (snap.LegalTargets.Count > 0) return session.Target(seat, snap.LegalTargets[0]);
                if (snap.CanFinish) return session.Finish(seat);
                break;
            case "move":
                return session.Move(seat, false);
            case "death":
                return session.Skip(seat);
            case "forecast":
                return session.Forecast(seat, 0, false);
            case "discard":
                return session.Discard(seat, 0);
            case "lane":
                return session.Lane(seat, 0);
            case "resurrect":
                if (snap.LegalTargets.Count > 0) return session.Resurrect(seat, snap.LegalTargets[0], "offense", 0);
                break;
            case "ready":
                if (snap.CanPass) return session.Pass(seat);
                break;
        }
        if (snap.CanFinish) return session.Finish(seat);
        if (snap.CanPass) return session.Pass(seat);
        return session.Forfeit(seat, "stuck");
    }

    sealed class WireHost : IAsyncDisposable
    {
        readonly CancellationTokenSource _cancel = new();
        readonly Task _loop;
        readonly Channel<Envelope> _a = Channel.CreateUnbounded<Envelope>();
        readonly Channel<Envelope> _b = Channel.CreateUnbounded<Envelope>();
        readonly List<Envelope> _logA = new();
        readonly List<Envelope> _logB = new();

        WireHost(int seed)
        {
            Actor = new MatchActor(
                "greek", "casual", "p1", "Aria", "p2", "Bryn", seed, 6,
                TimeSpan.Zero, TimeSpan.Zero, TimeSpan.FromSeconds(30),
                SilentLog.Instance, new DiscardingMatchJournal());
            _loop = Actor.RunAsync(_cancel.Token);
        }

        public MatchActor Actor { get; }

        public static async Task<WireHost> Open(int seed)
        {
            var host = new WireHost(seed);
            await host.Actor.SubscribeAsync("p1", host._a.Writer, CancellationToken.None);
            await host.Actor.SubscribeAsync("p2", host._b.Writer, CancellationToken.None);
            await host.Actor.StartAsync(CancellationToken.None);
            return host;
        }

        public async Task<RulesSnapshot> Mulligan()
        {
            var empty = ProtocolJson.Element(new MulliganPayload { CardIds = Array.Empty<string>() });
            var first = await Actor.CommandAsync("p1", Msg.MatchMulligan, empty, CancellationToken.None);
            var second = await Actor.CommandAsync("p2", Msg.MatchMulligan, empty, CancellationToken.None);
            Assert.True(first.Ok, first.ErrorMessage);
            Assert.True(second.Ok, second.ErrorMessage);
            return second.Snapshot;
        }

        public async Task<RulesSnapshot> ReachReady(string playerId, RulesSnapshot snap)
        {
            var seat = playerId == "p1" ? "a" : "b";
            for (var guard = 0; guard < 20 && snap.PromptSeat != seat && !snap.GameOver; guard++)
            {
                var other = snap.PromptSeat == "a" ? "p1" : "p2";
                var step = await Actor.CommandAsync(other, Msg.MatchPass, ProtocolJson.Element(new EmptyPayload()), CancellationToken.None);
                Assert.True(step.Ok, step.ErrorMessage);
                snap = step.Snapshot;
            }
            Assert.Equal(seat, snap.PromptSeat);
            return snap;
        }

        public Envelope Latest(string seat, string type)
        {
            Drain(seat);
            var log = seat == "a" ? _logA : _logB;
            return log.LastOrDefault(item => item.Type == type)
                ?? throw new InvalidOperationException("No " + type + " event.");
        }

        public IReadOnlyList<Envelope> PublicEvents(string seat)
        {
            Drain(seat);
            var log = seat == "a" ? _logA : _logB;
            return log.Where(item => item.Type == Msg.AbilityTriggered).ToList();
        }

        void Drain(string seat)
        {
            var reader = seat == "a" ? _a.Reader : _b.Reader;
            var log = seat == "a" ? _logA : _logB;
            while (reader.TryRead(out var envelope)) log.Add(envelope);
        }

        public async ValueTask DisposeAsync()
        {
            _cancel.Cancel();
            try { await _loop; }
            catch (OperationCanceledException) { }
            _cancel.Dispose();
        }
    }

    sealed class SilentLog : ILogger
    {
        public static readonly SilentLog Instance = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => false;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
