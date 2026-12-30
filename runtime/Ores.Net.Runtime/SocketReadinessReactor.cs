using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace Ores.Net.Runtime;

public enum SocketReadiness
{
    Ready,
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
    private readonly Queue<(Watch Watch, SocketReadiness Outcome)> _ready = new();
    private int _delivering;
    private int _polling;
    private bool _closed;
    private bool _disposed;
    private Exception? _failure;

    public sealed class Watch
    {
        internal readonly Socket Socket;
        internal readonly SelectMode Direction;
        internal readonly long Deadline;
        internal readonly Action<SocketReadiness> Publish;

        internal Watch(Socket socket, SelectMode direction, long deadline,
            Action<SocketReadiness> publish)
        {
            Socket = socket;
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
        get { lock (_gate) return _active.Count + _ready.Count + _delivering; }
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
                    _active.Count + _ready.Count + _delivering >= _capacity ||
                    _active.ContainsKey((socket, direction))) return null;
            watch = new Watch(socket, direction, expiry, publish);
            _active.Add((socket, direction), watch);
        }
        Wake();
        return watch;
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
        var key = (watch.Socket, watch.Direction);
        if (!_active.TryGetValue(key, out Watch? current) || !ReferenceEquals(current, watch))
            return false;
        _active.Remove(key);
        _ready.Enqueue((watch, outcome));
        return true;
    }

    private void CompleteAllLocked(SocketReadiness outcome)
    {
        foreach (Watch watch in _active.Values)
            _ready.Enqueue((watch, outcome));
        _active.Clear();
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
            snapshot = _active.Values.ToArray();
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
            (watch.Direction == SelectMode.SelectRead ? reads : writes).Add(watch.Socket);
            errors.Add(watch.Socket);
        }
        var errorList = errors.ToList();
        try
        {
            Socket.Select(reads, writes, errorList, wait);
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
                    if (failed.Contains(watch.Socket)) CompleteLocked(watch, SocketReadiness.Failed);
                    else if (watch.Deadline <= now) CompleteLocked(watch, SocketReadiness.TimedOut);
                    else if ((watch.Direction == SelectMode.SelectRead ? readable : writable).Contains(watch.Socket))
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
            if (_active.Count + _ready.Count + _delivering != 0)
                throw new InvalidOperationException("close and drain socket watches before disposal");
            _disposed = true;
            _closed = true;
        }
        _wakeWriter.Dispose();
        _wakeReader.Dispose();
    }
}
