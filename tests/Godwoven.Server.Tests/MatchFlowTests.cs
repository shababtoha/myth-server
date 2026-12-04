using Godwoven.Protocol;
using Godwoven.Server.Rules;

namespace Godwoven.Server.Tests;

public class MatchFlowTests
{
    [Fact]
    public void Starter_deck_strikes_escorts_and_ends()
    {
        var session = GodwovenRulesSession.Open(7, 4);
        var opener = session.OpeningSeat;
        var other = opener == "a" ? "b" : "a";
        var facts = new List<RulesFact>();

        var mulligan = session.Mulligan(opener, Array.Empty<string>());
        Assert.True(mulligan.Ok, mulligan.ErrorMessage);
        facts.AddRange(mulligan.Facts);
        mulligan = session.Mulligan(other, Array.Empty<string>());
        Assert.True(mulligan.Ok, mulligan.ErrorMessage);
        facts.AddRange(mulligan.Facts);
        Assert.Contains(facts, fact => fact is TurnStarted);

        var denied = session.Play(other, "RM01", "offense", 0);
        Assert.False(denied.Ok);
        Assert.Equal(Err.NotYourTurn, denied.ErrorCode);

        var opening = session.Play(opener, "RM01", "offense", 0);
        Assert.True(opening.Ok, opening.ErrorMessage);
        facts.AddRange(opening.Facts);
        Assert.Contains(opening.Facts, fact => fact is CardPlayed);
        Assert.Contains(opening.Facts, fact => fact is AbilityTriggered);

        var answer = session.Play(other, "RM01", "offense", 0);
        Assert.True(answer.Ok, answer.ErrorMessage);
        facts.AddRange(answer.Facts);
        if (answer.Snapshot.Phase == "target")
        {
            Assert.NotEmpty(answer.Snapshot.LegalTargets);
            answer = session.Target(other, answer.Snapshot.LegalTargets[0]);
            Assert.True(answer.Ok, answer.ErrorMessage);
            facts.AddRange(answer.Facts);
        }
        Assert.Contains(facts, fact => fact is CombatResolved);

        var escortSeat = answer.Snapshot.PromptSeat;
        Assert.False(string.IsNullOrEmpty(escortSeat));
        var escort = session.Play(escortSeat!, "RO10", "offense", 0);
        Assert.True(escort.Ok, escort.ErrorMessage);
        facts.AddRange(escort.Facts);
        if (escort.Snapshot.Phase == "target")
        {
            escort = session.Target(escortSeat!, escort.Snapshot.LegalTargets[0]);
            Assert.True(escort.Ok, escort.ErrorMessage);
            facts.AddRange(escort.Facts);
        }
        if (!escort.Snapshot.GameOver && escort.Snapshot.CanFinish && escort.Snapshot.PromptSeat == escortSeat)
        {
            escort = session.Finish(escortSeat!);
            Assert.True(escort.Ok, escort.ErrorMessage);
            facts.AddRange(escort.Facts);
        }
        Assert.Contains(facts, fact => fact is UnitMoved moved && moved.FromLane != moved.ToLane);

        var step = escort;
        for (var guard = 0; guard < 48 && !step.Snapshot.GameOver; guard++)
        {
            var seat = step.Snapshot.PromptSeat;
            Assert.False(string.IsNullOrEmpty(seat), step.Snapshot.Phase);
            step = Act(session, seat!, step.Snapshot);
            Assert.True(step.Ok, step.ErrorCode + " " + step.ErrorMessage);
            facts.AddRange(step.Facts);
        }
        Assert.True(step.Snapshot.GameOver);
        Assert.Contains(facts, fact => fact is GameOverFact);
    }

    [Fact]
    public void Mulligan_rejects_a_play()
    {
        var session = GodwovenRulesSession.Open(3, 4);
        var step = session.Play(session.OpeningSeat, "RM01", "offense", 0);
        Assert.False(step.Ok);
        Assert.Equal(Err.Phase, step.ErrorCode);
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
            case "ready":
                var play = Choose(session, seat, snap);
                if (play != null) return play;
                if (snap.CanPass) return session.Pass(seat);
                break;
        }
        if (snap.CanFinish) return session.Finish(seat);
        if (snap.CanPass) return session.Pass(seat);
        return session.Forfeit(seat, "stuck");
    }

    static RulesStep? Choose(GodwovenRulesSession session, string seat, RulesSnapshot snap)
    {
        var hand = seat == "a" ? snap.HandA : snap.HandB;
        var enemy = snap.Units.Any(unit => unit.Owner != seat && unit.Lane == "offense" && unit.Power > 0);
        var ally = snap.Units.Any(unit => unit.Owner == seat && unit.Lane == "offense" && unit.Power > 0);
        var aeneas = hand.FirstOrDefault(card => card.CardId == "RO10" && card.OffenseLegal);
        var striker = hand.FirstOrDefault(card => card.CardId != "RO10" && card.OffenseLegal);
        var mortal = hand.FirstOrDefault(card => card.CardId.StartsWith("RM", StringComparison.Ordinal) && card.OffenseLegal);
        var defense = hand.FirstOrDefault(card => card.DefenseLegal);
        if (aeneas != null && ally) return session.Play(seat, aeneas.CardId, "offense", 0);
        if (striker != null && enemy) return session.Play(seat, striker.CardId, "offense", 0);
        if (mortal != null && !enemy) return session.Play(seat, mortal.CardId, "offense", 0);
        if (defense != null) return session.Play(seat, defense.CardId, "defense", 0);
        return null;
    }
}
