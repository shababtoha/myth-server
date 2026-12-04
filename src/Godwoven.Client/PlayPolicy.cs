using System.Text.Json.Nodes;
using Godwoven.Protocol;

namespace Godwoven.Client;

/// <summary>
/// A deterministic seat for the starter Roman deck. It mulligans nothing, strikes when an enemy
/// shares the offense lane, escorts Aeneas's ally across, and otherwise develops or passes.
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
                if (JsonRead.Bool(view, "canPass")) return Envelope.Command(Msg.MatchPass, new JsonObject());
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
        var enemyOffense = Occupied(view, "offense", yours: false);
        var allyOffense = Occupied(view, "offense", yours: true);
        JsonNode? aeneas = null;
        JsonNode? striker = null;
        JsonNode? mortal = null;
        JsonNode? defense = null;
        foreach (var card in hand)
        {
            if (card == null) continue;
            var id = JsonRead.String(card, "cardId") ?? "";
            if (id == "RO10" && JsonRead.Bool(card, "offenseLegal")) aeneas = card;
            if (id != "RO10" && JsonRead.Bool(card, "offenseLegal") && striker == null) striker = card;
            if (id.StartsWith("RM", StringComparison.Ordinal) && JsonRead.Bool(card, "offenseLegal") && mortal == null) mortal = card;
            if (JsonRead.Bool(card, "defenseLegal") && defense == null) defense = card;
        }
        if (aeneas != null && allyOffense)
            return Play(JsonRead.String(aeneas, "cardId")!, "offense");
        if (striker != null && enemyOffense)
            return Play(JsonRead.String(striker, "cardId")!, "offense");
        if (mortal != null && !enemyOffense)
            return Play(JsonRead.String(mortal, "cardId")!, "offense");
        if (defense != null)
            return Play(JsonRead.String(defense, "cardId")!, "defense");
        return null;
    }

    static Envelope Play(string cardId, string lane) =>
        Envelope.Command(Msg.MatchPlay, new JsonObject { ["cardId"] = cardId, ["lane"] = lane, ["index"] = 0 });

    static bool Occupied(JsonNode view, string lane, bool yours)
    {
        if (view["units"] is not JsonArray units) return false;
        foreach (var unit in units)
        {
            if (unit == null) continue;
            if (JsonRead.String(unit, "lane") == lane && JsonRead.Bool(unit, "yours") == yours && JsonRead.Int(unit, "power") > 0)
                return true;
        }
        return false;
    }

    static int FirstTarget(JsonNode view)
    {
        if (view["legalTargets"] is not JsonArray targets || targets.Count == 0) return 0;
        return JsonRead.Number(targets[0], 0);
    }
}

public static class ScriptedSeat
{
    public static async Task PlayUntilOver(GodwovenClient client, CancellationToken cancellationToken)
    {
        await foreach (var envelope in client.Events.ReadAllAsync(cancellationToken))
        {
            if (envelope.Type == Msg.GameOver) return;
            if (envelope.Type != Msg.MatchPrompt || envelope.Payload == null) continue;
            var choice = PlayPolicy.Choose(envelope.Payload);
            if (choice == null) continue;
            var result = await client.CommandAsync(choice.Type, choice.Payload, cancellationToken);
            if (result.Kind == "error" && JsonRead.Bool(envelope.Payload, "canPass"))
                await client.CommandAsync(Msg.MatchPass, new JsonObject(), cancellationToken);
        }
    }
}
