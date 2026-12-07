using System.Threading.Channels;
using Godwoven.Protocol;
using Codec = Godwoven.Protocol.Protocol;
using Godwoven.Server.Auth;
using Godwoven.Server.Matchmaking;
using Godwoven.Server.Observability;
using Godwoven.Server.Rooms;
using Godwoven.Persistence;
using Godwoven.Server.Stores;
using Microsoft.Extensions.Options;
using System.Text.Json.Nodes;

namespace Godwoven.Server.Matches;

public interface IGameCoordinator
{
    Task<PlayerRecord> AuthenticateAsync(TokenIdentity identity, CancellationToken cancellationToken = default);
    JsonObject Welcome(string playerId);
    Task<Envelope> CommandAsync(PlayerRecord player, string type, string id, JsonNode? payload, ChannelWriter<Envelope> sink, CancellationToken ct);
    Task DisconnectedAsync(string playerId);
    Task SweepAsync();
    Task RebindAsync(string playerId, ChannelWriter<Envelope> sink, CancellationToken ct);
}

public sealed class GameCoordinator : IGameCoordinator
{
    sealed class Presence
    {
        public required PlayerRecord Player;
        public string? QueueMode;
        public string? RoomCode;
        public string? MatchId;
        public string? RematchId;
        public ChannelWriter<Envelope>? Sink;
    }

    sealed class RematchOffer
    {
        public required string MatchId;
        public required string Mode;
        public required PlayerRecord First;
        public required PlayerRecord Second;
        public DateTimeOffset ExpiresAt;
        public bool FirstAccepted;
        public bool SecondAccepted;
        public bool Closed;
        public CancellationTokenSource Timer = new();
    }

    readonly IPlayerRepository _players;
    readonly IMatchJournal _journal;
    readonly IMatchmaker _matchmaker;
    readonly IRoomBook _rooms;
    readonly ServerOptions _options;
    readonly IClock _clock;
    readonly ServerMetrics _metrics;
    readonly ILogger<GameCoordinator> _logger;
    readonly Dictionary<string, Presence> _presence = new(StringComparer.Ordinal);
    readonly Dictionary<string, MatchActor> _matches = new(StringComparer.Ordinal);
    readonly Dictionary<string, RematchOffer> _rematches = new(StringComparer.Ordinal);
    readonly object _gate = new();
    int _seeds;

    public GameCoordinator(
        IPlayerRepository players,
        IMatchJournal journal,
        IMatchmaker matchmaker,
        IRoomBook rooms,
        IOptions<ServerOptions> options,
        IClock clock,
        ServerMetrics metrics,
        ILogger<GameCoordinator> logger)
    {
        _players = players;
        _journal = journal;
        _matchmaker = matchmaker;
        _rooms = rooms;
        _options = options.Value;
        _clock = clock;
        _metrics = metrics;
        _logger = logger;
    }

    public async Task<PlayerRecord> AuthenticateAsync(TokenIdentity identity, CancellationToken cancellationToken = default)
    {
        var player = await _players.GetOrCreateAsync(identity, cancellationToken);
        lock (_gate)
        {
            if (_presence.TryGetValue(player.Id, out var presence)) presence.Player = player;
            else _presence[player.Id] = new Presence { Player = player };
        }
        return player;
    }

    public JsonObject Welcome(string playerId)
    {
        lock (_gate)
        {
            var presence = Require(playerId);
            return new JsonObject
            {
                ["playerId"] = presence.Player.Id,
                ["displayName"] = presence.Player.DisplayName,
                ["rating"] = presence.Player.Rating,
                ["protocol"] = Codec.Version,
                ["heartbeatSeconds"] = _options.HeartbeatIntervalSeconds,
                ["matchId"] = presence.MatchId,
                ["rematchMatchId"] = presence.RematchId,
                ["roomCode"] = presence.RoomCode,
                ["queued"] = presence.QueueMode
            };
        }
    }

    public async Task<Envelope> CommandAsync(PlayerRecord player, string type, string id, JsonNode? payload, ChannelWriter<Envelope> sink, CancellationToken ct)
    {
        if (_metrics.Draining) return Envelope.Error(id, Err.Draining, "The server is shutting down.");
        Bind(player.Id, sink);
        try
        {
            var result = type switch
            {
                Msg.SessionPing => Envelope.Result(id, Msg.SessionPong, new JsonObject { ["nonce"] = JsonRead.String(payload, "nonce") }),
                Msg.SessionPong => Envelope.Result(id, Msg.SessionPong, new JsonObject { ["ok"] = true }),
                Msg.SessionResume => await ResumeAsync(player.Id, id, payload, sink, ct),
                Msg.QueueJoin => await JoinQueueAsync(player, id, JsonRead.String(payload, "mode"), sink, ct),
                Msg.QueueLeave => LeaveQueue(player.Id, id),
                Msg.RoomCreate => CreateRoom(player, id),
                Msg.RoomJoin => JoinRoom(player, id, JsonRead.String(payload, "code") ?? ""),
                Msg.RoomLeave => LeaveRoom(player.Id, id),
                Msg.RoomStart => await StartRoomAsync(player, id, sink, ct),
                Msg.MatchRematch => await RematchAsync(player, id, ct),
                Msg.MatchLeave or Msg.MatchConcede => await LeaveOrConcedeAsync(player, type, id, payload, ct),
                Msg.MatchMulligan or Msg.MatchPlay or Msg.MatchTarget or Msg.MatchFinish or Msg.MatchMove
                    or Msg.MatchResurrect or Msg.MatchForecast or Msg.MatchDiscard or Msg.MatchSkip
                    or Msg.MatchPass or Msg.MatchForfeit => await MatchCommandAsync(player.Id, type, id, payload, ct),
                _ => Envelope.Error(id, Err.UnknownType, "Unknown message type " + type + ".")
            };
            if (result.Kind == "error")
            {
                var code = JsonRead.String(result.Payload, "code") ?? Err.Illegal;
                _metrics.CommandRejected(code);
                _logger.LogDebug("Rejected {Type} for {PlayerId}: {Code}", type, player.Id, code);
            }
            else _metrics.CommandAccepted(type);
            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Command {Type} failed for {PlayerId}", type, player.Id);
            _metrics.CommandRejected(Err.BadMessage);
            return Envelope.Error(id, Err.BadMessage, "The server could not complete that command.");
        }
    }

    public async Task DisconnectedAsync(string playerId)
    {
        string? matchId;
        string? roomCode;
        lock (_gate)
        {
            if (!_presence.TryGetValue(playerId, out var presence)) return;
            presence.Sink = null;
            if (presence.QueueMode != null)
            {
                _matchmaker.Leave(playerId);
                presence.QueueMode = null;
                _metrics.QueueDepth(_matchmaker.Count());
            }
            roomCode = presence.RoomCode;
            matchId = presence.MatchId;
            if (matchId == null && presence.RematchId != null)
                CloseRematch(presence.RematchId, "disconnected", playerId);
            if (roomCode != null && matchId == null)
            {
                var room = _rooms.FindByPlayer(playerId);
                var otherId = room == null ? null : room.Host.Id == playerId ? room.Guest?.Id : room.Host.Id;
                _rooms.Leave(playerId, out var remaining);
                presence.RoomCode = null;
                if (otherId != null && _presence.TryGetValue(otherId, out var other))
                {
                    if (remaining == null) other.RoomCode = null;
                    var payload = remaining == null
                        ? new JsonObject { ["closed"] = true, ["code"] = roomCode }
                        : RoomPayload(remaining);
                    other.Sink?.TryWrite(Envelope.Event(Msg.RoomUpdated, payload));
                }
            }
        }
        if (matchId != null && _matches.TryGetValue(matchId, out var match))
            await match.DetachAsync(playerId, CancellationToken.None);
    }

    public async Task SweepAsync()
    {
        IReadOnlyList<Pairing> pairs;
        lock (_gate) pairs = _matchmaker.Sweep();
        foreach (var pair in pairs)
            await BeginMatchAsync(pair.First.Player, pair.Second.Player, pair.Mode, CancellationToken.None);
        _metrics.QueueDepth(_matchmaker.Count());
    }

    async Task<Envelope> JoinQueueAsync(PlayerRecord player, string id, string? mode, ChannelWriter<Envelope> sink, CancellationToken ct)
    {
        Pairing? pairing;
        lock (_gate)
        {
            var presence = Require(player.Id);
            presence.Sink = sink;
            if (presence.RematchId != null) CloseRematch(presence.RematchId, "queued", player.Id);
            if (presence.MatchId != null) return Envelope.Error(id, Err.AlreadyInMatch, "Leave the current match before queueing.", presence.MatchId);
            if (presence.RoomCode != null) return Envelope.Error(id, Err.AlreadyInRoom, "Leave the friend room before queueing.");
            if (presence.QueueMode != null) return Envelope.Error(id, Err.AlreadyQueued, "You are already in a queue.");
            try
            {
                pairing = _matchmaker.Join(player, mode ?? "casual");
            }
            catch (InvalidOperationException)
            {
                return Envelope.Error(id, Err.AlreadyQueued, "You are already in a queue.");
            }
            presence.QueueMode = Matchmaker.Normalize(mode);
            _metrics.QueueDepth(_matchmaker.Count());
            if (pairing == null)
                return Envelope.Result(id, Msg.QueueJoin, new JsonObject { ["queued"] = true, ["mode"] = presence.QueueMode });
            presence.QueueMode = null;
            PresenceOf(pairing.First.Player.Id).QueueMode = null;
        }
        var matchId = await BeginMatchAsync(pairing!.First.Player, pairing.Second.Player, pairing.Mode, ct);
        return Envelope.Result(id, Msg.QueueJoin, new JsonObject { ["queued"] = false, ["matched"] = true, ["matchId"] = matchId, ["mode"] = pairing.Mode }, matchId);
    }

    Envelope LeaveQueue(string playerId, string id)
    {
        lock (_gate)
        {
            var presence = Require(playerId);
            var left = _matchmaker.Leave(playerId);
            presence.QueueMode = null;
            _metrics.QueueDepth(_matchmaker.Count());
            return Envelope.Result(id, Msg.QueueLeave, new JsonObject { ["left"] = left });
        }
    }

    Envelope CreateRoom(PlayerRecord player, string id)
    {
        lock (_gate)
        {
            var presence = Require(player.Id);
            if (presence.MatchId != null) return Envelope.Error(id, Err.AlreadyInMatch, "You are in a match.");
            if (presence.QueueMode != null) return Envelope.Error(id, Err.AlreadyQueued, "Leave the queue before creating a room.");
            if (presence.RoomCode != null) return Envelope.Error(id, Err.AlreadyInRoom, "You are already in a room.");
            FriendRoom room;
            try { room = _rooms.Create(player); }
            catch (InvalidOperationException) { return Envelope.Error(id, Err.AlreadyInRoom, "You are already in a room."); }
            presence.RoomCode = room.Code;
            return Envelope.Result(id, Msg.RoomCreate, RoomPayload(room));
        }
    }

    Envelope JoinRoom(PlayerRecord player, string id, string code)
    {
        lock (_gate)
        {
            var presence = Require(player.Id);
            if (presence.MatchId != null) return Envelope.Error(id, Err.AlreadyInMatch, "You are in a match.");
            if (presence.QueueMode != null) return Envelope.Error(id, Err.AlreadyQueued, "Leave the queue before joining a room.");
            if (presence.RoomCode != null) return Envelope.Error(id, Err.AlreadyInRoom, "You are already in a room.");
            if (!_rooms.Join(player, code, out var room, out var error))
            {
                var (codeName, message) = error switch
                {
                    "full" => (Err.RoomFull, "That room already has two players."),
                    "already-in-room" => (Err.AlreadyInRoom, "You are already in a room."),
                    "host" => (Err.AlreadyInRoom, "You are already the host of that room."),
                    _ => (Err.RoomNotFound, "No room uses that code.")
                };
                return Envelope.Error(id, codeName, message);
            }
            presence.RoomCode = room!.Code;
            Require(room.Host.Id).Sink?.TryWrite(Envelope.Event(Msg.RoomUpdated, RoomPayload(room)));
            return Envelope.Result(id, Msg.RoomJoin, RoomPayload(room));
        }
    }

    Envelope LeaveRoom(string playerId, string id)
    {
        lock (_gate)
        {
            var presence = Require(playerId);
            if (presence.MatchId != null) return Envelope.Error(id, Err.AlreadyInMatch, "The match has already started.");
            var room = _rooms.FindByPlayer(playerId);
            var otherId = room == null ? null : room.Host.Id == playerId ? room.Guest?.Id : room.Host.Id;
            _rooms.Leave(playerId, out var remaining);
            presence.RoomCode = null;
            if (otherId != null && _presence.TryGetValue(otherId, out var other))
            {
                if (remaining == null) other.RoomCode = null;
                var note = remaining == null
                    ? new JsonObject { ["closed"] = true, ["code"] = room?.Code }
                    : RoomPayload(remaining);
                other.Sink?.TryWrite(Envelope.Event(Msg.RoomUpdated, note));
            }
            return Envelope.Result(id, Msg.RoomLeave, new JsonObject { ["left"] = true });
        }
    }

    async Task<Envelope> StartRoomAsync(PlayerRecord player, string id, ChannelWriter<Envelope> sink, CancellationToken ct)
    {
        PlayerRecord? guest;
        lock (_gate)
        {
            var presence = Require(player.Id);
            presence.Sink = sink;
            var room = _rooms.FindByPlayer(player.Id);
            if (room == null) return Envelope.Error(id, Err.RoomNotFound, "You are not in a room.");
            if (room.Host.Id != player.Id) return Envelope.Error(id, Err.NotHost, "Only the host can start the match.");
            if (room.Guest == null) return Envelope.Error(id, Err.RoomFull, "Wait for a friend to join.");
            guest = room.Guest;
            _rooms.Leave(player.Id, out _);
            _rooms.Leave(guest.Id, out _);
            presence.RoomCode = null;
            Require(guest.Id).RoomCode = null;
        }
        var matchId = await BeginMatchAsync(player, guest!, "private", ct);
        return Envelope.Result(id, Msg.RoomStart, new JsonObject { ["matchId"] = matchId, ["mode"] = "private" }, matchId);
    }

    async Task<Envelope> MatchCommandAsync(string playerId, string type, string id, JsonNode? payload, CancellationToken ct)
    {
        MatchActor? match;
        lock (_gate)
        {
            var presence = Require(playerId);
            if (presence.MatchId == null || !_matches.TryGetValue(presence.MatchId, out match))
                return Envelope.Error(id, Err.NotInMatch, "You are not in a match.");
        }
        var step = await match.CommandAsync(playerId, type, payload, ct);
        if (!step.Ok) return Envelope.Error(id, step.ErrorCode, step.ErrorMessage, match.Id);
        return Envelope.Result(id, type, new JsonObject { ["accepted"] = true }, match.Id);
    }

    async Task<Envelope> LeaveOrConcedeAsync(PlayerRecord player, string type, string id, JsonNode? payload, CancellationToken ct)
    {
        string? rematchId;
        lock (_gate)
        {
            var presence = Require(player.Id);
            if (presence.MatchId != null) rematchId = null;
            else if (presence.RematchId != null) rematchId = presence.RematchId;
            else return Envelope.Error(id, Err.NotInMatch, "You are not in a match.");
        }
        if (rematchId != null)
        {
            CloseRematch(rematchId, type == Msg.MatchConcede ? "concede" : "left", player.Id);
            return Envelope.Result(id, type, new JsonObject { ["accepted"] = true, ["rematch"] = false }, rematchId);
        }
        return await MatchCommandAsync(player.Id, type, id, payload, ct);
    }

    async Task<Envelope> RematchAsync(PlayerRecord player, string id, CancellationToken ct)
    {
        PlayerRecord? first = null;
        PlayerRecord? second = null;
        string? mode = null;
        string? previous = null;
        lock (_gate)
        {
            var presence = Require(player.Id);
            if (presence.MatchId != null)
                return Envelope.Error(id, Err.Phase, "Finish the current match before asking for a rematch.");
            if (presence.RematchId == null || !_rematches.TryGetValue(presence.RematchId, out var offer) || offer.Closed)
                return Envelope.Error(id, Err.Phase, "There is no open rematch for this match.");
            var seatA = offer.First.Id == player.Id;
            if (!seatA && offer.Second.Id != player.Id)
                return Envelope.Error(id, Err.NotInMatch, "You are not in that rematch.");
            if (seatA) offer.FirstAccepted = true;
            else offer.SecondAccepted = true;
            var both = offer.FirstAccepted && offer.SecondAccepted;
            Notify(offer, Msg.RematchRequested, new JsonObject
            {
                ["matchId"] = offer.MatchId,
                ["seat"] = seatA ? "a" : "b",
                ["playerId"] = player.Id,
                ["displayName"] = player.DisplayName,
                ["name"] = player.DisplayName,
                ["expiresAt"] = offer.ExpiresAt.ToString("O")
            });
            if (!both)
            {
                return Envelope.Result(id, Msg.MatchRematch, new JsonObject
                {
                    ["accepted"] = true,
                    ["waiting"] = true,
                    ["matchId"] = offer.MatchId,
                    ["expiresAt"] = offer.ExpiresAt.ToString("O")
                }, offer.MatchId);
            }
            offer.Closed = true;
            offer.Timer.Cancel();
            _rematches.Remove(offer.MatchId);
            ClearRematch(offer.First.Id, offer.MatchId);
            ClearRematch(offer.Second.Id, offer.MatchId);
            first = offer.First;
            second = offer.Second;
            mode = offer.Mode;
            previous = offer.MatchId;
        }
        var matchId = await BeginMatchAsync(first!, second!, mode!, ct, previous);
        return Envelope.Result(id, Msg.MatchRematch, new JsonObject
        {
            ["accepted"] = true,
            ["waiting"] = false,
            ["matched"] = true,
            ["matchId"] = matchId,
            ["previousMatchId"] = previous
        }, matchId);
    }

    async Task<Envelope> ResumeAsync(string playerId, string id, JsonNode? payload, ChannelWriter<Envelope> sink, CancellationToken ct)
    {
        MatchActor? match;
        lock (_gate)
        {
            var presence = Require(playerId);
            presence.Sink = sink;
            if (presence.MatchId == null || !_matches.TryGetValue(presence.MatchId, out match))
                return Envelope.Error(id, Err.NotInMatch, "You have no match to resume.");
        }
        var after = JsonRead.Long(payload, "afterSeq");
        var attached = await match.AttachAsync(playerId, after, sink, ct);
        var events = new JsonArray();
        foreach (var envelope in attached.Events)
        {
            events.Add(new JsonObject
            {
                ["v"] = envelope.V,
                ["kind"] = envelope.Kind,
                ["type"] = envelope.Type,
                ["seq"] = envelope.Seq,
                ["matchId"] = envelope.MatchId,
                ["payload"] = envelope.Payload
            });
        }
        return Envelope.Result(id, Msg.SessionResume, new JsonObject
        {
            ["matchId"] = match.Id,
            ["yourSeat"] = attached.Seat,
            ["currentSeq"] = attached.CurrentSeq,
            ["snapshot"] = attached.Snapshot,
            ["events"] = events
        }, match.Id);
    }

    async Task<string> BeginMatchAsync(PlayerRecord first, PlayerRecord second, string mode, CancellationToken ct, string? previousMatchId = null)
    {
        ChannelWriter<Envelope>? sinkA;
        ChannelWriter<Envelope>? sinkB;
        var id = Guid.NewGuid().ToString("N");
        var seed = HashCode.Combine(id, Interlocked.Increment(ref _seeds), _clock.UtcNow.Ticks);
        if (seed == int.MinValue) seed = 1;
        var actor = new MatchActor(
            id, mode, first.Id, first.DisplayName, second.Id, second.DisplayName,
            seed == 0 ? 1 : seed, _options.RoundLimit,
            TimeSpan.FromSeconds(_options.TurnTimeoutSeconds),
            TimeSpan.FromSeconds(_options.MulliganTimeoutSeconds),
            TimeSpan.FromSeconds(_options.DisconnectGraceSeconds),
            _logger, _journal);
        actor.OnFinished = ReleaseForRematch;
        _journal.Begin(new StoredMatch(
            id, mode,
            first.Id, first.DisplayName, first.Rating,
            second.Id, second.DisplayName, second.Rating,
            actor.Catalog, actor.FactionA, actor.FactionB,
            _clock.UtcNow));
        lock (_gate)
        {
            _matches[id] = actor;
            var a = Require(first.Id);
            var b = Require(second.Id);
            a.MatchId = id;
            b.MatchId = id;
            a.QueueMode = null;
            b.QueueMode = null;
            a.RoomCode = null;
            b.RoomCode = null;
            sinkA = a.Sink;
            sinkB = b.Sink;
            _metrics.QueueDepth(_matchmaker.Count());
        }
        _metrics.MatchOpened();
        _ = actor.RunAsync(CancellationToken.None);
        if (sinkA != null) await actor.SubscribeAsync(first.Id, sinkA, ct);
        if (sinkB != null) await actor.SubscribeAsync(second.Id, sinkB, ct);
        await actor.BroadcastAsync((playerId, seat) =>
        {
            var self = playerId == first.Id ? first : second;
            var other = playerId == first.Id ? second : first;
            var type = mode == "private" ? Msg.RoomStarted : Msg.QueueMatched;
            var body = new JsonObject
            {
                ["matchId"] = id,
                ["mode"] = mode,
                ["yourSeat"] = seat,
                ["yourName"] = self.DisplayName,
                ["opponentName"] = other.DisplayName,
                ["opponent"] = new JsonObject { ["playerId"] = other.Id, ["displayName"] = other.DisplayName, ["name"] = other.DisplayName },
                ["you"] = new JsonObject { ["playerId"] = self.Id, ["displayName"] = self.DisplayName, ["name"] = self.DisplayName }
            };
            if (previousMatchId != null)
            {
                body["rematch"] = true;
                body["previousMatchId"] = previousMatchId;
            }
            return Envelope.Event(type, body);
        }, ct);
        await actor.StartAsync(ct);
        _ = ObserveEnd(actor);
        return id;
    }

    public async Task RebindAsync(string playerId, ChannelWriter<Envelope> sink, CancellationToken ct)
    {
        MatchActor? match;
        lock (_gate)
        {
            var presence = Require(playerId);
            presence.Sink = sink;
            match = presence.MatchId != null && _matches.TryGetValue(presence.MatchId, out var found) ? found : null;
        }
        if (match != null) await match.SubscribeAsync(playerId, sink, ct);
    }

    async Task ObserveEnd(MatchActor actor)
    {
        await actor.Ended;
        await RememberResult(actor);
        _metrics.MatchClosed();
        var retention = TimeSpan.FromSeconds(Math.Max(1, _options.MatchRetentionSeconds));
        await Task.Delay(retention);
        lock (_gate)
        {
            _matches.Remove(actor.Id);
            ClearMatch(actor.PlayerA, actor.Id);
            ClearMatch(actor.PlayerB, actor.Id);
            if (_rematches.ContainsKey(actor.Id)) CloseRematch(actor.Id, "expired", null);
        }
    }

    async Task RememberResult(MatchActor actor)
    {
        int? afterA = null;
        int? afterB = null;
        if (actor.Mode == "ranked")
        {
            var left = await _players.FindAsync(actor.PlayerA);
            var right = await _players.FindAsync(actor.PlayerB);
            if (left != null && right != null)
            {
                var (nextLeft, nextRight) = Elo.Apply(left.Rating, right.Rating, actor.Outcome);
                await _players.UpdateRatingAsync(actor.PlayerA, nextLeft);
                await _players.UpdateRatingAsync(actor.PlayerB, nextRight);
                afterA = nextLeft;
                afterB = nextRight;
                lock (_gate)
                {
                    if (_presence.TryGetValue(actor.PlayerA, out var seatA)) seatA.Player.Rating = nextLeft;
                    if (_presence.TryGetValue(actor.PlayerB, out var seatB)) seatB.Player.Rating = nextRight;
                }
            }
        }
        _journal.Complete(new StoredResult(
            actor.Id, actor.Outcome, actor.WinnerSeat, actor.EndReason,
            actor.GloryA, actor.GloryB, afterA, afterB, _clock.UtcNow));
    }

    void Bind(string playerId, ChannelWriter<Envelope> sink)
    {
        lock (_gate)
        {
            if (_presence.TryGetValue(playerId, out var presence)) presence.Sink = sink;
        }
    }

    Presence Require(string playerId)
    {
        if (!_presence.TryGetValue(playerId, out var presence))
        {
            throw new InvalidOperationException("Unknown player.");
        }
        return presence;
    }

    Presence PresenceOf(string playerId) => _presence[playerId];

    void ClearMatch(string playerId, string matchId)
    {
        if (_presence.TryGetValue(playerId, out var presence) && presence.MatchId == matchId)
            presence.MatchId = null;
    }

    void ClearRematch(string playerId, string matchId)
    {
        if (_presence.TryGetValue(playerId, out var presence) && presence.RematchId == matchId)
            presence.RematchId = null;
    }

    void ReleaseForRematch(MatchActor actor)
    {
        RematchOffer offer;
        lock (_gate)
        {
            ClearMatch(actor.PlayerA, actor.Id);
            ClearMatch(actor.PlayerB, actor.Id);
            if (_rematches.ContainsKey(actor.Id)) return;
            if (!_presence.TryGetValue(actor.PlayerA, out var seatA) || !_presence.TryGetValue(actor.PlayerB, out var seatB))
                return;
            var window = TimeSpan.FromSeconds(Math.Max(1, _options.RematchWindowSeconds));
            offer = new RematchOffer
            {
                MatchId = actor.Id,
                Mode = actor.Mode,
                First = seatA.Player,
                Second = seatB.Player,
                ExpiresAt = _clock.UtcNow.Add(window)
            };
            _rematches[actor.Id] = offer;
            seatA.RematchId = actor.Id;
            seatB.RematchId = actor.Id;
        }
        _ = ExpireRematchAsync(offer);
    }

    async Task ExpireRematchAsync(RematchOffer offer)
    {
        try
        {
            var delay = offer.ExpiresAt - _clock.UtcNow;
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            await Task.Delay(delay, offer.Timer.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        CloseRematch(offer.MatchId, "timeout", null);
    }

    void CloseRematch(string matchId, string reason, string? byPlayerId)
    {
        lock (_gate)
        {
            if (!_rematches.TryGetValue(matchId, out var offer) || offer.Closed) return;
            offer.Closed = true;
            offer.Timer.Cancel();
            _rematches.Remove(matchId);
            ClearRematch(offer.First.Id, matchId);
            ClearRematch(offer.Second.Id, matchId);
            var type = reason == "timeout" ? Msg.RematchTimeout : Msg.RematchDeclined;
            string? seat = null;
            string? name = null;
            if (byPlayerId == offer.First.Id)
            {
                seat = "a";
                name = offer.First.DisplayName;
            }
            else if (byPlayerId == offer.Second.Id)
            {
                seat = "b";
                name = offer.Second.DisplayName;
            }
            var note = new JsonObject { ["matchId"] = matchId, ["reason"] = reason };
            if (seat != null)
            {
                note["seat"] = seat;
                note["playerId"] = byPlayerId;
                note["displayName"] = name;
                note["name"] = name;
            }
            Notify(offer, type, note);
        }
    }

    void Notify(RematchOffer offer, string type, JsonObject payload)
    {
        Send(offer.First.Id, type, payload);
        Send(offer.Second.Id, type, payload);
    }

    void Send(string playerId, string type, JsonNode payload)
    {
        if (_presence.TryGetValue(playerId, out var presence))
            presence.Sink?.TryWrite(Envelope.Event(type, payload.DeepClone()));
    }

    static JsonObject RoomPayload(FriendRoom room) => new()
    {
        ["roomId"] = room.Id,
        ["code"] = room.Code,
        ["host"] = new JsonObject { ["playerId"] = room.Host.Id, ["displayName"] = room.Host.DisplayName, ["name"] = room.Host.DisplayName },
        ["guest"] = room.Guest == null ? null : new JsonObject { ["playerId"] = room.Guest.Id, ["displayName"] = room.Guest.DisplayName, ["name"] = room.Guest.DisplayName }
    };
}
