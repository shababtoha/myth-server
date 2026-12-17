using System.Threading.Channels;
using Yggdrasil.Protocol;

namespace Godwoven.Server.Transport;

/// <summary>
/// The envelopes waiting for one socket. Matches and the coordinator only call <c>TryWrite</c>, so a
/// socket that stops reading would otherwise grow this queue without bound. Past <c>limit</c> waiting
/// envelopes the queue completes and runs <c>onOverflow</c>, which drops the socket. The client
/// reconnects and calls <c>session.resume</c>, which replays everything it missed from the match log.
/// </summary>
public sealed class OutboundQueue
{
    readonly Channel<Envelope> _channel = Channel.CreateUnbounded<Envelope>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });
    readonly int _limit;
    readonly Action _onOverflow;
    int _waiting;
    int _overflowed;

    public OutboundQueue(int limit, Action onOverflow)
    {
        _limit = Math.Max(1, limit);
        _onOverflow = onOverflow;
        Writer = new BoundedWriter(this);
    }

    public ChannelWriter<Envelope> Writer { get; }

    public bool Overflowed => Volatile.Read(ref _overflowed) == 1;

    public int Waiting => Volatile.Read(ref _waiting);

    /// <summary>Reads envelopes in order and releases each one's slot.</summary>
    public async IAsyncEnumerable<Envelope> ReadAllAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var envelope in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            Interlocked.Decrement(ref _waiting);
            yield return envelope;
        }
    }

    bool TryWrite(Envelope item)
    {
        if (Overflowed) return false;
        if (Interlocked.Increment(ref _waiting) > _limit)
        {
            Interlocked.Decrement(ref _waiting);
            if (Interlocked.Exchange(ref _overflowed, 1) == 0)
            {
                _channel.Writer.TryComplete();
                _onOverflow();
            }
            return false;
        }
        if (_channel.Writer.TryWrite(item)) return true;
        Interlocked.Decrement(ref _waiting);
        return false;
    }

    sealed class BoundedWriter : ChannelWriter<Envelope>
    {
        readonly OutboundQueue _queue;

        public BoundedWriter(OutboundQueue queue) => _queue = queue;

        public override bool TryWrite(Envelope item) => _queue.TryWrite(item);

        public override bool TryComplete(Exception? error = null) => _queue._channel.Writer.TryComplete(error);

        public override ValueTask<bool> WaitToWriteAsync(CancellationToken cancellationToken = default) =>
            _queue.Overflowed ? ValueTask.FromResult(false) : _queue._channel.Writer.WaitToWriteAsync(cancellationToken);
    }
}
