namespace Ores.Net.Runtime.Http;

internal interface ISourceReceiveControl
{
    void ScheduleTimer(ActorContext actor, long milliseconds, Action<ActorContext> continuation);
}

/// <summary>
/// Source receive admission is separate from physical actor execution. Each
/// admitted logical receive owns its exchange, private continuation tokens,
/// and optional monotonic timer. An ordinary actor admits several logical
/// frames while suspended; a serial actor holds one permit until the final
/// validated continuation. ActorRuntime still grants only one physical turn
/// on an incarnation at any instant.
/// </summary>
internal sealed class SourceHttpActorPool : IAsyncDisposable
{
    private enum Phase { Initial, Timer, Response }
    private sealed record Delivery(Invocation Invocation, Phase Phase);

    private sealed class Slot
    {
        internal ActorRef Actor;
        internal Task Termination = Task.CompletedTask;
        internal ActorHttpEndpoint? Incarnation;
        internal HashSet<Invocation> Active { get; } = [];
        internal Dictionary<Guid, Delivery> Tokens { get; } = [];
        internal bool Retiring;
        internal TaskCompletionSource Retired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Invocation(SourceHttpActorPool pool, Slot slot, HttpExchangeLease lease,
        HttpExchangeTicket ticket) : ISourceReceiveControl
    {
        internal Slot Slot { get; } = slot;
        internal HttpExchangeLease Lease { get; } = lease;
        internal HttpExchangeTicket Ticket { get; } = ticket;
        internal Guid Initial { get; } = Guid.NewGuid();
        internal Guid Response { get; } = Guid.NewGuid();
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ActorHttpExchange? Claimed;
        internal bool Delivered, Resumed, Revoked;
        internal TimerSuspension? Timer;

        public void ScheduleTimer(ActorContext actor, long milliseconds, Action<ActorContext> continuation) =>
            pool.ScheduleTimer(this, actor, milliseconds, continuation);
    }

    private sealed class TimerSuspension(Action<ActorContext> continuation)
    {
        internal Guid Token { get; } = Guid.NewGuid();
        internal Action<ActorContext> Continuation { get; } = continuation;
        internal SocketReadinessReactor.Watch? Watch;
        internal TaskCompletionSource Retired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly object _gate = new();
    private readonly ActorRuntime _runtime;
    private readonly SocketReadinessReactor _reactor;
    private readonly SourceHttpHandler _handler;
    private readonly SemaphoreSlim _permits;
    private readonly int _size, _logicalLimit;
    private int _nextSlot;
    private readonly List<Slot> _slots = [];
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _closed;

    internal SourceHttpActorPool(ActorRuntime runtime, SourceHttpHandler handler, int size)
    {
        _runtime = runtime;
        _reactor = runtime.SharedSocketReactor ??
            throw new InvalidOperationException("Pooled source HTTP requires the shared scheduler reactor");
        _handler = handler;
        _size = size;
        _logicalLimit = handler.Endpoint.SourceSerial ? 1 : 64;
        _permits = new SemaphoreSlim(checked(size * _logicalLimit), checked(size * _logicalLimit));
    }

    internal async Task DispatchAsync(HttpExchangeLease lease, CancellationToken cancellation)
    {
        await _permits.WaitAsync(cancellation);
        Invocation? invocation = null;
        bool retain = false;
        try
        {
            invocation = await AcquireAsync(lease, cancellation);
            _runtime.PostHostMessage(invocation.Slot.Actor, invocation.Initial.ToByteArray());
            await lease.Completion.WaitAsync(cancellation);
            lock (_gate)
            {
                if (invocation.Revoked) throw new InvalidOperationException("HTTP actor invocation retired");
                invocation.Slot.Tokens.Add(invocation.Response, new Delivery(invocation, Phase.Response));
            }
            _runtime.PostHostMessage(invocation.Slot.Actor, invocation.Response.ToByteArray());
            await invocation.Finished.Task.WaitAsync(cancellation);
            retain = !_handler.Endpoint.SourceEndsAfterResponse;
        }
        finally
        {
            try
            {
                if (invocation is not null)
                {
                    if (retain) await ReleaseInvocationAsync(invocation);
                    else await RetireSlotAsync(invocation.Slot);
                }
            }
            finally { _permits.Release(); }
        }
    }

    private async Task<Invocation> AcquireAsync(HttpExchangeLease lease, CancellationToken cancellation)
    {
        while (true)
        {
            Task changed;
            lock (_gate)
            {
                if (_closed) throw new ObjectDisposedException(nameof(SourceHttpActorPool));
                _slots.RemoveAll(slot => !slot.Retiring && slot.Active.Count == 0 && slot.Termination.IsCompleted);
                Slot? slot = SelectSlot();
                if (slot is not null)
                {
                    HttpExchangeTicket ticket = lease.Admit(slot.Actor);
                    var invocation = new Invocation(this, slot, lease, ticket);
                    lease.BindSourceReceive(invocation);
                    slot.Active.Add(invocation);
                    slot.Tokens.Add(invocation.Initial, new Delivery(invocation, Phase.Initial));
                    return invocation;
                }
                changed = _changed.Task;
            }
            await changed.WaitAsync(cancellation);
        }
    }

    // Caller holds _gate. Fill the bounded incarnation pool before rotating
    // among its available logical permits, including for sequential traffic.
    private Slot? SelectSlot()
    {
        if (_slots.Count < _size)
        {
            var slot = new Slot();
            slot.Actor = _runtime.Spawn(_handler.Endpoint.Kind, (context, bytes) => Receive(slot, context, bytes));
            slot.Termination = _runtime.ObserveTermination(slot.Actor);
            _slots.Add(slot);
            _handler.RecordCreation();
            return slot;
        }
        for (int offset = 0; offset < _slots.Count; offset++)
        {
            int index = (_nextSlot + offset) % _slots.Count;
            Slot slot = _slots[index];
            if (slot.Retiring || slot.Active.Count >= _logicalLimit) continue;
            _nextSlot = (index + 1) % _slots.Count;
            _handler.RecordReuse();
            return slot;
        }
        return null;
    }

    private void Receive(Slot slot, ActorContext context, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length != 16) throw new InvalidOperationException("Invalid HTTP continuation token");
        Delivery? delivery;
        lock (_gate)
        {
            // A cancellation may retire a timer after readiness posted its
            // token but before delivery. Unknown/retired host tokens carry no
            // authority and can never enter a different invocation.
            if (!slot.Tokens.Remove(new Guid(bytes.Span), out delivery) || delivery.Invocation.Revoked)
                return;
        }
        Invocation invocation = delivery.Invocation;
        try
        {
            switch (delivery.Phase)
            {
                case Phase.Initial:
                    if (invocation.Delivered) throw new InvalidOperationException("Duplicate HTTP receive");
                    invocation.Delivered = true;
                    invocation.Claimed = ActorHttpExchange.Claim(context, invocation.Ticket);
                    slot.Incarnation ??= _handler.Endpoint.CreateSourceIncarnation?.Invoke() ?? _handler.Endpoint;
                    slot.Incarnation.Handle(context, invocation.Claimed);
                    break;
                case Phase.Timer:
                    TimerSuspension timer = invocation.Timer ??
                        throw new InvalidOperationException("Invalid HTTP timer continuation");
                    timer.Continuation(context);
                    break;
                case Phase.Response:
                    if (!invocation.Delivered || invocation.Resumed)
                        throw new InvalidOperationException("Invalid pooled response continuation");
                    invocation.Resumed = true;
                    invocation.Claimed!.RetireSourceBody(context);
                    context.StageHostReply(
                        commit: () => invocation.Finished.TrySetResult(),
                        discard: () => invocation.Finished.TrySetException(
                            new InvalidOperationException("Pooled receive continuation failed")));
                    break;
            }
        }
        catch (Exception failure)
        {
            invocation.Lease.Fail(failure);
            invocation.Finished.TrySetException(failure);
            throw;
        }
    }

    private void ScheduleTimer(Invocation invocation, ActorContext actor, long milliseconds,
        Action<ActorContext> continuation)
    {
        actor.ValidateActiveTurn();
        if (milliseconds < 0 || milliseconds > 600_000)
            throw new ArgumentOutOfRangeException(nameof(milliseconds));
        lock (_gate)
        {
            if (invocation.Revoked || invocation.Slot.Actor != actor.Self || invocation.Timer is not null)
                throw new InvalidOperationException("Timer is outside the admitted single-suspension receive frame");
            var timer = new TimerSuspension(continuation);
            invocation.Timer = timer;
            timer.Watch = _reactor.TryTimer(TimeSpan.FromMilliseconds(milliseconds),
                outcome => PublishTimer(invocation, timer, outcome));
            if (timer.Watch is null)
            {
                invocation.Timer = null;
                throw new InvalidOperationException("Actor timer admission exhausted");
            }
        }
    }

    private void PublishTimer(Invocation invocation, TimerSuspension timer, SocketReadiness outcome)
    {
        try
        {
            bool publish;
            lock (_gate)
            {
                publish = outcome == SocketReadiness.Ready && !invocation.Revoked;
                if (publish)
                    invocation.Slot.Tokens.Add(timer.Token, new Delivery(invocation, Phase.Timer));
            }
            if (publish)
                _runtime.PostHostMessage(invocation.Slot.Actor, timer.Token.ToByteArray());
        }
        catch (Exception failure)
        {
            invocation.Lease.Fail(failure);
            invocation.Finished.TrySetException(failure);
        }
        finally { timer.Retired.TrySetResult(); }
    }

    // Caller holds _gate. Mark first, then cancel reactor registration outside
    // this lock. Late timer publishers cannot bind a replacement invocation.
    private static void Revoke(Invocation invocation)
    {
        invocation.Revoked = true;
        Slot slot = invocation.Slot;
        slot.Tokens.Remove(invocation.Initial);
        slot.Tokens.Remove(invocation.Response);
        if (invocation.Timer is { } timer) slot.Tokens.Remove(timer.Token);
    }

    private async Task DrainTimerAsync(Invocation invocation)
    {
        TimerSuspension? timer = invocation.Timer;
        if (timer?.Watch is not { } watch) return;
        _reactor.Cancel(watch);
        await timer.Retired.Task;
    }

    private async Task ReleaseInvocationAsync(Invocation invocation)
    {
        lock (_gate) Revoke(invocation);
        invocation.Lease.RevokeSourceReceive();
        await DrainTimerAsync(invocation);
        lock (_gate)
        {
            invocation.Slot.Active.Remove(invocation);
            SignalChanged();
        }
    }

    private async Task RetireSlotAsync(Slot slot)
    {
        Invocation[]? revoked = null;
        lock (_gate)
        {
            if (!slot.Retiring)
            {
                slot.Retiring = true;
                revoked = slot.Active.ToArray();
                foreach (Invocation invocation in revoked) Revoke(invocation);
            }
        }
        if (revoked is null)
        {
            await slot.Retired.Task;
            return;
        }
        try
        {
            var failure = new InvalidOperationException("HTTP actor incarnation retired");
            foreach (Invocation invocation in revoked)
            {
                invocation.Lease.RevokeSourceReceive();
                invocation.Lease.Fail(failure);
                invocation.Finished.TrySetException(failure);
            }
            foreach (Invocation invocation in revoked) await DrainTimerAsync(invocation);
            try { _runtime.Stop(slot.Actor); }
            catch (InvalidOperationException) { }
            try { await slot.Termination; }
            catch (InvalidOperationException) when (slot.Termination.IsFaulted) { }
        }
        finally
        {
            lock (_gate)
            {
                slot.Active.Clear();
                slot.Tokens.Clear();
                _slots.Remove(slot);
                SignalChanged();
            }
            slot.Retired.TrySetResult();
        }
    }

    // Caller holds _gate. Wake blocked admission attempts on the shared
    // carrier scheduler after a logical or physical capacity change.
    private void SignalChanged()
    {
        _changed.TrySetResult();
        _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async ValueTask DisposeAsync()
    {
        Slot[] slots;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            slots = _slots.ToArray();
            SignalChanged();
        }
        await Task.WhenAll(slots.Select(RetireSlotAsync));
        _permits.Dispose();
    }
}
