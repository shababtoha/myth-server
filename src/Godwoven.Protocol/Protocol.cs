using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Godwoven.Protocol;

/// <summary>
/// Wire contract shared by the server, the CLI, and the tests.
/// The human-readable specification is docs/PROTOCOL.md.
/// </summary>
public static class Protocol
{
    public const int Version = 1;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static string Serialize(Envelope envelope) => JsonSerializer.Serialize(envelope, Json);

    public static Envelope? Deserialize(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<Envelope>(json, Json);
    }
}

public static class Msg
{
    public const string SessionHello = "session.hello";
    public const string SessionWelcome = "session.welcome";
    public const string SessionPing = "session.ping";
    public const string SessionPong = "session.pong";
    public const string SessionResume = "session.resume";
    public const string SessionBye = "session.bye";

    public const string QueueJoin = "queue.join";
    public const string QueueLeave = "queue.leave";
    public const string QueueMatched = "queue.matched";

    public const string RoomCreate = "room.create";
    public const string RoomJoin = "room.join";
    public const string RoomLeave = "room.leave";
    public const string RoomStart = "room.start";
    public const string RoomUpdated = "room.updated";
    public const string RoomStarted = "room.started";

    public const string MatchStarted = "match.started";
    public const string MatchState = "match.state";
    public const string MatchPrompt = "match.prompt";
    public const string MatchMulligan = "match.mulligan";
    public const string MatchPlay = "match.play";
    public const string MatchTarget = "match.target";
    public const string MatchFinish = "match.finish";
    public const string MatchMove = "match.move";
    public const string MatchResurrect = "match.resurrect";
    public const string MatchForecast = "match.forecast";
    public const string MatchDiscard = "match.discard";
    public const string MatchSkip = "match.skip";
    public const string MatchPass = "match.pass";
    public const string MatchForfeit = "match.forfeit";
    public const string MatchConcede = "match.concede";
    public const string MatchLeave = "match.leave";
    public const string MatchRematch = "match.rematch";

    public const string CardPlayed = "match.card_played";
    public const string UnitMoved = "match.unit_moved";
    public const string CombatResolved = "match.combat_resolved";
    public const string AbilityTriggered = "match.ability_triggered";
    public const string TurnStarted = "match.turn_started";
    public const string TurnEnded = "match.turn_ended";
    public const string RoundAdvanced = "match.round_advanced";
    public const string MulliganResolved = "match.mulligan_resolved";
    public const string GameOver = "match.game_over";
    public const string OpponentDisconnected = "match.opponent_disconnected";
    public const string OpponentReconnected = "match.opponent_reconnected";
    public const string RematchRequested = "match.rematch_requested";
    public const string RematchDeclined = "match.rematch_declined";
    public const string RematchTimeout = "match.rematch_timeout";
}

public static class Err
{
    public const string BadMessage = "BAD_MESSAGE";
    public const string UnsupportedVersion = "UNSUPPORTED_VERSION";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string RateLimited = "RATE_LIMITED";
    public const string Payload = "PAYLOAD_INVALID";
    public const string NotYourTurn = "NOT_YOUR_TURN";
    public const string Illegal = "ILLEGAL_ACTION";
    public const string Phase = "WRONG_PHASE";
    public const string NotInMatch = "NOT_IN_MATCH";
    public const string AlreadyQueued = "ALREADY_QUEUED";
    public const string AlreadyInMatch = "ALREADY_IN_MATCH";
    public const string AlreadyInRoom = "ALREADY_IN_ROOM";
    public const string RoomNotFound = "ROOM_NOT_FOUND";
    public const string RoomFull = "ROOM_FULL";
    public const string NotHost = "NOT_HOST";
    public const string UnknownType = "UNKNOWN_TYPE";
    public const string Draining = "DRAINING";
    public const string DisplayName = "DISPLAY_NAME";
}

public sealed class Envelope
{
    public int V { get; set; } = Protocol.Version;
    public string Kind { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Id { get; set; }
    public long? Seq { get; set; }
    public string? MatchId { get; set; }
    public JsonNode? Payload { get; set; }

    public static Envelope Command(string type, JsonNode? payload, string? id = null) => new()
    {
        Kind = "command",
        Type = type,
        Id = id ?? Guid.NewGuid().ToString("N"),
        Payload = payload
    };

    public static Envelope Result(string id, string type, JsonNode? payload, string? matchId = null) => new()
    {
        Kind = "result",
        Type = type,
        Id = id,
        MatchId = matchId,
        Payload = payload
    };

    public static Envelope Event(string type, JsonNode? payload, long? seq = null, string? matchId = null) => new()
    {
        Kind = "event",
        Type = type,
        Seq = seq,
        MatchId = matchId,
        Payload = payload
    };

    public static Envelope Error(string? id, string code, string message, string? matchId = null) => new()
    {
        Kind = "error",
        Type = "error",
        Id = id,
        MatchId = matchId,
        Payload = new JsonObject
        {
            ["code"] = code,
            ["message"] = message
        }
    };
}

public static class JsonRead
{
    public static string? String(JsonNode? node, string name)
    {
        var value = node?[name];
        if (value is null) return null;
        if (value is JsonValue json && json.TryGetValue<string>(out var text)) return text;
        return null;
    }

    public static int Int(JsonNode? node, string name, int fallback = 0)
    {
        var value = node?[name];
        return Number(value, fallback);
    }

    public static int Number(JsonNode? value, int fallback = 0)
    {
        if (value is not JsonValue json) return fallback;
        if (json.TryGetValue<int>(out var number)) return number;
        if (json.TryGetValue<long>(out var wide) && wide <= int.MaxValue && wide >= int.MinValue) return (int)wide;
        if (json.TryGetValue<double>(out var real) && real <= int.MaxValue && real >= int.MinValue) return (int)real;
        return fallback;
    }

    public static long Long(JsonNode? node, string name, long fallback = 0)
    {
        var value = node?[name];
        if (value is JsonValue json && json.TryGetValue<long>(out var number)) return number;
        if (value is JsonValue jsonInt && jsonInt.TryGetValue<int>(out var small)) return small;
        return fallback;
    }

    public static bool Bool(JsonNode? node, string name, bool fallback = false)
    {
        var value = node?[name];
        if (value is JsonValue json && json.TryGetValue<bool>(out var flag)) return flag;
        return fallback;
    }

    public static IReadOnlyList<string> Strings(JsonNode? node, string name)
    {
        if (node?[name] is not JsonArray array) return Array.Empty<string>();
        var list = new List<string>(array.Count);
        foreach (var item in array)
        {
            if (item is JsonValue json && json.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
                list.Add(text);
        }
        return list;
    }
}
