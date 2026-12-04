using System.Text.Json.Nodes;
using Godwoven.Protocol;

namespace Godwoven.Client;

/// <summary>
/// A deterministic seat for the battle catalog. It mulligans nothing, plays the cheapest legal
/// card, answers target and resurrect prompts, and otherwise passes.
/// </summary>
public static class PlayPolicy
{
    public static Envelope? Choose(JsonNode view)
    {
        if (!JsonRead.Bool(view, "awaitingYou")) return null;
        var phase = JsonRead.String(view, "phase") ?? "";
        switch (phase)
        {
            case "mulligan":
                return Envelope.Command(Msg.MatchMulligan, new JsonObject { ["cardIds"] = new JsonArray() });
            case "target":
            case "banish":
                var target = FirstTarget(view);
                if (target != 0) return Envelope.Command(Msg.MatchTarget, new JsonObject { ["unitId"] = target });
                if (JsonRead.Bool(view, "canFinish")) return Envelope.Command(Msg.MatchFinish, new JsonObject());
                break;
            case "move":
                return Envelope.Command(Msg.MatchMove, new JsonObject { ["retreat"] = false });
            case "death":
                return Envelope.Command(Msg.MatchSkip, new JsonObject());
            case "forecast":
                return Envelope.Command(Msg.MatchForecast, new JsonObject { ["index"] = 0, ["bottom"] = false });
            case "discard":
                return Envelope.Command(Msg.MatchDiscard, new JsonObject { ["index"] = 0 });
            case "resurrect":
                var revived = FirstTarget(view);
                if (revived != 0)
                    return Envelope.Command(Msg.MatchResurrect, new JsonObject { ["unitId"] = revived, ["lane"] = "offense", ["index"] = 0 });
                break;
            case "ready":
                var play = ChoosePlay(view);
                if (play != null) return play;
                if (JsonRead.Bool(view, "canPass")) return Envelope.Command(Msg.MatchPass, new JsonObject());
                break;
        }
        if (JsonRead.Bool(view, "canFinish")) return Envelope.Command(Msg.MatchFinish, new JsonObject());
        if (JsonRead.Bool(view, "canPass")) return Envelope.Command(Msg.MatchPass, new JsonObject());
        return null;
    }

    static Envelope? ChoosePlay(JsonNode view)
    {
        if (view["yourHand"] is not JsonArray hand) return null;
        JsonNode? offense = null;
        JsonNode? defense = null;
        var offenseCost = int.MaxValue;
        var defenseCost = int.MaxValue;
        foreach (var card in hand)
        {
            if (card == null) continue;
            var cost = JsonRead.Int(card, "energy");
            if (JsonRead.Bool(card, "offenseLegal") && cost < offenseCost)
            {
                offense = card;
                offenseCost = cost;
            }
            if (JsonRead.Bool(card, "defenseLegal") && cost < defenseCost)
            {
                defense = card;
                defenseCost = cost;
            }
        }
        if (offense != null) return Play(JsonRead.String(offense, "cardId")!, "offense");
        if (defense != null) return Play(JsonRead.String(defense, "cardId")!, "defense");
        return null;
    }

    static Envelope Play(string cardId, string lane) =>
        Envelope.Command(Msg.MatchPlay, new JsonObject { ["cardId"] = cardId, ["lane"] = lane, ["index"] = 0 });

    static int FirstTarget(JsonNode view)
    {
        if (view["legalTargets"] is not JsonArray targets || targets.Count == 0) return 0;
        return JsonRead.Number(targets[0], 0);
    }
}

public static class ScriptedSeat
{
    public static async Task PlayUntilOver(GodwovenClient client, CancellationToken cancellationToken, TimeSpan? commandTimeout = null)
    {
        await foreach (var envelope in client.Events.ReadAllAsync(cancellationToken))
        {
            if (envelope.Type == Msg.GameOver) return;
            if (envelope.Type != Msg.MatchPrompt || envelope.Payload == null) continue;
            var choice = PlayPolicy.Choose(envelope.Payload);
            if (choice == null) continue;
            var result = await client.CommandAsync(choice.Type, choice.Payload, cancellationToken, commandTimeout);
            if (result.Kind == "error" && JsonRead.Bool(envelope.Payload, "canPass"))
                await client.CommandAsync(Msg.MatchPass, new JsonObject(), cancellationToken, commandTimeout);
        }
    }
}
