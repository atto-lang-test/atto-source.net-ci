using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Ores.Net.Runtime;

public enum SocketReadiness
{
    Ready,
    Retry,
    TimedOut,
    Cancelled,
    Closed,
    Failed
}

/// <summary>
/// Bounded host-owned socket readiness service for ActorDispatchDomains.
/// The shared carrier holding the poll lease observes readiness and calls
/// trusted completion publishers. A publisher must enqueue the ordinary
/// scheduler continuation; it must not execute a guest turn inline.
/// </summary>
public sealed class SocketReadinessReactor : SharedReactorPool.IReactor, IDisposable
{
    private const int MaxPerPoll = 64;
    private const int MaxPollMicroseconds = 10_000;
    private readonly object _gate = new();
    private readonly Socket _wakeReader;
    private readonly Socket _wakeWriter;
    private readonly int _capacity;
    private readonly Dictionary<(Socket Socket, SelectMode Direction), Watch> _active = new();
    private readonly HashSet<Watch> _timers = [];
    private readonly Dictionary<PosixOutputDescriptor, Watch> _outputs = [];
    private readonly Queue<(Watch Watch, SocketReadiness Outcome)> _ready = new();
    private int _delivering;
    private int _polling;
    private bool _closed;
    private bool _disposed;
    private Exception? _failure;

    public sealed class Watch
    {
        internal readonly Socket? Socket;
        internal readonly PosixOutputDescriptor? Output;
        internal readonly SelectMode Direction;
        internal readonly long Deadline;
        internal readonly Action<SocketReadiness> Publish;

        internal Watch(Socket? socket, SelectMode direction, long deadline,
            Action<SocketReadiness> publish, PosixOutputDescriptor? output = null)
        {
            Socket = socket;
            Output = output;
            Direction = direction;
            Deadline = deadline;
            Publish = publish;
        }
    }

    public SocketReadinessReactor(int capacity = 1024)
    {
        if (capacity < 1 || capacity > 65_536)
            throw new ArgumentOutOfRangeException(nameof(capacity));
        _capacity = capacity;
        // A private loopback wake channel interrupts Select from any submitting
        // thread. Both ends are nonblocking and owned by this reactor only.
        _wakeReader = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _wakeReader.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _wakeReader.Blocking = false;
            _wakeWriter = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                _wakeWriter.Blocking = false;
                _wakeWriter.Connect(_wakeReader.LocalEndPoint!);
            }
            catch { _wakeWriter.Dispose(); throw; }
        }
        catch { _wakeReader.Dispose(); throw; }
    }

    public int PendingCount
    {
        get { lock (_gate) return _active.Count + _timers.Count + _outputs.Count + _ready.Count + _delivering; }
    }

    public Exception? Failure { get { lock (_gate) return _failure; } }

    public Watch? TryWatch(Socket socket, SelectMode direction, TimeSpan timeout,
        Action<SocketReadiness> publish)
    {
        ArgumentNullException.ThrowIfNull(socket);
        ArgumentNullException.ThrowIfNull(publish);
        if (direction is not (SelectMode.SelectRead or SelectMode.SelectWrite))
            throw new ArgumentOutOfRangeException(nameof(direction));
        if (timeout < TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout));
        if (socket.Blocking)
            throw new ArgumentException("readiness requires a nonblocking socket", nameof(socket));
        long expiry = timeout == Timeout.InfiniteTimeSpan ? long.MaxValue :
            checked(Stopwatch.GetTimestamp() + checked((long)(timeout.TotalSeconds * Stopwatch.Frequency)));
        Watch watch;
        lock (_gate)
        {
            if (_closed || _failure is not null ||
                    _active.Count + _timers.Count + _outputs.Count + _ready.Count + _delivering >= _capacity ||
                    _active.ContainsKey((socket, direction))) return null;
            watch = new Watch(socket, direction, expiry, publish);
            _active.Add((socket, direction), watch);
        }
        Wake();
        return watch;
    }

    /// <summary>Admit a one-shot monotonic timer on the same poll lease
    /// as socket readiness. The publisher may enqueue an authenticated
    /// continuation token, but never execute guest code inline.</summary>
    public Watch? TryTimer(TimeSpan delay, Action<SocketReadiness> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        if (delay < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(delay));
        long expiry = checked(Stopwatch.GetTimestamp() +
            checked((long)(delay.TotalSeconds * Stopwatch.Frequency)));
        Watch watch;
        lock (_gate)
        {
            if (_closed || _failure is not null ||
                    _active.Count + _timers.Count + _outputs.Count + _ready.Count + _delivering >= _capacity)
                return null;
            watch = new Watch(null, SelectMode.SelectRead, expiry, publish);
            _timers.Add(watch);
        }
        Wake();
        return watch;
    }

    /// <summary>Admit one bounded nonblocking accept. The accepted socket
    /// transfers to the trusted publisher after the carrier clears readiness.</summary>
    public Watch? TryAccept(Socket listener, TimeSpan timeout,
        Action<SocketReadiness, Socket?> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        return TryWatch(listener, SelectMode.SelectRead, timeout, outcome =>
        {
            if (outcome != SocketReadiness.Ready) { publish(outcome, null); return; }
            Socket? accepted = null;
            try
            {
                accepted = AcceptReady(listener);
                accepted.Blocking = false;
            }
            catch (SocketException failure)
            {
                accepted?.Dispose();
                publish(Disposition(failure.SocketErrorCode), null);
                return;
            }
            catch (ObjectDisposedException) { accepted?.Dispose(); publish(SocketReadiness.Closed, null); return; }
            try { publish(SocketReadiness.Ready, accepted); }
            catch { accepted.Dispose(); throw; }
        });
    }

    /// <summary>One bounded read turn. Ready with zero bytes denotes TCP EOF;
    /// Retry means the advisory readiness was lost. The trusted caller retains
    /// the destination buffer until the terminal publisher returns.</summary>
    public Watch? TryRead(Socket socket, Memory<byte> destination, TimeSpan timeout,
        Action<SocketReadiness, int> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        ValidateDataLength(destination.Length);
        return TryWatch(socket, SelectMode.SelectRead, timeout, outcome =>
            TransferReady(outcome, () =>
            {
                int count = ReceiveReady(socket, destination.Span, out SocketError error);
                return (count, error);
            }, publish));
    }

    /// <summary>One bounded write turn. The callback reports the exact partial
    /// write count; a continuation may re-register the unwritten suffix.</summary>
    public Watch? TryWrite(Socket socket, ReadOnlyMemory<byte> source, TimeSpan timeout,
        Action<SocketReadiness, int> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        ValidateDataLength(source.Length);
        return TryWatch(socket, SelectMode.SelectWrite, timeout, outcome =>
            TransferReady(outcome, () =>
            {
                int count = SendReady(socket, source.Span, out SocketError error);
                return (count, error);
            }, publish));
    }

    // The descriptor owner retains the buffer and mode until its one-shot
    // registration retires. Polling occurs on the same carrier reactor
    // lease as the socket and timer snapshots.
    internal Watch? TryWriteOutput(PosixOutputDescriptor output, ReadOnlyMemory<byte> source,
        Action<SocketReadiness, int> publish)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(publish);
        ValidateDataLength(source.Length);
        Watch watch;
        lock (_gate)
        {
            if (_closed || _failure is not null ||
                _active.Count + _timers.Count + _outputs.Count + _ready.Count + _delivering >= _capacity ||
                _outputs.ContainsKey(output)) return null;
            watch = new Watch(null, SelectMode.SelectWrite, long.MaxValue, outcome =>
            {
                if (outcome != SocketReadiness.Ready) { publish(outcome, 0); return; }
                var result = output.WriteReady(source.Span);
                publish(result.State, result.Count);
            }, output);
            _outputs.Add(output, watch);
        }
        Wake();
        return watch;
    }

    private static void ValidateDataLength(int length)
    {
        if (length is < 1 or > 65_536)
            throw new ArgumentOutOfRangeException(nameof(length));
    }

    private static void TransferReady(SocketReadiness outcome,
        Func<(int Count, SocketError Error)> transfer, Action<SocketReadiness, int> publish)
    {
        if (outcome != SocketReadiness.Ready) { publish(outcome, 0); return; }
        (int count, SocketError error) result;
        try { result = transfer(); }
        catch (SocketException failure) { publish(Disposition(failure.SocketErrorCode), 0); return; }
        catch (ObjectDisposedException) { publish(SocketReadiness.Closed, 0); return; }
        SocketReadiness disposition = Disposition(result.error);
        publish(disposition, disposition == SocketReadiness.Ready ? result.count : 0);
    }

    private static SocketReadiness Disposition(SocketError error) => error switch
    {
        SocketError.Success => SocketReadiness.Ready,
        SocketError.WouldBlock or SocketError.IOPending => SocketReadiness.Retry,
        _ => SocketReadiness.Failed
    };

    // These are the only data-plane syscalls in the provider. The private
    // helpers recheck the nonblocking invariant immediately before the call.
    // The host owns the socket mode until retirement; guest code cannot access it.
    private static Socket AcceptReady(Socket socket)
    {
        if (socket.Blocking) throw new InvalidOperationException();
        return socket.Accept();
    }

    private static int ReceiveReady(Socket socket, Span<byte> buffer, out SocketError error)
    {
        if (socket.Blocking) throw new InvalidOperationException();
        return socket.Receive(buffer, SocketFlags.None, out error);
    }

    private static int SendReady(Socket socket, ReadOnlySpan<byte> buffer, out SocketError error)
    {
        if (socket.Blocking) throw new InvalidOperationException();
        return socket.Send(buffer, SocketFlags.None, out error);
    }

    public bool Cancel(Watch watch)
    {
        ArgumentNullException.ThrowIfNull(watch);
        lock (_gate)
        {
            if (!CompleteLocked(watch, SocketReadiness.Cancelled)) return false;
        }
        Wake();
        return true;
    }

    /// <summary>Fence new registrations and queue terminal completions for
    /// the existing carrier. Drain PendingCount before retiring its pool.</summary>
    public void Close()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            CompleteAllLocked(SocketReadiness.Closed);
        }
        Wake();
    }

    private bool CompleteLocked(Watch watch, SocketReadiness outcome)
    {
        if (watch.Output is { } output)
        {
            if (!_outputs.TryGetValue(output, out Watch? current) || !ReferenceEquals(watch, current))
                return false;
            _outputs.Remove(output);
        }
        else if (watch.Socket is null)
        {
            if (!_timers.Remove(watch)) return false;
        }
        else
        {
            var key = (watch.Socket, watch.Direction);
            if (!_active.TryGetValue(key, out Watch? current) || !ReferenceEquals(current, watch))
                return false;
            _active.Remove(key);
        }
        _ready.Enqueue((watch, outcome));
        return true;
    }

    private void CompleteAllLocked(SocketReadiness outcome)
    {
        foreach (Watch watch in _active.Values)
            _ready.Enqueue((watch, outcome));
        _active.Clear();
        foreach (Watch timer in _timers)
            _ready.Enqueue((timer, outcome));
        _timers.Clear();
        foreach (Watch output in _outputs.Values)
            _ready.Enqueue((output, outcome));
        _outputs.Clear();
    }

    public void Wake()
    {
        try
        {
            ReadOnlySpan<byte> signal = stackalloc byte[] { 1 };
            _wakeWriter.Send(signal);
        }
        catch (SocketException failure) when (failure.SocketErrorCode is
                SocketError.WouldBlock or SocketError.NoBufferSpaceAvailable) { }
        catch (ObjectDisposedException) { }
        catch (SocketException failure)
        {
            lock (_gate) _failure ??= failure;
        }
    }

    public void Poll(bool mayWait)
    {
        if (Interlocked.CompareExchange(ref _polling, 1, 0) != 0)
            throw new InvalidOperationException("concurrent socket readiness poll");
        try { PollOwned(mayWait); }
        finally { Volatile.Write(ref _polling, 0); }
    }

    private void PollOwned(bool mayWait)
    {
        Watch[] snapshot;
        int wait;
        lock (_gate)
        {
            if (_disposed) return;
            if (_failure is not null) CompleteAllLocked(SocketReadiness.Failed);
            snapshot = _active.Values.Concat(_timers).Concat(_outputs.Values).ToArray();
            wait = mayWait && !_closed && _ready.Count == 0 ? MaxPollMicroseconds : 0;
            long now = Stopwatch.GetTimestamp();
            foreach (Watch watch in snapshot)
            {
                double micros = Math.Max(0, (watch.Deadline - (double)now) * 1_000_000 / Stopwatch.Frequency);
                wait = (int)Math.Min(wait, Math.Ceiling(micros));
            }
        }

        var reads = new List<Socket> { _wakeReader };
        var writes = new List<Socket>();
        var errors = new HashSet<Socket>();
        foreach (Watch watch in snapshot)
        {
            if (watch.Socket is { } socket)
            {
                (watch.Direction == SelectMode.SelectRead ? reads : writes).Add(socket);
                errors.Add(socket);
            }
        }
        var errorList = errors.ToList();
        try
        {
            // Readiness of process pipes is polled alongside sockets, never
            // with a blocking descriptor syscall or a dedicated writer thread.
            var outputReadiness = new Dictionary<Watch, SocketReadiness>();
            foreach (Watch watch in snapshot)
            {
                if (watch.Output is not { } output) continue;
                SocketReadiness outcome = output.ProbeWrite();
                if (outcome == SocketReadiness.Retry) continue;
                outputReadiness.Add(watch, outcome);
                wait = 0;
            }
            Socket.Select(reads, writes, errorList, wait);
            foreach (Watch watch in snapshot)
            {
                if (watch.Output is not { } output || outputReadiness.ContainsKey(watch)) continue;
                SocketReadiness outcome = output.ProbeWrite();
                if (outcome != SocketReadiness.Retry) outputReadiness.Add(watch, outcome);
            }
            if (reads.Remove(_wakeReader)) DrainWake();
            long now = Stopwatch.GetTimestamp();
            var readable = reads.ToHashSet();
            var writable = writes.ToHashSet();
            var failed = errorList.ToHashSet();
            lock (_gate)
            {
                // Socket registrations may have been cancelled/replaced while
                // Select was parked; only the exact captured Watch can win.
                foreach (Watch watch in snapshot)
                {
                    if (watch.Output is not null)
                    {
                        if (outputReadiness.TryGetValue(watch, out SocketReadiness outcome))
                            CompleteLocked(watch, outcome);
                    }
                    else if (watch.Socket is not { } socket)
                    {
                        if (watch.Deadline <= now) CompleteLocked(watch, SocketReadiness.Ready);
                    }
                    else if (failed.Contains(socket)) CompleteLocked(watch, SocketReadiness.Failed);
                    else if (watch.Deadline <= now) CompleteLocked(watch, SocketReadiness.TimedOut);
                    else if ((watch.Direction == SelectMode.SelectRead ? readable : writable).Contains(socket))
                        CompleteLocked(watch, SocketReadiness.Ready);
                }
            }
        }
        catch (Exception failure) when (failure is SocketException or ObjectDisposedException)
        {
            lock (_gate)
            {
                _failure ??= failure;
                CompleteAllLocked(SocketReadiness.Failed);
            }
        }
        PublishReady();
    }

    private void DrainWake()
    {
        Span<byte> buffer = stackalloc byte[32];
        // More wake datagrams may arrive while draining. Leave remaining
        // readability for the next carrier poll rather than monopolize it.
        for (int i = 0; i < MaxPerPoll; ++i)
        {
            try { _wakeReader.Receive(buffer); }
            catch (SocketException failure) when (failure.SocketErrorCode == SocketError.WouldBlock) { break; }
        }
    }

    private void PublishReady()
    {
        for (int i = 0; i < MaxPerPoll; ++i)
        {
            (Watch Watch, SocketReadiness Outcome) item;
            lock (_gate)
            {
                if (!_ready.TryDequeue(out item)) break;
                ++_delivering;
            }
            try { item.Watch.Publish(item.Outcome); }
            catch (Exception failure)
            {
                // A failing trusted publisher cannot strand peer registrations.
                lock (_gate)
                {
                    _failure ??= failure;
                    CompleteAllLocked(SocketReadiness.Failed);
                }
            }
            finally { lock (_gate) --_delivering; }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_active.Count + _timers.Count + _outputs.Count + _ready.Count + _delivering != 0)
                throw new InvalidOperationException("close and drain socket watches before disposal");
            _disposed = true;
            _closed = true;
        }
        _wakeWriter.Dispose();
        _wakeReader.Dispose();
    }
}
