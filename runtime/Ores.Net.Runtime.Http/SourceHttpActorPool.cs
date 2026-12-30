using System.Security.Cryptography;

namespace Ores.Net.Runtime.Http;

/// <summary>Bounded same-incarnation reuse for source HTTP handlers. One
/// logical receive per worker in this admission profile, held until the
/// physical response continuation and actor-owned payload have retired.
/// Every invocation has an independent authenticated mailbox token.</summary>
internal sealed class SourceHttpActorPool : IAsyncDisposable
{
    private sealed class Slot
    {
        internal ActorRef Actor;
        internal Task Termination = Task.CompletedTask;
        internal bool Busy;
        internal Invocation? Current;
    }

    private sealed class Invocation(HttpExchangeLease lease, HttpExchangeTicket ticket)
    {
        internal HttpExchangeLease Lease { get; } = lease;
        internal HttpExchangeTicket Ticket { get; } = ticket;
        internal byte[] Initial { get; } = RandomNumberGenerator.GetBytes(16);
        internal byte[] Resume { get; } = RandomNumberGenerator.GetBytes(16);
        internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ActorHttpExchange? Claimed;
        internal bool Delivered;
        internal bool Resumed;
    }

    private readonly object _gate = new();
    private readonly ActorRuntime _runtime;
    private readonly SourceHttpHandler _handler;
    private readonly SemaphoreSlim _permits;
    private readonly List<Slot> _slots = [];
    private bool _closed;

    internal SourceHttpActorPool(ActorRuntime runtime, SourceHttpHandler handler, int size)
    {
        _runtime = runtime;
        _handler = handler;
        _permits = new SemaphoreSlim(size, size);
    }

    internal async Task DispatchAsync(HttpExchangeLease lease, CancellationToken cancellation)
    {
        await _permits.WaitAsync(cancellation);
        Slot? slot = null;
        bool retain = false;
        try
        {
            slot = Acquire();
            var invocation = new Invocation(lease, lease.Admit(slot.Actor));
            Volatile.Write(ref slot.Current, invocation);
            _runtime.PostHostMessage(slot.Actor, invocation.Initial);
            await lease.Completion.WaitAsync(cancellation);
            _runtime.PostHostMessage(slot.Actor, invocation.Resume);
            await invocation.Finished.Task.WaitAsync(cancellation);
            retain = !_handler.Endpoint.SourceEndsAfterResponse;
        }
        finally
        {
            try
            {
                if (slot is not null)
                {
                    // Stop/retire failed or explicitly ended invocations before
                    // returning their worker permit. Successful reusable
                    // invokes have already released their actor-owned body.
                    if (!retain) await StopAsync(slot);
                    lock (_gate)
                    {
                        Volatile.Write(ref slot.Current, null);
                        if (retain) slot.Busy = false;
                        else _slots.Remove(slot);
                    }
                }
            }
            finally { _permits.Release(); }
        }
    }

    private Slot Acquire()
    {
        lock (_gate)
        {
            if (_closed) throw new ObjectDisposedException(nameof(SourceHttpActorPool));
            _slots.RemoveAll(slot => !slot.Busy && slot.Termination.IsCompleted);
            Slot? existing = _slots.Find(slot => !slot.Busy);
            if (existing is not null)
            {
                existing.Busy = true;
                _handler.RecordReuse();
                return existing;
            }
            var slot = new Slot { Busy = true };
            slot.Actor = _runtime.Spawn(_handler.Endpoint.Kind, (context, bytes) => Receive(slot, context, bytes));
            slot.Termination = _runtime.ObserveTermination(slot.Actor);
            _slots.Add(slot);
            _handler.RecordCreation();
            return slot;
        }
    }

    private void Receive(Slot slot, ActorContext context, ReadOnlyMemory<byte> bytes)
    {
        Invocation invocation = Volatile.Read(ref slot.Current) ??
            throw new InvalidOperationException("Pooled HTTP actor has no admitted invocation");
        try
        {
            if (!invocation.Delivered && bytes.Span.SequenceEqual(invocation.Initial))
            {
                invocation.Delivered = true;
                invocation.Claimed = ActorHttpExchange.Claim(context, invocation.Ticket);
                _handler.Endpoint.Handle(context, invocation.Claimed);
                return;
            }
            if (!invocation.Delivered || invocation.Resumed ||
                !bytes.Span.SequenceEqual(invocation.Resume))
                throw new InvalidOperationException("Invalid pooled HTTP continuation token");
            invocation.Resumed = true;
            invocation.Claimed!.RetireSourceBody(context);
            // The source receive admits only an end/return after its terminal
            // await in this profile. The transport performs explicit self.end
            // after validated completion, rather than revoking this turn.
            context.StageHostReply(
                commit: () => invocation.Finished.TrySetResult(),
                discard: () => invocation.Finished.TrySetException(
                    new InvalidOperationException("Pooled receive continuation failed")));
        }
        catch (Exception failure)
        {
            invocation.Lease.Fail(failure);
            invocation.Finished.TrySetException(failure);
            throw;
        }
    }

    private async Task StopAsync(Slot slot)
    {
        try { _runtime.Stop(slot.Actor); }
        catch (InvalidOperationException) { }
        try { await slot.Termination; }
        catch (InvalidOperationException) when (slot.Termination.IsFaulted) { }
    }

    public async ValueTask DisposeAsync()
    {
        Slot[] slots;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            slots = _slots.ToArray();
        }
        await Task.WhenAll(slots.Select(StopAsync));
        lock (_gate) _slots.Clear();
        _permits.Dispose();
    }
}
