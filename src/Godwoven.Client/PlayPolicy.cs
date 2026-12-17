using System.Text.Json;
using Yggdrasil.Protocol;

namespace Godwoven.Client;

/// <summary>
/// A deterministic v3 seat: it answers a pending choice with the fewest picks allowed (at least one
/// when any is offered), otherwise plays the first legal play, otherwise passes.
/// </summary>
public static class PlayPolicy
{
    public static Envelope? Choose(V3StateView? state)
    {
        if (state == null || state.Over || state.SeatToAct != state.YourSeat) return null;
        if (state.Choice is { } choice && choice.Seat == state.YourSeat)
        {
            var options = choice.Options ?? Array.Empty<int>();
            var count = choice.Min > 0 ? choice.Min : choice.Max > 0 && options.Length > 0 ? 1 : 0;
            count = Math.Min(count, options.Length);
            return Envelope.Command(Msg.V3Choose, new V3ChoosePayload { Picks = options.Take(count).ToArray() });
        }
        if (state.LegalPlays is { Length: > 0 } plays)
        {
            var play = plays[0];
            return Envelope.Command(Msg.V3Play, new V3PlayPayload { CardInstanceId = play.CardInstanceId, Lane = play.Lane, Stance = play.Stance });
        }
        return Envelope.Command(Msg.V3Pass, new EmptyPayload());
    }

    /// <summary>The seat's state carried by a match.v3.state or match.v3.resolved event, or null.</summary>
    public static V3StateView? StateOf(Envelope envelope)
    {
        if (envelope.Type == Msg.V3State) return envelope.ReadPayload<V3StateView>();
        if (envelope.Type == Msg.V3Resolved) return envelope.ReadPayload<V3ResolvedPayload>()?.State;
        return null;
    }
}

public static class ScriptedSeat
{
    public static async Task PlayUntilOver(GodwovenClient client, CancellationToken cancellationToken, TimeSpan? commandTimeout = null)
    {
        // A choice can follow a choice without any new event, so the key includes the open choice.
        string? acted = null;
        await foreach (var envelope in client.Events.ReadAllAsync(cancellationToken))
        {
            if (envelope.Type == Msg.GameOver) return;
            var state = PlayPolicy.StateOf(envelope);
            if (state == null) continue;
            var key = state.EventCount + "|" + (state.Choice == null ? "" : state.Choice.SourceUnitId + ":" + state.Choice.Prompt + ":" + string.Join(",", state.Choice.Options ?? Array.Empty<int>()));
            if (key == acted) continue;
            var choice = PlayPolicy.Choose(state);
            if (choice == null) continue;
            acted = key;
            var result = await client.SendCommandAsync(choice, cancellationToken, commandTimeout);
            if (result.Kind == "error" && choice.Type != Msg.V3Pass && state.Choice == null)
                await client.CommandAsync(Msg.V3Pass, new EmptyPayload(), cancellationToken, commandTimeout);
        }
    }
}
