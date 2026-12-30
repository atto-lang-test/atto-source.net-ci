using System.Buffers.Binary;

namespace Ores.Net.Runtime;

public sealed partial class OresVmHost
{
    // Trusted launcher for the closed, one-receive lifecycle profile. "workers"
    // is a fixed host binding. Guest arithmetic gets no host or ticket authority.
    public static async Task RunUnderWorkersAsync(string actorName, bool serial, long input,
        Func<long, long> receive, Action<long> write, Action<string> observe)
    {
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentNullException.ThrowIfNull(write);
        ArgumentNullException.ThrowIfNull(observe);
        ValidateActorStateName(actorName);
        const int stack = 1024;
        var quota = new ActorSpawnQuotaGate(new(2 * AttoActorStateHeap.HeapBytes,
            33 * stack, 8 * ActorMailbox.MaxMessageBytes, 2048), 2, 32);
        var host = new OresVmHost(quota, stack, maxTenants: 1);
        var tenant = host.CreateIsolate("workers", maxActors: 2, maxActorWorkers: 1);
        host.Start(tenant);
        try
        {
            // Only this trusted parent is provisioned directly. Its opaque ticket
            // is retained here for both admission and terminal CONTROL redemption.
            var workers = host.RegisterActor(tenant, 1, serial: true);
            try
            {
                var child = host.RegisterSupervisedActor(tenant, workers, 2, serial);
                bool stopped = false;
                try
                {
                    var scheduler = host.CreateTrustedScheduler();
                    ActorStateField[] fields = [new(ActorStateScalarKind.Int64)];
                    string layout = BuildActorStateLayoutIdentity(actorName, fields);
                    host.ConfigureNamedActorState(tenant, child, actorName, layout, fields);
                    var address = scheduler.Address(tenant, child);
                    observe(serial ? "serial ready" : "ordinary ready");
                    byte[] message = new byte[8];
                    BinaryPrimitives.WriteInt64LittleEndian(message, input);
                    host.SendActor(tenant, child, address, message);
                    observe("sent");

                    using var end = new CancellationTokenSource();
                    long? reply = null;
                    try
                    {
                        await scheduler.RunPumpAsync(tenant, child, layout, (_, payload) =>
                        {
                            if (payload.Length != 8 || reply.HasValue)
                                throw new InvalidOperationException("invalid lifecycle input");
                            reply = receive(BinaryPrimitives.ReadInt64LittleEndian(payload.Span));
                            end.Cancel(); // self.end after publishing one owned scalar
                            return null;
                        }, _ => throw new InvalidOperationException("unexpected receipt"),
                        (_, _) => throw new InvalidOperationException("unexpected child terminal"),
                        end.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException e) when
                        (end.IsCancellationRequested && e.CancellationToken == end.Token) { }
                    if (!reply.HasValue) throw new InvalidOperationException("missing actor output");
                    stopped = true;
                    write(reply.Value);
                    observe("output");
                }
                finally
                {
                    if (stopped) host.RetireActor(tenant, child);
                    else host.RetireFaultedActor(tenant, child);
                    if (!host.TryTakeSupervisorTerminal(tenant, workers, out var terminal) ||
                        terminal.ChildId != child.Id || terminal.ChildEpoch != child.Epoch ||
                        terminal.Outcome != (stopped ? SupervisorTerminalKind.Stopped : SupervisorTerminalKind.Faulted))
                        throw new InvalidOperationException("missing or stale supervisor terminal");
                }
            }
            finally { host.RetireActor(tenant, workers); }
        }
        finally
        {
            host.BeginShutdown(tenant);
            host.CompleteShutdown(tenant);
            host.Destroy(tenant);
            if (quota.Usage != default || host.ActorHeapReservedBytes != 0)
                throw new InvalidOperationException("actor resource imbalance");
        }
        observe("done");
    }
}
