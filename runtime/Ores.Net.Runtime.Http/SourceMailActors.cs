using System.Buffers.Binary;
using System.Text;

namespace Ores.Net.Runtime.Http;

public readonly record struct SourceSendAck(long Sequence);
public sealed record SourceSendError(long Code, string Message);

/// <summary>State is null for a stateless actor. An actor whose state cannot be
/// restored after a failure is never restarted; it ends with that failure.</summary>
public sealed record SourceMailActorBehavior(Func<SourceMail, Task> Receive, SourceActorState? State, bool Restartable,
    Action<SourceLocalActorContext>? TearDown = null);

public sealed class SourceActorFailureException(string message, Exception inner) : Exception(message, inner);

/// <summary>One admitted message. Its receive may suspend: every resumed
/// segment runs as a separate physical turn of the owning actor.</summary>
public sealed class SourceMail : SourceLocalActorContext
{
    private readonly object _payload;
    public long Sequence { get; }
    internal SourceMail(ActorContext actor, long sequence, object payload) : base(actor)
    { Sequence = sequence; _payload = payload; }

    public T Value<T>() => _payload is T value ? value :
        throw new InvalidOperationException("Actor mail has a different message type");
}

/// <summary>Counts accepted messages until their receive finishes. Work a
/// receive sends is counted before that receive ends, so zero is quiescence.</summary>
internal sealed class SourceMailQuiescence
{
    private readonly object _gate = new();
    private long _pending;
    private TaskCompletionSource? _idle;
    internal void Add() { lock (_gate) ++_pending; }
    internal void Release(long count = 1)
    {
        TaskCompletionSource? idle = null;
        lock (_gate)
        {
            _pending -= count;
            if (_pending == 0) { idle = _idle; _idle = null; }
        }
        idle?.TrySetResult();
    }
    internal Task WhenIdle()
    {
        lock (_gate)
            return _pending == 0 ? Task.CompletedTask
                : (_idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }
}

/// <summary>A general actor that receives ActorMail&lt;T&gt;. An ordinary actor
/// admits further receives while others are suspended; a serial actor admits
/// one at a time. Guest code only ever runs on this actor's physical turns.</summary>
public sealed class SourceMailActorRef
{
    internal const int DataCapacity = 512, MaximumLiveReceives = 64, MaximumRestarts = 3;
    private const int InlineTextBytes = 256 * 1024;
    private static readonly long RestartWindow = 10 * System.Diagnostics.Stopwatch.Frequency;
    private enum Token : byte { Start, Int, Bool, Text, Object, Resume, Pump, Stop }

    private readonly object _gate = new();
    private readonly ActorRuntime _runtime;
    private readonly string _name;
    private readonly Func<SourceLocalActorContext, SourceMailActorBehavior> _factory;
    private readonly SourceMailQuiescence _quiescence;
    private readonly Action<string> _report;
    private readonly int _capacity, _maximumLive;
    private readonly CancellationTokenSource _ending = new();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<long, object> _objects = [];
    private readonly Dictionary<long, (ReceiveScheduler Scheduler, Task Task)> _resumes = [];
    // Turn-confined: messages held back while the live-receive limit is reached.
    private readonly Queue<(long Sequence, object Payload)> _deferred = [];
    private readonly HashSet<ReceiveScheduler> _live = [];
    private readonly Queue<long> _failures = [];
    private ActorRef _actor;
    private SourceMailActorBehavior? _behavior;
    private Exception? _failure;
    private long _nextSequence, _nextResume;
    private int _queued, _outstanding;
    private bool _stopping, _stopPosted, _ended;

    private SourceMailActorRef(ActorRuntime runtime, string name, int maximumLive, int capacity,
        SourceMailQuiescence quiescence, Action<string> report,
        Func<SourceLocalActorContext, SourceMailActorBehavior> factory)
    {
        _runtime = runtime; _name = name; _maximumLive = maximumLive; _capacity = capacity;
        _quiescence = quiescence; _report = report; _factory = factory;
    }

    internal static SourceMailActorRef Spawn(ActorRuntime runtime, HostContinuationScheduler scheduler, ActorKind kind,
        string name, bool serial, SourceMailQuiescence quiescence, Action<string> report,
        Func<SourceLocalActorContext, SourceMailActorBehavior> factory,
        ActorRuntime.ActorWorkersSupervisor? workers = null, int mailboxCapacity = 0)
    {
        var actor = new SourceMailActorRef(runtime, name, serial ? 1 : MaximumLiveReceives,
            mailboxCapacity == 0 ? DataCapacity : Math.Min(DataCapacity, mailboxCapacity), quiescence, report, factory);
        // The DATA bound is enforced here. The runtime mailbox stays wider so
        // full DATA can never refuse a resumption or a stop.
        actor._actor = workers is not null ? runtime.SpawnUnderWorkers(workers, kind, actor.Dispatch)
            : runtime.Spawn(kind, actor.Dispatch);
        Task retirement = runtime.ObserveTermination(actor._actor);
        _ = scheduler.Run(() => actor.ObserveRetirementAsync(retirement));
        runtime.PostHostMessage(actor._actor, [(byte)Token.Start]);
        return actor;
    }

    public Task GetReady() => _ready.Task;
    public Task GetDone() => _done.Task;

    public SourceOperation<SourceSendAck, SourceSendError> Send<T>(T message) where T : notnull
    {
        lock (_gate)
        {
            if (_ended) return Refuse(3, "TERMINATED: actor " + _name + " has ended");
            if (_stopping) return Refuse(2, "CLOSED: actor " + _name + " is stopping");
            if (_queued >= _capacity) return Refuse(1, "FULL: mailbox of actor " + _name + " is full");
            long sequence = _nextSequence;
            Token token = message switch { long => Token.Int, bool => Token.Bool, string => Token.Text, _ => Token.Object };
            int size = message is string text ? Encoding.UTF8.GetByteCount(text) : 8;
            if (size > InlineTextBytes) { token = Token.Object; size = 8; }
            byte[] bytes = new byte[9 + (token == Token.Object ? 0 : size)];
            bytes[0] = (byte)token;
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), sequence);
            if (token == Token.Int) BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(9), (long)(object)message);
            else if (token == Token.Bool) bytes[9] = (bool)(object)message ? (byte)1 : (byte)0;
            else if (token == Token.Text) Encoding.UTF8.GetBytes((string)(object)message, bytes.AsSpan(9));
            else _objects.Add(sequence, message);
            // Count before publication: the actor may finish at once.
            _quiescence.Add();
            try { _runtime.PostHostMessage(_actor, bytes); }
            catch (InvalidOperationException)
            {
                _objects.Remove(sequence);
                _quiescence.Release();
                return Refuse(1, "FULL: mailbox of actor " + _name + " cannot admit the message");
            }
            ++_nextSequence; ++_queued; ++_outstanding;
            return SourceOperation<SourceSendAck, SourceSendError>.Success(new SourceSendAck(sequence));
        }
    }

    private static SourceOperation<SourceSendAck, SourceSendError> Refuse(long code, string message) =>
        SourceOperation<SourceSendAck, SourceSendError>.Failure(new SourceSendError(code, message));

    /// <summary>Graceful: closes admission, lets accepted messages finish, then
    /// runs tear_down on the actor's own turn.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_stopping || _ended) return;
            _stopping = true;
            if (_outstanding == 0) PostStopLocked();
        }
    }

    private void PostStopLocked()
    {
        if (_stopPosted) return;
        _stopPosted = true;
        try { _runtime.PostHostMessage(_actor, [(byte)Token.Stop]); }
        catch (InvalidOperationException) { try { _runtime.Stop(_actor); } catch (InvalidOperationException) { } }
    }

    private void Dispatch(ActorContext context, ReadOnlyMemory<byte> memory)
    {
        ReadOnlySpan<byte> bytes = memory.Span;
        var token = (Token)bytes[0];
        switch (token)
        {
            case Token.Start: Start(context); return;
            case Token.Pump: Pump(context); return;
            case Token.Stop:
                if (_ended) return;
                try { _behavior?.TearDown?.Invoke(new SourceLocalActorContext(context)); }
                catch (Exception failure) { _failure = failure; }
                End(context);
                return;
            case Token.Resume:
            {
                (ReceiveScheduler Scheduler, Task Task) resume;
                lock (_gate)
                    if (!_resumes.Remove(BinaryPrimitives.ReadInt64LittleEndian(bytes[1..]), out resume)) return;
                Run(context, resume.Scheduler, resume.Task);
                return;
            }
        }
        long sequence = BinaryPrimitives.ReadInt64LittleEndian(bytes[1..]);
        object? payload;
        lock (_gate)
        {
            if (_ended) return;
            payload = token switch
            {
                Token.Int => BinaryPrimitives.ReadInt64LittleEndian(bytes[9..]),
                Token.Bool => bytes[9] != 0,
                Token.Text => Encoding.UTF8.GetString(bytes[9..]),
                _ => _objects.Remove(sequence, out object? moved) ? moved : null
            };
        }
        if (payload is null) throw new InvalidOperationException("Actor mail lost its payload");
        if (_live.Count >= _maximumLive || _deferred.Count != 0) _deferred.Enqueue((sequence, payload));
        else Begin(context, sequence, payload);
    }

    private void Start(ActorContext context)
    {
        try
        {
            _behavior = _factory(new SourceLocalActorContext(context));
            if (_behavior.State is { } state) { state.Commit(); state.TurnScoped = true; }
            context.StageHostReply(() => _ready.TrySetResult(),
                () => _ready.TrySetException(new InvalidOperationException("Actor " + _name + " start was discarded")));
        }
        catch (Exception failure)
        {
            // A failed start settles READY and DONE; it is never restarted.
            _failure = failure;
            _ready.TrySetException(new SourceActorFailureException("actor " + _name + " failed to start: " + failure.Message, failure));
            End(context);
        }
    }

    private void Begin(ActorContext context, long sequence, object payload)
    {
        lock (_gate) --_queued;
        var receive = new ReceiveScheduler(this, new SourceMail(context, sequence, payload));
        _live.Add(receive);
        SourceMailActorBehavior behavior = _behavior ?? throw new InvalidOperationException("Actor is not started");
        CancellationToken prior = SourceHttpEnvironment.TaskCancellation.Value;
        SourceHttpEnvironment.TaskCancellation.Value = _ending.Token;
        Task<Task> entry;
        try { entry = new Task<Task>(() => behavior.Receive(receive.Mail), CancellationToken.None, TaskCreationOptions.DenyChildAttach); }
        finally { SourceHttpEnvironment.TaskCancellation.Value = prior; }
        receive.Entry = entry;
        Run(context, receive, entry);
    }

    private void Run(ActorContext context, ReceiveScheduler receive, Task segment)
    {
        if (_ended || !_live.Contains(receive)) return;
        receive.RunTurn(context, segment);
        Task outcome = receive.Entry.IsCompletedSuccessfully ? receive.Entry.Result : receive.Entry;
        if (outcome.IsFaulted || outcome.IsCanceled)
        {
            Fail(context, outcome.Exception?.InnerException ?? new OperationCanceledException("receive was cancelled"));
            return;
        }
        // Each finished turn is a commit point, including one that suspends.
        _behavior!.State?.Commit();
        if (!outcome.IsCompleted) return;
        _live.Remove(receive);
        Settle(1);
        SchedulePump();
    }

    private void SchedulePump()
    {
        if (_deferred.Count == 0) return;
        try { _runtime.PostHostMessage(_actor, [(byte)Token.Pump]); }
        catch (InvalidOperationException) { }
    }

    private void Pump(ActorContext context)
    {
        if (_ended || _live.Count >= _maximumLive || !_deferred.TryDequeue(out var next)) return;
        Begin(context, next.Sequence, next.Payload);
        if (_live.Count < _maximumLive) SchedulePump();
    }

    private void Settle(int receives)
    {
        lock (_gate)
        {
            _outstanding -= receives;
            if (_stopping && _outstanding == 0) PostStopLocked();
        }
        _quiescence.Release(receives);
    }

    // The failed message and every suspended receive of this incarnation are
    // abandoned. Messages that never started stay queued for the next one.
    private void Fail(ActorContext context, Exception failure)
    {
        long now = System.Diagnostics.Stopwatch.GetTimestamp();
        while (_failures.TryPeek(out long oldest) && now - oldest > RestartWindow) _failures.Dequeue();
        _failures.Enqueue(now);
        int abandoned = _live.Count;
        lock (_gate)
            foreach (long resume in _resumes.Keys.ToArray())
                if (_live.Contains(_resumes[resume].Scheduler)) _resumes.Remove(resume);
        _live.Clear();
        SourceMailActorBehavior behavior = _behavior!;
        if (!behavior.Restartable || _failures.Count > MaximumRestarts)
        {
            _failure = failure;
            _report("actor " + _name + " ended after a failure: " + failure.Message);
            End(context);
            return;
        }
        _report("actor " + _name + " restarted after a failure: " + failure.Message);
        try
        {
            object[]? stored = behavior.State?.ExportCommitted(context);
            behavior.State?.Release(context);
            _behavior = _factory(new SourceLocalActorContext(context));
            if (_behavior.State is { } state)
            {
                state.Commit();
                state.TurnScoped = true;
                state.ImportCommitted(context, stored!);
            }
        }
        catch (Exception restart)
        {
            _failure = restart;
            _report("actor " + _name + " could not restart: " + restart.Message);
            End(context);
            return;
        }
        Settle(abandoned);
        SchedulePump();
    }

    private void End(ActorContext context)
    {
        int abandoned;
        lock (_gate)
        {
            if (_ended) return;
            _ended = _stopping = true;
            abandoned = _outstanding;
            _outstanding = _queued = 0;
            _objects.Clear();
            _resumes.Clear();
        }
        _deferred.Clear();
        _live.Clear();
        _ending.Cancel();
        _quiescence.Release(abandoned);
        _runtime.Stop(context.Self);
    }

    private async Task ObserveRetirementAsync(Task retirement)
    {
        Exception? fault = null;
        try { await retirement; }
        catch (Exception error) { fault = error; }
        int abandoned;
        lock (_gate)
        {
            abandoned = _outstanding;
            _outstanding = _queued = 0;
            _ended = _stopping = true;
        }
        if (abandoned != 0) _quiescence.Release(abandoned);
        fault ??= _failure;
        _ready.TrySetException(fault ?? new InvalidOperationException("Actor " + _name + " ended before it was ready"));
        _ = _ready.Task.Exception;
        if (fault is null) _done.TrySetResult();
        else
        {
            _done.TrySetException(new SourceActorFailureException("actor " + _name + " failed: " + fault.Message, fault));
            _ = _done.Task.Exception;
        }
        _behavior = null;
    }

    /// <summary>One live receive. C# captures this scheduler at each await, so
    /// a timer or I/O completion can only post a resumption to the mailbox.</summary>
    private sealed class ReceiveScheduler(SourceMailActorRef owner, SourceMail mail) : TaskScheduler
    {
        [ThreadStatic] private static ReceiveScheduler? s_running;
        internal SourceMail Mail { get; } = mail;
        internal Task<Task> Entry { get; set; } = null!;

        internal void RunTurn(ActorContext context, Task segment)
        {
            ReceiveScheduler? prior = s_running;
            s_running = this;
            Mail.Actor = context;
            try
            {
                if (segment == Entry) segment.RunSynchronously(this);
                else if (!TryExecuteTask(segment)) throw new InvalidOperationException("Receive segment already ran");
            }
            finally { s_running = prior; }
        }

        protected override void QueueTask(Task task)
        {
            lock (owner._gate)
            {
                // An ended incarnation never runs its suspended segments.
                if (owner._ended) return;
                long id = owner._nextResume++;
                byte[] bytes = new byte[9];
                bytes[0] = (byte)Token.Resume;
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1), id);
                owner._resumes.Add(id, (this, task));
                try { owner._runtime.PostHostMessage(owner._actor, bytes); }
                catch { owner._resumes.Remove(id); throw; }
            }
        }

        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) =>
            !taskWasPreviouslyQueued && s_running == this && TryExecuteTask(task);
        protected override IEnumerable<Task>? GetScheduledTasks() => null;
    }
}
