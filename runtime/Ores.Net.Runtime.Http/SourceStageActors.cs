using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;

namespace Ores.Net.Runtime.Http;

public sealed record SourceStageBehavior(Func<SourceStageMail, Task> RunReceive,
    Action<SourceLocalActorContext>? TearDown = null);

/// <summary>One serial streaming actor. A DATA token acquires its logical
/// receive until the final authenticated physical turn commits retirement.
/// Each suspended continuation is redeemed through a distinct mailbox token.</summary>
public sealed class SourceStageActorRef
{
    private readonly object _gate = new();
    private readonly ActorRuntime _runtime;
    private readonly HostContinuationScheduler _scheduler;
    private readonly Func<SourceLocalActorContext, SourceStageBehavior> _factory;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Guid _initial = Guid.NewGuid(), _stop = Guid.NewGuid();
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private ActorRef _actor;
    private SourceStageBehavior? _behavior;
    private Func<object, CancellationToken, Task>? _emit;
    private Invocation? _active;
    private bool _stopPosted, _retired;
    internal Type Input { get; }
    internal Type Output { get; }
    internal Task Ready => _ready.Task;

    internal sealed class Invocation(object value, CancellationTokenSource cancellation)
    {
        internal Guid Initial { get; } = Guid.NewGuid();
        internal object? Payload = value;
        internal CancellationTokenSource Cancellation { get; } = cancellation;
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal SourceStageMail? Mail;
        internal Task? Guest;
        internal Guid ResumeToken;
        internal Action<ActorContext>? Resume;
        internal bool Delivered;
        internal Exception? AdmissionFailure;
    }

    private SourceStageActorRef(ActorRuntime runtime, HostContinuationScheduler scheduler, Type input, Type output,
        Func<SourceLocalActorContext, SourceStageBehavior> factory)
    { _runtime = runtime; _scheduler = scheduler; Input = input; Output = output; _factory = factory; }

    internal static SourceStageActorRef Spawn(ActorRuntime runtime, HostContinuationScheduler scheduler,
        Type input, Type output, Func<SourceLocalActorContext, SourceStageBehavior> factory)
    {
        var stage = new SourceStageActorRef(runtime, scheduler, input, output, factory);
        stage._actor = runtime.Spawn(ActorKind.Shared, stage.Dispatch);
        Task retirement = runtime.ObserveTermination(stage._actor);
        try
        {
            _ = scheduler.Run(() => stage.ObserveRetirementAsync(retirement));
            runtime.PostHostMessage(stage._actor, stage._initial.ToByteArray());
            return stage;
        }
        catch { runtime.Stop(stage._actor); throw; }
    }

    internal void BindOutput(Func<object, CancellationToken, Task> emit)
    {
        lock (_gate)
        {
            if (_emit is not null || _stopping.IsCancellationRequested)
                throw new InvalidOperationException("Actor stream output is already connected or closed");
            _emit = emit;
        }
    }

    internal void RollbackOutput(Func<object, CancellationToken, Task> expected)
    {
        lock (_gate)
            if (_active is null && ReferenceEquals(_emit, expected)) _emit = null;
    }

    internal async Task DeliverAsync(object payload, CancellationToken cancellation)
    {
        await Ready;
        cancellation.ThrowIfCancellationRequested();
        Invocation invocation;
        lock (_gate)
        {
            if (payload.GetType() != Input || _active is not null || _emit is null || _stopping.IsCancellationRequested)
                throw new InvalidOperationException("Serial stage DATA admission failed");
            invocation = new Invocation(payload, CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stopping.Token));
            _active = invocation;
            try { _runtime.PostHostMessage(_actor, invocation.Initial.ToByteArray()); }
            catch { _active = null; invocation.Cancellation.Dispose(); throw; }
        }
        // A canceled sender still joins the physical receive retirement.
        await invocation.Finished.Task;
    }

    internal Task Emit<T>(Invocation invocation, T value)
    {
        Func<object, CancellationToken, Task> output;
        lock (_gate)
        {
            if (!ReferenceEquals(_active, invocation) || typeof(T) != Output || value is null)
                throw new InvalidOperationException("Stage output lacks its invocation or nominal type");
            output = _emit ?? throw new InvalidOperationException("Stage output is unconnected");
        }
        return output(value, invocation.Cancellation.Token);
    }

    internal Task<T> StartOperation<T>(Invocation invocation, Func<Task<T>> operation) =>
        Task.Factory.StartNew(async () =>
        {
            CancellationToken prior = SourceHttpEnvironment.TaskCancellation.Value;
            SourceHttpEnvironment.TaskCancellation.Value = invocation.Cancellation.Token;
            try { invocation.Cancellation.Token.ThrowIfCancellationRequested(); return await operation(); }
            finally { SourceHttpEnvironment.TaskCancellation.Value = prior; }
        }, CancellationToken.None, TaskCreationOptions.DenyChildAttach, _scheduler).Unwrap();

    internal void Schedule(Invocation invocation, ActorContext actor, Task task, Action<ActorContext> continuation)
    {
        actor.ValidateActiveTurn();
        Guid token = Guid.NewGuid();
        lock (_gate)
        {
            if (!ReferenceEquals(_active, invocation) || actor.Self != _actor || invocation.Resume is not null)
                throw new InvalidOperationException("Stage continuation admission is invalid");
            invocation.Resume = continuation;
            invocation.ResumeToken = token;
        }
        ActorArenaLifetimePin pin = actor.PinLifetime();
        try
        {
            _ = _scheduler.Run(async () =>
            {
                try
                {
                    try { await task; } catch (Exception) { /* The source awaiter observes the exact outcome. */ }
                    lock (_gate)
                    {
                        if (!ReferenceEquals(_active, invocation) || invocation.ResumeToken != token) return;
                        _runtime.PostHostMessage(_actor, token.ToByteArray());
                    }
                }
                catch (Exception failure) { FailAdmission(invocation, failure); }
                finally { pin.Dispose(); }
            });
        }
        catch { pin.Dispose(); throw; }
    }

    private void Dispatch(ActorContext actor, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length != 16) throw new InvalidOperationException("Invalid stage token");
        Guid token = new(bytes.Span);
        if (token == _initial)
        {
            try
            {
                if (_behavior is not null) throw new InvalidOperationException("Duplicate stage initialization");
                _behavior = _factory(new SourceLocalActorContext(actor));
                actor.StageHostReply(() => _ready.TrySetResult(),
                    () => _ready.TrySetException(new InvalidOperationException("Stage init failed validation")));
            }
            catch (Exception failure) { _ready.TrySetException(failure); throw; }
            return;
        }
        if (token == _stop)
        {
            try { _behavior?.TearDown?.Invoke(new SourceLocalActorContext(actor)); }
            finally { _runtime.Stop(_actor); }
            return;
        }
        Invocation invocation;
        Action<ActorContext>? resume;
        lock (_gate)
        {
            if (_active is not { } admitted) return;
            invocation = admitted;
            if (token == invocation.Initial && !invocation.Delivered)
            { invocation.Delivered = true; resume = null; }
            else if (token == invocation.ResumeToken && invocation.Resume is { } pending)
            { resume = pending; invocation.Resume = null; }
            else return;
        }
        try
        {
            if (resume is null)
            {
                var mail = new SourceStageMail(actor, this, invocation);
                invocation.Mail = mail;
                invocation.Guest = (_behavior ?? throw new InvalidOperationException("Stage is not ready")).RunReceive(mail);
            }
            else resume(actor);
            invocation.Mail!.ValidateAwaitRegistration();
            if (invocation.Guest!.IsCompleted)
            {
                Exception? failure = null;
                try { GuestAwaitResults.ObserveCompleted(invocation.Guest); }
                catch (Exception error) { failure = error; }
                actor.StageHostReply(() => Settle(invocation, failure),
                    () => Settle(invocation, new InvalidOperationException("Stage receive failed validation")));
            }
        }
        catch (Exception failure)
        {
            actor.StageHostReply(() => Settle(invocation, failure),
                () => Settle(invocation, failure));
        }
    }

    private void Settle(Invocation invocation, Exception? failure)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active, invocation)) return;
            _active = null;
            invocation.Payload = null;
            invocation.Cancellation.Dispose();
            if (_stopping.IsCancellationRequested) PostStopLocked();
        }
        if (failure is null) invocation.Finished.TrySetResult();
        else invocation.Finished.TrySetException(failure);
    }

    private void FailAdmission(Invocation invocation, Exception failure)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_active, invocation)) return;
            invocation.AdmissionFailure = failure;
            invocation.Cancellation.Cancel();
        }
        try { _runtime.Stop(_actor); } catch (InvalidOperationException) { }
    }

    private void PostStopLocked()
    {
        if (_stopPosted) return;
        _stopPosted = true;
        try { _runtime.PostHostMessage(_actor, _stop.ToByteArray()); }
        catch (InvalidOperationException) { try { _runtime.Stop(_actor); } catch (InvalidOperationException) { } }
    }

    public void Stop()
    {
        lock (_gate)
        {
            if (_retired || _stopping.IsCancellationRequested) return;
            _stopping.Cancel();
            if (_active is null) PostStopLocked();
        }
    }

    public Task GetDone() => _done.Task;

    private async Task ObserveRetirementAsync(Task retirement)
    {
        Exception? failure = null;
        try { await retirement; }
        catch (Exception error) { failure = error; }
        Invocation? active;
        lock (_gate) { active = _active; _active = null; _retired = true; }
        if (active is not null)
        {
            active.Cancellation.Cancel(); active.Cancellation.Dispose();
            active.Finished.TrySetException(active.AdmissionFailure ?? failure ?? new InvalidOperationException("Stage retired during DATA"));
        }
        _ready.TrySetException(failure ?? new InvalidOperationException("Stage retired before READY"));
        _behavior = null;
        _stopping.Dispose();
        if (failure is null) _done.TrySetResult();
        else _done.TrySetException(failure);
    }
}

/// <summary>Compiler-owned stream mail. Each projected read, move, state guard
/// and continuation validates the current turn of its owning incarnation.</summary>
public sealed class SourceStageMail : SourceLocalActorContext
{
    private readonly SourceStageActorRef _stage;
    private readonly SourceStageActorRef.Invocation _invocation;
    private ExceptionDispatchInfo? _registrationFailure;
    internal SourceStageMail(ActorContext actor, SourceStageActorRef stage, SourceStageActorRef.Invocation invocation) : base(actor)
    { _stage = stage; _invocation = invocation; }

    public T Value<T>()
    {
        Actor.ValidateActiveTurn();
        return _invocation.Payload is T value ? value : throw new InvalidOperationException("Stage mail was moved or has another type");
    }
    public T TakeValue<T>()
    {
        if (GuardActive) throw new InvalidOperationException("State guard cannot move stage mail");
        T value = Value<T>();
        _invocation.Payload = null;
        return value;
    }
    public Task Emit<T>(T value)
    {
        Actor.ValidateActiveTurn();
        if (GuardActive) throw new InvalidOperationException("State guard cannot emit");
        return _stage.Emit(_invocation, value);
    }
    public Task<T> StartOperation<T>(Func<Task<T>> operation)
    {
        Actor.ValidateActiveTurn();
        if (GuardActive) throw new InvalidOperationException("State guard cannot invoke suspended work");
        return _stage.StartOperation(_invocation, operation);
    }
    public Task<T> StartOperation<TArguments, T>(TArguments arguments, Func<TArguments, Task<T>> operation) =>
        StartOperation(() => operation(arguments));
    internal void ScheduleAwait(Task task, Action resume)
    {
        if (_registrationFailure is not null) return;
        try
        {
            if (GuardActive) throw new InvalidOperationException("State guard cannot suspend");
            _stage.Schedule(_invocation, Actor, task, next => { Actor = next; resume(); });
        }
        catch (Exception failure) { _registrationFailure = ExceptionDispatchInfo.Capture(failure); }
    }
    internal void ValidateAwaitRegistration() => _registrationFailure?.Throw();
    public StageAwait Await(Task task) => new(this, task);
    public StageAwait<T> Await<T>(Task<T> task) => new(this, task);

    public readonly struct StageAwait(SourceStageMail mail, Task task)
    {
        public Awaiter GetAwaiter() => new(mail, task);
        public readonly struct Awaiter(SourceStageMail mail, Task task) : ICriticalNotifyCompletion
        {
            public bool IsCompleted => task.IsCompleted;
            public void GetResult() => GuestAwaitResults.ObserveCompleted(task);
            public void OnCompleted(Action continuation) => mail.ScheduleAwait(task, continuation);
            public void UnsafeOnCompleted(Action continuation) => mail.ScheduleAwait(task, continuation);
        }
    }
    public readonly struct StageAwait<T>(SourceStageMail mail, Task<T> task)
    {
        public Awaiter GetAwaiter() => new(mail, task);
        public readonly struct Awaiter(SourceStageMail mail, Task<T> task) : ICriticalNotifyCompletion
        {
            public bool IsCompleted => task.IsCompleted;
            public T GetResult() => GuestAwaitResults.ReadCompleted(task);
            public void OnCompleted(Action continuation) => mail.ScheduleAwait(task, continuation);
            public void UnsafeOnCompleted(Action continuation) => mail.ScheduleAwait(task, continuation);
        }
    }
}

/// <summary>Committed typed graph. Every inter-actor edge has one independent
/// bounded buffer, and all pumps use the root continuation scheduler. EOF and
/// failure retire each edge before the graph's exact terminal result appears.</summary>
public sealed class SourceActorPipeGraph
{
    private readonly Task<SourceOperation<bool, SourceIoError>> _done;
    private SourceActorPipeGraph(Task<SourceOperation<bool, SourceIoError>> done) => _done = done;
    public Task<SourceOperation<bool, SourceIoError>> GetDone() => _done;

    internal static SourceOperation<SourceActorPipeGraph, SourceIoError> Commit(SourcePullStream<string> source,
        HostContinuationScheduler scheduler, CancellationToken parent, SourceStageActorRef[] stages)
    {
        if (stages.Length is < 1 or > 32 || stages.Distinct().Count() != stages.Length ||
            stages[0].Input != typeof(string) || stages[^1].Output != typeof(string) ||
            Enumerable.Range(1, stages.Length - 1).Any(i => stages[i - 1].Output != stages[i].Input))
            return SourceOperation<SourceActorPipeGraph, SourceIoError>.Failure(new(4, "Actor graph type or topology mismatch"));
        var buffers = Enumerable.Range(0, stages.Length - 1).Select(_ => Channel.CreateBounded<object>(new BoundedChannelOptions(1)
        { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait })).ToArray();
        var committed = new List<(SourceStageActorRef Stage, Func<object, CancellationToken, Task> Sink)>();
        try
        {
            for (int i = 0; i < buffers.Length; i++)
            {
                ChannelWriter<object> writer = buffers[i].Writer;
                Func<object, CancellationToken, Task> sink = (value, cancellation) => writer.WriteAsync(value, cancellation).AsTask();
                stages[i].BindOutput(sink);
                committed.Add((stages[i], sink));
            }
            Func<object, CancellationToken, Task> terminal = (value, cancellation) => SourceHttpEnvironment.WriteStreamTextAsync((string)value, cancellation);
            stages[^1].BindOutput(terminal);
            committed.Add((stages[^1], terminal));
        }
        catch (Exception failure)
        {
            foreach (var (stage, sink) in committed) stage.RollbackOutput(sink);
            return SourceOperation<SourceActorPipeGraph, SourceIoError>.Failure(new(4, failure.Message));
        }
        return SourceOperation<SourceActorPipeGraph, SourceIoError>.Success(new SourceActorPipeGraph(RunAsync()));

        async Task<SourceOperation<bool, SourceIoError>> RunAsync()
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(parent);
            CancellationToken token = cancellation.Token;
            var pumps = new List<Task>();
            try
            {
                await Task.WhenAll(stages.Select(stage => stage.Ready));
                var pull = source.Transfer();
                pumps.Add(scheduler.Run(async () =>
                {
                    CancellationToken prior = SourceHttpEnvironment.TaskCancellation.Value;
                    SourceHttpEnvironment.TaskCancellation.Value = token;
                    try
                    {
                        while (true)
                        {
                            token.ThrowIfCancellationRequested();
                            SourcePullItem<string> item = await pull();
                            if (!item.HasValue) break;
                            await stages[0].DeliverAsync(item.Value, token);
                        }
                    }
                    catch { cancellation.Cancel(); throw; }
                    finally
                    {
                        SourceHttpEnvironment.TaskCancellation.Value = prior;
                        if (buffers.Length != 0) buffers[0].Writer.TryComplete();
                    }
                }));
                for (int i = 1; i < stages.Length; i++)
                {
                    int stage = i;
                    pumps.Add(scheduler.Run(async () =>
                    {
                        try
                        {
                            await foreach (object value in buffers[stage - 1].Reader.ReadAllAsync(token))
                                await stages[stage].DeliverAsync(value, token);
                        }
                        catch { cancellation.Cancel(); throw; }
                        finally { if (stage < buffers.Length) buffers[stage].Writer.TryComplete(); }
                    }));
                }
                await Task.WhenAll(pumps);
                await SourceHttpEnvironment.FlushStdoutAsync();
                return SourceOperation<bool, SourceIoError>.Success(true);
            }
            catch (OperationCanceledException) when (parent.IsCancellationRequested) { throw; }
            catch (Exception failure)
            {
                return SourceOperation<bool, SourceIoError>.Failure(new(3, failure.Message));
            }
            finally
            {
                cancellation.Cancel();
                try { await Task.WhenAll(pumps); }
                catch (Exception) { /* The original graph outcome is already retained. */ }
            }
        }
    }
}
