using System.Text.Json;
using System.Threading.Channels;
using Godwoven.Server.Auth;
using Godwoven.Server.Decks;
using Godwoven.Server.Matchmaking;
using Godwoven.Server.Observability;
using Godwoven.Server.Rooms;
using Godwoven.Persistence;
using Godwoven.Server.Stores;
using Microsoft.Extensions.Options;
using Yggdrasil.Protocol;
using Yggdrasil.Rules.Mythic;
using Codec = Yggdrasil.Protocol.Protocol;

namespace Godwoven.Server.Matches;

public interface IGameCoordinator
{
    Task<PlayerRecord> AuthenticateAsync(TokenIdentity identity, CancellationToken cancellationToken = default);
    WelcomePayload Welcome(string playerId);
    Task<Envelope> CommandAsync(PlayerRecord player, string type, string id, JsonElement? payload, ChannelWriter<Envelope> sink, CancellationToken ct);
    Task DisconnectedAsync(string playerId);
    Task SweepAsync();
    Task RebindAsync(string playerId, ChannelWriter<Envelope> sink, CancellationToken ct);
    /// <summary>Ends every open patron pick and live match before the process stops. Nothing is carried over a restart.</summary>
    Task ShutdownAsync();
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
        /// <summary>The open patron pick this player is in. The match does not exist until both seats pick.</summary>
        public string? DraftId;
        /// <summary>The faction from the last queue.join, room.create or room.join. Null is random.</summary>
        public string? Faction;
        public ChannelWriter<Envelope>? Sink;
    }

    /// <summary>The random AI's player row. It exists so match history can name both seats.</summary>
    public const string AiPlayerId = "ai-random";
    public const string AiDisplayName = "Random AI";
    public const string AiMode = "ai";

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

    /// <summary>
    /// The blind patron pick before a match. Each seat's pick is kept here, never sent to the other seat,
    /// and the match is created only when both seats have picked or the time runs out.
    /// </summary>
    sealed class PatronDraft
    {
        public required string Id;
        public required string Mode;
        public required PlayerRecord First;
        public required PlayerRecord Second;
        public required string[] Factions;
        public required int Seed;
        public string? PreviousMatchId;
        public DateTimeOffset Deadline;
        /// <summary>Each seat's checked engine seat (patrons, deck, Divine Favour Gods), built by DeckService only.</summary>
        public readonly MythicSeatSetup?[] Picks = new MythicSeatSetup?[2];
        /// <summary>The saved deck each seat brought, if any.</summary>
        public readonly string?[] DeckIds = new string?[2];
        public readonly bool[] AutoPicked = new bool[2];
        public bool Closed;
        public CancellationTokenSource Timer = new();
        public PlayerRecord Player(int seat) => seat == 0 ? First : Second;
        public int SeatOf(string playerId) => First.Id == playerId ? 0 : Second.Id == playerId ? 1 : -1;
        public bool Complete => Picks[0] != null && Picks[1] != null;
    }

    readonly IPlayerRepository _players;
    readonly DeckService _decks;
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
    readonly Dictionary<string, PatronDraft> _drafts = new(StringComparer.Ordinal);
    readonly object _gate = new();
    int _seeds;
    PlayerRecord? _aiPlayer;

    public GameCoordinator(
        IPlayerRepository players,
        DeckService decks,
        IMatchJournal journal,
        IMatchmaker matchmaker,
        IRoomBook rooms,
        IOptions<ServerOptions> options,
        IClock clock,
        ServerMetrics metrics,
        ILogger<GameCoordinator> logger)
    {
        _players = players;
        _decks = decks;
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

    public WelcomePayload Welcome(string playerId)
    {
        lock (_gate)
        {
            var presence = Require(playerId);
            return new WelcomePayload
            {
                PlayerId = presence.Player.Id,
                DisplayName = presence.Player.DisplayName,
                Rating = presence.Player.Rating,
                Protocol = Codec.Version,
                HeartbeatSeconds = _options.HeartbeatIntervalSeconds,
                MatchId = presence.MatchId ?? presence.DraftId,
                RematchMatchId = presence.RematchId,
                RoomCode = presence.RoomCode,
                Queued = presence.QueueMode
            };
        }
    }

    public async Task<Envelope> CommandAsync(PlayerRecord player, string type, string id, JsonElement? payload, ChannelWriter<Envelope> sink, CancellationToken ct)
    {
        if (_metrics.Draining) return Envelope.Error(id, Err.Draining, "The server is shutting down.");
        Bind(player.Id, sink);
        try
        {
            var result = type switch
            {
                Msg.SessionPing => Envelope.Result(id, Msg.SessionPong, new PongPayload { Nonce = Body<PingPayload>(payload)?.Nonce }),
                Msg.SessionPong => Envelope.Result(id, Msg.SessionPong, new PongPayload { Ok = true }),
                Msg.SessionResume => await ResumeAsync(player.Id, id, payload, sink, ct),
                Msg.QueueJoin or Msg.RoomCreate or Msg.RoomJoin when !V3Wire.TryFaction(payload, out _) =>
                    Envelope.Error(id, Err.Payload, "faction must be one of " + string.Join(", ", MythicDecks.Factions) + ", or left out for a random faction."),
                Msg.QueueJoin => await JoinQueueAsync(player, id, Body<QueueJoinPayload>(payload)?.Mode, Faction(payload), sink, ct),
                Msg.QueueLeave => LeaveQueue(player.Id, id),
                Msg.RoomCreate => CreateRoom(player, id, Faction(payload)),
                Msg.RoomJoin => JoinRoom(player, id, Body<RoomJoinPayload>(payload)?.Code ?? "", Faction(payload)),
                Msg.RoomLeave => LeaveRoom(player.Id, id),
                Msg.RoomStart => await StartRoomAsync(player, id, sink, ct),
                Msg.V3Patrons => await PickPatronsAsync(player.Id, id, payload, ct),
                _ when DeckService.Handles(type) => await _decks.CommandAsync(player.Id, type, id, payload, ct),
                Msg.MatchRematch => await RematchAsync(player, id, ct),
                Msg.MatchLeave or Msg.MatchConcede => await LeaveOrConcedeAsync(player, type, id, payload, ct),
                Msg.V3Play or Msg.V3Choose or Msg.V3Pass or Msg.MatchForfeit => await MatchCommandAsync(player.Id, type, id, payload, ct),
                Msg.MatchMulligan or Msg.MatchPlay or Msg.MatchTarget or Msg.MatchFinish or Msg.MatchMove
                    or Msg.MatchResurrect or Msg.MatchForecast or Msg.MatchLane or Msg.MatchDiscard or Msg.MatchSkip
                    or Msg.MatchPass => Envelope.Error(id, Err.UnknownType, type + " belongs to the retired v2 match. Send match.v3.play, match.v3.choose or match.v3.pass."),
                _ => Envelope.Error(id, Err.UnknownType, "Unknown message type " + type + ".")
            };
            if (result.Kind == "error")
            {
                var code = result.ReadPayload<ErrorPayload>()?.Code ?? Err.Illegal;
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
                    RoomState payload = remaining == null
                        ? new RoomState { Closed = true, Code = roomCode }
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
            await OpenDraftAsync(pair.First.Player, pair.Second.Player, pair.Mode, CancellationToken.None);
        _metrics.QueueDepth(_matchmaker.Count());
    }

    async Task<Envelope> JoinQueueAsync(PlayerRecord player, string id, string? mode, string? faction, ChannelWriter<Envelope> sink, CancellationToken ct)
    {
        Pairing? pairing;
        var vsAi = string.Equals(mode, AiMode, StringComparison.OrdinalIgnoreCase);
        lock (_gate)
        {
            var presence = Require(player.Id);
            presence.Sink = sink;
            if (presence.RematchId != null) CloseRematch(presence.RematchId, "queued", player.Id);
            if (presence.MatchId != null) return Envelope.Error(id, Err.AlreadyInMatch, "Leave the current match before queueing.", presence.MatchId);
            if (presence.DraftId != null) return Envelope.Error(id, Err.AlreadyInMatch, "Finish the patron pick before queueing.", presence.DraftId);
            if (presence.RoomCode != null) return Envelope.Error(id, Err.AlreadyInRoom, "Leave the friend room before queueing.");
            if (presence.QueueMode != null) return Envelope.Error(id, Err.AlreadyQueued, "You are already in a queue.");
            presence.Faction = faction;
            pairing = null;
        }
        if (vsAi)
        {
            var bot = await AiPlayerAsync(ct);
            var aiMatchId = await OpenDraftAsync(player, bot, AiMode, ct);
            return Envelope.Result(id, Msg.QueueJoin, new QueueResult { Queued = false, Matched = true, MatchId = aiMatchId, Mode = AiMode }, aiMatchId);
        }
        lock (_gate)
        {
            var presence = Require(player.Id);
            if (presence.MatchId != null) return Envelope.Error(id, Err.AlreadyInMatch, "Leave the current match before queueing.", presence.MatchId);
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
                return Envelope.Result(id, Msg.QueueJoin, new QueueResult { Queued = true, Mode = presence.QueueMode });
            presence.QueueMode = null;
            PresenceOf(pairing.First.Player.Id).QueueMode = null;
        }
        var matchId = await OpenDraftAsync(pairing!.First.Player, pairing.Second.Player, pairing.Mode, ct);
        return Envelope.Result(id, Msg.QueueJoin, new QueueResult { Queued = false, Matched = true, MatchId = matchId, Mode = pairing.Mode }, matchId);
    }

    Envelope LeaveQueue(string playerId, string id)
    {
        lock (_gate)
        {
            var presence = Require(playerId);
            var left = _matchmaker.Leave(playerId);
            presence.QueueMode = null;
            _metrics.QueueDepth(_matchmaker.Count());
            return Envelope.Result(id, Msg.QueueLeave, new LeaveResult { Left = left });
        }
    }

    Envelope CreateRoom(PlayerRecord player, string id, string? faction)
    {
        lock (_gate)
        {
            var presence = Require(player.Id);
            if (presence.MatchId != null || presence.DraftId != null) return Envelope.Error(id, Err.AlreadyInMatch, "You are in a match.");
            if (presence.QueueMode != null) return Envelope.Error(id, Err.AlreadyQueued, "Leave the queue before creating a room.");
            if (presence.RoomCode != null) return Envelope.Error(id, Err.AlreadyInRoom, "You are already in a room.");
            FriendRoom room;
            try { room = _rooms.Create(player); }
            catch (InvalidOperationException) { return Envelope.Error(id, Err.AlreadyInRoom, "You are already in a room."); }
            presence.RoomCode = room.Code;
            presence.Faction = faction;
            return Envelope.Result(id, Msg.RoomCreate, RoomPayload(room));
        }
    }

    Envelope JoinRoom(PlayerRecord player, string id, string code, string? faction)
    {
        lock (_gate)
        {
            var presence = Require(player.Id);
            if (presence.MatchId != null || presence.DraftId != null) return Envelope.Error(id, Err.AlreadyInMatch, "You are in a match.");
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
            presence.Faction = faction;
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
                RoomState note = remaining == null
                    ? new RoomState { Closed = true, Code = room?.Code }
                    : RoomPayload(remaining);
                other.Sink?.TryWrite(Envelope.Event(Msg.RoomUpdated, note));
            }
            return Envelope.Result(id, Msg.RoomLeave, new LeaveResult { Left = true });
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
        var matchId = await OpenDraftAsync(player, guest!, "private", ct);
        return Envelope.Result(id, Msg.RoomStart, new RoomStartResult { MatchId = matchId, Mode = "private" }, matchId);
    }

    async Task<Envelope> MatchCommandAsync(string playerId, string type, string id, JsonElement? payload, CancellationToken ct)
    {
        MatchActor? match;
        lock (_gate)
        {
            var presence = Require(playerId);
            if (presence.MatchId == null && presence.DraftId != null)
            {
                if (type != Msg.MatchForfeit) return Envelope.Error(id, Err.Phase, "Pick your patron Gods first (match.v3.patrons).", presence.DraftId);
                var draftId = presence.DraftId;
                if (!CancelDraft(draftId, "left", playerId))
                    return Envelope.Error(id, Err.Phase, "The match is starting. Send that again in a moment.", draftId);
                return Envelope.Result(id, type, new AcceptedPayload { Accepted = true }, draftId);
            }
            if (presence.MatchId == null || !_matches.TryGetValue(presence.MatchId, out match))
                return Envelope.Error(id, Err.NotInMatch, "You are not in a match.");
        }
        var reply = await match.CommandAsync(playerId, type, payload, ct);
        if (!reply.Ok) return Envelope.Error(id, reply.Code, reply.Message, match.Id);
        return Envelope.Result(id, type, new AcceptedPayload { Accepted = true }, match.Id);
    }

    async Task<Envelope> LeaveOrConcedeAsync(PlayerRecord player, string type, string id, JsonElement? payload, CancellationToken ct)
    {
        string? rematchId;
        lock (_gate)
        {
            var presence = Require(player.Id);
            if (presence.MatchId == null && presence.DraftId != null)
            {
                var draftId = presence.DraftId;
                if (!CancelDraft(draftId, "left", player.Id))
                    return Envelope.Error(id, Err.Phase, "The match is starting. Send that again in a moment.", draftId);
                return Envelope.Result(id, type, new AcceptedPayload { Accepted = true }, draftId);
            }
            if (presence.MatchId != null) rematchId = null;
            else if (presence.RematchId != null) rematchId = presence.RematchId;
            else return Envelope.Error(id, Err.NotInMatch, "You are not in a match.");
        }
        if (rematchId != null)
        {
            CloseRematch(rematchId, type == Msg.MatchConcede ? "concede" : "left", player.Id);
            return Envelope.Result(id, type, new AcceptedPayload { Accepted = true, Rematch = false }, rematchId);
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
            if (presence.MatchId != null || presence.DraftId != null)
                return Envelope.Error(id, Err.Phase, "Finish the current match before asking for a rematch.");
            if (presence.RematchId == null || !_rematches.TryGetValue(presence.RematchId, out var offer) || offer.Closed)
                return Envelope.Error(id, Err.Phase, "There is no open rematch for this match.");
            var seatA = offer.First.Id == player.Id;
            if (!seatA && offer.Second.Id != player.Id)
                return Envelope.Error(id, Err.NotInMatch, "You are not in that rematch.");
            if (seatA) offer.FirstAccepted = true;
            else offer.SecondAccepted = true;
            var both = offer.FirstAccepted && offer.SecondAccepted;
            Notify(offer, Msg.RematchRequested, new RematchNotice
            {
                MatchId = offer.MatchId,
                Seat = seatA ? "a" : "b",
                PlayerId = player.Id,
                DisplayName = player.DisplayName,
                Name = player.DisplayName,
                ExpiresAt = offer.ExpiresAt.ToString("O")
            });
            if (!both)
            {
                return Envelope.Result(id, Msg.MatchRematch, new RematchAcceptResult
                {
                    Accepted = true,
                    Waiting = true,
                    MatchId = offer.MatchId,
                    ExpiresAt = offer.ExpiresAt.ToString("O")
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
        var matchId = await OpenDraftAsync(first!, second!, mode!, ct, previous);
        return Envelope.Result(id, Msg.MatchRematch, new RematchAcceptResult
        {
            Accepted = true,
            Waiting = false,
            Matched = true,
            MatchId = matchId,
            PreviousMatchId = previous
        }, matchId);
    }

    async Task<Envelope> ResumeAsync(string playerId, string id, JsonElement? payload, ChannelWriter<Envelope> sink, CancellationToken ct)
    {
        MatchActor? match;
        lock (_gate)
        {
            var presence = Require(playerId);
            presence.Sink = sink;
            if (presence.MatchId == null && presence.DraftId != null && _drafts.TryGetValue(presence.DraftId, out var draft))
            {
                var seat = draft.SeatOf(playerId);
                var pick = PickPayload(draft, seat);
                sink.TryWrite(V3Wire.Event(V3Msg.Pick, V3Wire.Element(pick), null, draft.Id));
                ResendOpponentPicked(draft, seat);
                return V3Wire.Result(id, Msg.SessionResume, V3Wire.Element(new V3ResumeResult
                {
                    MatchId = draft.Id,
                    YourSeat = V3Wire.SeatName(seat),
                    SeatIndex = seat,
                    Pick = pick
                }), draft.Id);
            }
            if (presence.MatchId == null || !_matches.TryGetValue(presence.MatchId, out match))
                return Envelope.Error(id, Err.NotInMatch, "You have no match to resume.");
        }
        var after = Body<ResumeCommand>(payload)?.AfterSeq ?? 0;
        var attached = await match.AttachAsync(playerId, after, sink, ct);
        return V3Wire.Result(id, Msg.SessionResume, V3Wire.Element(new V3ResumeResult
        {
            MatchId = match.Id,
            YourSeat = attached.Seat,
            SeatIndex = attached.SeatIndex,
            CurrentSeq = attached.CurrentSeq,
            Info = attached.Info,
            State = attached.State,
            Clock = attached.Clock,
            Events = attached.Events.ToArray()
        }), match.Id);
    }

    /// <summary>
    /// Pairs two players for a match and opens the blind patron pick. The match itself, and everything
    /// about it the other seat could learn from, starts only when both picks are in (or the time runs out).
    /// Returns the id the match will have.
    /// </summary>
    async Task<string> OpenDraftAsync(PlayerRecord first, PlayerRecord second, string mode, CancellationToken ct, string? previousMatchId = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var seed = HashCode.Combine(id, Interlocked.Increment(ref _seeds), _clock.UtcNow.Ticks);
        if (seed == int.MinValue || seed == 0) seed = 1;
        var random = new Random(seed);
        PatronDraft draft;
        bool complete;
        lock (_gate)
        {
            var factionA = _presence.TryGetValue(first.Id, out var a) ? a.Faction : null;
            var factionB = _presence.TryGetValue(second.Id, out var b) ? b.Faction : null;
            draft = new PatronDraft
            {
                Id = id,
                Mode = mode,
                First = first,
                Second = second,
                Factions = new[] { factionA ?? PickFaction(random), factionB ?? PickFaction(random) },
                Seed = seed,
                PreviousMatchId = previousMatchId,
                Deadline = _clock.UtcNow.AddSeconds(Math.Max(0, _options.PatronPickSeconds))
            };
            for (var seat = 0; seat < 2; seat++)
            {
                var player = draft.Player(seat);
                if (IsAi(player.Id))
                {
                    // The random AI picks two random patrons of its faction at once.
                    draft.Picks[seat] = DeckService.PatronSeat(MythicDecks.RandomGods(draft.Factions[seat], random).Gods, player.DisplayName);
                    continue;
                }
                var presence = Require(player.Id);
                presence.DraftId = id;
                presence.QueueMode = null;
                presence.RoomCode = null;
            }
            _drafts[id] = draft;
            if (_options.PatronPickSeconds <= 0) FillStarters(draft);
            complete = draft.Complete;
            if (complete) Close(draft);
            else
                for (var seat = 0; seat < 2; seat++)
                    if (!IsAi(draft.Player(seat).Id))
                        SendPick(draft, seat);
            _metrics.QueueDepth(_matchmaker.Count());
        }
        if (complete) await StartOrReleaseAsync(draft, ct);
        else _ = ExpireDraftAsync(draft);
        return id;
    }

    async Task<Envelope> PickPatronsAsync(string playerId, string id, JsonElement? payload, CancellationToken ct)
    {
        PatronDraft? draft;
        string faction;
        string name;
        lock (_gate)
        {
            var presence = Require(playerId);
            if (presence.DraftId == null || !_drafts.TryGetValue(presence.DraftId, out draft) || draft.Closed)
                return Envelope.Error(id, Err.Phase, "There is no patron pick open.", presence.MatchId);
            var seat = draft.SeatOf(playerId);
            faction = draft.Factions[seat];
            name = draft.Player(seat).DisplayName;
        }
        // The deck is loaded and checked outside the gate: a saved deck may come from the database.
        var choice = await _decks.PickSeatAsync(playerId, name, faction, payload, ct);
        if (!choice.Ok) return Envelope.Error(id, choice.Code!, choice.Message!, draft.Id);
        bool complete;
        lock (_gate)
        {
            if (draft.Closed) return Envelope.Error(id, Err.Phase, "There is no patron pick open.", draft.Id);
            var seat = draft.SeatOf(playerId);
            draft.Picks[seat] = choice.Seat;
            draft.DeckIds[seat] = choice.DeckId;
            complete = draft.Complete;
            if (complete) Close(draft);
            var picked = new V3PickedPayload
            {
                MatchId = draft.Id,
                Seat = V3Wire.SeatName(seat),
                SeatIndex = seat,
                Picked = new[] { draft.Picks[0] != null, draft.Picks[1] != null }
            };
            for (var other = 0; other < 2; other++)
                SendTo(draft.Player(other).Id, V3Wire.Event(V3Msg.Picked, V3Wire.Element(picked), null, draft.Id));
        }
        if (complete && !await StartOrReleaseAsync(draft, ct))
            return Envelope.Error(id, Err.Phase, "The match could not start. You are free to queue again.", draft.Id);
        return Envelope.Result(id, Msg.V3Patrons, new AcceptedPayload { Accepted = true }, draft.Id);
    }

    async Task ExpireDraftAsync(PatronDraft draft)
    {
        try
        {
            var delay = draft.Deadline - _clock.UtcNow;
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            await Task.Delay(delay, draft.Timer.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        lock (_gate)
        {
            if (draft.Closed) return;
            FillStarters(draft);
            Close(draft);
        }
        await StartOrReleaseAsync(draft, CancellationToken.None);
    }

    /// <summary>
    /// Starts the match of a closed pick. If that fails, both players are released from the pick and
    /// told with match.v3.pick_cancelled (reason "start_failed"), so neither is stuck in it.
    /// </summary>
    async Task<bool> StartOrReleaseAsync(PatronDraft draft, CancellationToken ct)
    {
        try
        {
            await BeginMatchAsync(draft, ct);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Match {MatchId} could not start after the patron pick; releasing both players", draft.Id);
            lock (_gate)
            {
                _matches.Remove(draft.Id);
                var payload = V3Wire.Element(new V3PickCancelledPayload { MatchId = draft.Id, Reason = StartFailed });
                for (var seat = 0; seat < 2; seat++)
                {
                    var playerId = draft.Player(seat).Id;
                    if (!_presence.TryGetValue(playerId, out var presence)) continue;
                    if (presence.DraftId == draft.Id) presence.DraftId = null;
                    if (presence.MatchId == draft.Id) presence.MatchId = null;
                    SendTo(playerId, V3Wire.Event(V3Msg.PickCancelled, payload, null, draft.Id));
                }
            }
            return false;
        }
    }

    public const string StartFailed = "start_failed";

    /// <summary>Test hook, never set in production: return true for a match id to make its start fail.</summary>
    public Func<string, bool>? FailStartForTest { get; set; }

    /// <summary>A seat that has not picked gets its faction's starter pair.</summary>
    static void FillStarters(PatronDraft draft)
    {
        for (var seat = 0; seat < 2; seat++)
        {
            if (draft.Picks[seat] != null) continue;
            draft.Picks[seat] = DeckService.PatronSeat(MythicDecks.StarterPatrons(draft.Factions[seat]), draft.Player(seat).DisplayName);
            draft.AutoPicked[seat] = true;
        }
    }

    /// <summary>Closes the pick. The caller holds the gate and then starts the match, or has cancelled it.</summary>
    void Close(PatronDraft draft)
    {
        draft.Closed = true;
        draft.Timer.Cancel();
        _drafts.Remove(draft.Id);
    }

    /// <summary>False when the pick has already closed and its match is starting.</summary>
    bool CancelDraft(string draftId, string reason, string? byPlayerId)
    {
        if (!_drafts.TryGetValue(draftId, out var draft) || draft.Closed) return false;
        Close(draft);
        var seat = byPlayerId == null ? -1 : draft.SeatOf(byPlayerId);
        var payload = V3Wire.Element(new V3PickCancelledPayload
        {
            MatchId = draft.Id,
            Reason = reason,
            Seat = seat < 0 ? null : V3Wire.SeatName(seat)
        });
        for (var other = 0; other < 2; other++)
        {
            var playerId = draft.Player(other).Id;
            if (_presence.TryGetValue(playerId, out var presence) && presence.DraftId == draft.Id) presence.DraftId = null;
            SendTo(playerId, V3Wire.Event(V3Msg.PickCancelled, payload, null, draft.Id));
        }
        _logger.LogInformation("Patron pick {MatchId} cancelled: {Reason}", draft.Id, reason);
        return true;
    }

    void SendPick(PatronDraft draft, int seat) =>
        SendTo(draft.Player(seat).Id, V3Wire.Event(V3Msg.Pick, V3Wire.Element(PickPayload(draft, seat)), null, draft.Id));

    /// <summary>
    /// After a reconnect, tells this seat whether the opponent has already picked, with the same
    /// match.v3.picked update it missed. It says only that, never the opponent's faction or Gods.
    /// </summary>
    void ResendOpponentPicked(PatronDraft draft, int seat)
    {
        var opponent = 1 - seat;
        if (draft.Picks[opponent] == null) return;
        SendTo(draft.Player(seat).Id, V3Wire.Event(V3Msg.Picked, V3Wire.Element(new V3PickedPayload
        {
            MatchId = draft.Id,
            Seat = V3Wire.SeatName(opponent),
            SeatIndex = opponent,
            Picked = new[] { draft.Picks[0] != null, draft.Picks[1] != null }
        }), null, draft.Id));
    }

    V3PickPayload PickPayload(PatronDraft draft, int seat)
    {
        var faction = draft.Factions[seat];
        var left = draft.Deadline - _clock.UtcNow;
        var current = draft.Picks[seat];
        return new V3PickPayload
        {
            MatchId = draft.Id,
            Mode = draft.Mode,
            YourSeat = V3Wire.SeatName(seat),
            SeatIndex = seat,
            Faction = faction,
            Gods = MythicCatalog.Gods(faction).Select(g => g.Id).ToArray(),
            Starter = MythicProtocol.StarterPatrons(faction),
            Seconds = Math.Max(0, (int)Math.Ceiling(left.TotalSeconds)),
            Deadline = draft.Deadline.ToString("O"),
            Current = current == null ? null : new V3PatronPicksPayload { Offense = current.Gods[0], Defense = current.Gods[1] },
            DeckId = draft.DeckIds[seat],
            Opponent = Person(draft.Player(1 - seat)),
            Rematch = draft.PreviousMatchId != null,
            PreviousMatchId = draft.PreviousMatchId
        };
    }

    void SendTo(string playerId, Envelope envelope)
    {
        if (_presence.TryGetValue(playerId, out var presence)) presence.Sink?.TryWrite(envelope);
    }

    async Task BeginMatchAsync(PatronDraft draft, CancellationToken ct)
    {
        if (FailStartForTest?.Invoke(draft.Id) == true) throw new InvalidOperationException("Match start failed (test).");
        ChannelWriter<Envelope>? sinkA;
        ChannelWriter<Envelope>? sinkB;
        var id = draft.Id;
        var seed = draft.Seed;
        var mode = draft.Mode;
        var first = draft.First;
        var second = draft.Second;
        var previousMatchId = draft.PreviousMatchId;
        var actor = new MatchActor(
            id, mode,
            new MatchSeat(first.Id, first.DisplayName, draft.Factions[0], IsAi(first.Id), draft.Picks[0]!, draft.AutoPicked[0], draft.DeckIds[0]),
            new MatchSeat(second.Id, second.DisplayName, draft.Factions[1], IsAi(second.Id), draft.Picks[1]!, draft.AutoPicked[1], draft.DeckIds[1]),
            seed,
            TimeSpan.FromSeconds(_options.TurnTimeoutSeconds),
            TimeSpan.FromMilliseconds(Math.Max(0, _options.AiThinkMilliseconds)),
            TimeSpan.FromSeconds(_options.DisconnectGraceSeconds),
            _logger, _journal,
            mode == "private" ? TimeSpan.FromMilliseconds(Math.Max(0, _options.FriendTurnGraceMilliseconds)) : TimeSpan.Zero);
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
            sinkA = Seat(first.Id, id);
            sinkB = Seat(second.Id, id);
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
            return Envelope.Event(type, new QueueMatchedPayload
            {
                MatchId = id,
                Mode = mode,
                YourSeat = seat,
                YourName = self.DisplayName,
                OpponentName = other.DisplayName,
                Opponent = Person(other),
                You = Person(self),
                Rematch = previousMatchId == null ? null : true,
                PreviousMatchId = previousMatchId
            });
        }, ct);
        await actor.StartAsync(ct);
        // A person who was away when the pick ended gets the usual disconnect grace.
        if (sinkA == null && !IsAi(first.Id)) await actor.AwayAsync(first.Id, ct);
        if (sinkB == null && !IsAi(second.Id)) await actor.AwayAsync(second.Id, ct);
        _ = ObserveEnd(actor);
    }

    ChannelWriter<Envelope>? Seat(string playerId, string matchId)
    {
        if (IsAi(playerId)) return null;
        var presence = Require(playerId);
        presence.MatchId = matchId;
        if (presence.DraftId == matchId) presence.DraftId = null;
        presence.QueueMode = null;
        presence.RoomCode = null;
        return presence.Sink;
    }

    static bool IsAi(string playerId) => playerId == AiPlayerId;

    static string PickFaction(Random random) => MythicDecks.Factions[random.Next(MythicDecks.Factions.Length)];

    static string? Faction(JsonElement? payload) => V3Wire.TryFaction(payload, out var faction) ? faction : null;

    async Task<PlayerRecord> AiPlayerAsync(CancellationToken ct)
    {
        var cached = _aiPlayer;
        if (cached != null) return cached;
        var created = await _players.GetOrCreateAsync(new TokenIdentity(AiPlayerId, AiDisplayName), ct);
        _aiPlayer = created;
        return created;
    }

    public async Task RebindAsync(string playerId, ChannelWriter<Envelope> sink, CancellationToken ct)
    {
        MatchActor? match;
        lock (_gate)
        {
            var presence = Require(playerId);
            presence.Sink = sink;
            match = presence.MatchId != null && _matches.TryGetValue(presence.MatchId, out var found) ? found : null;
            if (match == null && presence.DraftId != null && _drafts.TryGetValue(presence.DraftId, out var draft))
            {
                SendPick(draft, draft.SeatOf(playerId));
                ResendOpponentPicked(draft, draft.SeatOf(playerId));
            }
        }
        if (match != null) await match.SubscribeAsync(playerId, sink, ct);
    }

    public async Task ShutdownAsync()
    {
        List<MatchActor> live;
        lock (_gate)
        {
            foreach (var draftId in _drafts.Keys.ToList()) CancelDraft(draftId, MatchActor.ServerRestart, null);
            live = _matches.Values.Where(match => !match.Finished).ToList();
        }
        // Each match has its own loop, so end them all at once.
        await Task.WhenAll(live.Select(async match =>
        {
            try { await match.EndForShutdownAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception ex) { _logger.LogWarning(ex, "Match {MatchId} did not end cleanly at shutdown", match.Id); }
        }));
        if (live.Count > 0) _logger.LogInformation("Ended {Count} live matches for shutdown; they will not be resumed.", live.Count);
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
        if (actor.Mode == "ranked" && actor.EndReason != MatchActor.ServerRestart)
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
            _presence.TryGetValue(actor.PlayerA, out var seatA);
            _presence.TryGetValue(actor.PlayerB, out var seatB);
            var first = seatA?.Player ?? (IsAi(actor.PlayerA) ? _aiPlayer : null);
            var second = seatB?.Player ?? (IsAi(actor.PlayerB) ? _aiPlayer : null);
            if (first == null || second == null) return;
            var window = TimeSpan.FromSeconds(Math.Max(1, _options.RematchWindowSeconds));
            offer = new RematchOffer
            {
                MatchId = actor.Id,
                Mode = actor.Mode,
                First = first,
                Second = second,
                // The AI always wants a rematch.
                FirstAccepted = IsAi(first.Id),
                SecondAccepted = IsAi(second.Id),
                ExpiresAt = _clock.UtcNow.Add(window)
            };
            _rematches[actor.Id] = offer;
            if (seatA != null) seatA.RematchId = actor.Id;
            if (seatB != null) seatB.RematchId = actor.Id;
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
            Notify(offer, type, new RematchNotice
            {
                MatchId = matchId,
                Reason = reason,
                Seat = seat,
                PlayerId = seat == null ? null : byPlayerId,
                DisplayName = name,
                Name = name
            });
        }
    }

    void Notify<T>(RematchOffer offer, string type, T payload)
    {
        Send(offer.First.Id, type, payload);
        Send(offer.Second.Id, type, payload);
    }

    void Send<T>(string playerId, string type, T payload)
    {
        if (_presence.TryGetValue(playerId, out var presence))
            presence.Sink?.TryWrite(Envelope.Event(type, payload));
    }

    static RoomState RoomPayload(FriendRoom room) => new()
    {
        RoomId = room.Id,
        Code = room.Code,
        Host = Person(room.Host),
        Guest = room.Guest == null ? null : Person(room.Guest)
    };

    static PlayerRef Person(PlayerRecord player) =>
        new() { PlayerId = player.Id, DisplayName = player.DisplayName, Name = player.DisplayName };

    static T? Body<T>(JsonElement? payload) where T : class
    {
        if (payload is not { } element) return null;
        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        return ProtocolJson.Read<T>(element);
    }
}
