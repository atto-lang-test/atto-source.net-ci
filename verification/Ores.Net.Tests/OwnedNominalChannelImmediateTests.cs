using Ores.Net.Compiler;

internal static class OwnedNominalChannelImmediateTests
{
    private static void Reject(string source, string diagnostic)
    {
        try { OresStructuredParser.EmitOwnedNominalCSharp(source); }
        catch (FormatException failure) when (failure.Message.Contains(diagnostic, StringComparison.Ordinal)) { return; }
        throw new Exception("Expected source channel rejection " + diagnostic);
    }

    internal static void Run()
    {
        string generated = OresStructuredParser.EmitOwnedNominalCSharp("""
            pub susp fnc main() -> int {
                val ch = Channel<Array<int>>.bounded(1);
                val payload = Array.of(42);
                val result = try writech ch, take! payload;
                do match<void> result over
                    on Accepted -> { return 0; }
                    on Full(recovered) -> { writech ch, take! recovered; return 0; }
                    on Closed(recovered) -> { return recovered.size; }
                end
            }
            """);
        if (!generated.Contains(".TryWriteImmediate(", StringComparison.Ordinal) ||
            !generated.Contains(".TakePayload(SourceChannelWriteKind.Full)", StringComparison.Ordinal) ||
            !generated.Contains(".TakePayload(SourceChannelWriteKind.Closed)", StringComparison.Ordinal))
            throw new Exception("Channel probe did not emit affine owner recovery");

        Reject("""
            pub susp fnc main() -> int {
                val ch = Channel<Array<int>>.bounded(1);
                val payload = Array.of(42);
                val result = try writech ch, take! payload;
                return payload.size;
            }
            """, "NET_NOMINAL_MOVED");
        Reject("""
            pub susp fnc main() -> int {
                val ch = Channel<Array<int>>.bounded(1);
                val result = try writech ch, Array.of(42);
                do match<void> result over
                    on Accepted -> { return 0; }
                    on Full(owner) -> { return owner.size; }
                end
            }
            """, "NET_NOMINAL_MATCH");
        Reject("""
            pub susp fnc main() -> int {
                val ch = Channel<Array<int>>.bounded(1);
                val result = try writech ch, Array.of(42);
                do match<void> result over
                    on Accepted -> {}
                    on Full(owner) -> {}
                    on Closed(owner) -> {}
                end
                do match<void> result over
                    on Accepted -> { return 0; }
                    on Full(owner) -> { return 1; }
                    on Closed(owner) -> { return 2; }
                end
            }
            """, "NET_NOMINAL_MOVED");
        Reject("""
            define class Work implements UnaryRequest<int> as
                pub val int n;
            end
            define serial actor Bad receives Work sends int as
                state { let int required; }
                init() using state.write {
                    self.handle_state(critical-write |s| -> {});
                }
                receive(ActorMail<Work> mail): void using state.read {
                    val int value = self.handle_state(critical-read |s| -> s.required);
                    mail.respond_with(value).unwrap();
                }
            end
            pub susp fnc main() -> int {
                val bad = await spawn Bad();
                stop! bad;
                await bad.get_done();
                return 0;
            }
            """, "NET_NOMINAL_INIT");
        Console.WriteLine("ATTO_NET_TYPED_CHANNEL_SOURCE_CHECK_PASS positives=1 negatives=4");
    }
}
