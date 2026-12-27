using System.Runtime.CompilerServices;
using Ores.Net.Compiler;
using Ores.Net.Runtime;
using Ores.Net.Runtime.Deploy;
using Status = Ores.Net.Runtime.OresVmHost.AttoActorStateUpgradeStatus;

/// <summary>
/// Hot upgrade of compiled .atto actors: each version is compiled from source
/// to its own CIL image, loaded into its own collectible context, and
/// installed on a running actor through ActorCodeRouteV1.
/// </summary>
internal static class CompiledActorUpgradeV1Tests
{
    private static string Source(string state, string field, string actor = "Counter", string parameter = "") => $$"""
        define isolated actor {{actor}} as
            state {
                {{state}}
            }

            pub increment({{parameter}}): int using state.read, state.write {
                return self.handle_state(critical-write |s| -> {
                    s.{{field}} = s.{{field}} + {{(parameter == "" ? "1" : "incoming")}};
                    return s.{{field}};
                });
            }
        end
        """;

    private static void Require(bool condition, string label)
    {
        if (!condition) throw new Exception("compiled actor upgrade v1: " + label);
    }

    private static void Throws<T>(Action action, string label) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("compiled actor upgrade v1: accepted " + label);
    }

    private static LoadedActorGenerationV1 Load(string source)
    {
        var image = ActorGenerationCompilerV1.Compile(source);
        return image.Load(image.ImageId);
    }

    private sealed class Live
    {
        private readonly OresVmHost.ActorScheduler _scheduler;
        private readonly OresVmHost.IsolateHandle _isolate;
        private readonly OresVmHost.ActorTicket _actor;
        public readonly ActorCodeRouteV1 Route;

        public Live(ActorCodeGenerationV1 first)
        {
            var host = new OresVmHost(maxTenants: 1);
            _isolate = host.CreateIsolate("compiled-upgrade", maxActors: 1);
            host.Start(_isolate);
            _actor = host.RegisterActor(_isolate, 1);
            host.ConfigureNamedActorState(_isolate, _actor, "Counter", first.LayoutIdentity, first.Fields);
            _scheduler = host.CreateTrustedScheduler();
            Route = new ActorCodeRouteV1(host, _scheduler, _isolate, _actor, first);
        }

        public void Queue() => _scheduler.Enqueue(_isolate, _actor);
        public long Send() { Queue(); return Route.DispatchNext(); }
    }

    public static void Run()
    {
        ImagesAreDeterministicAndBound();
        CodeOnlyUpgradeAndDowngrade();
        SchemaChangeMigrates();
        RefusalsKeepV1Serving();
        RetiredCodeIsFreedAndLiveCodeIsNot();
        Console.WriteLine("PASS CompiledActorUpgradeV1Tests");
    }

    private static void ImagesAreDeterministicAndBound()
    {
        var source = Source("count: int = 5;", "count");
        var a = ActorGenerationCompilerV1.Compile(source);
        var b = ActorGenerationCompilerV1.Compile(source);
        Require(a.ImageId == b.ImageId && a.ImageBytes().AsSpan().SequenceEqual(b.ImageBytes()), "deterministic image");
        Require(a.StateDescriptor == "atto.actor.state.v1|Counter|0:count:int:mut|" &&
            a.LayoutIdentity == "Counter|1:I", "canonical state descriptor");
        // Same code, different default: still a different version.
        Require(ActorGenerationCompilerV1.Compile(Source("count: int = 6;", "count")).ImageId != a.ImageId,
            "image id covers field defaults");
        Throws<InvalidOperationException>(() => a.Load(new string('0', 64)), "a wrong expected image id");
        var damaged = a.ImageBytes();
        damaged[^1] ^= 1;
        var tampered = new ActorGenerationImageV1(damaged, a.StateDescriptor, a.ProtocolCanonical,
            a.ControlCanonical, a.Fields(), a.ConstantInitialized);
        Throws<InvalidOperationException>(() => tampered.Load(a.ImageId), "changed image bytes");
        Throws<NotSupportedException>(() => ActorGenerationCompilerV1.Compile(
            Source("count: int = 0;", "count", parameter: "int incoming")), "typed mail");
    }

    /// <summary>Both versions hold the same two fields but change different ones.</summary>
    private static void CodeOnlyUpgradeAndDowngrade()
    {
        const string state = "count: int = 5; audits: int = 100;";
        var v1 = Load(Source(state, "count"));
        var v2 = Load(Source(state, "audits"));
        var live = new Live(v1.Generation);
        Require(live.Send() == 6 && live.Send() == 7, "v1 counts");
        live.Queue();
        live.Queue();
        Require(live.Route.Upgrade(v2.Generation) is { Status: Status.Ok, Detail: "adopted" }, "code-only upgrade");
        Require(live.Route.DispatchNext() == 101 && live.Route.DispatchNext() == 102,
            "mail queued before the switch runs v2, in order");
        Require(live.Route.Upgrade(v1.Generation).Status == Status.Ok, "downgrade to v1");
        Require(live.Send() == 8, "v1 resumes from its own count, 7 + 1");
    }

    private static void SchemaChangeMigrates()
    {
        var v1 = Load(Source("count: int = 5;", "count"));
        var v2 = Load(Source("count: int = 999; steps: int = 1000;", "steps"));
        var v3 = Load(Source("count: int = 999; steps: int = 1000;", "count"));
        var live = new Live(v1.Generation);
        Require(live.Send() == 6, "v1 counts before the migration");
        Require(live.Route.Upgrade(v2.Generation) is { Status: Status.Ok, Detail: "migrated" }, "schema upgrade");
        Require(live.Send() == 1001, "new field starts at its declared default");
        Require(live.Route.Upgrade(v3.Generation).Status == Status.Ok, "second upgrade");
        Require(live.Send() == 7, "count was carried through the migration, not reset to 999");
        Require(live.Route.Upgrade(v1.Generation).Status == Status.Shape, "downgrade that drops a field");
        Require(live.Send() == 8, "refused downgrade changes nothing");
    }

    private static void RefusalsKeepV1Serving()
    {
        var live = new Live(Load(Source("count: int = 5;", "count")).Generation);
        Require(live.Send() == 6, "v1 before refusals");
        foreach (var (label, source, status) in new[] {
            ("renamed field", Source("total: int = 0;", "total"), Status.Shape),
            ("retyped field", Source("count: bool = false; other: int = 0;", "other"), Status.Shape),
            ("other actor type", Source("count: int = 5;", "count", actor: "Gauge"), Status.Identity),
            ("same image", Source("count: int = 5;", "count"), Status.Identity),
        })
        {
            var result = live.Route.Upgrade(Load(source).Generation);
            Require(result.Status == status && result.Retired is null, $"{label}: {result}");
        }
        Require(live.Send() == 7, "v1 still serving with its state");
    }

    private static void RetiredCodeIsFreedAndLiveCodeIsNot()
    {
        var (live, v1, v2) = SwitchAndUnload();
        Collect(v1);
        Require(!v1.IsAlive, "retired v1 code was not freed");
        // v2's handle asked to unload too, but the actor still runs it.
        Collect(v2, attempts: 3);
        Require(v2.IsAlive && live.Send() == 102, "installed v2 code must survive an early unload");
        GC.KeepAlive(live);
    }

    // Separate frames, so no stack slot keeps a retired generation alive.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (Live, WeakReference, WeakReference) SwitchAndUnload()
    {
        const string state = "count: int = 5; audits: int = 100;";
        var v1 = Load(Source(state, "count"));
        var v2 = Load(Source(state, "audits"));
        var live = new Live(v1.Generation);
        Require(live.Send() == 6, "v1 runs before retirement");
        Require(live.Route.Upgrade(v2.Generation).Status == Status.Ok, "switch before unload");
        v1.Unload();
        v1.Unload();
        v2.Unload();
        Throws<ObjectDisposedException>(() => _ = v1.Generation, "use of an unloaded handle");
        Require(live.Send() == 101, "v2 runs after v1 is unloaded");
        return (live, v1.Context, v2.Context);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Collect(WeakReference context, int attempts = 20)
    {
        for (var i = 0; i < attempts && context.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }
}
