using System.Text.Json;
using System.Text.Json.Serialization;
using Yggdrasil.Protocol;
using Yggdrasil.Rules.Mythic;

namespace Godwoven.Server.Matches;

/// <summary>
/// Server-side v3 messages that Yggdrasil.Protocol does not define yet: the match header, the play
/// clock, and the resume result. Candidates to move into Yggdrasil.Protocol once the client settles.
/// </summary>
public static class V3Msg
{
    public const string Started = "match.v3.started";
    public const string Clock = "match.v3.clock";
    /// <summary>Server to each person before a match: pick your two patron Gods (V3PickPayload). Picks are blind.</summary>
    public const string Pick = "match.v3.pick";
    /// <summary>Server to both seats when a seat locks a pick. It says who has picked, never what.</summary>
    public const string Picked = "match.v3.picked";
    /// <summary>Server to both seats when the pick ends without a match, for example because a player left.</summary>
    public const string PickCancelled = "match.v3.pick_cancelled";
}

public sealed class V3MatchSeat
{
    public int Index { get; set; }
    public string Seat { get; set; } = "";
    public string? PlayerId { get; set; }
    public string? Name { get; set; }
    public string? Faction { get; set; }
    /// <summary>Patron God ids: [0] Offense lane, [1] Defense lane.</summary>
    public string[]? Patrons { get; set; }
    /// <summary>True when the seat did not pick in time and got its faction's starter pair.</summary>
    public bool AutoPicked { get; set; }
    public bool IsAi { get; set; }
}

public sealed class V3MatchInfo
{
    public string? MatchId { get; set; }
    public string? Mode { get; set; }
    public string? Catalog { get; set; }
    public int YourSeat { get; set; }
    public int RoundsToWin { get; set; } = MythicMatch.RoundsToWin;
    public int MaxRounds { get; set; } = MythicMatch.MaxRounds;
    public int PlaySeconds { get; set; }
    public V3MatchSeat[]? Seats { get; set; }
}

public sealed class V3ClockPayload
{
    /// <summary>The seat whose input the clock is waiting for, or -1 when no clock runs.</summary>
    public int SeatToAct { get; set; } = -1;
    public int Seconds { get; set; }
    public string? Deadline { get; set; }
    public int ActionIndex { get; set; }
}

public sealed class V3ResumeResult
{
    public string? MatchId { get; set; }
    public string? YourSeat { get; set; }
    public int SeatIndex { get; set; }
    public long CurrentSeq { get; set; }
    public V3MatchInfo? Info { get; set; }
    public V3StateView? State { get; set; }
    public V3ClockPayload? Clock { get; set; }
    public Envelope[]? Events { get; set; }
    /// <summary>Set instead of Info, State and Clock while the patron pick is still open.</summary>
    public V3PickPayload? Pick { get; set; }
}

/// <summary>match.v3.pick: what one person may pick. The opponent's faction and picks stay hidden until match.v3.started.</summary>
public sealed class V3PickPayload
{
    public string? MatchId { get; set; }
    public string? Mode { get; set; }
    public string? YourSeat { get; set; }
    public int SeatIndex { get; set; }
    /// <summary>Your faction. Patrons must be two different Gods of it.</summary>
    public string? Faction { get; set; }
    /// <summary>Every God of your faction, the choices for both lanes.</summary>
    public string[]? Gods { get; set; }
    /// <summary>The pair you get if you don't pick in time.</summary>
    public V3PatronPicksPayload? Starter { get; set; }
    public int Seconds { get; set; }
    public string? Deadline { get; set; }
    /// <summary>Your current pick, if you have sent one. You can change it until both seats have picked.</summary>
    public V3PatronPicksPayload? Current { get; set; }
    /// <summary>The saved deck of your current pick, if you picked with a deckId.</summary>
    public string? DeckId { get; set; }
    public PlayerRef? Opponent { get; set; }
    public bool Rematch { get; set; }
    public string? PreviousMatchId { get; set; }
}

/// <summary>match.v3.picked: which seats have picked so far. Never what they picked.</summary>
public sealed class V3PickedPayload
{
    public string? MatchId { get; set; }
    public string? Seat { get; set; }
    public int SeatIndex { get; set; }
    /// <summary>[seat a, seat b].</summary>
    public bool[]? Picked { get; set; }
}

/// <summary>match.v3.pick_cancelled: the pick closed without a match.</summary>
public sealed class V3PickCancelledPayload
{
    public string? MatchId { get; set; }
    /// <summary>"left" or "server_restart".</summary>
    public string? Reason { get; set; }
    /// <summary>The seat that left, if any.</summary>
    public string? Seat { get; set; }
}

/// <summary>Optional "faction" on queue.join, room.create and room.join.</summary>
public sealed class FactionChoice
{
    public string? Faction { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(V3MatchInfo))]
[JsonSerializable(typeof(V3ClockPayload))]
[JsonSerializable(typeof(V3ResumeResult))]
[JsonSerializable(typeof(FactionChoice))]
[JsonSerializable(typeof(V3PickPayload))]
[JsonSerializable(typeof(V3PickedPayload))]
[JsonSerializable(typeof(V3PickCancelledPayload))]
public partial class V3JsonContext : JsonSerializerContext { }

public static class V3Wire
{
    public static JsonElement Element(V3MatchInfo value) => JsonSerializer.SerializeToElement(value, V3JsonContext.Default.V3MatchInfo);
    public static JsonElement Element(V3ClockPayload value) => JsonSerializer.SerializeToElement(value, V3JsonContext.Default.V3ClockPayload);
    public static JsonElement Element(V3ResumeResult value) => JsonSerializer.SerializeToElement(value, V3JsonContext.Default.V3ResumeResult);
    public static JsonElement Element(V3PickPayload value) => JsonSerializer.SerializeToElement(value, V3JsonContext.Default.V3PickPayload);
    public static JsonElement Element(V3PickedPayload value) => JsonSerializer.SerializeToElement(value, V3JsonContext.Default.V3PickedPayload);
    public static JsonElement Element(V3PickCancelledPayload value) => JsonSerializer.SerializeToElement(value, V3JsonContext.Default.V3PickCancelledPayload);

    public static Envelope Event(string type, JsonElement payload, long? seq, string? matchId) => new()
    {
        V = Yggdrasil.Protocol.Protocol.Version,
        Kind = Kind.Event,
        Type = type,
        Seq = seq,
        MatchId = matchId,
        Payload = payload
    };

    public static Envelope Result(string id, string type, JsonElement payload, string? matchId) => new()
    {
        V = Yggdrasil.Protocol.Protocol.Version,
        Kind = Kind.Result,
        Type = type,
        Id = id,
        MatchId = matchId,
        Payload = payload
    };

    /// <summary>
    /// Reads an optional "faction" from a command payload. False when one is given but is not a v3 faction.
    /// A missing faction is null, which means random.
    /// </summary>
    public static bool TryFaction(JsonElement? payload, out string? faction)
    {
        faction = null;
        if (payload is not { ValueKind: JsonValueKind.Object } element) return true;
        if (!element.TryGetProperty("faction", out var value) || value.ValueKind == JsonValueKind.Null) return true;
        if (value.ValueKind != JsonValueKind.String) return false;
        if (string.IsNullOrWhiteSpace(value.GetString())) return true;
        faction = NormalizeFaction(value.GetString());
        return faction != null;
    }

    public static string? NormalizeFaction(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        foreach (var faction in MythicDecks.Factions)
            if (string.Equals(faction, raw.Trim(), StringComparison.OrdinalIgnoreCase)) return faction;
        return null;
    }

    public static string SeatName(int seat) => seat == 0 ? "a" : "b";

    public static int SeatIndex(string seat) => seat == "a" ? 0 : 1;
}
