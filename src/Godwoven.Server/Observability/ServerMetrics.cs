using System.Diagnostics.Metrics;

namespace Godwoven.Server.Observability;

/// <summary>
/// Process-local counters. The same numbers are exposed on <c>GET /metrics</c> and on the
/// <c>Godwoven.Server</c> <see cref="Meter"/> so a collector can scrape either surface.
/// </summary>
public sealed class ServerMetrics
{
    public const string MeterName = "Godwoven.Server";
    readonly Meter _meter = new(MeterName, "1.0.0");
    readonly Counter<long> _commands;
    readonly Counter<long> _rejected;
    readonly UpDownCounter<long> _connections;
    readonly UpDownCounter<long> _matches;
    readonly UpDownCounter<long> _queue;

    long _connectionCount;
    long _matchCount;
    long _queueCount;
    long _commandsAccepted;
    long _commandsRejected;
    long _outboundOverflows;

    public ServerMetrics()
    {
        _commands = _meter.CreateCounter<long>("godwoven.commands");
        _rejected = _meter.CreateCounter<long>("godwoven.commands.rejected");
        _connections = _meter.CreateUpDownCounter<long>("godwoven.connections");
        _matches = _meter.CreateUpDownCounter<long>("godwoven.matches");
        _queue = _meter.CreateUpDownCounter<long>("godwoven.queue.waiting");
    }

    public volatile bool Draining;

    public void ConnectionOpened()
    {
        Interlocked.Increment(ref _connectionCount);
        _connections.Add(1);
    }

    public void ConnectionClosed()
    {
        Interlocked.Decrement(ref _connectionCount);
        _connections.Add(-1);
    }

    public void MatchOpened()
    {
        Interlocked.Increment(ref _matchCount);
        _matches.Add(1);
    }

    public void MatchClosed()
    {
        Interlocked.Decrement(ref _matchCount);
        _matches.Add(-1);
    }

    public void QueueDepth(int depth)
    {
        var previous = Interlocked.Exchange(ref _queueCount, depth);
        var delta = depth - previous;
        if (delta != 0) _queue.Add(delta);
    }

    public void CommandAccepted(string type)
    {
        Interlocked.Increment(ref _commandsAccepted);
        _commands.Add(1, new KeyValuePair<string, object?>("type", type));
    }

    public void CommandRejected(string code)
    {
        Interlocked.Increment(ref _commandsRejected);
        _rejected.Add(1, new KeyValuePair<string, object?>("code", code));
    }

    public void OutboundOverflowed() => Interlocked.Increment(ref _outboundOverflows);

    public string Prometheus()
    {
        return string.Join('\n',
            "# HELP godwoven_connections Active WebSocket connections.",
            "# TYPE godwoven_connections gauge",
            $"godwoven_connections {Interlocked.Read(ref _connectionCount)}",
            "# HELP godwoven_matches Active matches.",
            "# TYPE godwoven_matches gauge",
            $"godwoven_matches {Interlocked.Read(ref _matchCount)}",
            "# HELP godwoven_queue_waiting Players waiting in matchmaking.",
            "# TYPE godwoven_queue_waiting gauge",
            $"godwoven_queue_waiting {Interlocked.Read(ref _queueCount)}",
            "# HELP godwoven_commands_accepted Commands the server accepted.",
            "# TYPE godwoven_commands_accepted counter",
            $"godwoven_commands_accepted {Interlocked.Read(ref _commandsAccepted)}",
            "# HELP godwoven_commands_rejected Commands the server rejected.",
            "# TYPE godwoven_commands_rejected counter",
            $"godwoven_commands_rejected {Interlocked.Read(ref _commandsRejected)}",
            "# HELP godwoven_outbound_overflows Sockets dropped because too many envelopes were waiting to be sent.",
            "# TYPE godwoven_outbound_overflows counter",
            $"godwoven_outbound_overflows {Interlocked.Read(ref _outboundOverflows)}",
            "");
    }
}

public sealed class TokenBucket
{
    readonly double _rate;
    readonly double _burst;
    double _tokens;
    DateTimeOffset _updated;

    public TokenBucket(double perSecond, double burst, DateTimeOffset now)
    {
        _rate = perSecond;
        _burst = burst;
        _tokens = burst;
        _updated = now;
    }

    public bool TryTake(DateTimeOffset now)
    {
        var elapsed = Math.Max(0, (now - _updated).TotalSeconds);
        _updated = now;
        _tokens = Math.Min(_burst, _tokens + elapsed * _rate);
        if (_tokens < 1) return false;
        _tokens -= 1;
        return true;
    }
}
