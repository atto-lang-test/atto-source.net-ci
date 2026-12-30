using System.Threading.Channels;

namespace Ores.Net.Runtime.Http;

/// <summary>Bounded local typed channel. Select reservations wait for
/// readability without dequeuing a value; only the winning token commits.</summary>
public sealed class SourceChannel<T> : IDisposable
{
    private readonly Channel<T> _queue;
    private int _readerLease, _writers;

    internal SourceChannel(int capacity)
    {
        if (capacity is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(capacity));
        _queue = Channel.CreateBounded<T>(new BoundedChannelOptions(capacity)
        { FullMode = BoundedChannelFullMode.Wait, SingleReader = false, SingleWriter = false });
    }

    public async Task WriteAsync(T value, CancellationToken cancellation)
    {
        if (Interlocked.Increment(ref _writers) > 128)
        {
            Interlocked.Decrement(ref _writers);
            throw new InvalidOperationException("Source channel pending writer quota exceeded");
        }
        try { await _queue.Writer.WriteAsync(value, cancellation); }
        finally { Interlocked.Decrement(ref _writers); }
    }

    private sealed class Reservation(SourceChannel<T> channel, CancellationToken cancellation) : ISourceSelectionReservation
    {
        private int _released;
        internal T Take()
        {
            if (Volatile.Read(ref _released) != 0) throw new InvalidOperationException("Channel read reservation retired");
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (!channel._queue.Reader.TryRead(out T? value)) throw new InvalidOperationException("Channel reservation lost its value");
                return value;
            }
            finally { Dispose(); }
        }
        object ISourceSelectionReservation.Commit() => Take()!;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) Volatile.Write(ref channel._readerLease, 0);
        }
    }

    private async Task<Reservation> ReserveAsync(CancellationToken cancellation)
    {
        if (Interlocked.CompareExchange(ref _readerLease, 1, 0) != 0)
            throw new InvalidOperationException("Source channel already has a read reservation");
        try
        {
            if (!await _queue.Reader.WaitToReadAsync(cancellation)) throw new ChannelClosedException();
            return new Reservation(this, cancellation);
        }
        catch
        {
            Volatile.Write(ref _readerLease, 0);
            throw;
        }
    }

    internal async Task<ISourceSelectionReservation> SelectReadAsync(CancellationToken cancellation) =>
        await ReserveAsync(cancellation);

    public async Task<T> ReadAsync(CancellationToken cancellation)
    {
        using Reservation lease = await ReserveAsync(cancellation);
        return lease.Take();
    }

    public void Dispose() => _queue.Writer.TryComplete();
}
