using System.Globalization;

namespace Ores.Net.Compiler;

public static partial class OresParser
{
    // Single-message source profile. Either receive mode uses one runtime
    // turn. It makes no claim about overlapping receives or general async IR.
    public static string? TryEmitActorLifecycle(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Length > 1_048_576) return null;
        var prefix = new Lexer(source, false);
        try
        {
            if (prefix.Read().Text != "define") return null;
            string kind = prefix.Read().Text;
            if (kind == "serial") kind = prefix.Read().Text;
            if (kind != "actor") return null;
        }
        catch (FormatException) { return null; } // leave unrelated profiles to their own frontend
        var tokens = Tokenize(source);
        bool serial = tokens.Count > 1 && tokens[1].Text == "serial";
        int i = serial ? 2 : 1;
        if (tokens.Count < i + 7 || tokens[0].Text != "define" ||
            tokens[i].Text != "actor" || tokens[i + 2].Text != "as" ||
            tokens[i + 3].Text != "receive" || tokens[i + 4].Text != "(" ||
            tokens[i + 5].Text != "ActorMail") return null;

        var r = new CounterMainReader(tokens);
        void Expect(params string[] words)
        {
            foreach (var word in words) r.Expect(word);
        }
        string Binding()
        {
            string name = r.Identifier();
            if (name is "self" or "stdio" or "await" or "spawn" or "val" or "const" or "let"
                or "actor" or "serial" or "define" or "as" or "end" or "return" or "receive"
                or "fnc" or "type" or "private" or "pub" or "async" or "routine" or "main" or "int" or "void" or "ActorMail"
                or "cpu" or "gpu" or "quantum" or "true" or "false" or "null" or "handle_state" or "suspends" or "_")
                throw new FormatException("E_ACTOR_LIFECYCLE: reserved binding");
            return name;
        }

        Expect("define");
        if (serial) Expect("serial");
        Expect("actor");
        string actor = Binding();
        Expect("as", "receive", "(", "ActorMail", "<", "int", ">");
        string mail = Binding();
        Expect(")", ":", "void", "{", "self", ".", "send", "(", mail, ".", "value", "+");
        long delta = r.Number();
        Expect(")", ";", "self", ".", "end", "(", ")", ";", "return", ";", "}", "end");
        Expect("pub", "async", "routine", "main", "(", ")", ":", "void", "{", "val");
        string worker = Binding();
        Expect("=", "spawn", actor, "(", ")");
        r.RejectUnloweredSpawnOptions();
        Expect(";", "await", worker, ".", "get_ready", "(", ")", ";", worker, ".", "send", "(");
        long input = r.Number();
        Expect(")", ";", "val");
        string reply = Binding();
        if (worker == reply) throw new FormatException("E_ACTOR_LIFECYCLE: duplicate binding");
        Expect("=", "(", "await", worker, ".", "outputs", ".", "next", "(", ")", ")",
            ".", "value", ".", "unwrap", "(", ")", ";");
        Expect("stdio", ".", "stdout", ".", "write", "(", reply, ".", "value", ")", ";");
        Expect("await", worker, ".", "get_done", "(", ")", ";", "return", ";", "}");
        r.Done();
        // Both operands are known in this profile. Preserve the checked add
        // in the emitted handler and reject impossible replies before spawn.
        try { _ = checked(input + delta); }
        catch (OverflowException e)
        {
            throw new FormatException("E_ACTOR_LIFECYCLE: checked i64 reply overflow", e);
        }

        static string Literal(long n) => n == long.MinValue ? "long.MinValue" :
            n.ToString(CultureInfo.InvariantCulture) + "L";
        return $$"""
        using System;
        using System.Buffers.Binary;
        using System.Globalization;
        using System.Threading.Tasks;
        using Ores.Net.Runtime;

        public static class ActorLifecycleProgram
        {
            [System.Diagnostics.Conditional("ATTO_LIFECYCLE_TRACE")]
            static void Trace(string step) => Console.Error.WriteLine(step);

            public static async Task Main()
            {
                var quota = new ActorSpawnQuotaGate(new(4608, 1024, 8, 1), 1, 1);
                using var runtime = new ActorRuntime(new ActorRuntimeOptions {
                    SpawnQuota = quota, MaxActors = 1, ActorPersistentBytes = 4096,
                    ActorScratchBytes = 512, MailboxBytes = 8, MailboxMessages = 1,
                    NativeMailboxSlotBytes = 8
                });
                // One owned scalar output. Continuations never execute on the actor's stack.
                var output = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                var worker = runtime.Spawn(ActorKind.Private, (context, payload) => {
                    if (payload.Length != 8) throw new InvalidOperationException("bad actor mail");
                    long value = BinaryPrimitives.ReadInt64LittleEndian(payload.Span);
                    output.SetResult(checked(value + {{Literal(delta)}}));
                    runtime.Stop(context.Self);
                });
                // Synchronous registration resolves readiness for this no-init profile.
                Task done = runtime.ObserveTermination(worker);
                Trace("{{(serial ? "serial" : "ordinary")}} ready");
                var bytes = new byte[8];
                BinaryPrimitives.WriteInt64LittleEndian(bytes, {{Literal(input)}});
                runtime.Send(worker, bytes);
                Trace("sent");
                // A receive fault must not strand the root waiting for an output.
                if (await Task.WhenAny(output.Task, done) == done && !output.Task.IsCompleted)
                {
                    await done;
                    throw new InvalidOperationException("actor stopped without output");
                }
                long reply = await output.Task;
                Console.Write(reply.ToString(CultureInfo.InvariantCulture));
                Trace("output");
                await done;
                if (runtime.LiveActors != 0 || runtime.NativeReservedBytes != 0 || quota.Usage != default)
                    throw new InvalidOperationException("actor resource imbalance");
                Trace("done");
            }
        }
        """;
    }
}
