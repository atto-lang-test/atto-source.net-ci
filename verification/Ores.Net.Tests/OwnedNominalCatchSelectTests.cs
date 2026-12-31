using Ores.Net.Compiler;

/// <summary>Panic bypasses an ordinary catch, and one selection evaluates
/// every endpoint before any arm.</summary>
internal static class OwnedNominalCatchSelectTests
{
    private const string Sources = """
        fnc source(take! Array<int> values): Channel<int> { return Channel<int>.bounded(values.size + 1); }

        """;

    private static string Select(string body, string after = "return result;") => OresStructuredParser.EmitOwnedNominalCSharp(
        Sources + "pub susp fnc main(): int { val owned = Array.of(42); val other = Array.of(7); val plain = Channel<int>.bounded(1); " +
        "val result = await select<int> fair over " + body + " end; " + after + " }");

    private static void Reject(string code, string body, string after = "return result;")
    {
        try { Select(body, after); }
        catch (FormatException failure) when (failure.Message.Contains("NET_NOMINAL_" + code + ":", StringComparison.Ordinal)) { return; }
        throw new Exception("Expected selection rejection " + code + " in " + body);
    }

    internal static void Run()
    {
        Select("when readch source(take! owned): val a -> a, when readch source(take! other): val b -> b");
        Select("when readch plain: val a -> a + owned.size, when readch plain: val b -> owned.size", "return owned.size;");
        Reject("MOVED", "when readch source(take! owned): val a -> a, when readch source(take! owned): val b -> b");
        Reject("MOVED", "when readch source(take! owned): val a -> a, when readch plain: val b -> owned.size");
        Reject("OWNERSHIP", "when readch plain: val a -> owned.size, when readch source(take! owned): val b -> b");
        Reject("MOVED", "when readch plain: val a -> a, when readch source(take! owned): val b -> b", "return owned.size;");

        const string guarded = "try { panic new Error(\"stop\"); } catch (e) { return 1; } }";
        string standalone = OresStructuredParser.EmitOwnedNominalCSharp("pub fnc main(): int { " + guarded);
        string hosted = OresStructuredParser.EmitOwnedNominalCSharp(
            "pub susp fnc main(): int { val ch = Channel<int>.bounded(1); " + guarded);
        foreach (var (generated, panic) in new[] { (standalone, "GuestPanic"), (hosted, "GuestPanicSignal") })
        {
            int bypass = generated.IndexOf("when (failure is " + panic + " or ", StringComparison.Ordinal);
            if (bypass < 0 || generated.IndexOf("catch (Exception)", StringComparison.Ordinal) < bypass)
                throw new Exception("panic must bypass an ordinary guest catch");
        }
        if (standalone.Contains("InvalidOperationException(\"stop\")", StringComparison.Ordinal))
            throw new Exception("panic lost its failure category");
    }
}
