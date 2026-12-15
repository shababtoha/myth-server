using Godwoven.Server.Rules;
using Yggdrasil.Catalog;
using Yggdrasil.Protocol;

namespace Godwoven.Server.Tests;

public class MatchFlowTests
{
    [Fact]
    public void Battle_deck_excludes_the_client_omissions_and_plays_to_the_end()
    {
        var library = BattleLibrary.Current;
        var report = string.Join(Environment.NewLine, library.Omitted.Select(item => $"{item.CardId} {item.Name}: {item.Reason}"));
        var deckIds = library.Factions.SelectMany(faction => faction.Deck.Select(card => card.Id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(library.Factions.Count >= 3, report);
        foreach (var faction in library.Factions)
            Assert.NotEmpty(faction.Deck);
        foreach (var id in BattleLibrary.KeptOutOfBattleDeck)
        {
            Assert.DoesNotContain(id, deckIds);
            Assert.Contains(library.Omitted, item => item.CardId.Equals(id, StringComparison.OrdinalIgnoreCase));
        }
        Assert.DoesNotContain(library.Omitted, item => deckIds.Contains(item.CardId));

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

        var denied = session.Play(other, "GR01", "offense", 0);
        Assert.False(denied.Ok);
        Assert.Equal(Err.NotYourTurn, denied.ErrorCode);

        var step = mulligan;
        for (var guard = 0; guard < 200 && !step.Snapshot.GameOver; guard++)
        {
            var seat = step.Snapshot.PromptSeat;
            Assert.False(string.IsNullOrEmpty(seat), step.Snapshot.Phase + " " + step.Snapshot.Message);
            step = Act(session, seat!, step.Snapshot);
            Assert.True(step.Ok, step.ErrorCode + " " + step.ErrorMessage + " " + step.Snapshot.Message);
            facts.AddRange(step.Facts);
        }
        Assert.True(step.Snapshot.GameOver, report);
        Assert.Equal("rounds", step.Snapshot.Reason);
        Assert.Contains(facts, fact => fact is CardPlayed);
        Assert.Contains(facts, fact => fact is AbilityTriggered);
        Assert.Contains(facts, fact => fact is CombatResolved);
        Assert.Contains(facts, fact => fact is GameOverFact);
    }

    [Fact]
    public void Mulligan_rejects_a_play()
    {
        var session = GodwovenRulesSession.Open(3, 4);
        var step = session.Play(session.OpeningSeat, "GR01", "offense", 0);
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
            case "lane":
                return session.Lane(seat, 0);
            case "resurrect":
                if (snap.LegalTargets.Count > 0) return session.Resurrect(seat, snap.LegalTargets[0], "offense", 0);
                break;
            case "ready":
                var play = Choose(snap, seat);
                if (play != null) return session.Play(seat, play.Value.CardId, play.Value.Lane, 0);
                if (snap.CanPass) return session.Pass(seat);
                break;
        }
        if (snap.CanFinish) return session.Finish(seat);
        if (snap.CanPass) return session.Pass(seat);
        return session.Forfeit(seat, "stuck");
    }

    static (string CardId, string Lane)? Choose(RulesSnapshot snap, string seat)
    {
        var hand = seat == "a" ? snap.HandA : snap.HandB;
        CardFace? offense = null;
        CardFace? defense = null;
        foreach (var card in hand)
        {
            if (card.OffenseLegal && (offense == null || card.Energy < offense.Energy)) offense = card;
            if (card.DefenseLegal && (defense == null || card.Energy < defense.Energy)) defense = card;
        }
        if (offense != null) return (offense.CardId, "offense");
        if (defense != null) return (defense.CardId, "defense");
        return null;
    }
}
