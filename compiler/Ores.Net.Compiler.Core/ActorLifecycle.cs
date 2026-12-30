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
        var tokens = Tokenize(source, allowSupervisorClause: true);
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
                or "workers" or "supervisor" or "under" or "with" or "cpu" or "gpu" or "quantum" or "true" or "false" or "null" or "handle_state" or "suspends" or "_")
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
        var names = new HashSet<string>(StringComparer.Ordinal);
        string Local()
        {
            string name = Binding();
            if (!names.Add(name)) throw new FormatException("E_REPLY_BINDING: duplicate binding");
            return name;
        }
        string Spawn()
        {
            string worker = Local();
            Expect("=", "spawn", actor, "(", ")");
            if (r.TakeLifecycle("under")) Expect("workers");
            else if (r.TakeLifecycle("with")) Expect("{", "supervisor", "=", "workers", ";", "}");
            else throw new FormatException("E_SUPERVISOR_REQUIRED: explicit workers supervisor required");
            Expect(";", "await", worker, ".", "get_ready", "(", ")", ";");
            return worker;
        }
        string ReadOutput(string worker)
        {
            Expect(")", ";", "val");
            string name = Local();
            Expect("=", "(", "await", worker, ".", "outputs", ".", "next", "(", ")", ")",
                ".", "value", ".", "unwrap", "(", ")", ";");
            return name;
        }
        string first = Spawn();
        string? second = r.TakeLifecycle("val") ? Spawn() : null;
        Expect(first, ".", "send", "(");
        long input = r.Number();
        string reply = ReadOutput(first);
        if (second is not null)
        {
            Expect(second, ".", "send", "(");
            if (!r.TakeLifecycle(reply))
                throw new FormatException("E_REPLY_BINDING: forward the first actor's reply");
            Expect(".", "value");
            reply = ReadOutput(second);
        }
        Expect("stdio", ".", "stdout", ".", "write", "(", reply, ".", "value", ")", ";");
        Expect("await", first, ".", "get_done", "(", ")", ";");
        if (second is not null) Expect("await", second, ".", "get_done", "(", ")", ";");
        Expect("return", ";", "}");
        r.Done();
        // Reject impossible replies before either actor is admitted. The emitted
        // handler still computes checked results from real mailbox payloads.
        try
        {
            long intermediate = checked(input + delta);
            if (second is not null) _ = checked(intermediate + delta);
        }
        catch (OverflowException e)
        {
            throw new FormatException("E_OVERFLOW: checked i64 reply overflow", e);
        }

        static string Literal(long n) => n == long.MinValue ? "long.MinValue" :
            n.ToString(CultureInfo.InvariantCulture) + "L";
        return $$"""
        using System;
        using System.Globalization;
        using System.Threading.Tasks;
        using Ores.Net.Runtime;

        public static class ActorLifecycleProgram
        {
            static void Trace(string step)
            {
        #if ATTO_LIFECYCLE_TRACE
                Console.Error.WriteLine(step);
        #endif
            }

            public static Task Main() => OresVmHost.RunUnderWorkersAsync(
                "{{actor}}", {{(serial ? "true" : "false")}}, {{Literal(input)}},
                static value => checked(value + {{Literal(delta)}}),
                static reply => Console.Write(reply.ToString(CultureInfo.InvariantCulture)), Trace,
                forwardToSibling: {{(second is null ? "false" : "true")}});
        }
        """;
    }
}
