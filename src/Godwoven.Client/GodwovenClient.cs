using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Yggdrasil.Protocol;
using Wire = Yggdrasil.Protocol.Protocol;

namespace Godwoven.Client;

public sealed class GuestLogin
{
    public required string AccessToken { get; init; }
    public required string PlayerId { get; init; }
    public required string DisplayName { get; init; }
}

public sealed class GodwovenClient : IAsyncDisposable
{
    readonly Channel<Envelope> _events = Channel.CreateUnbounded<Envelope>();
    readonly ConcurrentDictionary<string, TaskCompletionSource<Envelope>> _pending = new(StringComparer.Ordinal);
    readonly SemaphoreSlim _send = new(1, 1);
    readonly List<Envelope> _history = new();
    readonly object _historyGate = new();
    int _disposed;
    WebSocket? _socket;
    CancellationTokenSource? _lifetime;
    Task? _receive;

    public ChannelReader<Envelope> Events => _events.Reader;

    /// <summary>
    /// When the server opens a patron pick (match.v3.pick), answer at once with the suggested starter
    /// pair. On by default so bots and smoke tests don't stall; turn it off to pick yourself.
    /// </summary>
    public bool AutoPickPatrons { get; set; } = true;

    public const string PickEvent = "match.v3.pick";

    /// <summary>The envelope version this client sends (Yggdrasil's Protocol.Version). Version 2 has the patron pick.</summary>
    public const int ProtocolVersion = Wire.Version;

    public IReadOnlyList<Envelope> History
    {
        get
        {
            lock (_historyGate) return _history.ToList();
        }
    }

    public static async Task<GuestLogin> GuestAsync(HttpClient http, string displayName, CancellationToken cancellationToken = default)
    {
        using var response = await http.PostAsJsonAsync("/v1/auth/guest", new GuestAuthRequest { DisplayName = displayName }, ProtocolJsonContext.Default.GuestAuthRequest, cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync(ProtocolJsonContext.Default.GuestAuthResponse, cancellationToken)
                   ?? throw new InvalidOperationException("Guest login returned an empty body.");
        return new GuestLogin
        {
            AccessToken = body.AccessToken ?? throw new InvalidOperationException("Guest login omitted the token."),
            PlayerId = body.PlayerId ?? "",
            DisplayName = body.DisplayName ?? displayName
        };
    }

    public async Task ConnectAsync(Uri websocketUri, CancellationToken cancellationToken = default)
    {
        var socket = new ClientWebSocket();
        await socket.ConnectAsync(websocketUri, cancellationToken);
        await AdoptAsync(socket, cancellationToken);
    }

    public async Task AdoptAsync(WebSocket socket, CancellationToken cancellationToken = default)
    {
        _socket = socket;
        _lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _receive = ReceiveLoop(socket, _lifetime.Token);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        await foreach (var envelope in _events.Reader.ReadAllAsync(timeout.Token))
        {
            if (envelope.Type == Msg.SessionWelcome) return;
            if (envelope.Kind == "error")
                throw new InvalidOperationException(envelope.ReadPayload<ErrorPayload>()?.Message ?? "Connection rejected.");
        }
    }

    public Task<Envelope> CommandAsync<T>(string type, T payload, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        if (_socket == null) throw new InvalidOperationException("Connect before sending commands.");
        return SendAndWaitAsync(Envelope.Command(type, payload), cancellationToken, timeout);
    }

    public Task<Envelope> SendCommandAsync(Envelope command, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        if (_socket == null) throw new InvalidOperationException("Connect before sending commands.");
        return SendAndWaitAsync(command, cancellationToken, timeout);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _lifetime?.Cancel(); } catch (ObjectDisposedException) { }
        try { _socket?.Abort(); } catch (WebSocketException) { }
        if (_receive != null)
        {
            try { await _receive.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }
        try { _socket?.Dispose(); } catch (Exception) { }
        _events.Writer.TryComplete();
        try { _send.Dispose(); } catch (ObjectDisposedException) { }
        try { _lifetime?.Dispose(); } catch (ObjectDisposedException) { }
    }

    async Task<Envelope> SendAndWaitAsync(Envelope command, CancellationToken cancellationToken, TimeSpan? timeout)
    {
        var waiter = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[command.Id!] = waiter;
        await SendAsync(command, cancellationToken);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        try
        {
            return await waiter.Task.WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _pending.TryRemove(command.Id!, out _);
            throw new TimeoutException("No result for " + command.Type + ".");
        }
    }

    static V3PatronPicksPayload? StarterOf(Envelope envelope)
    {
        if (envelope.Payload is not { ValueKind: System.Text.Json.JsonValueKind.Object } payload) return null;
        if (!payload.TryGetProperty("starter", out var starter) || starter.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
        return new V3PatronPicksPayload
        {
            Offense = starter.TryGetProperty("offense", out var o) ? o.GetString() : null,
            Defense = starter.TryGetProperty("defense", out var d) ? d.GetString() : null
        };
    }

    async Task PickQuietlyAsync(V3PatronPicksPayload picks, CancellationToken cancellationToken)
    {
        try { await SendAndWaitAsync(Envelope.Command(Msg.V3Patrons, picks), cancellationToken, null); }
        catch (Exception) { }
    }

    async Task ReceiveLoop(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        try
        {
            while (!cancellationToken.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    message.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                var envelope = Wire.Deserialize(text);
                if (envelope == null) continue;
                if (envelope.Type == Msg.SessionPing)
                {
                    var pong = Envelope.Command(Msg.SessionPong, new PongPayload { Nonce = envelope.ReadPayload<PingPayload>()?.Nonce });
                    _ = SendAsync(pong, cancellationToken);
                    continue;
                }
                lock (_historyGate) _history.Add(envelope);
                if (AutoPickPatrons && envelope.Type == PickEvent && envelope.Kind != "result" && StarterOf(envelope) is { } starter)
                    _ = PickQuietlyAsync(starter, cancellationToken);
                if ((envelope.Kind == "result" || envelope.Kind == "error") && envelope.Id != null && _pending.TryRemove(envelope.Id, out var waiter))
                    waiter.TrySetResult(envelope);
                else
                    _events.Writer.TryWrite(envelope);
            }
        }
        catch (OperationCanceledException) { }
        catch (WebSocketException) { }
        finally
        {
            _events.Writer.TryComplete();
        }
    }

    async Task SendAsync(Envelope envelope, CancellationToken cancellationToken)
    {
        if (_socket == null) return;
        var bytes = Encoding.UTF8.GetBytes(Wire.Serialize(envelope));
        await _send.WaitAsync(cancellationToken);
        try
        {
            if (_socket.State == WebSocketState.Open)
                await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            _send.Release();
        }
    }
}
