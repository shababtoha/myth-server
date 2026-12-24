using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Yggdrasil.Protocol;
using Codec = Yggdrasil.Protocol.Protocol;
using Godwoven.Server.Auth;
using Godwoven.Server.Matches;
using Godwoven.Server.Stores;
using Godwoven.Server.Observability;
using Microsoft.Extensions.Options;

namespace Godwoven.Server.Transport;

/// <summary>
/// Tracks the live socket for each player so a second login replaces the first
/// without the old socket's disconnect forfeiting the match.
/// </summary>
public sealed class LiveSessions
{
    sealed record Live(string ConnectionId, Action Close);

    readonly ConcurrentDictionary<string, Live> _players = new(StringComparer.Ordinal);

    public void Replace(string playerId, string connectionId, Action close)
    {
        _players.AddOrUpdate(
            playerId,
            _ => new Live(connectionId, close),
            (_, previous) =>
            {
                if (previous.ConnectionId != connectionId) previous.Close();
                return new Live(connectionId, close);
            });
    }

    public bool Release(string playerId, string connectionId)
    {
        return _players.TryGetValue(playerId, out var live)
               && live.ConnectionId == connectionId
               && _players.TryRemove(new KeyValuePair<string, Live>(playerId, live));
    }

    public void CloseAll()
    {
        foreach (var live in _players.Values) live.Close();
    }
}

sealed class LastSeen
{
    readonly IClock _clock;
    long _ticks;

    public LastSeen(IClock clock)
    {
        _clock = clock;
        Touch();
    }

    public void Touch() => Interlocked.Exchange(ref _ticks, _clock.UtcNow.UtcTicks);

    public DateTimeOffset When => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
}

public sealed class GameGateway
{
    readonly IGameCoordinator _coordinator;
    readonly ITokenService _tokens;
    readonly ServerOptions _options;
    readonly IClock _clock;
    readonly ServerMetrics _metrics;
    readonly LiveSessions _sessions;
    readonly ILogger<GameGateway> _logger;

    public GameGateway(
        IGameCoordinator coordinator,
        ITokenService tokens,
        IOptions<ServerOptions> options,
        IClock clock,
        ServerMetrics metrics,
        LiveSessions sessions,
        ILogger<GameGateway> logger)
    {
        _coordinator = coordinator;
        _tokens = tokens;
        _options = options.Value;
        _clock = clock;
        _metrics = metrics;
        _sessions = sessions;
        _logger = logger;
    }

    public async Task HandleAsync(HttpContext context)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("WebSocket required.");
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        _metrics.ConnectionOpened();
        var connectionId = Guid.NewGuid().ToString("N");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var playerId = "";
        var queue = new OutboundQueue(_options.OutboundQueueLimit, () =>
        {
            _metrics.OutboundOverflowed();
            _logger.LogWarning("Connection {ConnectionId} for player {PlayerId} fell {Limit} envelopes behind and was dropped", connectionId, playerId, _options.OutboundQueueLimit);
            // The writer may be a match actor. Abort the socket off its thread.
            _ = Task.Run(() =>
            {
                try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
            });
        });
        var outbound = queue.Writer;
        try
        {
            var send = SendLoop(socket, queue, lifetime.Token);
            await ReceiveLoop(socket, outbound, connectionId, Bearer(context), id => playerId = id, lifetime.Token);
            outbound.TryComplete();
            try { await send; } catch (OperationCanceledException) { }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException ex) { _logger.LogDebug(ex, "WebSocket closed"); }
        finally
        {
            lifetime.Cancel();
            outbound.TryComplete();
            if (!string.IsNullOrEmpty(playerId) && _sessions.Release(playerId, connectionId))
                await _coordinator.DisconnectedAsync(playerId);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); }
                catch (WebSocketException) { }
            }
            _metrics.ConnectionClosed();
        }
    }

    async Task ReceiveLoop(
        WebSocket socket,
        ChannelWriter<Envelope> outbound,
        string connectionId,
        string? presentedToken,
        Action<string> rememberPlayer,
        CancellationToken cancellationToken)
    {
        var bucket = new TokenBucket(_options.RateLimitPerSecond, _options.RateLimitBurst, _clock.UtcNow);
        var seen = new Dictionary<string, Envelope>(StringComparer.Ordinal);
        var order = new Queue<string>();
        var activity = new LastSeen(_clock);
        PlayerRecord? player = null;
        string? playerId = null;
        using var hello = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(1, _options.HelloTimeoutSeconds)));
        var heart = Heartbeat(outbound, activity, cancellationToken);

        if (!string.IsNullOrWhiteSpace(presentedToken))
        {
            player = await Accept(presentedToken, connectionId, outbound, cancellationToken);
            if (player == null)
            {
                outbound.TryWrite(Envelope.Error(null, Err.Unauthorized, "That token is not valid."));
                outbound.TryWrite(Envelope.Event(Msg.SessionBye, new ByePayload { Reason = "unauthorized" }));
                return;
            }
            playerId = player.Id;
            rememberPlayer(playerId);
            outbound.TryWrite(Envelope.Event(Msg.SessionWelcome, _coordinator.Welcome(playerId)));
        }

        var buffer = new byte[4096];
        try
        {
            while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult result;
                do
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(
                        cancellationToken,
                        playerId == null ? hello.Token : CancellationToken.None);
                    result = await socket.ReceiveAsync(buffer.AsMemory(), read.Token);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    if (result.MessageType != WebSocketMessageType.Text)
                    {
                        outbound.TryWrite(Envelope.Error(null, Err.BadMessage, "Text frames only."));
                        outbound.TryWrite(Envelope.Event(Msg.SessionBye, new ByePayload { Reason = "bad-message" }));
                        return;
                    }
                    message.Write(buffer, 0, result.Count);
                    if (message.Length > _options.MaxMessageBytes)
                    {
                        outbound.TryWrite(Envelope.Error(null, Err.BadMessage, "Message exceeds the size limit."));
                        outbound.TryWrite(Envelope.Event(Msg.SessionBye, new ByePayload { Reason = "too-large" }));
                        return;
                    }
                }
                while (!result.EndOfMessage);

                activity.Touch();
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                var envelope = Codec.Deserialize(text);
                if (envelope == null || string.IsNullOrWhiteSpace(envelope.Type))
                {
                    outbound.TryWrite(Envelope.Error(null, Err.BadMessage, "The message is not a protocol envelope."));
                    continue;
                }
                // Version 2 added the patron pick, which a version 1 app cannot answer: tell it to update and close.
                if (envelope.V != Codec.Version)
                {
                    _metrics.CommandRejected(Err.UnsupportedVersion);
                    outbound.TryWrite(Envelope.Error(envelope.Id, Err.UnsupportedVersion,
                        "This version of Godwoven is out of date. Please update the app to keep playing. (The server speaks protocol " + Codec.Version + "; the app sent " + envelope.V + ".)"));
                    outbound.TryWrite(Envelope.Event(Msg.SessionBye, new ByePayload { Reason = "unsupported-version" }));
                    return;
                }
                if (!bucket.TryTake(_clock.UtcNow))
                {
                    _metrics.CommandRejected(Err.RateLimited);
                    outbound.TryWrite(Envelope.Error(envelope.Id, Err.RateLimited, "Slow down."));
                    continue;
                }
                if (envelope.Kind != "command")
                {
                    outbound.TryWrite(Envelope.Error(envelope.Id, Err.BadMessage, "Clients send commands. Events and results travel server to client."));
                    continue;
                }
                if (string.IsNullOrWhiteSpace(envelope.Id))
                {
                    outbound.TryWrite(Envelope.Error(null, Err.BadMessage, "Commands need an id."));
                    continue;
                }
                if (seen.TryGetValue(envelope.Id, out var cached))
                {
                    outbound.TryWrite(cached);
                    continue;
                }

                Envelope response;
                if (playerId == null)
                {
                    if (envelope.Type != Msg.SessionHello)
                        response = Envelope.Error(envelope.Id, Err.Unauthorized, "Send session.hello first.");
                    else
                    {
                        player = await Accept(envelope.ReadPayload<HelloPayload>()?.Token, connectionId, outbound, cancellationToken);
                        if (player == null)
                            response = Envelope.Error(envelope.Id, Err.Unauthorized, "That token is not valid.");
                        else
                        {
                            playerId = player.Id;
                            rememberPlayer(playerId);
                            response = Envelope.Result(envelope.Id, Msg.SessionWelcome, _coordinator.Welcome(playerId));
                        }
                    }
                }
                else
                {
                    response = await _coordinator.CommandAsync(player!, envelope.Type, envelope.Id, envelope.Payload, outbound, cancellationToken);
                }

                Remember(seen, order, envelope.Id, response);
                outbound.TryWrite(response);
            }
        }
        catch (OperationCanceledException) when (playerId == null && hello.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            outbound.TryWrite(Envelope.Error(null, Err.Unauthorized, "Hello timed out."));
            outbound.TryWrite(Envelope.Event(Msg.SessionBye, new ByePayload { Reason = "hello-timeout" }));
        }
        finally
        {
            hello.Cancel();
            try { await heart; } catch (OperationCanceledException) { }
        }
    }

    async Task<PlayerRecord?> Accept(string? token, string connectionId, ChannelWriter<Envelope> outbound, CancellationToken ct)
    {
        var identity = _tokens.Validate(token ?? "");
        if (identity == null) return null;
        var player = await _coordinator.AuthenticateAsync(identity, ct);
        _sessions.Replace(player.Id, connectionId, () =>
            outbound.TryWrite(Envelope.Event(Msg.SessionBye, new ByePayload { Reason = "replaced" })));
        await _coordinator.RebindAsync(player.Id, outbound, ct);
        _logger.LogInformation("Player {PlayerId} connected", player.Id);
        return player;
    }

    static void Remember(Dictionary<string, Envelope> seen, Queue<string> order, string id, Envelope response)
    {
        seen[id] = response;
        order.Enqueue(id);
        while (order.Count > 64)
            seen.Remove(order.Dequeue());
    }

    async Task Heartbeat(ChannelWriter<Envelope> outbound, LastSeen activity, CancellationToken cancellationToken)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(1, _options.HeartbeatIntervalSeconds));
        var timeout = TimeSpan.FromSeconds(Math.Max(interval.TotalSeconds + 1, _options.HeartbeatTimeoutSeconds));
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await Task.Delay(interval, cancellationToken); }
            catch (OperationCanceledException) { return; }
            if (_clock.UtcNow - activity.When > timeout)
            {
                outbound.TryWrite(Envelope.Event(Msg.SessionBye, new ByePayload { Reason = "heartbeat" }));
                return;
            }
            outbound.TryWrite(Envelope.Event(Msg.SessionPing, new PingPayload { Nonce = Guid.NewGuid().ToString("N") }));
        }
    }

    static async Task SendLoop(WebSocket socket, OutboundQueue outbound, CancellationToken ct)
    {
        await foreach (var envelope in outbound.ReadAllAsync(ct))
        {
            var bytes = Encoding.UTF8.GetBytes(Codec.Serialize(envelope));
            await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct);
            if (envelope.Type == Msg.SessionBye && socket.State == WebSocketState.Open)
            {
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); }
                catch (WebSocketException) { }
                return;
            }
        }
    }

    static string? Bearer(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return header["Bearer ".Length..].Trim();
        var query = context.Request.Query["access_token"].ToString();
        return string.IsNullOrWhiteSpace(query) ? null : query;
    }
}
