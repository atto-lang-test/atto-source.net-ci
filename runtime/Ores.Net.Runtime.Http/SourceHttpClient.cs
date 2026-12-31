using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Ores.Net.Runtime.Http;

// The root owns pool authority. Each request receives one exclusive socket
// lease, physically retired before a pool slot is returned.
internal sealed class SourceHttpClientHost : IAsyncDisposable
{
    private readonly SocketReadinessReactor _reactor;
    private readonly HostContinuationScheduler _scheduler;
    private readonly CancellationToken _root;
    private readonly Dictionary<string, Pool> _pools = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly HashSet<Lease> _active = [];
    private readonly List<Task> _operations = [];
    private bool _closed;
    private int _opening, _configuredConnections, _configuredWaiters;
    // The transport owns framing and every hop-by-hop field.
    private static readonly HashSet<string> TransportHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host", "Connection", "Content-Length", "Transfer-Encoding",
        "Keep-Alive", "Proxy-Connection", "TE", "Trailer", "Upgrade"
    };
    private const int RootConnectionLimit = 256, RootOpeningLimit = 256;

    internal SourceHttpClientHost(SocketReadinessReactor reactor, HostContinuationScheduler scheduler, CancellationToken root)
    { _reactor = reactor; _scheduler = scheduler; _root = root; }

    internal GuestError? Configure(string origin, long connections, long waiters, long idle, long age, long timeout)
    {
        try
        {
            if (!origin.StartsWith("http://", StringComparison.Ordinal)) throw new ArgumentException("Expected HTTP origin");
            string endpoint = SourceProcessLaunch.ParseEndpoint(origin[7..]);
            if (endpoint.EndsWith(":0", StringComparison.Ordinal) || connections is < 1 or > 64 ||
                waiters is < 0 or > 128 || idle is < 1 or > 600000 || age < idle || age > 3600000 ||
                timeout is < 1 or > 120000)
                throw new ArgumentException("Invalid HTTP pool limits");
            lock (_gate)
            {
                if (_closed || _pools.Count >= 8 || _pools.ContainsKey(endpoint) ||
                    _configuredConnections + connections > RootConnectionLimit || _configuredWaiters + waiters > RootOpeningLimit)
                    return Error("ResourceLimitError", "Origin pool configuration exhausted or duplicated");
                _pools.Add(endpoint, new Pool(_reactor, (int)connections, (int)waiters, idle, age, timeout));
                _configuredConnections += (int)connections;
                _configuredWaiters += (int)waiters;
            }
            return null;
        }
        catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException)
        { return Error("HttpError", error.Message); }
    }

    internal Task<SourceClientResponse> Request(string method, string url,
        IReadOnlyList<KeyValuePair<string, string>> headers, SourceHttpMail? owner, CancellationToken cancellation)
    {
        if (Interlocked.Increment(ref _opening) > RootOpeningLimit)
        {
            Interlocked.Decrement(ref _opening);
            return Task.FromException<SourceClientResponse>(GuestResults.Throw(Error("ResourceLimitError", "HTTP root opening quota exceeded")));
        }
        try
        {
            return Run(async () =>
            {
                try { return await OpenAsync(method, url, headers, owner, cancellation); }
                finally { Interlocked.Decrement(ref _opening); }
            });
        }
        catch
        {
            Interlocked.Decrement(ref _opening);
            throw;
        }
    }

    private async Task<SourceClientResponse> OpenAsync(string method, string url,
        IReadOnlyList<KeyValuePair<string, string>> headers, SourceHttpMail? owner, CancellationToken cancellation)
    {
        Pool pool;
        string endpoint, target;
        try
        {
            if (!url.StartsWith("http://", StringComparison.Ordinal)) throw new ArgumentException("Only numeric loopback HTTP is supported");
            int slash = url.IndexOf('/', 7);
            endpoint = SourceProcessLaunch.ParseEndpoint(slash < 0 ? url[7..] : url[7..slash]);
            target = slash < 0 ? "/" : url[slash..];
            if (!SourceProcessLaunch.CanConnect(endpoint))
                throw GuestResults.Throw(Error("PermissionError", "Outbound HTTP connection was not granted"));
            lock (_gate)
            {
                if (_closed || !_pools.TryGetValue(endpoint, out pool!))
                    throw GuestResults.Throw(Error("HttpError", "Origin pool is not configured"));
            }
            if (method is not ("GET" or "HEAD") || target.Length > 4096 || target.Any(c => c <= ' ' || c >= 127 || c == '#') ||
                headers.Count > 128)
                throw new ArgumentException("Invalid HTTP request metadata");
        }
        catch (Exception error) when (error is ArgumentException or UnauthorizedAccessException)
        { throw GuestResults.Throw(Error("HttpError", error.Message)); }

        var requestText = new StringBuilder($"{method} {target} HTTP/1.1\r\nHost: {endpoint}\r\n");
        foreach (var header in headers)
        {
            if (header.Key.Length == 0 || !header.Key.All(Token) || header.Value.Any(c => c < ' ' || c >= 127) ||
                TransportHeaders.Contains(header.Key))
                throw GuestResults.Throw(Error("HttpError", "Invalid HTTP request header"));
            if (header.Key.Length + header.Value.Length + requestText.Length > 8186)
                throw GuestResults.Throw(Error("ResourceLimitError", "HTTP request headers exceed quota"));
            requestText.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }
        byte[] request = Encoding.ASCII.GetBytes(requestText.Append("\r\n").ToString());
        var lease = new Lease(this, pool, owner, cancellation);
        try
        {
            lock (_gate)
            {
                if (_closed) throw new OperationCanceledException(_root);
                _active.Add(lease);
            }
            await lease.OpenAsync(endpoint, method, request);
            cancellation.ThrowIfCancellationRequested();
            return new SourceClientResponse(lease);
        }
        catch (Exception error)
        {
            await lease.CloseAsync(false);
            throw lease.Translate(error);
        }
    }

    internal Task<T> Run<T>(Func<Task<T>> operation)
    {
        lock (_gate)
        {
            if (_closed) throw new OperationCanceledException(_root);
            _operations.RemoveAll(task => task.IsCompleted);
            Task<T> task = Task.Factory.StartNew(operation, CancellationToken.None,
                TaskCreationOptions.DenyChildAttach, _scheduler).Unwrap();
            _operations.Add(task);
            return task;
        }
    }

    internal Task Run(Func<Task> operation)
    {
        lock (_gate)
        {
            if (_closed) throw new OperationCanceledException(_root);
            _operations.RemoveAll(task => task.IsCompleted);
            Task task = _scheduler.Run(operation);
            _operations.Add(task);
            return task;
        }
    }
    internal static GuestError Error(string kind, string message) => new(kind, message);
    internal static bool Token(char c) => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-.^_`|~".Contains(c);

    private void QueueRetirement(Lease lease)
    {
        lock (_gate)
        {
            if (_closed) return;
            Run(() => lease.CloseAsync(false));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task[] operations;
        lock (_gate) { _closed = true; operations = _operations.ToArray(); }
        // First fence submissions and join scheduler-bound operations, including
        // opens cancelled before a lease was published. Only then dispose pools.
        foreach (Task operation in operations)
        {
            try { await operation; }
            catch (OperationCanceledException) when (_root.IsCancellationRequested) { }
            catch (GuestThrowSignal) { }
        }
        Lease[] active;
        lock (_gate) active = _active.ToArray();
        foreach (var lease in active) await lease.CloseAsync(false);
        lock (_gate)
        {
            _operations.Clear();
            foreach (var pool in _pools.Values) pool.Dispose();
        }
    }

    internal sealed class Connection(Socket socket)
    {
        internal Socket Socket { get; } = socket;
        internal long Created { get; } = Environment.TickCount64;
        internal long IdleSince { get; set; }
        internal long IdleGeneration { get; set; }
        internal SocketReadinessReactor.Watch? Expiry { get; set; }
    }

    internal sealed class Pool(SocketReadinessReactor reactor, int capacity, int waiters, long idle, long age, long timeout) : IDisposable
    {
        internal readonly SemaphoreSlim Slots = new(capacity, capacity);
        internal readonly List<Connection> Idle = [];
        internal readonly object Gate = new();
        internal readonly long IdleMilliseconds = idle, AgeMilliseconds = age, TimeoutMilliseconds = timeout;
        private int _queued;
        internal bool TryQueue()
        {
            lock (Gate)
            {
                if (_queued >= waiters) return false;
                ++_queued;
                return true;
            }
        }
        internal void Dequeue() { lock (Gate) --_queued; }
        internal Connection? Take()
        {
            lock (Gate)
            {
                while (Idle.Count != 0)
                {
                    Connection next = Idle[0];
                    Idle.RemoveAt(0);
                    bool idleWasPending = next.Expiry is { } expiry && reactor.Cancel(expiry);
                    next.Expiry = null;
                    ++next.IdleGeneration;
                    long now = Environment.TickCount64;
                    if (idleWasPending && now - next.IdleSince < IdleMilliseconds && now - next.Created < AgeMilliseconds)
                        return next;
                    next.Socket.Dispose();
                }
                return null;
            }
        }
        internal void Return(Connection connection, bool reusable)
        {
            lock (Gate)
            {
                connection.IdleSince = Environment.TickCount64;
                long generation = ++connection.IdleGeneration;
                long ageRemaining = AgeMilliseconds - (connection.IdleSince - connection.Created);
                if (reusable && ageRemaining > 0)
                {
                    // A readable idle socket is stale (peer EOF or unexpected
                    // octets). Expiry and liveness share one root reactor watch.
                    connection.Expiry = reactor.TryWatch(connection.Socket, SelectMode.SelectRead,
                        TimeSpan.FromMilliseconds(Math.Min(IdleMilliseconds, ageRemaining)), state =>
                        {
                            if (state == SocketReadiness.Cancelled) return;
                            lock (Gate)
                            {
                                if (connection.IdleGeneration == generation && Idle.Remove(connection)) connection.Socket.Dispose();
                            }
                        });
                    if (connection.Expiry is not null) { Idle.Add(connection); return; }
                }
                connection.Socket.Dispose();
            }
        }
        public void Dispose()
        {
            lock (Gate)
            {
                foreach (Connection connection in Idle)
                {
                    if (connection.Expiry is { } expiry) reactor.Cancel(expiry);
                    connection.Socket.Dispose();
                }
                Idle.Clear();
            }
            Slots.Dispose();
        }
    }

    internal sealed class Lease
    {
        private readonly SourceHttpClientHost _host;
        private readonly Pool _pool;
        private readonly SourceHttpMail? _owner;
        private readonly CancellationToken _caller;
        private readonly CancellationTokenSource _stop;
        private SocketReadinessReactor.Watch? _timer;
        private readonly byte[] _input = new byte[8192];
        private int _begin, _end, _chunks;
        private bool _slot, _closed, _eof, _chunked, _closeDelimited, _connectionClose;
        private long _remaining;
        private Connection? _connection;
        private readonly SemaphoreSlim _operation = new(1, 1);
        private CancellationTokenRegistration _retirement;
        private int _reading;
        private readonly object _closeGate = new();
        private Task? _explicitClose;
        internal long Status { get; private set; }
        internal Dictionary<string, List<string>> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);

        internal Lease(SourceHttpClientHost host, Pool pool, SourceHttpMail? owner, CancellationToken caller)
        {
            _host = host; _pool = pool; _owner = owner; _caller = caller;
            _stop = CancellationTokenSource.CreateLinkedTokenSource(host._root, caller);
        }

        internal void ValidateOwner() => _owner?.ValidateHttpClientOwner();
        internal Exception Translate(Exception error)
        {
            if (_caller.IsCancellationRequested || _host._root.IsCancellationRequested)
                return new OperationCanceledException("Source HTTP owner retired", error, _caller);
            if (error is GuestThrowSignal) return error;
            if (error is IOException or SocketException or OperationCanceledException or ArgumentException)
                return GuestResults.Throw(Error("HttpError", error.Message));
            return error;
        }

        internal async Task OpenAsync(string endpoint, string method, byte[] request)
        {
            await _operation.WaitAsync();
            try
            {
                if (_closed) throw new OperationCanceledException(_caller);
                await AcquireAsync(endpoint);
                await WriteAsync(request);
                await ReadHeadersAsync(method);
                Publish();
            }
            finally { _operation.Release(); }
        }

        private async Task AcquireAsync(string endpoint)
        {
            _timer = _host._reactor.TryTimer(TimeSpan.FromMilliseconds(_pool.TimeoutMilliseconds),
                state => { if (state == SocketReadiness.Ready) try { _stop.Cancel(); } catch (ObjectDisposedException) { } });
            if (_timer is null) throw GuestResults.Throw(Error("ResourceLimitError", "HTTP timeout admission exhausted"));
            if (!await _pool.Slots.WaitAsync(0))
            {
                if (!_pool.TryQueue()) throw GuestResults.Throw(Error("ResourceLimitError", "Origin pool queue is full"));
                try { await _pool.Slots.WaitAsync(_stop.Token); }
                finally { _pool.Dequeue(); }
            }
            _slot = true;
            _stop.Token.ThrowIfCancellationRequested();
            _connection = _pool.Take();
            if (_connection is null)
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
                    { Blocking = false, NoDelay = true };
                _connection = new Connection(socket);
                int port = int.Parse(endpoint.AsSpan(10), CultureInfo.InvariantCulture);
                if (!_host._reactor.BeginConnect(socket, new IPEndPoint(IPAddress.Loopback, port)))
                {
                    var ready = new TaskCompletionSource<SocketReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
                    var watch = _host._reactor.TryWatch(socket, SelectMode.SelectWrite, Timeout.InfiniteTimeSpan,
                        state => ready.TrySetResult(state)) ?? throw new IOException("HTTP connect readiness admission exhausted");
                    using var registration = _stop.Token.Register(() => _host._reactor.Cancel(watch));
                    SocketReadiness state = await ready.Task;
                    _stop.Token.ThrowIfCancellationRequested();
                    if (state != SocketReadiness.Ready || (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.Error)! != 0)
                        throw new IOException("HTTP origin connect failed");
                }
            }
        }

        // Once headers are published, cancellation owns physical cleanup even
        // if no further source receive turn occurs.
        internal void Publish()
        {
            _retirement = _stop.Token.Register(() => _host.QueueRetirement(this));
        }

        internal async Task WriteAsync(ReadOnlyMemory<byte> data)
        {
            while (!data.IsEmpty)
            {
                int count = await TransferAsync(data, true);
                if (count == 0) throw new IOException("HTTP origin stopped accepting request");
                data = data[count..];
            }
        }

        private async Task<int> TransferAsync(ReadOnlyMemory<byte> bytes, bool write)
        {
            Socket socket = _connection!.Socket;
            while (true)
            {
                _stop.Token.ThrowIfCancellationRequested();
                var completion = new TaskCompletionSource<(SocketReadiness State, int Count)>(TaskCreationOptions.RunContinuationsAsynchronously);
                void Publish(SocketReadiness state, int count) => completion.TrySetResult((state, count));
                var watch = write
                    ? _host._reactor.TryWrite(socket, bytes, Timeout.InfiniteTimeSpan, Publish)
                    : _host._reactor.TryRead(socket, _input, Timeout.InfiniteTimeSpan, Publish);
                if (watch is null) throw new IOException("HTTP client readiness admission exhausted");
                using var registration = _stop.Token.Register(() => _host._reactor.Cancel(watch));
                var result = await completion.Task;
                _stop.Token.ThrowIfCancellationRequested();
                if (result.State == SocketReadiness.Ready) return result.Count;
                if (result.State != SocketReadiness.Retry) throw new IOException("HTTP origin socket failed");
            }
        }

        private async Task<bool> FillAsync()
        {
            if (_begin < _end) return true;
            _begin = 0; _end = await TransferAsync(default, false);
            return _end != 0;
        }
        private async Task<string> LineAsync(int limit)
        {
            var line = new StringBuilder();
            while (await FillAsync())
            {
                byte value = _input[_begin++];
                if (value == 13)
                {
                    if (!await FillAsync() || _input[_begin++] != 10) throw new IOException("Malformed HTTP line ending");
                    return line.ToString();
                }
                if (value == 10 || (value < 32 && value != 9) || value >= 127 || line.Length >= limit)
                    throw new IOException("Invalid or oversized HTTP line");
                line.Append((char)value);
            }
            throw new IOException("Truncated HTTP line");
        }

        internal async Task ReadHeadersAsync(string method)
        {
            for (int interim = 0; ; ++interim)
            {
                if (interim > 4) throw new IOException("Too many informational HTTP responses");
                string statusLine = await LineAsync(8192);
                if (!statusLine.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) || statusLine.Length < 12 ||
                    !long.TryParse(statusLine.AsSpan(9, 3), NumberStyles.None, CultureInfo.InvariantCulture, out long status) ||
                    status is < 100 or > 599 || (statusLine.Length > 12 && statusLine[12] != ' '))
                    throw new IOException("Malformed HTTP response status");
                Status = status; Headers.Clear();
                int bytes = statusLine.Length + 2;
                for (int fields = 0; ; ++fields)
                {
                    string line = await LineAsync(8192);
                    bytes += line.Length + 2;
                    if (bytes > 8192 || fields > 64) throw new IOException("HTTP response headers exceed quota");
                    if (line.Length == 0) break;
                    int colon = line.IndexOf(':');
                    if (colon <= 0 || !line[..colon].All(Token)) throw new IOException("Invalid HTTP response header");
                    string name = line[..colon], value = line[(colon + 1)..].Trim(' ', '\t');
                    if (!Headers.TryGetValue(name, out var values)) Headers.Add(name, values = []);
                    values.Add(value);
                }
                if (status >= 200) break;
                if (status == 101) throw new IOException("Protocol upgrade is unsupported");
            }
            Headers.TryGetValue("Content-Length", out var lengths);
            Headers.TryGetValue("Transfer-Encoding", out var coding);
            if (lengths?.Count > 1 || coding?.Count > 1 || (lengths is not null && coding is not null))
                throw new IOException("Ambiguous HTTP response framing");
            if (coding is not null && !coding[0].Equals("chunked", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Unsupported HTTP transfer coding");
            _chunked = coding is not null;
            _connectionClose = Headers.TryGetValue("Connection", out var connections) &&
                connections.Any(value => value.Split(',').Any(part => part.Trim().Equals("close", StringComparison.OrdinalIgnoreCase)));
            if (lengths is not null && !long.TryParse(lengths[0], NumberStyles.None, CultureInfo.InvariantCulture, out _remaining))
                throw new IOException("Invalid HTTP response length");
            if (method == "HEAD" || Status is 204 or 304) { _eof = true; return; }
            _closeDelimited = lengths is null && !_chunked;
            if (!_chunked && !_closeDelimited && _remaining == 0) _eof = true;
        }

        internal Task<T> Read<T>(long maximum, Func<long[], T> convert)
        {
            ValidateOwner();
            if (maximum is < 1 or > 8192) throw GuestResults.Throw(Error("ResourceLimitError", "HTTP chunk size exceeds quota"));
            if (Interlocked.Exchange(ref _reading, 1) != 0)
                throw GuestResults.Throw(Error("ResourceLimitError", "HTTP body already has an admitted read"));
            try
            {
                return _host.Run(async () =>
                {
                    await _operation.WaitAsync();
                    try { return convert(await ReadAsync((int)maximum)); }
                    catch (Exception error) { throw Translate(error); }
                    finally { _operation.Release(); Volatile.Write(ref _reading, 0); }
                });
            }
            catch { Volatile.Write(ref _reading, 0); throw; }
        }

        private async Task<long[]> ReadAsync(int maximum)
        {
            if (_closed) throw new IOException("HTTP body is closed");
            _stop.Token.ThrowIfCancellationRequested();
            if (_eof) return [];
            if (_chunked && _remaining == 0)
            {
                string line = await LineAsync(1024);
                int semicolon = line.IndexOf(';');
                string size = semicolon < 0 ? line : line[..semicolon];
                if (++_chunks > 32768 || size.Length == 0 || !long.TryParse(size, NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out _remaining) || _remaining < 0)
                    throw new IOException("Invalid HTTP chunk size");
                if (_remaining == 0)
                {
                    int bytes = 0;
                    for (int count = 0; ; ++count)
                    {
                        string trailer = await LineAsync(8192);
                        bytes += trailer.Length + 2;
                        if (count > 64 || bytes > 8192) throw new IOException("HTTP trailers exceed quota");
                        if (trailer.Length == 0) break;
                        int colon = trailer.IndexOf(':');
                        if (colon <= 0 || !trailer[..colon].All(Token) ||
                            trailer[..colon].Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                            trailer[..colon].Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
                            throw new IOException("Invalid HTTP trailer field");
                    }
                    _eof = true; return [];
                }
            }
            if (!await FillAsync())
            {
                if (_closeDelimited) { _eof = true; return []; }
                throw new IOException("Truncated HTTP response body");
            }
            int countBytes = Math.Min(maximum, _end - _begin);
            if (!_closeDelimited) countBytes = (int)Math.Min(countBytes, _remaining);
            long[] result = new long[countBytes];
            for (int i = 0; i < countBytes; i++) result[i] = _input[_begin++];
            if (!_closeDelimited)
            {
                _remaining -= countBytes;
                if (_remaining == 0)
                {
                    if (_chunked && await LineAsync(0) != "") throw new IOException("Malformed chunk delimiter");
                    if (!_chunked) _eof = true;
                }
            }
            return result;
        }

        internal Task Close()
        {
            ValidateOwner();
            lock (_closeGate)
            {
                if (_explicitClose is not null) return _explicitClose;
                if (Volatile.Read(ref _reading) != 0)
                    try { _stop.Cancel(); } catch (ObjectDisposedException) { }
                return _explicitClose = _host.Run(() => CloseAsync(true));
            }
        }
        internal async Task CloseAsync(bool allowReuse)
        {
            await _operation.WaitAsync();
            try
            {
                if (_closed) return;
                _closed = true;
                _retirement.Dispose();
                if (_timer is not null) _host._reactor.Cancel(_timer);
                if (_connection is not null) _pool.Return(_connection, allowReuse && _eof && _begin == _end &&
                    !_connectionClose && !_closeDelimited && !_stop.IsCancellationRequested);
                if (_slot) _pool.Slots.Release();
                _stop.Dispose();
                lock (_host._gate) _host._active.Remove(this);
            }
            finally { _operation.Release(); }
        }
    }
}

public sealed class SourceClientResponse
{
    private readonly SourceHttpClientHost.Lease _lease;
    private int _taken;
    internal SourceClientResponse(SourceHttpClientHost.Lease lease) { _lease = lease; }
    public long Status { get { _lease.ValidateOwner(); return _lease.Status; } }
    public string[] HeaderValues(string name)
    {
        _lease.ValidateOwner();
        return _lease.Headers.TryGetValue(name, out var values) ? values.ToArray() : [];
    }
    public SourceClientBody TakeBody()
    {
        _lease.ValidateOwner();
        if (Interlocked.Exchange(ref _taken, 1) != 0)
            throw GuestResults.Throw(SourceHttpClientHost.Error("HttpError", "HTTP response body already taken"));
        return new SourceClientBody(_lease);
    }
    public Task Close() => _lease.Close();
}

public sealed class SourceClientBody
{
    private readonly SourceHttpClientHost.Lease _lease;
    internal SourceClientBody(SourceHttpClientHost.Lease lease) => _lease = lease;
    public Task<T> ReadChunk<T>(long maximum, Func<long[], T> convert) => _lease.Read(maximum, convert);
    public Task Close() => _lease.Close();
}
