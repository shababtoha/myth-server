using Yggdrasil.Protocol;

namespace Godwoven.Client;

/// <summary>
/// A deterministic seat for the battle catalog. It mulligans nothing, plays the cheapest legal
/// card, answers target and resurrect prompts, and otherwise passes.
/// </summary>
public static class PlayPolicy
{
    public static Envelope? Choose(MatchView? view)
    {
        if (view == null || !view.AwaitingYou) return null;
        var phase = view.Phase ?? "";
        switch (phase)
        {
            case "mulligan":
                return Envelope.Command(Msg.MatchMulligan, new MulliganPayload { CardIds = Array.Empty<string>() });
            case "target":
            case "banish":
                var target = FirstTarget(view);
                if (target != 0) return Envelope.Command(Msg.MatchTarget, new TargetPayload { UnitId = target });
                if (view.CanFinish) return Envelope.Command(Msg.MatchFinish, new EmptyPayload());
                break;
            case "move":
                return Envelope.Command(Msg.MatchMove, new MovePayload { Retreat = false });
            case "death":
                return Envelope.Command(Msg.MatchSkip, new EmptyPayload());
            case "forecast":
                return Envelope.Command(Msg.MatchForecast, new ForecastPayload { Index = 0, Bottom = false });
            case "discard":
                return Envelope.Command(Msg.MatchDiscard, new DiscardPayload { Index = 0 });
            case "lane":
                return Envelope.Command(Msg.MatchLane, new LanePayload { EngineLane = 0 });
            case "resurrect":
                var revived = FirstTarget(view);
                if (revived != 0)
                    return Envelope.Command(Msg.MatchResurrect, new ResurrectPayload { UnitId = revived, Lane = "offense", Index = 0 });
                break;
            case "ready":
                var play = ChoosePlay(view);
                if (play != null) return play;
                if (view.CanPass) return Envelope.Command(Msg.MatchPass, new EmptyPayload());
                break;
        }
        if (view.CanFinish) return Envelope.Command(Msg.MatchFinish, new EmptyPayload());
        if (view.CanPass) return Envelope.Command(Msg.MatchPass, new EmptyPayload());
        return null;
    }

    static Envelope? ChoosePlay(MatchView view)
    {
        if (view.YourHand == null || view.YourHand.Length == 0) return null;
        HandCard? offense = null;
        HandCard? defense = null;
        var offenseCost = int.MaxValue;
        var defenseCost = int.MaxValue;
        foreach (var card in view.YourHand)
        {
            if (card.OffenseLegal && card.Energy < offenseCost)
            {
                offense = card;
                offenseCost = card.Energy;
            }
            if (card.DefenseLegal && card.Energy < defenseCost)
            {
                defense = card;
                defenseCost = card.Energy;
            }
        }
        if (offense?.CardId != null) return Play(offense.CardId, "offense");
        if (defense?.CardId != null) return Play(defense.CardId, "defense");
        return null;
    }

    static Envelope Play(string cardId, string lane) =>
        Envelope.Command(Msg.MatchPlay, new PlayPayload { CardId = cardId, Lane = lane, Index = 0 });

    static int FirstTarget(MatchView view) =>
        view.LegalTargets is { Length: > 0 } targets ? targets[0] : 0;
}

public static class ScriptedSeat
{
    public static async Task PlayUntilOver(GodwovenClient client, CancellationToken cancellationToken, TimeSpan? commandTimeout = null)
    {
        await foreach (var envelope in client.Events.ReadAllAsync(cancellationToken))
        {
            if (envelope.Type == Msg.GameOver) return;
            if (envelope.Type != Msg.MatchPrompt) continue;
            var view = envelope.ReadPayload<MatchView>();
            var choice = PlayPolicy.Choose(view);
            if (choice == null) continue;
            var result = await client.SendCommandAsync(choice, cancellationToken, commandTimeout);
            if (result.Kind == "error" && view?.CanPass == true)
                await client.CommandAsync(Msg.MatchPass, new EmptyPayload(), cancellationToken, commandTimeout);
        }
    }
}
